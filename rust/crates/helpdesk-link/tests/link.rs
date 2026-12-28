//! Ports of desktop/test/helpdesk-link.test.cjs. A simulated container drives the link with a manual
//! clock; one test at the end runs the real driver over a local WebSocket.

use helpdesk_link::{BACKOFF, CAP, CallStart, Config, Effect, FinalLine, Link, PING_EVERY, SILENCE, State, Status, WELCOME_WITHIN};
use helpdesk_protocol::{DemoRefusal, SCHEMA};
use serde_json::{Value, json};

const TOKEN: &str = "hd_secret_token_value";

fn validator(part: &str) -> jsonschema::Validator {
    let schema: Value = serde_json::from_str(SCHEMA).unwrap();
    jsonschema::validator_for(&json!({ "$defs": schema["$defs"], "oneOf": schema[part]["oneOf"] })).unwrap()
}

/// A container that answers hello with welcome and acks every call message unless told not to.
struct Sim {
    link: Link,
    now: u64,
    frames: Vec<Value>,
    ack: bool,
    refuse: bool,
    /// The network is gone without a word: nothing arrives, and nothing says so.
    silent: bool,
    pings: usize,
    auth_error: bool,
    open: Option<u64>,
    statuses: Vec<Status>,
    glossary: Vec<Vec<String>>,
    demo: Vec<bool>,
    outgoing: jsonschema::Validator,
}

impl Sim {
    fn new() -> Self {
        Self {
            link: Link::new("0.14.0"),
            now: 1_797_000_000_000,
            frames: Vec::new(),
            ack: true,
            refuse: false,
            silent: false,
            pings: 0,
            auth_error: false,
            open: None,
            statuses: Vec::new(),
            glossary: Vec::new(),
            demo: Vec::new(),
            outgoing: validator("toolbox_to_container"),
        }
    }

    fn config(enabled: bool) -> Config {
        Config { enabled, url: "ws://127.0.0.1:8710/ws/toolbox".into(), agent: "kari".into(), token: TOKEN.into() }
    }

    fn connected() -> Self {
        let mut sim = Self::new();
        sim.configure(true);
        assert_eq!(sim.link.status().state, State::Connected);
        sim
    }

    fn configure(&mut self, enabled: bool) {
        self.link.configure(Self::config(enabled), self.now).unwrap();
        self.pump();
    }

    fn reply(&mut self, conn: u64, message: Value) {
        self.link.received(conn, &message.to_string(), self.now);
    }

    fn pump(&mut self) {
        loop {
            let effects = self.link.take_effects();
            if effects.is_empty() {
                break;
            }
            for effect in effects {
                match effect {
                    Effect::Open { conn, .. } if self.refuse => self.link.closed(conn, self.now),
                    Effect::Open { conn, .. } => {
                        self.open = Some(conn);
                        self.link.opened(conn, self.now);
                    }
                    Effect::Send { .. } if self.silent => {}
                    Effect::Ping { conn } => {
                        self.pings += 1;
                        if !self.silent {
                            self.link.heard(conn, self.now);
                        }
                    }
                    Effect::Send { conn, text } => {
                        assert_eq!(self.open, Some(conn), "sent on a closed socket");
                        let frame: Value = serde_json::from_str(&text).unwrap();
                        assert!(self.outgoing.is_valid(&frame), "{frame}");
                        self.frames.push(frame.clone());
                        if frame["type"] == "hello" {
                            if self.auth_error {
                                self.reply(conn, json!({ "type": "error", "code": "auth", "message": "Ukjent eller tilbakekalt agent-token." }));
                                self.drop_socket();
                            } else {
                                self.reply(conn, json!({ "type": "welcome", "agent": frame["agent"] }));
                            }
                        } else if self.ack {
                            self.reply(conn, json!({ "type": "ack", "call": frame["call"], "seq": frame["seq"] }));
                        }
                    }
                    Effect::Close { conn } => {
                        if self.open == Some(conn) {
                            self.open = None;
                        }
                    }
                    Effect::Changed(status) => self.statuses.push(status),
                    Effect::Glossary(terms) => self.glossary.push(terms),
                    Effect::Demo(start) => self.demo.push(start),
                }
            }
        }
    }

    fn drop_socket(&mut self) {
        if let Some(conn) = self.open.take() {
            self.link.closed(conn, self.now);
        }
    }

    fn advance(&mut self, ms: u64) {
        self.now += ms;
        self.link.tick(self.now);
        self.pump();
    }

    fn of(&self, kind: &str) -> Vec<&Value> {
        self.frames.iter().filter(|f| f["type"] == kind).collect()
    }

    fn start(&mut self) -> String {
        let id = self.link.start_call(CallStart::default(), self.now).unwrap();
        self.pump();
        id
    }

    fn line(&mut self, id: &str, channel: &str, speaker: &str, t0: f64, t1: f64, text: &str) -> bool {
        let sent = self.link.final_line(FinalLine {
            id: id.into(),
            channel: channel.into(),
            speaker: speaker.into(),
            t0,
            t1,
            text: text.into(),
        });
        self.pump();
        sent
    }

    fn draft(&mut self, id: &str, channel: &str, text: &str) {
        self.link.draft(id, channel, text, self.now);
        self.pump();
    }
}

#[test]
fn hello_carries_agent_client_and_token_and_acks_clear_the_buffer() {
    let mut sim = Sim::connected();
    assert_eq!(sim.frames[0], json!({ "type": "hello", "agent": "kari", "client": "toolbox/0.14.0", "token": TOKEN }));
    let start = CallStart { lang: "no".into(), device: "Jabra Link 380".into(), ..CallStart::default() };
    let call = sim.link.start_call(start, sim.now).unwrap();
    assert!(call.starts_with("c_") && call.len() == 14 && call[2..].chars().all(|c| c.is_ascii_hexdigit()), "{call}");
    sim.pump();
    sim.line("u1", "caller", "Person 1", 1.5, 3.0, "Hei");
    assert_eq!(sim.of("utterance.final").len(), 1);
    assert_eq!(sim.link.status().pending, 0);
    let start = sim.of("call.start")[0].clone();
    assert_eq!(start["meta"], json!({ "lang": "no", "channels": ["agent", "caller"], "device": "Jabra Link 380" }));
    assert!(humantime::parse_rfc3339(start["at"].as_str().unwrap()).is_ok());
}

#[test]
fn only_a_sample_call_carries_a_number() {
    let mut sim = Sim::connected();
    let sample = CallStart { number: "+47 68 05 00 01".into(), sample: true, ..CallStart::default() };
    sim.link.start_call(sample, sim.now).unwrap();
    sim.pump();
    sim.start();
    let starts = sim.of("call.start");
    assert_eq!(starts[0]["meta"], json!({ "lang": "auto", "channels": ["agent", "caller"], "number": "+47 68 05 00 01", "sample": true }));
    assert_eq!(starts[1]["meta"], json!({ "lang": "auto", "channels": ["agent", "caller"] }));
}

#[test]
fn sequence_numbers_rise_by_one_per_call_message_in_order() {
    let mut sim = Sim::connected();
    sim.start();
    sim.draft("u1", "agent", "Kundeservice");
    sim.line("u1", "agent", "Me", 0.0, 2.0, "Kundeservice, hei.");
    sim.link.rename("Person 1", "Kari");
    sim.link.pause_ai(true);
    sim.link.end_call(sim.now);
    sim.pump();
    let messages: Vec<&Value> = sim.frames.iter().skip(1).collect();
    let kinds: Vec<&str> = messages.iter().map(|m| m["type"].as_str().unwrap()).collect();
    assert_eq!(kinds, ["call.start", "utterance.draft", "utterance.final", "speaker.rename", "call.pause_ai", "call.end"]);
    let seqs: Vec<u64> = messages.iter().map(|m| m["seq"].as_u64().unwrap()).collect();
    assert_eq!(seqs, [1, 2, 3, 4, 5, 6]);
    assert!(messages.iter().all(|m| m["call"] == messages[0]["call"]));
    let first = messages[0]["call"].clone();
    let next = sim.start();
    assert_ne!(json!(next), first);
    assert_eq!(sim.of("call.start")[1]["seq"], 1);
}

#[test]
fn after_a_reconnect_hello_resumes_after_the_last_ack_and_unacked_messages_are_resent() {
    let mut sim = Sim::connected();
    let call = sim.start();
    sim.ack = false;
    sim.line("u1", "caller", "Person 1", 0.0, 1.0, "En");
    sim.line("u2", "agent", "Me", 1.0, 2.0, "To");
    assert_eq!(sim.of("utterance.final").len(), 2);
    sim.ack = true;
    sim.drop_socket();
    sim.pump();
    assert_eq!(sim.statuses.last().unwrap().state, State::Disconnected);
    sim.line("u3", "caller", "Person 1", 2.0, 3.0, "Tre");
    assert_eq!(sim.link.status().pending, 3);
    assert_eq!(sim.link.next_deadline(), Some(sim.now + BACKOFF[0]));
    sim.advance(BACKOFF[0]);
    assert_eq!(sim.of("hello").len(), 2);
    assert_eq!(sim.of("hello")[1]["resume"], json!({ "call": call, "after": 1 }));
    let resent: Vec<u64> = sim.of("utterance.final")[2..].iter().map(|m| m["seq"].as_u64().unwrap()).collect();
    assert_eq!(resent, [2, 3, 4]);
    assert_eq!(sim.link.status().pending, 0);
}

#[test]
fn a_network_that_goes_silent_is_noticed_and_the_call_goes_on_afterwards() {
    let mut sim = Sim::connected();
    let call = sim.start();
    // Quiet but alive: pinged every ten seconds, for an hour.
    for _ in 0..360 {
        sim.advance(PING_EVERY);
    }
    assert_eq!((sim.link.status().state, sim.pings), (State::Connected, 360));
    sim.silent = true;
    sim.line("u1", "caller", "Person 1", 0.0, 1.0, "En");
    let (start, mut longest) = (sim.now, 0);
    while sim.link.status().state == State::Connected {
        let wait = sim.link.next_deadline().unwrap() - sim.now;
        longest = longest.max(wait);
        sim.advance(wait);
        assert!(sim.now - start <= SILENCE, "still connected after {} ms", sim.now - start);
    }
    assert!(sim.now - start == SILENCE && longest <= PING_EVERY);
    assert_eq!((sim.open, sim.link.status().pending), (None, 1));
    // Back again: the line that got lost arrives, and nothing twice.
    sim.silent = false;
    sim.advance(BACKOFF[0]);
    assert_eq!(sim.link.status().state, State::Connected);
    assert_eq!(sim.of("hello")[1]["resume"], json!({ "call": call, "after": 1 }));
    assert_eq!((sim.of("utterance.final").len(), sim.link.status().pending), (1, 0));
}

#[test]
fn a_hello_without_an_answer_is_given_up_without_a_ping() {
    let mut sim = Sim::new();
    sim.silent = true;
    sim.configure(true);
    assert_eq!(sim.link.next_deadline(), Some(sim.now + WELCOME_WITHIN));
    sim.advance(WELCOME_WITHIN);
    assert_eq!((sim.link.status().state, sim.pings), (State::Disconnected, 0));
    sim.silent = false;
    sim.advance(BACKOFF[0]);
    assert_eq!(sim.link.status().state, State::Connected);
}

#[test]
fn waking_a_pc_that_slept_connects_again_at_once() {
    let mut sim = Sim::connected();
    sim.advance(8 * 3600 * 1000);
    assert_eq!(sim.link.status().state, State::Disconnected);
    sim.advance(BACKOFF[0]);
    assert_eq!(sim.link.status().state, State::Connected);
}

#[test]
fn reconnect_delays_back_off_1_2_5_10_and_30_seconds() {
    let mut sim = Sim::new();
    sim.refuse = true;
    sim.configure(true);
    let mut delays = Vec::new();
    for _ in 0..6 {
        let wait = sim.link.next_deadline().unwrap() - sim.now;
        delays.push(wait);
        sim.advance(wait);
    }
    assert_eq!(delays, [1000, 2000, 5000, 10000, 30000, 30000]);
}

#[test]
fn nothing_is_sent_or_kept_while_the_switch_is_off() {
    let mut sim = Sim::new();
    sim.configure(false);
    assert_eq!(sim.link.start_call(CallStart::default(), sim.now), None);
    assert!(!sim.line("u1", "caller", "Person 1", 0.0, 1.0, "Hemmelig"));
    assert!(sim.frames.is_empty());
    assert_eq!(sim.link.status().state, State::Off);

    let mut live = Sim::connected();
    live.start();
    live.configure(false);
    live.line("u1", "caller", "Person 1", 0.0, 1.0, "Etter av");
    live.configure(true);
    assert_eq!(live.link.status().state, State::Connected);
    assert!(live.of("utterance.final").is_empty());
    assert!(live.of("hello").last().unwrap().get("resume").is_none());
}

#[test]
fn drafts_are_throttled_to_one_a_second_per_channel_keeping_the_newest_text() {
    let mut sim = Sim::connected();
    sim.start();
    sim.draft("u1", "caller", "men");
    sim.draft("u1", "caller", "men det");
    sim.draft("u1", "caller", "men det er");
    sim.draft("u2", "agent", "ja");
    assert_eq!(sim.of("utterance.draft").len(), 2);
    sim.advance(400);
    assert_eq!(sim.of("utterance.draft").len(), 2);
    sim.advance(600);
    let drafts: Vec<(String, String)> = sim
        .of("utterance.draft")
        .iter()
        .map(|d| (d["channel"].as_str().unwrap().into(), d["text"].as_str().unwrap().into()))
        .collect();
    let expected = [("caller", "men"), ("agent", "ja"), ("caller", "men det er")].map(|(c, t)| (c.to_string(), t.to_string()));
    assert_eq!(drafts, expected);
    // A pending draft is dropped once its final is sent, and later drafts for that id are ignored.
    sim.draft("u1", "caller", "men det er hytta");
    sim.line("u1", "caller", "Person 1", 0.0, 2.0, "Men det er hytta.");
    sim.advance(1000);
    sim.draft("u1", "caller", "stale");
    assert_eq!(sim.of("utterance.final").len(), 1);
    assert_eq!(sim.of("utterance.draft").len(), 3);
}

#[test]
fn a_final_is_sent_once_per_id_with_the_draft_id() {
    let mut sim = Sim::connected();
    sim.start();
    sim.draft("u7", "caller", "nettleia");
    assert!(sim.line("u7", "caller", "Person 1", 3.2, 6.9, "Nettleia kommer fra nettselskapet."));
    assert!(!sim.line("u7", "caller", "Person 1", 3.2, 6.9, "Nettleia kommer fra nettselskapet."));
    sim.link.end_call(sim.now);
    sim.pump();
    let finals = sim.of("utterance.final");
    assert_eq!(finals.len(), 1);
    assert_eq!(finals[0]["id"], sim.of("utterance.draft")[0]["id"]);
    assert_eq!((finals[0]["t0"].clone(), finals[0]["t1"].clone(), finals[0]["speaker"].clone()), (json!(3.2), json!(6.9), json!("Person 1")));
}

#[test]
fn pause_ai_sends_call_pause_ai_only_on_a_change() {
    let mut sim = Sim::connected();
    assert!(!sim.link.pause_ai(true).paused);
    sim.start();
    assert!(sim.link.pause_ai(true).paused);
    sim.link.pause_ai(true);
    sim.link.pause_ai(false);
    sim.link.end_call(sim.now);
    sim.pump();
    let toggles: Vec<bool> = sim.of("call.pause_ai").iter().map(|m| m["on"].as_bool().unwrap()).collect();
    assert_eq!(toggles, [true, false]);
    sim.start();
    assert!(!sim.link.status().paused);
}

#[test]
fn each_change_has_a_newer_revision() {
    let mut sim = Sim::new();
    let before = sim.link.status().revision;
    sim.configure(true);
    let connected = sim.link.status();
    assert_eq!(connected.state, State::Connected);
    assert!(connected.revision > before);
    assert!(sim.link.reconnect().revision > connected.revision);
}

#[test]
fn an_auth_error_stops_reconnecting_and_shows_the_message() {
    let mut sim = Sim::new();
    sim.auth_error = true;
    sim.configure(true);
    assert_eq!(sim.link.next_deadline(), None);
    let status = sim.link.status();
    assert_eq!(status.state, State::Disconnected);
    assert!(status.error.contains("disconnected in HelpDesk. Press Connect"), "{}", status.error);
    assert!(status.refused, "the screens ask to sign in again");
    assert_eq!(sim.of("hello").len(), 1);
    // Trying again clears it until HelpDesk answers.
    sim.auth_error = false;
    sim.link.reconnect();
    assert!(!sim.link.status().refused);
}

#[test]
fn frames_carry_no_token_outside_hello_and_no_unknown_channels() {
    let mut sim = Sim::connected();
    sim.start();
    sim.draft("u1", "caller", "hei");
    sim.line("u1", "caller", "Person 1", 0.0, 1.0, "Hei.");
    assert!(!sim.line("u2", "phone", "X", 0.0, 1.0, "wrong channel"));
    sim.link.end_call(sim.now);
    sim.pump();
    for frame in &sim.frames {
        if frame["type"] != "hello" {
            assert!(!frame.to_string().contains(TOKEN), "token outside hello");
        }
    }
    assert!(!sim.of("utterance.final").iter().any(|f| f["channel"] == "phone"));
}

#[test]
fn screen_and_glossary_from_the_container() {
    let mut sim = Sim::connected();
    let call = sim.start();
    let conn = sim.open.unwrap();
    sim.reply(conn, json!({ "type": "screen", "call": "c_other0", "url": "https://helpdesk.lan/call/c_other0" }));
    sim.reply(conn, json!({ "type": "screen", "call": call, "url": format!("https://helpdesk.lan/call/{call}") }));
    sim.reply(conn, json!({ "type": "glossary", "terms": ["Norgespris", "spotpris", "Norgespris", "Elhub", "KID-nummer", 7, " \u{1}Elhub "] }));
    sim.pump();
    assert_eq!(sim.link.status().screen, format!("https://helpdesk.lan/call/{call}"));
    assert_eq!(sim.glossary, [vec!["Norgespris", "spotpris", "Elhub", "KID-nummer"]]);
}

#[test]
fn a_demo_is_asked_for_refused_or_started_as_a_call() {
    let mut sim = Sim::connected();
    let conn = sim.open.unwrap();
    let revision = sim.link.status().revision;
    sim.reply(conn, json!({ "type": "demo.start" }));
    sim.reply(conn, json!({ "type": "demo.stop", "later": "fields are ignored" }));
    sim.reply(conn, json!({ "type": "demo.start" }));
    sim.pump();
    assert_eq!(sim.demo, [true, false, true]);
    assert_eq!(sim.link.status().revision, revision, "the status is as it was");
    sim.link.refuse_demo(DemoRefusal::Asking);
    sim.pump();
    assert_eq!(sim.frames.last().unwrap(), &json!({ "type": "demo.refused", "reason": "asking" }));
    let start = CallStart { lang: "no".into(), channels: vec!["agent".into()], demo: true, ..CallStart::default() };
    sim.link.start_call(start, sim.now).unwrap();
    sim.pump();
    assert_eq!(sim.of("call.start")[0]["meta"], json!({ "lang": "no", "channels": ["agent"], "demo": true }));
    // Not kept for later: HelpDesk asks again when the link is back.
    sim.refuse = true;
    sim.drop_socket();
    sim.link.refuse_demo(DemoRefusal::Failed);
    sim.refuse = false;
    sim.advance(BACKOFF[0]);
    assert_eq!(sim.link.status().state, State::Connected);
    assert_eq!(sim.of("demo.refused").len(), 1);
}

#[test]
fn unacked_messages_are_capped_per_call() {
    let mut sim = Sim::connected();
    sim.start();
    sim.drop_socket();
    sim.pump();
    for i in 0..CAP + 10 {
        sim.link.final_line(FinalLine { id: format!("u{i}"), channel: "caller".into(), text: "x".into(), ..FinalLine::default() });
    }
    assert_eq!(sim.link.status().pending, CAP);
}

#[test]
fn a_bad_address_is_refused_and_nothing_changes() {
    let mut sim = Sim::connected();
    let config = Config { url: "ws://helpdesk.example.com/ws".into(), ..Sim::config(true) };
    assert!(sim.link.configure(config, sim.now).is_err());
    assert_eq!(sim.link.status().state, State::Connected);
}

mod over_a_socket {
    use super::*;
    use futures_util::{SinkExt, StreamExt};
    use helpdesk_link::{Event, LinkHandle, test_connection};
    use std::sync::{Arc, Mutex};
    use tokio::net::TcpListener;
    use tokio_tungstenite::tungstenite::Message;

    /// A local container on a random port: welcome on hello, ack on everything else.
    async fn container(refuse: bool) -> (String, Arc<Mutex<Vec<Value>>>) {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let url = format!("ws://{}/ws/toolbox", listener.local_addr().unwrap());
        let frames = Arc::new(Mutex::new(Vec::new()));
        let seen = frames.clone();
        tokio::spawn(async move {
            let outgoing = validator("toolbox_to_container");
            while let Ok((stream, _)) = listener.accept().await {
                let mut ws = tokio_tungstenite::accept_async(stream).await.unwrap();
                while let Some(Ok(message)) = ws.next().await {
                    let Message::Text(text) = message else { continue };
                    let frame: Value = serde_json::from_str(text.as_str()).unwrap();
                    assert!(outgoing.is_valid(&frame), "{frame}");
                    seen.lock().unwrap().push(frame.clone());
                    let reply = if refuse {
                        json!({ "type": "error", "code": "auth", "message": "Nei" })
                    } else if frame["type"] == "hello" {
                        json!({ "type": "welcome", "agent": frame["agent"] })
                    } else {
                        json!({ "type": "ack", "call": frame["call"], "seq": frame["seq"] })
                    };
                    ws.send(Message::text(reply.to_string())).await.unwrap();
                }
            }
        });
        (url, frames)
    }

    async fn until(check: impl Fn() -> bool) {
        for _ in 0..200 {
            if check() {
                return;
            }
            tokio::time::sleep(std::time::Duration::from_millis(10)).await;
        }
        panic!("timed out");
    }

    #[tokio::test]
    async fn a_call_reaches_the_container_and_is_acked() {
        let (url, frames) = container(false).await;
        let statuses = Arc::new(Mutex::new(Vec::<Status>::new()));
        let seen = statuses.clone();
        let link = LinkHandle::spawn("0.15.0", move |event| {
            if let Event::Status(status) = event {
                seen.lock().unwrap().push(status);
            }
        });
        link.configure(Config { enabled: true, url, agent: "kari".into(), token: TOKEN.into() }).await.unwrap();
        until(|| statuses.lock().unwrap().iter().any(|s| s.state == State::Connected)).await;
        link.start_call(CallStart::default()).await.unwrap();
        link.final_line(FinalLine { id: "u1".into(), channel: "caller".into(), speaker: "Person 1".into(), t0: 0.0, t1: 1.0, text: "Hei".into() });
        link.end_call();
        until(|| frames.lock().unwrap().iter().any(|f| f["type"] == "call.end")).await;
        let kinds: Vec<String> = frames.lock().unwrap().iter().map(|f| f["type"].as_str().unwrap().to_string()).collect();
        assert_eq!(kinds, ["hello", "call.start", "utterance.final", "call.end"]);
    }

    #[tokio::test]
    async fn closing_waits_for_the_last_words_but_not_for_long() {
        let (url, frames) = container(false).await;
        let link = LinkHandle::spawn("0.15.0", |_| {});
        let long = std::time::Duration::from_secs(5);
        // Without a connection there is nothing to wait for.
        let start = std::time::Instant::now();
        link.settle(long).await;
        link.configure(Config { enabled: true, url, agent: "kari".into(), token: TOKEN.into() }).await.unwrap();
        while link.status().await.state != State::Connected {
            tokio::time::sleep(std::time::Duration::from_millis(5)).await;
        }
        link.start_call(CallStart::default()).await.unwrap();
        for n in 0..50 {
            link.final_line(FinalLine { id: format!("u{n}"), channel: "caller".into(), speaker: "Person 1".into(), t0: 0.0, t1: 1.0, text: "Hei".into() });
        }
        link.end_call();
        link.settle(long).await;
        assert_eq!(frames.lock().unwrap().last().unwrap()["type"], "call.end");
        assert_eq!(link.status().await.pending, 0);
        assert!(start.elapsed() < long);
    }

    #[tokio::test]
    async fn the_connection_test_reports_the_agent_or_the_refusal() {
        let (url, _) = container(false).await;
        assert_eq!(test_connection(&url, "kari", TOKEN, "0.15.0").await, Ok("kari".to_string()));
        let (refusing, _) = container(true).await;
        assert_eq!(test_connection(&refusing, "kari", "x", "0.15.0").await, Err("Nei".to_string()));
    }
}

// wss:// needs a TLS crypto provider: a server that drops the handshake is an error, not a panic.
#[tokio::test]
async fn wss_failure_is_an_error() {
    let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    tokio::spawn(async move {
        while let Ok((socket, _)) = listener.accept().await {
            drop(socket);
        }
    });
    let answer = helpdesk_link::test_connection(&format!("wss://localhost:{port}/ws/toolbox"), "kari", "hd_token", "0").await;
    assert_eq!(answer.unwrap_err(), "Could not connect to the server.");
}

#[test]
fn welcome_says_where_audio_may_be_transcribed() {
    let mut sim = Sim::connected();
    let conn = sim.open.unwrap();
    assert_eq!(sim.link.status().speech, None, "an older HelpDesk offers nothing");
    sim.reply(conn, json!({ "type": "welcome", "agent": "kari", "speech": { "key": "abc=", "engines": ["server", "later"], "extra": 1 } }));
    let offer = sim.link.status().speech.unwrap();
    assert_eq!((offer.key.as_str(), offer.engines), ("abc=", vec!["server".to_string(), "later".to_string()]));
    sim.reply(conn, json!({ "type": "welcome", "agent": "kari", "speech": "nonsense" }));
    assert_eq!(sim.link.status().state, State::Connected, "a broken offer never breaks the link");
    assert_eq!(sim.link.status().speech, None);
}

#[test]
fn reconnect_reads_the_welcome_again_and_resumes_the_call() {
    let mut sim = Sim::connected();
    let call = sim.start();
    sim.line("u1", "caller", "Person 1", 0.0, 1.0, "En");
    sim.link.reconnect();
    sim.pump();
    assert_eq!(sim.link.status().state, State::Connected);
    assert_eq!(sim.of("hello").len(), 2);
    assert_eq!(sim.of("hello")[1]["resume"]["call"], json!(call));
    sim.line("u2", "agent", "Me", 1.0, 2.0, "To");
    assert_eq!(sim.link.status().pending, 0);
}
