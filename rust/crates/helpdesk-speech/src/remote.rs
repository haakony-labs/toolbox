//! A connection that lasts a whole call: when it drops, it comes back in the background and the
//! caller is told, so the app can transcribe on this PC in the meantime.

use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Duration;

use tokio::sync::watch;
use tokio::time::{sleep, timeout};

use crate::client::{Client, Config, Error, Ready};
use crate::proto::Side;

const BACKOFF: [u64; 5] = [0, 2, 5, 10, 30];
/// A HelpDesk that answers too late is left alone this long, so the call doesn't fall behind.
const REST: Duration = Duration::from_secs(30);

#[derive(Clone)]
pub enum State {
    Connected(Client),
    /// Trying again in the background.
    Down(String),
    /// HelpDesk refused; this lasts until the next call.
    Refused(String),
}

/// Told when the connection goes down (with the reason) or comes back.
pub type Notice = Arc<dyn Fn(Result<Ready, String>) + Send + Sync>;

pub struct Remote {
    config: Arc<Config>,
    state: Arc<watch::Sender<State>>,
    notice: Notice,
    reconnecting: std::sync::Mutex<Option<tokio::task::JoinHandle<()>>>,
    /// No new connection is being tried yet, so there is nothing to wait for.
    resting: Arc<AtomicBool>,
}

impl Remote {
    /// Opens the connection. A failure here is returned and nothing keeps running.
    pub async fn connect(config: Config, notice: Notice) -> Result<Self, Error> {
        let client = Client::connect(&config).await?;
        Ok(Self { config: Arc::new(config), state: Arc::new(watch::channel(State::Connected(client)).0), notice, reconnecting: Default::default(), resting: Default::default() })
    }

    pub fn state(&self) -> State {
        self.state.borrow().clone()
    }

    pub fn engine(&self) -> crate::Engine {
        self.config.engine
    }

    /// The text of a phrase, as [`Client::transcribe`]. A finished phrase whose connection broke
    /// is sent again if a new connection is up within `patience`.
    pub async fn transcribe(&self, side: Side, phrase: u32, samples: Vec<f32>, end: bool, patience: Duration) -> Result<String, Error> {
        for attempt in 0..2 {
            let state = if end { self.settled(patience).await } else { self.state() };
            let client = match state {
                State::Connected(client) => client,
                State::Down(reason) => return Err(Error::Closed(reason)),
                State::Refused(reason) => return Err(Error::Refused(reason)),
            };
            match client.transcribe(side, phrase, samples.clone(), end).await {
                Err(error @ (Error::Closed(_) | Error::Refused(_) | Error::Slow)) => {
                    self.lost(&client, &error);
                    if !end || attempt == 1 || !matches!(error, Error::Closed(_)) {
                        return Err(error);
                    }
                }
                other => return other,
            }
        }
        unreachable!("the second attempt always returns")
    }

    /// The state once a reconnect under way has worked, or after `patience`.
    async fn settled(&self, patience: Duration) -> State {
        if self.resting.load(Ordering::SeqCst) {
            return self.state();
        }
        let mut changes = self.state.subscribe();
        let _ = timeout(patience, changes.wait_for(|state| !matches!(state, State::Down(_)))).await;
        self.state()
    }

    /// Notes that `client` ended and starts getting a new connection, once.
    fn lost(&self, client: &Client, error: &Error) {
        let next = match error {
            Error::Refused(reason) => State::Refused(reason.clone()),
            other => State::Down(other.to_string()),
        };
        let changed = self.state.send_if_modified(|state| {
            // Another phrase may have noticed first, and a new connection may already be up.
            let current = matches!(state, State::Connected(now) if now.same(client));
            if current {
                *state = next.clone();
            }
            current
        });
        if !changed {
            return;
        }
        (self.notice)(Err(error.to_string()));
        if matches!(next, State::Refused(_)) {
            return;
        }
        let (config, state, notice) = (self.config.clone(), self.state.clone(), self.notice.clone());
        let resting = self.resting.clone();
        resting.store(*error == Error::Slow, Ordering::SeqCst);
        let task = tokio::spawn(async move {
            if resting.load(Ordering::SeqCst) {
                sleep(REST).await;
                resting.store(false, Ordering::SeqCst);
            }
            for delay in BACKOFF.iter().chain(std::iter::repeat(&BACKOFF[BACKOFF.len() - 1])) {
                sleep(Duration::from_secs(*delay)).await;
                match Client::connect(&config).await {
                    Ok(client) => {
                        let ready = client.ready.clone();
                        state.send_replace(State::Connected(client));
                        return notice(Ok(ready));
                    }
                    Err(Error::Refused(reason)) => {
                        state.send_replace(State::Refused(reason.clone()));
                        return notice(Err(reason));
                    }
                    Err(_) => {}
                }
            }
        });
        if let Some(old) = self.reconnecting.lock().unwrap().replace(task) {
            old.abort();
        }
    }
}

impl Drop for Remote {
    fn drop(&mut self) {
        if let Some(task) = self.reconnecting.lock().unwrap().take() {
            task.abort();
        }
    }
}
