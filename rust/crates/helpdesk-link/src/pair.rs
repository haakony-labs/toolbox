//! Connecting to HelpDesk from one field, ported from desktop/app/helpdesk-pair.cjs: an address
//! starts pairing in the browser, a key line is saved at once. The HTTP side is HelpDesk's
//! /api/pair/start and /api/pair/poll (docs/toolbox-pairing.md in HelpDesk).

use std::time::{Duration, Instant};

use serde_json::{Value, json};
use tokio::sync::watch;
use url::Url;

use crate::address::{Checked, check_url, private_host};

const BAD: &str = "Enter the HelpDesk address, such as helpdesk.example or 192.168.1.10:8700.";
const EXPIRED: &str = "The code ran out. Press Connect to try again.";
pub const CANCELLED: &str = "Cancelled.";

/// What the field holds. `token` is set for a key line, or a bare key when an address is saved.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Target {
    pub base: String,
    pub token: String,
}

/// The code to show while the agent approves the pairing in the browser.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Code {
    pub code: String,
    pub url: String,
}

/// What an approved pairing returns.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Found {
    pub token: String,
    pub agent: String,
    pub name: String,
}

fn is_key(text: &str) -> bool {
    let Some(rest) = text.strip_prefix("hd_") else { return false };
    (8..=500).contains(&rest.len()) && rest.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'-')
}

fn is_code(text: &str) -> bool {
    let b = text.as_bytes();
    let part = |s: &[u8]| s.iter().all(|c| c.is_ascii_uppercase() || c.is_ascii_digit());
    b.len() == 9 && b[4] == b'-' && part(&b[..4]) && part(&b[5..])
}

fn clip(value: &Value, max: usize) -> String {
    value.as_str().map(|s| s.chars().take(max).collect()).unwrap_or_default()
}

/// The link address for a base such as `http://192.168.1.235:8700`.
pub fn link_url(base: &str) -> Result<Checked, String> {
    let ws = base.strip_prefix("http").map(|rest| format!("ws{rest}")).unwrap_or_else(|| base.to_string());
    check_url(&format!("{ws}/ws/toolbox"))
}

/// The base a saved link address belongs to, for showing in the field.
pub fn base_of(url: &str) -> String {
    let Ok(u) = Url::parse(url) else { return String::new() };
    let Some(host) = u.host_str() else { return String::new() };
    let host = match u.port() {
        Some(port) => format!("{host}:{port}"),
        None => host.to_string(),
    };
    format!("{}://{host}", if u.scheme() == "wss" { "https" } else { "http" })
}

/// Reads the field: an address, a key line (address#key) or a bare key for the saved address.
pub fn parse_target(value: &str, saved: &str) -> Result<Target, String> {
    let text = value.trim();
    if text.is_empty() {
        return Err(BAD.into());
    }
    if is_key(text) {
        if saved.is_empty() {
            return Err("Paste the whole key line from HelpDesk, or enter the address first.".into());
        }
        return Ok(Target { base: saved.into(), token: text.into() });
    }
    let scheme = text.find("://").is_some_and(|at| {
        let s = &text[..at];
        s.chars().next().is_some_and(|c| c.is_ascii_alphabetic())
            && s.chars().all(|c| c.is_ascii_alphanumeric() || "+.-".contains(c))
    });
    let url = Url::parse(&if scheme { text.to_string() } else { format!("http://{text}") }).map_err(|_| BAD.to_string())?;
    let http = match url.scheme() {
        "ws" | "http" => "http",
        "wss" | "https" => "https",
        _ => return Err(BAD.into()),
    };
    let Some(hostname) = url.host_str().filter(|h| !h.is_empty()) else { return Err(BAD.into()) };
    if !url.username().is_empty() || url.password().is_some() {
        return Err("Leave the user name and password out of the address.".into());
    }
    let private = private_host(hostname);
    let secure = if scheme { http == "https" } else { !private };
    if !secure && !private {
        return Err("Use https:// for a HelpDesk outside this computer and the local network.".into());
    }
    let host = match url.port() {
        Some(port) => format!("{hostname}:{port}"),
        None => hostname.to_string(),
    };
    let base = format!("{}://{host}", if secure { "https" } else { "http" });
    let mut token = String::new();
    if let Some(fragment) = url.fragment().filter(|f| f.starts_with("hd_")) {
        token = percent_decode(fragment);
        if !is_key(&token) {
            return Err("That key is not complete. Copy the whole line again.".into());
        }
    }
    link_url(&base)?;
    Ok(Target { base, token })
}

fn percent_decode(text: &str) -> String {
    url::form_urlencoded::parse(format!("x={}", text.replace('+', "%2B")).as_bytes())
        .next()
        .map(|(_, v)| v.into_owned())
        .unwrap_or_default()
}

/// A pairing in progress. `cancel()` stops it from another task.
#[derive(Clone)]
pub struct Pairing {
    stop: watch::Sender<bool>,
}

impl Default for Pairing {
    fn default() -> Self {
        Self { stop: watch::channel(false).0 }
    }
}

impl Pairing {
    pub fn cancel(&self) {
        self.stop.send_replace(true);
    }

    /// Whether two handles belong to the same pairing.
    pub fn same(&self, other: &Pairing) -> bool {
        self.stop.same_channel(&other.stop)
    }

    /// Starts pairing and waits for the agent to approve it in the browser.
    pub async fn run(&self, base: &str, device: &str, version: &str, on_code: impl FnOnce(Code)) -> Result<Found, String> {
        self.run_paced(base, device, version, on_code, 1000).await
    }

    /// `second_ms` is how long a second of the server's interval lasts (shortened in tests).
    async fn run_paced(
        &self,
        base: &str,
        device: &str,
        version: &str,
        on_code: impl FnOnce(Code),
        second_ms: u64,
    ) -> Result<Found, String> {
        crate::tls();
        let client = reqwest::Client::builder()
            .redirect(reqwest::redirect::Policy::none())
            .timeout(Duration::from_secs(20))
            .build()
            .map_err(|e| e.to_string())?;
        let mut stop = self.stop.subscribe();
        let cancelled = |stop: &watch::Receiver<bool>| *stop.borrow();

        let device: String = device.chars().take(60).collect();
        let start = tokio::select! {
            answer = post(&client, base, "/api/pair/start", json!({ "device": device, "client": format!("toolbox/{version}") })) => answer.map_err(|f| f.message(base))?,
            _ = stop.wait_for(|s| *s) => return Err(CANCELLED.into()),
        };
        let code = start["code"].as_str().unwrap_or_default();
        let Some(device_code) = start["device_code"].as_str().filter(|_| is_code(code)) else {
            return Err("That address does not answer like HelpDesk.".into());
        };
        on_code(Code { code: code.into(), url: format!("{base}/pair?code={code}") });
        let seconds = |key: &str, default: f64, low: f64, high: f64| {
            let n = start[key].as_f64().filter(|n| *n != 0.0 && n.is_finite()).unwrap_or(default);
            Duration::from_millis((n.clamp(low, high) * second_ms as f64) as u64)
        };
        let every = seconds("interval", 2.0, 1.0, 10.0);
        let until = Instant::now() + seconds("expires_in", 600.0, 30.0, 900.0);
        loop {
            tokio::select! {
                _ = tokio::time::sleep(every) => {}
                _ = stop.wait_for(|s| *s) => return Err(CANCELLED.into()),
            }
            if cancelled(&stop) {
                return Err(CANCELLED.into());
            }
            if Instant::now() > until {
                return Err(EXPIRED.into());
            }
            let answer = tokio::select! {
                answer = post(&client, base, "/api/pair/poll", json!({ "device_code": device_code })) => answer,
                _ = stop.wait_for(|s| *s) => return Err(CANCELLED.into()),
            };
            let answer = match answer {
                Ok(answer) => answer,
                Err(Failure::Network) => continue,
                Err(Failure::Said(message)) => return Err(message),
            };
            match answer["status"].as_str() {
                Some("approved") => {
                    let token = answer["token"].as_str().unwrap_or_default();
                    if !is_key(token) {
                        return Err("HelpDesk sent a key ToolBox cannot use.".into());
                    }
                    return Ok(Found { token: token.into(), agent: clip(&answer["agent"], 64), name: clip(&answer["name"], 100) });
                }
                Some("denied") => return Err("Cancelled in the browser.".into()),
                Some("expired") => return Err(EXPIRED.into()),
                _ => {}
            }
        }
    }
}

enum Failure {
    Network,
    Said(String),
}

impl Failure {
    fn message(self, base: &str) -> String {
        match self {
            Failure::Network => format!("Could not reach HelpDesk at {base}."),
            Failure::Said(message) => message,
        }
    }
}

async fn post(client: &reqwest::Client, base: &str, path: &str, body: Value) -> Result<Value, Failure> {
    let response = client
        .post(format!("{base}{path}"))
        .header("content-type", "application/json")
        .body(body.to_string())
        .send()
        .await
        .map_err(|_| Failure::Network)?;
    let status = response.status();
    let data = response.text().await.ok().and_then(|t| serde_json::from_str::<Value>(&t).ok());
    if !status.is_success() {
        let said = data.as_ref().map(|d| clip(&d["error"], 300)).unwrap_or_default();
        return Err(Failure::Said(if said.is_empty() { format!("HelpDesk answered {}.", status.as_u16()) } else { said }));
    }
    match data {
        Some(value) if value.is_object() => Ok(value),
        _ => Err(Failure::Said("That address does not answer like HelpDesk.".into())),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::{Arc, Mutex};
    use tokio::io::{AsyncReadExt, AsyncWriteExt};
    use tokio::net::TcpListener;

    fn key() -> String {
        format!("hd_{}", "ab12".repeat(12))
    }

    #[test]
    fn the_field_takes_an_address_a_key_line_or_a_bare_key() {
        let base = |v: &str| parse_target(v, "").unwrap().base;
        assert_eq!(base("helpdesk.example"), "https://helpdesk.example");
        assert_eq!(base("helpdesk.example:8443/whatever?x=1"), "https://helpdesk.example:8443");
        assert_eq!(base("192.168.1.235:8700"), "http://192.168.1.235:8700");
        assert_eq!(base("localhost:8700"), "http://localhost:8700");
        assert_eq!(base("ws://192.168.1.235:8700/ws/toolbox"), "http://192.168.1.235:8700");
        assert_eq!(base("wss://helpdesk.example/ws/toolbox"), "https://helpdesk.example");
        assert_eq!(base("https://10.0.0.5"), "https://10.0.0.5");
        let key = key();
        assert_eq!(
            parse_target(&format!("https://helpdesk.example/pair#{key}"), "").unwrap(),
            Target { base: "https://helpdesk.example".into(), token: key.clone() }
        );
        assert_eq!(
            parse_target(&format!(" http://192.168.1.235:8700/pair#{key} "), "").unwrap(),
            Target { base: "http://192.168.1.235:8700".into(), token: key.clone() }
        );
        assert_eq!(
            parse_target(&key, "http://192.168.1.235:8700").unwrap(),
            Target { base: "http://192.168.1.235:8700".into(), token: key.clone() }
        );
        let fails = |v: &str, text: &str| assert!(parse_target(v, "").unwrap_err().contains(text), "{v}");
        fails(&key, "whole key line");
        fails("http://helpdesk.example", "https://");
        fails("https://kari:pw@helpdesk.example", "user name");
        fails("https://helpdesk.example/pair#hd_x", "not complete");
        for bad in ["", "   ", "ftp://helpdesk.example", "http://"] {
            fails(bad, "Enter the HelpDesk address");
        }
        assert_eq!(link_url("http://192.168.1.235:8700").unwrap().url, "ws://192.168.1.235:8700/ws/toolbox");
        assert_eq!(link_url("https://helpdesk.example").unwrap().url, "wss://helpdesk.example/ws/toolbox");
        assert_eq!(base_of("wss://helpdesk.example/ws/toolbox"), "https://helpdesk.example");
        assert_eq!(base_of("ws://192.168.1.235:8080/ws/toolbox"), "http://192.168.1.235:8080");
        assert_eq!(base_of(""), "");
    }

    /// A HelpDesk that answers pairing the way the real one does. `polls` lists what it answers,
    /// in order; status 0 drops the connection.
    async fn helpdesk(start: Option<(u16, String)>, polls: Vec<(u16, String)>) -> (String, Arc<Mutex<Vec<(String, Value)>>>) {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let base = format!("http://{}", listener.local_addr().unwrap());
        let seen = Arc::new(Mutex::new(Vec::new()));
        let log = seen.clone();
        tokio::spawn(async move {
            let mut polls = polls.into_iter();
            loop {
                let Ok((mut socket, _)) = listener.accept().await else { return };
                let mut raw = Vec::new();
                let mut buf = [0u8; 4096];
                let (head, body) = loop {
                    let n = socket.read(&mut buf).await.unwrap_or(0);
                    if n == 0 {
                        break (String::new(), String::new());
                    }
                    raw.extend_from_slice(&buf[..n]);
                    let text = String::from_utf8_lossy(&raw).to_string();
                    if let Some(at) = text.find("\r\n\r\n") {
                        let head = text[..at].to_string();
                        let length = head
                            .lines()
                            .find_map(|l| l.to_ascii_lowercase().strip_prefix("content-length:").map(|v| v.trim().parse::<usize>().unwrap_or(0)))
                            .unwrap_or(0);
                        if text.len() >= at + 4 + length {
                            break (head, text[at + 4..at + 4 + length].to_string());
                        }
                    }
                };
                let path = head.split(' ').nth(1).unwrap_or("").to_string();
                log.lock().unwrap().push((path.clone(), serde_json::from_str(&body).unwrap_or(Value::Null)));
                let (status, answer) = if path == "/api/pair/start" {
                    start.clone().unwrap_or((
                        200,
                        r#"{"code":"BX78-DB6U","device_code":"hd_dc","verify_url":"http://elsewhere/x","interval":2,"expires_in":600}"#.into(),
                    ))
                } else {
                    polls.next().unwrap_or((200, r#"{"status":"pending"}"#.into()))
                };
                if status == 0 {
                    continue;
                }
                let reply = format!(
                    "HTTP/1.1 {status} X\r\ncontent-type: application/json\r\ncontent-length: {}\r\nconnection: close\r\n\r\n{answer}",
                    answer.len()
                );
                let _ = socket.write_all(reply.as_bytes()).await;
            }
        });
        (base, seen)
    }

    async fn pair_fast(base: &str, pairing: &Pairing) -> (Result<Found, String>, Vec<Code>) {
        let mut codes = Vec::new();
        let found = pairing.run_paced(base, "resepsjon-pc", "0.15.0", |c| codes.push(c), 5).await;
        (found, codes)
    }

    #[tokio::test]
    async fn pairing_shows_the_code_polls_until_approved_and_returns_the_key() {
        let approved = format!(r#"{{"status":"approved","token":"{}","agent":"kari","name":"Kari Nordmann"}}"#, key());
        let (base, seen) = helpdesk(None, vec![(200, r#"{"status":"pending"}"#.into()), (0, String::new()), (200, approved)]).await;
        let (found, codes) = pair_fast(&base, &Pairing::default()).await;
        assert_eq!(found.unwrap(), Found { token: key(), agent: "kari".into(), name: "Kari Nordmann".into() });
        // The browser opens our own address, not one the server names.
        assert_eq!(codes, vec![Code { code: "BX78-DB6U".into(), url: format!("{base}/pair?code=BX78-DB6U") }]);
        let seen = seen.lock().unwrap().clone();
        assert_eq!(seen[0], ("/api/pair/start".into(), json!({ "device": "resepsjon-pc", "client": "toolbox/0.15.0" })));
        assert!(seen[1..].iter().all(|(path, body)| path == "/api/pair/poll" && *body == json!({ "device_code": "hd_dc" })));
        assert_eq!(seen.len(), 4);
    }

    #[tokio::test]
    async fn pairing_stops_on_denied_expired_a_refusal_or_cancel() {
        let fails = |start: Option<(u16, &'static str)>, polls: Vec<(u16, &'static str)>, text: &'static str| async move {
            let (base, _) = helpdesk(start.map(|(s, a)| (s, a.to_string())), polls.into_iter().map(|(s, a)| (s, a.to_string())).collect()).await;
            let error = pair_fast(&base, &Pairing::default()).await.0.unwrap_err();
            assert!(error.contains(text), "{error}");
        };
        fails(None, vec![(200, r#"{"status":"denied"}"#)], "Cancelled in the browser").await;
        fails(None, vec![(200, r#"{"status":"expired"}"#)], "ran out").await;
        fails(Some((429, r#"{"error":"For mange paringer venter. Prøv igjen om litt."}"#)), vec![], "For mange").await;
        fails(Some((200, "<html>router login</html>")), vec![], "does not answer like HelpDesk").await;
        fails(None, vec![(200, r#"{"status":"approved","token":"nope"}"#)], "cannot use").await;
        let error = pair_fast("http://127.0.0.1:9", &Pairing::default()).await.0.unwrap_err();
        assert!(error.contains("Could not reach HelpDesk"), "{error}");

        // Pending forever: the code runs out (30 s at the shortest, shortened here).
        let (base, _) = helpdesk(Some((200, r#"{"code":"BX78-DB6U","device_code":"hd_dc","interval":1,"expires_in":1}"#.into())), vec![]).await;
        let error = pair_fast(&base, &Pairing::default()).await.0.unwrap_err();
        assert!(error.contains("ran out"), "{error}");

        // Cancel while waiting for the browser: no poll is sent.
        let (base, seen) = helpdesk(None, vec![]).await;
        let pairing = Pairing::default();
        let stopper = pairing.clone();
        let error = pairing.run_paced(&base, "pc", "0", move |_| stopper.cancel(), 5).await.unwrap_err();
        assert_eq!(error, CANCELLED);
        assert_eq!(seen.lock().unwrap().len(), 1);
    }
}
