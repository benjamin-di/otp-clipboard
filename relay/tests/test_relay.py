"""Comprehensive test suite for the ephemeral OTP relay server."""

from __future__ import annotations

import asyncio
import contextlib
import hashlib
import json
import re
import socket
import stat
import sys
from pathlib import Path
from typing import Any
from urllib.parse import urlsplit

import httpx
import pytest
import uvicorn
from starlette.requests import HTTPConnection, Request
from starlette.responses import PlainTextResponse
from starlette.routing import Route

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import app as relay_app  # noqa: E402


class FakeClock:
    def __init__(self, start: float = 1_700_000_000.0) -> None:
        self.now = start

    def __call__(self) -> float:
        return self.now

    def advance(self, seconds: float) -> None:
        self.now += seconds


class FakeBrowserAuth:
    """Minimal BrowserAuth test double matching signin_window.oidc.BrowserAuth."""

    cookie = "__Host-otp-relay"

    def __init__(self, public_url: str) -> None:
        parsed = urlsplit(public_url)
        self.origin = f"{parsed.scheme}://{parsed.netloc}"
        self.prefix = parsed.path.rstrip("/")
        self.users: dict[str, dict[str, Any]] = {}

    def register_session(self, sid: str, sub: str, name: str = "User") -> None:
        self.users[sid] = {"sub": sub, "name": name, "groups": []}

    def identity(self, request: HTTPConnection) -> dict[str, Any] | None:
        sid = request.cookies.get(self.cookie, "")
        return self.users.get(sid)

    def origin_ok(self, request: HTTPConnection) -> bool:
        return request.headers.getlist("origin") == [self.origin]

    def suite(self, _request: HTTPConnection) -> None:
        return None

    def routes(self, prefix: str = "/connections") -> list[Route]:
        async def _stub(_request: Request) -> PlainTextResponse:
            return PlainTextResponse("ok")

        return [
            Route(prefix + "/login", _stub),
            Route(prefix + "/callback", _stub),
            Route(prefix + "/logout", _stub, methods=["POST"]),
        ]

    def middleware(self, app: Any) -> Any:
        return app


@contextlib.asynccontextmanager
async def run_live_server(asgi_app: Any):
    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sock.bind(("127.0.0.1", 0))
    port = sock.getsockname()[1]
    sock.listen(64)
    sock.setblocking(False)

    config = uvicorn.Config(asgi_app, host="127.0.0.1", port=port, log_level="error", access_log=False)
    server = uvicorn.Server(config)
    task = asyncio.create_task(server.serve(sockets=[sock]))
    try:
        while not server.started:
            await asyncio.sleep(0.01)
        yield f"http://127.0.0.1:{port}"
    finally:
        server.should_exit = True
        await asyncio.wait_for(task, timeout=5.0)
        sock.close()


def _extract_csrf(html_text: str) -> str:
    match = re.search(r'name="csrf_token"\s+value="([^"]+)"', html_text)
    assert match is not None, f"csrf_token not found in:\n{html_text[:500]}"
    return match.group(1)


def _extract_minted_token(html_text: str) -> str:
    match = re.search(r'<code id="minted-token">([^<]+)</code>', html_text)
    assert match is not None, f"minted-token not found in:\n{html_text[:500]}"
    return match.group(1)


def _extract_minted_token_id(html_text: str) -> str:
    match = re.search(r'<code id="minted-token-id">([^<]+)</code>', html_text)
    assert match is not None, f"minted-token-id not found in:\n{html_text[:500]}"
    return match.group(1)


def _extract_token_ids(html_text: str) -> list[str]:
    return re.findall(r"<td><code>(tok_[A-Za-z0-9_-]+)</code></td>", html_text)


def _build_app(
    tmp_path: Path,
    *,
    base_path: str = "",
    public_url: str = "https://relay.example.com",
    clock: FakeClock | None = None,
    keepalive_seconds: float = 25.0,
) -> tuple[Any, FakeBrowserAuth, FakeClock, Path]:
    state_dir = tmp_path / "state"
    fake_clock = clock or FakeClock()
    auth = FakeBrowserAuth(public_url)
    settings = relay_app.Settings(
        oidc_issuer="https://idp.example.com",
        oidc_client_id="otp-relay",
        public_url=public_url,
        state_dir=state_dir,
        base_path=base_path,
    )
    asgi_app = relay_app.create_app(
        settings,
        auth=auth,
        clock=fake_clock,
        keepalive_seconds=keepalive_seconds,
    )
    return asgi_app, auth, fake_clock, state_dir


async def _mint_via_ui(
    client: httpx.AsyncClient,
    *,
    sid: str,
    role: str,
    label: str = "",
    base_path: str = "",
    origin: str = "https://relay.example.com",
) -> tuple[str, str]:
    cookies = {FakeBrowserAuth.cookie: sid}
    page_resp = await client.get(f"{base_path}/", cookies=cookies)
    assert page_resp.status_code == 200
    csrf = _extract_csrf(page_resp.text)
    mint_resp = await client.post(
        f"{base_path}/tokens",
        cookies=cookies,
        headers={"Origin": origin, "Content-Type": "application/x-www-form-urlencoded"},
        data={"csrf_token": csrf, "role": role, "label": label},
    )
    assert mint_resp.status_code == 201
    plaintext = _extract_minted_token(mint_resp.text)
    token_id = _extract_minted_token_id(mint_resp.text)
    assert token_id in _extract_token_ids(mint_resp.text)
    return token_id, plaintext


def _run(coro: Any) -> Any:
    return asyncio.run(coro)


def test_health_endpoint(tmp_path: Path) -> None:
    asgi_app, _auth, _clock, _state = _build_app(tmp_path)

    async def scenario() -> None:
        async with httpx.AsyncClient(transport=httpx.ASGITransport(app=asgi_app), base_url="http://test") as client:
            resp = await client.get("/health")
            assert resp.status_code == 200
            assert resp.text == "ok"
            assert resp.headers["content-type"].startswith("text/plain")

    _run(scenario())


def test_signed_out_ui_shows_signin_only_and_rejects_unauth_mutations(tmp_path: Path) -> None:
    asgi_app, _auth, _clock, _state = _build_app(tmp_path)

    async def scenario() -> None:
        async with httpx.AsyncClient(transport=httpx.ASGITransport(app=asgi_app), base_url="http://test") as client:
            resp = await client.get("/")
            assert resp.status_code == 200
            assert "/connections/login" in resp.text
            assert "Sign in" in resp.text
            assert "Mint token" not in resp.text

            mint = await client.post(
                "/tokens",
                headers={"Origin": "https://relay.example.com"},
                data={"role": "write", "csrf_token": "anything"},
            )
            assert mint.status_code == 401

            revoke = await client.post(
                "/tokens/tok_aaaaaaaaaaaa/revoke",
                headers={"Origin": "https://relay.example.com"},
                data={"csrf_token": "anything"},
            )
            assert revoke.status_code == 401

    _run(scenario())


def test_csrf_protection_on_mint_and_revoke(tmp_path: Path) -> None:
    asgi_app, auth, _clock, _state = _build_app(tmp_path)
    auth.register_session("sid-alice", "sub-alice")

    async def scenario() -> None:
        async with httpx.AsyncClient(transport=httpx.ASGITransport(app=asgi_app), base_url="http://test") as client:
            cookies = {FakeBrowserAuth.cookie: "sid-alice"}
            home = await client.get("/", cookies=cookies)
            csrf = _extract_csrf(home.text)

            # Missing Origin header -> 403
            r1 = await client.post("/tokens", cookies=cookies, data={"csrf_token": csrf, "role": "write"})
            assert r1.status_code == 403

            # Wrong Origin header -> 403
            r2 = await client.post(
                "/tokens",
                cookies=cookies,
                headers={"Origin": "https://evil.example"},
                data={"csrf_token": csrf, "role": "write"},
            )
            assert r2.status_code == 403

            # Missing csrf_token -> 403
            r3 = await client.post(
                "/tokens",
                cookies=cookies,
                headers={"Origin": "https://relay.example.com"},
                data={"role": "write"},
            )
            assert r3.status_code == 403

            # Wrong csrf_token -> 403
            r4 = await client.post(
                "/tokens",
                cookies=cookies,
                headers={"Origin": "https://relay.example.com"},
                data={"csrf_token": "wrong", "role": "write"},
            )
            assert r4.status_code == 403

            # Valid mint succeeds
            token_id, _plain = await _mint_via_ui(client, sid="sid-alice", role="write", label="Phone")

            # Revoke with bad Origin -> 403
            r5 = await client.post(
                f"/tokens/{token_id}/revoke",
                cookies=cookies,
                headers={"Origin": "https://evil.example"},
                data={"csrf_token": csrf},
            )
            assert r5.status_code == 403

            # Revoke with bad CSRF -> 403
            r6 = await client.post(
                f"/tokens/{token_id}/revoke",
                cookies=cookies,
                headers={"Origin": "https://relay.example.com"},
                data={"csrf_token": "bad"},
            )
            assert r6.status_code == 403

    _run(scenario())


def test_token_storage_is_0600_hashed_never_plaintext_and_expires_after_90_days(tmp_path: Path) -> None:
    clock = FakeClock()
    asgi_app, auth, _clock, state_dir = _build_app(tmp_path, clock=clock)
    auth.register_session("sid-alice", "sub-alice")

    async def scenario() -> None:
        async with httpx.AsyncClient(transport=httpx.ASGITransport(app=asgi_app), base_url="http://test") as client:
            token_id, plaintext = await _mint_via_ui(client, sid="sid-alice", role="write", label="iPhone")

            tokens_file = state_dir / "tokens.json"
            assert tokens_file.exists()
            mode = stat.S_IMODE(tokens_file.stat().st_mode)
            assert mode == 0o600

            raw_text = tokens_file.read_text(encoding="utf-8")
            assert plaintext not in raw_text
            expected_hash = hashlib.sha256(plaintext.encode("utf-8")).hexdigest()
            assert expected_hash in raw_text

            # Subsequent GET / never reveals plaintext token
            home = await client.get("/", cookies={FakeBrowserAuth.cookie: "sid-alice"})
            assert token_id in home.text
            assert plaintext not in home.text

            # Valid before 90-day expiry
            ok = await client.post(
                "/api/otp",
                headers={"Authorization": f"Bearer {plaintext}", "Content-Type": "text/plain"},
                content=b"482910",
            )
            assert ok.status_code == 204

            # Advance past 90 days -> 401
            clock.advance(90 * 24 * 60 * 60 + 1)
            expired = await client.post(
                "/api/otp",
                headers={"Authorization": f"Bearer {plaintext}", "Content-Type": "text/plain"},
                content=b"482910",
            )
            assert expired.status_code == 401

    _run(scenario())


def test_auth_and_role_separation(tmp_path: Path) -> None:
    asgi_app, auth, _clock, _state = _build_app(tmp_path)
    auth.register_session("sid-alice", "sub-alice")

    async def scenario() -> None:
        async with httpx.AsyncClient(transport=httpx.ASGITransport(app=asgi_app), base_url="http://test") as client:
            _wid, write_tok = await _mint_via_ui(client, sid="sid-alice", role="write")
            _rid, read_tok = await _mint_via_ui(client, sid="sid-alice", role="read")

            # Missing / invalid tokens -> 401
            assert (await client.post("/api/otp", content=b"123456")).status_code == 401
            assert (
                await client.post("/api/otp", headers={"Authorization": "Bearer invalid"}, content=b"123456")
            ).status_code == 401
            assert (await client.get("/api/stream")).status_code == 401
            assert (await client.get("/api/stream", headers={"Authorization": "Bearer invalid"})).status_code == 401

            # Read token cannot POST /api/otp -> 403
            r_post = await client.post(
                "/api/otp",
                headers={"Authorization": f"Bearer {read_tok}", "Content-Type": "text/plain"},
                content=b"123456",
            )
            assert r_post.status_code == 403

            # Write token cannot GET /api/stream -> 403
            r_stream = await client.get("/api/stream", headers={"Authorization": f"Bearer {write_tok}"})
            assert r_stream.status_code == 403

    _run(scenario())


def test_payload_validation_limits_and_zero_disk_writes(tmp_path: Path) -> None:
    clock = FakeClock()
    asgi_app, auth, _clock, state_dir = _build_app(tmp_path, clock=clock)
    auth.register_session("sid-alice", "sub-alice")

    def snapshot_state_dir() -> dict[str, tuple[int, int, bytes]]:
        snap: dict[str, tuple[int, int, bytes]] = {}
        for path in sorted(state_dir.rglob("*")):
            if path.is_file():
                st = path.stat()
                snap[str(path.relative_to(state_dir))] = (st.st_mtime_ns, st.st_size, path.read_bytes())
        return snap

    async def scenario() -> None:
        async with httpx.AsyncClient(transport=httpx.ASGITransport(app=asgi_app), base_url="http://test") as client:
            _wid, write_tok = await _mint_via_ui(client, sid="sid-alice", role="write")
            headers = {"Authorization": f"Bearer {write_tok}"}

            # >256 bytes -> 413
            too_big = b"1" * 257
            r_big = await client.post(
                "/api/otp",
                headers={**headers, "Content-Type": "text/plain"},
                content=too_big,
            )
            assert r_big.status_code == 413

            # Invalid codes -> 400
            for bad in (b"123", b"123456789", b"12ab56", b"code=123\nsource=iPhone", b""):
                resp = await client.post(
                    "/api/otp",
                    headers={**headers, "Content-Type": "text/plain"},
                    content=bad,
                )
                assert resp.status_code == 400, f"expected 400 for {bad!r}, got {resp.status_code}"

            # Unicode digits must be rejected (strict ASCII 0-9)
            resp_uni = await client.post(
                "/api/otp",
                headers={**headers, "Content-Type": "text/plain; charset=utf-8"},
                content="١٢٣٤٥٦".encode("utf-8"),
            )
            assert resp_uni.status_code == 400

            # Malformed JSON -> 400
            resp_json = await client.post(
                "/api/otp",
                headers={**headers, "Content-Type": "application/json"},
                content=b"{not-json",
            )
            assert resp_json.status_code == 400

            # Advance clock so rate limiter resets before valid posts
            clock.advance(61)

            # Snapshot disk state before valid POST /api/otp
            before = snapshot_state_dir()
            secret_otp = "739104"
            resp_ok = await client.post(
                "/api/otp",
                headers={**headers, "Content-Type": "application/json"},
                json={"code": secret_otp, "source": "iPhone"},
            )
            assert resp_ok.status_code == 204
            after = snapshot_state_dir()

            assert before == after
            for _rel, (_mtime, _size, content) in after.items():
                assert secret_otp.encode("ascii") not in content

    _run(scenario())


def test_rate_limit_10_per_minute_per_token(tmp_path: Path) -> None:
    clock = FakeClock()
    asgi_app, auth, _clock, _state = _build_app(tmp_path, clock=clock)
    auth.register_session("sid-alice", "sub-alice")

    async def scenario() -> None:
        async with httpx.AsyncClient(transport=httpx.ASGITransport(app=asgi_app), base_url="http://test") as client:
            _w1, tok1 = await _mint_via_ui(client, sid="sid-alice", role="write", label="Phone 1")
            _w2, tok2 = await _mint_via_ui(client, sid="sid-alice", role="write", label="Phone 2")

            for i in range(10):
                resp = await client.post(
                    "/api/otp",
                    headers={"Authorization": f"Bearer {tok1}", "Content-Type": "text/plain"},
                    content=f"{100000 + i}".encode("ascii"),
                )
                assert resp.status_code == 204

            # 11th request within 60s -> 429
            blocked = await client.post(
                "/api/otp",
                headers={"Authorization": f"Bearer {tok1}", "Content-Type": "text/plain"},
                content=b"999999",
            )
            assert blocked.status_code == 429

            # Second token has its own independent limit
            other = await client.post(
                "/api/otp",
                headers={"Authorization": f"Bearer {tok2}", "Content-Type": "text/plain"},
                content=b"888888",
            )
            assert other.status_code == 204

            # After 60s window expires, tok1 works again
            clock.advance(60.1)
            allowed_again = await client.post(
                "/api/otp",
                headers={"Authorization": f"Bearer {tok1}", "Content-Type": "text/plain"},
                content=b"777777",
            )
            assert allowed_again.status_code == 204

    _run(scenario())


def test_sse_streaming_formats_keepalive_isolation_and_immediate_revocation(tmp_path: Path) -> None:
    asgi_app, auth, _clock, _state = _build_app(tmp_path, keepalive_seconds=0.15)
    auth.register_session("sid-alice", "sub-alice")
    auth.register_session("sid-bob", "sub-bob")

    async def scenario() -> None:
        async with run_live_server(asgi_app) as base_url:
            async with httpx.AsyncClient(base_url=base_url, timeout=5.0) as client:
                _aw_id, alice_write = await _mint_via_ui(client, sid="sid-alice", role="write")
                ar_id, alice_read = await _mint_via_ui(client, sid="sid-alice", role="read")
                _bw_id, bob_write = await _mint_via_ui(client, sid="sid-bob", role="write")
                _br_id, bob_read = await _mint_via_ui(client, sid="sid-bob", role="read")

                # Cross-sub UI isolation: Bob cannot see or revoke Alice's token
                bob_home = await client.get("/", cookies={FakeBrowserAuth.cookie: "sid-bob"})
                assert ar_id not in bob_home.text
                bob_csrf = _extract_csrf(bob_home.text)
                cross_revoke = await client.post(
                    f"/tokens/{ar_id}/revoke",
                    cookies={FakeBrowserAuth.cookie: "sid-bob"},
                    headers={"Origin": "https://relay.example.com"},
                    data={"csrf_token": bob_csrf},
                )
                assert cross_revoke.status_code == 404

                alice_chunks: list[str] = []
                bob_chunks: list[str] = []
                alice_closed = asyncio.Event()

                async def consume_alice() -> None:
                    async with client.stream(
                        "GET", "/api/stream", headers={"Authorization": f"Bearer {alice_read}"}
                    ) as resp:
                        assert resp.status_code == 200
                        assert resp.headers["content-type"] == "text/event-stream; charset=utf-8"
                        assert resp.headers["cache-control"] == "no-store"
                        assert resp.headers["x-accel-buffering"] == "no"
                        async for chunk in resp.aiter_text():
                            alice_chunks.append(chunk)
                    alice_closed.set()

                async def consume_bob() -> None:
                    try:
                        async with client.stream(
                            "GET", "/api/stream", headers={"Authorization": f"Bearer {bob_read}"}
                        ) as resp:
                            assert resp.status_code == 200
                            async for chunk in resp.aiter_text():
                                bob_chunks.append(chunk)
                    except asyncio.CancelledError:
                        return

                t_alice = asyncio.create_task(consume_alice())
                t_bob = asyncio.create_task(consume_bob())

                # Wait briefly for keepalive on both streams
                await asyncio.sleep(0.25)

                # 1. text/plain bare digits -> default source "Phone"
                r1 = await client.post(
                    "/api/otp",
                    headers={"Authorization": f"Bearer {alice_write}", "Content-Type": "text/plain"},
                    content=b"482910",
                )
                assert r1.status_code == 204

                # 2. text/plain key=value
                r2 = await client.post(
                    "/api/otp",
                    headers={"Authorization": f"Bearer {alice_write}", "Content-Type": "text/plain"},
                    content=b"code=1234\nsource=iPhone",
                )
                assert r2.status_code == 204

                # 3. application/json with overlong source (truncated to 16 chars)
                r3 = await client.post(
                    "/api/otp",
                    headers={"Authorization": f"Bearer {alice_write}", "Content-Type": "application/json"},
                    json={"code": "98765432", "source": "MyVeryLongDeviceName99"},
                )
                assert r3.status_code == 204

                # 4. Bob posts his own OTP -> must NOT reach Alice
                r4 = await client.post(
                    "/api/otp",
                    headers={"Authorization": f"Bearer {bob_write}", "Content-Type": "application/json"},
                    json={"code": "555555", "source": "Android"},
                )
                assert r4.status_code == 204

                await asyncio.sleep(0.15)

                # Revoke Alice's read token -> her SSE stream must close immediately
                alice_home = await client.get("/", cookies={FakeBrowserAuth.cookie: "sid-alice"})
                alice_csrf = _extract_csrf(alice_home.text)
                revoke_resp = await client.post(
                    f"/tokens/{ar_id}/revoke",
                    cookies={FakeBrowserAuth.cookie: "sid-alice"},
                    headers={"Origin": "https://relay.example.com"},
                    data={"csrf_token": alice_csrf},
                    follow_redirects=False,
                )
                assert revoke_resp.status_code == 303

                await asyncio.wait_for(alice_closed.wait(), timeout=2.0)
                await asyncio.wait_for(t_alice, timeout=2.0)

                t_bob.cancel()
                with contextlib.suppress(asyncio.CancelledError):
                    await t_bob

                alice_stream = "".join(alice_chunks)
                bob_stream = "".join(bob_chunks)

                assert ": keepalive\n\n" in alice_stream
                assert "event: otp\ndata: code=482910\ndata: source=Phone\n\n" in alice_stream
                assert "event: otp\ndata: code=1234\ndata: source=iPhone\n\n" in alice_stream
                assert "event: otp\ndata: code=98765432\ndata: source=MyVeryLongDevice\n\n" in alice_stream
                assert "555555" not in alice_stream

                assert "event: otp\ndata: code=555555\ndata: source=Android\n\n" in bob_stream
                assert "482910" not in bob_stream

                # Reconnecting with revoked token -> 401
                reconnect = await client.get("/api/stream", headers={"Authorization": f"Bearer {alice_read}"})
                assert reconnect.status_code == 401

    _run(scenario())


def test_max_4_concurrent_streams_per_sub(tmp_path: Path) -> None:
    asgi_app, auth, _clock, _state = _build_app(tmp_path, keepalive_seconds=0.1)
    auth.register_session("sid-alice", "sub-alice")

    async def scenario() -> None:
        async with run_live_server(asgi_app) as base_url:
            async with httpx.AsyncClient(base_url=base_url, timeout=5.0) as client:
                tokens = [
                    (await _mint_via_ui(client, sid="sid-alice", role="read", label=f"Laptop {i}"))[1]
                    for i in range(5)
                ]
                opened: list[asyncio.Event] = []
                tasks: list[asyncio.Task[None]] = []

                async def hold_stream(tok: str, ready: asyncio.Event) -> None:
                    try:
                        async with client.stream(
                            "GET", "/api/stream", headers={"Authorization": f"Bearer {tok}"}
                        ) as resp:
                            assert resp.status_code == 200
                            ready.set()
                            async for _chunk in resp.aiter_text():
                                pass
                    except asyncio.CancelledError:
                        return

                for tok in tokens[:4]:
                    ev = asyncio.Event()
                    opened.append(ev)
                    tasks.append(asyncio.create_task(hold_stream(tok, ev)))

                await asyncio.gather(*(asyncio.wait_for(ev.wait(), timeout=2.0) for ev in opened))

                # 5th concurrent stream (distinct read token) for the same sub -> 429
                fifth = await client.get("/api/stream", headers={"Authorization": f"Bearer {tokens[4]}"})
                assert fifth.status_code == 429

                for task in tasks:
                    task.cancel()
                await asyncio.gather(*tasks, return_exceptions=True)

    _run(scenario())


def test_subpath_otp_mounting(tmp_path: Path) -> None:
    asgi_app, auth, _clock, _state = _build_app(
        tmp_path,
        base_path="/otp",
        public_url="https://relay.example.com/otp",
        keepalive_seconds=0.15,
    )
    auth.register_session("sid-alice", "sub-alice")

    async def scenario() -> None:
        async with run_live_server(asgi_app) as base_url:
            async with httpx.AsyncClient(base_url=base_url, timeout=5.0) as client:
                # Unprefixed paths are 404
                assert (await client.get("/health")).status_code == 404

                # Prefixed health & redirect
                assert (await client.get("/otp/health")).text == "ok"
                redir = await client.get("/otp", follow_redirects=False)
                assert redir.status_code == 307
                assert redir.headers["location"] == "/otp/"

                # Mint write & read tokens under /otp
                _wid, write_tok = await _mint_via_ui(client, sid="sid-alice", role="write", base_path="/otp")
                rid, read_tok = await _mint_via_ui(client, sid="sid-alice", role="read", base_path="/otp")

                # Stream + publish under /otp
                received: list[str] = []
                done = asyncio.Event()

                async def consume() -> None:
                    async with client.stream(
                        "GET", "/otp/api/stream", headers={"Authorization": f"Bearer {read_tok}"}
                    ) as resp:
                        assert resp.status_code == 200
                        async for chunk in resp.aiter_text():
                            received.append(chunk)
                    done.set()

                consumer = asyncio.create_task(consume())
                await asyncio.sleep(0.2)

                post_resp = await client.post(
                    "/otp/api/otp",
                    headers={"Authorization": f"Bearer {write_tok}", "Content-Type": "application/json"},
                    json={"code": "654321", "source": "iPhone"},
                )
                assert post_resp.status_code == 204
                await asyncio.sleep(0.1)

                home = await client.get("/otp/", cookies={FakeBrowserAuth.cookie: "sid-alice"})
                csrf = _extract_csrf(home.text)
                rev = await client.post(
                    f"/otp/tokens/{rid}/revoke",
                    cookies={FakeBrowserAuth.cookie: "sid-alice"},
                    headers={"Origin": "https://relay.example.com"},
                    data={"csrf_token": csrf},
                    follow_redirects=False,
                )
                assert rev.status_code == 303
                assert rev.headers["location"] == "/otp/"

                await asyncio.wait_for(done.wait(), timeout=2.0)
                await asyncio.wait_for(consumer, timeout=2.0)

                joined = "".join(received)
                assert "event: otp\ndata: code=654321\ndata: source=iPhone\n\n" in joined

    _run(scenario())


def test_stream_queue_depth_8_drops_oldest_on_overflow() -> None:
    broker = relay_app.StreamBroker()
    sub = broker.subscribe(sub="sub-a", token_id="tok_12345678")
    assert sub is not None
    for i in range(12):
        broker.publish(sub="sub-a", event=relay_app.OtpEvent(code=f"{1000 + i}", source="Phone"))

    drained = []
    while not sub.queue.empty():
        item = sub.queue.get_nowait()
        assert item is not None
        drained.append(item.code)

    assert len(drained) == 8
    assert drained == [f"{1000 + i}" for i in range(4, 12)]


def test_real_browser_auth_wiring_with_subpath(tmp_path: Path) -> None:
    settings = relay_app.Settings(
        oidc_issuer="https://idp.example.com",
        oidc_client_id="otp-relay",
        public_url="https://relay.example.com/otp",
        required_group="otp-users",
        state_dir=tmp_path / "state",
        base_path="/otp",
    )
    asgi_app = relay_app.create_app(settings)

    async def scenario() -> None:
        async with httpx.AsyncClient(transport=httpx.ASGITransport(app=asgi_app), base_url="http://test") as client:
            assert (await client.get("/otp/health")).text == "ok"
            home = await client.get("/otp/")
            assert home.status_code == 200
            assert "/otp/connections/login" in home.text
            assert "Sign in" in home.text
            assert "x-frame-options" in home.headers

            # The relay renders its own login link. The return link is built
            # by BrowserAuth, which already includes the public URL prefix.
            failed = await client.get("/otp/connections/callback")
            assert failed.status_code == 403
            assert 'href="/otp/"' in failed.text

    _run(scenario())


def test_pre_iteration_disconnect_does_not_leak_stream_slots(tmp_path: Path) -> None:
    asgi_app, auth, _clock, _state = _build_app(tmp_path)
    auth.register_session("sid-alice", "sub-alice")

    async def scenario() -> None:
        async with httpx.AsyncClient(transport=httpx.ASGITransport(app=asgi_app), base_url="http://test") as client:
            _rid, read_token = await _mint_via_ui(client, sid="sid-alice", role="read")

        for _ in range(5):
            statuses: list[int] = []

            async def receive() -> dict[str, object]:
                return {"type": "http.disconnect"}

            async def send(message: dict[str, object]) -> None:
                if message["type"] == "http.response.start":
                    statuses.append(int(message["status"]))

            scope = {
                "type": "http",
                "asgi": {"version": "3.0"},
                "http_version": "1.1",
                "method": "GET",
                "scheme": "http",
                "path": "/api/stream",
                "raw_path": b"/api/stream",
                "query_string": b"",
                "headers": [(b"authorization", f"Bearer {read_token}".encode("ascii"))],
                "client": ("127.0.0.1", 12345),
                "server": ("127.0.0.1", 8080),
            }
            await asgi_app(scope, receive, send)
            assert statuses == [200]

    _run(scenario())


def test_expired_read_stream_does_not_receive_otp_during_keepalive_window(tmp_path: Path) -> None:
    clock = FakeClock()
    asgi_app, auth, _clock, _state = _build_app(tmp_path, clock=clock, keepalive_seconds=25.0)
    auth.register_session("sid-alice", "sub-alice")

    async def scenario() -> None:
        async with run_live_server(asgi_app) as base_url:
            async with httpx.AsyncClient(base_url=base_url, timeout=5.0) as client:
                _wid, write_token = await _mint_via_ui(client, sid="sid-alice", role="write")
                _rid, read_token = await _mint_via_ui(client, sid="sid-alice", role="read")

                received: list[str] = []
                stream_ready = asyncio.Event()

                async def consume() -> None:
                    async with client.stream(
                        "GET", "/api/stream", headers={"Authorization": f"Bearer {read_token}"}
                    ) as resp:
                        assert resp.status_code == 200
                        stream_ready.set()
                        async for chunk in resp.aiter_text():
                            received.append(chunk)

                task = asyncio.create_task(consume())
                await asyncio.wait_for(stream_ready.wait(), timeout=2.0)

                # Advance past 90-day TTL while stream is open, then post a new OTP
                clock.advance(relay_app._TOKEN_TTL_SECONDS + 1.0)
                # Mint a fresh write token at the new clock time
                _wid2, write_token_2 = await _mint_via_ui(client, sid="sid-alice", role="write")
                resp = await client.post(
                    "/api/otp",
                    headers={"Authorization": f"Bearer {write_token_2}", "Content-Type": "text/plain"},
                    content=b"999888",
                )
                assert resp.status_code == 204
                await asyncio.wait_for(task, timeout=2.0)
                assert "999888" not in "".join(received)

    _run(scenario())


def test_rate_limiter_evicts_stale_and_dropped_keys() -> None:
    clock = FakeClock()
    limiter = relay_app.SlidingWindowRateLimiter(limit=2, window_seconds=60.0, clock=clock)
    assert limiter.allow("tok_old")
    assert limiter.allow("tok_drop")
    limiter.drop("tok_drop")
    assert "tok_drop" not in limiter._hits

    clock.advance(61.0)
    assert limiter.allow("tok_new")
    assert "tok_old" not in limiter._hits


def test_token_store_prunes_expired_and_enforces_per_sub_cap(tmp_path: Path) -> None:
    clock = FakeClock()
    store = relay_app.TokenStore(tmp_path / "state", clock=clock)
    for i in range(store.MAX_TOKENS_PER_SUB):
        store.mint(sub="sub-a", role="write", label=f"Phone {i}")

    with pytest.raises(relay_app.TokenLimitExceededError):
        store.mint(sub="sub-a", role="write", label="Overflow")

    # Advancing past TTL prunes expired tokens on next mint
    clock.advance(relay_app._TOKEN_TTL_SECONDS + 1.0)
    rec, _raw = store.mint(sub="sub-a", role="write", label="Fresh")
    assert len(store.list_for_sub("sub-a")) == 1
    assert store.list_for_sub("sub-a")[0].id == rec.id


def test_public_url_path_mismatch_raises_value_error(tmp_path: Path) -> None:
    settings = relay_app.Settings(
        oidc_issuer="https://idp.example.com",
        oidc_client_id="otp-relay",
        public_url="https://relay.example.com",
        required_group="",
        state_dir=tmp_path / "state",
        base_path="/otp",
    )
    with pytest.raises(ValueError, match="OTP_RELAY_PUBLIC_URL"):
        relay_app.create_app(settings)


def test_trailing_slash_on_api_routes_returns_404_not_307(tmp_path: Path) -> None:
    asgi_app, _auth, _clock, _state = _build_app(
        tmp_path,
        base_path="/otp",
        public_url="https://relay.example.com/otp",
    )

    async def scenario() -> None:
        async with httpx.AsyncClient(
            transport=httpx.ASGITransport(app=asgi_app), base_url="http://test", follow_redirects=False
        ) as client:
            r1 = await client.post("/otp/api/otp/", content=b"123456")
            r2 = await client.get("/otp/api/stream/")
            assert r1.status_code == 404
            assert r2.status_code == 404

    _run(scenario())


def test_same_read_token_replaces_existing_stream_and_ui_shows_activity(tmp_path: Path) -> None:
    clock = FakeClock()
    asgi_app, auth, _clock, _state = _build_app(tmp_path, clock=clock, keepalive_seconds=0.1)
    auth.register_session("sid-alice", "sub-alice")

    async def scenario() -> None:
        async with run_live_server(asgi_app) as base_url:
            async with httpx.AsyncClient(base_url=base_url, timeout=5.0) as client:
                cookies = {FakeBrowserAuth.cookie: "sid-alice"}
                _wid, write_tok = await _mint_via_ui(client, sid="sid-alice", role="write", label="iPhone")
                _rid, read_tok = await _mint_via_ui(client, sid="sid-alice", role="read", label="Laptop")

                # Before use: Idle and —
                home_before = await client.get("/", cookies=cookies)
                assert "Idle" in home_before.text
                assert "<td>—</td>" in home_before.text

                first_ready = asyncio.Event()
                second_ready = asyncio.Event()
                first_chunks: list[str] = []
                second_chunks: list[str] = []

                async def consume(ready: asyncio.Event, sink: list[str]) -> None:
                    async with client.stream(
                        "GET", "/api/stream", headers={"Authorization": f"Bearer {read_tok}"}
                    ) as resp:
                        assert resp.status_code == 200
                        ready.set()
                        async for chunk in resp.aiter_text():
                            sink.append(chunk)

                t1 = asyncio.create_task(consume(first_ready, first_chunks))
                await asyncio.wait_for(first_ready.wait(), timeout=2.0)

                # While connected, UI shows 1 active
                home_active = await client.get("/", cookies=cookies)
                assert "1 active" in home_active.text

                # HEAD /api/stream must return 405 and NOT evict the active stream
                head_resp = await client.head("/api/stream", headers={"Authorization": f"Bearer {read_tok}"})
                assert head_resp.status_code == 405
                assert not t1.done()

                # Second connect with the same read token must close the first stream with event: replaced
                t2 = asyncio.create_task(consume(second_ready, second_chunks))
                await asyncio.wait_for(second_ready.wait(), timeout=2.0)
                await asyncio.wait_for(t1, timeout=2.0)
                assert "event: replaced\ndata: reason=superseded\n\n" in "".join(first_chunks)

                # Subsequent OTP arrives only on the second stream
                post_resp = await client.post(
                    "/api/otp",
                    headers={"Authorization": f"Bearer {write_tok}", "Content-Type": "text/plain"},
                    content=b"654321",
                )
                assert post_resp.status_code == 204
                await asyncio.sleep(0.15)
                t2.cancel()
                await asyncio.gather(t2, return_exceptions=True)

                assert "654321" not in "".join(first_chunks)
                assert "654321" in "".join(second_chunks)

                # UI shows replacement count and Last used timestamp
                home_after = await client.get("/", cookies=cookies)
                assert "1 replaced" in home_after.text
                assert "2023-11-14" in home_after.text

    _run(scenario())


def test_read_token_ttl_is_30_days_and_write_token_is_90_days(tmp_path: Path) -> None:
    clock = FakeClock()
    store = relay_app.TokenStore(tmp_path / "state", clock=clock)
    write_rec, _ = store.mint(sub="sub-a", role="write", label="Phone")
    read_rec, _ = store.mint(sub="sub-a", role="read", label="Laptop")

    assert write_rec.expires_at - write_rec.created_at == pytest.approx(90 * 24 * 60 * 60)
    assert read_rec.expires_at - read_rec.created_at == pytest.approx(30 * 24 * 60 * 60)


def test_legacy_90_day_read_token_is_clamped_to_30_days_on_load(tmp_path: Path) -> None:
    clock = FakeClock()
    state_dir = tmp_path / "state"
    state_dir.mkdir(mode=0o700)
    raw_token = "legacy-read-token-value"
    tokens_file = state_dir / "tokens.json"
    tokens_file.write_text(
        json.dumps(
            {
                "version": 1,
                "tokens": [
                    {
                        "id": "tok_legacyread12",
                        "sub": "sub-a",
                        "role": "read",
                        "label": "Old Laptop",
                        "token_hash": relay_app._sha256_hex(raw_token),
                        "created_at": clock.now,
                        "expires_at": clock.now + (90 * 24 * 60 * 60),
                    }
                ],
            }
        ),
        encoding="utf-8",
    )
    tokens_file.chmod(0o600)

    store = relay_app.TokenStore(state_dir, clock=clock)
    rec = store.verify(raw_token)
    assert rec is not None
    assert rec.expires_at == pytest.approx(clock.now + (30 * 24 * 60 * 60))

    clock.advance(30 * 24 * 60 * 60 + 1)
    assert store.verify(raw_token) is None


def test_token_store_revoke_preserves_memory_state_on_persist_failure(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    clock = FakeClock()
    store = relay_app.TokenStore(tmp_path / "state", clock=clock)
    rec, raw = store.mint(sub="sub-a", role="read", label="Laptop")

    def boom(_tokens: Any = None) -> None:
        raise OSError("disk full")

    monkeypatch.setattr(store, "_persist_locked", boom)
    with pytest.raises(OSError, match="disk full"):
        store.revoke(sub="sub-a", token_id=rec.id)

    # Token must remain in memory so a subsequent retry can still revoke it.
    assert store.verify(raw) is not None
    assert [t.id for t in store.list_for_sub("sub-a")] == [rec.id]


def test_stream_flap_limit_returns_429(tmp_path: Path) -> None:
    clock = FakeClock()
    broker = relay_app.StreamBroker(flap_window_seconds=60.0, flap_limit=3, clock=clock)
    s1 = broker.subscribe(sub="sub-a", token_id="tok_flap1234")
    assert s1 is not None
    s2 = broker.subscribe(sub="sub-a", token_id="tok_flap1234")
    assert s2 is not None and s1.closed
    s3 = broker.subscribe(sub="sub-a", token_id="tok_flap1234")
    assert s3 is not None and s2.closed
    with pytest.raises(relay_app.StreamFlapError):
        broker.subscribe(sub="sub-a", token_id="tok_flap1234")
    assert s3.closed
    assert broker.recent_replacements("tok_flap1234") == 3
