"""SkyDesk <-> SkyCUA real-time bridge (multipart HTTP + DPI-invariant Win32 mapping).

Supports:
  - SkyCUA `POST /v1/cua/act` (multipart/form-data, protocol v1, normalized [0, 1] coords)
  - Modal proxy auth headers (`Modal-Key` / `Modal-Secret` via env or CLI)
  - Rolling 9-frame `history_frames` buffer + stall escalation (`routing.stall_detected`)
  - Fail-closed safety (`--watch-only`, `max_steps`, SkyDesk `user_interrupted` / `read_only_mode`)
  - Standalone `--smoke-test` mode (tests Modal/SkyCUA endpoint without a Windows target)
"""
from __future__ import annotations

import argparse
import io
import json
import os
import struct
import time
import urllib.error
import urllib.request
import uuid
import zlib
from collections import deque
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Protocol

KEY_MAP = {
    "control": "Ctrl",
    "ctrl": "Ctrl",
    "meta": "Win",
    "super": "Win",
    "win": "Win",
    "command": "Win",
    "escape": "Esc",
    "esc": "Esc",
    "return": "Enter",
    "enter": "Enter",
    "arrowup": "Up",
    "arrowdown": "Down",
    "arrowleft": "Left",
    "arrowright": "Right",
    "pageup": "PgUp",
    "pagedown": "PgDn",
    "delete": "Del",
    "backspace": "Backspace",
    "tab": "Tab",
    "space": "Space",
    "alt": "Alt",
    "shift": "Shift",
}

TERMINAL_KINDS = {"finished", "infeasible", "needs_user", "grounding_refusal"}
ABORT_ERRORS = {"user_interrupted", "read_only_mode", "locked", "target_elevated", "input_blocked"}


def make_minimal_png(width: int = 64, height: int = 64, rgb: tuple[int, int, int] = (20, 30, 40)) -> bytes:
    """Create a valid minimal RGB PNG without external dependencies."""
    def chunk(tag: bytes, data: bytes) -> bytes:
        crc = zlib.crc32(tag + data) & 0xFFFFFFFF
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", crc)

    ihdr = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    row = b"\x00" + bytes(rgb) * width
    raw = zlib.compress(row * height, level=1)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) + chunk(b"IDAT", raw) + chunk(b"IEND", b"")


def parse_png_size(png: bytes) -> tuple[int, int]:
    if len(png) < 24 or png[:8] != b"\x89PNG\r\n\x1a\n":
        raise ValueError("Expected valid PNG bytes")
    return struct.unpack(">II", png[16:24])


def norm_to_phys(nx: float, ny: float, shot_rect: tuple[int, int, int, int]) -> tuple[int, int]:
    """Map SkyCUA normalized [0.0, 1.0] coords to physical Win32 pixels with clamping."""
    sx, sy, sw, sh = shot_rect
    nx_c = max(0.0, min(1.0, float(nx)))
    ny_c = max(0.0, min(1.0, float(ny)))
    px = max(sx, min(sx + sw - 1, round(sx + nx_c * sw)))
    py = max(sy, min(sy + sh - 1, round(sy + ny_c * sh)))
    return int(px), int(py)


def normalize_key(key: str) -> str:
    k = key.strip()
    return KEY_MAP.get(k.lower(), k)


def translate_action(
    action: dict[str, Any],
    shot_rect: tuple[int, int, int, int],
    layout_hash: str | None = None,
) -> list[dict[str, Any]]:
    """Translate one SkyCUA action dict into one or more SkyDesk JSON payloads."""
    op = (action.get("op") or action.get("kind") or action.get("action") or "").lower()
    pt = action.get("point")
    sx, sy, sw, sh = shot_rect
    cx, cy = sx + sw // 2, sy + sh // 2

    def _pt(p: Any) -> tuple[int, int]:
        if isinstance(p, (list, tuple)) and len(p) >= 2:
            return norm_to_phys(p[0], p[1], shot_rect)
        if isinstance(p, dict) and "x" in p and "y" in p:
            return norm_to_phys(p["x"], p["y"], shot_rect)
        return cx, cy

    payloads: list[dict[str, Any]] = []
    if op == "click":
        x, y = _pt(pt)
        p: dict[str, Any] = {"action": "click", "x": x, "y": y}
        if action.get("button") == "middle":
            p["middle"] = True
        elif action.get("button") == "right":
            p["right"] = True
        payloads.append(p)
    elif op == "middle_click":
        x, y = _pt(pt)
        payloads.append({"action": "click", "x": x, "y": y, "middle": True})
    elif op == "double_click":
        x, y = _pt(pt)
        payloads.append({"action": "click", "x": x, "y": y, "double": True})
    elif op == "right_click":
        x, y = _pt(pt)
        payloads.append({"action": "click", "x": x, "y": y, "right": True})
    elif op == "triple_click":
        x, y = _pt(pt)
        payloads.append({"action": "batch", "steps": [{"action": "click", "x": x, "y": y}] * 3})
    elif op == "hover":
        x, y = _pt(pt)
        payloads.append({"action": "move", "x": x, "y": y})
    elif op == "drag":
        x1, y1 = _pt(pt)
        x2, y2 = _pt(action.get("end_point"))
        payloads.append({"action": "drag", "x1": x1, "y1": y1, "x2": x2, "y2": y2, "steps": 15, "step_ms": 15})
    elif op == "type":
        if pt is not None:
            x, y = _pt(pt)
            payloads.append({"action": "click", "x": x, "y": y})
        text = str(action.get("text") or "")
        payloads.append(
            {
                "action": "type",
                "text": text,
                "clear": bool(action.get("clear", False)),
                "press_enter": bool(action.get("enter", False)),
                "paste": len(text) > 80 or "\\" in text,
            }
        )
    elif op in ("key", "hotkey"):
        if op == "hotkey":
            keys = action.get("keys") or []
            combo = "+".join(normalize_key(str(k)) for k in keys)
        else:
            combo = normalize_key(str(action.get("key") or ""))
        repeat = max(1, int(action.get("repeat") or 1))
        for _ in range(repeat):
            payloads.append({"action": "key", "combo": combo, "ensure_en_layout": True})
    elif op == "scroll":
        x, y = _pt(pt)
        direction = str(action.get("direction") or "down").lower()
        amount = int(action.get("amount") or 3)
        delta_val = 120 * amount
        dx, dy = 0, 0
        if direction == "up":
            dy = delta_val
        elif direction == "down":
            dy = -delta_val
        elif direction == "right":
            dx = delta_val
        elif direction == "left":
            dx = -delta_val
        payloads.append({"action": "scroll", "x": x, "y": y, "delta": dy, "delta_x": dx})
    elif op == "wait":
        ms = int(action.get("duration_ms") or 1000)
        payloads.append({"action": "_local_wait", "duration_ms": ms})
    else:
        payloads.append({"action": "_unsupported", "raw": action})

    if layout_hash:
        for item in payloads:
            if not str(item.get("action", "")).startswith("_"):
                item["expected_layout_hash"] = layout_hash
    return payloads


def encode_multipart(metadata: dict[str, Any], files: list[tuple[str, bytes]]) -> tuple[bytes, str]:
    boundary = f"----SkyDeskBoundary{uuid.uuid4().hex}"
    buf = io.BytesIO()
    meta_bytes = json.dumps(metadata, ensure_ascii=False).encode("utf-8")
    buf.write(f"--{boundary}\r\n".encode("ascii"))
    buf.write(b'Content-Disposition: form-data; name="metadata"\r\n')
    buf.write(b"Content-Type: application/json\r\n\r\n")
    buf.write(meta_bytes + b"\r\n")
    for name, data in files:
        buf.write(f"--{boundary}\r\n".encode("ascii"))
        buf.write(f'Content-Disposition: form-data; name="{name}"; filename="{name}.png"\r\n'.encode("ascii"))
        buf.write(b"Content-Type: image/png\r\n\r\n")
        buf.write(data + b"\r\n")
    buf.write(f"--{boundary}--\r\n".encode("ascii"))
    return buf.getvalue(), f"multipart/form-data; boundary={boundary}"


class SkyDeskTransport(Protocol):
    def shot(self) -> dict[str, Any]: ...
    def execute(self, payload: dict[str, Any]) -> dict[str, Any]: ...


class SkyCuaHttpClient:
    def __init__(
        self,
        base_url: str,
        modal_key: str | None = None,
        modal_secret: str | None = None,
        timeout: float = 120.0,
    ) -> None:
        self.base_url = base_url.rstrip("/")
        self.modal_key = modal_key or os.environ.get("MODAL_PROXY_KEY")
        self.modal_secret = modal_secret or os.environ.get("MODAL_PROXY_SECRET")
        self.timeout = timeout
        self._opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def _headers(self, extra: dict[str, str] | None = None) -> dict[str, str]:
        h: dict[str, str] = {}
        if self.modal_key and self.modal_secret:
            h["Modal-Key"] = self.modal_key
            h["Modal-Secret"] = self.modal_secret
        if extra:
            h.update(extra)
        return h

    def ready(self) -> bool:
        req = urllib.request.Request(f"{self.base_url}/readyz", headers=self._headers(), method="GET")
        try:
            with self._opener.open(req, timeout=15.0) as resp:
                return resp.status == 200
        except Exception:
            return False

    def act(
        self,
        task: str,
        png: bytes,
        *,
        domain: str = "desktop",
        mode: str = "skycua_dual",
        episode_id: str,
        step: int,
        history: list[dict[str, Any]],
        history_frames: list[bytes],
        routing: dict[str, Any],
    ) -> dict[str, Any]:
        w, h = parse_png_size(png)
        if len(history_frames) != min(9, len(history)):
            raise ValueError(f"history_frames len {len(history_frames)} != min(9, {len(history)})")

        files: list[tuple[str, bytes]] = [("current", png)]
        frame_descs: list[dict[str, Any]] = []
        for idx, fbytes in enumerate(history_frames):
            fw, fh = parse_png_size(fbytes)
            part_name = f"history_{idx}"
            files.append((part_name, fbytes))
            frame_descs.append(
                {"width": fw, "height": fh, "encoding": "png", "channels": 3, "dtype": "uint8", "image": part_name}
            )

        metadata = {
            "version": 1,
            "request_id": uuid.uuid4().hex,
            "episode_id": episode_id,
            "task": task,
            "domain": domain,
            "mode": mode,
            "step": step,
            "observation": {
                "width": w,
                "height": h,
                "encoding": "png",
                "channels": 3,
                "dtype": "uint8",
                "image": "current",
            },
            "history": history,
            "history_frames": frame_descs,
            "context": {"slow_plan_handoff": True, "preserve_thinking": False},
            "routing": routing,
        }
        body, content_type = encode_multipart(metadata, files)
        req = urllib.request.Request(
            f"{self.base_url}/v1/cua/act",
            data=body,
            headers=self._headers({"Content-Type": content_type}),
            method="POST",
        )
        with self._opener.open(req, timeout=self.timeout) as resp:
            return json.loads(resp.read().decode("utf-8"))


@dataclass
class EpisodeStats:
    status: str
    steps: int
    terminal: str | None = None
    reason: str | None = None
    executed_payloads: list[dict[str, Any]] = field(default_factory=list)
    routes: list[str] = field(default_factory=list)


def _action_fingerprint(action: dict[str, Any]) -> str:
    op = action.get("op") or action.get("kind") or ""
    pt = action.get("point")
    if isinstance(pt, (list, tuple)) and len(pt) >= 2:
        pt_s = f"{round(float(pt[0]), 2)},{round(float(pt[1]), 2)}"
    else:
        pt_s = ""
    return f"{op}|{pt_s}|{action.get('text', '')}|{action.get('key', '')}"


def run_episode(
    client: SkyCuaHttpClient,
    desk: SkyDeskTransport,
    task: str,
    *,
    max_steps: int = 25,
    watch_only: bool = False,
    domain: str = "desktop",
) -> EpisodeStats:
    episode_id = uuid.uuid4().hex[:12]
    history: list[dict[str, Any]] = []
    history_frames: deque[bytes] = deque(maxlen=9)
    prev_hash: str | None = None
    prev_fp: str | None = None
    same_frame_count = 0
    repeat_action_count = 0
    stall_count = 0
    stats = EpisodeStats(status="max_steps", steps=0)

    for step in range(max_steps):
        shot = desk.shot()
        err = shot.get("error")
        if err in ABORT_ERRORS:
            stats.status = f"aborted:{err}"
            stats.reason = err
            return stats

        png: bytes = shot["png"]
        shot_rect = tuple(shot.get("shot_rect") or (0, 0, *parse_png_size(png)))
        layout_hash = shot.get("layout_hash")
        frame_hash = shot.get("frame_hash")
        diff_ratio = shot.get("diff_changed_ratio")

        if prev_hash is not None and (
            (frame_hash and frame_hash == prev_hash)
            or (diff_ratio is not None and float(diff_ratio) < 0.002)
        ):
            same_frame_count += 1
        else:
            same_frame_count = 0
        prev_hash = frame_hash

        stall_detected = same_frame_count >= 2 or repeat_action_count >= 2
        if stall_detected:
            stall_count += 1

        routing = {
            "stall_detected": stall_detected,
            "stall_count": stall_count,
            "same_frame_count": same_frame_count,
            "repeat_action_count": repeat_action_count,
            "verify_before_finish": True,
        }

        res = client.act(
            task,
            png,
            domain=domain,
            episode_id=episode_id,
            step=step,
            history=history,
            history_frames=list(history_frames),
            routing=routing,
        )
        if res.get("status") != "ok":
            stats.status = "error"
            stats.reason = res.get("failure_kind") or res.get("error_message") or "act_failed"
            return stats

        plan = res.get("plan") or {}
        route = res.get("route") or {}
        accepted_route = route.get("accepted") or "unknown"
        stats.routes.append(accepted_route)
        actions = plan.get("actions") or []
        terminal = plan.get("terminal")

        if actions:
            fp = _action_fingerprint(actions[0])
            repeat_action_count = repeat_action_count + 1 if fp == prev_fp else 0
            prev_fp = fp

        for act in actions:
            payloads = translate_action(act, shot_rect, layout_hash=layout_hash)
            for payload in payloads:
                if payload.get("action") == "_local_wait":
                    if not watch_only:
                        time.sleep(payload["duration_ms"] / 1000.0)
                    continue
                if payload.get("action") == "_unsupported":
                    continue
                if watch_only:
                    stats.executed_payloads.append({"dry_run": True, **payload})
                    continue
                exec_res = desk.execute(payload)
                stats.executed_payloads.append(payload)
                e = exec_res.get("error")
                if e in ABORT_ERRORS:
                    stats.status = f"aborted:{e}"
                    stats.reason = e
                    stats.steps = step + 1
                    return stats
                if e == "stale_layout":
                    break

        history_frames.append(png)
        history.append(
            {
                "step": step,
                "accepted_route": accepted_route,
                "plan": plan,
                "frame_ref": f"history_{len(history_frames) - 1}",
            }
        )
        stats.steps = step + 1

        if terminal in TERMINAL_KINDS:
            stats.status = "terminal"
            stats.terminal = terminal
            stats.reason = plan.get("terminal_message")
            return stats

    return stats


def main() -> None:
    parser = argparse.ArgumentParser(description="SkyDesk <-> SkyCUA bridge")
    parser.add_argument("--endpoint", required=True, help="SkyCUA HTTP endpoint (e.g. Modal URL)")
    parser.add_argument("--task", default="Click the Start button", help="Task prompt")
    parser.add_argument("--smoke-test", action="store_true", help="Send a synthetic PNG to test endpoint latency")
    parser.add_argument("--watch-only", action="store_true", help="Dry-run: never send mutating actions")
    args = parser.parse_args()

    client = SkyCuaHttpClient(args.endpoint)
    if args.smoke_test:
        png = make_minimal_png(1280, 720)
        t0 = time.perf_counter()
        res = client.act(
            args.task,
            png,
            episode_id="smoke",
            step=0,
            history=[],
            history_frames=[],
            routing={"stall_detected": False, "verify_before_finish": True},
        )
        dt_ms = round((time.perf_counter() - t0) * 1000, 1)
        print(
            json.dumps(
                {
                    "wall_ms": dt_ms,
                    "status": res.get("status"),
                    "route": res.get("route"),
                    "timing_ms": res.get("timing_ms"),
                    "plan": res.get("plan"),
                },
                ensure_ascii=False,
                indent=2,
            )
        )


if __name__ == "__main__":
    main()
