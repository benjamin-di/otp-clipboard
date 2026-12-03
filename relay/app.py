"""Ephemeral, OIDC-agnostic OTP relay server.

Forwards 4-8 digit verification codes from a phone to desktop listeners over
Server-Sent Events strictly in memory. OTPs are never written to disk or logs.
"""

from __future__ import annotations

import asyncio
import hashlib
import hmac
import html
import json
import os
import re
import secrets
import threading
import time
import unicodedata
from collections import deque
from collections.abc import AsyncIterator, Callable
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any
from urllib.parse import parse_qs, urlsplit

import uvicorn
from signin_window.connections import page
from signin_window.oidc import PAGE_HEADERS, BrowserAuth, OIDCConfig
from starlette.applications import Starlette
from starlette.requests import Request
from starlette.responses import HTMLResponse, PlainTextResponse, RedirectResponse, Response, StreamingResponse
from starlette.routing import BaseRoute, Route

_CODE_RE = re.compile(r"^[0-9]{4,8}$")
_TOKEN_ID_RE = re.compile(r"^[A-Za-z0-9_-]{8,64}$")
_MAX_BODY_BYTES = 256
_MAX_SOURCE_LEN = 16
_DEFAULT_SOURCE = "Phone"
_RATE_LIMIT_MAX = 10
_RATE_LIMIT_WINDOW_SECONDS = 60.0
_MAX_STREAMS_PER_SUB = 4
_STREAM_QUEUE_MAXSIZE = 8
_FLAP_WINDOW_SECONDS = 60.0
_FLAP_REPLACEMENT_LIMIT = 6
_WRITE_TOKEN_TTL_SECONDS = 90 * 24 * 60 * 60
_READ_TOKEN_TTL_SECONDS = 30 * 24 * 60 * 60
_TOKEN_TTL_SECONDS = _WRITE_TOKEN_TTL_SECONDS
_DEFAULT_KEEPALIVE_SECONDS = 25.0
_VALID_ROLES = frozenset({"write", "read"})

_EXTRA_STYLE = """
<style>
.otp-grid{display:grid;gap:1rem;margin:1.2rem 0}
.otp-card{padding:1rem 1.15rem;background:var(--surface);border:1px solid var(--line);
border-radius:var(--radius);box-shadow:var(--shadow)}
.otp-card h2{margin:0 0 .65rem;font-size:1rem;font-weight:650}
.otp-table{width:100%;border-collapse:collapse;font-size:.9rem}
.otp-table th,.otp-table td{padding:.5rem .6rem;text-align:left;border-bottom:1px solid var(--line);vertical-align:middle}
.otp-table th{color:var(--muted);font-weight:600;font-size:.82rem;text-transform:uppercase;letter-spacing:.04em}
.otp-badge{display:inline-block;padding:.12rem .5rem;border-radius:999px;font-size:.78rem;font-weight:600;
border:1px solid var(--line);background:var(--bg)}
.otp-form{display:flex;flex-wrap:wrap;gap:.7rem;align-items:flex-end}
.otp-field{display:flex;flex-direction:column;gap:.25rem;min-width:10rem}
.otp-field label{font-size:.82rem;color:var(--muted);font-weight:600}
.otp-field input,.otp-field select{padding:.45rem .6rem;border:1px solid var(--line);border-radius:var(--radius);
background:var(--bg);color:var(--text);font:inherit}
.otp-secret{display:flex;flex-wrap:wrap;align-items:center;gap:.6rem;padding:.7rem .85rem;margin:.6rem 0 1rem;
background:var(--bg);border:1px solid var(--line);border-radius:var(--radius)}
.otp-secret code{flex:1 1 16rem;min-width:0;overflow-wrap:anywhere;user-select:all;font-size:.92rem}
.otp-snippet{margin:.85rem 0}
.otp-snippet h3{margin:0 0 .35rem;font-size:.9rem;font-weight:650}
.otp-snippet pre{margin:0;padding:.75rem .9rem;overflow-x:auto;background:var(--bg);border:1px solid var(--line);
border-radius:var(--radius);font-size:.84rem;line-height:1.45}
.otp-footer{margin-top:1.5rem;padding-top:1rem;border-top:1px solid var(--line)}
.otp-inline{margin:0;display:inline}
.otp-inline button{padding:.25rem .65rem;font-size:.82rem;min-height:0}
</style>
""".strip()


def normalize_base_path(raw: str) -> str:
    """Normalize an optional mount subpath such as '' or '/otp'."""
    cleaned = raw.strip().rstrip("/")
    if not cleaned or cleaned == "/":
        return ""
    if not cleaned.startswith("/"):
        cleaned = "/" + cleaned
    if any(seg in ("", ".", "..") for seg in cleaned.split("/")[1:]):
        raise ValueError(f"Invalid base path: {raw!r}")
    return cleaned


def _parse_bool_env(name: str, default: bool = False) -> bool:
    raw = os.environ.get(name)
    if raw is None:
        return default
    return raw.strip().lower() in ("1", "true", "yes", "on")


@dataclass(frozen=True)
class Settings:
    oidc_issuer: str
    oidc_client_id: str
    public_url: str
    state_dir: Path
    required_group: str = ""
    base_path: str = ""
    host: str = "0.0.0.0"
    port: int = 8080
    oidc_client_secret: str | None = None
    allow_loopback_http: bool = False


def load_settings() -> Settings:
    return Settings(
        oidc_issuer=os.environ["OTP_RELAY_OIDC_ISSUER"].strip().rstrip("/"),
        oidc_client_id=os.environ["OTP_RELAY_OIDC_CLIENT_ID"].strip(),
        public_url=os.environ["OTP_RELAY_PUBLIC_URL"].strip().rstrip("/"),
        required_group=os.environ.get("OTP_RELAY_REQUIRED_GROUP", "").strip(),
        state_dir=Path(os.environ.get("OTP_RELAY_STATE_DIR", "/data")),
        base_path=normalize_base_path(os.environ.get("OTP_RELAY_BASE_PATH", "")),
        host=os.environ.get("OTP_RELAY_HOST", "0.0.0.0").strip() or "0.0.0.0",
        port=int(os.environ.get("OTP_RELAY_PORT", "8080")),
        oidc_client_secret=os.environ.get("OTP_RELAY_OIDC_CLIENT_SECRET", "").strip() or None,
        allow_loopback_http=_parse_bool_env("OTP_RELAY_ALLOW_LOOPBACK_HTTP", False),
    )


def _sha256_hex(value: str) -> str:
    return hashlib.sha256(value.encode("utf-8")).hexdigest()


def _sanitize_source(raw: str | None) -> str:
    if raw is None:
        return _DEFAULT_SOURCE
    cleaned = "".join(
        ch for ch in raw if ch.isprintable() and not unicodedata.category(ch).startswith("C")
    ).strip()
    cleaned = cleaned[:_MAX_SOURCE_LEN].strip()
    return cleaned or _DEFAULT_SOURCE


def _sanitize_label(raw: str | None, role: str) -> str:
    if not raw:
        return "Phone" if role == "write" else "Desktop"
    cleaned = "".join(
        ch for ch in raw if ch.isprintable() and not unicodedata.category(ch).startswith("C")
    ).strip()[:64]
    return cleaned or ("Phone" if role == "write" else "Desktop")


def _format_utc(timestamp: float) -> str:
    return datetime.fromtimestamp(timestamp, tz=timezone.utc).strftime("%Y-%m-%d %H:%M UTC")


def _extract_bearer(request: Request) -> str | None:
    auth_header = request.headers.get("authorization", "")
    parts = auth_header.split(None, 1)
    if len(parts) != 2 or parts[0].lower() != "bearer":
        return None
    token = parts[1].strip()
    return token or None


@dataclass(frozen=True)
class TokenRecord:
    id: str
    sub: str
    role: str
    label: str
    token_hash: str
    created_at: float
    expires_at: float

    def to_dict(self) -> dict[str, Any]:
        return {
            "id": self.id,
            "sub": self.sub,
            "role": self.role,
            "label": self.label,
            "token_hash": self.token_hash,
            "created_at": self.created_at,
            "expires_at": self.expires_at,
        }

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> TokenRecord:
        role = str(data["role"])
        if role not in _VALID_ROLES:
            raise ValueError(f"Unsupported token role: {role!r}")
        return cls(
            id=str(data["id"]),
            sub=str(data["sub"]),
            role=role,
            label=str(data.get("label", "")),
            token_hash=str(data["token_hash"]),
            created_at=float(data["created_at"]),
            expires_at=float(data["expires_at"]),
        )


class TokenLimitExceededError(Exception):
    pass


class TokenStore:
    """In-memory cached, atomic 0600 JSON store for hashed bearer tokens."""

    MAX_TOKENS_PER_SUB = 32

    def __init__(self, state_dir: Path, *, clock: Callable[[], float] = time.time) -> None:
        self._state_dir = Path(state_dir)
        self._state_dir.mkdir(parents=True, mode=0o700, exist_ok=True)
        self._path = self._state_dir / "tokens.json"
        self._clock = clock
        self._lock = threading.Lock()
        self._tokens: list[TokenRecord] = []
        self._load()

    @property
    def path(self) -> Path:
        return self._path

    def _load(self) -> None:
        if not self._path.exists() and not self._path.is_symlink():
            self._tokens = []
            return
        st = os.lstat(self._path)
        if not os.path.isfile(self._path) or os.path.islink(self._path):
            raise ValueError("tokens.json must be a regular non-symlink file")
        if (st.st_mode & 0o077) != 0:
            os.chmod(self._path, 0o600)
        raw = json.loads(self._path.read_text(encoding="utf-8"))
        items = raw.get("tokens", []) if isinstance(raw, dict) else []
        now = float(self._clock())
        loaded: list[TokenRecord] = []
        for item in items:
            if not isinstance(item, dict):
                continue
            rec = TokenRecord.from_dict(item)
            if rec.role == "read":
                capped_expiry = min(rec.expires_at, rec.created_at + _READ_TOKEN_TTL_SECONDS)
                if capped_expiry != rec.expires_at:
                    rec = TokenRecord(
                        id=rec.id,
                        sub=rec.sub,
                        role=rec.role,
                        label=rec.label,
                        token_hash=rec.token_hash,
                        created_at=rec.created_at,
                        expires_at=capped_expiry,
                    )
            if rec.expires_at > now:
                loaded.append(rec)
        self._tokens = loaded

    def _prune_expired_locked(self, now: float) -> None:
        self._tokens = [token for token in self._tokens if token.expires_at > now]

    def _persist_locked(self, tokens: list[TokenRecord] | None = None) -> None:
        target = self._tokens if tokens is None else tokens
        payload = json.dumps(
            {"version": 1, "tokens": [token.to_dict() for token in target]},
            indent=2,
            sort_keys=True,
        ).encode("utf-8")
        tmp_path = self._state_dir / f".tokens.json.{secrets.token_hex(8)}.tmp"
        fd = os.open(tmp_path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        try:
            with os.fdopen(fd, "wb") as handle:
                handle.write(payload)
                handle.flush()
                os.fsync(handle.fileno())
            os.chmod(tmp_path, 0o600)
            os.replace(tmp_path, self._path)
            os.chmod(self._path, 0o600)
        except Exception:
            try:
                tmp_path.unlink(missing_ok=True)
            except OSError:
                pass
            raise

    def mint(self, *, sub: str, role: str, label: str | None = None) -> tuple[TokenRecord, str]:
        if role not in _VALID_ROLES:
            raise ValueError(f"Invalid role: {role!r}")
        now = float(self._clock())
        ttl = _READ_TOKEN_TTL_SECONDS if role == "read" else _WRITE_TOKEN_TTL_SECONDS
        plaintext = secrets.token_urlsafe(32)
        record = TokenRecord(
            id=f"tok_{secrets.token_urlsafe(12)}",
            sub=sub,
            role=role,
            label=_sanitize_label(label, role),
            token_hash=_sha256_hex(plaintext),
            created_at=now,
            expires_at=now + ttl,
        )
        with self._lock:
            pruned = [token for token in self._tokens if token.expires_at > now]
            active_for_sub = sum(1 for token in pruned if token.sub == sub)
            if active_for_sub >= self.MAX_TOKENS_PER_SUB:
                raise TokenLimitExceededError("maximum active tokens reached for user")
            updated = [*pruned, record]
            self._persist_locked(updated)
            self._tokens = updated
        return record, plaintext

    def active_ids(self) -> set[str]:
        now = float(self._clock())
        with self._lock:
            return {token.id for token in self._tokens if token.expires_at > now}

    def list_for_sub(self, sub: str) -> list[TokenRecord]:
        with self._lock:
            return sorted(
                (t for t in reversed(self._tokens) if t.sub == sub),
                key=lambda t: t.created_at,
                reverse=True,
            )

    def revoke(self, *, sub: str, token_id: str) -> bool:
        with self._lock:
            for index, token in enumerate(self._tokens):
                if token.id == token_id and token.sub == sub:
                    updated = [*self._tokens[:index], *self._tokens[index + 1 :]]
                    self._persist_locked(updated)
                    self._tokens = updated
                    return True
            return False

    def verify(self, raw_token: str) -> TokenRecord | None:
        """Constant-time hash lookup against in-memory token records (no disk I/O)."""
        candidate = _sha256_hex(raw_token)
        now = float(self._clock())
        matched: TokenRecord | None = None
        with self._lock:
            snapshot = tuple(self._tokens)
        for token in snapshot:
            if hmac.compare_digest(candidate, token.token_hash):
                matched = token
        if matched is None or matched.expires_at <= now:
            return None
        return matched


class SlidingWindowRateLimiter:
    """In-memory per-token sliding window rate limiter."""

    def __init__(
        self,
        *,
        limit: int = _RATE_LIMIT_MAX,
        window_seconds: float = _RATE_LIMIT_WINDOW_SECONDS,
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        self._limit = limit
        self._window = window_seconds
        self._clock = clock
        self._hits: dict[str, deque[float]] = {}
        self._lock = threading.Lock()

    def allow(self, key: str) -> bool:
        now = float(self._clock())
        cutoff = now - self._window
        with self._lock:
            stale_keys = [
                k for k, q in self._hits.items() if k != key and (not q or q[-1] <= cutoff)
            ]
            for stale_key in stale_keys:
                self._hits.pop(stale_key, None)
            bucket = self._hits.get(key)
            if bucket is None:
                bucket = deque()
                self._hits[key] = bucket
            while bucket and bucket[0] <= cutoff:
                bucket.popleft()
            if len(bucket) >= self._limit:
                return False
            bucket.append(now)
            return True

    def drop(self, key: str) -> None:
        with self._lock:
            self._hits.pop(key, None)


@dataclass(frozen=True)
class OtpEvent:
    code: str
    source: str

    def format_sse(self) -> str:
        return f"event: otp\ndata: code={self.code}\ndata: source={self.source}\n\n"


class StreamFlapError(Exception):
    pass


class _StreamSubscription:
    def __init__(self, *, sub: str, token_id: str) -> None:
        self.sub = sub
        self.token_id = token_id
        self.queue: asyncio.Queue[OtpEvent | str | None] = asyncio.Queue(maxsize=_STREAM_QUEUE_MAXSIZE)
        self.closed = False

    def publish(self, event: OtpEvent) -> None:
        if self.closed:
            return
        if self.queue.full():
            try:
                self.queue.get_nowait()
            except asyncio.QueueEmpty:
                pass
        try:
            self.queue.put_nowait(event)
        except asyncio.QueueFull:
            pass

    def close(self, *, replaced: bool = False) -> None:
        if self.closed:
            return
        self.closed = True
        while self.queue.full():
            try:
                self.queue.get_nowait()
            except asyncio.QueueEmpty:
                break
        if replaced:
            try:
                self.queue.put_nowait("event: replaced\ndata: reason=superseded\n\n")
            except asyncio.QueueFull:
                pass
            if self.queue.full():
                try:
                    self.queue.get_nowait()
                except asyncio.QueueEmpty:
                    pass
        try:
            self.queue.put_nowait(None)
        except asyncio.QueueFull:
            pass


class StreamBroker:
    """In-memory per-subject SSE fan-out broker."""

    def __init__(
        self,
        *,
        max_streams_per_sub: int = _MAX_STREAMS_PER_SUB,
        flap_window_seconds: float = _FLAP_WINDOW_SECONDS,
        flap_limit: int = _FLAP_REPLACEMENT_LIMIT,
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        self._max_streams_per_sub = max_streams_per_sub
        self._flap_window = flap_window_seconds
        self._flap_limit = flap_limit
        self._clock = clock
        self._by_sub: dict[str, set[_StreamSubscription]] = {}
        self._replacements: dict[str, deque[float]] = {}

    def _record_replacement(self, token_id: str) -> int:
        now = float(self._clock())
        cutoff = now - self._flap_window
        for stale_id in [k for k, q in self._replacements.items() if k != token_id and (not q or q[-1] <= cutoff)]:
            self._replacements.pop(stale_id, None)
        bucket = self._replacements.setdefault(token_id, deque())
        while bucket and bucket[0] <= cutoff:
            bucket.popleft()
        bucket.append(now)
        return len(bucket)

    def recent_replacements(self, token_id: str) -> int:
        now = float(self._clock())
        cutoff = now - self._flap_window
        bucket = self._replacements.get(token_id)
        if not bucket:
            return 0
        while bucket and bucket[0] <= cutoff:
            bucket.popleft()
        if not bucket:
            self._replacements.pop(token_id, None)
            return 0
        return len(bucket)

    def subscribe(self, *, sub: str, token_id: str) -> _StreamSubscription | None:
        active = self._by_sub.setdefault(sub, set())
        replaced_any = False
        # Enforce at most one live SSE stream per read token so a stolen token
        # cannot silently co-listen alongside the legitimate desktop listener.
        for existing in list(active):
            if existing.token_id == token_id:
                existing.close(replaced=True)
                active.discard(existing)
                replaced_any = True
        if replaced_any:
            count = self._record_replacement(token_id)
            if count >= self._flap_limit:
                raise StreamFlapError("token stream flapping")
        if len(active) >= self._max_streams_per_sub:
            return None
        subscription = _StreamSubscription(sub=sub, token_id=token_id)
        active.add(subscription)
        return subscription

    def active_streams_for_token(self, token_id: str) -> int:
        count = 0
        for active in self._by_sub.values():
            for subscription in active:
                if subscription.token_id == token_id and not subscription.closed:
                    count += 1
        return count

    def unsubscribe(self, subscription: _StreamSubscription) -> None:
        active = self._by_sub.get(subscription.sub)
        if active is not None:
            active.discard(subscription)
            if not active:
                self._by_sub.pop(subscription.sub, None)

    def publish(self, *, sub: str, event: OtpEvent) -> None:
        active = self._by_sub.get(sub)
        if not active:
            return
        for subscription in list(active):
            subscription.publish(event)

    def revoke_token(self, token_id: str) -> None:
        self._replacements.pop(token_id, None)
        for sub, active in list(self._by_sub.items()):
            for subscription in list(active):
                if subscription.token_id == token_id:
                    subscription.close()
                    active.discard(subscription)
            if not active:
                self._by_sub.pop(sub, None)


class _TrackedStreamingResponse(StreamingResponse):
    """Ensures SSE subscription slots are released even if disconnected pre-iteration."""

    def __init__(
        self,
        content: AsyncIterator[str],
        *,
        broker: StreamBroker,
        subscription: _StreamSubscription,
        status_code: int = 200,
        headers: dict[str, str] | None = None,
        media_type: str | None = None,
    ) -> None:
        super().__init__(content, status_code=status_code, headers=headers, media_type=media_type)
        self._broker = broker
        self._subscription = subscription

    async def __call__(self, scope: Any, receive: Any, send: Any) -> None:
        try:
            await super().__call__(scope, receive, send)
        finally:
            self._subscription.close()
            self._broker.unsubscribe(self._subscription)


class _PayloadTooLargeError(Exception):
    pass


class _UnsupportedMediaTypeError(Exception):
    pass


class _InvalidPayloadError(Exception):
    pass


async def _read_bounded_body(request: Request, *, max_bytes: int = _MAX_BODY_BYTES) -> bytes:
    content_length = request.headers.get("content-length")
    if content_length is not None:
        try:
            declared = int(content_length)
        except ValueError as exc:
            raise _InvalidPayloadError("invalid content-length") from exc
        if declared < 0:
            raise _InvalidPayloadError("invalid content-length")
        if declared > max_bytes:
            raise _PayloadTooLargeError()

    chunks: list[bytes] = []
    total = 0
    async for chunk in request.stream():
        total += len(chunk)
        if total > max_bytes:
            raise _PayloadTooLargeError()
        chunks.append(chunk)
    return b"".join(chunks)


async def _read_urlencoded_form(request: Request, *, max_bytes: int = 4096) -> dict[str, str]:
    raw = await _read_bounded_body(request, max_bytes=max_bytes)
    try:
        decoded = raw.decode("utf-8")
    except UnicodeDecodeError as exc:
        raise _InvalidPayloadError("invalid form encoding") from exc
    parsed = parse_qs(decoded, keep_blank_values=True)
    return {key: values[0] for key, values in parsed.items() if values}


def _parse_otp_payload(raw_body: bytes, content_type_header: str) -> OtpEvent:
    media_type = content_type_header.split(";", 1)[0].strip().lower()
    if media_type == "application/json":
        try:
            parsed = json.loads(raw_body.decode("utf-8"))
        except (UnicodeDecodeError, json.JSONDecodeError) as exc:
            raise _InvalidPayloadError("invalid json") from exc
        if not isinstance(parsed, dict):
            raise _InvalidPayloadError("json body must be an object")
        code_val = parsed.get("code")
        source_val = parsed.get("source")
        if not isinstance(code_val, str):
            raise _InvalidPayloadError("code must be a string")
        if source_val is not None and not isinstance(source_val, str):
            raise _InvalidPayloadError("source must be a string")
        code = code_val.strip()
        source = _sanitize_source(source_val)
    elif media_type in ("", "text/plain"):
        try:
            text = raw_body.decode("utf-8")
        except UnicodeDecodeError as exc:
            raise _InvalidPayloadError("invalid utf-8") from exc
        lines = [line.strip() for line in text.splitlines() if line.strip()]
        if not lines:
            raise _InvalidPayloadError("empty body")
        if len(lines) == 1 and "=" not in lines[0]:
            code = lines[0]
            source = _DEFAULT_SOURCE
        else:
            fields: dict[str, str] = {}
            for line in lines:
                if "=" not in line:
                    raise _InvalidPayloadError("malformed key=value line")
                key, value = line.split("=", 1)
                key = key.strip().lower()
                if key not in ("code", "source"):
                    raise _InvalidPayloadError("unknown field")
                fields[key] = value.strip()
            if "code" not in fields:
                raise _InvalidPayloadError("missing code")
            code = fields["code"]
            source = _sanitize_source(fields.get("source"))
    else:
        raise _UnsupportedMediaTypeError()

    if not _CODE_RE.fullmatch(code):
        raise _InvalidPayloadError("code must be 4-8 ASCII digits")
    return OtpEvent(code=code, source=source)


def _endpoint_base_url(public_url: str, base_path: str) -> str:
    trimmed = public_url.rstrip("/")
    if not base_path:
        return trimmed
    parsed_path = urlsplit(trimmed).path.rstrip("/")
    if parsed_path == base_path or parsed_path.endswith(base_path):
        return trimmed
    return trimmed + base_path


def _render_snippets(endpoint_base: str, role: str, plaintext: str) -> str:
    api_otp = f"{endpoint_base}/api/otp"
    if role == "write":
        curl_snippet = (
            f"curl -fsS -X POST '{api_otp}' \\\n"
            f"  -H 'Authorization: Bearer {plaintext}' \\\n"
            "  -H 'Content-Type: text/plain' \\\n"
            "  --data-binary $'code=482910\\nsource=iPhone'"
        )
        shortcut_url = "https://raw.githubusercontent.com/benjamin-di/otp-clipboard/main/relay/ios/Forward-OTP.shortcut"
        ios_snippet = (
            f"1. Download on iPhone: {shortcut_url}\n"
            f"2. Paste Relay API URL: {api_otp}\n"
            f"3. Paste Write Token:   {plaintext}\n"
            "4. Run once unlocked (If no input -> Get Clipboard, copy 123456, tap Play -> Always Allow).\n"
            "5. Automation -> + -> Message Contains 'code' (Run Immediately) -> Run Forward-OTP (Input: Message)."
        )
        android_snippet = (
            f"Webhook URL: {api_otp}\n"
            "Method: POST\n"
            f"Header: Authorization: Bearer {plaintext}\n"
            "Header: Content-Type: application/json\n"
            'Body: {"code": "[extracted_code]", "source": "Android"}'
        )
        return (
            '<div class="otp-snippet"><h3>iPhone Shortcut (1-Tap Import)</h3>'
            f'<p><a class="button secondary" href="{html.escape(shortcut_url, quote=True)}">Download Forward-OTP.shortcut</a></p>'
            f"<pre><code>{html.escape(ios_snippet)}</code></pre></div>"
            '<div class="otp-snippet"><h3>Android SmsForwarder</h3>'
            f"<pre><code>{html.escape(android_snippet)}</code></pre></div>"
            '<div class="otp-snippet"><h3>Quick test (curl)</h3>'
            f"<pre><code>{html.escape(curl_snippet)}</code></pre></div>"
        )
    listen_snippet = (
        f"otp-relay-listen --url '{endpoint_base}' --save-token\n"
        "otp-relay-listen"
    )
    curl_stream = (
        f"curl -N -H 'Authorization: Bearer {plaintext}' '{endpoint_base}/api/stream'"
    )
    return (
        '<div class="otp-snippet"><h3>Desktop listener (otp-relay-listen)</h3>'
        f"<pre><code>{html.escape(listen_snippet)}</code></pre></div>"
        '<div class="otp-snippet"><h3>Verify stream (curl)</h3>'
        f"<pre><code>{html.escape(curl_stream)}</code></pre></div>"
    )


def _render_signed_out(login_url: str) -> str:
    body = (
        '<section class="panel">'
        '<p class="muted">Sign in to manage your OTP relay tokens.</p>'
        f'<div class="actions"><a class="button" href="{html.escape(login_url, quote=True)}">Sign in</a></div>'
        "</section>"
    )
    return page(
        "OTP Relay",
        body,
        intro="Ephemeral in-memory relay for verification codes.",
        suite=None,
        login_url=login_url,
    )


def _render_signed_in(
    *,
    base_path: str,
    endpoint_base: str,
    tokens: list[TokenRecord],
    csrf_token: str,
    now: float,
    suite: Any = None,
    minted: tuple[TokenRecord, str] | None = None,
    active_streams: dict[str, int] | None = None,
    replacements: dict[str, int] | None = None,
    last_used: dict[str, float] | None = None,
) -> str:
    login_url = f"{base_path}/connections/login"
    logout_url = f"{base_path}/connections/logout"
    mint_url = f"{base_path}/tokens"

    parts = [_EXTRA_STYLE, '<div class="otp-grid">']

    if minted is not None:
        record, plaintext = minted
        parts.append(
            '<section class="otp-card">'
            f'<h2>New {html.escape(record.role)} token created (<code id="minted-token-id">{html.escape(record.id)}</code>)</h2>'
            "<p>Copy this token now. It is stored only as a SHA-256 hash and will not be shown again.</p>"
            f'<div class="otp-secret"><code id="minted-token">{html.escape(plaintext)}</code>'
            '<button type="button" class="secondary" data-copy-code="minted-token" '
            'data-copied="Token copied">Copy token</button></div>'
            f"{_render_snippets(endpoint_base, record.role, plaintext)}"
            "</section>"
        )

    parts.append(
        '<section class="otp-card">'
        "<h2>Create token</h2>"
        f'<form class="otp-form" method="post" action="{html.escape(mint_url, quote=True)}">'
        f'<input type="hidden" name="csrf_token" value="{html.escape(csrf_token, quote=True)}">'
        '<div class="otp-field"><label for="role">Role</label>'
        '<select id="role" name="role">'
        '<option value="write">write (phone sender)</option>'
        '<option value="read">read (desktop listener)</option>'
        "</select></div>"
        '<div class="otp-field"><label for="label">Label</label>'
        '<input id="label" name="label" type="text" maxlength="64" placeholder="e.g. My iPhone or Laptop"></div>'
        '<button type="submit">Mint token</button>'
        "</form></section>"
    )

    parts.append('<section class="otp-card"><h2>Your tokens</h2>')
    if not tokens:
        parts.append('<p class="muted">No tokens yet. Mint a write token for your phone and a read token for your desktop.</p>')
    else:
        parts.append(
            '<table class="otp-table"><thead><tr>'
            "<th>ID</th><th>Role</th><th>Label</th><th>Status</th><th>Last used</th><th>Created</th><th>Expires</th><th></th>"
            "</tr></thead><tbody>"
        )
        for token in tokens:
            revoke_url = f"{base_path}/tokens/{token.id}/revoke"
            expired_tag = " (expired)" if token.expires_at <= now else ""
            stream_count = (active_streams or {}).get(token.id, 0)
            rep_count = (replacements or {}).get(token.id, 0)
            if token.role == "read":
                status_text = f"{stream_count} active" if stream_count > 0 else "Idle"
                if rep_count > 0:
                    status_text = f"{status_text} ({rep_count} replaced)"
            else:
                status_text = "—"
            used_ts = (last_used or {}).get(token.id)
            last_used_text = _format_utc(used_ts) if used_ts is not None else "—"
            parts.append(
                "<tr>"
                f"<td><code>{html.escape(token.id)}</code></td>"
                f'<td><span class="otp-badge">{html.escape(token.role)}</span></td>'
                f"<td>{html.escape(token.label)}</td>"
                f"<td>{html.escape(status_text)}</td>"
                f"<td>{html.escape(last_used_text)}</td>"
                f"<td>{html.escape(_format_utc(token.created_at))}</td>"
                f"<td>{html.escape(_format_utc(token.expires_at) + expired_tag)}</td>"
                f'<td><form class="otp-inline" method="post" action="{html.escape(revoke_url, quote=True)}">'
                f'<input type="hidden" name="csrf_token" value="{html.escape(csrf_token, quote=True)}">'
                '<button type="submit" class="secondary">Revoke</button></form></td>'
                "</tr>"
            )
        parts.append("</tbody></table>")
    parts.append("</section>")

    parts.append(
        f'<div class="otp-footer"><form method="post" action="{html.escape(logout_url, quote=True)}">'
        '<button type="submit" class="secondary">Sign out</button></form></div>'
        "</div>"
    )

    return page(
        "OTP Relay",
        "".join(parts),
        intro="Ephemeral in-memory relay for verification codes.",
        suite=suite,
        login_url=login_url,
    )


def create_app(
    settings: Settings | None = None,
    *,
    auth: Any = None,
    clock: Callable[[], float] | None = None,
    keepalive_seconds: float = _DEFAULT_KEEPALIVE_SECONDS,
) -> Any:
    cfg = settings or load_settings()
    base_path = normalize_base_path(cfg.base_path)
    wall_clock = clock or time.time
    mono_clock = clock or time.monotonic

    cfg.state_dir.mkdir(parents=True, mode=0o700, exist_ok=True)
    token_store = TokenStore(cfg.state_dir, clock=wall_clock)
    rate_limiter = SlidingWindowRateLimiter(clock=mono_clock)
    broker = StreamBroker(clock=mono_clock)
    last_used: dict[str, float] = {}
    csrf_secret = secrets.token_bytes(32)

    if auth is None:
        browser_dir = cfg.state_dir / "browser"
        browser_dir.mkdir(parents=True, mode=0o700, exist_ok=True)
        public_path = urlsplit(cfg.public_url).path.rstrip("/")
        if public_path != base_path:
            raise ValueError(
                f"OTP_RELAY_PUBLIC_URL path {public_path!r} must match OTP_RELAY_BASE_PATH {base_path!r}"
            )
        home_path = "/"
        auth = BrowserAuth(
            OIDCConfig(
                issuer=cfg.oidc_issuer,
                client_id=cfg.oidc_client_id,
                public_url=cfg.public_url,
                state_dir=browser_dir,
                cookie_name="__Host-otp-relay",
                required_group=cfg.required_group,
                client_secret=cfg.oidc_client_secret,
                allow_loopback_http=cfg.allow_loopback_http,
            ),
            clock=wall_clock,
            home=home_path,
        )

    endpoint_base = _endpoint_base_url(cfg.public_url, base_path)
    login_url = f"{base_path}/connections/login"

    def _csrf_token(request: Request, sub: str) -> str:
        cookie_name = getattr(auth, "cookie", "__Host-otp-relay")
        sid = request.cookies.get(cookie_name, "")
        msg = f"{sub}:{sid}".encode("utf-8")
        return hmac.new(csrf_secret, msg, hashlib.sha256).hexdigest()

    def _csrf_ok(request: Request, sub: str, submitted: str | None) -> bool:
        if not submitted or not isinstance(submitted, str):
            return False
        expected = _csrf_token(request, sub)
        return hmac.compare_digest(submitted, expected)

    def _suite_for(request: Request) -> Any:
        suite_fn = getattr(auth, "suite", None)
        return suite_fn(request) if callable(suite_fn) else None

    async def health(_request: Request) -> Response:
        return PlainTextResponse("ok", status_code=200, headers={"Cache-Control": "no-store"})

    async def post_otp(request: Request) -> Response:
        raw_token = _extract_bearer(request)
        if raw_token is None:
            return PlainTextResponse("unauthorized", status_code=401, headers={"Cache-Control": "no-store"})
        record = token_store.verify(raw_token)
        if record is None:
            return PlainTextResponse("unauthorized", status_code=401, headers={"Cache-Control": "no-store"})
        if record.role != "write":
            return PlainTextResponse("forbidden", status_code=403, headers={"Cache-Control": "no-store"})
        if not rate_limiter.allow(record.id):
            return PlainTextResponse("rate limit exceeded", status_code=429, headers={"Cache-Control": "no-store"})

        try:
            raw_body = await _read_bounded_body(request, max_bytes=_MAX_BODY_BYTES)
            event = _parse_otp_payload(raw_body, request.headers.get("content-type", ""))
        except _PayloadTooLargeError:
            return PlainTextResponse("payload too large", status_code=413, headers={"Cache-Control": "no-store"})
        except _UnsupportedMediaTypeError:
            return PlainTextResponse("unsupported media type", status_code=415, headers={"Cache-Control": "no-store"})
        except _InvalidPayloadError:
            return PlainTextResponse("invalid payload", status_code=400, headers={"Cache-Control": "no-store"})

        # Re-verify after awaiting the request body so a token revoked or expired
        # while the payload was in flight cannot publish an OTP or update last_used.
        rechecked = token_store.verify(raw_token)
        if rechecked is None or rechecked.id != record.id or rechecked.role != "write":
            return PlainTextResponse("unauthorized", status_code=401, headers={"Cache-Control": "no-store"})

        last_used[record.id] = float(wall_clock())
        broker.publish(sub=record.sub, event=event)
        return Response(status_code=204, headers={"Cache-Control": "no-store"})

    async def stream_otp(request: Request) -> Response:
        if request.method == "HEAD":
            return PlainTextResponse("method not allowed", status_code=405, headers={"Cache-Control": "no-store"})
        raw_token = _extract_bearer(request)
        if raw_token is None:
            return PlainTextResponse("unauthorized", status_code=401, headers={"Cache-Control": "no-store"})
        record = token_store.verify(raw_token)
        if record is None:
            return PlainTextResponse("unauthorized", status_code=401, headers={"Cache-Control": "no-store"})
        if record.role != "read":
            return PlainTextResponse("forbidden", status_code=403, headers={"Cache-Control": "no-store"})

        try:
            subscription = broker.subscribe(sub=record.sub, token_id=record.id)
        except StreamFlapError:
            return PlainTextResponse(
                "stream conflict: token flapping; check for duplicate listener or revoke token",
                status_code=429,
                headers={"Cache-Control": "no-store"},
            )
        if subscription is None:
            return PlainTextResponse("too many streams", status_code=429, headers={"Cache-Control": "no-store"})
        last_used[record.id] = float(wall_clock())

        async def event_generator() -> AsyncIterator[str]:
            try:
                while True:
                    remaining = record.expires_at - float(wall_clock())
                    if remaining <= 0:
                        break
                    try:
                        item = await asyncio.wait_for(
                            subscription.queue.get(),
                            timeout=min(keepalive_seconds, remaining),
                        )
                    except asyncio.TimeoutError:
                        if subscription.closed or record.expires_at <= float(wall_clock()):
                            break
                        yield ": keepalive\n\n"
                        continue
                    if item is None:
                        break
                    if isinstance(item, str):
                        frame = item
                        item = None
                        yield frame
                        continue
                    if subscription.closed or record.expires_at <= float(wall_clock()):
                        item = None
                        break
                    frame = item.format_sse()
                    item = None
                    yield frame
            finally:
                subscription.close()
                broker.unsubscribe(subscription)

        return _TrackedStreamingResponse(
            event_generator(),
            broker=broker,
            subscription=subscription,
            status_code=200,
            media_type="text/event-stream; charset=utf-8",
            headers={
                "Cache-Control": "no-store",
                "X-Accel-Buffering": "no",
            },
        )

    def _active_streams_map(tokens: list[TokenRecord]) -> dict[str, int]:
        return {token.id: broker.active_streams_for_token(token.id) for token in tokens if token.role == "read"}

    def _replacements_map(tokens: list[TokenRecord]) -> dict[str, int]:
        return {token.id: broker.recent_replacements(token.id) for token in tokens if token.role == "read"}

    def _prune_last_used() -> None:
        valid = token_store.active_ids()
        for stale_id in [key for key in last_used if key not in valid]:
            last_used.pop(stale_id, None)

    async def home(request: Request) -> Response:
        person = auth.identity(request)
        if person is None:
            content = _render_signed_out(login_url)
        else:
            _prune_last_used()
            sub = str(person["sub"])
            user_tokens = token_store.list_for_sub(sub)
            content = _render_signed_in(
                base_path=base_path,
                endpoint_base=endpoint_base,
                tokens=user_tokens,
                csrf_token=_csrf_token(request, sub),
                now=float(wall_clock()),
                suite=_suite_for(request),
                active_streams=_active_streams_map(user_tokens),
                replacements=_replacements_map(user_tokens),
                last_used=last_used,
            )
        return HTMLResponse(content, status_code=200, headers=PAGE_HEADERS)

    async def redirect_base(_request: Request) -> Response:
        return RedirectResponse(f"{base_path}/", status_code=307)

    async def mint_token(request: Request) -> Response:
        person = auth.identity(request)
        if person is None:
            return PlainTextResponse("unauthorized", status_code=401, headers=PAGE_HEADERS)
        if not auth.origin_ok(request):
            return PlainTextResponse("forbidden", status_code=403, headers=PAGE_HEADERS)
        sub = str(person["sub"])
        try:
            form = await _read_urlencoded_form(request)
        except (_PayloadTooLargeError, _InvalidPayloadError):
            return PlainTextResponse("invalid request", status_code=400, headers=PAGE_HEADERS)
        submitted_csrf = form.get("csrf_token")
        if not isinstance(submitted_csrf, str) or not _csrf_ok(request, sub, submitted_csrf):
            return PlainTextResponse("invalid csrf token", status_code=403, headers=PAGE_HEADERS)

        role = str(form.get("role", "")).strip().lower()
        if role not in _VALID_ROLES:
            return PlainTextResponse("invalid role", status_code=400, headers=PAGE_HEADERS)
        label_raw = form.get("label")
        label = label_raw if isinstance(label_raw, str) else None

        try:
            record, plaintext = token_store.mint(sub=sub, role=role, label=label)
        except TokenLimitExceededError:
            return PlainTextResponse("too many active tokens", status_code=409, headers=PAGE_HEADERS)
        user_tokens = token_store.list_for_sub(sub)
        content = _render_signed_in(
            base_path=base_path,
            endpoint_base=endpoint_base,
            tokens=user_tokens,
            csrf_token=_csrf_token(request, sub),
            now=float(wall_clock()),
            suite=_suite_for(request),
            minted=(record, plaintext),
            active_streams=_active_streams_map(user_tokens),
            replacements=_replacements_map(user_tokens),
            last_used=last_used,
        )
        return HTMLResponse(content, status_code=201, headers=PAGE_HEADERS)

    async def revoke_token(request: Request) -> Response:
        person = auth.identity(request)
        if person is None:
            return PlainTextResponse("unauthorized", status_code=401, headers=PAGE_HEADERS)
        if not auth.origin_ok(request):
            return PlainTextResponse("forbidden", status_code=403, headers=PAGE_HEADERS)
        sub = str(person["sub"])
        try:
            form = await _read_urlencoded_form(request)
        except (_PayloadTooLargeError, _InvalidPayloadError):
            return PlainTextResponse("invalid request", status_code=400, headers=PAGE_HEADERS)
        submitted_csrf = form.get("csrf_token")
        if not isinstance(submitted_csrf, str) or not _csrf_ok(request, sub, submitted_csrf):
            return PlainTextResponse("invalid csrf token", status_code=403, headers=PAGE_HEADERS)

        token_id = str(request.path_params.get("token_id", ""))
        if not _TOKEN_ID_RE.fullmatch(token_id):
            return PlainTextResponse("not found", status_code=404, headers=PAGE_HEADERS)
        if not token_store.revoke(sub=sub, token_id=token_id):
            return PlainTextResponse("not found", status_code=404, headers=PAGE_HEADERS)

        broker.revoke_token(token_id)
        rate_limiter.drop(token_id)
        last_used.pop(token_id, None)
        return RedirectResponse(f"{base_path}/", status_code=303, headers={"Cache-Control": "no-store"})

    routes: list[BaseRoute] = [
        Route(f"{base_path}/health", health, methods=["GET", "HEAD"]),
        Route(f"{base_path}/api/otp", post_otp, methods=["POST"]),
        Route(f"{base_path}/api/stream", stream_otp, methods=["GET"]),
        Route(f"{base_path}/", home, methods=["GET", "HEAD"]),
        Route(f"{base_path}/tokens", mint_token, methods=["POST"]),
        Route(f"{base_path}/tokens/{{token_id}}/revoke", revoke_token, methods=["POST"]),
        *auth.routes(prefix=f"{base_path}/connections"),
    ]
    if base_path:
        routes.append(Route(base_path, redirect_base, methods=["GET", "HEAD"]))

    starlette_app = Starlette(routes=routes)
    starlette_app.router.redirect_slashes = False
    authed_app = auth.middleware(starlette_app)
    bypass_paths = frozenset({f"{base_path}/health", f"{base_path}/api/otp", f"{base_path}/api/stream"})

    async def app(scope: dict[str, Any], receive: Any, send: Any) -> None:
        if scope["type"] == "http" and scope.get("path", "") in bypass_paths:
            await starlette_app(scope, receive, send)
            return
        await authed_app(scope, receive, send)

    return app


def main() -> None:
    settings = load_settings()
    uvicorn.run(
        create_app(settings),
        host=settings.host,
        port=settings.port,
        proxy_headers=False,
        access_log=False,
        timeout_keep_alive=65,
    )


if __name__ == "__main__":
    main()
