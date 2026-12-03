# Ephemeral OTP Relay Server

A minimal, OIDC-agnostic Server-Sent Events (SSE) relay for forwarding 4–8 digit verification codes from a phone to desktop `otp-relay-listen` clients.

## Design & Security Properties

- **Zero disk persistence for OTPs**: `POST /api/otp` fans out strictly in memory (`asyncio.Queue`, max depth 8, drop-oldest on overflow) to active streams for the same OIDC `sub`. Verification codes are never written to disk or logs.
- **Least-privilege role-separated tokens**:
  - `write` tokens (for phones) can only call `POST /api/otp` (`403` on `/api/stream`).
  - `read` tokens (for desktop listeners) can only open `GET /api/stream` (`403` on `/api/otp`).
  - `write` tokens expire after 90 days and `read` tokens after 30 days; all tokens are stored only as SHA-256 digests (`0600` atomic JSON in `<state_dir>/tokens.json`), verified with `hmac.compare_digest`.
- **Single-stream per read token & immediate revocation**: at most one live SSE stream is permitted per `read` token (a newer connect supersedes the prior stream with `event: replaced`, and rapid flapping is rate-limited with `429`). Revoking a `read` token in the web UI immediately closes any active SSE stream authenticated with that token.
- **Per-subject isolation**: each signed-in OIDC `sub` can only view, mint, revoke, and stream its own tokens.
- **Strict input & rate bounds**: 256-byte hard body limit (`413`), strict `^[0-9]{4,8}$` digit validation (`400`), 10 requests/minute per write token (`429`), and max 4 concurrent SSE streams per `sub` (`429`).

## Wire Contract

All paths may be prefixed with `OTP_RELAY_BASE_PATH` (default `""`, e.g. `"/otp"`):

| Method & Path | Auth | Behavior |
| --- | --- | --- |
| `GET <base>/health` | None | Returns `200 ok` (`text/plain`). |
| `POST <base>/api/otp` | `Bearer <write-token>` | Accepts `text/plain` (`482910` or `code=482910\nsource=iPhone`) or `application/json` (`{"code":"482910","source":"iPhone"}`), max 256 bytes, validates `^[0-9]{4,8}$`, fans out in memory, returns `204`. |
| `GET <base>/api/stream` | `Bearer <read-token>` | Streams `text/event-stream; charset=utf-8` with `: keepalive\n\n` every 25s and `event: otp\ndata: code=482910\ndata: source=iPhone\n\n`. |
| `GET <base>/` | OIDC browser session | Self-service UI to list, mint, and revoke your own tokens. |
| `POST <base>/tokens` | OIDC + CSRF | Mints a `write` or `read` token and displays it once with setup snippets. |
| `POST <base>/tokens/{id}/revoke` | OIDC + CSRF | Revokes your own token and immediately closes any active SSE stream using it. |

## Configuration

| Variable | Default | Description |
| --- | --- | --- |
| `OTP_RELAY_OIDC_ISSUER` | *(required)* | HTTPS OIDC issuer URL (e.g. `https://idp.example.com`). |
| `OTP_RELAY_OIDC_CLIENT_ID` | *(required)* | OIDC client ID (public PKCE client; redirect URI `<public_url>/connections/callback`). |
| `OTP_RELAY_PUBLIC_URL` | *(required)* | External HTTPS URL of the relay (include `OTP_RELAY_BASE_PATH` if mounted under a subpath). |
| `OTP_RELAY_REQUIRED_GROUP` | `""` | Optional OIDC `groups` claim value required to access the setup UI. |
| `OTP_RELAY_STATE_DIR` | `/data` | Private (`0700`) directory holding `tokens.json` (`0600`) and OIDC browser session state. |
| `OTP_RELAY_BASE_PATH` | `""` | Optional subpath prefix (e.g. `"/otp"`). |
| `OTP_RELAY_HOST` | `0.0.0.0` | Bind address. |
| `OTP_RELAY_PORT` | `8080` | Bind port. |

Run behind a single worker process (in-memory fan-out requires a single process) and a TLS-terminating reverse proxy that disables response buffering for `<base>/api/stream`.

## Quickstart (Docker Compose)

```bash
cp docker-compose.example.yml docker-compose.yml
# Edit OTP_RELAY_OIDC_ISSUER, OTP_RELAY_OIDC_CLIENT_ID, and OTP_RELAY_PUBLIC_URL
docker compose up -d --build
```

Register `<OTP_RELAY_PUBLIC_URL>/connections/callback` as an allowed redirect URI on your OIDC provider.

## Phone Clients

- **iPhone (1-tap Shortcut):** Import the pre-signed [`Forward-OTP.shortcut`](ios/Forward-OTP.shortcut) and follow [`relay/ios/README.md`](ios/README.md).
- **Android:** Use **SmsForwarder** with a webhook rule pointing to `POST <base>/api/otp` and `Authorization: Bearer <write-token>` (copy-paste snippet shown on token mint).

## Running Tests

```bash
python3 -m venv .venv
.venv/bin/pip install -r requirements.in pytest httpx
.venv/bin/pytest tests/test_relay.py
```
