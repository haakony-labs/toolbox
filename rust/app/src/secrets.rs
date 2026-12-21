//! Secrets live in the OS keyring (Keychain, Windows Credential Manager, Secret Service), never in
//! settings.json. Without a working keyring a secret is kept in memory until the app quits, as
//! secrets.cjs does with Electron's basic_text backend.
//!
//! The Electron build kept its secret encrypted with Chromium's safeStorage, which this app cannot
//! read: after the move the HelpDesk key is pasted (or paired) once more.

use std::collections::HashMap;
use std::sync::Mutex;

const SERVICE: &str = "Haakony Toolbox";

/// The HelpDesk key the Windows (.NET) app keeps in Credential Manager.
#[cfg(windows)]
pub fn dotnet_helpdesk_key() -> Option<String> {
    let entry = keyring::Entry::new_with_target("Haakony Toolbox/HelpDesk key", SERVICE, SERVICE).ok()?;
    entry.get_password().ok().filter(|key| key.starts_with("hd_"))
}

pub struct Secrets {
    keyring: bool,
    values: Mutex<HashMap<String, String>>,
}

impl Secrets {
    pub fn load(names: &[&str]) -> Self {
        let mut keyring = true;
        let mut values = HashMap::new();
        for name in names {
            match keyring::Entry::new(SERVICE, name).and_then(|entry| entry.get_password()) {
                Ok(value) => {
                    values.insert((*name).to_string(), value);
                }
                Err(keyring::Error::NoEntry) => {}
                Err(_) => keyring = false,
            }
        }
        Self { keyring, values: Mutex::new(values) }
    }

    /// `keyring` or `session`, as the settings page shows it.
    pub fn mode(&self) -> &'static str {
        if self.keyring { "keyring" } else { "session" }
    }

    pub fn get(&self, name: &str) -> String {
        self.values.lock().unwrap().get(name).cloned().unwrap_or_default()
    }

    pub fn set(&self, name: &str, value: &str) -> Result<(), String> {
        let mut values = self.values.lock().unwrap();
        if self.keyring {
            let entry = keyring::Entry::new(SERVICE, name).map_err(|e| e.to_string())?;
            let result = if value.is_empty() { entry.delete_credential() } else { entry.set_password(value) };
            match result {
                Ok(()) | Err(keyring::Error::NoEntry) => {}
                Err(e) => return Err(format!("Could not save to the keyring: {e}")),
            }
        }
        if value.is_empty() {
            values.remove(name);
        } else {
            values.insert(name.into(), value.into());
        }
        Ok(())
    }
}

impl Secrets {
    /// Kept in memory only, for the smoke test.
    pub fn memory() -> Self {
        Self { keyring: false, values: Mutex::new(HashMap::new()) }
    }
}
