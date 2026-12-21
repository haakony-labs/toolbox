//! The toolbox:// protocol that serves library files to the screens (images, recordings, call
//! audio), as the protocol handler in main.cjs does. Only library names resolve; transcripts
//! and files still being written are refused. Byte ranges are served so audio can seek.

use std::io::{Read, Seek, SeekFrom};

use tauri::http::{Request, Response, StatusCode, header};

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

pub fn serve(toolbox: &Toolbox, request: &Request<Vec<u8>>) -> Response<Vec<u8>> {
    let Some(name) = name_of(request) else { return status(StatusCode::NOT_FOUND) };
    let library = toolbox.library();
    if name.ends_with(".txt") || library.active(&name) {
        return status(StatusCode::NOT_FOUND);
    }
    let Ok(path) = library.resolve(&name) else { return status(StatusCode::NOT_FOUND) };
    let Ok(mut file) = std::fs::File::open(&path) else { return status(StatusCode::NOT_FOUND) };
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
