//! Runs a [`Link`] over a real WebSocket on a Tokio task.

use std::time::{Duration, SystemTime, UNIX_EPOCH};

use futures_util::{SinkExt, StreamExt};
use tokio::net::TcpStream;
use tokio::sync::mpsc;
use tokio::time::{Instant, sleep_until};
use tokio_tungstenite::tungstenite::Message;
use tokio_tungstenite::{MaybeTlsStream, WebSocketStream, connect_async};

use helpdesk_protocol::DemoRefusal;

use crate::address::check_url;
use crate::link::{CallStart, Config, Effect, FinalLine, Link, State, Status};

type Socket = WebSocketStream<MaybeTlsStream<TcpStream>>;

/// A server that hasn't answered by now counts as gone; the system's own limit is minutes.
const CONNECT_WITHIN: Duration = Duration::from_secs(10);

/// Sending only hands text to the system, so this long means that the network takes no more.
const SEND_WITHIN: Duration = Duration::from_secs(5);
const CLOSE_WITHIN: Duration = Duration::from_secs(1);

/// Whether the frame could be handed over.
async fn sent(ws: &mut Socket, message: Message) -> bool {
    tokio::time::timeout(SEND_WITHIN, ws.send(message)).await.is_ok_and(|result| result.is_ok())
}

/// What the link reports to the app.
#[derive(Debug, Clone, PartialEq)]
pub enum Event {
    Status(Status),
    Glossary(Vec<String>),
    /// HelpDesk asks for a demo conversation (true) or ends it (false).
    Demo(bool),
}

enum Command {
    Configure(Config, tokio::sync::oneshot::Sender<Result<Status, String>>),
    StartCall(CallStart, tokio::sync::oneshot::Sender<Option<String>>),
    Draft { id: String, channel: String, text: String },
    Final(FinalLine),
    Rename(String, String),
    PauseAi(bool),
    RefuseDemo(DemoRefusal),
    EndCall,
    Status(tokio::sync::oneshot::Sender<Status>),
    Reconnect(tokio::sync::oneshot::Sender<Status>),
}

fn now_ms() -> u64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_millis() as u64)
}

/// A handle to the link task. Dropping every handle stops the task and closes the socket.
#[derive(Clone)]
pub struct LinkHandle {
    commands: mpsc::UnboundedSender<Command>,
}

impl LinkHandle {
    /// Starts the link task on the current Tokio runtime. `events` gets every status change and glossary.
    pub fn spawn(version: &str, events: impl Fn(Event) + Send + 'static) -> Self {
        let (commands, receiver) = mpsc::unbounded_channel();
        tokio::spawn(run(Link::new(version), receiver, events));
        Self { commands }
    }

    pub async fn configure(&self, config: Config) -> Result<Status, String> {
        let (reply, answer) = tokio::sync::oneshot::channel();
        let _ = self.commands.send(Command::Configure(config, reply));
        answer.await.map_err(|_| "The HelpDesk link stopped.".to_string())?
    }

    pub async fn start_call(&self, start: CallStart) -> Option<String> {
        let (reply, answer) = tokio::sync::oneshot::channel();
        let _ = self.commands.send(Command::StartCall(start, reply));
        answer.await.ok().flatten()
    }

    pub fn draft(&self, id: &str, channel: &str, text: &str) {
        let _ = self.commands.send(Command::Draft { id: id.into(), channel: channel.into(), text: text.into() });
    }

    pub fn final_line(&self, line: FinalLine) {
        let _ = self.commands.send(Command::Final(line));
    }

    pub fn rename(&self, from: &str, to: &str) {
        let _ = self.commands.send(Command::Rename(from.into(), to.into()));
    }

    pub fn pause_ai(&self, on: bool) {
        let _ = self.commands.send(Command::PauseAi(on));
    }

    /// Why the demo HelpDesk asked for doesn't start (yet).
    pub fn refuse_demo(&self, reason: DemoRefusal) {
        let _ = self.commands.send(Command::RefuseDemo(reason));
    }

    pub fn end_call(&self) {
        let _ = self.commands.send(Command::EndCall);
    }

    /// Connects again to read HelpDesk's welcome afresh (see `Link::reconnect`).
    pub async fn reconnect(&self) -> Status {
        let (reply, answer) = tokio::sync::oneshot::channel();
        let _ = self.commands.send(Command::Reconnect(reply));
        answer.await.unwrap_or_default()
    }

    /// Where the link stands once every command sent before this one has been applied.
    pub async fn status(&self) -> Status {
        let (reply, answer) = tokio::sync::oneshot::channel();
        let _ = self.commands.send(Command::Status(reply));
        answer.await.unwrap_or_default()
    }

    /// Waits until HelpDesk has confirmed everything sent to it, but no longer than `most`, and not
    /// at all without a connection. For just before the app closes: the last line of a call would
    /// otherwise be lost when it closes right after it.
    pub async fn settle(&self, most: Duration) {
        let settled = async {
            loop {
                let status = self.status().await;
                if status.pending == 0 || status.state != State::Connected {
                    break;
                }
                tokio::time::sleep(Duration::from_millis(20)).await;
            }
        };
        let _ = tokio::time::timeout(most, settled).await;
    }
}

async fn run(mut link: Link, mut commands: mpsc::UnboundedReceiver<Command>, events: impl Fn(Event)) {
    let mut socket: Option<(u64, Socket)> = None;
    let mut opening: Option<(u64, tokio::task::JoinHandle<Result<Socket, String>>)> = None;
    loop {
        let deadline = link.next_deadline().map(|at| {
            let wait = at.saturating_sub(now_ms());
            Instant::now() + Duration::from_millis(wait)
        });
        tokio::select! {
            command = commands.recv() => {
                let Some(command) = command else { break };
                let now = now_ms();
                match command {
                    Command::Configure(config, reply) => { let _ = reply.send(link.configure(config, now)); }
                    Command::StartCall(start, reply) => { let _ = reply.send(link.start_call(start, now)); }
                    Command::Draft { id, channel, text } => link.draft(&id, &channel, &text, now),
                    Command::Final(line) => { link.final_line(line); }
                    Command::Rename(from, to) => link.rename(&from, &to),
                    Command::PauseAi(on) => { link.pause_ai(on); }
                    Command::RefuseDemo(reason) => link.refuse_demo(reason),
                    Command::EndCall => link.end_call(now),
                    Command::Status(reply) => { let _ = reply.send(link.status()); }
                    Command::Reconnect(reply) => { let _ = reply.send(link.reconnect()); }
                }
            }
            result = async { (&mut opening.as_mut().unwrap().1).await }, if opening.is_some() => {
                let (conn, _) = opening.take().unwrap();
                match result {
                    Ok(Ok(ws)) => { socket = Some((conn, ws)); link.opened(conn, now_ms()); }
                    _ => link.closed(conn, now_ms()),
                }
            }
            frame = async { socket.as_mut().unwrap().1.next().await }, if socket.is_some() => {
                let conn = socket.as_ref().unwrap().0;
                match frame {
                    Some(Ok(Message::Text(text))) => link.received(conn, text.as_str(), now_ms()),
                    Some(Ok(Message::Close(_))) | Some(Err(_)) | None => { socket = None; link.closed(conn, now_ms()); }
                    Some(Ok(_)) => link.heard(conn, now_ms()),
                }
            }
            _ = async { sleep_until(deadline.unwrap()).await }, if deadline.is_some() => link.tick(now_ms()),
        }
        // Carrying one out can ask for more, such as the news that sending failed.
        let mut effects = std::collections::VecDeque::from(link.take_effects());
        while let Some(effect) = effects.pop_front() {
            match effect {
                Effect::Open { conn, url } => {
                    if let Some((_, task)) = opening.take() {
                        task.abort();
                    }
                    opening = Some((conn, tokio::spawn(async move {
                        crate::tls();
                        match tokio::time::timeout(CONNECT_WITHIN, connect_async(url.as_str())).await {
                            Ok(answer) => answer.map(|(ws, _)| ws).map_err(|e| e.to_string()),
                            Err(_) => Err("No answer from the server.".into()),
                        }
                    })));
                }
                Effect::Send { conn, text } => {
                    if let Some((open, ws)) = socket.as_mut()
                        && *open == conn
                        && !sent(ws, Message::text(text)).await
                    {
                        socket = None;
                        link.closed(conn, now_ms());
                    }
                }
                Effect::Ping { conn } => {
                    if let Some((open, ws)) = socket.as_mut()
                        && *open == conn
                        && !sent(ws, Message::Ping(Default::default())).await
                    {
                        socket = None;
                        link.closed(conn, now_ms());
                    }
                }
                Effect::Close { conn } => {
                    if let Some((open, mut ws)) = socket.take() {
                        if open == conn {
                            let _ = tokio::time::timeout(CLOSE_WITHIN, ws.close(None)).await;
                        } else {
                            socket = Some((open, ws));
                        }
                    }
                    if opening.as_ref().is_some_and(|(open, _)| *open == conn) {
                        opening.take().unwrap().1.abort();
                    }
                }
                Effect::Changed(status) => events(Event::Status(status)),
                Effect::Glossary(terms) => events(Event::Glossary(terms)),
                Effect::Demo(start) => events(Event::Demo(start)),
            }
            effects.extend(link.take_effects());
        }
    }
    if let Some((_, mut ws)) = socket {
        let _ = tokio::time::timeout(CLOSE_WITHIN, ws.close(None)).await;
    }
}

/// One hello and the first reply, on a separate socket. Returns the agent the server accepted.
pub async fn test_connection(url: &str, agent: &str, token: &str, version: &str) -> Result<String, String> {
    let address = check_url(url)?.url;
    if token.is_empty() {
        return Err("Press Connect first.".into());
    }
    crate::tls();
    let attempt = async {
        let (mut ws, _) = connect_async(address.as_str()).await.map_err(|_| "Could not connect to the server.".to_string())?;
        let hello = helpdesk_protocol::Outgoing::Hello {
            agent: agent.into(),
            client: format!("toolbox/{version}"),
            token: token.into(),
            resume: None,
        };
        ws.send(Message::text(hello.to_json())).await.map_err(|_| "Could not connect to the server.".to_string())?;
        while let Some(frame) = ws.next().await {
            let Ok(Message::Text(text)) = frame else { break };
            let Ok(message) = serde_json::from_str::<serde_json::Value>(text.as_str()) else { continue };
            let field = |key: &str| message.get(key).and_then(|v| v.as_str()).unwrap_or("").to_string();
            match field("type").as_str() {
                "welcome" => {
                    let _ = ws.close(None).await;
                    let accepted = field("agent");
                    return Ok(if accepted.is_empty() { agent.to_string() } else { accepted });
                }
                "error" => {
                    let _ = ws.close(None).await;
                    let detail = if field("message").is_empty() { field("code") } else { field("message") };
                    return Err(detail.chars().take(300).collect());
                }
                _ => {}
            }
        }
        Err("Could not connect to the server.".to_string())
    };
    tokio::time::timeout(Duration::from_secs(6), attempt).await.unwrap_or_else(|_| Err("No answer from the server.".into()))
}
