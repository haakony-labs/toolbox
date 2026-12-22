//! Phone-call audio to HelpDesk for transcription, on its server or by ElevenLabs behind it.
//!
//! This is a separate WebSocket (`/ws/speech`) from the HelpDesk link, which carries text only.
//! The address may pass through proxies that end TLS, so every message is also sealed between
//! ToolBox and HelpDesk with the Noise protocol; see README.md for the wire format.
//!
//! [`proto`] is the format, [`client`] one connection and [`Remote`] a connection that comes back
//! by itself during a call.

pub mod client;
pub mod proto;
pub mod remote;

pub use client::{ANSWER_WITHIN, Client, Config, Error, Ready};
pub use proto::{Engine, Side};
pub use remote::{Remote, State};

use helpdesk_link::address::{check_url, private_host};
use url::Url;

/// The speech address that belongs to a saved link address (`wss://host/ws/toolbox`). Audio needs
/// `wss://`, except to this computer: the key that seals the audio arrives over the link, so an
/// unencrypted link can't be trusted to deliver it.
pub fn speech_url(link: &str) -> Result<String, String> {
    let link = check_url(link)?.url;
    let mut url = Url::parse(&link).map_err(|e| e.to_string())?;
    let local = url.host_str().is_some_and(|h| private_host(h) && (h.ends_with("localhost") || h == "[::1]" || h.starts_with("127.")));
    if url.scheme() != "wss" && !local {
        return Err("Audio is only sent over an encrypted connection. Connect to HelpDesk with its https:// address.".into());
    }
    url.set_path("/ws/speech");
    Ok(url.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn audio_needs_an_encrypted_address() {
        assert_eq!(speech_url("wss://helpdesk.example/ws/toolbox").unwrap(), "wss://helpdesk.example/ws/speech");
        assert_eq!(speech_url("ws://127.0.0.1:8799/ws/toolbox").unwrap(), "ws://127.0.0.1:8799/ws/speech");
        assert_eq!(speech_url("ws://localhost:8700/ws/toolbox").unwrap(), "ws://localhost:8700/ws/speech");
        for open in ["ws://192.168.1.235:8700/ws/toolbox", "ws://10.0.0.5/ws/toolbox", "ws://helpdesk.example/ws/toolbox"] {
            assert!(speech_url(open).is_err(), "{open}");
        }
    }
}
