//! The wire format of `/ws/speech`. Both directions are here, so tests can play HelpDesk.

use serde::{Deserialize, Serialize};
use snow::{Builder, HandshakeState, TransportState};

const PATTERN: &str = "Noise_NK_25519_ChaChaPoly_BLAKE2s";
const PROLOGUE: &[u8] = b"helpdesk-speech/1";
/// A Noise message holds at most this much, seal included.
const MAX_MESSAGE: usize = 65_535;
const TAG: usize = 16;
/// Audio bytes in one frame: one second of 16 kHz 16-bit mono.
pub const MAX_PCM: usize = 32_000;

const JSON: u8 = 1;
const AUDIO: u8 = 2;
const DRAFT: u8 = 1;
const END: u8 = 2;

/// Who turns the audio into text.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Engine {
    /// Speech recognition on the HelpDesk server.
    Server,
    /// ElevenLabs, through the HelpDesk server.
    ElevenLabs,
}

impl Engine {
    pub fn parse(value: &str) -> Option<Self> {
        match value {
            "server" => Some(Self::Server),
            "elevenlabs" => Some(Self::ElevenLabs),
            _ => None,
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::Server => "server",
            Self::ElevenLabs => "elevenlabs",
        }
    }

    /// Its name in messages to the agent.
    pub fn label(self) -> &'static str {
        match self {
            Self::Server => "HelpDesk server",
            Self::ElevenLabs => "ElevenLabs",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Side {
    Agent,
    Caller,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "lowercase")]
pub enum ToServer {
    Hello { client: String, token: String, engine: Engine, lang: String },
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "lowercase")]
pub enum FromServer {
    Ready { engine: Engine, #[serde(default)] model: String },
    Draft { side: Side, phrase: u32, text: String },
    Final { side: Side, phrase: u32, text: String },
    /// This phrase can't be transcribed; the connection goes on.
    Failed { side: Side, phrase: u32, code: String, #[serde(default)] message: String },
    /// The connection is over.
    Error { code: String, #[serde(default)] message: String },
}

/// Samples of one phrase on one side: only those new since the previous frame for it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Audio {
    pub side: Side,
    /// The text so far is wanted now.
    pub draft: bool,
    /// The phrase ends here.
    pub end: bool,
    pub phrase: u32,
    /// 16-bit little-endian mono at 16 kHz.
    pub pcm: Vec<u8>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Frame {
    Json(String),
    Audio(Audio),
}

impl Frame {
    pub fn json(value: &impl Serialize) -> Self {
        Self::Json(serde_json::to_string(value).expect("frames always serialize"))
    }

    pub fn encode(&self) -> Vec<u8> {
        match self {
            Self::Json(text) => [&[JSON], text.as_bytes()].concat(),
            Self::Audio(audio) => {
                let flags = if audio.draft { DRAFT } else { 0 } | if audio.end { END } else { 0 };
                let mut bytes = vec![AUDIO, audio.side as u8, flags, 0];
                bytes.extend_from_slice(&audio.phrase.to_le_bytes());
                bytes.extend_from_slice(&audio.pcm);
                bytes
            }
        }
    }

    pub fn decode(bytes: &[u8]) -> Option<Self> {
        match bytes {
            [JSON, text @ ..] => String::from_utf8(text.to_vec()).ok().map(Self::Json),
            [AUDIO, side, flags, _, a, b, c, d, pcm @ ..] if pcm.len() <= MAX_PCM && pcm.len() % 2 == 0 => Some(Self::Audio(Audio {
                side: match side {
                    0 => Side::Agent,
                    1 => Side::Caller,
                    _ => return None,
                },
                draft: flags & DRAFT != 0,
                end: flags & END != 0,
                phrase: u32::from_le_bytes([*a, *b, *c, *d]),
                pcm: pcm.to_vec(),
            })),
            _ => None,
        }
    }
}

/// 16-bit samples from the floats the app captures.
pub fn pcm(samples: &[f32]) -> Vec<u8> {
    samples.iter().flat_map(|v| ((v.clamp(-1.0, 1.0) * 32767.0).round() as i16).to_le_bytes()).collect()
}

/// The first half of the handshake, before the other side has answered.
pub struct Opening(HandshakeState);

fn builder<'a>() -> Result<Builder<'a>, snow::Error> {
    Builder::new(PATTERN.parse()?).prologue(PROLOGUE)
}

impl Opening {
    /// ToolBox's side: `key` is HelpDesk's public key. Returns the first message to send.
    pub fn client(key: &[u8; 32]) -> Result<(Self, Vec<u8>), snow::Error> {
        let mut state = builder()?.remote_public_key(key)?.build_initiator()?;
        let mut message = vec![0; 128];
        let length = state.write_message(&[], &mut message)?;
        message.truncate(length);
        Ok((Self(state), message))
    }

    /// The answer to the first message. Fails if the other side doesn't hold the key's private half.
    pub fn finish(mut self, answer: &[u8]) -> Result<Sealed, snow::Error> {
        self.0.read_message(answer, &mut [0; 128])?;
        Ok(Sealed(self.0.into_transport_mode()?))
    }

    /// HelpDesk's side: reads the first message and returns the answer to send.
    pub fn server(private: &[u8], first: &[u8]) -> Result<(Sealed, Vec<u8>), snow::Error> {
        let mut state = builder()?.local_private_key(private)?.build_responder()?;
        state.read_message(first, &mut [0; 128])?;
        let mut message = vec![0; 128];
        let length = state.write_message(&[], &mut message)?;
        message.truncate(length);
        Ok((Sealed(state.into_transport_mode()?), message))
    }
}

/// A new (private, public) key pair for HelpDesk's side.
pub fn key_pair() -> Result<(Vec<u8>, Vec<u8>), snow::Error> {
    let pair = builder()?.generate_keypair()?;
    Ok((pair.private, pair.public))
}

/// Seals and opens messages after the handshake. Order matters: each message is used once.
pub struct Sealed(TransportState);

impl Sealed {
    pub fn seal(&mut self, frame: &Frame) -> Result<Vec<u8>, snow::Error> {
        let plain = frame.encode();
        let mut message = vec![0; plain.len() + TAG];
        let length = self.0.write_message(&plain, &mut message)?;
        message.truncate(length);
        Ok(message)
    }

    /// `None` for a message that isn't sealed with this connection's keys or isn't a known frame.
    pub fn open(&mut self, message: &[u8]) -> Option<Frame> {
        if message.len() > MAX_MESSAGE {
            return None;
        }
        let mut plain = vec![0; message.len()];
        let length = self.0.read_message(message, &mut plain).ok()?;
        Frame::decode(&plain[..length])
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn pair() -> (Sealed, Sealed) {
        let (private, public) = key_pair().unwrap();
        let (opening, first) = Opening::client(&public.try_into().unwrap()).unwrap();
        let (server, answer) = Opening::server(&private, &first).unwrap();
        (opening.finish(&answer).unwrap(), server)
    }

    #[test]
    fn frames_keep_the_documented_bytes() {
        let audio = Audio { side: Side::Caller, draft: true, end: true, phrase: 0x0102, pcm: pcm(&[0.0, 1.0, -1.0, 2.0]) };
        let bytes = Frame::Audio(audio.clone()).encode();
        assert_eq!(bytes, [2, 1, 3, 0, 2, 1, 0, 0, 0, 0, 0xff, 0x7f, 0x01, 0x80, 0xff, 0x7f]);
        assert_eq!(Frame::decode(&bytes), Some(Frame::Audio(audio)));
        let hello = Frame::json(&ToServer::Hello { client: "toolbox/1".into(), token: "hd_x".into(), engine: Engine::ElevenLabs, lang: "no".into() });
        assert_eq!(&hello.encode()[1..], br#"{"type":"hello","client":"toolbox/1","token":"hd_x","engine":"elevenlabs","lang":"no"}"#);
        assert_eq!(
            serde_json::from_str::<FromServer>(r#"{"type":"final","side":"agent","phrase":5,"text":"Hei"}"#).unwrap(),
            FromServer::Final { side: Side::Agent, phrase: 5, text: "Hei".into() }
        );
        for bad in [&[][..], &[3, 1], &[2, 2, 0, 0, 0, 0, 0, 0], &[2, 0, 0, 0, 0, 0, 0], &[2, 0, 0, 0, 0, 0, 0, 0, 9], &[1, 0xff]] {
            assert_eq!(Frame::decode(bad), None, "{bad:?}");
        }
        assert_eq!(Frame::decode(&[&[2, 0, 0, 0, 0, 0, 0, 0][..], &vec![0; MAX_PCM + 2]].concat()), None);
    }

    #[test]
    fn a_full_frame_is_sealed_and_opened() {
        let (mut client, mut server) = pair();
        let frame = Frame::Audio(Audio { side: Side::Agent, draft: false, end: false, phrase: 7, pcm: vec![5; MAX_PCM] });
        let sealed = client.seal(&frame).unwrap();
        assert!(!sealed.windows(64).any(|w| w == [5; 64]), "the audio must not be readable on the wire");
        assert_eq!(server.open(&sealed), Some(frame.clone()));
        assert_eq!(server.open(&sealed), None, "a replayed message is refused");
        let mut changed = client.seal(&frame).unwrap();
        changed[40] ^= 1;
        assert_eq!(server.open(&changed), None);
        let answer = Frame::Json("{}".into());
        assert_eq!(client.open(&server.seal(&answer).unwrap()), Some(answer));
    }

    #[test]
    fn a_server_without_the_private_key_is_refused() {
        let (_, public) = key_pair().unwrap();
        let (other, _) = key_pair().unwrap();
        let (_, first) = Opening::client(&public.try_into().unwrap()).unwrap();
        assert!(Opening::server(&other, &first).is_err());
    }
}
