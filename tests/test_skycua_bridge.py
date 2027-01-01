"""Local zero-GPU pytest suite for SkyDesk <-> SkyCUA bridge."""
from __future__ import annotations

import email
import json
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Any

import pytest

import sys, pathlib; sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / "examples")); from skycua_bridge import (
    SkyCuaHttpClient,
    make_minimal_png,
    norm_to_phys,
    normalize_key,
    run_episode,
    translate_action,
)


class MockSkyCuaServer:
    def __init__(self, scripted: list[dict[str, Any]]) -> None:
        self.scripted = list(scripted)
        self.received: list[dict[str, Any]] = []
        outer = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, format: str, *args: Any) -> None:
                return

            def do_GET(self) -> None:
                if self.path == "/readyz":
                    self.send_response(200)
                    self.end_headers()
                    self.wfile.write(b"ok")
                    return
                self.send_response(404)
                self.end_headers()

            def do_POST(self) -> None:
                if self.path != "/v1/cua/act":
                    self.send_response(404)
                    self.end_headers()
                    return
                length = int(self.headers.get("Content-Length", "0"))
                raw = self.rfile.read(length)
                ctype = self.headers.get("Content-Type", "")
                msg = email.message_from_bytes(f"Content-Type: {ctype}\r\n\r\n".encode() + raw)
                meta = None
                parts: dict[str, bytes] = {}
                for part in msg.walk():
                    name = part.get_param("name", header="Content-Disposition")
                    if not name:
                        continue
                    payload = part.get_payload(decode=True) or b""
                    if name == "metadata":
                        meta = json.loads(payload.decode("utf-8"))
                    else:
                        parts[name] = payload

                assert meta is not None
                assert "current" in parts and parts["current"][:8] == b"\x89PNG\r\n\x1a\n"
                assert len(meta["history_frames"]) == min(9, len(meta["history"]))
                outer.received.append({"meta": meta, "parts": sorted(parts.keys())})

                idx = min(len(outer.received) - 1, len(outer.scripted) - 1)
                resp = json.dumps(outer.scripted[idx]).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.end_headers()
                self.wfile.write(resp)

        self.httpd = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.port = self.httpd.server_address[1]
        self.thread = threading.Thread(target=self.httpd.serve_forever, daemon=True)

    @property
    def url(self) -> str:
        return f"http://127.0.0.1:{self.port}"

    def __enter__(self) -> "MockSkyCuaServer":
        self.thread.start()
        return self

    def __exit__(self, *args: Any) -> None:
        self.httpd.shutdown()
        self.httpd.server_close()


class MockSkyDesk:
    def __init__(
        self,
        *,
        shot_rect: tuple[int, int, int, int] = (0, 0, 1920, 1080),
        static_frame: bool = False,
        inject_exec_error: str | None = None,
    ) -> None:
        self.shot_rect = shot_rect
        self.static_frame = static_frame
        self.inject_exec_error = inject_exec_error
        self.shot_n = 0
        self.exec_calls: list[dict[str, Any]] = []

    def shot(self) -> dict[str, Any]:
        self.shot_n += 1
        c = 10 if self.static_frame else (self.shot_n % 250)
        return {
            "png": make_minimal_png(64, 36, (c, c, c)),
            "shot_rect": self.shot_rect,
            "layout_hash": "lh_v1",
            "frame_hash": "same" if self.static_frame else f"h_{self.shot_n}",
            "diff_changed_ratio": 0.0 if self.static_frame else 0.15,
        }

    def execute(self, payload: dict[str, Any]) -> dict[str, Any]:
        self.exec_calls.append(payload)
        if self.inject_exec_error:
            return {"error": self.inject_exec_error}
        return {"ok": True}


def test_hidpi_and_multimonitor_clamping() -> None:
    # Secondary monitor at negative X offset (-1920..0)
    assert norm_to_phys(0.0, 0.0, (-1920, 0, 1920, 1080)) == (-1920, 0)
    assert norm_to_phys(1.0, 1.0, (-1920, 0, 1920, 1080)) == (-1, 1079)
    assert norm_to_phys(0.5, 0.5, (0, 0, 2560, 1440)) == (1280, 720)
    # Out-of-bounds clamped safely
    assert norm_to_phys(-0.2, 1.4, (0, 0, 1920, 1080)) == (0, 1079)


def test_action_translations_and_keys() -> None:
    rect = (0, 0, 1920, 1080)
    assert normalize_key("Control") == "Ctrl"
    assert normalize_key("Meta") == "Win"
    assert normalize_key("ArrowDown") == "Down"

    p = translate_action({"op": "double_click", "point": [0.5, 0.5]}, rect, "lh1")
    assert p == [{"action": "click", "x": 960, "y": 540, "double": True, "expected_layout_hash": "lh1"}]

    p = translate_action({"op": "hotkey", "keys": ["Control", "Shift", "Escape"]}, rect)
    assert p == [{"action": "key", "combo": "Ctrl+Shift+Esc", "ensure_en_layout": True}]

    p = translate_action({"op": "scroll", "point": [0.5, 0.5], "direction": "down", "amount": 2}, rect)
    assert p == [{"action": "scroll", "x": 960, "y": 540, "delta": -240, "delta_x": 0}]

    p = translate_action({"op": "type", "point": [0.25, 0.5], "text": "hello", "enter": True}, rect)
    assert len(p) == 2
    assert p[0]["action"] == "click" and p[1]["action"] == "type" and p[1]["press_enter"] is True


def test_12_step_sliding_9_frame_window() -> None:
    scripted = [
        {"status": "ok", "route": {"accepted": "fast"}, "plan": {"actions": [{"op": "click", "point": [0.1 + i * 0.05, 0.5]}]}}
        for i in range(11)
    ] + [{"status": "ok", "route": {"accepted": "fast"}, "plan": {"actions": [], "terminal": "finished"}}]

    with MockSkyCuaServer(scripted) as srv:
        desk = MockSkyDesk()
        stats = run_episode(SkyCuaHttpClient(srv.url), desk, "12-step test", max_steps=15)
        assert stats.status == "terminal"
        assert stats.terminal == "finished"
        assert stats.steps == 12
        # Step 11 (index 11) must have exactly 9 history frames (history_0..history_8)
        last_meta = srv.received[-1]["meta"]
        assert len(last_meta["history"]) == 11
        assert len(last_meta["history_frames"]) == 9


def test_stall_escalation_and_watch_only_and_abort() -> None:
    scripted = [
        {"status": "ok", "route": {"accepted": "fast"}, "plan": {"actions": [{"op": "click", "point": [0.5, 0.5]}]}},
        {"status": "ok", "route": {"accepted": "fast"}, "plan": {"actions": [{"op": "click", "point": [0.5, 0.5]}]}},
        {"status": "ok", "route": {"accepted": "slow"}, "plan": {"actions": [], "terminal": "finished"}},
    ]
    with MockSkyCuaServer(scripted) as srv:
        desk = MockSkyDesk(static_frame=True)
        stats = run_episode(SkyCuaHttpClient(srv.url), desk, "stall test", watch_only=True)
        assert stats.status == "terminal"
        assert len(desk.exec_calls) == 0  # watch_only blocks all mutating RPCs
        assert srv.received[2]["meta"]["routing"]["stall_detected"] is True

    with MockSkyCuaServer(scripted) as srv:
        desk = MockSkyDesk(inject_exec_error="user_interrupted")
        stats = run_episode(SkyCuaHttpClient(srv.url), desk, "abort test")
        assert stats.status == "aborted:user_interrupted"
        assert stats.steps == 1
