//! One sealed connection to HelpDesk's `/ws/speech`.

use std::collections::HashMap;
use std::time::Duration;

use futures_util::{SinkExt, StreamExt};
use tokio::net::TcpStream;
use tokio::sync::{mpsc, oneshot};
use tokio::time::{interval_at, timeout, Instant};
use tokio_tungstenite::tungstenite::Message;
use tokio_tungstenite::{MaybeTlsStream, WebSocketStream, connect_async};

use crate::proto::{Audio, Engine, Frame, FromServer, MAX_PCM, Opening, Sealed, Side, ToServer, pcm};

const CONNECT: Duration = Duration::from_secs(8);
/// HelpDesk answers a finished phrase within 15 seconds, with its text or with `failed`.
pub const ANSWER_WITHIN: Duration = Duration::from_secs(16);
const DRAFT: Duration = Duration::from_secs(5);
/// Proxies drop a WebSocket that is silent for longer (Cloudflare after 100 seconds).
const PING: Duration = Duration::from_secs(25);

#[derive(Debug, Clone)]
pub struct Config {
    /// From [`crate::speech_url`].
    pub url: String,
    /// HelpDesk's public key, from the link's `welcome`.
    pub key: [u8; 32],
    pub token: String,
    /// e.g. "toolbox/0.17.0".
    pub client: String,
    pub engine: Engine,
    pub lang: String,
    /// How long a finished phrase may take, normally [`ANSWER_WITHIN`].
    pub answer_within: Duration,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Error {
    /// The connection failed or ended. A new one may work.
    Closed(String),
    /// HelpDesk said no (the key, or the engine is switched off). Trying again won't help.
    Refused(String),
    /// HelpDesk is there but doesn't keep up.
    Slow,
    /// Only this phrase failed.
    Phrase(String),
}

impl std::fmt::Display for Error {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Closed(text) | Self::Refused(text) | Self::Phrase(text) => f.write_str(text),
            Self::Slow => f.write_str("HelpDesk did not answer in time."),
        }
    }
}

type Socket = WebSocketStream<MaybeTlsStream<TcpStream>>;
type Reply = oneshot::Sender<Result<String, Error>>;

struct Request {
    side: Side,
    phrase: u32,
    /// The whole phrase so far; only what is new goes out.
    samples: Vec<f32>,
    end: bool,
    reply: Reply,
}

/// What HelpDesk runs the audio through.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Ready {
    pub engine: Engine,
    pub model: String,
}

/// A handle to an open connection. Dropping every handle closes it.
#[derive(Clone)]
pub struct Client {
    requests: mpsc::UnboundedSender<Request>,
    pub ready: Ready,
    answer_within: Duration,
}

fn closed(text: &str) -> Error {
    Error::Closed(text.into())
}

/// The message for a connection HelpDesk ended with an `error` frame.
fn refusal(code: &str, message: &str, engine: Engine) -> Error {
    let detail = || if message.is_empty() { code.chars().take(300).collect::<String>() } else { message.chars().take(300).collect() };
    match code {
        "auth" => Error::Refused("This ToolBox was disconnected in HelpDesk. Press Connect to pair it again.".into()),
        "engine_off" => Error::Refused(format!("Transcription by {} is switched off in HelpDesk.", engine.label())),
        _ => Error::Closed(detail()),
    }
}

async fn next_message(socket: &mut Socket) -> Result<Vec<u8>, Error> {
    loop {
        match socket.next().await {
            Some(Ok(Message::Binary(bytes))) => return Ok(bytes.to_vec()),
            Some(Ok(Message::Ping(_) | Message::Pong(_))) => {}
            Some(Err(error)) => return Err(Error::Closed(error.to_string())),
            _ => return Err(closed("HelpDesk closed the audio connection.")),
        }
    }
}

impl Client {
    /// Connects, checks HelpDesk's key and says hello.
    pub async fn connect(config: &Config) -> Result<Self, Error> {
        timeout(CONNECT, Self::open(config)).await.unwrap_or_else(|_| Err(closed("HelpDesk did not answer in time.")))
    }

    async fn open(config: &Config) -> Result<Self, Error> {
        helpdesk_link::tls();
        let (mut socket, _) = connect_async(config.url.as_str()).await.map_err(|e| Error::Closed(format!("Could not reach HelpDesk's audio address: {e}")))?;
        let (opening, first) = Opening::client(&config.key).map_err(|e| Error::Refused(format!("HelpDesk's audio key is not valid: {e}")))?;
        let lost = |_| closed("HelpDesk closed the audio connection.");
        socket.send(Message::binary(first)).await.map_err(lost)?;
        // Nothing but the handshake has gone out so far. A server without the private half of the
        // key can't answer, so the token and the audio never reach it.
        let mut sealed = opening
            .finish(&next_message(&mut socket).await?)
            .map_err(|_| Error::Refused("The server could not prove it is your HelpDesk, so no audio was sent.".into()))?;
        let hello = ToServer::Hello { client: config.client.clone(), token: config.token.clone(), engine: config.engine, lang: config.lang.clone() };
        send(&mut socket, &mut sealed, &Frame::json(&hello)).await?;
        let ready = loop {
            match receive(&mut sealed, &next_message(&mut socket).await?)? {
                FromServer::Ready { engine, model } if engine == config.engine => break Ready { engine, model: model.chars().take(80).collect() },
                FromServer::Ready { .. } => return Err(Error::Refused("HelpDesk chose another speech service than the one asked for.".into())),
                FromServer::Error { code, message } => return Err(refusal(&code, &message, config.engine)),
                _ => {}
            }
        };
        let (requests, receiver) = mpsc::unbounded_channel();
        let engine = config.engine;
        tokio::spawn(async move { Connection { socket, sealed, engine, sent: HashMap::new(), drafts: HashMap::new(), finals: HashMap::new() }.run(receiver).await });
        Ok(Self { requests, ready, answer_within: config.answer_within })
    }

    /// The text of a phrase: with `end` its final text, otherwise a draft ("" when there is none
    /// yet). `samples` is always the phrase from its start.
    pub async fn transcribe(&self, side: Side, phrase: u32, samples: Vec<f32>, end: bool) -> Result<String, Error> {
        let (reply, answer) = oneshot::channel();
        self.requests.send(Request { side, phrase, samples, end, reply }).map_err(|_| closed("The audio connection ended."))?;
        match timeout(if end { self.answer_within } else { DRAFT }, answer).await {
            Ok(Ok(result)) => result,
            Ok(Err(_)) => Err(closed("The audio connection ended.")),
            Err(_) if end => Err(Error::Slow),
            Err(_) => Ok(String::new()),
        }
    }

    /// Whether both handles are to the same connection.
    pub(crate) fn same(&self, other: &Self) -> bool {
        self.requests.same_channel(&other.requests)
    }
}

async fn send(socket: &mut Socket, sealed: &mut Sealed, frame: &Frame) -> Result<(), Error> {
    let message = sealed.seal(frame).map_err(|e| Error::Closed(e.to_string()))?;
    socket.send(Message::binary(message)).await.map_err(|e| Error::Closed(e.to_string()))
}

/// Frames this version doesn't know are an error only when they can't be opened.
fn receive(sealed: &mut Sealed, message: &[u8]) -> Result<FromServer, Error> {
    let Some(Frame::Json(text)) = sealed.open(message) else { return Err(closed("HelpDesk sent something unreadable.")) };
    serde_json::from_str(&text).map_err(|_| closed("HelpDesk sent something unreadable."))
}

struct Connection {
    socket: Socket,
    sealed: Sealed,
    engine: Engine,
    /// Per side: the phrase being sent and how many of its samples have gone out.
    sent: HashMap<Side, (u32, usize)>,
    drafts: HashMap<Side, (u32, Reply)>,
    finals: HashMap<(Side, u32), Reply>,
}

impl Connection {
    async fn run(mut self, mut requests: mpsc::UnboundedReceiver<Request>) {
        let mut ping = interval_at(Instant::now() + PING, PING);
        let ended = loop {
            let step = tokio::select! {
                request = requests.recv() => match request {
                    Some(request) => self.request(request).await,
                    None => break None,
                },
                message = next_message(&mut self.socket) => match message {
                    Ok(message) => self.answer(&message),
                    Err(error) => Err(error),
                },
                _ = ping.tick() => self.socket.send(Message::Ping(Default::default())).await.map_err(|e| Error::Closed(e.to_string())),
            };
            if let Err(error) = step {
                break Some(error);
            }
        };
        requests.close();
        if let Some(error) = ended {
            for reply in self.finals.into_values() {
                let _ = reply.send(Err(error.clone()));
            }
            while let Ok(request) = requests.try_recv() {
                let _ = request.reply.send(Err(error.clone()));
            }
        }
        let _ = timeout(Duration::from_secs(1), self.socket.close(None)).await;
    }

    async fn request(&mut self, request: Request) -> Result<(), Error> {
        let Request { side, phrase, samples, end, reply } = request;
        let from = match self.sent.get(&side) {
            Some((current, count)) if *current == phrase => (*count).min(samples.len()),
            _ => 0,
        };
        // A draft still waiting on this side is overtaken by this request.
        if let Some((_, waiting)) = self.drafts.remove(&side) {
            let _ = waiting.send(Ok(String::new()));
        }
        if end {
            self.sent.remove(&side);
            self.finals.insert((side, phrase), reply);
        } else {
            self.sent.insert(side, (phrase, samples.len()));
            self.drafts.insert(side, (phrase, reply));
        }
        let bytes = pcm(&samples[from..]);
        let mut parts: Vec<&[u8]> = bytes.chunks(MAX_PCM).collect();
        if parts.is_empty() {
            parts.push(&[]);
        }
        let last = parts.len() - 1;
        for (index, part) in parts.into_iter().enumerate() {
            let audio = Audio { side, draft: index == last && !end, end: index == last && end, phrase, pcm: part.to_vec() };
            send(&mut self.socket, &mut self.sealed, &Frame::Audio(audio)).await?;
        }
        Ok(())
    }

    fn answer(&mut self, message: &[u8]) -> Result<(), Error> {
        match receive(&mut self.sealed, message)? {
            FromServer::Draft { side, phrase, text } => {
                if self.drafts.get(&side).is_some_and(|(waiting, _)| *waiting == phrase)
                    && let Some((_, reply)) = self.drafts.remove(&side)
                {
                    let _ = reply.send(Ok(text));
                }
            }
            FromServer::Final { side, phrase, text } => {
                if let Some(reply) = self.finals.remove(&(side, phrase)) {
                    let _ = reply.send(Ok(text));
                }
            }
            FromServer::Failed { side, phrase, code, message } => {
                if let Some(reply) = self.finals.remove(&(side, phrase)) {
                    let _ = reply.send(Err(Error::Phrase(if message.is_empty() { code } else { message.chars().take(300).collect() })));
                }
            }
            FromServer::Error { code, message } => return Err(refusal(&code, &message, self.engine)),
            FromServer::Ready { .. } => {}
        }
        Ok(())
    }
}
