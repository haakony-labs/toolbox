//! The link state machine, ported from `helpdeskLink` in desktop/app/helpdesk-link.cjs.
//!
//! It does no I/O and reads no clock: every call takes the time in milliseconds, and what the link
//! wants done comes back as [`Effect`]s from [`Link::take_effects`]. [`crate::driver`] runs it over a
//! real WebSocket; the tests run it with a manual clock.

use std::collections::{HashMap, HashSet};
use std::time::{Duration, SystemTime};

use helpdesk_protocol::{CallMeta, Channel, DemoRefusal, Outgoing, Resume, SpeechOffer};
use serde::Deserialize;
use serde_json::Value;

use crate::address::check_url;

/// Reconnect delays in milliseconds: 1, 2, 5, 10, then every 30 seconds.
pub const BACKOFF: [u64; 5] = [1000, 2000, 5000, 10000, 30000];
/// Unacknowledged messages kept per call. The oldest is dropped past this.
pub const CAP: usize = 5000;
/// At most one draft per channel in this many milliseconds.
pub const DRAFT_GAP: u64 = 1000;
/// A network that goes away (Wi-Fi off, the PC asleep, a VPN down) closes nothing: the socket stays
/// open and takes what is sent, for a quarter of an hour. So HelpDesk is asked to answer this often...
pub const PING_EVERY: u64 = 10_000;
/// ...and with nothing heard from it for this long, the connection counts as lost.
pub const SILENCE: u64 = 25_000;
/// How long HelpDesk may take to answer hello. It can be reading the call back from its database,
/// and takes no ping before hello is done.
pub const WELCOME_WITHIN: u64 = 45_000;

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Config {
    pub enabled: bool,
    pub url: String,
    pub agent: String,
    pub token: String,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum State {
    #[default]
    Off,
    Connecting,
    Connected,
    Disconnected,
}

impl State {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Off => "off",
            Self::Connecting => "connecting",
            Self::Connected => "connected",
            Self::Disconnected => "disconnected",
        }
    }
}

/// What the settings page and the HelpDesk panel show.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Status {
    /// Counts changes. A status reaches the screens both as an event and as the answer to a call,
    /// in either order, so an older one must not replace a newer.
    pub revision: u64,
    pub state: State,
    pub agent: String,
    pub call: Option<String>,
    pub screen: String,
    pub paused: bool,
    pub error: String,
    /// HelpDesk no longer accepts the key: only signing in again helps, so the link stopped trying.
    pub refused: bool,
    pub warning: String,
    pub pending: usize,
    /// Where HelpDesk lets audio be transcribed, from its latest welcome.
    pub speech: Option<SpeechOffer>,
}

/// Work for the driver. `conn` numbers each socket so late events from an old one are ignored.
#[derive(Debug, Clone, PartialEq)]
pub enum Effect {
    /// Open a WebSocket to `url`; report back with `opened`, `received` and `closed`.
    Open { conn: u64, url: String },
    /// Send a text frame on the open socket.
    Send { conn: u64, text: String },
    /// Ask the server for a sign of life; report any frame it sends with `heard`.
    Ping { conn: u64 },
    /// Close the socket without reporting it.
    Close { conn: u64 },
    /// The status changed.
    Changed(Status),
    /// New glossary terms for Whisper's prompt.
    Glossary(Vec<String>),
    /// HelpDesk asks for a demo conversation (true) or ends it (false). It may ask again while one
    /// is starting.
    Demo(bool),
}

#[derive(Debug, Default)]
struct CallLog {
    seq: u64,
    acked: u64,
    unacked: Vec<Outgoing>,
    ended: bool,
}

#[derive(Debug, Clone)]
struct DraftText {
    id: String,
    text: String,
}

#[derive(Debug, Default)]
struct DraftSlot {
    last: Option<u64>,
    pending: Option<DraftText>,
    due: Option<u64>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Socket {
    Opening(u64),
    Open(u64),
}

impl Socket {
    fn conn(self) -> u64 {
        match self {
            Self::Opening(conn) | Self::Open(conn) => conn,
        }
    }
}

/// Call details for [`Link::start_call`].
#[derive(Debug, Clone)]
pub struct CallStart {
    pub lang: String,
    pub channels: Vec<String>,
    pub device: String,
    /// The caller's number of a sample call, empty for every other call.
    pub number: String,
    pub sample: bool,
    /// The demo conversation HelpDesk asked for: the microphone is the customer.
    pub demo: bool,
}

impl Default for CallStart {
    fn default() -> Self {
        Self {
            lang: "auto".into(),
            channels: vec!["agent".into(), "caller".into()],
            device: String::new(),
            number: String::new(),
            sample: false,
            demo: false,
        }
    }
}

/// A finished line for [`Link::final_line`].
#[derive(Debug, Clone, Default)]
pub struct FinalLine {
    pub id: String,
    pub channel: String,
    pub speaker: String,
    pub t0: f64,
    pub t1: f64,
    pub text: String,
}

pub struct Link {
    version: String,
    config: Config,
    socket: Option<Socket>,
    next_conn: u64,
    state: State,
    revision: u64,
    attempt: usize,
    retry_at: Option<u64>,
    /// While the socket is open: when to ping next (before welcome, when to give up), and when
    /// HelpDesk was last heard from.
    ping_at: Option<u64>,
    heard_at: u64,
    error: String,
    warning: String,
    auth_failed: bool,
    current: Option<String>,
    paused: bool,
    screen: String,
    speech: Option<SpeechOffer>,
    calls: Vec<(String, CallLog)>,
    drafts: HashMap<Channel, DraftSlot>,
    finals: HashSet<String>,
    effects: Vec<Effect>,
    new_call_id: Box<dyn FnMut() -> String + Send>,
}

/// `String(value).slice(0, max)`, counted in characters.
fn clip(value: &str, max: usize) -> String {
    value.chars().take(max).collect()
}

fn iso_time(ms: u64) -> String {
    humantime::format_rfc3339_millis(SystemTime::UNIX_EPOCH + Duration::from_millis(ms)).to_string()
}

fn random_call_id() -> String {
    let mut bytes = [0u8; 6];
    getrandom::fill(&mut bytes).expect("the OS random source is available");
    let hex: String = bytes.iter().map(|b| format!("{b:02x}")).collect();
    format!("c_{hex}")
}

impl Link {
    pub fn new(version: &str) -> Self {
        Self {
            version: version.to_string(),
            config: Config::default(),
            socket: None,
            next_conn: 0,
            state: State::Off,
            revision: 0,
            attempt: 0,
            retry_at: None,
            ping_at: None,
            heard_at: 0,
            error: String::new(),
            warning: String::new(),
            auth_failed: false,
            current: None,
            paused: false,
            screen: String::new(),
            speech: None,
            calls: Vec::new(),
            drafts: HashMap::new(),
            finals: HashSet::new(),
            effects: Vec::new(),
            new_call_id: Box::new(random_call_id),
        }
    }

    /// Replaces the random call ids, for tests.
    pub fn with_call_ids(mut self, ids: impl FnMut() -> String + Send + 'static) -> Self {
        self.new_call_id = Box::new(ids);
        self
    }

    pub fn status(&self) -> Status {
        Status {
            revision: self.revision,
            state: self.state,
            agent: self.config.agent.clone(),
            call: self.current.clone(),
            screen: self.screen.clone(),
            paused: self.paused,
            error: self.error.clone(),
            refused: self.auth_failed,
            warning: self.warning.clone(),
            pending: self.calls.iter().map(|(_, call)| call.unacked.len()).sum(),
            speech: self.speech.clone(),
        }
    }

    pub fn take_effects(&mut self) -> Vec<Effect> {
        std::mem::take(&mut self.effects)
    }

    /// The earliest time [`Link::tick`] has work to do.
    pub fn next_deadline(&self) -> Option<u64> {
        self.drafts.values().filter_map(|slot| slot.due).chain(self.retry_at).chain(self.ping_at).min()
    }

    fn changed(&mut self) {
        self.revision += 1;
        let status = self.status();
        self.effects.push(Effect::Changed(status));
    }

    fn call_mut(&mut self, id: &str) -> Option<&mut CallLog> {
        self.calls.iter_mut().find(|(call, _)| call == id).map(|(_, log)| log)
    }

    fn remove_call(&mut self, id: &str) {
        self.calls.retain(|(call, _)| call != id);
    }

    fn transmit(&mut self, message: &Outgoing) {
        if let (State::Connected, Some(Socket::Open(conn))) = (self.state, self.socket) {
            self.effects.push(Effect::Send { conn, text: message.to_json() });
        }
    }

    /// Numbers a call message, keeps it until acked and sends it when connected.
    fn emit(&mut self, build: impl FnOnce(String, u64) -> Outgoing) {
        let Some(current) = self.current.clone() else { return };
        let Some(call) = self.call_mut(&current) else { return };
        call.seq += 1;
        let message = build(current, call.seq);
        call.unacked.push(message.clone());
        if call.unacked.len() > CAP {
            call.unacked.remove(0);
        }
        self.transmit(&message);
    }

    fn cancel_drafts(&mut self) {
        self.drafts.clear();
    }

    fn disconnect(&mut self) {
        self.retry_at = None;
        self.ping_at = None;
        if let Some(socket) = self.socket.take() {
            self.effects.push(Effect::Close { conn: socket.conn() });
        }
    }

    fn schedule(&mut self, now: u64) {
        if !self.config.enabled || self.auth_failed || self.retry_at.is_some() {
            return;
        }
        let delay = BACKOFF[self.attempt.min(BACKOFF.len() - 1)];
        self.attempt += 1;
        self.retry_at = Some(now + delay);
    }

    fn resume_point(&self) -> Option<Resume> {
        let id = self.current.clone().or_else(|| self.calls.last().map(|(id, _)| id.clone()))?;
        let (_, call) = self.calls.iter().find(|(call, _)| *call == id)?;
        Some(Resume { call: id, after: call.acked })
    }

    fn connect(&mut self) {
        if !self.config.enabled || self.auth_failed || self.socket.is_some() {
            return;
        }
        self.state = State::Connecting;
        self.changed();
        self.next_conn += 1;
        let conn = self.next_conn;
        self.socket = Some(Socket::Opening(conn));
        self.effects.push(Effect::Open { conn, url: self.config.url.clone() });
    }

    /// Applies new settings. An address that breaks the rules is refused and nothing changes.
    pub fn configure(&mut self, next: Config, _now: u64) -> Result<Status, String> {
        if next == self.config {
            return Ok(self.status());
        }
        let warning = if next.url.is_empty() { String::new() } else { check_url(&next.url)?.warning };
        self.config = next;
        self.speech = None;
        self.disconnect();
        self.auth_failed = false;
        self.attempt = 0;
        self.error.clear();
        self.warning = warning;
        if !self.config.enabled || self.config.url.is_empty() || self.config.token.is_empty() {
            // Switched off: forget calls and queued text, so nothing is sent later.
            self.state = State::Off;
            self.calls.clear();
            self.current = None;
            self.screen.clear();
            self.paused = false;
            self.cancel_drafts();
            self.finals.clear();
            if self.config.enabled {
                self.error = "Press Connect to link this ToolBox to HelpDesk.".into();
            }
        } else {
            self.connect();
        }
        self.changed();
        Ok(self.status())
    }

    /// Connects again now, so HelpDesk's welcome (and what it allows, such as transcription) is
    /// read afresh. Calls resume on the new connection as after any dropped one.
    pub fn reconnect(&mut self) -> Status {
        if self.config.enabled && !self.config.url.is_empty() && !self.config.token.is_empty() {
            self.speech = None;
            self.disconnect();
            self.auth_failed = false;
            self.attempt = 0;
            self.connect();
            self.changed();
        }
        self.status()
    }

    /// The socket for `conn` is open: say hello, resuming after the last ack.
    pub fn opened(&mut self, conn: u64, now: u64) {
        if self.socket != Some(Socket::Opening(conn)) {
            return;
        }
        self.socket = Some(Socket::Open(conn));
        self.ping_at = Some(now + WELCOME_WITHIN);
        let hello = Outgoing::Hello {
            agent: self.config.agent.clone(),
            client: format!("toolbox/{}", self.version),
            token: self.config.token.clone(),
            resume: self.resume_point(),
        };
        self.effects.push(Effect::Send { conn, text: hello.to_json() });
    }

    /// The socket for `conn` closed or failed to open.
    pub fn closed(&mut self, conn: u64, now: u64) {
        if self.socket.map(Socket::conn) != Some(conn) {
            return;
        }
        self.socket = None;
        self.ping_at = None;
        if !self.config.enabled {
            return;
        }
        self.state = State::Disconnected;
        self.changed();
        self.schedule(now);
    }

    /// Any frame came in on the socket for `conn`, such as the answer to a ping.
    pub fn heard(&mut self, conn: u64, now: u64) {
        if self.socket == Some(Socket::Open(conn)) {
            self.heard_at = now;
        }
    }

    /// A text frame from the container.
    pub fn received(&mut self, conn: u64, raw: &str, now: u64) {
        self.heard(conn, now);
        if self.socket != Some(Socket::Open(conn)) {
            return;
        }
        let Ok(Value::Object(message)) = serde_json::from_str::<Value>(raw) else { return };
        let text = |key: &str| message.get(key).and_then(Value::as_str);
        match text("type") {
            Some("welcome") => {
                // The server knows the agent from the key, so a freshly pasted key learns it here.
                if let Some(agent) = text("agent").filter(|a| !a.is_empty()) {
                    self.config.agent = clip(agent, 64);
                }
                self.speech = message.get("speech").and_then(|offer| SpeechOffer::deserialize(offer).ok());
                self.state = State::Connected;
                self.ping_at = Some(now + PING_EVERY);
                self.attempt = 0;
                self.error.clear();
                let queued: Vec<Outgoing> =
                    self.calls.iter().flat_map(|(_, call)| call.unacked.iter().cloned()).collect();
                for message in &queued {
                    self.transmit(message);
                }
            }
            Some("ack") => {
                let seq = message.get("seq").and_then(|v| v.as_i64().or_else(|| v.as_f64().filter(|f| f.fract() == 0.0).map(|f| f as i64)));
                let (Some(id), Some(seq)) = (text("call"), seq) else { return };
                let id = id.to_string();
                let Some(call) = self.call_mut(&id) else { return };
                let top = call.seq;
                call.acked = call.acked.max((seq.max(0) as u64).min(top));
                let acked = call.acked;
                call.unacked.retain(|m| m.seq().unwrap_or(0) > acked);
                if call.ended && call.unacked.is_empty() {
                    self.remove_call(&id);
                }
            }
            Some("screen") => {
                let url = text("url").unwrap_or("");
                let is_web = url.get(..7).is_some_and(|p| p.eq_ignore_ascii_case("http://"))
                    || url.get(..8).is_some_and(|p| p.eq_ignore_ascii_case("https://"));
                if text("call") != self.current.as_deref() || self.current.is_none() || !is_web {
                    return;
                }
                self.screen = clip(url, 2000);
            }
            Some("glossary") => {
                let Some(Value::Array(items)) = message.get("terms") else { return };
                let mut terms: Vec<String> = Vec::new();
                for term in items.iter().filter_map(Value::as_str) {
                    let term: String = term.chars().map(|c| if (c as u32) < 0x20 { ' ' } else { c }).collect();
                    let term = term.trim();
                    if !term.is_empty() && term.chars().count() <= 60 && !terms.iter().any(|t| t == term) {
                        terms.push(term.to_string());
                    }
                }
                terms.truncate(200);
                self.effects.push(Effect::Glossary(terms));
            }
            Some(kind @ ("demo.start" | "demo.stop")) => {
                self.effects.push(Effect::Demo(kind == "demo.start"));
                return;
            }
            Some("error") => {
                let detail = text("message").filter(|m| !m.is_empty()).or(text("code")).unwrap_or("");
                self.error = clip(detail, 300);
                if text("code") == Some("auth") {
                    self.error = "This ToolBox was disconnected in HelpDesk. Press Connect to pair it again.".into();
                    self.auth_failed = true;
                    self.state = State::Disconnected;
                    self.disconnect();
                }
            }
            _ => return,
        }
        self.changed();
    }

    /// Runs what is due: a reconnect and throttled drafts.
    pub fn tick(&mut self, now: u64) {
        if self.retry_at.is_some_and(|at| at <= now) {
            self.retry_at = None;
            self.connect();
        }
        if self.ping_at.is_some_and(|at| at <= now)
            && let Some(Socket::Open(conn)) = self.socket
        {
            if self.state != State::Connected || now.saturating_sub(self.heard_at) >= SILENCE {
                // What was not acknowledged goes out again on the next connection.
                self.effects.push(Effect::Close { conn });
                self.closed(conn, now);
            } else {
                self.effects.push(Effect::Ping { conn });
                // The last one before the silence is long enough comes in time to notice it.
                self.ping_at = Some((now + PING_EVERY).min((self.heard_at + SILENCE).max(now + 1)));
            }
        }
        let due: Vec<Channel> =
            self.drafts.iter().filter(|(_, slot)| slot.due.is_some_and(|at| at <= now)).map(|(c, _)| *c).collect();
        for channel in due {
            let Some(slot) = self.drafts.get_mut(&channel) else { continue };
            slot.due = None;
            let Some(queued) = slot.pending.take() else { continue };
            if self.finals.contains(&queued.id) || self.current.is_none() {
                continue;
            }
            slot.last = Some(now);
            self.emit(|call, seq| Outgoing::UtteranceDraft { call, seq, id: queued.id, channel, text: queued.text });
        }
    }

    /// Starts a call and returns its id, or `None` while the link is off.
    pub fn start_call(&mut self, start: CallStart, now: u64) -> Option<String> {
        if self.state == State::Off {
            return None;
        }
        if self.current.is_some() {
            self.end_call(now);
        }
        let id = (self.new_call_id)();
        self.current = Some(id.clone());
        self.calls.push((id.clone(), CallLog::default()));
        self.paused = false;
        self.screen.clear();
        self.finals.clear();
        self.cancel_drafts();
        let mut channels = Vec::new();
        for channel in start.channels.iter().filter_map(|c| Channel::parse(c)) {
            channels.push(channel);
        }
        let meta = CallMeta {
            lang: clip(&start.lang, 8),
            channels,
            device: (!start.device.is_empty()).then(|| clip(&start.device, 200)),
            number: (!start.number.is_empty()).then(|| clip(&start.number, 32)),
            sample: start.sample,
            demo: start.demo,
        };
        let at = iso_time(now);
        self.emit(|call, seq| Outgoing::CallStart { call, seq, at, meta });
        self.changed();
        Some(id)
    }

    /// Live text. At most one draft per channel per second; the newest text waits for the gap and
    /// a final for the same id cancels it.
    pub fn draft(&mut self, id: &str, channel: &str, text: &str, now: u64) {
        let Some(channel) = Channel::parse(channel) else { return };
        if self.current.is_none() || text.is_empty() || self.finals.contains(id) {
            return;
        }
        let message = DraftText { id: clip(id, 64), text: clip(text, 20000) };
        let slot = self.drafts.entry(channel).or_default();
        let ready = slot.last.is_none_or(|last| last + DRAFT_GAP <= now);
        if ready && slot.due.is_none() {
            slot.last = Some(now);
            self.emit(|call, seq| Outgoing::UtteranceDraft { call, seq, id: message.id, channel, text: message.text });
            return;
        }
        slot.pending = Some(message);
        if slot.due.is_none() {
            slot.due = Some(slot.last.map_or(now, |last| (last + DRAFT_GAP).max(now)));
        }
    }

    /// A finished line. Sent once per id; returns false for a repeat or an unknown channel.
    pub fn final_line(&mut self, line: FinalLine) -> bool {
        let Some(channel) = Channel::parse(&line.channel) else { return false };
        if self.current.is_none() || self.finals.contains(&line.id) {
            return false;
        }
        self.finals.insert(line.id.clone());
        if let Some(slot) = self.drafts.get_mut(&channel)
            && slot.pending.as_ref().is_some_and(|p| p.id == line.id)
        {
            slot.pending = None;
        }
        let speaker = clip(&line.speaker, 50);
        let speaker = if speaker.is_empty() { channel.as_str().to_string() } else { speaker };
        let finite = |v: f64| if v.is_finite() { v.max(0.0) } else { 0.0 };
        self.emit(|call, seq| Outgoing::UtteranceFinal {
            call,
            seq,
            id: clip(&line.id, 64),
            channel,
            speaker,
            t0: finite(line.t0),
            t1: finite(line.t1),
            text: clip(&line.text, 20000),
        });
        true
    }

    pub fn rename(&mut self, from: &str, to: &str) {
        if self.current.is_some() && !from.is_empty() && !to.is_empty() && from != to {
            let (from, to) = (clip(from, 50), clip(to, 50));
            self.emit(|call, seq| Outgoing::SpeakerRename { call, seq, from, to });
        }
    }

    /// Pause AI. Sends only on a change during a call.
    pub fn pause_ai(&mut self, on: bool) -> Status {
        if self.current.is_none() || self.paused == on {
            return self.status();
        }
        self.paused = on;
        self.emit(|call, seq| Outgoing::CallPauseAi { call, seq, on });
        self.changed();
        self.status()
    }

    /// Answers a demo.start that doesn't lead to a call. Not kept: HelpDesk asks again on a new
    /// connection if it still waits.
    pub fn refuse_demo(&mut self, reason: DemoRefusal) {
        self.transmit(&Outgoing::DemoRefused { reason });
    }

    pub fn end_call(&mut self, now: u64) {
        let Some(current) = self.current.clone() else { return };
        self.cancel_drafts();
        let at = iso_time(now);
        self.emit(|call, seq| Outgoing::CallEnd { call, seq, at });
        if let Some(call) = self.call_mut(&current) {
            call.ended = true;
            if call.unacked.is_empty() {
                self.remove_call(&current);
            }
        }
        self.current = None;
        self.paused = false;
        self.changed();
    }

    /// Stops for good: no reconnects, no more drafts.
    pub fn close(&mut self) {
        self.config.enabled = false;
        self.disconnect();
        self.cancel_drafts();
    }
}
