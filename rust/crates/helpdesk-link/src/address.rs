//! Server address rules, ported from `checkUrl` and `privateHost` in desktop/app/helpdesk-link.cjs.

use url::Url;

/// A checked address and the warning to show beside it (empty for `wss://`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Checked {
    pub url: String,
    pub warning: String,
}

/// This computer, link-local and private LAN addresses.
pub fn private_host(host: &str) -> bool {
    let host = host.trim_start_matches('[').trim_end_matches(']').to_ascii_lowercase();
    if host == "localhost" || host.ends_with(".localhost") || host == "::1" {
        return true;
    }
    let bytes = host.as_bytes();
    let v6_private = bytes.len() > 4
        && (bytes.starts_with(b"fc") || bytes.starts_with(b"fd"))
        && bytes[2..4].iter().all(u8::is_ascii_hexdigit)
        && bytes[4] == b':';
    if v6_private || host.starts_with("fe80:") {
        return true;
    }
    let parts: Vec<&str> = host.split('.').collect();
    if parts.len() != 4 {
        return false;
    }
    let mut ip = [0u16; 4];
    for (slot, part) in ip.iter_mut().zip(&parts) {
        match part.parse::<u16>() {
            Ok(n) if n <= 255 && !part.is_empty() => *slot = n,
            _ => return false,
        }
    }
    ip[0] == 127
        || ip[0] == 10
        || (ip[0] == 192 && ip[1] == 168)
        || (ip[0] == 172 && (16..=31).contains(&ip[1]))
        || (ip[0] == 169 && ip[1] == 254)
}

/// `wss://` anywhere; `ws://` only for this computer or a LAN address, with a warning.
pub fn check_url(value: &str) -> Result<Checked, String> {
    let url = Url::parse(value.trim())
        .map_err(|_| "Enter a server address such as wss://helpdesk.example/ws/toolbox.".to_string())?;
    if !url.username().is_empty() || url.password().is_some() {
        return Err("Leave the user name and password out of the address.".into());
    }
    match url.scheme() {
        "wss" => Ok(Checked { url: url.to_string(), warning: String::new() }),
        "ws" => {
            if !url.host_str().is_some_and(private_host) {
                return Err("Use wss:// for servers outside this computer and the local network.".into());
            }
            Ok(Checked {
                url: url.to_string(),
                warning: "Unencrypted connection. Use it only on this computer or a trusted local network.".into(),
            })
        }
        _ => Err("The address must start with wss:// (or ws:// on this computer or the LAN).".into()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn server_address_rules() {
        assert_eq!(check_url("wss://helpdesk.example.com/ws/toolbox").unwrap().warning, "");
        for lan in ["ws://localhost:8700/ws/toolbox", "ws://192.168.1.20/ws", "ws://10.0.0.5/ws", "ws://[::1]:8700/ws"] {
            assert!(check_url(lan).unwrap().warning.starts_with("Unencrypted"), "{lan}");
        }
        for bad in ["ws://helpdesk.example.com/ws", "https://helpdesk.lan", "wss://user:pw@helpdesk.lan/ws", "nonsense"] {
            assert!(check_url(bad).is_err(), "{bad}");
        }
    }

    #[test]
    fn private_hosts() {
        for host in ["127.0.0.1", "10.1.2.3", "172.16.0.1", "172.31.255.255", "169.254.1.1", "[fd12:3456::1]", "fe80::1", "app.localhost"] {
            assert!(private_host(host), "{host}");
        }
        for host in ["8.8.8.8", "172.32.0.1", "192.169.0.1", "helpdesk.example.com", "1.2.3", "256.1.1.1"] {
            assert!(!private_host(host), "{host}");
        }
    }
}
