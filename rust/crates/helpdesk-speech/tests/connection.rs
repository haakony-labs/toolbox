//! The client against a stand-in HelpDesk on this computer.

use std::sync::{Arc, Mutex};
use std::time::Duration;

use futures_util::{SinkExt, StreamExt};
use helpdesk_speech::proto::{Audio, Frame, FromServer, Opening, Sealed, ToServer, key_pair};
use helpdesk_speech::{Client, Config, Engine, Error, Remote, Side, State};
use tokio::net::{TcpListener, TcpStream};
use tokio_tungstenite::WebSocketStream;
use tokio_tungstenite::tungstenite::Message;

struct Peer {
    socket: WebSocketStream<TcpStream>,
    sealed: Sealed,
}

impl Peer {
    async fn accept(listener: &TcpListener, private: &[u8]) -> Option<Self> {
        let (stream, _) = listener.accept().await.unwrap();
        let mut socket = tokio_tungstenite::accept_async(stream).await.unwrap();
        let Some(Ok(Message::Binary(first))) = socket.next().await else { panic!("expected a handshake") };
        let (sealed, answer) = Opening::server(private, &first).ok()?;
        socket.send(Message::binary(answer)).await.unwrap();
        Some(Self { socket, sealed })
    }

    async fn next(&mut self) -> Option<Frame> {
        loop {
            match self.socket.next().await {
                Some(Ok(Message::Binary(bytes))) => return Some(self.sealed.open(&bytes).expect("a sealed frame")),
                Some(Ok(Message::Ping(_) | Message::Pong(_))) => {}
                _ => return None,
            }
        }
    }

    async fn send(&mut self, value: FromServer) {
        let message = self.sealed.seal(&Frame::json(&value)).unwrap();
        self.socket.send(Message::binary(message)).await.unwrap();
    }

    async fn hello(&mut self) -> ToServer {
        let Some(Frame::Json(text)) = self.next().await else { panic!("expected hello") };
        serde_json::from_str(&text).unwrap()
    }

    /// Welcomes the client, then answers every frame that asks for text with the number of audio
    /// bytes of that phrase so far. Returns when the client leaves or after `phrases` final texts.
    async fn count(&mut self, phrases: usize) -> Vec<Audio> {
        self.hello().await;
        self.send(FromServer::Ready { engine: Engine::Server, model: "counter".into() }).await;
        let mut seen: Vec<Audio> = Vec::new();
        let mut done = 0;
        while done < phrases {
            let Some(Frame::Audio(audio)) = self.next().await else { break };
            let (side, phrase) = (audio.side, audio.phrase);
            let (draft, end) = (audio.draft, audio.end);
            seen.push(audio);
            let bytes: usize = seen.iter().filter(|a| a.side == side && a.phrase == phrase).map(|a| a.pcm.len()).sum();
            if draft {
                self.send(FromServer::Draft { side, phrase, text: format!("draft {bytes}") }).await;
            }
            if end {
                done += 1;
                self.send(FromServer::Final { side, phrase, text: format!("final {bytes}") }).await;
            }
        }
        seen
    }
}

async fn helpdesk() -> (TcpListener, Vec<u8>, Config) {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let (private, public) = key_pair().unwrap();
    let config = Config {
        url: helpdesk_speech::speech_url(&format!("ws://{}/ws/toolbox", listener.local_addr().unwrap())).unwrap(),
        key: public.try_into().unwrap(),
        token: "hd_test".into(),
        client: "toolbox/test".into(),
        engine: Engine::Server,
        lang: "no".into(),
        answer_within: Duration::from_secs(10),
    };
    (listener, private, config)
}

#[tokio::test]
async fn drafts_send_only_new_audio_and_the_end_the_rest() {
    let (listener, private, config) = helpdesk().await;
    let server = tokio::spawn(async move { Peer::accept(&listener, &private).await.unwrap().count(2).await });
    let client = Client::connect(&config).await.unwrap();
    assert_eq!(client.ready.model, "counter");
    let phrase = vec![0.25f32; 40_000];
    assert_eq!(client.transcribe(Side::Agent, 3, phrase[..16_000].to_vec(), false).await.unwrap(), "draft 32000");
    assert_eq!(client.transcribe(Side::Agent, 3, phrase[..17_000].to_vec(), false).await.unwrap(), "draft 34000");
    // The caller's phrase is counted on its own, and one never drafted goes out whole.
    assert_eq!(client.transcribe(Side::Caller, 3, vec![0.5; 100], true).await.unwrap(), "final 200");
    assert_eq!(client.transcribe(Side::Agent, 3, phrase, true).await.unwrap(), "final 80000");
    let seen = server.await.unwrap();
    assert_eq!(seen.iter().map(|a| a.pcm.len()).collect::<Vec<_>>(), [32_000, 2_000, 200, 32_000, 14_000]);
    assert_eq!(seen.iter().map(|a| (a.draft, a.end)).collect::<Vec<_>>(), [(true, false), (true, false), (false, true), (false, false), (false, true)]);
    assert_eq!(&seen[0].pcm[..2], &8192i16.to_le_bytes());
}

#[tokio::test]
async fn the_wrong_server_gets_no_token_and_no_audio() {
    let (listener, _, config) = helpdesk().await;
    let (other, _) = key_pair().unwrap();
    let server = tokio::spawn(async move { Peer::accept(&listener, &other).await.is_none() });
    let Err(error) = Client::connect(&config).await else { panic!("must not connect") };
    assert!(matches!(error, Error::Closed(_) | Error::Refused(_)), "{error}");
    assert!(server.await.unwrap(), "the handshake must fail on a server without the private key");

    // A server that answers with something else is refused outright.
    let (listener, _, config) = helpdesk().await;
    let server = tokio::spawn(async move {
        let (stream, _) = listener.accept().await.unwrap();
        let mut socket = tokio_tungstenite::accept_async(stream).await.unwrap();
        socket.next().await;
        socket.send(Message::binary(vec![7u8; 48])).await.unwrap();
        // Nothing more may arrive: no token, no audio.
        matches!(socket.next().await, None | Some(Err(_)) | Some(Ok(Message::Close(_))))
    });
    let Err(error) = Client::connect(&config).await else { panic!("must not connect") };
    assert!(matches!(&error, Error::Refused(text) if text.contains("no audio was sent")), "{error}");
    assert!(server.await.unwrap());
}

#[tokio::test]
async fn refusals_and_failed_phrases_are_told_apart() {
    for (code, words) in [("auth", "Press Connect"), ("engine_off", "switched off in HelpDesk")] {
        let (listener, private, config) = helpdesk().await;
        tokio::spawn(async move {
            let mut peer = Peer::accept(&listener, &private).await.unwrap();
            let ToServer::Hello { token, engine, lang, .. } = peer.hello().await;
            assert_eq!((token.as_str(), engine, lang.as_str()), ("hd_test", Engine::Server, "no"));
            peer.send(FromServer::Error { code: code.into(), message: "Nei".into() }).await;
            peer.next().await;
        });
        let Err(error) = Client::connect(&config).await else { panic!("must be refused") };
        assert!(matches!(&error, Error::Refused(text) if text.contains(words)), "{error}");
    }
    let (listener, private, config) = helpdesk().await;
    tokio::spawn(async move {
        let mut peer = Peer::accept(&listener, &private).await.unwrap();
        peer.hello().await;
        peer.send(FromServer::Ready { engine: Engine::Server, model: String::new() }).await;
        peer.next().await;
        peer.send(FromServer::Failed { side: Side::Agent, phrase: 1, code: "busy".into(), message: "Too busy.".into() }).await;
        peer.next().await;
        peer.send(FromServer::Final { side: Side::Agent, phrase: 2, text: "Hei".into() }).await;
        peer.next().await;
    });
    let client = Client::connect(&config).await.unwrap();
    assert_eq!(client.transcribe(Side::Agent, 1, vec![0.1; 10], true).await, Err(Error::Phrase("Too busy.".into())));
    assert_eq!(client.transcribe(Side::Agent, 2, vec![0.1; 10], true).await.unwrap(), "Hei");
}

#[tokio::test]
async fn a_helpdesk_that_falls_behind_is_left_alone() {
    let (listener, private, config) = helpdesk().await;
    tokio::spawn(async move {
        let mut peer = Peer::accept(&listener, &private).await.unwrap();
        peer.hello().await;
        peer.send(FromServer::Ready { engine: Engine::Server, model: String::new() }).await;
        while peer.next().await.is_some() {}
    });
    let config = Config { answer_within: Duration::from_millis(200), ..config };
    let remote = Remote::connect(config, Arc::new(|_| {})).await.unwrap();
    let patience = Duration::from_secs(5);
    assert_eq!(remote.transcribe(Side::Agent, 1, vec![0.1; 100], true, patience).await, Err(Error::Slow));
    let next = std::time::Instant::now();
    assert!(remote.transcribe(Side::Agent, 2, vec![0.1; 100], true, patience).await.is_err());
    assert!(next.elapsed() < Duration::from_secs(1), "later phrases must not wait for it");
}

#[tokio::test]
async fn a_dropped_connection_comes_back_and_the_phrase_is_sent_again() {
    let (listener, private, config) = helpdesk().await;
    let server = tokio::spawn(async move {
        let mut peer = Peer::accept(&listener, &private).await.unwrap();
        peer.hello().await;
        peer.send(FromServer::Ready { engine: Engine::Server, model: "counter".into() }).await;
        peer.next().await;
        drop(peer);
        let seen = Peer::accept(&listener, &private).await.unwrap().count(1).await;
        // Now refuse: the engine was switched off.
        let mut peer = Peer::accept(&listener, &private).await.unwrap();
        peer.hello().await;
        peer.send(FromServer::Error { code: "engine_off".into(), message: String::new() }).await;
        seen
    });
    let told = Arc::new(Mutex::new(Vec::new()));
    let log = told.clone();
    let remote = Remote::connect(config, Arc::new(move |change| log.lock().unwrap().push(change.is_ok()))).await.unwrap();
    let patience = Duration::from_secs(5);
    let text = remote.transcribe(Side::Caller, 9, vec![0.1; 20_000], true, patience).await.unwrap();
    assert_eq!(text, "final 40000", "the whole phrase goes to the new connection");
    assert_eq!(*told.lock().unwrap(), [false, true]);
    // The second connection ended after one phrase, and the third is refused for good.
    let error = remote.transcribe(Side::Caller, 10, vec![0.1; 100], true, patience).await.unwrap_err();
    assert!(matches!(&error, Error::Refused(text) if text.contains("switched off")), "{error}");
    assert!(matches!(remote.state(), State::Refused(_)));
    assert!(remote.transcribe(Side::Caller, 11, vec![0.1; 100], false, patience).await.is_err());
    server.await.unwrap();
}
