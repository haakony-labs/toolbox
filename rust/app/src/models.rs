//! Model downloads with size and SHA-256 checks, ported from models.cjs, and the device test from
//! compute.cjs (benchmark).

use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};

use sha2::{Digest, Sha256};

/// whisper.cpp's model repository at a fixed revision, as models.cjs uses.
pub const WHISPER_BASE: &str = "https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/";
pub const SPEAKER_URL: &str = "https://huggingface.co/Wespeaker/wespeaker-voxceleb-campplus-LM/resolve/c5e01c6fcffcce160861e7e79782828320192b5c/voxceleb_CAM%2B%2B_LM.onnx";
pub const SPEAKER_FILE: &str = "campplus.onnx";
const SPEAKER: (u64, &str) = (29_292_449, "1068e4ac3a76bb9c769e6816ef30bf89363f6e966f1d938210cb8ed4038f8e93");
pub const LARGE: &str = "large-v3-q5_0";

pub const MODELS: &[(&str, u64, &str)] = &[
    ("large-v3-q5_0", 1_081_140_203, "d75795ecff3f83b5faa89d1900604ad8c780abd5739fae406de19f23ecd98ad1"),
    ("tiny", 77_691_713, "be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21"),
    ("base", 147_951_465, "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe"),
    ("small", 487_601_967, "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b"),
    ("large-v3-turbo-q5_0", 574_041_195, "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2"),
];

pub fn model_file(folder: &Path, id: &str) -> PathBuf {
    folder.join(format!("ggml-{id}.bin"))
}

/// What to fetch for an id: (file name, url, size, sha256).
fn source(id: &str, whisper_base: &str) -> Result<(String, String, u64, String), String> {
    if id == "speaker" {
        return Ok((SPEAKER_FILE.into(), SPEAKER_URL.into(), SPEAKER.0, SPEAKER.1.into()));
    }
    let (_, size, sha) = MODELS.iter().find(|(m, ..)| *m == id).ok_or("Unknown Whisper model.")?;
    let name = format!("ggml-{id}.bin");
    Ok((name.clone(), format!("{whisper_base}{name}"), *size, sha.to_string()))
}

/// Counts bytes and hashes them, and reports whole percents.
struct Check<'a> {
    size: u64,
    received: u64,
    last: i64,
    hash: Sha256,
    progress: &'a (dyn Fn(u64) + Send + Sync),
}

impl Check<'_> {
    fn add(&mut self, bytes: &[u8]) -> Result<(), String> {
        self.received += bytes.len() as u64;
        if self.received > self.size {
            return Err("Model exceeds the expected size.".into());
        }
        self.hash.update(bytes);
        let percent = (self.received * 100 / self.size) as i64;
        if percent != self.last {
            self.last = percent;
            (self.progress)(percent as u64);
        }
        Ok(())
    }

    fn finish(self, expected: &str) -> Result<(), String> {
        let digest: String = self.hash.finalize().iter().map(|b| format!("{b:02x}")).collect();
        if self.received != self.size || digest != expected {
            return Err("Model verification failed. Remove the damaged model and retry.".into());
        }
        Ok(())
    }
}

/// Downloads a model into `folder` (or checks the one already there) and returns its path.
pub async fn download(
    folder: &Path,
    id: &str,
    whisper_base: &str,
    progress: &(dyn Fn(u64) + Send + Sync),
    cancel: Arc<AtomicBool>,
) -> Result<PathBuf, String> {
    let (name, url, size, expected) = source(id, whisper_base)?;
    std::fs::create_dir_all(folder).map_err(|e| format!("Could not create the model folder: {e}"))?;
    let dest = folder.join(&name);
    let mut check = Check { size, received: 0, last: -1, hash: Sha256::new(), progress };
    let cancelled = || cancel.load(Ordering::SeqCst);
    if dest.exists() {
        // Check cached models before reuse.
        let mut file = std::fs::File::open(&dest).map_err(|e| e.to_string())?;
        let mut buffer = vec![0u8; 1 << 20];
        loop {
            if cancelled() {
                return Err("Download cancelled.".into());
            }
            let n = std::io::Read::read(&mut file, &mut buffer).map_err(|e| e.to_string())?;
            if n == 0 {
                break;
            }
            check.add(&buffer[..n])?;
        }
        check.finish(&expected)?;
        return Ok(dest);
    }
    let temp = folder.join(format!("{name}.part"));
    let result = async {
        helpdesk_link::tls();
        let client = reqwest::Client::builder().build().map_err(|e| e.to_string())?;
        let mut response = client.get(&url).send().await.map_err(|_| "Could not reach the model server. Check the network.".to_string())?;
        if !response.status().is_success() {
            return Err(format!("Model download failed (HTTP {}).", response.status().as_u16()));
        }
        let mut file = private_file(&temp)?;
        while let Some(chunk) = response.chunk().await.map_err(|_| "The download stopped. Check the network and try again.".to_string())? {
            if cancelled() {
                return Err("Download cancelled.".into());
            }
            check.add(&chunk)?;
            file.write_all(&chunk).map_err(|e| format!("Could not save the model: {e}"))?;
        }
        file.sync_all().map_err(|e| e.to_string())?;
        check.finish(&expected)?;
        std::fs::rename(&temp, &dest).map_err(|e| e.to_string())?;
        Ok(dest)
    }
    .await;
    let _ = std::fs::remove_file(&temp);
    result
}

fn private_file(path: &Path) -> Result<std::fs::File, String> {
    let mut options = std::fs::OpenOptions::new();
    options.write(true).create(true).truncate(true);
    #[cfg(unix)]
    std::os::unix::fs::OpenOptionsExt::mode(&mut options, 0o600);
    options.open(path).map_err(|e| format!("Could not save the model: {e}"))
}

/// The first 8 seconds of a 16 kHz stereo practice WAV, mixed to mono, as benchmark() reads it.
pub fn test_sample(wav: &[u8]) -> Result<Vec<f32>, String> {
    let at = wav.windows(4).position(|w| w == b"data").ok_or("The test sample is damaged.")? + 8;
    let count = 8 * 16_000;
    if wav.len() < at + 4 * count {
        return Err("The test sample is too short.".into());
    }
    Ok((0..count)
        .map(|i| {
            let pos = at + 4 * i;
            let left = i16::from_le_bytes([wav[pos], wav[pos + 1]]) as f32;
            let right = i16::from_le_bytes([wav[pos + 2], wav[pos + 3]]) as f32;
            (left + right) / 65536.0
        })
        .collect())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Mutex;
    use tokio::io::{AsyncReadExt, AsyncWriteExt};

    /// Serves `body` for any GET, once per connection.
    async fn server(body: Vec<u8>) -> String {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let base = format!("http://{}/", listener.local_addr().unwrap());
        tokio::spawn(async move {
            while let Ok((mut socket, _)) = listener.accept().await {
                let mut buf = [0u8; 2048];
                let _ = socket.read(&mut buf).await;
                let head = format!("HTTP/1.1 200 OK\r\ncontent-length: {}\r\nconnection: close\r\n\r\n", body.len());
                let _ = socket.write_all(head.as_bytes()).await;
                let _ = socket.write_all(&body).await;
            }
        });
        base
    }

    #[tokio::test]
    async fn download_checks_size_and_hash_and_keeps_no_part_file() {
        // The real tiny model is too big for a test; a wrong body must fail and leave nothing behind.
        let dir = tempfile::tempdir().unwrap();
        let base = server(b"not a model".to_vec()).await;
        let seen = Mutex::new(Vec::new());
        let progress = |p: u64| seen.lock().unwrap().push(p);
        let error = download(dir.path(), "tiny", &base, &progress, Arc::new(AtomicBool::new(false))).await.unwrap_err();
        assert!(error.contains("verification failed"), "{error}");
        assert_eq!(std::fs::read_dir(dir.path()).unwrap().count(), 0);
        assert_eq!(*seen.lock().unwrap(), vec![0]);
        let error = download(dir.path(), "huge", &base, &progress, Arc::new(AtomicBool::new(false))).await.unwrap_err();
        assert_eq!(error, "Unknown Whisper model.");
    }

    #[test]
    fn a_good_file_passes_the_check() {
        let body = b"hello model";
        let digest: String = Sha256::digest(body).iter().map(|b| format!("{b:02x}")).collect();
        let seen = Mutex::new(Vec::new());
        let progress = |p: u64| seen.lock().unwrap().push(p);
        let mut check = Check { size: body.len() as u64, received: 0, last: -1, hash: Sha256::new(), progress: &progress };
        check.add(&body[..5]).unwrap();
        check.add(&body[5..]).unwrap();
        check.finish(&digest).unwrap();
        assert_eq!(*seen.lock().unwrap(), vec![45, 100]);
        let mut check = Check { size: 3, received: 0, last: -1, hash: Sha256::new(), progress: &progress };
        assert!(check.add(body).unwrap_err().contains("exceeds"));
    }

    #[test]
    fn test_sample_is_eight_seconds_of_mono() {
        let wav = std::fs::read(concat!(env!("CARGO_MANIFEST_DIR"), "/../../desktop/app/samples/wattn/audio/01-regning.wav")).unwrap();
        let samples = test_sample(&wav).unwrap();
        assert_eq!(samples.len(), 128_000);
        assert!(samples.iter().any(|s| s.abs() > 0.05));
    }
}
