//! Installs RPM and DEB updates. Tauri's own installer runs plain `rpm -U`, which Fedora 45 and later
//! refuse for packages without an RPM signature, and it drops the reason and asks for the password
//! again.

use std::path::Path;
use std::process::Command;

/// Installs a package whose signature the updater has already checked. False when the user
/// closed the password prompt.
pub fn install(bytes: &[u8], kind: &str) -> Result<bool, String> {
    let folder = tempfile::Builder::new().prefix("toolbox-update-").tempdir().map_err(|e| e.to_string())?;
    let file = folder.path().join(format!("haakony-toolbox.{kind}"));
    std::fs::write(&file, bytes).map_err(|e| e.to_string())?;
    run(Command::new("pkexec").args(command(&file, kind)))
}

/// The command to run as root. rpm can't fetch packages that a new version needs, so dnf
/// installs it when a trial run (which needs no password) says that rpm can't.
fn command(file: &Path, kind: &str) -> Vec<String> {
    let file = file.display().to_string();
    let words = |words: &[&str]| words.iter().map(|w| w.to_string()).chain([file.clone()]).collect::<Vec<_>>();
    if kind == "deb" {
        return words(&["dpkg", "-i"]);
    }
    let works = |command: &mut Command| command.output().is_ok_and(|o| o.status.success());
    if !works(Command::new("rpm").args(["-U", "--test", "--nosignature"]).arg(&file)) && works(Command::new("dnf").arg("--version")) {
        return words(&["dnf", "install", "-y"]);
    }
    words(&["rpm", "-U", "--nosignature"])
}

fn run(command: &mut Command) -> Result<bool, String> {
    let output = command.output().map_err(|e| format!("pkexec: {e}"))?;
    // pkexec: 126 when the prompt was closed, 127 when it can't ask or the password was wrong.
    match output.status.code() {
        Some(0) => Ok(true),
        Some(126) => Ok(false),
        _ => {
            let errors = String::from_utf8_lossy(&output.stderr);
            let errors = errors.trim();
            Err(if errors.is_empty() { format!("the installer ended with {}", output.status) } else { errors.to_string() })
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn shell(script: &str) -> Result<bool, String> {
        run(Command::new("sh").args(["-c", script]))
    }

    #[test]
    fn outcomes_of_the_password_prompt_and_the_installer() {
        assert_eq!(shell("exit 0"), Ok(true));
        assert_eq!(shell("exit 126"), Ok(false));
        assert_eq!(shell("echo does not verify: no signature >&2; exit 1"), Err("does not verify: no signature".into()));
        assert!(shell("exit 2").unwrap_err().contains('2'));
    }
}
