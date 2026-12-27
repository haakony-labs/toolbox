//! The ToolBox side of the HelpDesk link: call text and metadata to the HelpDesk container over a
//! WebSocket, never audio (that is `helpdesk-speech`, opt-in). A port of desktop/app/helpdesk-link.cjs.
//!
//! [`Link`] is the state machine with no I/O; [`LinkHandle`] runs it on a Tokio task.

pub mod address;
pub mod driver;
pub mod link;
pub mod pair;

pub use helpdesk_protocol::{DemoRefusal, SpeechOffer};

pub use address::{check_url, private_host};
pub use driver::{Event, LinkHandle, test_connection};
pub use pair::{Code, Found, Pairing, Target, base_of, link_url, parse_target};
pub use link::{BACKOFF, CAP, CallStart, Config, DRAFT_GAP, Effect, FinalLine, Link, PING_EVERY, SILENCE, State, Status, WELCOME_WITHIN};

/// Picks rustls's crypto provider once, before the first TLS connection (wss:// or https://).
pub fn tls() {
    static ONCE: std::sync::Once = std::sync::Once::new();
    ONCE.call_once(|| {
        let _ = rustls::crypto::aws_lc_rs::default_provider().install_default();
    });
}
