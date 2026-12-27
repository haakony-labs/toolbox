//! Quitting, or restarting for an update. Transcripts that were never saved exist only in the main
//! window, so it says how many there are and asks about them before Toolbox goes.

use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};

use tauri::{AppHandle, Manager};
use tokio::sync::oneshot;

use crate::toolbox::Toolbox;

#[derive(Default)]
pub struct Leave {
    unsaved: AtomicUsize,
    /// A snippet or folder is being written in the main window.
    typing: AtomicBool,
    /// Whoever waits for the answer to the question on the screen.
    asking: Mutex<Option<oneshot::Sender<bool>>>,
}

impl Leave {
    pub fn set_unsaved(&self, count: usize) {
        self.unsaved.store(count, Ordering::SeqCst);
    }

    pub fn set_typing(&self, on: bool) {
        self.typing.store(on, Ordering::SeqCst);
    }

    pub fn typing(&self) -> bool {
        self.typing.load(Ordering::SeqCst)
    }

    /// The main window's answer: go, or stay open.
    pub fn answer(&self, go: bool) {
        if let Some(waiting) = self.asking.lock().unwrap().take() {
            let _ = waiting.send(go);
        }
    }

    /// The answer to wait for, or None with nothing to lose. A later question takes over from one
    /// that is still on the screen, which then counts as answered with "stay".
    fn question(&self) -> Option<oneshot::Receiver<bool>> {
        if self.unsaved.load(Ordering::SeqCst) == 0 {
            return None;
        }
        let (sender, receiver) = oneshot::channel();
        *self.asking.lock().unwrap() = Some(sender);
        Some(receiver)
    }
}

/// A call, a recording or anything else the user would lose half way through.
pub fn busy(app: &AppHandle) -> bool {
    app.try_state::<Arc<Toolbox>>()
        .is_some_and(|t| !t.active.lock().unwrap().is_empty() || t.recording.lock().unwrap().is_some())
}

/// Whether Toolbox may go. Asks first when there are unsaved transcripts.
pub async fn agreed(app: &AppHandle) -> bool {
    let Some(window) = app.get_webview_window("main") else { return true };
    let Some(answer) = app.state::<Leave>().question() else { return true };
    crate::show(&window, Some("leave"));
    answer.await.unwrap_or(false)
}

/// Lets the last words of a call reach HelpDesk before Toolbox closes.
pub async fn sent(app: &AppHandle) {
    if let Some(toolbox) = app.try_state::<Arc<Toolbox>>() {
        toolbox.link.settle(std::time::Duration::from_secs(2)).await;
    }
}

/// Quits Toolbox, from its menu, the tray or by closing the window.
pub fn quit(app: &AppHandle) {
    let typing = app.state::<Leave>().typing();
    if busy(app) || typing {
        if let Some(window) = app.get_webview_window("main") {
            crate::show(&window, Some(if typing { "typing" } else { "busy" }));
        }
        return;
    }
    let app = app.clone();
    tauri::async_runtime::spawn(async move {
        if agreed(&app).await {
            crate::editors::quit(&app);
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn asks_only_about_unsaved_transcripts_and_the_last_question_counts() {
        let leave = Leave::default();
        assert!(leave.question().is_none());
        leave.set_unsaved(2);
        let mut first = leave.question().unwrap();
        let mut second = leave.question().unwrap();
        assert!(first.try_recv().is_err());
        leave.answer(true);
        assert_eq!(second.try_recv(), Ok(true));
        // Nobody waits any more: a stray answer does nothing.
        leave.answer(false);
        leave.set_unsaved(0);
        assert!(leave.question().is_none());
    }
}
