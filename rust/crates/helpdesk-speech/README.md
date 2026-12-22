# Phone-call audio to HelpDesk

The HelpDesk link (`/ws/toolbox`) carries text only. When an agent picks "HelpDesk server" or
"ElevenLabs" in Speech settings, and an admin has allowed it in HelpDesk, phone-call audio goes over
this second WebSocket, `/ws/speech`, and comes back as text. ToolBox then sends that text over the
link as it always has, so nothing else in HelpDesk changes.

What never goes here: meetings, sample calls, imported files, and anything said before the switch
from Meeting to Phone call. If HelpDesk doesn't answer, the model on this PC takes over.

## Encryption

HelpDesk is reached through proxies that end TLS, and the last hop to its container is plain http.
So besides `wss://` (required, except on this computer), every message is sealed between ToolBox and
HelpDesk with Noise (`Noise_NK_25519_ChaChaPoly_BLAKE2s`, prologue `helpdesk-speech/1`):

- HelpDesk has a fixed X25519 key pair. Its public key arrives in the link's `welcome` as
  `"speech": { "key": "<base64>", "engines": ["server", "elevenlabs"] }`.
- ToolBox remembers the first key it sees. A different key later stops audio until the next Connect.
- The handshake is two binary messages with empty payloads. A server without the private key can't
  answer, and nothing has been sent by then: no token, no audio.

HelpDesk itself hears the audio, and so does ElevenLabs when it is chosen. This is not end-to-end
encryption between the people on the call.

## Messages

Every WebSocket message is binary and holds one Noise message. The first byte inside is the kind.

`1`: JSON.

| From | Message |
|---|---|
| ToolBox | `{"type":"hello","client":"toolbox/0.17.0","token":"hd_…","engine":"server","lang":"no"}` (`lang` may be `auto`) |
| HelpDesk | `{"type":"ready","engine":"server","model":"…"}` |
| HelpDesk | `{"type":"draft","side":"agent","phrase":5,"text":"…"}` |
| HelpDesk | `{"type":"final","side":"agent","phrase":5,"text":"…"}` |
| HelpDesk | `{"type":"failed","side":"agent","phrase":5,"code":"…","message":"…"}`: this phrase only |
| HelpDesk | `{"type":"error","code":"auth"\|"engine_off"\|…,"message":"…"}`, then it closes |

`2`: audio from ToolBox.

| Bytes | |
|---|---|
| 1 | side: 0 agent, 1 caller |
| 2 | flags: 1 the text so far is wanted, 2 the phrase ends here |
| 3 | 0 |
| 4–7 | phrase number, little endian. It only grows during a session |
| 8– | 16 kHz mono 16-bit samples, at most 32,000 bytes, only those new since the phrase's last frame |

Each phrase that ends gets exactly one `final` or `failed` within 15 seconds. Drafts may be skipped.
