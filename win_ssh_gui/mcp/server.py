"""JSON-RPC 2.0 stdio server loop and CLI entrypoint for SkyDesk (formerly win-ssh-gui) MCP."""
from __future__ import annotations

import argparse
import collections
import json
import os
from pathlib import Path
import sys
import threading

from . import handlers
from .handlers import (
    _known_tool_names,
    build_tool_call_result,
    configure_runtime,
    dispatch_tool,
    get_active_tools,
    get_server_instructions,
)
from .schemas import (
    HUMAN_PROFILES,
    SERVER_INFO_META,
    SUPPORTED_PROTOCOL_VERSIONS,
    VALID_PROFILES,
    VERSION,
    protocol_supports,
)
from .targets import _TARGETS_STATE, _is_targets_enabled, close_target_clients

MAX_MCP_LINE_BYTES = 4 * 1024 * 1024
SHUTDOWN_DRAIN_TIMEOUT_S = 15.0
_REPLY_LOCK = threading.Lock()


class CancellationToken:
    """Thread-safe cooperative cancellation token duck-typing threading.Event."""

    def __init__(self):
        self._event = threading.Event()
        self._lock = threading.Lock()
        self._callbacks = []

    def is_set(self) -> bool:
        return self._event.is_set()

    def wait(self, timeout=None) -> bool:
        return self._event.wait(timeout)

    def add_callback(self, fn) -> None:
        if not callable(fn):
            return
        invoke_now = False
        with self._lock:
            if self._event.is_set():
                invoke_now = True
            else:
                self._callbacks.append(fn)
        if invoke_now:
            try:
                fn()
            except Exception:
                pass

    def remove_callback(self, fn) -> None:
        with self._lock:
            try:
                self._callbacks.remove(fn)
            except ValueError:
                pass

    def set(self) -> None:
        with self._lock:
            if self._event.is_set():
                return
            self._event.set()
            callbacks = list(self._callbacks)
            self._callbacks.clear()
        for fn in callbacks:
            try:
                fn()
            except Exception:
                pass


def _normalize_request_id(raw):
    if isinstance(raw, (int, str)) and not isinstance(raw, bool):
        return raw
    return None


def build_server_info(protocol_version: str | None = None) -> dict:
    """Build MCP serverInfo gated by negotiated protocolVersion."""
    info = {
        "name": SERVER_INFO_META["name"],
        "version": SERVER_INFO_META["version"],
    }
    if protocol_supports(protocol_version, "2025-06-18"):
        info["title"] = SERVER_INFO_META["title"]
    if protocol_supports(protocol_version, "2025-11-25"):
        info["description"] = SERVER_INFO_META["description"]
        info["websiteUrl"] = SERVER_INFO_META["websiteUrl"]
    return info


def _resolve_request_proto(params, negotiated_proto: str) -> str:
    if isinstance(params, dict):
        meta = params.get("_meta")
        if isinstance(meta, dict):
            pv = meta.get("protocolVersion")
            if isinstance(pv, str) and pv in SUPPORTED_PROTOCOL_VERSIONS:
                return pv
    return negotiated_proto


def _configure_utf8_stdio() -> None:
    if hasattr(sys.stdin, "reconfigure"):
        try:
            sys.stdin.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            try:
                if os.name == "nt":
                    stream.reconfigure(encoding="utf-8", errors="replace", newline="\n")
                else:
                    stream.reconfigure(encoding="utf-8", errors="replace")
            except Exception:
                pass


def _read_mcp_line(raw_in, text_in) -> tuple:
    """Read one NDJSON line enforcing true byte limit MAX_MCP_LINE_BYTES and clean UTF-8 decoding."""
    if raw_in is not None:
        raw_line = raw_in.readline(MAX_MCP_LINE_BYTES + 1)
        if not raw_line:
            return ("eof", None)
        if len(raw_line) > MAX_MCP_LINE_BYTES:
            if not raw_line.endswith(b"\n"):
                while True:
                    discard = raw_in.readline(65536)
                    if not discard or discard.endswith(b"\n"):
                        break
                return ("too_long", None)
            if len(raw_line.rstrip(b"\r\n")) > MAX_MCP_LINE_BYTES:
                return ("too_long", None)
        try:
            line = raw_line.decode("utf-8")
        except UnicodeDecodeError as exc:
            return ("bad_utf8", str(exc))
        return ("ok", line)

    line = text_in.readline(MAX_MCP_LINE_BYTES + 1)
    if not line:
        return ("eof", None)
    if len(line.encode("utf-8", errors="replace")) > MAX_MCP_LINE_BYTES:
        if not line.endswith("\n"):
            while True:
                discard = text_in.readline(65536)
                if not discard or discard.endswith("\n"):
                    break
        return ("too_long", None)
    return ("ok", line)


def reply(obj: dict) -> None:
    payload = json.dumps(obj, ensure_ascii=False, separators=(",", ":"), allow_nan=False)
    with _REPLY_LOCK:
        sys.stdout.write(payload)
        sys.stdout.write("\n")
        sys.stdout.flush()


def _compute_max_workers() -> int:
    if _is_targets_enabled():
        n_targets = len(_TARGETS_STATE.get("targets") or ())
        return min(32, max(8, n_targets * 2))
    return 2


def _resolve_dispatch_lane(tool_name: str, tool_args: dict) -> str:
    """Resolve the serialized FIFO lane key for an incoming tools/call request."""
    if tool_name == "win_gui_targets":
        return "__meta__"
    if _is_targets_enabled():
        raw_t = tool_args.get("target")
        if raw_t is None:
            return f"target:{_TARGETS_STATE['default']}"
        if isinstance(raw_t, str) and raw_t in _TARGETS_STATE["targets"]:
            return f"target:{raw_t}"
        return "__invalid__"
    return "__default__"


def _execute_tool_call(
    rid,
    tool_name: str,
    tool_args: dict,
    *,
    cancel_event=None,
    protocol_version: str | None = None,
) -> None:
    if cancel_event is not None and cancel_event.is_set():
        return
    try:
        ok, content = dispatch_tool(tool_name, tool_args, cancel_event=cancel_event)
        if cancel_event is not None and cancel_event.is_set():
            return
        reply({
            "jsonrpc": "2.0",
            "id": rid,
            "result": build_tool_call_result(
                tool_name,
                ok,
                content,
                protocol_version=protocol_version,
            ),
        })
    except Exception as exc:
        if cancel_event is not None and cancel_event.is_set():
            return
        reply({"jsonrpc": "2.0", "id": rid, "error": {"code": -32603, "message": f"Internal error: {exc}"}})


def _default_mcp_prog() -> str:
    argv0 = Path(sys.argv[0]).name if sys.argv else ""
    if argv0 in ("skydesk-mcp", "win-ssh-gui-mcp"):
        return argv0
    return "skydesk-mcp"


def build_arg_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(prog=_default_mcp_prog(), description="Stdio MCP server for SkyDesk (formerly win-ssh-gui)")
    p.add_argument("--version", action="version", version=f"%(prog)s {VERSION}")
    p.add_argument("--local", dest="local", action="store_true", default=None, help="Direct loopback TCP mode on Windows (zero SSH)")
    p.add_argument("--no-local", dest="local", action="store_false", default=argparse.SUPPRESS, help="Force SSH mode, overriding SKYDESK_LOCAL / WIN_SSH_GUI_LOCAL=1 or config")
    p.add_argument("--auto-init", dest="auto_init", action="store_true", default=None, help="In --local mode, auto-run 'init --local --no-task' once on first unresponsive call")
    p.add_argument("--no-auto-init", dest="auto_init", action="store_false", default=argparse.SUPPRESS, help="Disable auto-init, overriding SKYDESK_AUTO_INIT / WIN_SSH_GUI_AUTO_INIT=1 or config")
    p.add_argument("--tray", dest="tray", action="store_true", default=None, help="Enable native Windows System Tray UI when launching listener (or SKYDESK_TRAY=1)")
    p.add_argument("--no-tray", dest="tray", action="store_false", default=argparse.SUPPRESS, help="Disable Windows System Tray UI (headless mode; or SKYDESK_TRAY=0)")
    p.add_argument(
        "--profile",
        choices=VALID_PROFILES,
        default=None,
        help="Tool profile: 'full' (15 tools, default), 'core' (7 tools), 'realtime' (6 tools, wait_ms=0, sticky ROI), 'frontier' (7 ultra-lean tools), or 'local-sgr' (7 SGR-guided tools for local VLMs)",
    )
    p.add_argument(
        "--elements-format",
        choices=("auto", "lines", "json"),
        default=None,
        help="Annotated element output format: 'auto' (lines in frontier/local-sgr, json otherwise), 'lines' (-67%% tokens), or 'json'",
    )
    p.add_argument("--region", default=None, help="Default sticky ROI capture rect 'x,y,width,height' (or SKYDESK_REGION / WIN_SSH_GUI_REGION)")
    p.add_argument("--if-changed-from", default=None, help="Default frame-diff gating: 'auto' (skip unchanged frames) or 16-hex hash (or SKYDESK_IF_CHANGED_FROM / WIN_SSH_GUI_IF_CHANGED_FROM)")
    p.add_argument("--recipes", action="store_true", default=None, help="Opt-in safe JSON recipe tool (win_gui_recipe; default off)")
    p.add_argument("--recipes-dir", default="", help="Directory for --recipes JSON files")
    p.add_argument("--targets", default=None, help="Opt-in JSON file mapping named Windows targets for multi-target routing (or SKYDESK_TARGETS / WIN_SSH_GUI_TARGETS)")
    p.add_argument("--allow-v1-fallback", action="store_true", default=None, help="Explicitly allow legacy v1 plaintext token fallback (unsafe; default off)")
    p.add_argument("--config", default="", help="Path to SkyDesk / win-ssh-gui JSON config")
    p.add_argument("--gui-port", type=int, default=None, help="Loopback listener port (default 18799)")
    p.add_argument("--local-dir", default="", help="Local install dir in --local mode")
    p.add_argument("--token-file", default="", help="Explicit local token file path in --local mode")
    p.add_argument("--read-only", action="store_true", default=None, help="Expose only read-only tools (ping, status, shot, uia, wait_for)")
    p.add_argument("--disable-tools", default="", help="Comma-separated list of MCP tool names to disable")
    p.add_argument("--require-active-console", action="store_true", default=None, help="Enforce require_active_console=true on all mutating tools")
    p.add_argument("--human", choices=HUMAN_PROFILES, default=None, help="Optional experimental human-like input pacing default (off|subtle|natural|casual; or SKYDESK_HUMAN / WIN_SSH_GUI_HUMAN)")
    return p


def main(argv=None) -> None:
    _configure_utf8_stdio()
    args = build_arg_parser().parse_args(argv)
    if args.targets is not None and not str(args.targets).strip():
        sys.stderr.write("error: --targets path must not be empty\n")
        sys.exit(2)
    try:
        configure_runtime(
            local=args.local,
            allow_v1_fallback=args.allow_v1_fallback,
            auto_init=args.auto_init,
            tray=args.tray,
            profile=args.profile,
            elements_format=args.elements_format,
            recipes=args.recipes,
            recipes_dir=args.recipes_dir,
            targets=args.targets,
            config=args.config,
            gui_port=args.gui_port,
            local_dir=args.local_dir,
            token_file=args.token_file,
            read_only=args.read_only,
            disable_tools=args.disable_tools if args.disable_tools else None,
            require_active_console=args.require_active_console,
            human=args.human,
            region=args.region,
            if_changed_from=args.if_changed_from,
        )
    except (ValueError, OSError) as exc:
        sys.stderr.write(f"error: {exc}\n")
        sys.exit(2)

    executor = None
    pending_lock = threading.Lock()
    pending_futures = set()
    lane_queues = {}
    lane_active = set()
    queued_entries = {}
    in_flight_tokens = {}
    negotiated_proto = SUPPORTED_PROTOCOL_VERSIONS[0]

    def _get_executor():
        nonlocal executor
        if executor is None:
            from concurrent.futures import ThreadPoolExecutor

            executor = ThreadPoolExecutor(
                max_workers=_compute_max_workers(),
                thread_name_prefix="wsg-mcp",
            )
        return executor

    def _on_future_done(fut) -> None:
        with pending_lock:
            pending_futures.discard(fut)

    def _cancel_request(cancel_rid) -> bool:
        tokens_to_cancel = []
        with pending_lock:
            q_info = queued_entries.pop(cancel_rid, None)
            if q_info is not None:
                lane_key, tok = q_info
                q = lane_queues.get(lane_key)
                if q:
                    new_q = collections.deque(item for item in q if item[0] != cancel_rid)
                    if new_q:
                        lane_queues[lane_key] = new_q
                    else:
                        lane_queues.pop(lane_key, None)
                tokens_to_cancel.append(tok)
            in_tok = in_flight_tokens.get(cancel_rid)
            if in_tok is not None:
                tokens_to_cancel.append(in_tok)
        for tok in tokens_to_cancel:
            tok.set()
        return bool(tokens_to_cancel)

    def _drain_lane(lane_key: str) -> None:
        while True:
            with pending_lock:
                q = lane_queues.get(lane_key)
                if not q:
                    lane_queues.pop(lane_key, None)
                    lane_active.discard(lane_key)
                    return
                rid, tool_name, tool_args, token, proto = q.popleft()
                norm_rid = _normalize_request_id(rid)
                if norm_rid is not None:
                    queued_entries.pop(norm_rid, None)
                if token.is_set():
                    continue
                if norm_rid is not None:
                    in_flight_tokens[norm_rid] = token
            try:
                _execute_tool_call(
                    rid,
                    tool_name,
                    tool_args,
                    cancel_event=token,
                    protocol_version=proto,
                )
            finally:
                if norm_rid is not None:
                    with pending_lock:
                        if in_flight_tokens.get(norm_rid) is token:
                            in_flight_tokens.pop(norm_rid, None)

    def _submit_tool_call(rid, tool_name: str, tool_args: dict, protocol_version: str) -> None:
        lane_key = _resolve_dispatch_lane(tool_name, tool_args)
        token = CancellationToken()
        norm_rid = _normalize_request_id(rid)
        with pending_lock:
            q = lane_queues.setdefault(lane_key, collections.deque())
            q.append((rid, tool_name, tool_args, token, protocol_version))
            if norm_rid is not None:
                queued_entries[norm_rid] = (lane_key, token)
            if lane_key not in lane_active:
                lane_active.add(lane_key)
                fut = _get_executor().submit(_drain_lane, lane_key)
                pending_futures.add(fut)
                fut.add_done_callback(_on_future_done)

    raw_in = getattr(sys.stdin, "buffer", None)

    try:
        while True:
            status, line = _read_mcp_line(raw_in, sys.stdin)
            if status == "eof":
                break
            if status == "too_long":
                reply({"jsonrpc": "2.0", "id": None, "error": {"code": -32600, "message": f"Invalid Request: line exceeds {MAX_MCP_LINE_BYTES} byte limit"}})
                continue
            if status == "bad_utf8":
                reply({"jsonrpc": "2.0", "id": None, "error": {"code": -32700, "message": f"Parse error: invalid UTF-8: {line}"}})
                continue
            line = line.strip()
            if not line:
                continue
            try:
                req = json.loads(line)
                if not isinstance(req, dict):
                    raise ValueError("JSON-RPC request must be an object")
            except Exception as exc:
                reply({"jsonrpc": "2.0", "id": None, "error": {"code": -32700, "message": f"Parse error: {exc}"}})
                continue

            has_id = "id" in req
            rid = req.get("id")
            method = req.get("method")
            if not isinstance(method, str):
                if has_id:
                    reply({"jsonrpc": "2.0", "id": rid, "error": {"code": -32600, "message": "Invalid Request: method must be a string"}})
                continue

            if method == "notifications/cancelled":
                params = req.get("params") if isinstance(req.get("params"), dict) else {}
                cancel_rid = _normalize_request_id(params.get("requestId"))
                if cancel_rid is not None:
                    _cancel_request(cancel_rid)
                continue

            if not has_id or method.startswith("notifications/"):
                continue

            if method == "initialize":
                params = req.get("params") if isinstance(req.get("params"), dict) else {}
                client_proto = params.get("protocolVersion") if isinstance(params, dict) else None
                negotiated_proto = client_proto if client_proto in SUPPORTED_PROTOCOL_VERSIONS else SUPPORTED_PROTOCOL_VERSIONS[0]
                res = {
                    "protocolVersion": negotiated_proto,
                    "capabilities": {"tools": {}},
                    "serverInfo": build_server_info(negotiated_proto),
                    "instructions": get_server_instructions(),
                }
                reply({"jsonrpc": "2.0", "id": rid, "result": res})
            elif method == "server/discover":
                params = req.get("params") if isinstance(req.get("params"), dict) else {}
                client_proto = params.get("protocolVersion")
                eff_proto = (
                    client_proto
                    if isinstance(client_proto, str) and client_proto in SUPPORTED_PROTOCOL_VERSIONS
                    else _resolve_request_proto(params, negotiated_proto)
                )
                res = {
                    "protocolVersion": eff_proto,
                    "capabilities": {"tools": {}},
                    "serverInfo": build_server_info(eff_proto),
                    "instructions": get_server_instructions(),
                    "tools": get_active_tools(protocol_version=eff_proto),
                }
                reply({"jsonrpc": "2.0", "id": rid, "result": res})
            elif method == "ping":
                reply({"jsonrpc": "2.0", "id": rid, "result": {}})
            elif method == "tools/list":
                params = req.get("params") if isinstance(req.get("params"), dict) else {}
                eff_proto = _resolve_request_proto(params, negotiated_proto)
                reply({"jsonrpc": "2.0", "id": rid, "result": {"tools": get_active_tools(protocol_version=eff_proto)}})
            elif method == "tools/call":
                params = req.get("params")
                if not isinstance(params, dict):
                    reply({"jsonrpc": "2.0", "id": rid, "error": {"code": -32602, "message": "Invalid params: expected object"}})
                    continue
                tool_name = params.get("name")
                if not isinstance(tool_name, str) or tool_name not in _known_tool_names():
                    reply({"jsonrpc": "2.0", "id": rid, "error": {"code": -32602, "message": f"Unknown tool: {tool_name}"}})
                    continue
                tool_args = params.get("arguments")
                if tool_args is None:
                    tool_args = {}
                if not isinstance(tool_args, dict):
                    reply({"jsonrpc": "2.0", "id": rid, "error": {"code": -32602, "message": "Invalid params: arguments must be an object"}})
                    continue
                eff_proto = _resolve_request_proto(params, negotiated_proto)
                _submit_tool_call(rid, tool_name, tool_args, eff_proto)
            else:
                reply({"jsonrpc": "2.0", "id": rid, "error": {"code": -32601, "message": f"Method not found: {method}"}})
    finally:
        with pending_lock:
            in_flight = list(pending_futures)
        if in_flight:
            from concurrent.futures import wait as _wait_futures

            _wait_futures(in_flight, timeout=SHUTDOWN_DRAIN_TIMEOUT_S)
        if executor is not None:
            executor.shutdown(wait=False, cancel_futures=True)
        close_target_clients()
        if handlers._CLI_MOD is not None and hasattr(handlers._CLI_MOD, "close_persistent_connection"):
            try:
                handlers._CLI_MOD.close_persistent_connection()
            except Exception:
                pass
