"""Unit tests for mcp/win_ssh_gui_mcp.py (v5.2.1 Codex server/discover -32601 fix, opt-in --allow-launch, 2-profile default/full simplification + --fast + silent aliases, universal non_editable_element guard, notifications/cancelled, tray UI & read_only_mode, sticky ROI, frame-diff gating, UIA list dedup, parallel per-target dispatch, opt-in UIA cache/diff, active_window shot inheritance, SoM JSON diet, --targets, coord_space='shot'|'norm1000', --recipes, --auto-init & Glama TDQS schemas)."""
import base64
import importlib.util
import json
import os
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path
from unittest import mock

try:
    from tests.test_cli import MockLocalListener
except ImportError:
    from test_cli import MockLocalListener

REPO_ROOT = Path(__file__).resolve().parent.parent
MCP_PATH = REPO_ROOT / "mcp" / "win_ssh_gui_mcp.py"

MUTATING_TOOLS = (
    "win_gui_focus",
    "win_gui_launch",
    "win_gui_click",
    "win_gui_click_uia",
    "win_gui_drag",
    "win_gui_scroll",
    "win_gui_type",
    "win_gui_key",
    "win_gui_clipboard",
    "win_gui_batch",
)

FUSED_SHOT_TOOLS = (
    "win_gui_wait_for",
    "win_gui_focus",
    "win_gui_launch",
    "win_gui_click",
    "win_gui_click_uia",
    "win_gui_drag",
    "win_gui_scroll",
    "win_gui_type",
    "win_gui_key",
    "win_gui_batch",
)


def load_mcp_module():
    spec = importlib.util.spec_from_file_location("win_ssh_gui_mcp_test", str(MCP_PATH))
    assert spec is not None and spec.loader is not None
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


class TestMcpServerV20(unittest.TestCase):
    def setUp(self):
        self.mcp = load_mcp_module()
        self.mcp.configure_runtime(
            local=None,
            auto_init=False,
            profile="full",
            recipes=False,
            recipes_dir="",
            targets="",
            config="",
            gui_port=None,
            local_dir="",
            token_file="",
            read_only=False,
            disable_tools=set(),
            require_active_console=False,
            human=None,
        )

    def tearDown(self):
        self.mcp.close_target_clients()
        if self.mcp._CLI_MOD is not None:
            self.mcp._CLI_MOD.close_persistent_connection()

    def test_version_15_tools_annotations_and_schemas(self):
        self.assertEqual(self.mcp.VERSION, "5.2.1")
        self.assertEqual(len(self.mcp.TOOLS), 15)
        self.assertEqual(len(self.mcp.get_active_tools()), 14)
        self.assertNotIn("win_gui_launch", {t["name"] for t in self.mcp.get_active_tools()})
        tools_by_name = {t["name"]: t for t in self.mcp.TOOLS}

        for t in self.mcp.TOOLS:
            with self.subTest(annotations=t["name"]):
                self.assertTrue(t.get("title"), f"Tool {t['name']} missing title")
                ann = t.get("annotations")
                self.assertIsInstance(ann, dict)
                for hint in ("readOnlyHint", "destructiveHint", "idempotentHint", "openWorldHint"):
                    self.assertIn(hint, ann)
                    self.assertIsInstance(ann[hint], bool)
                # Glama TDQS: 100% of schema parameters must have non-empty descriptions
                for p_name, p_schema in t["inputSchema"].get("properties", {}).items():
                    self.assertTrue(p_schema.get("description"), f"{t['name']}.{p_name} missing description")

        # Corrected annotations (focus supports close -> destructive; scroll is cumulative -> non-idempotent)
        self.assertTrue(tools_by_name["win_gui_focus"]["annotations"]["destructiveHint"])
        self.assertFalse(tools_by_name["win_gui_focus"]["annotations"]["idempotentHint"])
        self.assertFalse(tools_by_name["win_gui_scroll"]["annotations"]["idempotentHint"])

        # Compact typed batch steps with action enum + additionalProperties (and no oneOf)
        steps_items = tools_by_name["win_gui_batch"]["inputSchema"]["properties"]["steps"]["items"]
        self.assertIn("action", steps_items["properties"])
        self.assertIn("enum", steps_items["properties"]["action"])
        self.assertIs(steps_items.get("additionalProperties"), True)
        self.assertNotIn("oneOf", json.dumps(tools_by_name["win_gui_batch"]))

        for tool_name in MUTATING_TOOLS:
            with self.subTest(guards=tool_name):
                props = tools_by_name[tool_name]["inputSchema"]["properties"]
                self.assertIn("expected_layout_hash", props)

        for tool_name in FUSED_SHOT_TOOLS:
            with self.subTest(want_shot=tool_name):
                props = tools_by_name[tool_name]["inputSchema"]["properties"]
                self.assertIn("want_shot", props)

        shot_props = tools_by_name["win_gui_shot"]["inputSchema"]["properties"]
        self.assertIn("annotate", shot_props)
        self.assertIn("if_changed_from", shot_props)
        self.assertIn("window", shot_props)
        self.assertIn("win_gui_wait_for", tools_by_name)
        self.assertIn("uia_index", tools_by_name["win_gui_click"]["inputSchema"]["properties"])
        self.assertIn("middle", tools_by_name["win_gui_click"]["inputSchema"]["properties"])
        self.assertIn("delta_x", tools_by_name["win_gui_scroll"]["inputSchema"]["properties"])
        self.assertIn("uia_index", tools_by_name["win_gui_type"]["inputSchema"]["properties"])

    def test_strict_type_validation_rejects_bool_false_str_and_none(self):
        bad_cases = [
            ("win_gui_click", {"x": 10, "y": 20, "right": "false"}),
            ("win_gui_click", {"x": True, "y": 20}),
            ("win_gui_shot", {"png": "false"}),
            ("win_gui_shot", {"virtual_screen": "false"}),
            ("win_gui_type", {"text": None}),
            ("win_gui_type", {"text": "hi", "clear": "false"}),
            ("win_gui_focus", {"query": None}),
            ("win_gui_key", {"combo": None}),
            ("win_gui_clipboard", {"mode": "explode"}),
            ("win_gui_clipboard", {"mode": "set", "text": None}),
            ("win_gui_wait_for", {}),
        ]
        for tool_name, args in bad_cases:
            with self.subTest(tool=tool_name, args=args):
                ok, blocks = self.mcp.dispatch_tool(tool_name, args)
                self.assertFalse(ok)
                self.assertIn("Invalid arguments", json.loads(blocks[0]["text"])["error"])

    def test_mutating_handlers_forward_guardrails_and_fused_want_shot(self):
        cli = self.mcp._get_cli_module()
        cases = [
            ("win_gui_focus", {"query": "notepad"}, "focus", True),
            ("win_gui_click", {"x": 100, "y": 200}, "click", True),
            ("win_gui_click_uia", {"query": "OK", "role": "Button"}, "click_uia", True),
            ("win_gui_drag", {"x1": 10, "y1": 20, "x2": 30, "y2": 40}, "drag", True),
            ("win_gui_scroll", {"x": 50, "y": 60, "delta": -240}, "scroll", True),
            ("win_gui_type", {"text": "hello"}, "type", True),
            ("win_gui_key", {"combo": "Enter"}, "key", True),
            ("win_gui_clipboard", {"mode": "set", "text": "abc"}, "clipboard", False),
            ("win_gui_batch", {"steps": [{"action": "sleep", "ms": 50}]}, "batch", True),
        ]
        for tool_name, base_args, expected_action, has_shot in cases:
            with self.subTest(tool=tool_name):
                sent = []

                def fake_send(cfg, payload, retry_autostart=True, timeout=20):
                    sent.append(dict(payload))
                    return {"ok": True, "action": payload["action"], "session_id": 1, "is_active_console": True}

                args = dict(base_args)
                args["expected_layout_hash"] = "0123456789ab"
                args["require_active_console"] = True
                if has_shot:
                    args["want_shot"] = True
                    args["shot_max_width"] = 1024
                    args["shot_annotate"] = True

                with mock.patch.object(cli, "send_request", side_effect=fake_send):
                    ok, _ = self.mcp.dispatch_tool(tool_name, args)

                self.assertTrue(ok)
                self.assertEqual(sent[0]["action"], expected_action)
                self.assertEqual(sent[0]["expected_layout_hash"], "0123456789ab")
                self.assertIs(sent[0]["require_active_console"], True)
                if has_shot:
                    self.assertIs(sent[0]["want_shot"], True)
                    self.assertEqual(sent[0]["max_width"], 1024)
                    self.assertIs(sent[0]["annotate"], True)

    def test_v20_wait_for_and_uia_index_forwarding(self):
        cli = self.mcp._get_cli_module()
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda cfg, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
            ok1, _ = self.mcp.dispatch_tool("win_gui_wait_for", {"window_title": "Chrome", "frame_change": True, "timeout_ms": 6000, "want_shot": True})
            ok2, _ = self.mcp.dispatch_tool("win_gui_click", {"uia_index": 7, "annotation_id": "deadbeef"})
            ok3, _ = self.mcp.dispatch_tool("win_gui_type", {"text": "abc", "uia_index": 2, "paste": True, "paste_delay_ms": 200})
            ok4, _ = self.mcp.dispatch_tool("win_gui_shot", {"annotate": True, "if_changed_from": "0123456789abcdef"})
        self.assertTrue(all((ok1, ok2, ok3, ok4)))
        self.assertEqual(sent[0]["action"], "wait_for")
        self.assertEqual(sent[0]["window_title"], "Chrome")
        self.assertIs(sent[0]["want_shot"], True)
        self.assertEqual(sent[1]["uia_index"], 7)
        self.assertEqual(sent[1]["annotation_id"], "deadbeef")
        self.assertEqual(sent[2]["uia_index"], 2)
        self.assertEqual(sent[2]["paste_delay_ms"], 200)
        self.assertIs(sent[3]["annotate"], True)
        self.assertEqual(sent[3]["if_changed_from"], "0123456789abcdef")

    def test_policy_controls_read_only_has_5_tools_including_wait_for(self):
        self.mcp.configure_runtime(profile="full", read_only=True)
        ro_names = {t["name"] for t in self.mcp.get_active_tools()}
        self.assertEqual(ro_names, {"win_gui_ping", "win_gui_status", "win_gui_shot", "win_gui_uia", "win_gui_wait_for"})
        ok_click, blocks = self.mcp.dispatch_tool("win_gui_click", {"x": 10, "y": 20})
        self.assertFalse(ok_click)
        self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "tool_disabled")

        # Default profile + read-only exposes 2 read-only tools (status + shot)
        self.mcp.configure_runtime(profile="default", read_only=True)
        self.assertEqual({t["name"] for t in self.mcp.get_active_tools()}, {"win_gui_status", "win_gui_shot"})

    def test_batch_enforces_disable_tools_blocks_shutdown_and_nested_batch(self):
        self.mcp.configure_runtime(read_only=False, disable_tools="win_gui_clipboard,win_gui_key")
        cli = self.mcp._get_cli_module()
        with mock.patch.object(cli, "send_request", side_effect=AssertionError("blocked batch must not call send_request")):
            ok1, b1 = self.mcp.dispatch_tool("win_gui_batch", {"steps": [{"action": "clipboard", "mode": "get"}]})
            ok2, b2 = self.mcp.dispatch_tool("win_gui_batch", {"steps": [{"action": "key", "combo": "Alt+F4"}]})
            ok3, b3 = self.mcp.dispatch_tool("win_gui_batch", {"steps": [{"action": "shutdown"}]})
            ok4, b4 = self.mcp.dispatch_tool("win_gui_batch", {"steps": [{"action": "batch", "steps": []}]})
        self.assertFalse(any((ok1, ok2, ok3, ok4)))
        self.assertEqual(json.loads(b1[0]["text"])["error_code"], "tool_disabled")
        self.assertEqual(json.loads(b2[0]["text"])["error_code"], "tool_disabled")
        self.assertEqual(json.loads(b3[0]["text"])["error_code"], "tool_disabled")
        self.assertEqual(json.loads(b4[0]["text"])["error_code"], "nested_batch")

    def test_configure_runtime_explicit_false_overrides_env_vars(self):
        with mock.patch.dict(
            "os.environ",
            {"WIN_SSH_GUI_READ_ONLY": "1", "WIN_SSH_GUI_REQUIRE_ACTIVE_CONSOLE": "1", "WIN_SSH_GUI_DISABLE_TOOLS": "win_gui_click"},
            clear=False,
        ):
            self.mcp.configure_runtime(profile="full", read_only=False, disable_tools=set(), require_active_console=False, allow_launch=False)
            self.assertEqual(len(self.mcp.get_active_tools()), 14)
            cli = self.mcp._get_cli_module()
            sent = []
            with mock.patch.object(cli, "send_request", side_effect=lambda cfg, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
                ok, _ = self.mcp.dispatch_tool("win_gui_click", {"x": 10, "y": 20})
            self.assertTrue(ok)
            self.assertNotIn("require_active_console", sent[0])

    def test_shot_preserves_physical_shot_rect_and_frame_hash_without_structured_content(self):
        cli = self.mcp._get_cli_module()
        b64 = base64.b64encode(b"\xff\xd8\xff\xd9").decode("ascii")
        agent_resp = {
            "ok": True,
            "action": "shot",
            "locked": False,
            "session_id": 1,
            "is_active_console": True,
            "layout_hash": "cafebabe0011",
            "frame_hash": "0123456789abcdef",
            "screen": {"width": 1920, "height": 1200, "active_window_on_current_desktop": True},
            "image": {
                "format": "jpeg",
                "bytes": 4,
                "x": -1920,
                "y": 120,
                "width": 1280,
                "height": 800,
                "orig_width": 1920,
                "orig_height": 1200,
                "scale_x": 1.5,
                "scale_y": 1.5,
                "frame_hash": "0123456789abcdef",
                "data_b64": b64,
            },
        }
        with mock.patch.object(cli, "send_request", return_value=agent_resp):
            ok, blocks = self.mcp.dispatch_tool("win_gui_shot", {"max_width": 1280})

        self.assertTrue(ok)
        self.assertEqual(len(blocks), 2)
        meta = json.loads(blocks[0]["text"])
        self.assertEqual(meta["layout_hash"], "cafebabe0011")
        self.assertEqual(meta["shot_rect"], [-1920, 120, 1920, 1200])
        self.assertEqual(meta["shot_size"], [1280, 800])
        self.assertEqual(meta["scale_x"], 1.5)
        self.assertEqual(meta["frame_hash"], "0123456789abcdef")
        self.assertEqual(blocks[1], {"type": "image", "data": b64, "mimeType": "image/jpeg"})

    def test_jsonrpc_stdio_keep_alive_null_id_and_protocol_negotiation(self):
        tok = "e" * 48
        with tempfile.TemporaryDirectory() as tmpdir:
            tok_path = Path(tmpdir) / "win-ssh-gui.token"
            tok_path.write_text(tok + "\n", encoding="utf-8")
            with MockLocalListener(tok) as srv:
                reqs = "\n".join([
                    json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-03-26"}}),
                    json.dumps({"jsonrpc": "2.0", "method": "notifications/initialized"}),
                    json.dumps({"jsonrpc": "2.0", "id": 2, "method": "ping"}),
                    json.dumps({"jsonrpc": "2.0", "id": 3, "method": "tools/list"}),
                    json.dumps({"jsonrpc": "2.0", "id": 4, "method": "tools/call", "params": {"name": "win_gui_ping", "arguments": {}}}),
                    json.dumps({"jsonrpc": "2.0", "id": 5, "method": "tools/call", "params": {"name": "win_gui_status", "arguments": {}, "_meta": {"protocolVersion": "2026-07-28"}}}),
                    json.dumps({"jsonrpc": "2.0", "id": None, "method": "unknown/method"}),
                    "not-valid-json",
                ]) + "\n"
                p = subprocess.run(
                    [
                        sys.executable,
                        str(MCP_PATH),
                        "--local",
                        "--profile",
                        "full",
                        "--gui-port",
                        str(srv.port),
                        "--token-file",
                        str(tok_path),
                    ],
                    input=reqs,
                    capture_output=True,
                    text=True,
                    check=True,
                )
                lines = [json.loads(line) for line in p.stdout.strip().splitlines()]
                self.assertEqual(len(lines), 7)
                by_id = {obj["id"]: obj for obj in lines if obj.get("id") is not None}
                null_id_errs = [obj for obj in lines if obj.get("id") is None]
                self.assertEqual(by_id[1]["result"]["protocolVersion"], "2025-03-26")
                self.assertEqual(by_id[1]["result"]["serverInfo"]["version"], "5.2.1")
                self.assertIn("instructions", by_id[1]["result"])
                self.assertIn("shot_rect", by_id[1]["result"]["instructions"])
                self.assertEqual(by_id[2]["result"], {})
                self.assertEqual(len(by_id[3]["result"]["tools"]), 14)
                # Protocol gating: 2025-03-26 omits structuredContent/outputSchema; 2025-06-18+ emits structuredContent on non-image tools
                self.assertNotIn("structuredContent", by_id[4]["result"])
                self.assertEqual(json.loads(by_id[4]["result"]["content"][0]["text"])["action"], "ping")
                self.assertIsInstance(by_id[5]["result"].get("structuredContent"), dict)
                self.assertEqual(by_id[5]["result"]["structuredContent"]["action"], "status")
                self.assertFalse(by_id[4]["result"]["isError"])
                self.assertFalse(by_id[5]["result"]["isError"])
                # Single persistent TCP connection reused across win_gui_ping + win_gui_status!
                self.assertEqual(srv.accept_count, 1)
                # Explicit "id": null and parse error got JSON-RPC error responses
                self.assertEqual({e["error"]["code"] for e in null_id_errs}, {-32601, -32700})

    def test_mcp_lazy_startup_with_read_only_flag_without_listener(self):
        reqs = "\n".join([
            json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize"}),
            json.dumps({"jsonrpc": "2.0", "id": 2, "method": "tools/list"}),
        ]) + "\n"
        p_def = subprocess.run(
            [sys.executable, str(MCP_PATH), "--local", "--gui-port", "19999", "--read-only"],
            input=reqs,
            capture_output=True,
            text=True,
            check=True,
        )
        lines_def = [json.loads(line) for line in p_def.stdout.strip().splitlines()]
        self.assertEqual(len(lines_def), 2)
        self.assertEqual(lines_def[0]["result"]["serverInfo"]["version"], "5.2.1")
        self.assertEqual(len(lines_def[1]["result"]["tools"]), 2)

        p_full = subprocess.run(
            [sys.executable, str(MCP_PATH), "--local", "--profile", "full", "--gui-port", "19999", "--read-only"],
            input=reqs,
            capture_output=True,
            text=True,
            check=True,
        )
        lines_full = [json.loads(line) for line in p_full.stdout.strip().splitlines()]
        self.assertEqual(len(lines_full), 2)
        self.assertEqual(lines_full[0]["result"]["serverInfo"]["version"], "5.2.1")
        self.assertEqual(len(lines_full[1]["result"]["tools"]), 5)

    def test_strict_validators_reject_bool_as_int_and_invalid_rects(self):
        bad_cases = [
            ("win_gui_click", {"x": False, "y": 20}),
            ("win_gui_shot", {"region": [10, 20, 300]}),
            ("win_gui_shot", {"region": [10, 20, 0, 100]}),
            ("win_gui_shot", {"region": [10, 20, 100, -1]}),
            ("win_gui_shot", {"region": [True, 20, 100, 100]}),
            ("win_gui_focus", {"query": "Oracle", "rect": [0, 0, 0, 200]}),
            ("win_gui_drag", {"x1": 0, "y1": 0, "x2": 10, "y2": True}),
        ]
        for tool_name, args in bad_cases:
            with self.subTest(tool=tool_name, args=args):
                ok, blocks = self.mcp.dispatch_tool(tool_name, args)
                self.assertFalse(ok)
                self.assertIn("Invalid arguments", json.loads(blocks[0]["text"])["error"])

    def test_wait_for_all_modes_and_timeout_scaling(self):
        cli = self.mcp._get_cli_module()
        captured = []

        def fake_send(_cfg, payload, retry_autostart=True, timeout=20):
            captured.append((dict(payload), timeout))
            return {"ok": True, "action": "wait_for", "matched": True, "elapsed_ms": 15}

        with mock.patch.object(cli, "send_request", side_effect=fake_send):
            ok, _ = self.mcp.dispatch_tool("win_gui_wait_for", {
                "window_title": "Oracle",
                "active_window": "Oracle",
                "uia_text": "Clicks: 3",
                "role": "Text",
                "frame_change": True,
                "from_frame_hash": "0123456789abcdef",
                "capture_active_window": True,
                "region": [10, 20, 400, 300],
                "timeout_ms": 30000,
                "poll_ms": 100,
                "want_shot": True,
            })
        self.assertTrue(ok)
        payload, timeout = captured[0]
        self.assertEqual(payload["window_title"], "Oracle")
        self.assertEqual(payload["active_window"], "Oracle")
        self.assertEqual(payload["uia_text"], "Clicks: 3")
        self.assertEqual(payload["role"], "Text")
        self.assertIs(payload["frame_change"], True)
        self.assertEqual(payload["from_frame_hash"], "0123456789abcdef")
        self.assertIs(payload["capture_active_window"], True)
        self.assertEqual(payload["region"], [10, 20, 400, 300])
        self.assertIs(payload["want_shot"], True)
        self.assertGreaterEqual(timeout, 45)

    def test_wait_for_shot_active_window_does_not_clobber_active_window_query(self):
        cli = self.mcp._get_cli_module()
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True, "matched": True})[1]):
            ok1, _ = self.mcp.dispatch_tool("win_gui_wait_for", {
                "active_window": "Chrome",
                "want_shot": True,
                "shot_active_window": True,
            })
            ok2, _ = self.mcp.dispatch_tool("win_gui_wait_for", {
                "window_title": "Save As",
                "want_shot": True,
                "shot_active_window": True,
            })
        self.assertTrue(ok1 and ok2)
        self.assertEqual(sent[0]["active_window"], "Chrome")
        self.assertIs(sent[0]["shot_active_window"], True)
        self.assertNotIn("active_window", sent[1])
        self.assertIs(sent[1]["shot_active_window"], True)

    def test_wait_for_timeout_error_returns_is_error_true(self):
        cli = self.mcp._get_cli_module()
        with mock.patch.object(cli, "send_request", return_value={"ok": False, "error_code": "wait_timeout", "matched": False, "elapsed_ms": 500}):
            ok, blocks = self.mcp.dispatch_tool("win_gui_wait_for", {"window_title": "Missing", "timeout_ms": 500})
        self.assertFalse(ok)
        meta = json.loads(blocks[0]["text"])
        self.assertEqual(meta["error_code"], "wait_timeout")
        self.assertIs(meta["matched"], False)

    def test_shot_if_changed_from_unchanged_omits_image_block(self):
        cli = self.mcp._get_cli_module()
        with mock.patch.object(cli, "send_request", return_value={"ok": True, "action": "shot", "unchanged": True, "frame_hash": "0123456789abcdef"}):
            ok, blocks = self.mcp.dispatch_tool("win_gui_shot", {"if_changed_from": "0123456789abcdef"})
        self.assertTrue(ok)
        self.assertEqual(len(blocks), 1)
        self.assertEqual(blocks[0]["type"], "text")
        self.assertIs(json.loads(blocks[0]["text"])["unchanged"], True)

    def test_shot_annotate_preserves_annotation_metadata_with_image(self):
        cli = self.mcp._get_cli_module()
        b64 = base64.b64encode(b"\xff\xd8\xff\xd9").decode("ascii")
        resp = {
            "ok": True,
            "action": "shot",
            "annotated": True,
            "annotation_id": "ab12cd34",
            "elements": [{"index": 1, "role": "Button", "name": "OK", "center": [50, 60]}],
            "image": {"format": "jpeg", "bytes": 4, "x": 0, "y": 0, "width": 800, "height": 600, "data_b64": b64},
        }
        with mock.patch.object(cli, "send_request", return_value=resp):
            ok, blocks = self.mcp.dispatch_tool("win_gui_shot", {"annotate": True})
        self.assertTrue(ok)
        self.assertEqual(len(blocks), 2)
        meta = json.loads(blocks[0]["text"])
        self.assertTrue(meta["annotated"])
        self.assertEqual(meta["annotation_id"], "ab12cd34")
        self.assertEqual(meta["elements"][0]["index"], 1)

    def test_click_and_type_uia_index_vs_coords_validation(self):
        ok_missing, blocks = self.mcp.dispatch_tool("win_gui_click", {})
        self.assertFalse(ok_missing)
        self.assertIn("Invalid arguments", json.loads(blocks[0]["text"])["error"])

        cli = self.mcp._get_cli_module()
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
            ok_c, _ = self.mcp.dispatch_tool("win_gui_click", {"uia_index": 4, "annotation_id": "abcd1234"})
            ok_t, _ = self.mcp.dispatch_tool("win_gui_type", {"text": "hi", "uia_index": 2, "annotation_id": "abcd1234"})
        self.assertTrue(ok_c and ok_t)
        self.assertNotIn("x", sent[0])
        self.assertEqual(sent[0]["uia_index"], 4)
        self.assertEqual(sent[1]["uia_index"], 2)
        self.assertEqual(sent[1]["annotation_id"], "abcd1234")

    def test_focus_valid_and_invalid_states(self):
        ok_bad, blocks = self.mcp.dispatch_tool("win_gui_focus", {"query": "Oracle", "state": "explode"})
        self.assertFalse(ok_bad)
        self.assertIn("Invalid arguments", json.loads(blocks[0]["text"])["error"])

        cli = self.mcp._get_cli_module()
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
            for st in ("focus", "maximize", "minimize", "restore", "close"):
                ok, _ = self.mcp.dispatch_tool("win_gui_focus", {"query": "Oracle", "state": st})
                self.assertTrue(ok)
        self.assertEqual(len(sent), 5)
        self.assertNotIn("state", sent[0])
        self.assertEqual([s.get("state") for s in sent[1:]], ["maximize", "minimize", "restore", "close"])

    def test_batch_rejects_unknown_action_and_malformed_steps(self):
        cli = self.mcp._get_cli_module()
        bad_batches = [
            {"steps": "not-a-list"},
            {"steps": ["not-a-dict"]},
            {"steps": [{}]},
            {"steps": [{"action": ""}]},
            {"steps": [{"action": "reboot"}]},
        ]
        with mock.patch.object(cli, "send_request", side_effect=AssertionError("malformed batch must not send")):
            for args in bad_batches:
                with self.subTest(args=args):
                    ok, blocks = self.mcp.dispatch_tool("win_gui_batch", args)
                    self.assertFalse(ok)
                    self.assertIn("Invalid arguments", json.loads(blocks[0]["text"])["error"])

    def test_batch_allows_sleep_even_when_other_tools_disabled(self):
        self.mcp.configure_runtime(profile="full", read_only=False, disable_tools="win_gui_clipboard,win_gui_key")
        cli = self.mcp._get_cli_module()
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
            ok, _ = self.mcp.dispatch_tool("win_gui_batch", {
                "steps": [{"action": "sleep", "ms": 50}, {"action": "click", "x": 10, "y": 20}],
                "want_shot": True,
                "expected_layout_hash": "a1b2c3d4e5f6",
                "require_active_console": True,
            })
        self.assertTrue(ok)
        self.assertEqual(sent[0]["action"], "batch")
        self.assertIs(sent[0]["want_shot"], True)
        self.assertEqual(sent[0]["expected_layout_hash"], "a1b2c3d4e5f6")
        self.assertIs(sent[0]["require_active_console"], True)

    def test_env_policy_vars_apply_when_runtime_opts_unset(self):
        self.mcp.configure_runtime(profile="full", read_only=None, disable_tools=None, require_active_console=None)
        with mock.patch.dict(
            "os.environ",
            {"WIN_SSH_GUI_DISABLE_TOOLS": "win_gui_clipboard", "WIN_SSH_GUI_REQUIRE_ACTIVE_CONSOLE": "1"},
            clear=False,
        ):
            active = {t["name"] for t in self.mcp.get_active_tools()}
            self.assertNotIn("win_gui_clipboard", active)
            self.assertEqual(len(active), 13)
            cli = self.mcp._get_cli_module()
            sent = []
            with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
                ok, _ = self.mcp.dispatch_tool("win_gui_click", {"x": 10, "y": 20})
            self.assertTrue(ok)
            self.assertIs(sent[0]["require_active_console"], True)

    def test_jsonrpc_stdio_error_paths_and_protocol_fallback(self):
        reqs = "\n".join([
            json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "1999-01-01"}}),
            json.dumps({"jsonrpc": "2.0", "id": 2, "method": 123}),
            json.dumps({"jsonrpc": "2.0", "id": 3, "method": "tools/call", "params": "bad"}),
            json.dumps({"jsonrpc": "2.0", "id": 4, "method": "tools/call", "params": {"name": "win_gui_ping", "arguments": "bad"}}),
            json.dumps({"jsonrpc": "2.0", "id": 5, "method": "tools/call", "params": {"name": "win_gui_nope", "arguments": {}}}),
            json.dumps([1, 2, 3]),
        ]) + "\n"
        p = subprocess.run([sys.executable, str(MCP_PATH), "--local"], input=reqs, capture_output=True, text=True, check=True)
        lines = [json.loads(line) for line in p.stdout.strip().splitlines()]
        self.assertEqual(len(lines), 6)
        # MCP spec: unsupported client version negotiates to server's newest supported protocol
        self.assertEqual(lines[0]["result"]["protocolVersion"], "2026-07-28")
        self.assertEqual(lines[1]["error"]["code"], -32600)
        self.assertEqual(lines[2]["error"]["code"], -32602)
        self.assertEqual(lines[3]["error"]["code"], -32602)
        # Unknown tool name must return JSON-RPC -32602 (Invalid params) per MCP spec
        self.assertIn("error", lines[4])
        self.assertEqual(lines[4]["error"]["code"], -32602)
        self.assertEqual(lines[5]["error"]["code"], -32700)

    def test_v21_new_params_forwarding_window_middle_delta_x_and_error_hints(self):
        cli = self.mcp._get_cli_module()
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
            ok1, _ = self.mcp.dispatch_tool("win_gui_shot", {"window": "Calculator"})
            ok2, _ = self.mcp.dispatch_tool("win_gui_click", {"x": 100, "y": 200, "middle": True})
            ok3, _ = self.mcp.dispatch_tool("win_gui_click_uia", {"query": "Tab", "middle": True})
            ok4, _ = self.mcp.dispatch_tool("win_gui_scroll", {"x": 300, "y": 400, "delta_x": 120})
        self.assertTrue(all((ok1, ok2, ok3, ok4)))
        self.assertEqual(sent[0]["window"], "Calculator")
        self.assertIs(sent[1]["middle"], True)
        self.assertIs(sent[2]["middle"], True)
        self.assertEqual(sent[3]["delta"], 0)
        self.assertEqual(sent[3]["delta_x"], 120)

        # Error hints & retryable attached cleanly
        for code, exp_retry in (("stale_element", True), ("target_elevated", False), ("window_minimized", True), ("wait_timeout", True)):
            with self.subTest(code=code):
                with mock.patch.object(cli, "send_request", return_value={"ok": False, "error_code": code, "error": "boom"}):
                    ok, blocks = self.mcp.dispatch_tool("win_gui_ping", {})
                self.assertFalse(ok)
                meta = json.loads(blocks[0]["text"])
                self.assertTrue(meta.get("hint"))
                self.assertIs(meta.get("retryable"), exp_retry)

    def test_v21_type_with_uia_index_respects_disabled_click_policy(self):
        self.mcp.configure_runtime(read_only=False, disable_tools="win_gui_click")
        cli = self.mcp._get_cli_module()
        with mock.patch.object(cli, "send_request", side_effect=AssertionError("must not invoke send_request")):
            ok1, b1 = self.mcp.dispatch_tool("win_gui_type", {"text": "abc", "uia_index": 3})
            ok2, b2 = self.mcp.dispatch_tool("win_gui_batch", {"steps": [{"action": "type", "text": "abc", "uia_index": 3}]})
        self.assertFalse(ok1)
        self.assertFalse(ok2)
        self.assertEqual(json.loads(b1[0]["text"])["error_code"], "tool_disabled")
        self.assertEqual(json.loads(b2[0]["text"])["error_code"], "tool_disabled")

    def test_v21_initialize_instructions_and_protocol_2025_11_25(self):
        req = json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-11-25"}}) + "\n"
        p = subprocess.run([sys.executable, str(MCP_PATH), "--local", "--profile", "full"], input=req, capture_output=True, text=True, check=True)
        res = json.loads(p.stdout.strip())["result"]
        self.assertEqual(res["protocolVersion"], "2025-11-25")
        instr = res["instructions"]
        for tok in ("shot_rect", "expected_layout_hash", "win_gui_wait_for", "stale_layout", "target_elevated"):
            self.assertIn(tok, instr)

        p_def = subprocess.run([sys.executable, str(MCP_PATH), "--local"], input=req, capture_output=True, text=True, check=True)
        res_def = json.loads(p_def.stdout.strip())["result"]
        self.assertEqual(res_def["protocolVersion"], "2025-11-25")
        for tok in ("coord_space='shot'", "win_gui_drag_scroll", "target_self_blocked", "target_elevated"):
            self.assertIn(tok, res_def["instructions"])

    def test_v21_all_tools_have_bounds_enums_and_concise_descriptions(self):
        tools_by_name = {t["name"]: t for t in self.mcp.TOOLS}
        for t in self.mcp.TOOLS:
            dlen = len(t["description"])
            self.assertTrue(40 <= dlen <= 240, f"{t['name']} description length {dlen} out of range")
        self.assertEqual(tools_by_name["win_gui_uia"]["inputSchema"]["properties"]["max"]["maximum"], 300)
        self.assertEqual(tools_by_name["win_gui_uia"]["inputSchema"]["properties"]["depth"]["maximum"], 24)
        self.assertEqual(tools_by_name["win_gui_shot"]["inputSchema"]["properties"]["quality"]["maximum"], 100)
        self.assertIn("Button", tools_by_name["win_gui_click_uia"]["inputSchema"]["properties"]["role"]["enum"])
        self.assertIn("Edit", tools_by_name["win_gui_wait_for"]["inputSchema"]["properties"]["role"]["enum"])

    def test_v21_error_catalog_covers_all_critical_codes(self):
        expected = (
            "locked", "target_elevated", "input_blocked", "target_hung",
            "stale_layout", "stale_element", "window_minimized", "wait_timeout",
            "not_initialized", "untrusted_listener", "tool_disabled", "invalid_argument", "nested_batch",
        )
        for code in expected:
            self.assertIn(code, self.mcp.ERROR_HINTS)
            hint, retryable = self.mcp.ERROR_HINTS[code]
            self.assertTrue(isinstance(hint, str) and len(hint) > 10)
            self.assertIsInstance(retryable, bool)

    def test_v21_wait_for_max_width_and_strict_type_checks_for_new_params(self):
        cli = self.mcp._get_cli_module()
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
            ok, _ = self.mcp.dispatch_tool("win_gui_wait_for", {"frame_change": True, "max_width": 1280})
        self.assertTrue(ok)
        self.assertEqual(sent[0]["max_width"], 1280)

        for tool_name, bad_args in (
            ("win_gui_click", {"x": 10, "y": 20, "middle": "false"}),
            ("win_gui_scroll", {"x": 10, "y": 20, "delta_x": True}),
            ("win_gui_shot", {"window": 123}),
            ("win_gui_click", {"x": 10, "y": 20, "expect_process": 42}),
        ):
            with self.subTest(tool=tool_name, args=bad_args):
                ok_bad, blocks = self.mcp.dispatch_tool(tool_name, bad_args)
                self.assertFalse(ok_bad)
                meta = json.loads(blocks[0]["text"])
                self.assertEqual(meta["error_code"], "invalid_argument")
                self.assertTrue(meta.get("hint"))

    def test_v250_output_schema_and_structured_content_strictly_on_4_non_image_tools(self):
        expected_structured = {"win_gui_ping", "win_gui_status", "win_gui_uia", "win_gui_clipboard"}
        self.assertEqual(set(self.mcp.STRUCTURED_OUTPUT_TOOLS), expected_structured)

        for t in self.mcp.TOOLS:
            name = t["name"]
            if name in expected_structured:
                self.assertIn("outputSchema", t, f"{name} missing outputSchema")
                self.assertEqual(t["outputSchema"]["type"], "object")
                for prop_name, prop_def in t["outputSchema"]["properties"].items():
                    self.assertTrue(prop_def.get("description"), f"{name}.outputSchema.{prop_name} missing description")
            else:
                self.assertNotIn("outputSchema", t, f"Image/want_shot tool {name} must NOT declare outputSchema")

        # structuredContent emitted ONLY on ok=True non-image tools, NEVER on errors or image tools
        text_only = [{"type": "text", "text": json.dumps({"ok": True, "action": "ping"})}]
        with_image = [
            {"type": "text", "text": json.dumps({"ok": True, "action": "shot"})},
            {"type": "image", "data": "AAAA", "mimeType": "image/jpeg"},
        ]
        for tool_name in expected_structured:
            res_ok = self.mcp.build_tool_call_result(tool_name, True, text_only)
            self.assertIn("structuredContent", res_ok)
            self.assertEqual(res_ok["structuredContent"]["ok"], True)
            res_err = self.mcp.build_tool_call_result(tool_name, False, text_only)
            self.assertNotIn("structuredContent", res_err)
            res_img = self.mcp.build_tool_call_result(tool_name, True, with_image)
            self.assertNotIn("structuredContent", res_img)

        for tool_name in ("win_gui_shot", "win_gui_click", "win_gui_focus", "win_gui_batch", "win_gui_wait_for"):
            self.assertNotIn("structuredContent", self.mcp.build_tool_call_result(tool_name, True, text_only))
            self.assertNotIn("structuredContent", self.mcp.build_tool_call_result(tool_name, True, with_image))

    def test_v250_expect_process_forwarding_on_click_and_click_uia(self):
        cli = self.mcp._get_cli_module()
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
            ok1, _ = self.mcp.dispatch_tool("win_gui_click", {"x": 50, "y": 60, "expect_process": "OracleApp"})
            ok2, _ = self.mcp.dispatch_tool("win_gui_click_uia", {"query": "OK", "expect_process": "Calculator"})
        self.assertTrue(ok1 and ok2)
        self.assertEqual(sent[0]["expect_process"], "OracleApp")
        self.assertEqual(sent[1]["expect_process"], "Calculator")

    def test_v250_error_catalog_and_instructions_cover_v250_codes(self):
        for code in ("wrong_target", "ambiguous_match", "clipboard_private", "unauthorized", "read_timeout"):
            self.assertIn(code, self.mcp.ERROR_HINTS)
            hint, retryable = self.mcp.ERROR_HINTS[code]
            self.assertTrue(isinstance(hint, str) and len(hint) > 10)
            self.assertIsInstance(retryable, bool)
        for tok in ("expect_process", "wrong_target", "clipboard_private", "untrusted data"):
            self.assertIn(tok, self.mcp.SERVER_INSTRUCTIONS)

    def test_v250_protocol_negotiation_newest_first_and_all_supported(self):
        self.assertEqual(self.mcp.SUPPORTED_PROTOCOL_VERSIONS[0], "2026-07-28")
        reqs = "\n".join([
            json.dumps({"jsonrpc": "2.0", "id": i + 1, "method": "initialize", "params": {"protocolVersion": pv}})
            for i, pv in enumerate(self.mcp.SUPPORTED_PROTOCOL_VERSIONS)
        ] + [
            json.dumps({"jsonrpc": "2.0", "id": 99, "method": "initialize", "params": {"protocolVersion": "2099-01-01"}}),
        ]) + "\n"
        p = subprocess.run([sys.executable, str(MCP_PATH), "--local"], input=reqs, capture_output=True, text=True, check=True)
        lines = [json.loads(line) for line in p.stdout.strip().splitlines()]
        for i, pv in enumerate(self.mcp.SUPPORTED_PROTOCOL_VERSIONS):
            self.assertEqual(lines[i]["result"]["protocolVersion"], pv)
            sinfo = lines[i]["result"]["serverInfo"]
            self.assertEqual(sinfo["name"], "skydesk")
            self.assertEqual(sinfo["version"], self.mcp.VERSION)
            if pv >= "2025-11-25":
                self.assertIn("title", sinfo)
                self.assertIn("description", sinfo)
                self.assertIn("websiteUrl", sinfo)
            elif pv >= "2025-06-18":
                self.assertIn("title", sinfo)
                self.assertNotIn("description", sinfo)
            else:
                self.assertEqual(set(sinfo.keys()), {"name", "version"})
        self.assertEqual(lines[-1]["result"]["protocolVersion"], "2026-07-28")

    def test_v250_100pct_param_descriptions_including_batch_steps_and_allow_v1_flag(self):
        tools_by_name = {t["name"]: t for t in self.mcp.TOOLS}
        step_props = tools_by_name["win_gui_batch"]["inputSchema"]["properties"]["steps"]["items"]["properties"]
        for k, v in step_props.items():
            self.assertTrue(v.get("description"), f"win_gui_batch.steps.items.{k} missing description")

        parser = self.mcp.build_arg_parser()
        ns = parser.parse_args(["--local", "--allow-v1-fallback"])
        self.assertTrue(ns.local)
        self.assertTrue(ns.allow_v1_fallback)
        self.mcp.configure_runtime(local=True, allow_v1_fallback=True)
        cfg = self.mcp._get_cached_config(self.mcp._get_cli_module())
        self.assertTrue(cfg["allow_v1_fallback"])

    def test_v260_global_expect_target_on_all_input_tools_and_batch(self):
        cli = self.mcp._get_cli_module()
        cases = [
            ("win_gui_click", {"x": 50, "y": 60}, "click"),
            ("win_gui_click_uia", {"query": "OK"}, "click_uia"),
            ("win_gui_drag", {"x1": 10, "y1": 20, "x2": 30, "y2": 40}, "drag"),
            ("win_gui_scroll", {"x": 100, "y": 200, "delta": -120}, "scroll"),
            ("win_gui_type", {"text": "hello"}, "type"),
            ("win_gui_key", {"combo": "Ctrl+S"}, "key"),
            ("win_gui_batch", {"steps": [{"action": "type", "text": "abc", "paste": True, "clear": True, "press_enter": True}]}, "batch"),
        ]
        for tool_name, base_args, expected_act in cases:
            with self.subTest(tool=tool_name):
                sent = []
                args = dict(base_args)
                args.update({"expect_process": "AnyLogic", "expect_pid": 4321, "expect_hwnd": 98765})
                with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
                    ok, _ = self.mcp.dispatch_tool(tool_name, args)
                self.assertTrue(ok)
                self.assertEqual(sent[0]["action"], expected_act)
                self.assertEqual(sent[0]["expect_process"], "AnyLogic")
                self.assertEqual(sent[0]["expect_pid"], 4321)
                self.assertEqual(sent[0]["expect_hwnd"], 98765)

        for tool_name, bad_args in (
            ("win_gui_type", {"text": "hi", "expect_pid": -1}),
            ("win_gui_key", {"combo": "Enter", "expect_hwnd": True}),
            ("win_gui_scroll", {"x": 1, "y": 2, "expect_process": 123}),
            ("win_gui_drag", {"x1": 1, "y1": 2, "x2": 3, "y2": 4, "expect_hwnd": -10}),
            ("win_gui_batch", {"steps": [{"action": "sleep", "ms": 10}], "expect_pid": "42"}),
        ):
            with self.subTest(bad=tool_name, args=bad_args):
                ok_b, blocks = self.mcp.dispatch_tool(tool_name, bad_args)
                self.assertFalse(ok_b)
                self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "invalid_argument")

    def test_v260_structured_window_selectors_focus_shot_wait_for(self):
        cli = self.mcp._get_cli_module()
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
            ok_f, _ = self.mcp.dispatch_tool("win_gui_focus", {"process": "AnyLogic", "title_regex": "^AnyLogic", "exclude_title": "Errors", "hwnd": 555})
            ok_s1, _ = self.mcp.dispatch_tool("win_gui_shot", {"window": "Calculator"})
            ok_s2, _ = self.mcp.dispatch_tool("win_gui_shot", {"process": "AnyLogic", "title_regex": "Model", "exclude_title": "Open", "hwnd": 555})
            ok_w, _ = self.mcp.dispatch_tool("win_gui_wait_for", {"process": "explorer", "title_regex": "^Run$", "exclude_title": "Error", "timeout_ms": 3000})
        self.assertTrue(all((ok_f, ok_s1, ok_s2, ok_w)))
        self.assertEqual(sent[0]["process"], "AnyLogic")
        self.assertNotIn("query", sent[0])
        self.assertEqual(sent[0]["title_regex"], "^AnyLogic")
        self.assertEqual(sent[0]["exclude_title"], "Errors")
        self.assertEqual(sent[0]["hwnd"], 555)
        self.assertEqual(sent[1]["window"], "Calculator")
        self.assertEqual(sent[2]["process"], "AnyLogic")
        self.assertEqual(sent[2]["title_regex"], "Model")
        self.assertEqual(sent[2]["exclude_title"], "Open")
        self.assertEqual(sent[3]["process"], "explorer")
        self.assertEqual(sent[3]["title_regex"], "^Run$")
        self.assertEqual(sent[3]["exclude_title"], "Error")

        for tool_name, bad_args in (
            ("win_gui_focus", {}),
            ("win_gui_focus", {"exclude_title": "Errors"}),
            ("win_gui_focus", {"process": "notepad", "hwnd": -1}),
            ("win_gui_shot", {"exclude_title": "Errors"}),
            ("win_gui_wait_for", {"exclude_title": "Errors"}),
        ):
            with self.subTest(bad=tool_name, args=bad_args):
                ok_b, blocks = self.mcp.dispatch_tool(tool_name, bad_args)
                self.assertFalse(ok_b)
                self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "invalid_argument")

    def test_v260_batch_wait_for_policy_and_full_batch_step_schema_descriptions(self):
        self.mcp.configure_runtime(read_only=False, disable_tools="win_gui_wait_for")
        cli = self.mcp._get_cli_module()
        with mock.patch.object(cli, "send_request", side_effect=AssertionError("disabled wait_for step must not send")):
            ok, blocks = self.mcp.dispatch_tool("win_gui_batch", {
                "steps": [
                    {"action": "key", "combo": "Win+R"},
                    {"action": "wait_for", "active_window": "Run", "timeout_ms": 3000},
                ],
            })
        self.assertFalse(ok)
        self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "tool_disabled")

        tools_by_name = {t["name"]: t for t in self.mcp.TOOLS}
        step_items = tools_by_name["win_gui_batch"]["inputSchema"]["properties"]["steps"]["items"]
        self.assertIs(step_items.get("additionalProperties"), True)
        step_props = step_items["properties"]
        for req_step_prop in ("action", "ms", "wait_ms"):
            self.assertIn(req_step_prop, step_props)
            self.assertTrue(step_props[req_step_prop].get("description"), f"step.{req_step_prop} missing description")

        for tname in ("win_gui_click", "win_gui_click_uia", "win_gui_drag", "win_gui_scroll", "win_gui_type", "win_gui_key", "win_gui_batch"):
            props = tools_by_name[tname]["inputSchema"]["properties"]
            self.assertIn("expect_process", props, f"{tname} missing expect_process")
            self.assertTrue(props["expect_process"].get("description"))
        for k in ("expect_pid", "expect_hwnd"):
            self.assertIn(k, tools_by_name["win_gui_batch"]["inputSchema"]["properties"])
            self.assertTrue(tools_by_name["win_gui_batch"]["inputSchema"]["properties"][k].get("description"))

        cb_out = tools_by_name["win_gui_clipboard"]["outputSchema"]["properties"]
        self.assertIn("clipboard_len", cb_out)
        self.assertIn("verified", cb_out)
        self.assertTrue(cb_out["clipboard_len"].get("description"))
        self.assertTrue(cb_out["verified"].get("description"))
        self.assertIn("accelerator_key", tools_by_name["win_gui_uia"]["description"])
        self.assertIn("access_key", tools_by_name["win_gui_uia"]["description"])

    def test_v300_context_diet_under_budget_and_100pct_param_descriptions(self):
        full_compact = len(json.dumps(self.mcp.TOOLS, separators=(",", ":"))) + len(self.mcp.SERVER_INSTRUCTIONS)
        full_spaced = len(json.dumps(self.mcp.TOOLS)) + len(self.mcp.SERVER_INSTRUCTIONS)
        self.assertLessEqual(full_compact, 19000, f"Compact tools/list + instructions={full_compact} exceeds 19000")
        self.assertLessEqual(full_spaced, 20000, f"Spaced tools/list + instructions={full_spaced} exceeds 20000")

        for t in self.mcp.TOOLS:
            for p_name, p_schema in t["inputSchema"].get("properties", {}).items():
                desc = p_schema.get("description", "")
                self.assertTrue(isinstance(desc, str) and len(desc.strip()) >= 5, f"{t['name']}.{p_name} missing description")
            if "outputSchema" in t:
                for p_name, p_schema in t["outputSchema"].get("properties", {}).items():
                    desc = p_schema.get("description", "")
                    self.assertTrue(isinstance(desc, str) and len(desc.strip()) >= 5, f"{t['name']}.out.{p_name} missing description")
        step_props = {t["name"]: t for t in self.mcp.TOOLS}["win_gui_batch"]["inputSchema"]["properties"]["steps"]["items"]["properties"]
        for p_name, p_schema in step_props.items():
            self.assertTrue(p_schema.get("description"), f"win_gui_batch.steps.{p_name} missing description")

    def test_v300_profile_core_7_tools_and_batch_steps(self):
        expected_default = {
            "win_gui_status", "win_gui_shot", "win_gui_click",
            "win_gui_type", "win_gui_key", "win_gui_focus", "win_gui_drag_scroll",
        }
        self.assertEqual(set(self.mcp.CORE_PROFILE_TOOLS), expected_default)

        # --profile core is a silent backward-compatible alias for --profile default (7 lean tools)
        self.mcp.configure_runtime(profile="core")
        core_tools = self.mcp.get_active_tools()
        self.assertEqual({t["name"] for t in core_tools}, expected_default)
        core_chars = len(json.dumps(core_tools, separators=(",", ":"))) + len(self.mcp.get_server_instructions())
        self.assertLessEqual(core_chars, 5500, f"Default/core profile size={core_chars} exceeds ~1.35K tokens")

        # win_gui_batch under --profile full must permit wait_for / scroll / clipboard steps
        self.mcp.configure_runtime(profile="full")
        cli = self.mcp._get_cli_module()
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
            ok_b, _ = self.mcp.dispatch_tool("win_gui_batch", {
                "steps": [
                    {"action": "wait_for", "window_title": "Notepad", "timeout_ms": 2000},
                    {"action": "scroll", "x": 100, "y": 200, "delta": -120},
                ],
            })
        self.assertTrue(ok_b)
        self.assertEqual(sent[0]["action"], "batch")

        # --profile core + --read-only exposes only the 2 read-only default tools
        self.mcp.configure_runtime(profile="core", read_only=True)
        self.assertEqual({t["name"] for t in self.mcp.get_active_tools()}, {"win_gui_status", "win_gui_shot"})

        # End-to-end stdio JSON-RPC check for --profile core alias
        reqs = "\n".join([
            json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize"}),
            json.dumps({"jsonrpc": "2.0", "id": 2, "method": "tools/list"}),
        ]) + "\n"
        p = subprocess.run([sys.executable, str(MCP_PATH), "--local", "--profile", "core"], input=reqs, capture_output=True, text=True, check=True)
        lines = [json.loads(line) for line in p.stdout.strip().splitlines()]
        self.assertEqual({t["name"] for t in lines[1]["result"]["tools"]}, expected_default)

    def test_v300_auto_init_once_thread_safe_and_respects_boundaries(self):
        parser = self.mcp.build_arg_parser()
        ns = parser.parse_args(["--local", "--auto-init", "--profile", "core"])
        self.assertTrue(ns.local)
        self.assertTrue(ns.auto_init)
        self.assertEqual(ns.profile, "core")

        cli = self.mcp._get_cli_module()

        # 1. Auto-init runs cmd_init_local(..., no_task=True, quiet=True) ONCE on not_initialized and retries
        self.mcp.configure_runtime(local=True, auto_init=True, gui_port=18819, local_dir="/tmp/wsg-ai-test-1")
        init_calls = []
        send_calls = [0]

        def fake_init(cfg, src, no_task=False, quiet=False):
            init_calls.append((no_task, quiet, cfg["gui_port"]))
            return 0

        def fake_send(cfg, payload, timeout=20):
            send_calls[0] += 1
            self.assertFalse(cfg.get("auto_init"), "MCP must own auto_init without delegating back to CLI")
            if send_calls[0] == 1:
                return {"ok": False, "error_code": "not_initialized", "error": "missing token"}
            return {"ok": True, "action": payload["action"], "version": "5.2.0"}

        with mock.patch.object(cli, "cmd_init_local", side_effect=fake_init):
            with mock.patch.object(cli, "send_request", side_effect=fake_send):
                ok1, _ = self.mcp.dispatch_tool("win_gui_ping", {})
        self.assertTrue(ok1)
        self.assertEqual(init_calls, [(True, True, 18819)])
        self.assertEqual(send_calls[0], 2)

        # 2. Subsequent failure on the same endpoint must NOT re-invoke cmd_init_local
        with mock.patch.object(cli, "cmd_init_local", side_effect=AssertionError("must not re-run auto-init")):
            with mock.patch.object(cli, "send_request", return_value={"ok": False, "error_code": "not_initialized", "error": "down again"}):
                ok2, b2 = self.mcp.dispatch_tool("win_gui_ping", {})
        self.assertFalse(ok2)
        self.assertEqual(json.loads(b2[0]["text"])["error_code"], "not_initialized")

        # 3. Concurrent calls trigger cmd_init_local exactly ONCE (race lock)
        self.mcp.configure_runtime(local=True, auto_init=True, gui_port=18820, local_dir="/tmp/wsg-ai-test-2")
        init_done = threading.Event()
        conc_inits = [0]
        barrier = threading.Barrier(2)

        def slow_init(cfg, src, no_task=False, quiet=False):
            conc_inits[0] += 1
            time.sleep(0.08)
            init_done.set()
            return 0

        def conc_send(cfg, payload, timeout=20):
            if not init_done.is_set():
                try:
                    barrier.wait(timeout=1.0)
                except threading.BrokenBarrierError:
                    pass
                return {"ok": False, "error_code": "not_initialized", "error": "not ready"}
            return {"ok": True, "action": payload["action"]}

        results = []
        with mock.patch.object(cli, "cmd_init_local", side_effect=slow_init):
            with mock.patch.object(cli, "send_request", side_effect=conc_send):
                t1 = threading.Thread(target=lambda: results.append(self.mcp.dispatch_tool("win_gui_ping", {})[0]))
                t2 = threading.Thread(target=lambda: results.append(self.mcp.dispatch_tool("win_gui_status", {})[0]))
                t1.start()
                t2.start()
                t1.join(timeout=3.0)
                t2.join(timeout=3.0)
        self.assertEqual(conc_inits[0], 1)
        self.assertEqual(results, [True, True])

        # 4. Never triggers when auto_init=False, in SSH mode, or on untrusted_listener/locked/user_interrupted
        for mode_local, mode_ai, err_code in (
            (True, False, "not_initialized"),
            (False, True, "not_initialized"),
            (True, True, "untrusted_listener"),
            (True, True, "locked"),
            (True, True, "user_interrupted"),
        ):
            with self.subTest(local=mode_local, auto_init=mode_ai, err=err_code):
                self.mcp.configure_runtime(local=mode_local, auto_init=mode_ai, gui_port=18821)
                with mock.patch.object(cli, "cmd_init_local", side_effect=AssertionError("auto-init must not trigger")):
                    with mock.patch.object(cli, "send_request", return_value={"ok": False, "error_code": err_code, "error": err_code}):
                        ok_n, _ = self.mcp.dispatch_tool("win_gui_ping", {})
                self.assertFalse(ok_n)

    def test_v300_user_interrupted_kill_switch_error_hint_and_instructions(self):
        self.assertIn("user_interrupted", self.mcp.ERROR_HINTS)
        hint, retryable = self.mcp.ERROR_HINTS["user_interrupted"]
        self.assertIn("mouse", hint.lower())
        self.assertIs(retryable, False)
        self.assertIn("user_interrupted", self.mcp.SERVER_INSTRUCTIONS)

        cli = self.mcp._get_cli_module()
        with mock.patch.object(cli, "send_request", return_value={"ok": False, "error_code": "user_interrupted", "error": "User moved mouse", "delta_px": 120, "threshold_px": 40}):
            ok, blocks = self.mcp.dispatch_tool("win_gui_batch", {"steps": [{"action": "sleep", "ms": 50}]})
        self.assertFalse(ok)
        meta = json.loads(blocks[0]["text"])
        self.assertEqual(meta["error_code"], "user_interrupted")
        self.assertIs(meta["retryable"], False)
        self.assertTrue(meta["hint"])
        self.assertEqual(meta["delta_px"], 120)

    def test_disable_tools_enforced_across_post_shot_annotate_uia_text_paste_and_batch_coercions(self):
        cli = self.mcp._get_cli_module()
        with mock.patch.object(cli, "send_request", side_effect=AssertionError("policy-blocked request must not send")):
            # 1. --disable-tools win_gui_shot blocks want_shot on top-level tools and batch steps
            self.mcp.configure_runtime(read_only=False, disable_tools="win_gui_shot")
            for tool_name, tool_args in (
                ("win_gui_focus", {"query": "notepad", "want_shot": True}),
                ("win_gui_click", {"x": 10, "y": 20, "want_shot": True}),
                ("win_gui_click_uia", {"query": "Save", "want_shot": True}),
                ("win_gui_wait_for", {"window_title": "Save", "want_shot": True}),
                ("win_gui_batch", {"steps": [{"action": "sleep", "ms": 1}], "want_shot": True}),
                ("win_gui_batch", {"steps": [{"action": "sleep", "ms": 1, "want_shot": True}]}),
                ("win_gui_batch", {"steps": [{"action": "sleep", "ms": 1, "want_shot": "true"}]}),
            ):
                with self.subTest(case="disable_shot", tool=tool_name, args=tool_args):
                    ok, blocks = self.mcp.dispatch_tool(tool_name, tool_args)
                    self.assertFalse(ok)
                    self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "tool_disabled")

            # 2. --disable-tools win_gui_uia blocks annotate, shot_annotate, and wait_for(uia_text)
            self.mcp.configure_runtime(read_only=False, disable_tools="win_gui_uia")
            for tool_name, tool_args in (
                ("win_gui_shot", {"annotate": True}),
                ("win_gui_wait_for", {"uia_text": "Submit"}),
                ("win_gui_click", {"x": 10, "y": 20, "want_shot": True, "shot_annotate": True}),
                ("win_gui_click_uia", {"query": "Save", "want_shot": True, "shot_annotate": True}),
                ("win_gui_batch", {"steps": [{"action": "sleep", "ms": 1}], "want_shot": True, "shot_annotate": True}),
                ("win_gui_batch", {"steps": [{"action": "sleep", "ms": 1, "want_shot": True, "annotate": True}]}),
                ("win_gui_batch", {"steps": [{"action": "wait_for", "uia_text": "Done"}]}),
                ("win_gui_batch", {"steps": [{"action": "wait_for", "uia_text": 0}]}),
                ("win_gui_batch", {"steps": [{"action": "wait_for", "uia_text": False}]}),
            ):
                with self.subTest(case="disable_uia", tool=tool_name, args=tool_args):
                    ok, blocks = self.mcp.dispatch_tool(tool_name, tool_args)
                    self.assertFalse(ok)
                    self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "tool_disabled")

            # 3. --disable-tools win_gui_clipboard blocks type(paste=true) top-level and inside batch
            self.mcp.configure_runtime(read_only=False, disable_tools="win_gui_clipboard")
            for tool_name, tool_args in (
                ("win_gui_type", {"text": "secret", "paste": True}),
                ("win_gui_batch", {"steps": [{"action": "type", "text": "secret", "paste": True}]}),
                ("win_gui_batch", {"steps": [{"action": "type", "text": "secret", "paste": "true"}]}),
            ):
                with self.subTest(case="disable_clipboard", tool=tool_name, args=tool_args):
                    ok, blocks = self.mcp.dispatch_tool(tool_name, tool_args)
                    self.assertFalse(ok)
                    self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "tool_disabled")

            # 4. --disable-tools win_gui_click blocks string/float/bool uia_index coercions in batch
            self.mcp.configure_runtime(read_only=False, disable_tools="win_gui_click")
            for bad_idx in ("1", " 2 ", 1.0, True, -4294967295, "-4294967295"):
                with self.subTest(case="disable_click_coercion", uia_index=bad_idx):
                    ok, blocks = self.mcp.dispatch_tool(
                        "win_gui_batch",
                        {"steps": [{"action": "type", "text": "hi", "uia_index": bad_idx}]},
                    )
                    self.assertFalse(ok)
                    self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "tool_disabled")

        # Non-paste type without uia_index still works when clipboard & click are disabled
        sent = []
        self.mcp.configure_runtime(read_only=False, disable_tools="win_gui_clipboard,win_gui_click")
        with mock.patch.object(cli, "send_request", side_effect=lambda c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
            ok_t, _ = self.mcp.dispatch_tool("win_gui_batch", {"steps": [{"action": "type", "text": "ok", "uia_index": 0, "paste": False}]})
        self.assertTrue(ok_t)
        self.assertEqual(len(sent), 1)

    def test_wait_for_want_shot_uses_shot_max_width_without_clobbering_frame_change_max_width(self):
        cli = self.mcp._get_cli_module()
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
            ok1, _ = self.mcp.dispatch_tool("win_gui_wait_for", {
                "frame_change": True,
                "from_frame_hash": "0123456789abcdef",
                "want_shot": True,
                "shot_max_width": 1024,
            })
            ok2, _ = self.mcp.dispatch_tool("win_gui_wait_for", {
                "frame_change": True,
                "max_width": 640,
                "want_shot": True,
                "shot_max_width": 1024,
            })
        self.assertTrue(ok1 and ok2)
        # Native-res wait_for must NOT have max_width clobbered to 1024/1280
        self.assertNotIn("max_width", sent[0])
        self.assertEqual(sent[0]["shot_max_width"], 1024)
        # Explicit frame_change max_width=640 must remain 640 while shot_max_width=1024
        self.assertEqual(sent[1]["max_width"], 640)
        self.assertEqual(sent[1]["shot_max_width"], 1024)

    def test_mcp_stdio_rejects_oversized_line_without_crashing(self):
        big = "{" + (" " * (self.mcp.MAX_MCP_LINE_BYTES + 128)) + "}\n"
        ping = json.dumps({"jsonrpc": "2.0", "id": 9, "method": "ping"}) + "\n"
        p = subprocess.run(
            [sys.executable, str(MCP_PATH), "--local"],
            input=big + ping,
            capture_output=True,
            text=True,
            check=True,
        )
        lines = [json.loads(line) for line in p.stdout.strip().splitlines()]
        self.assertEqual(len(lines), 2)
        self.assertEqual(lines[0]["error"]["code"], -32600)
        self.assertEqual(lines[1]["id"], 9)
        self.assertEqual(lines[1]["result"], {})

    def test_no_local_and_no_auto_init_flags_override_env_and_config(self):
        parser = self.mcp.build_arg_parser()

        ns_default = parser.parse_args([])
        self.assertIsNone(ns_default.local)
        self.assertIsNone(ns_default.auto_init)

        ns_neg = parser.parse_args(["--no-local", "--no-auto-init"])
        self.assertIs(ns_neg.local, False)
        self.assertIs(ns_neg.auto_init, False)

        ns_last_neg = parser.parse_args(["--local", "--no-local", "--auto-init", "--no-auto-init"])
        self.assertIs(ns_last_neg.local, False)
        self.assertIs(ns_last_neg.auto_init, False)

        ns_last_pos = parser.parse_args(["--no-local", "--local", "--no-auto-init", "--auto-init"])
        self.assertIs(ns_last_pos.local, True)
        self.assertIs(ns_last_pos.auto_init, True)

        cli = self.mcp._get_cli_module()
        with tempfile.TemporaryDirectory() as tmpdir:
            cfg_p = Path(tmpdir) / "cfg.json"
            cfg_p.write_text(
                json.dumps({"local": True, "auto_init": True, "host": "user@10.0.0.9"}),
                encoding="utf-8",
            )
            env_patch = {"WIN_SSH_GUI_LOCAL": "1", "WIN_SSH_GUI_AUTO_INIT": "1"}
            with mock.patch.dict(os.environ, env_patch, clear=False):
                # Without flags, env/config enables local + auto_init
                self.mcp.configure_runtime(local=ns_default.local, auto_init=ns_default.auto_init, config=str(cfg_p))
                cfg_on = self.mcp._get_cached_config(cli)
                self.assertTrue(cfg_on["local"])
                self.assertTrue(cfg_on["auto_init"])

                # --no-local and --no-auto-init override both env and config.json
                self.mcp.configure_runtime(local=ns_neg.local, auto_init=ns_neg.auto_init, config=str(cfg_p))
                cfg_off = self.mcp._get_cached_config(cli)
                self.assertFalse(cfg_off["local"])
                self.assertFalse(cfg_off["auto_init"])

                # --local --no-auto-init prevents auto-init even when WIN_SSH_GUI_AUTO_INIT=1
                ns_loc_no_ai = parser.parse_args(["--local", "--no-auto-init"])
                self.mcp.configure_runtime(local=ns_loc_no_ai.local, auto_init=ns_loc_no_ai.auto_init, config=str(cfg_p), gui_port=18829)
                with mock.patch.object(cli, "cmd_init_local", side_effect=AssertionError("--no-auto-init must block auto-init")):
                    with mock.patch.object(cli, "send_request", return_value={"ok": False, "error_code": "not_initialized", "error": "missing token"}):
                        ok_res, _ = self.mcp.dispatch_tool("win_gui_ping", {})
                self.assertFalse(ok_res)

    def test_v320_wait_for_window_closed_schema_and_dispatch(self):
        tools_by_name = {t["name"]: t for t in self.mcp.TOOLS}
        wf_props = tools_by_name["win_gui_wait_for"]["inputSchema"]["properties"]
        self.assertIn("window_closed", wf_props)
        self.assertTrue(wf_props["window_closed"].get("description"))

        cli = self.mcp._get_cli_module()
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True, "matched": True})[1]):
            ok1, _ = self.mcp.dispatch_tool("win_gui_wait_for", {"window_closed": "Save As", "timeout_ms": 3000})
            ok2, _ = self.mcp.dispatch_tool("win_gui_wait_for", {"window_closed": "Progress", "process": "msiexec", "exclude_title": "Main", "want_shot": True})
        self.assertTrue(ok1 and ok2)
        self.assertEqual(sent[0]["window_closed"], "Save As")
        self.assertEqual(sent[1]["window_closed"], "Progress")
        self.assertEqual(sent[1]["process"], "msiexec")
        self.assertEqual(sent[1]["exclude_title"], "Main")
        self.assertIs(sent[1]["want_shot"], True)

        for bad_args in (
            {"window_closed": 123},
            {"window_closed": True},
            {"window_closed": "   "},
        ):
            with self.subTest(bad_args=bad_args):
                ok_b, blocks = self.mcp.dispatch_tool("win_gui_wait_for", bad_args)
                self.assertFalse(ok_b)
                self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "invalid_argument")

    def test_v320_coord_space_shot_mapping_bounds_layout_and_batch(self):
        tools_by_name = {t["name"]: t for t in self.mcp.TOOLS}
        for tname in ("win_gui_click", "win_gui_drag", "win_gui_scroll", "win_gui_batch"):
            cs_schema = tools_by_name[tname]["inputSchema"]["properties"].get("coord_space")
            self.assertIsInstance(cs_schema, dict, f"{tname} missing coord_space")
            self.assertEqual(cs_schema.get("enum"), ["screen", "shot", "norm1000"])
            self.assertTrue(cs_schema.get("description"))

        self.assertIn("no_shot_context", self.mcp.ERROR_HINTS)
        self.assertIn("no_shot_context", self.mcp._AUTO_INIT_NEVER_CODES)
        self.assertIn("coord_space='shot'", self.mcp.SERVER_INSTRUCTIONS)

        cli = self.mcp._get_cli_module()
        # 1. Fail closed with no_shot_context before any screenshot is cached
        with mock.patch.object(cli, "send_request", side_effect=AssertionError("must fail before send_request")):
            for tname, targs in (
                ("win_gui_click", {"x": 100, "y": 200, "coord_space": "shot"}),
                ("win_gui_drag", {"x1": 10, "y1": 20, "x2": 30, "y2": 40, "coord_space": "shot"}),
                ("win_gui_scroll", {"x": 50, "y": 60, "coord_space": "shot"}),
                ("win_gui_batch", {"coord_space": "shot", "steps": [{"action": "click", "x": 10, "y": 20}]}),
            ):
                with self.subTest(no_shot=tname):
                    ok_ns, blocks = self.mcp.dispatch_tool(tname, targs)
                    self.assertFalse(ok_ns)
                    meta = json.loads(blocks[0]["text"])
                    self.assertEqual(meta["error_code"], "no_shot_context")
                    self.assertIs(meta["retryable"], True)

        # 2. Failed shot with image must NOT populate cache
        b64 = base64.b64encode(b"\xff\xd8\xff\xd9").decode("ascii")
        failed_shot = {
            "ok": False,
            "error_code": "capture_failed",
            "image": {"format": "jpeg", "x": 0, "y": 0, "width": 100, "height": 100, "data_b64": b64},
        }
        with mock.patch.object(cli, "send_request", return_value=failed_shot):
            ok_fs, _ = self.mcp.dispatch_tool("win_gui_shot", {})
        self.assertFalse(ok_fs)
        ok_still_ns, blocks = self.mcp.dispatch_tool("win_gui_click", {"x": 10, "y": 10, "coord_space": "shot"})
        self.assertFalse(ok_still_ns)
        self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "no_shot_context")

        # 3. Populate cache from multi-monitor negative-origin scaled shot (-1920, 120, 1920x1200 -> 1280x800, 1.5x)
        shot_resp = {
            "ok": True,
            "action": "shot",
            "layout_hash": "layout_v320_a",
            "image": {
                "format": "jpeg",
                "bytes": 4,
                "x": -1920,
                "y": 120,
                "width": 1280,
                "height": 800,
                "orig_width": 1920,
                "orig_height": 1200,
                "scale_x": 1.5,
                "scale_y": 1.5,
                "frame_hash": "0123456789abcdef",
                "data_b64": b64,
            },
        }
        with mock.patch.object(cli, "send_request", return_value=shot_resp):
            ok_s, _ = self.mcp.dispatch_tool("win_gui_shot", {"max_width": 1280})
        self.assertTrue(ok_s)

        # 4. Unchanged shot keeps previous cached shot transform intact
        with mock.patch.object(cli, "send_request", return_value={"ok": True, "unchanged": True, "frame_hash": "0123456789abcdef"}):
            ok_u, _ = self.mcp.dispatch_tool("win_gui_shot", {"if_changed_from": "0123456789abcdef"})
        self.assertTrue(ok_u)

        # 5. click, drag, scroll map accurately, auto-attach expected_layout_hash, and respect explicit override
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
            ok_c1, _ = self.mcp.dispatch_tool("win_gui_click", {"x": 640, "y": 400, "coord_space": "shot"})
            ok_c2, _ = self.mcp.dispatch_tool("win_gui_click", {"x": 0, "y": 0, "coord_space": "shot", "expected_layout_hash": "custom_hash"})
            ok_d, _ = self.mcp.dispatch_tool("win_gui_drag", {"x1": 100, "y1": 200, "x2": 1279, "y2": 799, "coord_space": "shot"})
            ok_sc, _ = self.mcp.dispatch_tool("win_gui_scroll", {"x": 200, "y": 100, "delta": -120, "coord_space": "shot"})
            ok_uia, _ = self.mcp.dispatch_tool("win_gui_click", {"uia_index": 3, "coord_space": "shot"})
        self.assertTrue(all((ok_c1, ok_c2, ok_d, ok_sc, ok_uia)))
        self.assertEqual((sent[0]["x"], sent[0]["y"]), (-960, 720))
        self.assertEqual(sent[0]["expected_layout_hash"], "layout_v320_a")
        self.assertNotIn("coord_space", sent[0])
        self.assertEqual((sent[1]["x"], sent[1]["y"]), (-1920, 120))
        self.assertEqual(sent[1]["expected_layout_hash"], "custom_hash")
        self.assertEqual((sent[2]["x1"], sent[2]["y1"], sent[2]["x2"], sent[2]["y2"]), (-1770, 420, -2, 1318))
        self.assertEqual(sent[2]["expected_layout_hash"], "layout_v320_a")
        self.assertEqual((sent[3]["x"], sent[3]["y"]), (-1620, 270))
        self.assertEqual(sent[3]["expected_layout_hash"], "layout_v320_a")
        self.assertEqual(sent[4]["uia_index"], 3)
        self.assertNotIn("x", sent[4])

        # 6. Out-of-bounds shot coordinates fail closed with point_off_screen; invalid coord_space -> invalid_argument
        with mock.patch.object(cli, "send_request", side_effect=AssertionError("invalid coord must not send")):
            for bad_x, bad_y in ((-1, 0), (0, -1), (1280, 100), (100, 800)):
                with self.subTest(oob=(bad_x, bad_y)):
                    ok_o, blocks = self.mcp.dispatch_tool("win_gui_click", {"x": bad_x, "y": bad_y, "coord_space": "shot"})
                    self.assertFalse(ok_o)
                    self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "point_off_screen")
            for bad_cs in ("window", 123, True):
                with self.subTest(bad_cs=bad_cs):
                    ok_i, blocks = self.mcp.dispatch_tool("win_gui_click", {"x": 10, "y": 10, "coord_space": bad_cs})
                    self.assertFalse(ok_i)
                    self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "invalid_argument")

        # 7. Batch top-level inheritance, per-step override, uia_index bypass, non-mutation & post-action want_shot cache refresh
        orig_steps = [
            {"action": "click", "x": 100, "y": 100},
            {"action": "click", "x": 500, "y": 600, "coord_space": "screen"},
            {"action": "drag", "x1": 10, "y1": 20, "x2": 30, "y2": 40},
            {"action": "scroll", "x": 40, "y": 50, "delta": -120},
            {"action": "click", "uia_index": 2},
            {"action": "type", "text": "ok"},
        ]
        new_shot_resp = {
            "ok": True,
            "action": "batch",
            "layout_hash": "layout_v320_b",
            "image": {
                "format": "jpeg",
                "bytes": 4,
                "x": 0,
                "y": 0,
                "width": 1000,
                "height": 500,
                "orig_width": 2000,
                "orig_height": 1000,
                "scale_x": 2.0,
                "scale_y": 2.0,
                "data_b64": b64,
            },
        }
        batch_sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (batch_sent.append(dict(p)), new_shot_resp)[1]):
            ok_b, _ = self.mcp.dispatch_tool("win_gui_batch", {"coord_space": "shot", "steps": orig_steps, "want_shot": True})
        self.assertTrue(ok_b)
        # Caller's steps were not mutated
        self.assertEqual(orig_steps[0]["x"], 100)
        self.assertEqual(orig_steps[1]["coord_space"], "screen")
        sent_steps = batch_sent[0]["steps"]
        self.assertEqual((sent_steps[0]["x"], sent_steps[0]["y"]), (-1770, 270))
        self.assertEqual((sent_steps[1]["x"], sent_steps[1]["y"]), (500, 600))
        self.assertNotIn("coord_space", sent_steps[1])
        self.assertEqual((sent_steps[2]["x1"], sent_steps[2]["y1"], sent_steps[2]["x2"], sent_steps[2]["y2"]), (-1905, 150, -1875, 180))
        self.assertEqual((sent_steps[3]["x"], sent_steps[3]["y"]), (-1860, 195))
        self.assertEqual(sent_steps[4]["uia_index"], 2)
        self.assertEqual(batch_sent[0]["expected_layout_hash"], "layout_v320_a")

        # Next click automatically uses the refreshed 2.0x post-action shot cache
        next_sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (next_sent.append(dict(p)), {"ok": True})[1]):
            ok_next, _ = self.mcp.dispatch_tool("win_gui_click", {"x": 250, "y": 150, "coord_space": "shot"})
        self.assertTrue(ok_next)
        self.assertEqual((next_sent[0]["x"], next_sent[0]["y"]), (500, 300))
        self.assertEqual(next_sent[0]["expected_layout_hash"], "layout_v320_b")

    def test_v330_batch_key_keys_alias_normalization_mcp_and_recipes(self):
        cli = self.mcp._get_cli_module()
        orig_steps = [
            {"action": "key", "key": "Ctrl+t"},
            {"action": "key", "keys": "Ctrl+Shift+T", "wait_ms": 120},
            {"action": "key", "combo": "Enter", "key": "Esc"},
            {"action": "key", "combo": "   ", "keys": "Alt+F4"},
            {"action": "key", "key": 42},
        ]
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
            ok, _ = self.mcp.dispatch_tool("win_gui_batch", {"steps": orig_steps})
        self.assertTrue(ok)
        # Caller input must not be mutated
        self.assertIn("key", orig_steps[0])
        self.assertNotIn("combo", orig_steps[0])
        self.assertEqual(sent[0]["steps"], [
            {"action": "key", "combo": "Ctrl+t"},
            {"action": "key", "combo": "Ctrl+Shift+T", "wait_ms": 120},
            {"action": "key", "combo": "Enter", "key": "Esc"},
            {"action": "key", "combo": "Alt+F4"},
            {"action": "key", "key": 42},
        ])

        # Also works in --recipes dry_run / run compilation
        with tempfile.TemporaryDirectory() as rdir:
            self.mcp.configure_runtime(recipes=True, recipes_dir=rdir, targets="")
            ok_s, _ = self.mcp.dispatch_tool("win_gui_recipe", {
                "mode": "save",
                "name": "open_tab",
                "steps": [{"action": "key", "key": "{hotkey}"}],
                "params": {"hotkey": "Ctrl+t"},
            })
            self.assertTrue(ok_s)
            ok_r, blocks = self.mcp.dispatch_tool("win_gui_recipe", {
                "mode": "run",
                "name": "open_tab",
                "dry_run": True,
            })
            self.assertTrue(ok_r)
            data = json.loads(blocks[0]["text"])
            self.assertEqual(data["batch"]["steps"], [{"action": "key", "combo": "Ctrl+t"}])

    def test_v330_targets_zero_overhead_when_omitted(self):
        env_clean = {k: v for k, v in os.environ.items() if not k.startswith(("WIN_SSH_GUI_", "SKYDESK_"))}
        reqs = "\n".join([
            json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-11-25"}}),
            json.dumps({"jsonrpc": "2.0", "id": 2, "method": "tools/list"}),
            json.dumps({"jsonrpc": "2.0", "id": 3, "method": "tools/call", "params": {"name": "win_gui_targets", "arguments": {}}}),
        ]) + "\n"
        # Default profile (omitted --profile) gives 7 lean tools with zero target overhead
        p_def = subprocess.run([sys.executable, str(MCP_PATH)], input=reqs, capture_output=True, text=True, env=env_clean, check=True)
        lines_def = [json.loads(l) for l in p_def.stdout.strip().splitlines()]
        tools_def = lines_def[1]["result"]["tools"]
        def_chars = len(json.dumps(tools_def, separators=(",", ":"))) + len(lines_def[0]["result"]["instructions"])
        self.assertEqual(len(tools_def), 7)
        self.assertLessEqual(def_chars, 5500)
        for t in tools_def:
            self.assertNotIn("target", t["inputSchema"].get("properties", {}))
            self.assertNotEqual(t["name"], "win_gui_targets")
        self.assertEqual(lines_def[2]["error"]["code"], -32602)

        # Full profile gives 14 tools (15 with --allow-launch) with zero target overhead
        p_full = subprocess.run([sys.executable, str(MCP_PATH), "--profile", "full"], input=reqs, capture_output=True, text=True, env=env_clean, check=True)
        lines_full = [json.loads(l) for l in p_full.stdout.strip().splitlines()]
        tools_full = lines_full[1]["result"]["tools"]
        instr_full = lines_full[0]["result"]["instructions"]
        self.assertEqual(len(tools_full), 14)
        self.assertEqual(tools_full, [t for t in self.mcp.TOOLS if t["name"] != "win_gui_launch"])
        full_chars = len(json.dumps(tools_full, separators=(",", ":"))) + len(instr_full)
        self.assertLessEqual(full_chars, 18500)
        for t in tools_full:
            self.assertNotIn("target", t["inputSchema"].get("properties", {}))
            self.assertNotEqual(t["name"], "win_gui_targets")
        # Calling win_gui_targets when --targets is off fails with JSON-RPC -32602
        self.assertEqual(lines_full[2]["error"]["code"], -32602)

        # Core alias also has zero target overhead and stays within default lean budget
        p_core = subprocess.run([sys.executable, str(MCP_PATH), "--profile", "core"], input=reqs, capture_output=True, text=True, env=env_clean, check=True)
        lines_core = [json.loads(l) for l in p_core.stdout.strip().splitlines()]
        tools_core = lines_core[1]["result"]["tools"]
        core_chars = len(json.dumps(tools_core, separators=(",", ":"))) + len(lines_core[0]["result"]["instructions"])
        self.assertEqual(len(tools_core), 7)
        self.assertLessEqual(core_chars, 5500)

        # Explicitly passing target= when --targets is off fails closed with unknown_target
        cli = self.mcp._get_cli_module()
        with mock.patch.object(cli, "send_request", side_effect=AssertionError("must fail closed")):
            ok_u, blocks = self.mcp.dispatch_tool("win_gui_ping", {"target": "rtx"})
        self.assertFalse(ok_u)
        self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "unknown_target")

    def test_v330_targets_schema_glama_a_profiles_policy_and_list_tool(self):
        with tempfile.TemporaryDirectory() as tmpdir:
            base_cfg = Path(tmpdir) / "laptop.json"
            base_cfg.write_text(json.dumps({
                "host": "bob@127.0.0.1",
                "ssh_port": "2224",
                "gui_port": 18799,
                "task_name": "Host-Laptop-GUI",
            }), encoding="utf-8")

            targets_file = Path(tmpdir) / "targets.json"
            targets_file.write_text(json.dumps({
                "default": "rtx",
                "rtx": {
                    "host": "127.0.0.1",
                    "user": "alice",
                    "port": 2223,
                    "identity": "~/.ssh/id_ed25519_rtx",
                    "description": "Home RTX desktop",
                },
                "laptop": {
                    "config": "laptop.json",
                    "description": "Personal laptop",
                },
                "local-vm": {
                    "local": True,
                    "port": 18811,
                    "auto_init": True,
                },
            }), encoding="utf-8")

            # Verify via WIN_SSH_GUI_TARGETS env var too
            with mock.patch.dict(os.environ, {"WIN_SSH_GUI_TARGETS": str(targets_file)}, clear=False):
                self.mcp.configure_runtime(profile="full", read_only=False, recipes=False, disable_tools=set(), targets=None)
                tools_full = self.mcp.get_active_tools()
                self.assertEqual(len(tools_full), 15)
                names = [t["name"] for t in tools_full]
                self.assertIn("win_gui_targets", names)
                for t in tools_full:
                    self.assertTrue(t.get("title"))
                    props = t["inputSchema"].get("properties", {})
                    for p_name, p_schema in props.items():
                        self.assertTrue(p_schema.get("description"), f"{t['name']}.{p_name} missing description")
                    if t["name"] == "win_gui_targets":
                        self.assertNotIn("target", props)
                        self.assertIn("outputSchema", t)
                    else:
                        self.assertIn("target", props)
                        self.assertEqual(props["target"]["enum"], ["rtx", "laptop", "local-vm"])
                        self.assertIn("rtx", props["target"]["description"])

                # Global TOOLS constant must remain completely unmutated
                for base_tool in self.mcp.TOOLS:
                    self.assertNotIn("target", base_tool["inputSchema"].get("properties", {}))

                # Call win_gui_targets and verify structuredContent + no secret leakage
                ok_t, blocks_t = self.mcp.dispatch_tool("win_gui_targets", {})
                self.assertTrue(ok_t)
                res_t = self.mcp.build_tool_call_result("win_gui_targets", ok_t, blocks_t)
                self.assertIn("structuredContent", res_t)
                sc = res_t["structuredContent"]
                self.assertEqual(sc["default"], "rtx")
                self.assertEqual(sc["count"], 3)
                by_name = {item["name"]: item for item in sc["targets"]}
                self.assertEqual(by_name["rtx"]["host"], "alice@127.0.0.1")
                self.assertEqual(by_name["rtx"]["ssh_port"], 2223)
                self.assertTrue(by_name["rtx"]["default"])
                self.assertEqual(by_name["rtx"]["description"], "Home RTX desktop")
                self.assertNotIn("key", by_name["rtx"])
                self.assertEqual(by_name["laptop"]["host"], "bob@127.0.0.1")
                self.assertEqual(by_name["laptop"]["ssh_port"], 2224)
                self.assertEqual(by_name["local-vm"]["mode"], "local")
                self.assertEqual(by_name["local-vm"]["gui_port"], 18811)

            # Profile default (and alias core) + read-only + recipes + disable-tools interactions
            self.mcp.configure_runtime(profile="core", targets=str(targets_file))
            self.assertEqual(len(self.mcp.get_active_tools()), 8)

            self.mcp.configure_runtime(profile="full", read_only=True, targets=str(targets_file))
            ro_names = {t["name"] for t in self.mcp.get_active_tools()}
            self.assertEqual(ro_names, {"win_gui_ping", "win_gui_status", "win_gui_shot", "win_gui_uia", "win_gui_wait_for", "win_gui_targets"})

            self.mcp.configure_runtime(profile="full", recipes=True, targets=str(targets_file))
            rec_tools = {t["name"]: t for t in self.mcp.get_active_tools()}
            self.assertEqual(len(rec_tools), 16)
            self.assertIn("target", rec_tools["win_gui_recipe"]["inputSchema"]["properties"])
            self.assertNotIn("target", self.mcp.RECIPE_TOOL["inputSchema"]["properties"])

            self.mcp.configure_runtime(profile="full", disable_tools="win_gui_targets", targets=str(targets_file))
            self.assertEqual(len(self.mcp.get_active_tools()), 14)
            ok_dis, b_dis = self.mcp.dispatch_tool("win_gui_targets", {})
            self.assertFalse(ok_dis)
            self.assertEqual(json.loads(b_dis[0]["text"])["error_code"], "tool_disabled")

            # Nested {"targets": {...}} layout without explicit "default" defaults to first key
            nested_file = Path(tmpdir) / "nested.json"
            nested_file.write_text(json.dumps({
                "targets": {
                    "first": {"local": True, "gui_port": 18812},
                    "second": {"host": "u@10.0.0.2"},
                }
            }), encoding="utf-8")
            self.mcp.configure_runtime(targets=str(nested_file))
            ok_n, b_n = self.mcp.dispatch_tool("win_gui_targets", {})
            self.assertTrue(ok_n)
            self.assertEqual(json.loads(b_n[0]["text"])["default"], "first")

    def test_v330_targets_live_routing_isolated_clients_and_isolated_shot_meta(self):
        tok_a = "1" * 48
        tok_b = "2" * 48
        b64 = base64.b64encode(b"\xff\xd8\xff\xd9").decode("ascii")

        def make_handler(label, x0, y0, w, h, ow, oh, sx, sy, lhash):
            def _h(req):
                act = req.get("action")
                if act == "shot":
                    return {
                        "ok": True,
                        "action": "shot",
                        "machine": label,
                        "layout_hash": lhash,
                        "image": {
                            "format": "jpeg",
                            "bytes": 4,
                            "x": x0,
                            "y": y0,
                            "width": w,
                            "height": h,
                            "orig_width": ow,
                            "orig_height": oh,
                            "scale_x": sx,
                            "scale_y": sy,
                            "data_b64": b64,
                        },
                    }
                return {"ok": True, "action": act, "machine": label, "layout_hash": lhash, "echo": dict(req)}
            return _h

        with tempfile.TemporaryDirectory() as tmpdir:
            tok_a_p = Path(tmpdir) / "alpha.token"
            tok_b_p = Path(tmpdir) / "beta.token"
            tok_a_p.write_text(tok_a + "\n", encoding="utf-8")
            tok_b_p.write_text(tok_b + "\n", encoding="utf-8")

            with MockLocalListener(tok_a, handler=make_handler("alpha", 0, 0, 960, 540, 1920, 1080, 2.0, 2.0, "hash_alpha")) as srv_a:
                with MockLocalListener(tok_b, handler=make_handler("beta", -2560, 100, 1280, 720, 2560, 1440, 2.0, 2.0, "hash_beta")) as srv_b:
                    targets_file = Path(tmpdir) / "targets.json"
                    targets_file.write_text(json.dumps({
                        "default": "alpha",
                        "alpha": {"local": True, "gui_port": srv_a.port, "token_file": str(tok_a_p)},
                        "beta": {"local": True, "gui_port": srv_b.port, "token_file": str(tok_b_p)},
                    }), encoding="utf-8")
                    self.mcp.configure_runtime(targets=str(targets_file))

                    # 1. Default target (omitted) routes to alpha; explicit beta routes to beta
                    ok1, b1 = self.mcp.dispatch_tool("win_gui_ping", {})
                    ok2, b2 = self.mcp.dispatch_tool("win_gui_ping", {"target": "beta"})
                    ok3, b3 = self.mcp.dispatch_tool("win_gui_status", {"target": "alpha"})
                    ok4, b4 = self.mcp.dispatch_tool("win_gui_click_uia", {"target": "beta", "query": "OK"})
                    self.assertTrue(all((ok1, ok2, ok3, ok4)))
                    self.assertEqual((json.loads(b1[0]["text"])["machine"], json.loads(b1[0]["text"])["target"]), ("alpha", "alpha"))
                    self.assertEqual((json.loads(b2[0]["text"])["machine"], json.loads(b2[0]["text"])["target"]), ("beta", "beta"))
                    self.assertEqual(json.loads(b3[0]["text"])["machine"], "alpha")
                    self.assertEqual(json.loads(b4[0]["text"])["machine"], "beta")

                    # 2. Shot on alpha populates ONLY alpha's shot_meta; beta still has no_shot_context!
                    ok_sa, _ = self.mcp.dispatch_tool("win_gui_shot", {"target": "alpha"})
                    self.assertTrue(ok_sa)
                    ok_cb_no, blocks_cb_no = self.mcp.dispatch_tool("win_gui_click", {"target": "beta", "x": 100, "y": 100, "coord_space": "shot"})
                    self.assertFalse(ok_cb_no)
                    self.assertEqual(json.loads(blocks_cb_no[0]["text"])["error_code"], "no_shot_context")

                    # 3. Shot on beta populates ONLY beta's shot_meta without clobbering alpha!
                    ok_sb, _ = self.mcp.dispatch_tool("win_gui_shot", {"target": "beta"})
                    self.assertTrue(ok_sb)

                    ok_ca, blocks_ca = self.mcp.dispatch_tool("win_gui_click", {"target": "alpha", "x": 100, "y": 50, "coord_space": "shot"})
                    ok_cb, blocks_cb = self.mcp.dispatch_tool("win_gui_batch", {
                        "target": "beta",
                        "coord_space": "shot",
                        "steps": [
                            {"action": "click", "x": 100, "y": 50},
                            {"action": "key", "key": "Ctrl+t"},
                        ],
                    })
                    self.assertTrue(ok_ca and ok_cb)
                    ca_echo = json.loads(blocks_ca[0]["text"])["echo"]
                    cb_echo = json.loads(blocks_cb[0]["text"])["echo"]
                    self.assertEqual((ca_echo["x"], ca_echo["y"], ca_echo["expected_layout_hash"]), (200, 100, "hash_alpha"))
                    self.assertEqual(cb_echo["expected_layout_hash"], "hash_beta")
                    self.assertEqual((cb_echo["steps"][0]["x"], cb_echo["steps"][0]["y"]), (-2360, 200))
                    self.assertEqual(cb_echo["steps"][1], {"action": "key", "combo": "Ctrl+t"})

                    # 4. Isolated PersistentClient per target: both kept single keep-alive TCP connection!
                    self.assertEqual(srv_a.accept_count, 1)
                    self.assertEqual(srv_b.accept_count, 1)

                    # 5. Fail-closed unknown_target & invalid target types
                    for bad_t in ("gamma", "", " alpha ", "../alpha"):
                        with self.subTest(unknown_target=bad_t):
                            ok_u, blocks_u = self.mcp.dispatch_tool("win_gui_ping", {"target": bad_t})
                            self.assertFalse(ok_u)
                            meta_u = json.loads(blocks_u[0]["text"])
                            self.assertEqual(meta_u["error_code"], "unknown_target")
                            self.assertIs(meta_u["retryable"], False)
                    for bad_type in (123, True, ["alpha"]):
                        with self.subTest(bad_type=bad_type):
                            ok_bt, blocks_bt = self.mcp.dispatch_tool("win_gui_ping", {"target": bad_type})
                            self.assertFalse(ok_bt)
                            self.assertEqual(json.loads(blocks_bt[0]["text"])["error_code"], "invalid_argument")

    def test_v330_targets_rejects_path_traversal_symlinks_and_malformed_configs_on_startup(self):
        with tempfile.TemporaryDirectory() as tmpdir:
            td = Path(tmpdir)

            # 1. Path traversal and empty --targets rejected on CLI startup (exit code 2)
            for bad_arg in ("", "../targets.json", "sub/../../targets.json", r"..\targets.json"):
                with self.subTest(cli_bad_targets=bad_arg):
                    p = subprocess.run(
                        [sys.executable, str(MCP_PATH), "--targets", bad_arg],
                        input="",
                        capture_output=True,
                        text=True,
                    )
                    self.assertEqual(p.returncode, 2)
                    self.assertTrue(p.stderr.strip())

            # 2. Malformed JSON / schema / path-traversal / option-injection configs fail closed
            bad_configs = {
                "not_json": "{broken",
                "not_object": "[]",
                "empty_obj": "{}",
                "unknown_default": json.dumps({"default": "missing", "a": {"local": True}}),
                "non_str_default": json.dumps({"default": 1, "a": {"local": True}}),
                "bad_target_name_traversal": json.dumps({"../evil": {"local": True}}),
                "bad_target_name_space": json.dumps({"bad name": {"local": True}}),
                "unknown_field": json.dumps({"a": {"local": True, "bogus": 1}}),
                "missing_host_ssh": json.dumps({"a": {"port": 2222}}),
                "host_opt_inject": json.dumps({"a": {"host": "-oProxyCommand=id"}}),
                "user_opt_inject": json.dumps({"a": {"host": "127.0.0.1", "user": "-oBad"}}),
                "identity_traversal": json.dumps({"a": {"host": "u@127.0.0.1", "identity": "../secret.key"}}),
                "identity_opt_inject": json.dumps({"a": {"host": "u@127.0.0.1", "identity": "-oBad"}}),
                "local_dir_traversal": json.dumps({"a": {"local": True, "local_dir": "/tmp/../etc"}}),
                "token_file_traversal": json.dumps({"a": {"local": True, "token_file": "../tok"}}),
                "config_traversal": json.dumps({"a": {"config": "../other.json"}}),
                "bad_port_bool": json.dumps({"a": {"host": "u@127.0.0.1", "port": True}}),
                "bad_port_range": json.dumps({"a": {"host": "u@127.0.0.1", "port": 70000}}),
                "bad_local_type": json.dumps({"a": {"local": "true"}}),
                "conflict_ports": json.dumps({"a": {"host": "u@127.0.0.1", "port": 2222, "ssh_port": 2223}}),
                "conflict_user_host": json.dumps({"a": {"host": "alice@127.0.0.1", "user": "bob"}}),
                "bad_control_persist": json.dumps({"a": {"host": "u@127.0.0.1", "control_persist": "-oBad"}}),
            }
            for case_name, content in bad_configs.items():
                with self.subTest(bad_config=case_name):
                    fp = td / f"{case_name}.json"
                    fp.write_text(content, encoding="utf-8")
                    with self.assertRaises(ValueError):
                        self.mcp.configure_runtime(targets=str(fp))

            # Startup subprocess check on a malformed config returns exit code 2
            malformed_p = td / "not_json.json"
            proc = subprocess.run(
                [sys.executable, str(MCP_PATH), "--targets", str(malformed_p)],
                input="",
                capture_output=True,
                text=True,
            )
            self.assertEqual(proc.returncode, 2)
            self.assertIn("error:", proc.stderr.lower())

            # 3. Symlink targets file refused on startup (where platform supports symlinks)
            real_t = td / "real.json"
            real_t.write_text(json.dumps({"a": {"local": True}}), encoding="utf-8")
            sym_t = td / "link.json"
            try:
                os.symlink(str(real_t), str(sym_t))
                symlink_created = True
            except (OSError, NotImplementedError):
                symlink_created = False
            if symlink_created:
                with self.assertRaises(ValueError):
                    self.mcp.configure_runtime(targets=str(sym_t))

    def test_v340_compact_som_json_diet_and_core_annotate_max_40(self):
        tools_by_name = {t["name"]: t for t in self.mcp.TOOLS}
        shot_props = tools_by_name["win_gui_shot"]["inputSchema"]["properties"]
        self.assertIn("annotate_max", shot_props)
        self.assertEqual(shot_props["annotate_max"]["minimum"], 1)
        self.assertTrue(shot_props["annotate_max"].get("description"))

        # Build a realistic 60-element Paint/Save-Dialog annotated shot (35 interactive + 25 Text)
        raw_elements = []
        for i in range(1, 61):
            role = "Text" if i <= 25 else "Button"
            raw_elements.append({
                "index": i,
                "role": role,
                "name": f"Control {i}",
                "id": "" if i % 2 == 0 else f"btn_{i}",
                "enabled": False if i == 30 else True,
                "rect": [100 + i * 10, 200, 80, 28],
                "center": [140 + i * 10, 214],
                "value": "",
                "access_key": "",
                "accelerator_key": "Ctrl+S" if i == 26 else "",
            })
        b64 = base64.b64encode(b"\xff\xd8\xff\xd9").decode("ascii")
        agent_resp = {
            "ok": True,
            "action": "shot",
            "locked": False,
            "annotated": True,
            "annotation_id": "beef1234",
            "layout_hash": "0123456789ab",
            "elements": raw_elements,
            "screen": {
                "width": 2560,
                "height": 1440,
                "active_window": "Paint",
                "active_process": "mspaint",
                "in_menu_mode": False,
                "in_popup_menu": False,
                "active_window_on_current_desktop": True,
            },
            "image": {
                "format": "jpeg",
                "bytes": 4,
                "x": 0,
                "y": 0,
                "width": 1280,
                "height": 720,
                "orig_width": 2560,
                "orig_height": 1440,
                "scale_x": 2.0,
                "scale_y": 2.0,
                "frame_hash": "fedcba9876543210",
                "data_b64": b64,
            },
        }
        legacy_chars = len(json.dumps({k: v for k, v in agent_resp.items() if k != "image"}, ensure_ascii=False))

        cli = self.mcp._get_cli_module()
        sent = []
        self.mcp.configure_runtime(profile="core", elements_format="json")
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), agent_resp)[1]):
            ok, blocks = self.mcp.dispatch_tool("win_gui_shot", {"active_window": True, "annotate": True})
            ok_custom, _ = self.mcp.dispatch_tool("win_gui_shot", {"annotate": True, "annotate_max": 25})
        self.assertTrue(ok and ok_custom)
        self.assertEqual(sent[0]["annotate_max"], 40)
        self.assertEqual(sent[1]["annotate_max"], 25)

        raw_text = blocks[0]["text"]
        # Compact JSON separators (no spaced key-value punctuation)
        self.assertNotIn('": ', raw_text)
        self.assertNotIn('", "', raw_text)
        # Significant payload reduction (>= 60% chars saved vs legacy spaced 60-element JSON)
        reduction = 1.0 - (len(raw_text) / float(legacy_chars))
        self.assertGreaterEqual(reduction, 0.60, f"Expected >=60% SoM JSON reduction, got {reduction:.1%}")

        meta = json.loads(raw_text)
        self.assertEqual(len(meta["elements"]), 40)
        # All 35 interactive buttons prioritized ahead of decorative Text nodes
        btn_count = sum(1 for e in meta["elements"] if e["role"] == "Button")
        self.assertEqual(btn_count, 35)
        for el in meta["elements"]:
            self.assertNotIn("center", el)
            if el["index"] == 30:
                self.assertIs(el["enabled"], False)
            else:
                self.assertNotIn("enabled", el)
            if el["index"] % 2 == 0:
                self.assertNotIn("id", el)
            else:
                self.assertEqual(el["id"], f"btn_{el['index']}")
            self.assertNotIn("value", el)
            self.assertNotIn("access_key", el)
            if el["index"] == 26:
                self.assertEqual(el["accelerator_key"], "Ctrl+S")
            else:
                self.assertNotIn("accelerator_key", el)
        # Preserve shot_meta & active_window/active_process while trimming noisy defaults
        self.assertEqual(meta["shot_rect"], [0, 0, 2560, 1440])
        self.assertEqual(meta["shot_size"], [1280, 720])
        self.assertEqual(meta["annotation_id"], "beef1234")
        self.assertNotIn("locked", meta)
        self.assertEqual(meta["screen"]["active_process"], "mspaint")
        self.assertNotIn("in_menu_mode", meta["screen"])
        self.assertNotIn("in_popup_menu", meta["screen"])
        self.assertNotIn("active_window_on_current_desktop", meta["screen"])

        # Full profile keeps default annotate_max=60; invalid annotate_max fails closed
        self.mcp.configure_runtime(profile="full")
        sent_full = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent_full.append(dict(p)), {"ok": True})[1]):
            ok_f, _ = self.mcp.dispatch_tool("win_gui_shot", {"annotate": True})
        self.assertTrue(ok_f)
        self.assertEqual(sent_full[0]["annotate_max"], 60)
        for bad_am in (0, -5, 301, True, "40"):
            with self.subTest(bad_annotate_max=bad_am):
                ok_b, b_b = self.mcp.dispatch_tool("win_gui_shot", {"annotate": True, "annotate_max": bad_am})
                self.assertFalse(ok_b)
                self.assertEqual(json.loads(b_b[0]["text"])["error_code"], "invalid_argument")

    def test_v340_batch_drag_fail_closed_in_screen_and_shot_and_core_legend(self):
        self.mcp.configure_runtime(profile="full")
        full_by_name = {t["name"]: t for t in self.mcp.get_active_tools()}
        batch_desc = full_by_name["win_gui_batch"]["description"]
        for tok in ("drag:{x1,y1,x2,y2}", "scroll:{x,y,delta}", "key:{combo}"):
            self.assertIn(tok, batch_desc)

        cli = self.mcp._get_cli_module()
        # Populate shot cache so coord_space="shot" reaches drag validation too
        b64 = base64.b64encode(b"\xff\xd8\xff\xd9").decode("ascii")
        with mock.patch.object(cli, "send_request", return_value={
            "ok": True,
            "action": "shot",
            "layout_hash": "hash_drag",
            "image": {"format": "jpeg", "bytes": 4, "x": 0, "y": 0, "width": 1000, "height": 500, "orig_width": 2000, "orig_height": 1000, "scale_x": 2.0, "scale_y": 2.0, "data_b64": b64},
        }):
            self.assertTrue(self.mcp.dispatch_tool("win_gui_shot", {})[0])

        bad_drag_steps = [
            {"action": "drag"},
            {"action": "drag", "from_x": 10, "from_y": 20, "to_x": 100, "to_y": 200},
            {"action": "drag", "x1": 10, "y1": 20, "x2": 100},
            {"action": "drag", "x1": None, "y1": 20, "x2": 100, "y2": 200},
            {"action": "drag", "x1": True, "y1": 20, "x2": 100, "y2": 200},
            {"action": "drag", "x1": "10", "y1": 20, "x2": 100, "y2": 200},
            {"action": "drag", "x1": 10.5, "y1": 20, "x2": 100, "y2": 200},
        ]
        with mock.patch.object(cli, "send_request", side_effect=AssertionError("invalid drag must fail closed")):
            for cs in ("screen", "shot"):
                for st in bad_drag_steps:
                    with self.subTest(coord_space=cs, step=st):
                        ok, blocks = self.mcp.dispatch_tool("win_gui_batch", {"coord_space": cs, "steps": [st]})
                        self.assertFalse(ok)
                        self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "invalid_argument")

        # Valid integer drag passes cleanly in both screen and shot modes
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
            ok_scr, _ = self.mcp.dispatch_tool("win_gui_batch", {"coord_space": "screen", "steps": [{"action": "drag", "x1": 10, "y1": 20, "x2": 300, "y2": 400}]})
            ok_sh, _ = self.mcp.dispatch_tool("win_gui_batch", {"coord_space": "shot", "steps": [{"action": "drag", "x1": 10, "y1": 20, "x2": 300, "y2": 400}]})
        self.assertTrue(ok_scr and ok_sh)
        self.assertEqual((sent[0]["steps"][0]["x1"], sent[0]["steps"][0]["y2"]), (10, 400))
        self.assertEqual((sent[1]["steps"][0]["x1"], sent[1]["steps"][0]["y2"]), (20, 800))

    def test_v340_action_response_diet_and_non_editable_type_warning(self):
        cli = self.mcp._get_cli_module()
        # Non-editable controls emit compact warning; editable controls do not
        for role in ("Button", "MenuItem", "TabItem"):
            with self.subTest(non_editable=role):
                resp = {
                    "ok": True,
                    "action": "type",
                    "locked": False,
                    "matched": {"index": 28, "role": role, "name": "One", "id": "", "enabled": True, "rect": [10, 20, 40, 30], "center": [30, 35]},
                    "screen": {
                        "active_window": "Калькулятор",
                        "active_process": "CalculatorApp",
                        "in_menu_mode": False,
                        "in_popup_menu": False,
                        "active_window_on_current_desktop": True,
                    },
                }
                with mock.patch.object(cli, "send_request", return_value=resp):
                    ok, blocks = self.mcp.dispatch_tool("win_gui_type", {"text": "17", "uia_index": 28})
                self.assertTrue(ok)
                meta = json.loads(blocks[0]["text"])
                self.assertEqual(meta["warning"], f"uia_index matched non-editable role={role}")
                self.assertNotIn("locked", meta)
                self.assertNotIn("center", meta["matched"])
                self.assertNotIn("enabled", meta["matched"])
                self.assertNotIn("id", meta["matched"])
                self.assertEqual(meta["screen"]["active_window"], "Калькулятор")
                self.assertNotIn("in_menu_mode", meta["screen"])
                self.assertNotIn("in_popup_menu", meta["screen"])
                self.assertNotIn("active_window_on_current_desktop", meta["screen"])

        for role in ("Edit", "Document", "ComboBox", "Spinner"):
            with self.subTest(editable=role):
                resp = {
                    "ok": True,
                    "action": "type",
                    "matched": {"index": 5, "role": role, "name": "Input", "rect": [0, 0, 200, 30]},
                }
                with mock.patch.object(cli, "send_request", return_value=resp):
                    ok, blocks = self.mcp.dispatch_tool("win_gui_type", {"text": "hello", "uia_index": 5})
                self.assertTrue(ok)
                self.assertNotIn("warning", json.loads(blocks[0]["text"]))

        # Non-default booleans (locked=True, in_menu_mode=True, active_window_on_current_desktop=False) & ping/status locked are preserved
        non_default_resp = {
            "ok": True,
            "action": "click",
            "locked": True,
            "screen": {
                "active_window": "Menu",
                "active_process": "explorer",
                "in_menu_mode": True,
                "in_popup_menu": True,
                "active_window_on_current_desktop": False,
            },
        }
        with mock.patch.object(cli, "send_request", return_value=non_default_resp):
            _, blocks_nd = self.mcp.dispatch_tool("win_gui_click", {"x": 10, "y": 20})
        nd = json.loads(blocks_nd[0]["text"])
        self.assertIs(nd["locked"], True)
        self.assertIs(nd["screen"]["in_menu_mode"], True)
        self.assertIs(nd["screen"]["in_popup_menu"], True)
        self.assertIs(nd["screen"]["active_window_on_current_desktop"], False)

        with mock.patch.object(cli, "send_request", return_value={"ok": True, "action": "ping", "locked": False}):
            _, blocks_p = self.mcp.dispatch_tool("win_gui_ping", {})
        self.assertIs(json.loads(blocks_p[0]["text"])["locked"], False)

    def test_v340_uia_index_minimum_1_and_window_not_found_open_windows(self):
        # Schema minimum: 1 on all MCP tools that expose uia_index
        uia_index_tools = []
        for t in self.mcp.TOOLS:
            props = t["inputSchema"].get("properties", {})
            if "uia_index" in props:
                uia_index_tools.append(t["name"])
                self.assertEqual(props["uia_index"]["minimum"], 1, f"{t['name']}.uia_index must have minimum=1")
        self.assertEqual(set(uia_index_tools), {"win_gui_click", "win_gui_type"})

        cli = self.mcp._get_cli_module()
        with mock.patch.object(cli, "send_request", side_effect=AssertionError("uia_index < 1 must fail closed")):
            for tool_name, bad_args in (
                ("win_gui_click", {"uia_index": 0}),
                ("win_gui_click", {"uia_index": 0, "x": 100, "y": 100}),
                ("win_gui_click", {"uia_index": -1}),
                ("win_gui_type", {"text": "hi", "uia_index": 0}),
                ("win_gui_type", {"text": "hi", "uia_index": -2}),
            ):
                with self.subTest(tool=tool_name, args=bad_args):
                    ok, blocks = self.mcp.dispatch_tool(tool_name, bad_args)
                    self.assertFalse(ok)
                    self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "invalid_argument")

        # Localized window_not_found preserves open_windows list & retryable hint
        wnf_resp = {
            "ok": False,
            "action": "focus",
            "error_code": "window_not_found",
            "error": "Window not found",
            "open_windows": ["Калькулятор", "Безымянный - Блокнот"],
        }
        with mock.patch.object(cli, "send_request", return_value=wnf_resp):
            ok_f, blocks_f = self.mcp.dispatch_tool("win_gui_focus", {"query": "Calculator"})
        self.assertFalse(ok_f)
        meta_f = json.loads(blocks_f[0]["text"])
        self.assertEqual(meta_f["error_code"], "window_not_found")
        self.assertEqual(meta_f["open_windows"], ["Калькулятор", "Безымянный - Блокнот"])
        self.assertIn("open_windows", meta_f["hint"])
        self.assertIs(meta_f["retryable"], True)

    def test_v340_batch_click_uia_with_uia_index_normalizes_to_click(self):
        cli = self.mcp._get_cli_module()
        orig_steps = [
            {"action": "click_uia", "uia_index": 28, "annotation_id": "a1b2c3d4"},
            {"action": "click_uia", "query": "   ", "uia_index": 7},
            {"action": "click_uia", "query": "Save", "uia_index": 9},
            {"action": "click_uia", "query": "OK"},
        ]
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
            ok, _ = self.mcp.dispatch_tool("win_gui_batch", {"steps": orig_steps})
        self.assertTrue(ok)
        # Caller steps must not be mutated
        self.assertEqual(orig_steps[0]["action"], "click_uia")
        self.assertEqual(sent[0]["steps"], [
            {"action": "click", "uia_index": 28, "annotation_id": "a1b2c3d4"},
            {"action": "click", "uia_index": 7},
            {"action": "click_uia", "query": "Save", "uia_index": 9},
            {"action": "click_uia", "query": "OK"},
        ])

        # CLI normalize_batch_steps matches the same rule
        self.assertEqual(cli.normalize_batch_steps(orig_steps), sent[0]["steps"])

        # Policy guardrail: --disable-tools win_gui_click still blocks click_uia+uia_index fail-closed
        self.mcp.configure_runtime(read_only=False, disable_tools="win_gui_click")
        with mock.patch.object(cli, "send_request", side_effect=AssertionError("blocked step must not send")):
            ok_dis, b_dis = self.mcp.dispatch_tool("win_gui_batch", {"steps": [{"action": "click_uia", "uia_index": 28}]})
        self.assertFalse(ok_dis)
        self.assertEqual(json.loads(b_dis[0]["text"])["error_code"], "tool_disabled")

    def test_v4_want_shot_inherits_active_window_crop_and_respects_explicit_false(self):
        cli = self.mcp._get_cli_module()
        b64 = base64.b64encode(b"\xff\xd8\xff\xd9").decode("ascii")
        shot_img = {
            "format": "jpeg",
            "bytes": 4,
            "x": 100,
            "y": 80,
            "width": 640,
            "height": 480,
            "orig_width": 640,
            "orig_height": 480,
            "scale_x": 1.0,
            "scale_y": 1.0,
            "data_b64": b64,
        }
        sent = []

        def fake_send(_cfg, payload, **kw):
            sent.append(dict(payload))
            resp = {"ok": True, "action": payload["action"], "layout_hash": "a1b2c3d4e5f6"}
            if payload["action"] == "shot" or payload.get("want_shot"):
                resp["image"] = dict(shot_img)
            return resp

        with mock.patch.object(cli, "send_request", side_effect=fake_send):
            # 1. Active-window shot caches active_window=True
            ok_s, _ = self.mcp.dispatch_tool("win_gui_shot", {"active_window": True})
            self.assertTrue(ok_s)
            self.assertIs(sent[-1].get("active_window"), True)

            # 2. Subsequent actions with want_shot=True inherit shot_active_window=True
            for tool_name, args in (
                ("win_gui_click", {"x": 120, "y": 100, "want_shot": True}),
                ("win_gui_type", {"text": "hi", "want_shot": True}),
                ("win_gui_key", {"combo": "Enter", "want_shot": True}),
                ("win_gui_focus", {"query": "Calc", "want_shot": True}),
                ("win_gui_drag", {"x1": 110, "y1": 100, "x2": 200, "y2": 150, "want_shot": True}),
                ("win_gui_scroll", {"x": 120, "y": 100, "delta": -120, "want_shot": True}),
                ("win_gui_wait_for", {"active_window": "Calc", "want_shot": True}),
                ("win_gui_batch", {"steps": [{"action": "sleep", "ms": 10}], "want_shot": True}),
            ):
                with self.subTest(inherit_tool=tool_name):
                    ok_a, _ = self.mcp.dispatch_tool(tool_name, args)
                    self.assertTrue(ok_a)
                    self.assertIs(sent[-1].get("shot_active_window"), True)
                    if tool_name == "win_gui_wait_for":
                        self.assertEqual(sent[-1]["active_window"], "Calc")

            # 3. win_gui_click_uia also inherits shot_active_window=True when want_shot=True
            cuia_calls = []
            with mock.patch.object(
                cli,
                "execute_click_uia",
                side_effect=lambda _c, **kw: (cuia_calls.append(dict(kw)), {"ok": True, "action": "click_uia", "image": dict(shot_img)})[1],
            ):
                ok_cu, _ = self.mcp.dispatch_tool("win_gui_click_uia", {"query": "OK", "want_shot": True})
                self.assertTrue(ok_cu)
                self.assertIs(cuia_calls[-1]["shot_active_window"], True)

                # Explicit shot_active_window=False overrides inheritance on click_uia and resets cached mode
                ok_cu2, _ = self.mcp.dispatch_tool("win_gui_click_uia", {"query": "OK", "want_shot": True, "shot_active_window": False})
                self.assertTrue(ok_cu2)
                self.assertIs(cuia_calls[-1]["shot_active_window"], False)

            # 4. After explicit shot_active_window=False returned a full-screen shot, next want_shot stays full-screen
            ok_c2, _ = self.mcp.dispatch_tool("win_gui_click", {"x": 120, "y": 100, "want_shot": True})
            self.assertTrue(ok_c2)
            self.assertNotIn("shot_active_window", sent[-1])

            # 5. Re-enable active_window via win_gui_shot, then override via explicit shot_active_window=False on click
            self.mcp.dispatch_tool("win_gui_shot", {"active_window": True})
            ok_ov, _ = self.mcp.dispatch_tool("win_gui_click", {"x": 120, "y": 100, "want_shot": True, "shot_active_window": False})
            self.assertTrue(ok_ov)
            self.assertNotIn("shot_active_window", sent[-1])

            # 6. Full-screen win_gui_shot(), PrintWindow shot, and region shot reset active_window inheritance
            for reset_args in (
                {},
                {"window": "Calc", "active_window": True},
                {"region": [0, 0, 200, 200], "active_window": True},
            ):
                with self.subTest(reset_args=reset_args):
                    self.mcp.dispatch_tool("win_gui_shot", {"active_window": True})
                    self.mcp.dispatch_tool("win_gui_shot", reset_args)
                    self.mcp.dispatch_tool("win_gui_click", {"x": 50, "y": 50, "want_shot": True})
                    self.assertNotIn("shot_active_window", sent[-1])

            # 7. Batch inner step with want_shot=True inherits active_window unless explicitly overridden
            self.mcp.dispatch_tool("win_gui_shot", {"active_window": True})
            ok_b, _ = self.mcp.dispatch_tool(
                "win_gui_batch",
                {"steps": [{"action": "click", "x": 10, "y": 10, "want_shot": True}]},
            )
            self.assertTrue(ok_b)
            self.assertIs(sent[-1]["steps"][0].get("shot_active_window"), True)

    def test_v4_want_shot_active_window_inheritance_isolated_per_target(self):
        cli = self.mcp._get_cli_module()
        b64 = base64.b64encode(b"\xff\xd8\xff\xd9").decode("ascii")
        shot_img = {
            "format": "jpeg",
            "bytes": 4,
            "x": 0,
            "y": 0,
            "width": 640,
            "height": 480,
            "orig_width": 640,
            "orig_height": 480,
            "scale_x": 1.0,
            "scale_y": 1.0,
            "data_b64": b64,
        }
        with tempfile.TemporaryDirectory() as td:
            tf = Path(td) / "targets.json"
            tf.write_text(
                json.dumps({
                    "default": "box_a",
                    "targets": {
                        "box_a": {"local": True, "gui_port": 18851},
                        "box_b": {"local": True, "gui_port": 18852},
                    },
                }),
                encoding="utf-8",
            )
            self.mcp.configure_runtime(profile="full", targets=str(tf), read_only=False, disable_tools=set())
            sent = []

            def fake_send(_cfg, payload, **kw):
                sent.append((_cfg["gui_port"], dict(payload)))
                resp = {"ok": True, "action": payload["action"], "layout_hash": "a1b2c3d4e5f6"}
                if payload["action"] == "shot" or payload.get("want_shot"):
                    resp["image"] = dict(shot_img)
                return resp

            with mock.patch.object(cli, "send_request", side_effect=fake_send):
                self.mcp.dispatch_tool("win_gui_shot", {"target": "box_a", "active_window": True})
                self.mcp.dispatch_tool("win_gui_click", {"target": "box_a", "x": 10, "y": 10, "want_shot": True})
                self.mcp.dispatch_tool("win_gui_click", {"target": "box_b", "x": 10, "y": 10, "want_shot": True})

            self.assertEqual(sent[1][0], 18851)
            self.assertIs(sent[1][1].get("shot_active_window"), True)
            self.assertEqual(sent[2][0], 18852)
            self.assertNotIn("shot_active_window", sent[2][1])

    def test_v4_mcp_schema_char_budgets_preserved(self):
        budgets = (
            ("default", False, 7, 5400),
            ("default", True, 8, 6000),
            ("full", False, 14, 18500),
            ("full", True, 15, 19000),
            ("core", False, 7, 5400),
            ("realtime", False, 7, 5500),
            ("frontier", False, 7, 5400),
            ("local-sgr", False, 7, 5400),
        )
        for prof, allow_launch, exp_count, max_chars in budgets:
            with self.subTest(profile=prof, allow_launch=allow_launch):
                self.mcp.configure_runtime(
                    profile=prof, allow_launch=allow_launch, recipes=False, targets="",
                    read_only=False, disable_tools=set(), human=None,
                )
                active = self.mcp.get_active_tools()
                self.assertEqual(len(active), exp_count)
                chars = len(json.dumps(active, separators=(",", ":"))) + len(self.mcp.get_server_instructions())
                self.assertLessEqual(chars, max_chars, f"{prof} (launch={allow_launch}) budget exceeded: {chars} > {max_chars}")

    def test_human_param_schema_defaults_overrides_validation_and_timeouts(self):
        expected_human_tools = {
            "win_gui_click",
            "win_gui_click_uia",
            "win_gui_drag",
            "win_gui_scroll",
            "win_gui_type",
            "win_gui_key",
            "win_gui_batch",
        }
        # By default (human=None / "off"), 'human' is opt-in and omitted from default schemas across all profiles
        for prof in ("full", "core", "realtime"):
            self.mcp.configure_runtime(profile=prof, human=None)
            for t in self.mcp.get_active_tools():
                self.assertNotIn("human", t["inputSchema"].get("properties", {}), f"{prof}/{t['name']} should omit opt-in human by default")

        # When --human subtle|natural|casual (or WIN_SSH_GUI_HUMAN) is enabled, 'human' is injected on all 7 input tools
        self.mcp.configure_runtime(profile="full", human="natural")
        actual_human_tools = set()
        for t in self.mcp.get_active_tools():
            props = t["inputSchema"].get("properties", {})
            if "human" in props:
                actual_human_tools.add(t["name"])
                self.assertEqual(props["human"]["type"], "string")
                self.assertEqual(props["human"]["enum"], ["off", "subtle", "natural", "casual"])
                self.assertTrue(props["human"].get("description"))
        self.assertEqual(actual_human_tools, expected_human_tools)
        self.mcp.configure_runtime(profile="full", human=None)

        # CLI flag parsing on MCP server
        ns = self.mcp.build_arg_parser().parse_args(["--local", "--human", "natural"])
        self.assertEqual(ns.human, "natural")

        cli = self.mcp._get_cli_module()
        # Per-call override forwards 'human' and scales timeouts on all 7 input tools
        call_cases = [
            ("win_gui_click", {"x": 100, "y": 200}),
            ("win_gui_click_uia", {"query": "Save"}),
            ("win_gui_drag", {"x1": 10, "y1": 20, "x2": 300, "y2": 400}),
            ("win_gui_scroll", {"x": 50, "y": 60, "delta": -600}),
            ("win_gui_type", {"text": "Hello world! " * 20}),
            ("win_gui_key", {"combo": "Ctrl+S"}),
            ("win_gui_batch", {"steps": [{"action": "type", "text": "abc" * 50}]}),
        ]
        for tool_name, base_args in call_cases:
            with self.subTest(tool=tool_name):
                captured = []

                def fake_send(_cfg, payload, retry_autostart=True, timeout=20):
                    captured.append((dict(payload), timeout))
                    return {"ok": True, "action": payload["action"]}

                with mock.patch.object(cli, "send_request", side_effect=fake_send):
                    ok_off, _ = self.mcp.dispatch_tool(tool_name, dict(base_args))
                    args_h = dict(base_args)
                    args_h["human"] = "casual"
                    ok_h, _ = self.mcp.dispatch_tool(tool_name, args_h)
                self.assertTrue(ok_off and ok_h)
                self.assertNotIn("human", captured[0][0])
                self.assertEqual(captured[1][0]["human"], "casual")
                if tool_name in ("win_gui_type", "win_gui_batch"):
                    self.assertGreater(captured[1][1], captured[0][1])

        # Server default (--human via configure_runtime) + env WIN_SSH_GUI_HUMAN + per-call 'off' override
        with mock.patch.dict(os.environ, {"WIN_SSH_GUI_HUMAN": "subtle"}, clear=False):
            sent = []
            with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True})[1]):
                ok1, _ = self.mcp.dispatch_tool("win_gui_click", {"x": 10, "y": 20})
                ok2, _ = self.mcp.dispatch_tool("win_gui_click", {"x": 10, "y": 20, "human": "off"})
            self.assertTrue(ok1 and ok2)
            self.assertEqual(sent[0]["human"], "subtle")
            self.assertNotIn("human", sent[1])

            # Explicit configure_runtime(human="off") overrides WIN_SSH_GUI_HUMAN
            self.mcp.configure_runtime(profile="full", human="off")
            sent2 = []
            with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent2.append(dict(p)), {"ok": True})[1]):
                ok3, _ = self.mcp.dispatch_tool("win_gui_click", {"x": 10, "y": 20})
            self.assertTrue(ok3)
            self.assertNotIn("human", sent2[0])

            # Explicit configure_runtime(human="natural") sets default for all calls
            self.mcp.configure_runtime(profile="full", human="natural")
            sent3 = []
            with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent3.append(dict(p)), {"ok": True})[1]):
                ok4, _ = self.mcp.dispatch_tool("win_gui_key", {"combo": "Enter"})
            self.assertTrue(ok4)
            self.assertEqual(sent3[0]["human"], "natural")

        # Explicit --human ('off' or 'natural') cleanly overrides an invalid WIN_SSH_GUI_HUMAN env var
        with mock.patch.dict(os.environ, {"WIN_SSH_GUI_HUMAN": "turbo"}, clear=False):
            self.mcp.configure_runtime(profile="full", human="off")
            sent_o = []
            with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent_o.append(dict(p)), {"ok": True})[1]):
                ok_o, _ = self.mcp.dispatch_tool("win_gui_click", {"x": 10, "y": 20})
            self.assertTrue(ok_o)
            self.assertNotIn("human", sent_o[0])

            self.mcp.configure_runtime(profile="full", human="natural")
            sent_n = []
            with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent_n.append(dict(p)), {"ok": True})[1]):
                ok_n, _ = self.mcp.dispatch_tool("win_gui_click", {"x": 10, "y": 20})
            self.assertTrue(ok_n)
            self.assertEqual(sent_n[0]["human"], "natural")

            # Without explicit runtime override, invalid WIN_SSH_GUI_HUMAN fails closed
            self.mcp.configure_runtime(profile="full", human=None)
            ok_bad_env, blocks_bad_env = self.mcp.dispatch_tool("win_gui_click", {"x": 10, "y": 20})
            self.assertFalse(ok_bad_env)
            self.assertEqual(json.loads(blocks_bad_env[0]["text"])["error_code"], "invalid_argument")

        # Strict validation rejects bad human values on tool call, batch step, configure_runtime, and env
        with self.assertRaises(ValueError):
            self.mcp.configure_runtime(profile="full", human="turbo")
        self.mcp.configure_runtime(profile="full", human=None)
        for tool_name, bad_args in (
            ("win_gui_click", {"x": 1, "y": 2, "human": "turbo"}),
            ("win_gui_click", {"x": 1, "y": 2, "human": ""}),
            ("win_gui_click", {"x": 1, "y": 2, "human": True}),
            ("win_gui_type", {"text": "hi", "human": 123}),
            ("win_gui_batch", {"steps": [{"action": "click", "x": 1, "y": 2, "human": "bogus"}]}),
            ("win_gui_batch", {"steps": [{"action": "click", "x": 1, "y": 2, "human_seed": True}]}),
            ("win_gui_batch", {"steps": [{"action": "click", "x": 1, "y": 2, "human_seed": "42"}]}),
            ("win_gui_batch", {"steps": [{"action": "click", "x": 1, "y": 2, "human_seed": 3.14}]}),
        ):
            with self.subTest(bad_human=bad_args):
                ok_b, blocks = self.mcp.dispatch_tool(tool_name, bad_args)
                self.assertFalse(ok_b)
                self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "invalid_argument")

        # Strict int human_seed on batch step succeeds
        sent_bs = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent_bs.append(dict(p)), {"ok": True})[1]):
            ok_bs, _ = self.mcp.dispatch_tool("win_gui_batch", {"steps": [{"action": "click", "x": 1, "y": 2, "human": "subtle", "human_seed": 42}]})
        self.assertTrue(ok_bs)
        self.assertEqual(sent_bs[0]["steps"][0]["human_seed"], 42)

        # P2-2: win_gui_scroll with explicit delta=None and delta_x!=0 defaults delta to 0 (not -600)
        sent_sc = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent_sc.append(dict(p)), {"ok": True})[1]):
            ok_sc, _ = self.mcp.dispatch_tool("win_gui_scroll", {"x": 50, "y": 60, "delta": None, "delta_x": 240})
        self.assertTrue(ok_sc)
        self.assertEqual(sent_sc[0]["delta"], 0)
        self.assertEqual(sent_sc[0]["delta_x"], 240)

        # P1-4: --targets fleet configs allow per-target 'human' (inline and via config file) and reject invalid values
        with tempfile.TemporaryDirectory() as td:
            sub_cfg = Path(td) / "sub.json"
            sub_cfg.write_text(json.dumps({"local": True, "gui_port": 18822, "human": "casual"}), encoding="utf-8")
            tf = Path(td) / "targets.json"
            tf.write_text(json.dumps({
                "default": "alpha",
                "alpha": {"local": True, "gui_port": 18821, "human": "natural"},
                "beta": {"config": "sub.json"},
                "gamma": {"local": True, "gui_port": 18823},
            }), encoding="utf-8")
            self.mcp.configure_runtime(profile="full", targets=str(tf), human=None)
            sent_t = []
            with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent_t.append(dict(p)), {"ok": True})[1]):
                self.assertTrue(self.mcp.dispatch_tool("win_gui_click", {"x": 1, "y": 2, "target": "alpha"})[0])
                self.assertTrue(self.mcp.dispatch_tool("win_gui_click", {"x": 1, "y": 2, "target": "beta"})[0])
                self.assertTrue(self.mcp.dispatch_tool("win_gui_click", {"x": 1, "y": 2, "target": "gamma"})[0])
                self.assertTrue(self.mcp.dispatch_tool("win_gui_click", {"x": 1, "y": 2, "target": "alpha", "human": "off"})[0])
            self.assertEqual(sent_t[0]["human"], "natural")
            self.assertEqual(sent_t[1]["human"], "casual")
            self.assertNotIn("human", sent_t[2])
            self.assertNotIn("human", sent_t[3])

            for bad_h in ("turbo", "", True, 42):
                bad_tf = Path(td) / "bad_targets.json"
                bad_tf.write_text(json.dumps({"alpha": {"local": True, "gui_port": 18821, "human": bad_h}}), encoding="utf-8")
                with self.subTest(bad_target_human=bad_h):
                    with self.assertRaises(ValueError):
                        self.mcp.configure_runtime(targets=str(bad_tf))
            self.mcp.configure_runtime(targets="", human=None)

    def test_v4_concurrent_distinct_targets_overlap_in_wall_clock(self):
        tok_a = "a" * 48
        tok_b = "b" * 48
        timings = {}
        t_lock = threading.Lock()

        def make_slow_handler(label):
            def _h(req):
                t0 = time.monotonic()
                time.sleep(0.25)
                t1 = time.monotonic()
                with t_lock:
                    timings.setdefault(label, []).append((t0, t1))
                return {"ok": True, "action": req.get("action"), "machine": label}
            return _h

        with tempfile.TemporaryDirectory() as td:
            tok_a_p = Path(td) / "a.token"
            tok_b_p = Path(td) / "b.token"
            tok_a_p.write_text(tok_a + "\n", encoding="utf-8")
            tok_b_p.write_text(tok_b + "\n", encoding="utf-8")
            with MockLocalListener(tok_a, handler=make_slow_handler("alpha")) as srv_a:
                with MockLocalListener(tok_b, handler=make_slow_handler("beta")) as srv_b:
                    tf = Path(td) / "targets.json"
                    tf.write_text(json.dumps({
                        "default": "alpha",
                        "alpha": {"local": True, "gui_port": srv_a.port, "token_file": str(tok_a_p)},
                        "beta": {"local": True, "gui_port": srv_b.port, "token_file": str(tok_b_p)},
                    }), encoding="utf-8")
                    reqs = "\n".join([
                        json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": "win_gui_ping", "arguments": {"target": "alpha"}}}),
                        json.dumps({"jsonrpc": "2.0", "id": 2, "method": "tools/call", "params": {"name": "win_gui_ping", "arguments": {"target": "beta"}}}),
                    ]) + "\n"
                    t_start = time.monotonic()
                    p = subprocess.run(
                        [sys.executable, str(MCP_PATH), "--profile", "full", "--targets", str(tf)],
                        input=reqs,
                        capture_output=True,
                        text=True,
                        check=True,
                    )
                    elapsed = time.monotonic() - t_start

        lines = [json.loads(l) for l in p.stdout.strip().splitlines()]
        self.assertEqual(len(lines), 2)
        by_id = {obj["id"]: obj for obj in lines}
        self.assertEqual(by_id[1]["result"]["structuredContent"]["machine"], "alpha")
        self.assertEqual(by_id[2]["result"]["structuredContent"]["machine"], "beta")
        # Both handlers overlapped in wall-clock time (true parallel dispatch across targets)
        (a0, a1) = timings["alpha"][0]
        (b0, b1) = timings["beta"][0]
        self.assertLess(max(a0, b0), min(a1, b1), f"Distinct targets did not overlap: alpha={(a0, a1)} beta={(b0, b1)}")
        self.assertLess(elapsed, 1.5)

    def test_v4_same_target_calls_serialize_strictly_zero_overlap(self):
        tok_a = "c" * 48
        state_lock = threading.Lock()
        in_flight = [0]
        max_in_flight = [0]
        intervals = []

        def slow_handler(req):
            t0 = time.monotonic()
            with state_lock:
                in_flight[0] += 1
                if in_flight[0] > max_in_flight[0]:
                    max_in_flight[0] = in_flight[0]
            time.sleep(0.06)
            t1 = time.monotonic()
            with state_lock:
                in_flight[0] -= 1
                intervals.append((t0, t1))
            return {"ok": True, "action": req.get("action"), "machine": "alpha"}

        with tempfile.TemporaryDirectory() as td:
            tok_p = Path(td) / "a.token"
            tok_p.write_text(tok_a + "\n", encoding="utf-8")
            with MockLocalListener(tok_a, handler=slow_handler) as srv_a:
                tf = Path(td) / "targets.json"
                tf.write_text(json.dumps({
                    "default": "alpha",
                    "alpha": {"local": True, "gui_port": srv_a.port, "token_file": str(tok_p)},
                    "beta": {"local": True, "gui_port": srv_a.port, "token_file": str(tok_p)},
                }), encoding="utf-8")
                self.mcp.configure_runtime(targets=str(tf))

                results = []
                res_lock = threading.Lock()
                barrier = threading.Barrier(4)

                def worker():
                    barrier.wait()
                    ok, blocks = self.mcp.dispatch_tool("win_gui_ping", {"target": "alpha"})
                    with res_lock:
                        results.append((ok, json.loads(blocks[0]["text"])["machine"]))

                threads = [threading.Thread(target=worker) for _ in range(4)]
                for t in threads:
                    t.start()
                for t in threads:
                    t.join(timeout=10)

        self.assertEqual(len(results), 4)
        self.assertTrue(all(ok and m == "alpha" for ok, m in results))
        self.assertEqual(max_in_flight[0], 1, "Same-target calls must never overlap")
        intervals.sort()
        for i in range(len(intervals) - 1):
            self.assertLessEqual(intervals[i][1], intervals[i + 1][0] + 1e-6, f"Overlap detected: {intervals}")

    def test_v4_concurrent_reply_produces_atomic_non_interleaved_jsonrpc(self):
        class YieldingWriter:
            def __init__(self):
                self.chunks = []

            def write(self, s):
                mid = len(s) // 2
                self.chunks.append(s[:mid])
                time.sleep(0.0001)
                self.chunks.append(s[mid:])
                return len(s)

            def flush(self):
                pass

            def getvalue(self):
                return "".join(self.chunks)

        writer = YieldingWriter()
        num_threads = 12
        per_thread = 20
        barrier = threading.Barrier(num_threads)

        def spam(tid):
            barrier.wait()
            for seq in range(per_thread):
                self.mcp.reply({
                    "jsonrpc": "2.0",
                    "id": f"{tid}-{seq}",
                    "result": {"tid": tid, "seq": seq, "pad": "z" * 120},
                })

        with mock.patch.object(sys, "stdout", writer):
            threads = [threading.Thread(target=spam, args=(i,)) for i in range(num_threads)]
            for t in threads:
                t.start()
            for t in threads:
                t.join(timeout=15)

        raw_lines = writer.getvalue().splitlines()
        self.assertEqual(len(raw_lines), num_threads * per_thread)
        seen_ids = set()
        for line in raw_lines:
            obj = json.loads(line)
            self.assertEqual(obj["jsonrpc"], "2.0")
            seen_ids.add(obj["id"])
        self.assertEqual(len(seen_ids), num_threads * per_thread)

    def test_v4_server_max_workers_bounds(self):
        from win_ssh_gui.mcp import server as mcp_server
        self.mcp.configure_runtime(targets="")
        self.assertEqual(mcp_server._compute_max_workers(), 2)
        with tempfile.TemporaryDirectory() as td:
            for count, expected in ((1, 8), (2, 8), (5, 10), (12, 24), (20, 32)):
                tf = Path(td) / f"t{count}.json"
                tf.write_text(json.dumps({
                    f"box{i}": {"local": True, "gui_port": 18800 + i}
                    for i in range(count)
                }), encoding="utf-8")
                self.mcp.configure_runtime(targets=str(tf))
                self.assertEqual(mcp_server._compute_max_workers(), expected)

    def test_v4_uia_cache_hit_ttl_expiry_and_ping_invalidation(self):
        cli = self.mcp._get_cli_module()
        from win_ssh_gui.mcp import handlers as mcp_handlers, uia_cache as uia_cache_mod

        fake_now = [100.0]
        test_cache = uia_cache_mod.UiaSnapshotCache(max_entries=3, clock=lambda: fake_now[0])
        ping_state = {"ok": True, "action": "ping", "locked": False, "layout_hash": "lh_111", "active_hwnd": 1001}
        uia_calls = []
        ping_calls = []

        def fake_send(_cfg, payload, **kw):
            act = payload["action"]
            if act == "ping":
                ping_calls.append(dict(payload))
                return dict(ping_state)
            if act == "uia":
                uia_calls.append(dict(payload))
                return {
                    "ok": True,
                    "action": "uia",
                    "layout_hash": ping_state["layout_hash"],
                    "truncated": False,
                    "timed_out": False,
                    "uia_backend": "com_uia8",
                    "screen": {"active_hwnd": ping_state["active_hwnd"], "active_window": "Calc"},
                    "elements": [
                        {"index": 1, "role": "Button", "name": "One", "id": "num1", "enabled": True, "rect": [10, 20, 40, 30], "center": [30, 35]},
                    ],
                }
            return {"ok": True, "action": act}

        with mock.patch.object(mcp_handlers, "_UIA_CACHE", test_cache), \
             mock.patch.object(uia_cache_mod, "_UIA_CACHE", test_cache), \
             mock.patch.object(cli, "send_request", side_effect=fake_send):
            # 1. Default cache_ttl_ms=0 never pings and never serves cached=True
            ok1, b1 = self.mcp.dispatch_tool("win_gui_uia", {})
            ok2, b2 = self.mcp.dispatch_tool("win_gui_uia", {})
            self.assertTrue(ok1 and ok2)
            self.assertEqual(len(uia_calls), 2)
            self.assertEqual(len(ping_calls), 0)
            self.assertNotIn("cached", json.loads(b2[0]["text"]))

            # 2. Opt-in cache_ttl_ms=5000 hits cached entry via fast ping
            fake_now[0] += 0.25
            ok3, b3 = self.mcp.dispatch_tool("win_gui_uia", {"cache_ttl_ms": 5000})
            self.assertTrue(ok3)
            m3 = json.loads(b3[0]["text"])
            self.assertIs(m3["cached"], True)
            self.assertEqual(m3["cache_age_ms"], 250)
            self.assertEqual(len(uia_calls), 2)
            self.assertEqual(len(ping_calls), 1)
            # structuredContent preserved on cached win_gui_uia
            res3 = self.mcp.build_tool_call_result("win_gui_uia", ok3, b3)
            self.assertIs(res3["structuredContent"]["cached"], True)

            # 3. Different depth/max misses cache
            ok4, b4 = self.mcp.dispatch_tool("win_gui_uia", {"cache_ttl_ms": 5000, "depth": 4})
            self.assertTrue(ok4)
            self.assertNotIn("cached", json.loads(b4[0]["text"]))
            self.assertEqual(len(uia_calls), 3)

            # 4. TTL expiry misses cache without extra ping
            fake_now[0] += 6.0
            pings_before = len(ping_calls)
            ok5, b5 = self.mcp.dispatch_tool("win_gui_uia", {"cache_ttl_ms": 5000})
            self.assertTrue(ok5)
            self.assertNotIn("cached", json.loads(b5[0]["text"]))
            self.assertEqual(len(uia_calls), 4)
            self.assertEqual(len(ping_calls), pings_before)

            # 5. layout_hash mismatch invalidates cache and re-fetches live UIA
            ping_state["layout_hash"] = "lh_222"
            fake_now[0] += 0.1
            ok6, b6 = self.mcp.dispatch_tool("win_gui_uia", {"cache_ttl_ms": 5000})
            self.assertTrue(ok6)
            self.assertNotIn("cached", json.loads(b6[0]["text"]))
            self.assertEqual(len(uia_calls), 5)

            # 6. active_hwnd change (external Alt+Tab) invalidates cache
            ping_state["active_hwnd"] = 2002
            fake_now[0] += 0.1
            ok7, b7 = self.mcp.dispatch_tool("win_gui_uia", {"cache_ttl_ms": 5000})
            self.assertTrue(ok7)
            self.assertNotIn("cached", json.loads(b7[0]["text"]))
            self.assertEqual(len(uia_calls), 6)

            # 7. Locked desktop on ping never serves cached UIA
            ping_state["locked"] = True
            fake_now[0] += 0.1
            ok8, b8 = self.mcp.dispatch_tool("win_gui_uia", {"cache_ttl_ms": 5000})
            self.assertTrue(ok8)
            self.assertNotIn("cached", json.loads(b8[0]["text"]))
            self.assertEqual(len(uia_calls), 7)
            ping_state["locked"] = False

            # 8. Invalid cache_ttl_ms fails closed
            for bad_ttl in (-1, 60001, True, "5000"):
                with self.subTest(bad_ttl=bad_ttl):
                    ok_b, b_b = self.mcp.dispatch_tool("win_gui_uia", {"cache_ttl_ms": bad_ttl})
                    self.assertFalse(ok_b)
                    self.assertEqual(json.loads(b_b[0]["text"])["error_code"], "invalid_argument")

            # 9. Bounded LRU evicts oldest when exceeding max_entries=3
            test_cache.clear()
            for m in (10, 20, 30, 40):
                self.mcp.dispatch_tool("win_gui_uia", {"max": m})
            self.assertEqual(test_cache.size(), 3)

    def test_v4_uia_cache_mutation_invalidation_and_read_only_preservation(self):
        cli = self.mcp._get_cli_module()
        uia_calls = [0]

        def fake_send(_cfg, payload, **kw):
            act = payload["action"]
            if act == "ping":
                return {"ok": True, "action": "ping", "locked": False, "layout_hash": "lh_mut", "active_hwnd": 55}
            if act == "uia":
                uia_calls[0] += 1
                return {
                    "ok": True,
                    "action": "uia",
                    "layout_hash": "lh_mut",
                    "screen": {"active_hwnd": 55, "active_window": "App"},
                    "elements": [{"index": 1, "role": "Button", "name": "OK", "rect": [0, 0, 50, 20]}],
                }
            return {"ok": True, "action": act}

        with mock.patch.object(cli, "send_request", side_effect=fake_send), \
             mock.patch.object(cli, "execute_click_uia", return_value={"ok": True, "action": "click_uia"}):
            # Seed cache + verify hit
            self.assertTrue(self.mcp.dispatch_tool("win_gui_uia", {"cache_ttl_ms": 10000})[0])
            ok_hit, b_hit = self.mcp.dispatch_tool("win_gui_uia", {"cache_ttl_ms": 10000})
            self.assertTrue(ok_hit and json.loads(b_hit[0]["text"]).get("cached") is True)
            self.assertEqual(uia_calls[0], 1)

            # Read-only clipboard get / status / ping must NOT invalidate UIA cache
            self.mcp.dispatch_tool("win_gui_clipboard", {"mode": "get"})
            self.mcp.dispatch_tool("win_gui_status", {})
            self.mcp.dispatch_tool("win_gui_ping", {})
            ok_still, b_still = self.mcp.dispatch_tool("win_gui_uia", {"cache_ttl_ms": 10000})
            self.assertTrue(ok_still and json.loads(b_still[0]["text"]).get("cached") is True)
            self.assertEqual(uia_calls[0], 1)

            # Every mutating tool MUST invalidate UIA cache immediately
            mutating_calls = [
                ("win_gui_click", {"x": 10, "y": 20}),
                ("win_gui_click_uia", {"query": "OK"}),
                ("win_gui_type", {"text": "abc"}),
                ("win_gui_key", {"combo": "Enter"}),
                ("win_gui_drag", {"x1": 1, "y1": 2, "x2": 3, "y2": 4}),
                ("win_gui_scroll", {"x": 10, "y": 20, "delta": -120}),
                ("win_gui_batch", {"steps": [{"action": "sleep", "ms": 10}]}),
                ("win_gui_focus", {"query": "App"}),
                ("win_gui_clipboard", {"mode": "set", "text": "hello"}),
            ]
            for tool_name, args in mutating_calls:
                with self.subTest(mutator=tool_name):
                    before = uia_calls[0]
                    self.mcp.dispatch_tool(tool_name, args)
                    ok_after, b_after = self.mcp.dispatch_tool("win_gui_uia", {"cache_ttl_ms": 10000})
                    self.assertTrue(ok_after)
                    self.assertNotIn("cached", json.loads(b_after[0]["text"]), f"{tool_name} failed to invalidate UIA cache")
                    self.assertEqual(uia_calls[0], before + 1)

    def test_v4_uia_diff_only_seed_unchanged_and_exact_changes(self):
        cli = self.mcp._get_cli_module()
        snapshots = [
            # Snap 1 (seed)
            [
                {"index": 1, "role": "Button", "name": "Save", "id": "btnSave", "enabled": True, "rect": [10, 10, 80, 30], "center": [50, 25]},
                {"index": 2, "role": "Button", "name": "Cancel", "id": "btnCancel", "enabled": True, "rect": [100, 10, 80, 30], "center": [140, 25]},
                {"index": 3, "role": "Edit", "name": "Notes", "id": "txtNotes", "enabled": True, "value": "draft", "rect": [10, 50, 200, 30]},
                {"index": 4, "role": "Text", "name": "Ready", "id": "", "enabled": True, "rect": [10, 90, 120, 20]},
            ],
            # Snap 2 (identical)
            [
                {"index": 1, "role": "Button", "name": "Save", "id": "btnSave", "enabled": True, "rect": [10, 10, 80, 30]},
                {"index": 2, "role": "Button", "name": "Cancel", "id": "btnCancel", "enabled": True, "rect": [100, 10, 80, 30]},
                {"index": 3, "role": "Edit", "name": "Notes", "id": "txtNotes", "enabled": True, "value": "draft", "rect": [10, 50, 200, 30]},
                {"index": 4, "role": "Text", "name": "Ready", "id": "", "enabled": True, "rect": [10, 90, 120, 20]},
            ],
            # Snap 3 (Cancel removed, Confirm added, Save disabled, Notes value updated, Ready unchanged with shifted index)
            [
                {"index": 1, "role": "Button", "name": "Save", "id": "btnSave", "enabled": False, "rect": [10, 10, 80, 30]},
                {"index": 2, "role": "Edit", "name": "Notes", "id": "txtNotes", "enabled": True, "value": "final", "rect": [10, 50, 200, 30]},
                {"index": 3, "role": "Text", "name": "Ready", "id": "", "enabled": True, "rect": [10, 90, 120, 20]},
                {"index": 4, "role": "Button", "name": "Confirm", "id": "btnConfirm", "enabled": True, "rect": [100, 10, 80, 30]},
            ],
            # Snap 4 (post-click change: Ready stays, Confirm removed)
            [
                {"index": 1, "role": "Button", "name": "Save", "id": "btnSave", "enabled": False, "rect": [10, 10, 80, 30]},
                {"index": 2, "role": "Edit", "name": "Notes", "id": "txtNotes", "enabled": True, "value": "final", "rect": [10, 50, 200, 30]},
                {"index": 3, "role": "Text", "name": "Ready", "id": "", "enabled": True, "rect": [10, 90, 120, 20]},
            ],
        ]
        snap_idx = [0]

        def fake_send(_cfg, payload, **kw):
            if payload["action"] == "uia":
                els = snapshots[snap_idx[0]]
                snap_idx[0] += 1
                return {
                    "ok": True,
                    "action": "uia",
                    "truncated": False,
                    "timed_out": False,
                    "uia_backend": "com_uia8",
                    "layout_hash": "lh_diff",
                    "screen": {"active_hwnd": 77, "active_window": "Editor"},
                    "elements": els,
                }
            return {"ok": True, "action": payload["action"]}

        with mock.patch.object(cli, "send_request", side_effect=fake_send):
            # 1. No prior snapshot -> full snapshot with diff: False, seeds cache
            ok1, b1 = self.mcp.dispatch_tool("win_gui_uia", {"diff_only": True})
            self.assertTrue(ok1)
            m1 = json.loads(b1[0]["text"])
            self.assertIs(m1["diff"], False)
            self.assertEqual(len(m1["elements"]), 4)

            # 2. Unchanged snapshot -> diff: True, changed: False, 0 added/removed/updated, unchanged_count: 4
            ok2, b2 = self.mcp.dispatch_tool("win_gui_uia", {"diff_only": True})
            self.assertTrue(ok2)
            m2 = json.loads(b2[0]["text"])
            self.assertIs(m2["ok"], True)
            self.assertIs(m2["diff"], True)
            self.assertIs(m2["changed"], False)
            self.assertEqual(m2["added"], [])
            self.assertEqual(m2["removed"], [])
            self.assertEqual(m2["updated"], [])
            self.assertEqual(m2["unchanged_count"], 4)
            self.assertNotIn("elements", m2)

            # 3. Changed snapshot -> exact added/removed/updated/unchanged_count
            ok3, b3 = self.mcp.dispatch_tool("win_gui_uia", {"diff_only": True})
            self.assertTrue(ok3)
            m3 = json.loads(b3[0]["text"])
            self.assertIs(m3["diff"], True)
            self.assertIs(m3["changed"], True)
            self.assertEqual([e["name"] for e in m3["added"]], ["Confirm"])
            self.assertEqual([e["name"] for e in m3["removed"]], ["Cancel"])
            self.assertEqual(m3["unchanged_count"], 1)
            upd_by_id = {e["id"]: e for e in m3["updated"]}
            self.assertEqual(set(upd_by_id.keys()), {"btnSave", "txtNotes"})
            self.assertIs(upd_by_id["btnSave"]["enabled"], False)
            self.assertEqual(upd_by_id["btnSave"]["prev"], {"enabled": True})
            self.assertEqual(upd_by_id["txtNotes"]["value"], "final")
            self.assertEqual(upd_by_id["txtNotes"]["prev"], {"value": "draft"})

            # 4. After a click mutation, diff_only=True still computes fresh diff against Snap 3
            self.mcp.dispatch_tool("win_gui_click", {"x": 120, "y": 20})
            ok4, b4 = self.mcp.dispatch_tool("win_gui_uia", {"diff_only": True})
            self.assertTrue(ok4)
            m4 = json.loads(b4[0]["text"])
            self.assertIs(m4["diff"], True)
            self.assertIs(m4["changed"], True)
            self.assertEqual([e["name"] for e in m4["removed"]], ["Confirm"])
            self.assertEqual(m4["added"], [])
            self.assertEqual(m4["updated"], [])
            self.assertEqual(m4["unchanged_count"], 3)
            res4 = self.mcp.build_tool_call_result("win_gui_uia", ok4, b4)
            self.assertIs(res4["structuredContent"]["diff"], True)

    def test_v500_realtime_profile_tools_wait_zero_sticky_roi_and_diff_gating(self):
        expected_rt = {
            "win_gui_shot", "win_gui_focus", "win_gui_click",
            "win_gui_type", "win_gui_key", "win_gui_drag_scroll", "win_gui_status",
        }
        self.assertEqual(set(self.mcp.REALTIME_PROFILE_TOOLS), expected_rt)

        # Subprocess JSON-RPC check with --profile realtime (alias for default + --fast) --region --if-changed-from auto
        reqs = "\n".join([
            json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-11-25"}}),
            json.dumps({"jsonrpc": "2.0", "id": 2, "method": "tools/list"}),
        ]) + "\n"
        p = subprocess.run(
            [sys.executable, str(MCP_PATH), "--profile", "realtime", "--region", "100,120,800,600", "--if-changed-from", "auto"],
            input=reqs,
            capture_output=True,
            text=True,
            check=True,
        )
        lines = [json.loads(l) for l in p.stdout.strip().splitlines()]
        self.assertEqual(lines[0]["result"]["instructions"], self.mcp.SERVER_INSTRUCTIONS_FAST)
        rt_tools = lines[1]["result"]["tools"]
        self.assertEqual({t["name"] for t in rt_tools}, expected_rt)

        # In-process realtime/fast behavior: wait_ms=0 default, sticky ROI, diff_bbox=True, auto if_changed_from
        self.mcp.configure_runtime(profile="realtime", region="100,120,800,600", if_changed_from="auto")
        cli = self.mcp._get_cli_module()
        sent = []
        b64 = base64.b64encode(b"\xff\xd8\xff\xd9").decode("ascii")
        hashes = ["aaaaaaaaaaaaaaaa", "bbbbbbbbbbbbbbbb"]

        def fake_send(_cfg, payload, **kw):
            sent.append(dict(payload))
            if payload["action"] == "shot":
                fh = hashes[min(len(sent) - 1, len(hashes) - 1)]
                return {
                    "ok": True,
                    "action": "shot",
                    "frame_hash": fh,
                    "layout_hash": "lh_rt",
                    "image": {"format": "jpeg", "bytes": 4, "x": 100, "y": 120, "width": 800, "height": 600, "orig_width": 800, "orig_height": 600, "scale_x": 1.0, "scale_y": 1.0, "frame_hash": fh, "data_b64": b64},
                }
            return {"ok": True, "action": payload["action"], "layout_hash": "lh_rt"}

        with mock.patch.object(cli, "send_request", side_effect=fake_send):
            # Shot 1 uses startup --region, max_width=960, quality=60, diff_bbox=True, no if_changed_from yet
            ok1, _ = self.mcp.dispatch_tool("win_gui_shot", {})
            self.assertTrue(ok1)
            self.assertEqual(sent[0]["region"], [100, 120, 800, 600])
            self.assertEqual(sent[0]["max_width"], 960)
            self.assertEqual(sent[0]["quality"], 60)
            self.assertIs(sent[0]["diff_bbox"], True)
            self.assertNotIn("if_changed_from", sent[0])

            # Shot 2 automatically sends if_changed_from from Shot 1's frame_hash
            ok2, _ = self.mcp.dispatch_tool("win_gui_shot", {})
            self.assertTrue(ok2)
            self.assertEqual(sent[1]["if_changed_from"], "aaaaaaaaaaaaaaaa")

            # Explicit region updates sticky ROI in fast/realtime mode; fused want_shot inherits it via shot_region
            ok3, _ = self.mcp.dispatch_tool("win_gui_shot", {"region": [50, 60, 400, 300]})
            self.assertTrue(ok3)
            self.assertEqual(sent[2]["region"], [50, 60, 400, 300])

            ok4, _ = self.mcp.dispatch_tool("win_gui_click", {"x": 150, "y": 160, "want_shot": True})
            self.assertTrue(ok4)
            self.assertEqual(sent[3]["wait_ms"], 0)
            self.assertEqual(sent[3]["shot_region"], [50, 60, 400, 300])
            self.assertEqual(sent[3]["max_width"], 960)
            self.assertEqual(sent[3]["quality"], 60)
            self.assertIs(sent[3]["diff_bbox"], True)

            # type, key, and batch steps default wait_ms=0 in fast/realtime mode
            self.assertTrue(self.mcp.dispatch_tool("win_gui_type", {"text": "cat"})[0])
            self.assertEqual(sent[4]["wait_ms"], 0)
            self.assertTrue(self.mcp.dispatch_tool("win_gui_key", {"combo": "Enter"})[0])
            self.assertEqual(sent[5]["wait_ms"], 0)
            self.assertTrue(self.mcp.dispatch_tool("win_gui_batch", {
                "coord_space": "screen",
                "steps": [
                    {"action": "click", "x": 10, "y": 20},
                    {"action": "type", "text": "dog", "wait_ms": 50},
                ],
            })[0])
            self.assertEqual(sent[6]["steps"][0]["wait_ms"], 0)
            self.assertEqual(sent[6]["steps"][1]["wait_ms"], 50)

        # Invalid --region rejected cleanly
        with self.assertRaises(ValueError):
            self.mcp.configure_runtime(profile="realtime", region="10,20,0,100")

    def test_v500_gleb_and_gartic_params_and_validation(self):
        self.mcp.configure_runtime(profile="full")
        cli = self.mcp._get_cli_module()
        sent = []

        def fake_send(_cfg, payload, **kw):
            sent.append(dict(payload))
            return {"ok": True, "action": payload["action"], "matched": True}

        with mock.patch.object(cli, "send_request", side_effect=fake_send):
            # 1. shot: redact_passwords, diff_bbox, exclude_process
            ok, _ = self.mcp.dispatch_tool("win_gui_shot", {
                "window": "Gartic.io", "exclude_process": "Telegram", "redact_passwords": True, "diff_bbox": True,
            })
            self.assertTrue(ok)
            self.assertEqual(sent[-1]["exclude_process"], "Telegram")
            self.assertIs(sent[-1]["redact_passwords"], True)
            self.assertIs(sent[-1]["diff_bbox"], True)

            ok_bad_excl, b_excl = self.mcp.dispatch_tool("win_gui_shot", {"exclude_process": "Telegram"})
            self.assertFalse(ok_bad_excl)
            self.assertEqual(json.loads(b_excl[0]["text"])["error_code"], "invalid_argument")

            # 2. focus: exclude_process + process
            ok_f, _ = self.mcp.dispatch_tool("win_gui_focus", {"query": "Gartic.io", "process": "chrome", "exclude_process": "Telegram"})
            self.assertTrue(ok_f)
            self.assertEqual(sent[-1]["process"], "chrome")
            self.assertEqual(sent[-1]["exclude_process"], "Telegram")

            # 3. wait_for: stable_frames standalone & combined + validation
            ok_wf, _ = self.mcp.dispatch_tool("win_gui_wait_for", {"stable_frames": 3, "region": [0, 0, 500, 400]})
            self.assertTrue(ok_wf)
            self.assertEqual(sent[-1]["stable_frames"], 3)
            self.assertEqual(sent[-1]["region"], [0, 0, 500, 400])
            for bad_sf in (1, 21, True, "3"):
                ok_wfb, b_wfb = self.mcp.dispatch_tool("win_gui_wait_for", {"stable_frames": bad_sf})
                self.assertFalse(ok_wfb)
                self.assertEqual(json.loads(b_wfb[0]["text"])["error_code"], "invalid_argument")

            # 4. click_uia: pattern + strict_window_bounds + preserve_user_focus
            ok_cu, _ = self.mcp.dispatch_tool("win_gui_click_uia", {
                "query": "OK", "pattern": "toggle", "strict_window_bounds": False, "preserve_user_focus": True,
            })
            self.assertTrue(ok_cu)
            self.assertEqual(sent[-1]["pattern"], "toggle")
            self.assertIs(sent[-1]["strict_window_bounds"], False)
            self.assertIs(sent[-1]["preserve_user_focus"], True)
            ok_cub, b_cub = self.mcp.dispatch_tool("win_gui_click_uia", {"query": "OK", "pattern": "invalid"})
            self.assertFalse(ok_cub)
            self.assertEqual(json.loads(b_cub[0]["text"])["error_code"], "invalid_argument")

            # 5. batch: pace_ms, preserve_user_focus, strict_window_bounds, ensure_en_layout + validation
            ok_bt, _ = self.mcp.dispatch_tool("win_gui_batch", {
                "pace_ms": 150,
                "preserve_user_focus": True,
                "strict_window_bounds": True,
                "ensure_en_layout": False,
                "steps": [
                    {"action": "click_uia", "query": "Save", "pattern": "invoke"},
                    {"action": "wait_for", "stable_frames": 2},
                ],
            })
            self.assertTrue(ok_bt)
            self.assertEqual(sent[-1]["pace_ms"], 150)
            self.assertIs(sent[-1]["preserve_user_focus"], True)
            self.assertIs(sent[-1]["strict_window_bounds"], True)
            self.assertIs(sent[-1]["ensure_en_layout"], False)

            for bad_batch in (
                {"pace_ms": -1, "steps": [{"action": "sleep", "ms": 10}]},
                {"pace_ms": 5001, "steps": [{"action": "sleep", "ms": 10}]},
                {"pace_ms": True, "steps": [{"action": "sleep", "ms": 10}]},
                {"steps": [{"action": "click_uia", "query": "Save", "pattern": "nope"}]},
                {"steps": [{"action": "wait_for", "stable_frames": 1}]},
            ):
                ok_bb, b_bb = self.mcp.dispatch_tool("win_gui_batch", bad_batch)
                self.assertFalse(ok_bb)
                self.assertEqual(json.loads(b_bb[0]["text"])["error_code"], "invalid_argument")

    def test_v500_uia_list_deduplication_preserves_output_schema(self):
        # 1. Distinct table rows (different names / non-empty ids) are NEVER dropped (P1-7),
        #    exact-rect duplicates ARE dropped, and contiguous identical empty-id runs collapse with synthetic=True
        elems = [
            {"index": 1, "role": "Button", "name": "Refresh", "id": "btnRef", "enabled": True, "rect": [0, 0, 50, 20]},
            # Exact-rect duplicate pair (same role, name, id, value, rect) -> 1 dropped
            {"index": 2, "role": "ListItem", "name": "SameRect", "id": "sr1", "enabled": True, "rect": [0, 20, 100, 20]},
            {"index": 3, "role": "ListItem", "name": "SameRect", "id": "sr1", "enabled": True, "rect": [0, 20, 100, 20]},
            # Contiguous run of 5 identical empty-id ListItems at different rects -> keep first + synthetic(3) + last
            {"index": 4, "role": "ListItem", "name": "Spacer", "id": "", "enabled": True, "rect": [0, 40, 100, 20]},
            {"index": 5, "role": "ListItem", "name": "Spacer", "id": "", "enabled": True, "rect": [0, 60, 100, 20]},
            {"index": 6, "role": "ListItem", "name": "Spacer", "id": "", "enabled": True, "rect": [0, 80, 100, 20]},
            {"index": 7, "role": "ListItem", "name": "Spacer", "id": "", "enabled": True, "rect": [0, 100, 100, 20]},
            {"index": 8, "role": "ListItem", "name": "Spacer", "id": "", "enabled": True, "rect": [0, 120, 100, 20]},
        ]
        # 10 distinct table rows with different names must ALL be preserved intact
        for i in range(10):
            elems.append({"index": 9 + i, "role": "ListItem", "name": f"Row {i}", "id": "", "enabled": True, "rect": [0, 140 + i * 20, 100, 20]})
        elems.append({"index": 99, "role": "Button", "name": "Close", "id": "btnClose", "enabled": True, "rect": [0, 400, 50, 20]})

        ok, blocks = self.mcp.response_to_content({
            "ok": True,
            "action": "uia",
            "truncated": False,
            "timed_out": False,
            "uia_backend": "com_uia8",
            "elements": elems,
        })
        self.assertTrue(ok)
        res = self.mcp.build_tool_call_result("win_gui_uia", ok, blocks)
        sc = res["structuredContent"]
        self.assertIsInstance(sc["elements"], list)
        self.assertTrue(all(isinstance(item, dict) for item in sc["elements"]))
        # 1 Refresh + 1 SameRect + 3 (first+synthetic+last Spacer) + 10 distinct Row 0..9 + 1 Close = 16
        self.assertEqual(len(sc["elements"]), 16)
        self.assertEqual(sc["dedup_omitted"], 4)  # 1 exact-rect dup + 3 identical Spacers
        # All 10 distinct rows preserved
        row_names = [e.get("name") for e in sc["elements"] if str(e.get("name", "")).startswith("Row ")]
        self.assertEqual(row_names, [f"Row {i}" for i in range(10)])
        summaries = [e for e in sc["elements"] if e.get("synthetic") is True]
        self.assertEqual(len(summaries), 1)
        self.assertEqual(summaries[0]["omitted_count"], 3)
        self.assertEqual(summaries[0]["role"], "ListItem")
        # dedup_omitted reflected in OUTPUT_SCHEMA_UIA
        self.assertIn("dedup_omitted", self.mcp.OUTPUT_SCHEMA_UIA["properties"])

        # 2. Annotated shot elements are NOT deduplicated (preserves SoM badge indices)
        ok_s, blocks_s = self.mcp.response_to_content({
            "ok": True,
            "action": "shot",
            "annotated": True,
            "elements": elems,
        })
        self.assertTrue(ok_s)
        m_s = json.loads(blocks_s[0]["text"])
        self.assertEqual(len(m_s["elements"]), len(elems))
        self.assertNotIn("dedup_omitted", m_s)

    def test_v500_audit_fixes_p0_p1_p2_and_chrome_depth_defaults(self):
        # 1. P0-1 / P1-6 / P1-8 schema & error hints (no dead params on mouse/key tools)
        self.assertIn("pattern_failed", self.mcp.ERROR_HINTS)
        tools_by_name = {t["name"]: t for t in self.mcp.TOOLS}
        for tname in ("win_gui_click", "win_gui_click_uia", "win_gui_drag", "win_gui_scroll"):
            props = tools_by_name[tname]["inputSchema"]["properties"]
            self.assertIn("strict_window_bounds", props, f"{tname} missing strict_window_bounds")
            self.assertNotIn("ensure_en_layout", props, f"{tname} should not advertise dead ensure_en_layout")
        key_props = tools_by_name["win_gui_key"]["inputSchema"]["properties"]
        self.assertIn("ensure_en_layout", key_props)
        self.assertNotIn("strict_window_bounds", key_props)
        for tname in ("win_gui_type", "win_gui_batch"):
            props = tools_by_name[tname]["inputSchema"]["properties"]
            self.assertIn("strict_window_bounds", props, f"{tname} missing strict_window_bounds")
            self.assertIn("ensure_en_layout", props, f"{tname} missing ensure_en_layout")

        # 2. P2-1: _default_annotate_max returns 40 for both core and realtime, 60 for full
        self.mcp.configure_runtime(profile="realtime")
        self.assertEqual(self.mcp._default_annotate_max(), 40)
        self.mcp.configure_runtime(profile="core")
        self.assertEqual(self.mcp._default_annotate_max(), 40)
        self.mcp.configure_runtime(profile="full")
        self.assertEqual(self.mcp._default_annotate_max(), 60)

        # 3. P1-4: --if-changed-from auto skips injection when annotate=True, includes format/annotate in scope, and syncs on want_shot=True
        self.mcp.configure_runtime(profile="full", if_changed_from="auto")
        cli = self.mcp._get_cli_module()
        sent = []
        hash_seq = iter(["aaaa1111aaaa1111", "bbbb2222bbbb2222", "cccc3333cccc3333"])

        def fake_send(_cfg, payload, **kw):
            sent.append(dict(payload))
            h = next(hash_seq, "dddd4444dddd4444")
            return {
                "ok": True,
                "action": payload["action"],
                "frame_hash": h,
                "layout_hash": "0123456789ab",
                "image": {
                    "format": payload.get("format", "jpeg"),
                    "bytes": 16,
                    "x": 0, "y": 0, "width": 1280, "height": 720,
                    "orig_width": 1920, "orig_height": 1080,
                    "scale_x": 1.5, "scale_y": 1.5,
                    "frame_hash": h,
                    "data_b64": base64.b64encode(b"img").decode("ascii"),
                },
            }

        with mock.patch.object(cli, "send_request", side_effect=fake_send):
            # First shot caches aaaa1111...
            self.assertTrue(self.mcp.dispatch_tool("win_gui_shot", {})[0])
            self.assertNotIn("if_changed_from", sent[-1])
            # Annotated shot MUST NOT inject auto if_changed_from (otherwise elements/annotation_id omitted!)
            self.assertTrue(self.mcp.dispatch_tool("win_gui_shot", {"annotate": True})[0])
            self.assertNotIn("if_changed_from", sent[-1])
            # Fused click(want_shot=True) updates _LAST_FRAME_HASHES for jpeg/1280 scope to cccc3333...
            self.assertTrue(self.mcp.dispatch_tool("win_gui_click", {"x": 10, "y": 20, "want_shot": True})[0])
            # Next plain shot uses updated hash cccc3333... (NOT stale aaaa1111...)
            self.assertTrue(self.mcp.dispatch_tool("win_gui_shot", {})[0])
            self.assertEqual(sent[-1].get("if_changed_from"), "cccc3333cccc3333")
            # PNG shot has separate format scope -> no jpeg hash injected
            self.assertTrue(self.mcp.dispatch_tool("win_gui_shot", {"png": True})[0])
            self.assertNotIn("if_changed_from", sent[-1])

        # 4. P1-8: --region applies to batch shot & want_shot in full profile AND realtime defaults apply to batch want_shot + click_uia forwards shot_region/diff_bbox/redact_passwords
        self.mcp.configure_runtime(profile="full", region="100,200,500,400")
        sent_b = []

        def fake_send_b(_cfg, payload, **kw):
            sent_b.append(dict(payload))
            return {"ok": True, "action": payload["action"]}

        with mock.patch.object(cli, "send_request", side_effect=fake_send_b):
            ok_b, _ = self.mcp.dispatch_tool("win_gui_batch", {
                "steps": [
                    {"action": "shot"},
                    {"action": "click", "x": 150, "y": 250, "want_shot": True},
                ],
            })
            self.assertTrue(ok_b)
            self.assertEqual(sent_b[-1]["steps"][0]["region"], [100, 200, 500, 400])
            self.assertEqual(sent_b[-1]["steps"][1]["shot_region"], [100, 200, 500, 400])

            # click_uia forwards shot_region, diff_bbox, redact_passwords + Baseline-2 default depth=14 / max=120
            ok_cu, _ = self.mcp.dispatch_tool("win_gui_click_uia", {
                "query": "submitBtn", "want_shot": True, "diff_bbox": True, "redact_passwords": True,
            })
            self.assertTrue(ok_cu)
            self.assertEqual(sent_b[-1]["shot_region"], [100, 200, 500, 400])
            self.assertIs(sent_b[-1]["diff_bbox"], True)
            self.assertIs(sent_b[-1]["redact_passwords"], True)
            self.assertEqual(sent_b[-1]["depth"], 14)
            self.assertEqual(sent_b[-1]["max"], 120)

            # Baseline-2: win_gui_uia defaults to depth=14
            ok_u, _ = self.mcp.dispatch_tool("win_gui_uia", {})
            self.assertTrue(ok_u)
            self.assertEqual(sent_b[-1]["depth"], 14)

        # Realtime/fast batch want_shot inherits max_width=960, quality=60, diff_bbox=True, shot_region
        self.mcp.configure_runtime(profile="realtime", region="50,60,700,500")
        sent_rt = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent_rt.append(dict(p)) or {"ok": True, "action": p["action"]})):
            ok_rt, _ = self.mcp.dispatch_tool("win_gui_batch", {
                "coord_space": "screen",
                "steps": [
                    {"action": "click", "x": 100, "y": 100, "want_shot": True},
                    {"action": "wait_for", "frame_change": True, "want_shot": True},
                ],
            })
            self.assertTrue(ok_rt)
            st0, st1 = sent_rt[-1]["steps"]
            self.assertEqual(st0["max_width"], 960)
            self.assertEqual(st0["quality"], 60)
            self.assertIs(st0["diff_bbox"], True)
            self.assertEqual(st0["shot_region"], [50, 60, 700, 500])
            self.assertEqual(st1["shot_max_width"], 960)
            self.assertEqual(st1["quality"], 60)
            self.assertIs(st1["diff_bbox"], True)
            self.assertEqual(st1["shot_region"], [50, 60, 700, 500])

    def test_v500_swarm_audit_schema_ux_dead_params_and_opt_in_human(self):
        # No empty string in UIA_ROLE_ENUM
        self.assertNotIn("", self.mcp.UIA_ROLE_ENUM)
        tools_by_name = {t["name"]: t for t in self.mcp.TOOLS}
        self.assertEqual(tools_by_name["win_gui_shot"]["inputSchema"]["properties"]["annotate_max"]["maximum"], 300)
        self.assertEqual(tools_by_name["win_gui_uia"]["inputSchema"]["properties"]["depth"]["maximum"], 24)
        self.assertIn("diff", self.mcp.OUTPUT_SCHEMA_UIA["properties"])
        self.assertIn("cached", self.mcp.OUTPUT_SCHEMA_UIA["properties"])
        self.assertIn("reset", self.mcp.SERVER_INSTRUCTIONS_REALTIME.lower())

        # Clear VLM descriptions (no cryptic abbreviations)
        shot_p = tools_by_name["win_gui_shot"]["inputSchema"]["properties"]
        self.assertIn("-1=primary", shot_p["monitor"]["description"])
        self.assertIn("Exclude title", shot_p["exclude_title"]["description"])
        self.assertIn("Exclude proc", shot_p["exclude_process"]["description"])
        scroll_p = tools_by_name["win_gui_scroll"]["inputSchema"]["properties"]
        self.assertIn("+up/-down", scroll_p["delta"]["description"])
        self.assertIn("+right/-left", scroll_p["delta_x"]["description"])
        batch_p = tools_by_name["win_gui_batch"]["inputSchema"]["properties"]
        self.assertIn("Restore prior focus", batch_p["preserve_user_focus"]["description"])

        # WIN_SSH_GUI_HUMAN env enables opt-in human schema, explicit human="off" hides it again
        with mock.patch.dict(os.environ, {"WIN_SSH_GUI_HUMAN": "subtle"}, clear=False):
            self.mcp.configure_runtime(profile="realtime", human=None)
            rt_props = {t["name"]: t["inputSchema"]["properties"] for t in self.mcp.get_active_tools()}
            self.assertIn("human", rt_props["win_gui_click"])
            self.assertNotIn("human", rt_props["win_gui_shot"])
            self.mcp.configure_runtime(profile="realtime", human="off")
            rt_props_off = {t["name"]: t["inputSchema"]["properties"] for t in self.mcp.get_active_tools()}
            self.assertNotIn("human", rt_props_off["win_gui_click"])

    def test_v500_swarm_audit_p1_int_bounds_batch_xy_and_list_dedup(self):
        self.mcp.configure_runtime(profile="full")
        cli = self.mcp._get_cli_module()

        # P1-2: batch click (non-uia_index) and scroll require x,y in BOTH screen & shot coord_space; reject int overflows
        with mock.patch.object(cli, "send_request", side_effect=AssertionError("must fail closed")):
            for bad_tool, bad_args in (
                ("win_gui_batch", {"steps": [{"action": "click"}]}),
                ("win_gui_batch", {"steps": [{"action": "click", "x": 100}]}),
                ("win_gui_batch", {"steps": [{"action": "scroll", "delta": -120}]}),
                ("win_gui_batch", {"steps": [{"action": "click", "x": 1 << 40, "y": 10}]}),
                ("win_gui_batch", {"steps": [{"action": "click", "x": 10, "y": 10, "expect_pid": 1 << 32}]}),
                ("win_gui_click", {"x": 10, "y": 20, "expect_pid": 1 << 32}),
                ("win_gui_click", {"x": 10, "y": 20, "expect_hwnd": 1 << 63}),
                ("win_gui_shot", {"region": [0, 0, 1 << 32, 100]}),
            ):
                with self.subTest(tool=bad_tool, args=bad_args):
                    ok_b, blocks = self.mcp.dispatch_tool(bad_tool, bad_args)
                    self.assertFalse(ok_b)
                    self.assertEqual(json.loads(blocks[0]["text"])["error_code"], "invalid_argument")

        # 64-bit positive HWND fits int64 and succeeds
        sent = []
        big_hwnd = (1 << 33) + 42
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)) or {"ok": True, "action": p["action"]})):
            ok_h, _ = self.mcp.dispatch_tool("win_gui_focus", {"hwnd": big_hwnd})
            self.assertTrue(ok_h)
            self.assertEqual(sent[-1]["hwnd"], big_hwnd)

        # P1-3: _deduplicate_list_items compares value, enabled, and is_password
        items = [
            {"role": "ListItem", "name": "Row", "value": "A", "enabled": True, "rect": [0, 0, 100, 20]},
            {"role": "ListItem", "name": "Row", "value": "B", "enabled": True, "rect": [0, 20, 100, 20]},
            {"role": "ListItem", "name": "Row", "value": "C", "enabled": False, "rect": [0, 40, 100, 20]},
            {"role": "ListItem", "name": "Row", "value": "C", "enabled": False, "is_password": True, "rect": [0, 60, 100, 20]},
        ]
        deduped, omitted = self.mcp._deduplicate_list_items(items)
        self.assertEqual(omitted, 0)
        self.assertEqual(len(deduped), 4)

    def test_v500_swarm_audit_p1_uia_cache_mutation_seq_wait_for_and_diff_reset(self):
        self.mcp.configure_runtime(profile="full")
        self.mcp.clear_uia_cache()
        cli = self.mcp._get_cli_module()

        # 1. is_ping_consistent checks active_window title AND mutation_seq
        entry = {"layout_hash": "abc", "active_hwnd": 100, "active_window": "Tab A - Chrome", "mutation_seq": 5}
        self.assertTrue(self.mcp.UiaSnapshotCache.is_ping_consistent(
            entry, {"ok": True, "locked": False, "layout_hash": "abc", "active_hwnd": 100, "active_window": "Tab A - Chrome", "mutation_seq": 5},
        ))
        self.assertFalse(self.mcp.UiaSnapshotCache.is_ping_consistent(
            entry, {"ok": True, "locked": False, "layout_hash": "abc", "active_hwnd": 100, "active_window": "Tab B - Chrome", "mutation_seq": 5},
        ))
        self.assertFalse(self.mcp.UiaSnapshotCache.is_ping_consistent(
            entry, {"ok": True, "locked": False, "layout_hash": "abc", "active_hwnd": 100, "active_window": "Tab A - Chrome", "mutation_seq": 6},
        ))

        # 2. Successful win_gui_wait_for invalidates UIA TTL cache
        calls = []

        def fake_send(_c, p, **kw):
            calls.append(p["action"])
            if p["action"] == "uia":
                return {
                    "ok": True, "action": "uia", "layout_hash": "lh1", "mutation_seq": 1,
                    "screen": {"active_hwnd": 100, "active_window": "App"},
                    "elements": [{"role": "Button", "name": "OK", "rect": [10, 10, 50, 20]}],
                }
            if p["action"] == "ping":
                return {"ok": True, "locked": False, "layout_hash": "lh1", "active_hwnd": 100, "active_window": "App", "mutation_seq": 1}
            return {"ok": True, "action": p["action"], "matched": True}

        with mock.patch.object(cli, "send_request", side_effect=fake_send):
            ok1, _ = self.mcp.dispatch_tool("win_gui_uia", {"cache_ttl_ms": 5000})
            ok2, b2 = self.mcp.dispatch_tool("win_gui_uia", {"cache_ttl_ms": 5000})
            self.assertTrue(ok1 and ok2 and json.loads(b2[0]["text"]).get("cached") is True)
            # wait_for invalidates cache -> next uia fetches fresh (no ping, calls uia directly)
            ok_w, _ = self.mcp.dispatch_tool("win_gui_wait_for", {"window_title": "App"})
            self.assertTrue(ok_w)
            ok3, b3 = self.mcp.dispatch_tool("win_gui_uia", {"cache_ttl_ms": 5000})
            self.assertTrue(ok3 and json.loads(b3[0]["text"]).get("cached") is not True)

        # 3. diff_only resets baseline (diff: False) on active_hwnd, layout_hash, depth, or max change
        self.mcp.clear_uia_cache()
        uia_resps = iter([
            {"ok": True, "action": "uia", "layout_hash": "lh1", "screen": {"active_hwnd": 100}, "elements": [{"role": "Button", "name": "A", "rect": [0, 0, 10, 10]}]},
            {"ok": True, "action": "uia", "layout_hash": "lh1", "screen": {"active_hwnd": 100}, "elements": [{"role": "Button", "name": "A", "rect": [0, 0, 10, 10]}]},
            {"ok": True, "action": "uia", "layout_hash": "lh1", "screen": {"active_hwnd": 200}, "elements": [{"role": "Button", "name": "B", "rect": [0, 0, 10, 10]}]},
            {"ok": True, "action": "uia", "layout_hash": "lh2", "screen": {"active_hwnd": 200}, "elements": [{"role": "Button", "name": "B", "rect": [0, 0, 10, 10]}]},
            {"ok": True, "action": "uia", "layout_hash": "lh2", "screen": {"active_hwnd": 200}, "elements": [{"role": "Button", "name": "B", "rect": [0, 0, 10, 10]}]},
        ])
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: next(uia_resps)):
            _, r1 = self.mcp.dispatch_tool("win_gui_uia", {"diff_only": True, "depth": 14, "max": 60})
            self.assertIs(json.loads(r1[0]["text"])["diff"], False)
            _, r2 = self.mcp.dispatch_tool("win_gui_uia", {"diff_only": True, "depth": 14, "max": 60})
            self.assertIs(json.loads(r2[0]["text"])["diff"], True)
            # active_hwnd changed 100 -> 200 => baseline reset, diff: False
            _, r3 = self.mcp.dispatch_tool("win_gui_uia", {"diff_only": True, "depth": 14, "max": 60})
            self.assertIs(json.loads(r3[0]["text"])["diff"], False)
            # layout_hash changed lh1 -> lh2 => baseline reset, diff: False
            _, r4 = self.mcp.dispatch_tool("win_gui_uia", {"diff_only": True, "depth": 14, "max": 60})
            self.assertIs(json.loads(r4[0]["text"])["diff"], False)
            # depth changed 14 -> 8 => baseline reset, diff: False
            _, r5 = self.mcp.dispatch_tool("win_gui_uia", {"diff_only": True, "depth": 8, "max": 60})
            self.assertIs(json.loads(r5[0]["text"])["diff"], False)

    def test_v500_swarm_audit_p1_frame_scope_unchanged_restore_and_annotate_max_sync(self):
        # 1. _frame_scope_key excludes focus/wait_for params and includes shot title_regex/exclude_title/exclude_process
        s_plain = self.mcp._frame_scope_key({"action": "shot", "monitor": -1, "max_width": 1280, "format": "jpeg"})
        s_focus = self.mcp._frame_scope_key({"action": "focus", "process": "notepad", "hwnd": 999, "want_shot": True, "max_width": 1280, "format": "jpeg"})
        s_wait = self.mcp._frame_scope_key({"action": "wait_for", "active_window": "Calc", "region": [1, 2, 3, 4], "want_shot": True, "shot_max_width": 1280, "format": "jpeg"})
        self.assertEqual(s_plain, s_focus)
        self.assertEqual(s_plain, s_wait)
        s_rx1 = self.mcp._frame_scope_key({"action": "shot", "title_regex": "Alpha", "max_width": 1280, "format": "jpeg"})
        s_rx2 = self.mcp._frame_scope_key({"action": "shot", "title_regex": "Alpha", "exclude_title": "Beta", "max_width": 1280, "format": "jpeg"})
        s_rx3 = self.mcp._frame_scope_key({"action": "shot", "title_regex": "Alpha", "exclude_process": "Telegram", "max_width": 1280, "format": "jpeg"})
        self.assertEqual(len({s_plain, s_rx1, s_rx2, s_rx3}), 4)

        # 2. unchanged: true restores _LAST_SHOT_META for that frame_hash/scope
        self.mcp.configure_runtime(profile="full", if_changed_from="auto")
        cli = self.mcp._get_cli_module()
        b64 = base64.b64encode(b"img").decode("ascii")
        seq = iter([
            # Shot 1: full screen 1920x1080 -> 960x540 (scale 2.0)
            {"ok": True, "action": "shot", "frame_hash": "1111aaaa1111aaaa", "layout_hash": "lh1",
             "image": {"format": "jpeg", "bytes": 10, "x": 0, "y": 0, "width": 960, "height": 540, "orig_width": 1920, "orig_height": 1080, "scale_x": 2.0, "scale_y": 2.0, "frame_hash": "1111aaaa1111aaaa", "data_b64": b64}},
            # Shot 2: region [500, 300, 400, 200] -> 400x200 (scale 1.0)
            {"ok": True, "action": "shot", "frame_hash": "2222bbbb2222bbbb", "layout_hash": "lh1",
             "image": {"format": "jpeg", "bytes": 10, "x": 500, "y": 300, "width": 400, "height": 200, "orig_width": 400, "orig_height": 200, "scale_x": 1.0, "scale_y": 1.0, "frame_hash": "2222bbbb2222bbbb", "data_b64": b64}},
            # Shot 3: full screen again -> listener returns unchanged: true for 1111aaaa...
            {"ok": True, "action": "shot", "frame_hash": "1111aaaa1111aaaa", "unchanged": True, "layout_hash": "lh1"},
            # Click in shot space (100, 50) -> MUST map via restored Shot 1 (200, 100), NOT Shot 2 (600, 350)!
            {"ok": True, "action": "click"},
        ])
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)) or next(seq))):
            self.assertTrue(self.mcp.dispatch_tool("win_gui_shot", {"max_width": 960})[0])
            self.assertTrue(self.mcp.dispatch_tool("win_gui_shot", {"region": [500, 300, 400, 200]})[0])
            self.assertTrue(self.mcp.dispatch_tool("win_gui_shot", {"max_width": 960})[0])
            self.assertTrue(self.mcp.dispatch_tool("win_gui_click", {"x": 100, "y": 50, "coord_space": "shot"})[0])
        self.assertEqual((sent[-1]["x"], sent[-1]["y"]), (200, 100))

        # 3. annotate_max sync (explicit 80 in default/core not clipped to 40, batch want_shot+annotate gets 40, click_uia forwards annotate_max, realtime keeps explicit shot_max_width)
        self.mcp.configure_runtime(profile="core", elements_format="json")
        elems_80 = [{"index": i + 1, "role": "Button", "name": f"B{i}", "rect": [0, i * 10, 40, 10]} for i in range(80)]
        sent_am = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent_am.append(dict(p)) or {"ok": True, "action": p["action"], "annotated": True, "elements": list(elems_80)})):
            ok_80, b_80 = self.mcp.dispatch_tool("win_gui_shot", {"annotate": True, "annotate_max": 80})
            self.assertTrue(ok_80)
            self.assertEqual(sent_am[-1]["annotate_max"], 80)
            self.assertEqual(len(json.loads(b_80[0]["text"])["elements"]), 80)

            ok_cu, _ = self.mcp.dispatch_tool("win_gui_click_uia", {"query": "OK", "want_shot": True, "shot_annotate": True, "annotate_max": 55})
            self.assertTrue(ok_cu)
            self.assertEqual(sent_am[-1]["annotate_max"], 55)

        self.mcp.configure_runtime(profile="realtime")
        sent_rt = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent_rt.append(dict(p)) or {"ok": True, "action": p["action"]})):
            ok_rt, _ = self.mcp.dispatch_tool("win_gui_batch", {
                "coord_space": "screen",
                "steps": [
                    {"action": "click", "x": 10, "y": 20, "want_shot": True, "shot_annotate": True, "shot_max_width": 640},
                ],
            })
            self.assertTrue(ok_rt)
            st0 = sent_rt[-1]["steps"][0]
            self.assertEqual(st0["annotate_max"], 40)
            self.assertEqual(st0["shot_max_width"], 640)
            self.assertNotIn("max_width", st0)

    def test_skydesk_env_vars_and_server_info_branding(self):
        # 1. initialize returns serverInfo.name == "skydesk" (5.2.1), default profile has 7 lean tools, full has 14
        reqs = "\n".join([
            json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-11-25"}}),
            json.dumps({"jsonrpc": "2.0", "id": 2, "method": "tools/list"}),
        ]) + "\n"
        env_clean = {k: v for k, v in os.environ.items() if not k.startswith(("SKYDESK_", "WIN_SSH_GUI_"))}
        p = subprocess.run(
            [sys.executable, str(MCP_PATH)],
            input=reqs,
            capture_output=True,
            text=True,
            check=True,
            env=env_clean,
        )
        lines = [json.loads(l) for l in p.stdout.strip().splitlines()]
        self.assertEqual(
            lines[0]["result"]["serverInfo"],
            {
                "name": "skydesk",
                "version": "5.2.1",
                "title": "SkyDesk",
                "description": "Native Windows 10/11 GUI automation bridge",
                "websiteUrl": "https://github.com/Apartman36/skydesk",
            },
        )
        names = [t["name"] for t in lines[1]["result"]["tools"]]
        self.assertEqual(len(names), 7)
        self.assertTrue(all(n.startswith("win_gui_") for n in names))

        p_full = subprocess.run(
            [sys.executable, str(MCP_PATH), "--profile", "full"],
            input=reqs,
            capture_output=True,
            text=True,
            check=True,
            env=env_clean,
        )
        full_names = [t["name"] for t in [json.loads(l) for l in p_full.stdout.strip().splitlines()][1]["result"]["tools"]]
        self.assertEqual(len(full_names), 14)
        self.assertTrue(all(n.startswith("win_gui_") for n in full_names))

        # 2. SKYDESK_* env vars work and override legacy WIN_SSH_GUI_* in MCP runtime
        clear_env = {k: "" for k in os.environ if k.startswith(("SKYDESK_", "WIN_SSH_GUI_"))}
        with mock.patch.dict(os.environ, {
            **clear_env,
            "SKYDESK_PROFILE": "realtime",
            "WIN_SSH_GUI_PROFILE": "full",
            "SKYDESK_REGION": "10,20,800,600",
            "SKYDESK_IF_CHANGED_FROM": "auto",
            "SKYDESK_READ_ONLY": "1",
            "SKYDESK_REQUIRE_ACTIVE_CONSOLE": "1",
            "SKYDESK_HUMAN": "subtle",
            "WIN_SSH_GUI_HUMAN": "casual",
            "SKYDESK_RECIPES": "1",
        }, clear=False):
            self.mcp.configure_runtime()
            self.assertEqual(self.mcp._get_profile(), "default")
            self.assertTrue(self.mcp._is_fast())
            self.assertEqual(self.mcp._get_default_region(), [10, 20, 800, 600])
            self.assertEqual(self.mcp._get_default_if_changed_from(), "auto")
            self.assertTrue(self.mcp._is_read_only())
            self.assertTrue(self.mcp._is_recipes_enabled())
            self.assertEqual(self.mcp._resolve_human_arg({}), "subtle")
            self.assertEqual(self.mcp._extract_guard_args({})[1], True)

        # 3. Transparent fallback to WIN_SSH_GUI_* when SKYDESK_* is unset
        with mock.patch.dict(os.environ, {
            **clear_env,
            "WIN_SSH_GUI_PROFILE": "core",
            "WIN_SSH_GUI_DISABLE_TOOLS": "win_gui_key",
            "WIN_SSH_GUI_HUMAN": "natural",
        }, clear=False):
            self.mcp.configure_runtime()
            self.assertEqual(self.mcp._get_profile(), "default")
            self.assertFalse(self.mcp._is_fast())
            self.assertIn("win_gui_key", self.mcp._get_disabled_tools())
            self.assertEqual(self.mcp._resolve_human_arg({}), "natural")

        # Restore clean runtime state
        self.mcp.configure_runtime()

    def test_v510_tray_flags_and_ping_status_schemas(self):
        from win_ssh_gui.mcp import schemas as mcp_schemas, server as mcp_server

        # 1. OUTPUT_SCHEMA_PING and OUTPUT_SCHEMA_STATUS expose paused, read_only, tray
        for schema in (mcp_schemas.OUTPUT_SCHEMA_PING, mcp_schemas.OUTPUT_SCHEMA_STATUS):
            props = schema["properties"]
            for field in ("paused", "read_only", "tray"):
                self.assertIn(field, props)
                self.assertEqual(props[field]["type"], "boolean")
                self.assertTrue(props[field].get("description"))

        # 2. ERROR_HINTS & _AUTO_INIT_NEVER_CODES include read_only_mode
        self.assertIn("read_only_mode", mcp_schemas.ERROR_HINTS)
        self.assertIn("read_only_mode", self.mcp._AUTO_INIT_NEVER_CODES)
        self.assertIn("tray", mcp_schemas.ERROR_HINTS["user_interrupted"][0].lower())

        # 3. Context budget check (<= 19000 chars for full 15-tool profile)
        self.mcp.configure_runtime()
        tools = self.mcp.get_active_tools()
        ctx_chars = len(json.dumps(tools, separators=(",", ":"))) + len(self.mcp.get_server_instructions())
        self.assertLessEqual(ctx_chars, 19000, f"MCP tools/list + instructions budget exceeded: {ctx_chars}")

        # 4. --tray / --no-tray CLI flags propagate into cached CLI config
        parser = mcp_server.build_arg_parser()
        parsed_on = parser.parse_args(["--local", "--tray"])
        self.assertTrue(parsed_on.tray)
        parsed_off = parser.parse_args(["--local", "--no-tray"])
        self.assertFalse(parsed_off.tray)

        cli = self.mcp._get_cli_module()
        self.mcp.configure_runtime(local=True, tray=False, config="/nonexistent/cfg.json")
        cfg_off = self.mcp._get_cached_config(cli)
        self.assertFalse(cfg_off["tray"])
        self.mcp.configure_runtime(local=True, tray=True, config="/nonexistent/cfg.json")
        cfg_on = self.mcp._get_cached_config(cli)
        self.assertTrue(cfg_on["tray"])

        self.mcp.configure_runtime()

    def test_v510_tray_flag_propagated_to_targets(self):
        with tempfile.TemporaryDirectory() as td:
            tf = Path(td) / "targets.json"
            tf.write_text(json.dumps({
                "default": "loc_inherit",
                "targets": {
                    "loc_inherit": {"local": True, "gui_port": 18891},
                    "loc_explicit_on": {"local": True, "gui_port": 18892, "tray": True},
                    "loc_explicit_off": {"local": True, "gui_port": 18893, "tray": False},
                    "ssh_inherit": {"host": "user@10.0.0.2", "gui_port": 18894},
                },
            }), encoding="utf-8")

            try:
                # --no-tray propagates False to targets without explicit "tray" while preserving explicit True
                self.mcp.configure_runtime(targets=str(tf), tray=False)
                self.assertIs(self.mcp._resolve_target_for_call({"target": "loc_inherit"})[1]["tray"], False)
                self.assertIs(self.mcp._resolve_target_for_call({"target": "loc_explicit_on"})[1]["tray"], True)
                self.assertIs(self.mcp._resolve_target_for_call({"target": "loc_explicit_off"})[1]["tray"], False)
                self.assertIs(self.mcp._resolve_target_for_call({"target": "ssh_inherit"})[1]["tray"], False)

                # --tray propagates True to targets without explicit "tray" while preserving explicit False
                self.mcp.configure_runtime(targets=str(tf), tray=True)
                self.assertIs(self.mcp._resolve_target_for_call({"target": "loc_inherit"})[1]["tray"], True)
                self.assertIs(self.mcp._resolve_target_for_call({"target": "loc_explicit_on"})[1]["tray"], True)
                self.assertIs(self.mcp._resolve_target_for_call({"target": "loc_explicit_off"})[1]["tray"], False)
                self.assertIs(self.mcp._resolve_target_for_call({"target": "ssh_inherit"})[1]["tray"], True)

                # Omitted tray flag leaves inherited targets as None (auto mode)
                self.mcp.configure_runtime(targets=str(tf))
                self.assertIsNone(self.mcp._resolve_target_for_call({"target": "loc_inherit"})[1]["tray"])
                self.assertIs(self.mcp._resolve_target_for_call({"target": "loc_explicit_on"})[1]["tray"], True)
                self.assertIs(self.mcp._resolve_target_for_call({"target": "loc_explicit_off"})[1]["tray"], False)
                self.assertIsNone(self.mcp._resolve_target_for_call({"target": "ssh_inherit"})[1]["tray"])
            finally:
                self.mcp.configure_runtime()

    def test_v520_notifications_cancelled_queued_prune_and_inflight_suppression(self):
        from win_ssh_gui.mcp import server as mcp_server

        # 1. CancellationToken invokes callbacks registered both before and after set()
        tok = mcp_server.CancellationToken()
        fired = []
        tok.add_callback(lambda: fired.append("before"))
        tok.set()
        tok.add_callback(lambda: fired.append("after"))
        self.assertTrue(tok.is_set())
        self.assertEqual(fired, ["before", "after"])

        # 2. Live stdio server: cancel queued req #2 (never executed) + cancel in-flight req #1 (reply suppressed), while req #3 succeeds
        secret = "9" * 48
        seen_tags = []
        tag_lock = threading.Lock()
        req1_started = threading.Event()
        release_req1 = threading.Event()

        def slow_handler(req):
            act = req.get("action")
            if act == "focus":
                q = req.get("query", "")
                with tag_lock:
                    seen_tags.append(q)
                if q == "req1":
                    req1_started.set()
                    release_req1.wait(timeout=4.0)
                return {"ok": True, "action": "focus", "query": q}
            return {"ok": True, "action": act}

        with tempfile.TemporaryDirectory() as td:
            tok_path = Path(td) / "win-ssh-gui.token"
            tok_path.write_text(secret + "\n", encoding="utf-8")
            with MockLocalListener(secret, handler=slow_handler) as srv:
                proc = subprocess.Popen(
                    [sys.executable, str(MCP_PATH), "--local", "--gui-port", str(srv.port), "--token-file", str(tok_path)],
                    stdin=subprocess.PIPE,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    text=True,
                )
                try:
                    assert proc.stdin is not None
                    # Queue req1 (starts immediately) and req2 (queued behind req1 on same lane)
                    proc.stdin.write(json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": "win_gui_focus", "arguments": {"query": "req1"}}}) + "\n")
                    proc.stdin.write(json.dumps({"jsonrpc": "2.0", "id": 2, "method": "tools/call", "params": {"name": "win_gui_focus", "arguments": {"query": "req2"}}}) + "\n")
                    proc.stdin.flush()
                    self.assertTrue(req1_started.wait(timeout=5.0), "req1 did not reach listener")
                    # Cancel queued req2 first, then in-flight req1, then submit req3
                    proc.stdin.write(json.dumps({"jsonrpc": "2.0", "method": "notifications/cancelled", "params": {"requestId": 2, "reason": "user"}}) + "\n")
                    proc.stdin.write(json.dumps({"jsonrpc": "2.0", "method": "notifications/cancelled", "params": {"requestId": 1, "reason": "user"}}) + "\n")
                    proc.stdin.write(json.dumps({"jsonrpc": "2.0", "id": 3, "method": "tools/call", "params": {"name": "win_gui_focus", "arguments": {"query": "req3"}}}) + "\n")
                    proc.stdin.flush()
                    time.sleep(0.15)
                    release_req1.set()
                    out_txt, err_txt = proc.communicate(timeout=10.0)
                finally:
                    release_req1.set()
                    if proc.poll() is None:
                        proc.kill()
                        proc.wait(timeout=5.0)
        self.assertEqual(proc.returncode, 0, err_txt)
        replies = [json.loads(l) for l in out_txt.strip().splitlines() if l.strip()]
        reply_ids = [r.get("id") for r in replies]
        self.assertEqual(reply_ids, [3], f"Expected only req3 reply, got {replies}")
        self.assertNotIn("req2", seen_tags, "Cancelled queued req2 must be pruned before execution")
        self.assertIn("req1", seen_tags)
        self.assertIn("req3", seen_tags)

    def test_v520_max_mcp_line_bytes_multibyte_utf8_and_bad_utf8(self):
        import io
        from win_ssh_gui.mcp import server as mcp_server

        with mock.patch.object(mcp_server, "MAX_MCP_LINE_BYTES", 64):
            # 1. Raw byte stream: 30 Cyrillic chars (30 chars < 64, 60 UTF-8 bytes + JSON wrapper > 64 bytes) -> too_long
            mb_over = ('{"k":"' + ("Ж" * 30) + '"}\n').encode("utf-8")
            self.assertLess(len(mb_over.decode("utf-8")), 64)
            self.assertGreater(len(mb_over), 64)
            raw_stream = io.BytesIO(mb_over + b'{"ok":1}\n' + b'{"bad":"\xff"}\n' + b'{"ok":2}\n')
            self.assertEqual(mcp_server._read_mcp_line(raw_stream, None), ("too_long", None))
            self.assertEqual(mcp_server._read_mcp_line(raw_stream, None), ("ok", '{"ok":1}\n'))
            st_bad, _ = mcp_server._read_mcp_line(raw_stream, None)
            self.assertEqual(st_bad, "bad_utf8")
            self.assertEqual(mcp_server._read_mcp_line(raw_stream, None), ("ok", '{"ok":2}\n'))
            self.assertEqual(mcp_server._read_mcp_line(raw_stream, None), ("eof", None))

            # 2. Text stream fallback (raw_in=None): 25 Euro chars = 25 chars < 64, but 75 UTF-8 bytes > 64 -> too_long
            euro_line = '{"e":"' + ("€" * 25) + '"}\n'
            self.assertLess(len(euro_line), 64)
            self.assertGreater(len(euro_line.encode("utf-8")), 64)
            text_stream = io.StringIO(euro_line + '{"ok":3}\n')
            self.assertEqual(mcp_server._read_mcp_line(None, text_stream), ("too_long", None))
            self.assertEqual(mcp_server._read_mcp_line(None, text_stream), ("ok", '{"ok":3}\n'))

        # 3. Real stdio subprocess returns -32700 on invalid UTF-8 bytes and keeps processing subsequent requests
        raw_input = b'{"bad":"\xff"}\n' + (json.dumps({"jsonrpc": "2.0", "id": 7, "method": "ping"}) + "\n").encode("utf-8")
        p = subprocess.run([sys.executable, str(MCP_PATH), "--local"], input=raw_input, capture_output=True, check=True)
        lines = [json.loads(l) for l in p.stdout.decode("utf-8").strip().splitlines()]
        self.assertEqual(len(lines), 2)
        self.assertEqual(lines[0]["error"]["code"], -32700)
        self.assertEqual(lines[1]["id"], 7)
        self.assertEqual(lines[1]["result"], {})

    def test_v520_profiles_frontier_and_local_sgr_schemas_norm1000_and_drag_scroll(self):
        # 1. Exact default profile tool list (7 lean tools), legacy aliases, read-only list, and tight schema budget
        expected_default = {
            "win_gui_shot", "win_gui_click", "win_gui_type", "win_gui_key",
            "win_gui_focus", "win_gui_drag_scroll", "win_gui_status",
        }
        for prof in ("default", "frontier", "local-sgr", "core"):
            self.mcp.configure_runtime(profile=prof, read_only=False, recipes=False, targets="", disable_tools=set(), allow_launch=False)
            tools = self.mcp.get_active_tools()
            self.assertEqual({t["name"] for t in tools}, expected_default, f"profile={prof}")
            chars = len(json.dumps(tools, separators=(",", ":"))) + len(self.mcp.get_server_instructions())
            self.assertLessEqual(chars, 5400)
            self.assertTrue(all("outputSchema" not in t for t in tools))
            for t in tools:
                ann = t.get("annotations", {})
                self.assertIsInstance(ann.get("readOnlyHint"), bool, f"{prof}.{t['name']} missing readOnlyHint")
                self.assertIsInstance(ann.get("destructiveHint"), bool, f"{prof}.{t['name']} missing destructiveHint")
                # v5.2.1 ablation: NO forced 'reason' field on any tool
                self.assertNotIn("reason", t["inputSchema"].get("required", []))
                if t["name"] in ("win_gui_shot", "win_gui_status"):
                    self.assertTrue(ann["readOnlyHint"])
                    self.assertFalse(ann["destructiveHint"])
                elif t["name"] == "win_gui_focus":
                    self.assertIn("close", t["inputSchema"]["properties"]["state"]["enum"])
                    self.assertTrue(ann["destructiveHint"])
            self.assertIn("want_shot=true, shot_annotate=true", self.mcp.get_server_instructions())

        self.mcp.configure_runtime(profile="default", read_only=True, recipes=False, targets="", disable_tools=set())
        self.assertEqual({t["name"] for t in self.mcp.get_active_tools()}, {"win_gui_shot", "win_gui_status"})

        # 2. norm1000 coordinate mapping & bounds + optional reason stripping + win_gui_drag_scroll
        self.mcp.configure_runtime(profile="default", read_only=False, recipes=False, targets="", disable_tools=set())
        cli = self.mcp._get_cli_module()
        # No shot cached -> norm1000 fails closed with no_shot_context
        ok_ns, b_ns = self.mcp.dispatch_tool("win_gui_click", {"reason": "click btn", "x": 500, "y": 500, "coord_space": "norm1000"})
        self.assertFalse(ok_ns)
        self.assertEqual(json.loads(b_ns[0]["text"])["error_code"], "no_shot_context")

        b64 = base64.b64encode(b"\xff\xd8\xff\xd9").decode("ascii")
        shot_resp = {
            "ok": True,
            "action": "shot",
            "layout_hash": "lh_sgr_1",
            "image": {
                "format": "jpeg", "bytes": 4, "x": -1000, "y": 200,
                "width": 1000, "height": 500, "orig_width": 2000, "orig_height": 1000,
                "scale_x": 2.0, "scale_y": 2.0, "data_b64": b64,
            },
        }
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), shot_resp if p["action"] == "shot" else {"ok": True})[1]):
            self.assertTrue(self.mcp.dispatch_tool("win_gui_shot", {})[0])
            self.assertTrue(self.mcp.dispatch_tool("win_gui_click", {"reason": "center click", "x": 500, "y": 500, "coord_space": "norm1000"})[0])
            self.assertTrue(self.mcp.dispatch_tool("win_gui_drag_scroll", {"mode": "drag", "x1": 100, "y1": 100, "x2": 300, "y2": 200})[0])
            self.assertTrue(self.mcp.dispatch_tool("win_gui_drag_scroll", {"mode": "scroll", "x": 250, "y": 250, "delta": -240, "want_shot": True, "shot_annotate": True})[0])

        # norm1000 (500,500) on (-1000,200, 2000x1000) -> (0, 700), optional reason stripped
        self.assertNotIn("reason", sent[1])
        self.assertEqual((sent[1]["x"], sent[1]["y"]), (0, 700))
        self.assertEqual(sent[1]["expected_layout_hash"], "lh_sgr_1")
        # default profile defaults coord_space='shot' (2.0x scale from (-1000, 200))
        self.assertEqual(sent[2]["action"], "drag")
        self.assertEqual((sent[2]["x1"], sent[2]["y1"], sent[2]["x2"], sent[2]["y2"]), (-800, 400, -400, 600))
        self.assertEqual(sent[3]["action"], "scroll")
        self.assertEqual((sent[3]["x"], sent[3]["y"], sent[3]["delta"]), (-500, 700, -240))
        self.assertIs(sent[3]["want_shot"], True)
        self.assertIs(sent[3]["annotate"], True)

        # Out-of-bounds norm1000 fails closed with point_off_screen
        for bx, by in ((-1, 500), (1001, 500), (500, -1), (500, 1001)):
            ok_oob, b_oob = self.mcp.dispatch_tool("win_gui_click", {"x": bx, "y": by, "coord_space": "norm1000"})
            self.assertFalse(ok_oob)
            self.assertEqual(json.loads(b_oob[0]["text"])["error_code"], "point_off_screen")

        # win_gui_drag_scroll enforces --disable-tools win_gui_drag / win_gui_scroll
        self.mcp.configure_runtime(profile="default", disable_tools="win_gui_drag")
        ok_dd, b_dd = self.mcp.dispatch_tool("win_gui_drag_scroll", {"mode": "drag", "x1": 10, "y1": 10, "x2": 20, "y2": 20})
        self.assertFalse(ok_dd)
        self.assertEqual(json.loads(b_dd[0]["text"])["error_code"], "tool_disabled")
        self.mcp.configure_runtime(profile="default", disable_tools="win_gui_scroll")
        ok_ds, b_ds = self.mcp.dispatch_tool("win_gui_drag_scroll", {"mode": "scroll", "x": 10, "y": 10})
        self.assertFalse(ok_ds)
        self.assertEqual(json.loads(b_ds[0]["text"])["error_code"], "tool_disabled")

    def test_v520_local_sgr_non_editable_element_guard_and_hotkey_warning(self):
        self.mcp.configure_runtime(profile="local-sgr", read_only=False, recipes=False, targets="", disable_tools=set())
        cli = self.mcp._get_cli_module()
        b64 = base64.b64encode(b"\xff\xd8\xff\xd9").decode("ascii")
        annot_shot = {
            "ok": True,
            "action": "shot",
            "annotated": True,
            "annotation_id": "ann_sgr_42",
            "layout_hash": "lh_sgr_42",
            "elements": [
                {"index": 1, "role": "Button", "name": "Close", "rect": [900, 5, 30, 25]},
                {"index": 2, "role": "Edit", "name": "Search", "value": "", "id": "txtSearch", "rect": [100, 50, 200, 30]},
                {"index": 3, "role": "MenuItem", "name": "File", "rect": [10, 5, 40, 20]},
                {"index": 4, "role": "ComboBox", "name": "Font", "rect": [100, 90, 150, 24]},
            ],
            "image": {"format": "jpeg", "bytes": 4, "x": 0, "y": 0, "width": 1000, "height": 600, "orig_width": 1000, "orig_height": 600, "scale_x": 1.0, "scale_y": 1.0, "data_b64": b64},
        }
        with mock.patch.object(cli, "send_request", return_value=annot_shot):
            ok_s, _ = self.mcp.dispatch_tool("win_gui_shot", {"reason": "inspect controls", "annotate": True})
        self.assertTrue(ok_s)

        # Typing into Button (e1) or MenuItem (e3) fails closed BEFORE send_request
        with mock.patch.object(cli, "send_request", side_effect=AssertionError("must block non-editable element before RPC")):
            for bad_idx in (1, 3):
                ok_ne, b_ne = self.mcp.dispatch_tool("win_gui_type", {"reason": "type text", "text": "hello", "uia_index": bad_idx})
                self.assertFalse(ok_ne)
                meta_ne = json.loads(b_ne[0]["text"])
                self.assertEqual(meta_ne["error_code"], "non_editable_element")
                self.assertIn(f"e{bad_idx}", meta_ne["error"])
                self.assertTrue(meta_ne.get("hint"))

        # Typing into Edit (e2) and ComboBox (e4) succeeds and auto-attaches annotation_id & expected_layout_hash
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True, "action": "type"})[1]):
            ok_e2, b_e2 = self.mcp.dispatch_tool("win_gui_type", {"reason": "type search", "text": "hello", "uia_index": 2})
            ok_e4, _ = self.mcp.dispatch_tool("win_gui_type", {"reason": "set font", "text": "Consolas", "uia_index": 4})
            ok_hk, b_hk = self.mcp.dispatch_tool("win_gui_type", {"reason": "save file", "text": "Ctrl+S", "uia_index": 2})
        self.assertTrue(ok_e2 and ok_e4 and ok_hk)
        self.assertEqual(sent[0]["annotation_id"], "ann_sgr_42")
        self.assertEqual(sent[0]["expected_layout_hash"], "lh_sgr_42")
        self.assertEqual(sent[1]["uia_index"], 4)
        self.assertNotIn("warning", json.loads(b_e2[0]["text"]))
        self.assertIn("win_gui_key", json.loads(b_hk[0]["text"]).get("warning", ""))

    def test_v520_compact_elements_lines_formatting_and_resolution(self):
        from win_ssh_gui.mcp import handlers as mcp_handlers

        # 1. Direct _format_elements_lines formatting
        sample_elems = [
            {"index": 1, "role": "Button", "name": 'Save "Now"', "id": "btnSave", "accelerator_key": "Ctrl+S"},
            {"index": 2, "role": "Edit", "name": "Password", "value": "secret", "enabled": False, "is_password": True},
        ]
        lines_txt = mcp_handlers._format_elements_lines(sample_elems)
        self.assertEqual(
            lines_txt.splitlines(),
            [
                "e1 Button \"Save 'Now'\" #btnSave [Ctrl+S]",
                'e2 Edit "Password" val="secret" [disabled] [password]',
            ],
        )

        # 2. Frontier/local-sgr auto-emit compact lines block before image + populate annotation cache for resolution
        cli = self.mcp._get_cli_module()
        b64 = base64.b64encode(b"\xff\xd8\xff\xd9").decode("ascii")
        annot_resp = {
            "ok": True,
            "action": "shot",
            "annotated": True,
            "annotation_id": "ann_lines_9",
            "layout_hash": "lh_lines_9",
            "elements": sample_elems,
            "image": {"format": "jpeg", "bytes": 4, "x": 0, "y": 0, "width": 800, "height": 600, "orig_width": 800, "orig_height": 600, "scale_x": 1.0, "scale_y": 1.0, "data_b64": b64},
        }
        self.mcp.configure_runtime(profile="frontier", elements_format="auto")
        with mock.patch.object(cli, "send_request", return_value=annot_resp):
            ok_f, blocks_f = self.mcp.dispatch_tool("win_gui_shot", {"annotate": True})
        self.assertTrue(ok_f)
        self.assertEqual(len(blocks_f), 3)
        meta_f = json.loads(blocks_f[0]["text"])
        self.assertEqual(meta_f["elements_format"], "lines")
        self.assertEqual(meta_f["element_count"], 2)
        self.assertNotIn("elements", meta_f)
        self.assertIn("e1 Button", blocks_f[1]["text"])
        self.assertEqual(blocks_f[2]["type"], "image")

        # Resolution cache holds indexed elements by index
        cached = mcp_handlers._get_annotation_cache()
        self.assertIsNotNone(cached)
        self.assertEqual(cached["annotation_id"], "ann_lines_9")
        self.assertEqual(cached["elements_by_index"][1]["id"], "btnSave")

        # 3. --elements-format json overrides frontier back to JSON array; --elements-format lines enables lines in full
        self.mcp.configure_runtime(profile="frontier", elements_format="json")
        with mock.patch.object(cli, "send_request", return_value=annot_resp):
            ok_j, blocks_j = self.mcp.dispatch_tool("win_gui_shot", {"annotate": True})
        self.assertTrue(ok_j)
        self.assertEqual(len(blocks_j), 2)
        self.assertIsInstance(json.loads(blocks_j[0]["text"]).get("elements"), list)

        self.mcp.configure_runtime(profile="full", elements_format="lines")
        with mock.patch.object(cli, "send_request", return_value=annot_resp):
            ok_l, blocks_l = self.mcp.dispatch_tool("win_gui_shot", {"annotate": True})
        self.assertTrue(ok_l)
        self.assertEqual(len(blocks_l), 3)
        self.assertEqual(json.loads(blocks_l[0]["text"])["elements_format"], "lines")

    def test_v520_profile_and_read_only_instructions_and_error_hints_zero_leaks(self):
        import re
        from win_ssh_gui.mcp import handlers as mcp_handlers, schemas as mcp_schemas

        tool_re = re.compile(r"\bwin_gui_[a-z_]+\b")
        all_codes = list(mcp_schemas.ERROR_HINTS.keys()) + ["unknown_target", "internal_error", "unmapped_code"]
        for prof in mcp_schemas.VALID_PROFILES:
            for ro in (False, True):
                for dis in (set(), {"win_gui_shot"}, {"win_gui_status", "win_gui_ping", "win_gui_uia"}, {"win_gui_click", "win_gui_focus", "win_gui_launch"}):
                    self.mcp.configure_runtime(profile=prof, read_only=ro, disable_tools=dis, recipes=False, targets="")
                    active = {t["name"] for t in self.mcp.get_active_tools()}
                    instr = self.mcp.get_server_instructions()
                    instr_leaks = set(tool_re.findall(instr)) - active
                    self.assertEqual(instr_leaks, set(), f"Instructions leaked unavailable tools in {prof}/ro={ro}/dis={dis}: {instr_leaks}")
                    for code in all_codes:
                        hint, _ = mcp_handlers._resolve_error_hint(code, active)
                        hint_leaks = set(tool_re.findall(hint)) - active
                        self.assertEqual(hint_leaks, set(), f"Error hint {code!r} leaked unavailable tools in {prof}/ro={ro}/dis={dis}: {hint_leaks}")

    def test_v520_sticky_roi_not_mutated_on_rpc_failure(self):
        self.mcp.configure_runtime(profile="realtime", read_only=False, recipes=False, targets="", disable_tools=set(), region=None)
        cli = self.mcp._get_cli_module()
        sent = []
        responses = [
            {"ok": True, "action": "shot"},
            {"ok": False, "error_code": "capture_failed", "error": "blocked surface"},
            {"ok": True, "action": "shot"},
            {"ok": False, "error_code": "window_minimized", "error": "minimized"},
            {"ok": True, "action": "shot"},
            {"ok": True, "action": "shot"},
            {"ok": True, "action": "shot"},
        ]

        def fake_send(_cfg, payload, **kw):
            sent.append(dict(payload))
            return responses[len(sent) - 1]

        with mock.patch.object(cli, "send_request", side_effect=fake_send):
            # 1. Success sets sticky ROI [10, 20, 300, 200]
            self.assertTrue(self.mcp.dispatch_tool("win_gui_shot", {"region": [10, 20, 300, 200]})[0])
            # 2. Failed region shot must NOT overwrite sticky ROI
            self.assertFalse(self.mcp.dispatch_tool("win_gui_shot", {"region": [50, 60, 400, 300]})[0])
            # 3. Follow-up default shot still uses [10, 20, 300, 200]
            self.assertTrue(self.mcp.dispatch_tool("win_gui_shot", {})[0])
            # 4. Failed active_window shot must NOT clear sticky ROI
            self.assertFalse(self.mcp.dispatch_tool("win_gui_shot", {"active_window": True})[0])
            # 5. Follow-up default shot still uses [10, 20, 300, 200]
            self.assertTrue(self.mcp.dispatch_tool("win_gui_shot", {})[0])
            # 6. Successful active_window shot clears sticky ROI
            self.assertTrue(self.mcp.dispatch_tool("win_gui_shot", {"active_window": True})[0])
            # 7. Follow-up default shot has no sticky region
            self.assertTrue(self.mcp.dispatch_tool("win_gui_shot", {})[0])

        self.assertEqual(sent[2]["region"], [10, 20, 300, 200])
        self.assertEqual(sent[4]["region"], [10, 20, 300, 200])
        self.assertNotIn("region", sent[6])

    def test_v520_win_gui_launch_schema_read_only_block_and_batch(self):
        tools_by_name = {t["name"]: t for t in self.mcp.TOOLS}
        lt = tools_by_name["win_gui_launch"]
        self.assertEqual(lt["inputSchema"]["required"], ["exe"])
        for prop in ("exe", "args", "working_dir", "wait_ms", "want_shot", "expected_layout_hash"):
            self.assertIn(prop, lt["inputSchema"]["properties"])

        # 0. OFF by default in both default and full unless --allow-launch is explicitly passed
        cli = self.mcp._get_cli_module()
        with mock.patch.object(cli, "send_request", side_effect=AssertionError("launch OFF by default must not send")):
            for prof in ("default", "full"):
                self.mcp.configure_runtime(profile=prof, allow_launch=False, read_only=False, disable_tools=set())
                self.assertNotIn("win_gui_launch", {t["name"] for t in self.mcp.get_active_tools()})
                ok_off, b_off = self.mcp.dispatch_tool("win_gui_launch", {"exe": "notepad.exe"})
                self.assertFalse(ok_off)
                self.assertEqual(json.loads(b_off[0]["text"])["error_code"], "tool_disabled")
            ok_boff, b_boff = self.mcp.dispatch_tool("win_gui_batch", {"steps": [{"action": "launch", "exe": "calc.exe"}]})
            self.assertFalse(ok_boff)
            self.assertEqual(json.loads(b_boff[0]["text"])["error_code"], "tool_disabled")

        # 1. Opt-in --allow-launch enables forwarding & validation
        self.mcp.configure_runtime(profile="full", allow_launch=True, read_only=False, disable_tools=set())
        self.assertIn("win_gui_launch", {t["name"] for t in self.mcp.get_active_tools()})
        sent = []
        with mock.patch.object(cli, "send_request", side_effect=lambda _c, p, **kw: (sent.append(dict(p)), {"ok": True, "action": "launch", "pid": 4321})[1]):
            ok1, _ = self.mcp.dispatch_tool("win_gui_launch", {
                "exe": "notepad.exe",
                "args": ["readme.txt"],
                "working_dir": r"C:\Temp",
                "wait_ms": 600,
                "want_shot": True,
                "expected_layout_hash": "abcd1234ef56",
            })
            ok2, _ = self.mcp.dispatch_tool("win_gui_batch", {
                "steps": [{"action": "launch", "exe": "calc.exe"}],
            })
        self.assertTrue(ok1 and ok2)
        self.assertEqual(sent[0]["action"], "launch")
        self.assertEqual(sent[0]["exe"], "notepad.exe")
        self.assertEqual(sent[0]["args"], ["readme.txt"])
        self.assertEqual(sent[0]["working_dir"], r"C:\Temp")
        self.assertEqual(sent[0]["wait_ms"], 600)
        self.assertIs(sent[0]["want_shot"], True)
        self.assertEqual(sent[0]["expected_layout_hash"], "abcd1234ef56")
        self.assertEqual(sent[1]["steps"][0], {"action": "launch", "exe": "calc.exe"})

        for bad_args in (
            {},
            {"exe": "   "},
            {"exe": 123},
            {"exe": "notepad.exe", "args": [1, 2]},
            {"exe": "notepad.exe", "working_dir": 42},
            {"exe": "notepad.exe", "wait_ms": 20000},
        ):
            with self.subTest(bad_launch=bad_args):
                ok_b, b_b = self.mcp.dispatch_tool("win_gui_launch", bad_args)
                self.assertFalse(ok_b)
                self.assertEqual(json.loads(b_b[0]["text"])["error_code"], "invalid_argument")

        # 2. --read-only hides & blocks win_gui_launch even with --allow-launch
        self.mcp.configure_runtime(profile="full", allow_launch=True, read_only=True, disable_tools=set())
        self.assertNotIn("win_gui_launch", {t["name"] for t in self.mcp.get_active_tools()})
        with mock.patch.object(cli, "send_request", side_effect=AssertionError("read-only must block launch")):
            ok_ro, b_ro = self.mcp.dispatch_tool("win_gui_launch", {"exe": "notepad.exe"})
        self.assertFalse(ok_ro)
        self.assertEqual(json.loads(b_ro[0]["text"])["error_code"], "tool_disabled")

        # 3. --disable-tools win_gui_launch blocks both direct call and batch step even with --allow-launch
        self.mcp.configure_runtime(profile="full", allow_launch=True, read_only=False, disable_tools="win_gui_launch")
        with mock.patch.object(cli, "send_request", side_effect=AssertionError("disabled launch must not send")):
            ok_d1, b_d1 = self.mcp.dispatch_tool("win_gui_launch", {"exe": "notepad.exe"})
            ok_d2, b_d2 = self.mcp.dispatch_tool("win_gui_batch", {"steps": [{"action": "launch", "exe": "notepad.exe"}]})
        self.assertFalse(ok_d1 or ok_d2)
        self.assertEqual(json.loads(b_d1[0]["text"])["error_code"], "tool_disabled")
        self.assertEqual(json.loads(b_d2[0]["text"])["error_code"], "tool_disabled")

    def test_v521_codex_server_discover_returns_32601(self):
        # Codex CLI 0.180.0 probes `server/discover` before `initialize (2025-06-18)` -> `tools/list`.
        # Returning standard JSON-RPC -32601 Method not found makes Codex immediately fall back cleanly.
        reqs = "\n".join([
            json.dumps({"jsonrpc": "2.0", "id": 1, "method": "server/discover", "params": {}}),
            json.dumps({"jsonrpc": "2.0", "id": 2, "method": "initialize", "params": {"protocolVersion": "2025-06-18"}}),
            json.dumps({"jsonrpc": "2.0", "method": "notifications/initialized"}),
            json.dumps({"jsonrpc": "2.0", "id": 3, "method": "tools/list"}),
        ]) + "\n"
        env_clean = {k: v for k, v in os.environ.items() if not k.startswith(("SKYDESK_", "WIN_SSH_GUI_"))}
        p = subprocess.run([sys.executable, str(MCP_PATH), "--local"], input=reqs, capture_output=True, text=True, check=True, env=env_clean)
        lines = [json.loads(l) for l in p.stdout.strip().splitlines()]
        self.assertEqual(len(lines), 3)
        self.assertEqual(lines[0]["id"], 1)
        self.assertIn("error", lines[0])
        self.assertEqual(lines[0]["error"]["code"], -32601)
        self.assertIn("Method not found", lines[0]["error"]["message"])
        self.assertEqual(lines[1]["result"]["protocolVersion"], "2025-06-18")
        self.assertEqual(lines[1]["result"]["serverInfo"]["version"], "5.2.1")
        self.assertEqual(len(lines[2]["result"]["tools"]), 7)

    def test_v521_allow_launch_opt_in_and_policy_guards(self):
        env_clean = {k: v for k, v in os.environ.items() if not k.startswith(("SKYDESK_", "WIN_SSH_GUI_"))}
        reqs = "\n".join([
            json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/list"}),
            json.dumps({"jsonrpc": "2.0", "id": 2, "method": "tools/call", "params": {"name": "win_gui_launch", "arguments": {"exe": "notepad.exe"}}}),
        ]) + "\n"

        # Default (no --allow-launch): 7 tools in default, 14 in full; tools/call win_gui_launch blocked fail-closed with tool_disabled
        for extra_args, exp_n in (([], 7), (["--profile", "full"], 14)):
            p = subprocess.run([sys.executable, str(MCP_PATH), "--local", *extra_args], input=reqs, capture_output=True, text=True, check=True, env=env_clean)
            lines = [json.loads(l) for l in p.stdout.strip().splitlines()]
            names = [t["name"] for t in lines[0]["result"]["tools"]]
            self.assertEqual(len(names), exp_n)
            self.assertNotIn("win_gui_launch", names)
            self.assertTrue(lines[1]["result"]["isError"])
            self.assertEqual(json.loads(lines[1]["result"]["content"][0]["text"])["error_code"], "tool_disabled")

        # With --allow-launch: 8 tools in default, 15 in full
        for extra_args, exp_n in ((["--allow-launch"], 8), (["--profile", "full", "--allow-launch"], 15)):
            p = subprocess.run([sys.executable, str(MCP_PATH), "--local", *extra_args], input=reqs[:reqs.index("\n") + 1], capture_output=True, text=True, check=True, env=env_clean)
            names = [t["name"] for t in json.loads(p.stdout.strip())["result"]["tools"]]
            self.assertEqual(len(names), exp_n)
            self.assertIn("win_gui_launch", names)

        # SKYDESK_ALLOW_LAUNCH=1 env var enables opt-in launch cleanly
        env_on = {**env_clean, "SKYDESK_ALLOW_LAUNCH": "1"}
        p_env = subprocess.run([sys.executable, str(MCP_PATH), "--local"], input=reqs[:reqs.index("\n") + 1], capture_output=True, text=True, check=True, env=env_on)
        env_names = [t["name"] for t in json.loads(p_env.stdout.strip())["result"]["tools"]]
        self.assertEqual(len(env_names), 8)
        self.assertIn("win_gui_launch", env_names)

        # target_self_blocked is in ERROR_HINTS and _AUTO_INIT_NEVER_CODES
        self.assertIn("target_self_blocked", self.mcp.ERROR_HINTS)
        self.assertIn("target_self_blocked", self.mcp._AUTO_INIT_NEVER_CODES)
        self.assertIs(self.mcp.ERROR_HINTS["target_self_blocked"][1], False)

    def test_v521_two_profile_simplification_aliases_and_universal_non_editable_guard(self):
        # 1. non_editable_element fail-closed guard MUST fire in BOTH default AND full profiles
        cli = self.mcp._get_cli_module()
        b64 = base64.b64encode(b"\xff\xd8\xff\xd9").decode("ascii")
        annot_shot = {
            "ok": True,
            "action": "shot",
            "annotated": True,
            "annotation_id": "ann_uni_1",
            "layout_hash": "lh_uni_1",
            "elements": [
                {"index": 1, "role": "Button", "name": "Close", "rect": [900, 5, 30, 25]},
                {"index": 2, "role": "Edit", "name": "Query", "rect": [100, 50, 200, 30]},
            ],
            "image": {"format": "jpeg", "bytes": 4, "x": 0, "y": 0, "width": 1000, "height": 600, "orig_width": 1000, "orig_height": 600, "scale_x": 1.0, "scale_y": 1.0, "data_b64": b64},
        }
        for prof in ("default", "full"):
            with self.subTest(universal_guard_profile=prof):
                self.mcp.configure_runtime(profile=prof, read_only=False, disable_tools=set())
                with mock.patch.object(cli, "send_request", return_value=annot_shot):
                    self.assertTrue(self.mcp.dispatch_tool("win_gui_shot", {"annotate": True})[0])
                with mock.patch.object(cli, "send_request", side_effect=AssertionError(f"{prof} must fail-closed before RPC")):
                    ok_ne, b_ne = self.mcp.dispatch_tool("win_gui_type", {"text": "abc", "uia_index": 1})
                    self.assertFalse(ok_ne)
                    self.assertEqual(json.loads(b_ne[0]["text"])["error_code"], "non_editable_element")
                with mock.patch.object(cli, "send_request", return_value={"ok": True, "action": "type"}):
                    ok_ed, b_ed = self.mcp.dispatch_tool("win_gui_type", {"text": "Ctrl+S", "uia_index": 2})
                    self.assertTrue(ok_ed)
                    self.assertIn("win_gui_key", json.loads(b_ed[0]["text"]).get("warning", ""))

        # 2. --fast flag enables fast defaults (wait_ms=0, diff_bbox=True, if_changed_from='auto', max_width=960, quality=60)
        parser = self.mcp.build_arg_parser()
        ns_fast = parser.parse_args(["--local", "--fast"])
        self.assertTrue(ns_fast.fast)
        self.assertIsNone(ns_fast.profile)
        self.mcp.configure_runtime(profile=ns_fast.profile, fast=ns_fast.fast)
        self.assertEqual(self.mcp._get_profile(), "default")
        self.assertTrue(self.mcp._is_fast())
        self.assertEqual(self.mcp._default_wait_ms(350), 0)
        self.assertEqual(self.mcp._get_default_if_changed_from(), "auto")

        # 3. Every tool in default, default+launch, full, full+launch has explicit boolean readOnlyHint + destructiveHint
        for prof in ("default", "full"):
            for al in (False, True):
                self.mcp.configure_runtime(profile=prof, allow_launch=al, read_only=False, disable_tools=set())
                for t in self.mcp.get_active_tools():
                    ann = t.get("annotations", {})
                    self.assertIsInstance(ann.get("readOnlyHint"), bool, f"{prof}/al={al}/{t['name']} readOnlyHint")
                    self.assertIsInstance(ann.get("destructiveHint"), bool, f"{prof}/al={al}/{t['name']} destructiveHint")


if __name__ == "__main__":
    unittest.main()
