//! Frames of the HelpDesk link: JSON text messages between ToolBox and the HelpDesk container.
//!
//! The contract is `desktop/app/helpdesk-protocol.schema.json`. This link never carries audio: the
//! opt-in transcription outside the PC has a WebSocket of its own (`helpdesk-speech`). Both
//! directions serialize and deserialize, so the Rust container can use the same types.

use serde::{Deserialize, Serialize};

/// The two sides of a call. Anything else is dropped before it reaches the wire.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Channel {
    Agent,
    Caller,
}

impl Channel {
    pub fn parse(value: &str) -> Option<Self> {
        match value {
            "agent" => Some(Self::Agent),
            "caller" => Some(Self::Caller),
            _ => None,
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::Agent => "agent",
            Self::Caller => "caller",
        }
    }
}

/// Where a reconnecting ToolBox picks up: the last call and the last sequence number it saw acked.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Resume {
    pub call: String,
    pub after: u64,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct CallMeta {
    pub lang: String,
    pub channels: Vec<Channel>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub device: Option<String>,
    /// The caller's phone number. Only sample calls have one, and it is made up.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub number: Option<String>,
    /// A sample call: its number belongs to a demo customer, never to a real one.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub sample: bool,
    /// The demo conversation that `demo.start` asked for: channel `agent`, the microphone, is the
    /// customer, and HelpDesk answers aloud.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub demo: bool,
}

/// Why a demo conversation doesn't start.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum DemoRefusal {
    /// Not a no: ToolBox shows its question, and the answer follows.
    Asking,
    NotAllowed,
    /// Something else is being transcribed or recorded.
    Busy,
    NoModel,
    NoMicrophone,
    Failed,
}

/// ToolBox to container. Every frame but `hello` and `demo.refused` carries the call id and a per-call sequence number.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "type", deny_unknown_fields)]
pub enum Outgoing {
    #[serde(rename = "hello")]
    Hello {
        agent: String,
        client: String,
        token: String,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        resume: Option<Resume>,
    },
    #[serde(rename = "call.start")]
    CallStart { call: String, seq: u64, at: String, meta: CallMeta },
    #[serde(rename = "utterance.draft")]
    UtteranceDraft { call: String, seq: u64, id: String, channel: Channel, text: String },
    #[serde(rename = "utterance.final")]
    UtteranceFinal {
        call: String,
        seq: u64,
        id: String,
        channel: Channel,
        speaker: String,
        t0: f64,
        t1: f64,
        text: String,
    },
    #[serde(rename = "speaker.rename")]
    SpeakerRename { call: String, seq: u64, from: String, to: String },
    #[serde(rename = "call.pause_ai")]
    CallPauseAi { call: String, seq: u64, on: bool },
    #[serde(rename = "call.end")]
    CallEnd { call: String, seq: u64, at: String },
    /// The answer to `demo.start` when no call follows, or not yet.
    #[serde(rename = "demo.refused")]
    DemoRefused { reason: DemoRefusal },
}

impl Outgoing {
    /// The per-call sequence number; `None` for `hello` and `demo.refused`.
    pub fn seq(&self) -> Option<u64> {
        match self {
            Self::Hello { .. } | Self::DemoRefused { .. } => None,
            Self::CallStart { seq, .. }
            | Self::UtteranceDraft { seq, .. }
            | Self::UtteranceFinal { seq, .. }
            | Self::SpeakerRename { seq, .. }
            | Self::CallPauseAi { seq, .. }
            | Self::CallEnd { seq, .. } => Some(*seq),
        }
    }

    pub fn to_json(&self) -> String {
        serde_json::to_string(self).expect("frames always serialize")
    }
}

/// Where phone-call audio may be transcribed outside the PC, when an admin has allowed it.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct SpeechOffer {
    /// HelpDesk's public key (base64, 32 bytes) that audio is sealed with.
    pub key: String,
    /// "server" and "elevenlabs".
    pub engines: Vec<String>,
}

/// Container to ToolBox. Unknown fields are ignored.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "type")]
pub enum Incoming {
    #[serde(rename = "welcome")]
    Welcome {
        agent: String,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        speech: Option<SpeechOffer>,
    },
    /// Acknowledges every message of the call up to and including `seq`.
    #[serde(rename = "ack")]
    Ack { call: String, seq: u64 },
    #[serde(rename = "screen")]
    Screen { call: String, url: String },
    /// Terms added to Whisper's prompt for the rest of the session.
    #[serde(rename = "glossary")]
    Glossary { terms: Vec<String> },
    /// The person turned on the demo conversation in HelpDesk: listen to the microphone and start a
    /// call with `demo` set. Sent again on a new connection while HelpDesk waits.
    #[serde(rename = "demo.start")]
    DemoStart {},
    /// End the demo conversation, or don't start it. Never ends any other call.
    #[serde(rename = "demo.stop")]
    DemoStop {},
    /// Code `auth` stops reconnecting.
    #[serde(rename = "error")]
    Error { code: String, message: String },
}

impl Incoming {
    pub fn to_json(&self) -> String {
        serde_json::to_string(self).expect("frames always serialize")
    }
}

/// The JSON schema shared with the Electron and .NET clients.
pub const SCHEMA: &str = include_str!("../../../../desktop/app/helpdesk-protocol.schema.json");

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::{Value, json};

    fn validator(part: &str) -> jsonschema::Validator {
        let schema: Value = serde_json::from_str(SCHEMA).unwrap();
        let wrapped = json!({ "$defs": schema["$defs"], "oneOf": schema[part]["oneOf"] });
        jsonschema::validator_for(&wrapped).unwrap()
    }

    #[test]
    fn outgoing_frames_match_the_schema() {
        let outgoing = validator("toolbox_to_container");
        let call = "c_0123456789ab".to_string();
        let frames = [
            Outgoing::Hello { agent: "kari".into(), client: "toolbox/0.15.0".into(), token: "hd_x".into(), resume: None },
            Outgoing::Hello {
                agent: String::new(),
                client: "toolbox/0.15.0".into(),
                token: "hd_x".into(),
                resume: Some(Resume { call: call.clone(), after: 3 }),
            },
            Outgoing::CallStart {
                call: call.clone(),
                seq: 1,
                at: "2026-12-21T07:39:12.000Z".into(),
                meta: CallMeta {
                    lang: "no".into(),
                    channels: vec![Channel::Agent, Channel::Caller],
                    device: Some("Jabra".into()),
                    number: None,
                    sample: false,
                    demo: false,
                },
            },
            Outgoing::CallStart {
                call: call.clone(),
                seq: 1,
                at: "2026-12-26T14:00:00.000Z".into(),
                meta: CallMeta { lang: "no".into(), channels: vec![Channel::Agent], device: None, number: None, sample: false, demo: true },
            },
            Outgoing::CallStart {
                call: call.clone(),
                seq: 1,
                at: "2026-12-23T07:39:12.000Z".into(),
                meta: CallMeta {
                    lang: "no".into(),
                    channels: vec![Channel::Agent, Channel::Caller],
                    device: Some("Sample call".into()),
                    number: Some("+47 68 05 00 01".into()),
                    sample: true,
                    demo: false,
                },
            },
            Outgoing::UtteranceDraft { call: call.clone(), seq: 2, id: "u1".into(), channel: Channel::Caller, text: "men".into() },
            Outgoing::UtteranceFinal {
                call: call.clone(),
                seq: 3,
                id: "u1".into(),
                channel: Channel::Caller,
                speaker: "Person 1".into(),
                t0: 1.5,
                t1: 3.0,
                text: "Hei".into(),
            },
            Outgoing::SpeakerRename { call: call.clone(), seq: 4, from: "Person 1".into(), to: "Kari".into() },
            Outgoing::CallPauseAi { call: call.clone(), seq: 5, on: true },
            Outgoing::CallEnd { call, seq: 6, at: "2026-12-21T07:40:00.000Z".into() },
            Outgoing::DemoRefused { reason: DemoRefusal::Asking },
            Outgoing::DemoRefused { reason: DemoRefusal::NoMicrophone },
        ];
        for frame in frames {
            let value: Value = serde_json::from_str(&frame.to_json()).unwrap();
            assert!(outgoing.is_valid(&value), "{value}");
            assert_eq!(serde_json::from_value::<Outgoing>(value).unwrap(), frame);
        }
    }

    #[test]
    fn incoming_frames_match_the_schema() {
        let incoming = validator("container_to_toolbox");
        let frames = [
            Incoming::Welcome { agent: "kari".into(), speech: None },
            Incoming::Welcome {
                agent: "kari".into(),
                speech: Some(SpeechOffer { key: format!("{}=", "A".repeat(43)), engines: vec!["server".into(), "elevenlabs".into()] }),
            },
            Incoming::Ack { call: "c_0123".into(), seq: 0 },
            Incoming::Screen { call: "c_0123".into(), url: "https://helpdesk.lan/call/c_0123".into() },
            Incoming::Glossary { terms: vec!["Norgespris".into(), "Elhub".into()] },
            Incoming::DemoStart {},
            Incoming::DemoStop {},
            Incoming::Error { code: "auth".into(), message: "Nei".into() },
        ];
        for frame in frames {
            let value: Value = serde_json::from_str(&frame.to_json()).unwrap();
            assert!(incoming.is_valid(&value), "{value}");
            assert_eq!(serde_json::from_value::<Incoming>(value).unwrap(), frame);
        }
    }

    #[test]
    fn frame_fields_keep_the_wire_order() {
        let frame = Outgoing::CallPauseAi { call: "c_0123".into(), seq: 5, on: false };
        assert_eq!(frame.to_json(), r#"{"type":"call.pause_ai","call":"c_0123","seq":5,"on":false}"#);
    }
}
