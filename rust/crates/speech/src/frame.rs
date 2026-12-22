//! Wire format between the app and the Whisper worker.

use std::io::{self, Read, Write};

pub const PROMPT_MARKER: u32 = 0xFFFF_FFFF;
/// Comes before a phrase that is still being spoken.
pub const LIVE_MARKER: u32 = 0xFFFF_FFFE;
/// 30 seconds at 16 kHz, Whisper's window.
pub const MAX_SAMPLES: usize = 30 * 16_000;
pub const MAX_PROMPT_BYTES: usize = 4096;

/// `live` asks for a quick pass over a phrase that is still being spoken.
pub fn write_phrase(out: &mut impl Write, samples: &[f32], live: bool) -> io::Result<()> {
    if samples.is_empty() || samples.len() > MAX_SAMPLES {
        return Err(io::Error::new(io::ErrorKind::InvalidInput, "phrase must hold 1 to 480000 samples"));
    }
    let mut buffer = Vec::with_capacity(8 + samples.len() * 4);
    if live {
        buffer.extend_from_slice(&LIVE_MARKER.to_le_bytes());
    }
    buffer.extend_from_slice(&(samples.len() as u32).to_le_bytes());
    for sample in samples {
        buffer.extend_from_slice(&sample.to_le_bytes());
    }
    out.write_all(&buffer)?;
    out.flush()
}

pub fn write_prompt(out: &mut impl Write, text: &str) -> io::Result<()> {
    let bytes = text.as_bytes();
    if bytes.len() > MAX_PROMPT_BYTES {
        return Err(io::Error::new(io::ErrorKind::InvalidInput, "prompt is over 4096 bytes"));
    }
    let mut buffer = Vec::with_capacity(8 + bytes.len());
    buffer.extend_from_slice(&PROMPT_MARKER.to_le_bytes());
    buffer.extend_from_slice(&(bytes.len() as u32).to_le_bytes());
    buffer.extend_from_slice(bytes);
    out.write_all(&buffer)?;
    out.flush()
}

#[derive(Debug, PartialEq)]
pub enum Frame {
    Phrase(Vec<f32>),
    /// A phrase that is still being spoken.
    Live(Vec<f32>),
    Prompt(String),
}

#[derive(Debug, PartialEq)]
pub enum FrameError {
    /// The input ended cleanly between frames.
    End,
    /// A frame was cut off or broke a limit. speech.cpp exits with code 6 here.
    Invalid,
}

fn read_u32(input: &mut impl Read) -> Result<Option<u32>, FrameError> {
    let mut bytes = [0u8; 4];
    let mut filled = 0;
    while filled < 4 {
        match input.read(&mut bytes[filled..]) {
            Ok(0) if filled == 0 => return Ok(None),
            Ok(0) => return Err(FrameError::Invalid),
            Ok(n) => filled += n,
            Err(e) if e.kind() == io::ErrorKind::Interrupted => {}
            Err(_) => return Err(FrameError::Invalid),
        }
    }
    Ok(Some(u32::from_le_bytes(bytes)))
}

pub fn read_frame(input: &mut impl Read) -> Result<Frame, FrameError> {
    let count = read_u32(input)?.ok_or(FrameError::End)?;
    if count == PROMPT_MARKER {
        let length = read_u32(input)?.ok_or(FrameError::Invalid)? as usize;
        if length > MAX_PROMPT_BYTES {
            return Err(FrameError::Invalid);
        }
        let mut text = vec![0u8; length];
        input.read_exact(&mut text).map_err(|_| FrameError::Invalid)?;
        // speech.cpp passes the bytes through; keep any invalid UTF-8 readable rather than fail.
        return Ok(Frame::Prompt(String::from_utf8_lossy(&text).into_owned()));
    }
    let live = count == LIVE_MARKER;
    let count = if live { read_u32(input)?.ok_or(FrameError::Invalid)? } else { count } as usize;
    if count == 0 || count > MAX_SAMPLES {
        return Err(FrameError::Invalid);
    }
    let mut bytes = vec![0u8; count * 4];
    input.read_exact(&mut bytes).map_err(|_| FrameError::Invalid)?;
    let samples = bytes.chunks_exact(4).map(|b| f32::from_le_bytes([b[0], b[1], b[2], b[3]])).collect();
    Ok(if live { Frame::Live(samples) } else { Frame::Phrase(samples) })
}

/// Tabs and line breaks would break the line protocol.
pub fn clean(text: &str) -> String {
    text.chars().map(|c| if matches!(c, '\t' | '\n' | '\r') { ' ' } else { c }).collect()
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DeviceKind {
    Gpu,
    Integrated,
    Npu,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Device {
    /// `gpu:<key>` or `npu:<key>`, as stored in settings.
    pub id: String,
    pub kind: DeviceKind,
    /// What the worker takes as its device argument.
    pub key: String,
    pub name: String,
    pub bytes: u64,
}

/// Reads `--list` output, as `parseDevices` in compute.cjs does.
pub fn parse_devices(output: &str) -> Vec<Device> {
    let mut devices: Vec<Device> = Vec::new();
    for line in output.lines() {
        let mut fields = line.split('\t');
        let (Some(kind), Some(key), Some(name)) = (fields.next(), fields.next(), fields.next()) else {
            continue;
        };
        let kind = match kind {
            "gpu" => DeviceKind::Gpu,
            "integrated" => DeviceKind::Integrated,
            "npu" => DeviceKind::Npu,
            _ => continue,
        };
        if key.is_empty() || name.is_empty() {
            continue;
        }
        let id = format!("{}{key}", if kind == DeviceKind::Npu { "npu:" } else { "gpu:" });
        if devices.iter().any(|d| d.id == id) {
            continue;
        }
        let bytes = fields.next().and_then(|m| m.trim().parse().ok()).unwrap_or(0);
        devices.push(Device { id, kind, key: key.into(), name: name.into(), bytes });
    }
    devices
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn frames_round_trip() {
        let mut wire = Vec::new();
        write_prompt(&mut wire, "Norgespris, Elhub").unwrap();
        write_phrase(&mut wire, &[0.25, -0.5, 1.0], false).unwrap();
        write_phrase(&mut wire, &[0.75], true).unwrap();
        write_prompt(&mut wire, "").unwrap();
        let mut input = &wire[..];
        assert_eq!(read_frame(&mut input), Ok(Frame::Prompt("Norgespris, Elhub".into())));
        assert_eq!(read_frame(&mut input), Ok(Frame::Phrase(vec![0.25, -0.5, 1.0])));
        assert_eq!(read_frame(&mut input), Ok(Frame::Live(vec![0.75])));
        assert_eq!(read_frame(&mut input), Ok(Frame::Prompt(String::new())));
        assert_eq!(read_frame(&mut input), Err(FrameError::End));
    }

    #[test]
    fn matches_the_node_framing() {
        // compute.cjs: header writeUInt32LE(0xFFFFFFFF), writeUInt32LE(length, 4), then the text.
        let mut wire = Vec::new();
        write_prompt(&mut wire, "æ").unwrap();
        assert_eq!(wire, [0xFF, 0xFF, 0xFF, 0xFF, 2, 0, 0, 0, 0xC3, 0xA6]);
        let mut wire = Vec::new();
        write_phrase(&mut wire, &[1.0], false).unwrap();
        assert_eq!(wire, [1, 0, 0, 0, 0, 0, 0x80, 0x3F]);
    }

    #[test]
    fn bad_frames_are_refused() {
        assert_eq!(read_frame(&mut &[0u8, 0, 0, 0][..]), Err(FrameError::Invalid));
        assert_eq!(read_frame(&mut &[2u8, 0, 0, 0, 0, 0][..]), Err(FrameError::Invalid));
        assert_eq!(read_frame(&mut &[1u8, 0][..]), Err(FrameError::Invalid));
        let too_long = [0xFFu8, 0xFF, 0xFF, 0xFF, 0x01, 0x10, 0, 0];
        assert_eq!(read_frame(&mut &too_long[..]), Err(FrameError::Invalid));
        let mut too_many = Vec::new();
        too_many.extend_from_slice(&(MAX_SAMPLES as u32 + 1).to_le_bytes());
        assert_eq!(read_frame(&mut &too_many[..]), Err(FrameError::Invalid));
        assert!(write_phrase(&mut Vec::new(), &[], false).is_err());
    }

    #[test]
    fn device_lines_parse_like_compute_cjs() {
        let output = "gpu\t10de:2504\tNVIDIA GeForce RTX 3060\t12884901888\n\
                      integrated\t0000:c4:00.0\tAMD Radeon 780M (RADV)\t0\n\
                      gpu\t10de:2504\tDuplicate\t1\n\
                      npu\tNPU\tIntel(R) AI Boost\t0\n\
                      cpu\tx\ty\t0\n\
                      gpu\t\tNo key\t0\n";
        let devices = parse_devices(output);
        assert_eq!(devices.len(), 3);
        assert_eq!(devices[0].id, "gpu:10de:2504");
        assert_eq!(devices[0].bytes, 12_884_901_888);
        assert_eq!(devices[1].kind, DeviceKind::Integrated);
        assert_eq!(devices[2].id, "npu:NPU");
    }

    #[test]
    fn clean_keeps_lines_whole() {
        assert_eq!(clean("a\tb\nc\rd"), "a b c d");
    }
}
