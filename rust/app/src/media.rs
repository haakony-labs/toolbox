//! The toolbox:// protocol that serves library files to the screens (images, recordings, call
//! audio), as the protocol handler in main.cjs does. Only library names resolve; transcripts
//! and files still being written are refused. Byte ranges are served so audio can seek.
//!
//! Linux plays sound and video over HTTP instead (`player`).

use std::fs::File;
use std::io::{Read, Seek, SeekFrom};

use tauri::http::{Request, Response, StatusCode, header};

use crate::library::Library;
use crate::toolbox::Toolbox;

fn content_type(name: &str) -> &'static str {
    match name.rsplit('.').next().unwrap_or_default() {
        "png" => "image/png",
        "gif" => "image/gif",
        "mp4" => "video/mp4",
        "webm" => "video/webm",
        "weba" => "audio/webm",
        "wav" => "audio/wav",
        _ => "application/octet-stream",
    }
}

fn status(code: StatusCode) -> Response<Vec<u8>> {
    Response::builder().status(code).body(Vec::new()).expect("response")
}

/// The library name in toolbox://media/<name> (Linux, macOS) or http://toolbox.localhost/media/<name> (Windows).
fn name_of(request: &Request<Vec<u8>>) -> Option<String> {
    let uri = request.uri();
    let path = uri.path().trim_start_matches('/');
    let encoded = match uri.host() {
        Some("media") => path,
        _ => path.strip_prefix("media/")?,
    };
    let decoded = percent_decode(encoded)?;
    (!decoded.contains('/')).then_some(decoded)
}

fn percent_decode(text: &str) -> Option<String> {
    let bytes = text.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%' {
            let hex = std::str::from_utf8(bytes.get(i + 1..i + 3)?).ok()?;
            out.push(u8::from_str_radix(hex, 16).ok()?);
            i += 3;
        } else {
            out.push(bytes[i]);
            i += 1;
        }
    }
    String::from_utf8(out).ok()
}

/// `bytes=a-b`, `bytes=a-` or `bytes=-n` for a file of `size` bytes.
fn range(value: &str, size: u64) -> Option<(u64, u64)> {
    let spec = value.strip_prefix("bytes=")?.split(',').next()?.trim();
    let (start, end) = spec.split_once('-')?;
    let (start, end) = match (start.parse::<u64>().ok(), end.parse::<u64>().ok()) {
        (Some(start), Some(end)) => (start, end.min(size.saturating_sub(1))),
        (Some(start), None) => (start, size.saturating_sub(1)),
        (None, Some(last)) => (size.saturating_sub(last), size.saturating_sub(1)),
        (None, None) => return None,
    };
    (start <= end && end < size).then_some((start, end))
}

/// A library file the screens may show or play.
fn open(library: &Library, name: &str) -> Option<File> {
    if name.ends_with(".txt") || library.active(name) {
        return None;
    }
    File::open(library.resolve(name).ok()?).ok()
}

pub fn serve(toolbox: &Toolbox, request: &Request<Vec<u8>>) -> Response<Vec<u8>> {
    let Some(name) = name_of(request) else { return status(StatusCode::NOT_FOUND) };
    let Some(mut file) = open(&toolbox.library(), &name) else { return status(StatusCode::NOT_FOUND) };
    let size = file.metadata().map(|m| m.len()).unwrap_or(0);
    let builder = Response::builder().header(header::CONTENT_TYPE, content_type(&name)).header(header::ACCEPT_RANGES, "bytes");
    let wanted = request.headers().get(header::RANGE).and_then(|v| v.to_str().ok());
    match wanted.map(|v| range(v, size)) {
        Some(Some((start, end))) => {
            let mut body = vec![0; (end - start + 1) as usize];
            if file.seek(SeekFrom::Start(start)).and_then(|_| file.read_exact(&mut body)).is_err() {
                return status(StatusCode::INTERNAL_SERVER_ERROR);
            }
            builder
                .status(StatusCode::PARTIAL_CONTENT)
                .header(header::CONTENT_RANGE, format!("bytes {start}-{end}/{size}"))
                .body(body)
                .expect("response")
        }
        Some(None) => Response::builder()
            .status(StatusCode::RANGE_NOT_SATISFIABLE)
            .header(header::CONTENT_RANGE, format!("bytes */{size}"))
            .body(Vec::new())
            .expect("response"),
        None => {
            let mut body = Vec::with_capacity(size as usize);
            if file.read_to_end(&mut body).is_err() {
                return status(StatusCode::INTERNAL_SERVER_ERROR);
            }
            builder.status(StatusCode::OK).body(body).expect("response")
        }
    }
}

/// WebKitGTK hands sound and video to GStreamer, which loads them only from http, file and blob
/// addresses (webkit.org/b/146351): from toolbox:// nothing ever played. So on Linux they come from
/// a small HTTP server that only this computer reaches, at an address with a secret of its own for
/// each start. Files are read as they are played, however long they are.
#[cfg(target_os = "linux")]
pub mod player {
    use std::io::{BufRead, BufReader, Write};
    use std::net::{Ipv4Addr, TcpListener, TcpStream};
    use std::sync::Arc;
    use std::time::Duration;

    use super::*;

    /// Starts the server and gives the address that library names are added to.
    pub fn start(library: impl Fn() -> Option<Arc<Library>> + Send + Sync + 'static) -> std::io::Result<String> {
        let mut secret = [0u8; 16];
        File::open("/dev/urandom")?.read_exact(&mut secret)?;
        let secret: String = secret.iter().map(|b| format!("{b:02x}")).collect();
        let listener = TcpListener::bind((Ipv4Addr::LOCALHOST, 0))?;
        let base = format!("http://127.0.0.1:{}/{secret}/", listener.local_addr()?.port());
        let library = Arc::new(library);
        std::thread::Builder::new().name("player".into()).spawn(move || {
            for stream in listener.incoming().flatten() {
                let (library, secret) = (library.clone(), secret.clone());
                let _ = std::thread::Builder::new().name("player".into()).spawn(move || {
                    // An error here is the player that closed the connection, as it does to seek.
                    let _ = answer(stream, &secret, || library());
                });
            }
        })?;
        Ok(base)
    }

    /// One request, and then the connection is closed.
    fn answer(mut stream: TcpStream, secret: &str, library: impl Fn() -> Option<Arc<Library>>) -> std::io::Result<()> {
        stream.set_read_timeout(Some(Duration::from_secs(10)))?;
        let mut head = BufReader::new((&stream).take(16 * 1024)).lines();
        let first = head.next().transpose()?.unwrap_or_default();
        let mut wanted = None;
        for line in head {
            let line = line?;
            if line.is_empty() {
                break;
            }
            if let Some((name, value)) = line.split_once(':')
                && name.eq_ignore_ascii_case("range")
            {
                wanted = Some(value.trim().to_string());
            }
        }
        let mut words = first.split(' ');
        let (method, path) = (words.next().unwrap_or_default(), words.next().unwrap_or_default());
        let name = path.split('?').next().and_then(|p| p.strip_prefix('/')?.strip_prefix(secret)?.strip_prefix('/')).and_then(percent_decode);
        let refuse = |mut stream: TcpStream, status: &str, more: &str| {
            write!(stream, "HTTP/1.1 {status}\r\n{more}Content-Length: 0\r\nConnection: close\r\n\r\n")
        };
        if !matches!(method, "GET" | "HEAD") {
            return refuse(stream, "405 Method Not Allowed", "");
        }
        let Some((name, mut file)) = name.and_then(|name| open(&*library()?, &name).map(|file| (name, file))) else {
            return refuse(stream, "404 Not Found", "");
        };
        let size = file.metadata()?.len();
        let (status, start, length, more) = match wanted.map(|v| range(&v, size)) {
            Some(Some((start, end))) => ("206 Partial Content", start, end - start + 1, format!("Content-Range: bytes {start}-{end}/{size}\r\n")),
            Some(None) => return refuse(stream, "416 Range Not Satisfiable", &format!("Content-Range: bytes */{size}\r\n")),
            None => ("200 OK", 0, size, String::new()),
        };
        write!(
            stream,
            "HTTP/1.1 {status}\r\nContent-Type: {}\r\nContent-Length: {length}\r\n{more}Accept-Ranges: bytes\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n",
            content_type(&name)
        )?;
        if method == "GET" {
            file.seek(SeekFrom::Start(start))?;
            std::io::copy(&mut file.take(length), &mut stream)?;
        }
        Ok(())
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        fn ask(base: &str, path: &str, more: &str) -> (String, Vec<u8>) {
            let address = base.strip_prefix("http://").unwrap().split('/').next().unwrap();
            let mut stream = TcpStream::connect(address).unwrap();
            write!(stream, "GET {path} HTTP/1.1\r\nHost: {address}\r\n{more}\r\n").unwrap();
            let mut all = Vec::new();
            stream.read_to_end(&mut all).unwrap();
            let end = all.windows(4).position(|w| w == b"\r\n\r\n").unwrap();
            (String::from_utf8(all[..end].to_vec()).unwrap(), all[end + 4..].to_vec())
        }

        #[test]
        fn sound_is_played_only_with_the_secret() {
            let dir = tempfile::tempdir().unwrap();
            let library = Arc::new(Library::new(dir.path().to_path_buf(), serde_json::json!({})));
            library.begin_recording().unwrap();
            let name = library.recording_name().unwrap();
            library.append_recording(b"0123456789").unwrap();
            let base = start({
                let library = library.clone();
                move || Some(library.clone())
            })
            .unwrap();
            let secret = base.trim_end_matches('/').rsplit('/').next().unwrap();
            let url = |secret: &str, name: &str| format!("/{secret}/{}?17", name.replace(' ', "%20"));
            // Not while it is being written.
            assert!(ask(&base, &url(secret, &name), "").0.starts_with("HTTP/1.1 404"));
            library.end_recording().unwrap();
            let (head, body) = ask(&base, &url(secret, &name), "");
            assert!(head.starts_with("HTTP/1.1 200") && head.contains("Content-Type: video/webm"), "{head}");
            assert_eq!(body, b"0123456789");
            let (head, body) = ask(&base, &url(secret, &name), "range: bytes=4-6\r\n");
            assert!(head.starts_with("HTTP/1.1 206") && head.contains("Content-Range: bytes 4-6/10"), "{head}");
            assert_eq!(body, b"456");
            assert!(ask(&base, &url(secret, &name), "Range: bytes=10-\r\n").0.starts_with("HTTP/1.1 416"));
            assert!(ask(&base, &url("0123", &name), "").0.starts_with("HTTP/1.1 404"));
            assert!(ask(&base, &url("", &name), "").0.starts_with("HTTP/1.1 404"));
            assert!(ask(&base, &url(secret, "..%2F..%2Fetc%2Fpasswd"), "").0.starts_with("HTTP/1.1 404"));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_come_from_either_url_form() {
        let request = |uri: &str| Request::builder().uri(uri).body(Vec::new()).unwrap();
        let name = "Transcript 2026-12-21 18.06.16.123.wav";
        assert_eq!(name_of(&request("toolbox://media/Transcript%202026-12-21%2018.06.16.123.wav")).as_deref(), Some(name));
        assert_eq!(name_of(&request("http://toolbox.localhost/media/Transcript%202026-12-21%2018.06.16.123.wav")).as_deref(), Some(name));
        assert_eq!(name_of(&request("http://toolbox.localhost/other/x.wav")), None);
        assert_eq!(name_of(&request("toolbox://media/a%2Fb.wav")), None);
    }

    #[test]
    fn ranges_are_clamped_to_the_file() {
        assert_eq!(range("bytes=0-99", 50), Some((0, 49)));
        assert_eq!(range("bytes=10-", 50), Some((10, 49)));
        assert_eq!(range("bytes=-5", 50), Some((45, 49)));
        assert_eq!(range("bytes=60-70", 50), None);
        assert_eq!(range("items=0-1", 50), None);
    }
}
