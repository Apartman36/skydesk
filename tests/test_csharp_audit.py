"""Static audit of modular windows/*.cs for v5.2.1 security hardening, 2-profile tray UI, packaging & C# 5 compatibility."""
import json
import os
import py_compile
import re
import tempfile
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
WINDOWS_DIR = REPO_ROOT / "windows"
EXPECTED_CS_FILES = (
    "CaptureAndSoM.cs",
    "HumanInput.cs",
    "InputSend.cs",
    "Program.cs",
    "ProtocolAuth.cs",
    "TrayUi.cs",
    "UiaTree.cs",
    "WindowManager.cs",
)


def load_csharp_sources() -> dict:
    """Return {filename: source_text} for all windows/*.cs files in sorted order."""
    files = sorted(WINDOWS_DIR.glob("*.cs"))
    return {p.name: p.read_text(encoding="utf-8") for p in files}


def strip_strings_and_comments(src: str) -> str:
    """Remove string literals and line/block comments for syntax pattern scanning."""
    pattern = re.compile(
        r'//.*?$|/\*.*?\*/|@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"|\'(?:\\.|[^\'\\])*\'',
        re.MULTILINE | re.DOTALL,
    )
    return pattern.sub(" ", src)


class TestCSharpV20Audit(unittest.TestCase):
    def setUp(self):
        self.cs_files = load_csharp_sources()
        self.src = "\n".join(self.cs_files.values())
        self.code = strip_strings_and_comments(self.src)

    def test_modular_csharp_and_mcp_file_layout(self):
        self.assertEqual(tuple(self.cs_files.keys()), EXPECTED_CS_FILES)
        self.assertFalse((WINDOWS_DIR / "win-ssh-gui.cs").exists(), "Legacy monolith windows/win-ssh-gui.cs should be removed")
        mcp_pkg = REPO_ROOT / "win_ssh_gui" / "mcp"
        for mod_name in ("__init__.py", "schemas.py", "coord_space.py", "targets.py", "uia_cache.py", "handlers.py", "server.py"):
            mod_path = mcp_pkg / mod_name
            self.assertTrue(mod_path.is_file(), f"Missing {mod_path}")
            with tempfile.TemporaryDirectory() as td:
                py_compile.compile(str(mod_path), cfile=os.path.join(td, mod_name + "c"), doraise=True)

    def test_version_sync_and_manifest_in(self):
        pyproject = (REPO_ROOT / "pyproject.toml").read_text(encoding="utf-8")
        pkg_init = (REPO_ROOT / "win_ssh_gui" / "__init__.py").read_text(encoding="utf-8")
        cli_src = (REPO_ROOT / "cli" / "win-ssh-gui").read_text(encoding="utf-8")
        mcp_schemas = (REPO_ROOT / "win_ssh_gui" / "mcp" / "schemas.py").read_text(encoding="utf-8")
        manifest = (REPO_ROOT / "MANIFEST.in").read_text(encoding="utf-8")

        self.assertIn('version = "5.2.1"', pyproject)
        self.assertIn('__version__ = "5.2.1"', pkg_init)
        self.assertIn('VERSION = "5.2.1"', cli_src)
        self.assertIn('VERSION = "5.2.1"', mcp_schemas)
        self.assertIn('private const string VERSION = "5.2.1";', self.src)

        for req_line in ("cli/win-ssh-gui", "mcp/win_ssh_gui_mcp.py", "windows/*.cs"):
            self.assertIn(req_line, manifest)

    def test_v20_required_apis_and_features_present(self):
        required_tokens = [
            'private const string VERSION = "5.2.1";',
            "[MTAThread]",
            "StaWorker",
            "MsgWaitForMultipleObjectsEx",
            "ExclusiveAddressUse = true",
            "BufferedLineReader",
            "HMACSHA256",
            '"auth_challenge"',
            '"server_nonce"',
            "OpenInputDesktop",
            "CloseDesktop",
            "GetUserObjectInformation",
            "SetThreadDpiAwarenessContext",
            "EnsureThreadDpiAware",
            "DWMWA_CLOAKED",
            "QueryFullProcessImageName",
            "EnumerateTopLevelWindows",
            "IUIAutomation2",
            "ClsidCUIAutomation8",
            "put_ConnectionTimeout",
            "put_TransactionTimeout",
            "LeafControlTypeIds",
            "IsHungAppWindow",
            '"target_hung"',
            "GetProcessIntegrityRid",
            '"target_elevated"',
            "GetGUIThreadInfo",
            '"caret_rect"',
            "PrintWindow",
            "PW_RENDERFULLCONTENT",
            '"window_minimized"',
            "CreateDIBSection",
            "StretchBlt",
            "STRETCH_HALFTONE",
            "DibSurface",
            "SetThreadExecutionState",
            "0x01000u",
            "0x0020u",
            "MapVirtualKey",
            "GetClipboardSequenceNumber",
            "ClipboardSnapshot",
            "RestoreClipboardIfUnchanged",
            "K32GetProcessMemoryInfo",
            "MonitorFromPoint",
            "MONITOR_DEFAULTTONULL",
            "AgentException",
            '"point_off_screen"',
            "GW_ENABLEDPOPUP",
            '"modal_popup"',
            "ms.GetBuffer()",
            "ComputeFrameHash",
            '"frame_hash"',
            '"if_changed_from"',
            "AnnotateBitmapWithUia",
            '"annotation_id"',
            '"uia_index"',
            "TryResolveAnnotatedElement",
            '"stale_element"',
            'case "wait_for":',
            "HandleWaitFor",
            '"wait_timeout"',
            '"request_too_large"',
            "ExtraInfoTag",
            "EnsurePathSafeNoReparsePoints",
            "File.Replace(tmpPath, path, null, true)",
            "_captureLock",
            "_uiaGate",
            '"nested_batch"',
            "SetCursorChecked",
            "TruncateSafe",
            "char.IsHighSurrogate",
            "SetWindowPos failed",
            "shutdown is not allowed inside batch",
            "client.NoDelay = true",
            "GetCursorPos",
            "CheckCursorNotInterrupted",
            '"user_interrupted"',
        ]
        for tok in required_tokens:
            with self.subTest(token=tok):
                self.assertIn(tok, self.src)

    def test_virtual_desktop_manager_preserves_exact_com_vtable_order(self):
        m = re.search(r'internal interface IVirtualDesktopManager\s*\{(.*?)\}', self.src, re.DOTALL)
        self.assertIsNotNone(m, "IVirtualDesktopManager interface not found")
        body = m.group(1)
        idx1 = body.find("IsWindowOnCurrentVirtualDesktop")
        idx2 = body.find("GetWindowDesktopId")
        idx3 = body.find("MoveWindowToDesktop")
        self.assertTrue(0 <= idx1 < idx2 < idx3, "IVirtualDesktopManager COM vtable method order must not be altered")

    def test_no_treescopesubtree_in_uia(self):
        self.assertNotIn("TreeScope.Subtree", self.code, "TreeScope.Subtree can hang Chromium/Electron UIA providers")

    def test_ensure_token_dir_does_not_overwrite_existing_dir_acl(self):
        m = re.search(r'private static void EnsureTokenDirectorySecure\(string dirPath\)\s*\{(.*?)\n        \}', self.src, re.DOTALL)
        self.assertIsNotNone(m, "EnsureTokenDirectorySecure not found")
        body = m.group(1)
        self.assertNotIn("Directory.SetAccessControl", body, "Must not overwrite ACLs of pre-existing directories")
        self.assertIn("Directory.CreateDirectory(dirPath, BuildOwnerOnlyDirectorySecurity())", body)

    def test_listener_starts_before_writing_token(self):
        m = re.search(r'public static void Main\(string\[\] args\)\s*\{(.*?)\n        \}', self.src, re.DOTALL)
        self.assertIsNotNone(m)
        body = m.group(1)
        start_idx = body.find("listener.Start();")
        write_idx = body.find("WriteTokenSecurely(")
        self.assertTrue(0 <= start_idx < write_idx, "listener.Start() must happen before writing/rotating token file")

    def test_no_stathread_on_main(self):
        self.assertNotIn("[STAThread]", self.src, "Main must use [MTAThread] with dedicated StaWorker pump")

    def test_all_sendinput_calls_checked(self):
        calls = re.findall(r'\bSendInput\s*\(', self.code)
        self.assertEqual(len(calls), 2, f"Expected exactly 2 SendInput( occurrences (DllImport + SendInputsChecked), found {len(calls)}")

    def test_is_locked_is_fail_closed_via_open_input_desktop(self):
        m = re.search(r'private static bool IsLocked\(\)\s*\{(.*?)\n        \}', self.src, re.DOTALL)
        self.assertIsNotNone(m, "IsLocked method not found")
        body = m.group(1)
        self.assertIn("OpenInputDesktop", body)
        self.assertIn("GetUserObjectInformation", body)
        self.assertIn("CloseDesktop", body)
        self.assertNotIn("GetProcessesByName", body)
        self.assertGreaterEqual(body.count("return true;"), 5)

    def test_harden_token_acl_does_not_swallow_errors(self):
        m = re.search(r'private static void HardenTokenAcl\(string path\)\s*\{(.*?)\n        \}', self.src, re.DOTALL)
        self.assertIsNotNone(m, "HardenTokenAcl method not found")
        body = m.group(1)
        self.assertNotIn("catch", body, "HardenTokenAcl must not silently swallow ACL exceptions")
        self.assertIn("File.SetAccessControl(path, sec);", body)

    def test_no_shared_mutable_javascript_serializer_field(self):
        self.assertIsNone(
            re.search(r'static\s+readonly\s+JavaScriptSerializer\b', self.code),
            "Shared static JavaScriptSerializer is not thread-safe under ThreadPool concurrency",
        )

    def test_no_csharp6_plus_interpolated_strings(self):
        self.assertIsNone(re.search(r'(?<!@)\$"', self.src), "C# 6 $ string interpolation found")
        self.assertIsNone(re.search(r'\$@"|@\$"', self.src), "C# 6/8 $@ verbatim interpolation found")

    def test_no_csharp6_plus_null_conditional_or_nameof(self):
        self.assertIsNone(re.search(r'\?\.|\?\[', self.code), "C# 6 null-conditional operator (?./?[) found")
        self.assertIsNone(re.search(r'\bnameof\s*\(', self.code), "C# 6 nameof() operator found")

    def test_no_csharp7_inline_out_var_declarations(self):
        for fname, fsrc in self.cs_files.items():
            lines = fsrc.splitlines()
            for lineno, line in enumerate(lines, 1):
                stripped = line.strip()
                if stripped.startswith(("[DllImport", "[PreserveSig]", "public ", "private ", "internal ", "int ", "void ", "bool ")):
                    continue
                # Skip multi-line method parameter signature continuations (next line is "{")
                if lineno < len(lines) and lines[lineno].strip() == "{":
                    continue
                if lineno >= 2 and re.match(r'^(?:public|private|internal)\s+static\s+', lines[lineno - 2].strip()):
                    continue
                if re.search(r'\bout\s+(?:string|bool|int|uint|List<)', stripped) and "(" not in stripped and ";" not in stripped:
                    continue
                m = re.search(r'\bout\s+(?:var|int|uint|bool|string|long|double|Guid|IntPtr|Rectangle|RECT|MSG)\s+\w+', stripped)
                self.assertIsNone(m, f"{fname}:{lineno} uses C# 7 inline out variable declaration: {stripped}")

    def test_no_csharp8_using_declarations(self):
        self.assertIsNone(
            re.search(r'\busing\s+(?:var|[A-Z]\w*)\s+\w+\s*=', self.code),
            "C# 8 using declaration (without parentheses) found",
        )

    def test_no_csharp6_plus_other_features(self):
        self.assertIsNone(re.search(r'\busing\s+static\b', self.code), "C# 6 using static found")
        self.assertIsNone(re.search(r'\bcatch\s*\([^)]*\)\s*when\s*\(', self.code), "C# 6 catch-when filter found")
        for lineno, line in enumerate(self.src.splitlines(), 1):
            stripped = line.strip()
            if re.match(r'^(?:public|private|internal|protected)\s+(?:static\s+)?[\w<>\[\],.?]+\s+\w+(?:\s*\([^)]*\))?\s*=>', stripped):
                self.fail(f"Line {lineno} uses C# 6+ expression-bodied member: {stripped}")

    def test_no_unused_catch_variables(self):
        for m in re.finditer(r'catch\s*\(\s*[A-Za-z0-9_.]+\s+([A-Za-z_]\w*)\s*\)\s*\{', self.code):
            var_name = m.group(1)
            idx = m.end()
            depth = 1
            while idx < len(self.code) and depth > 0:
                if self.code[idx] == "{":
                    depth += 1
                elif self.code[idx] == "}":
                    depth -= 1
                idx += 1
            body = self.code[m.end():idx - 1]
            self.assertRegex(body, r'\b' + re.escape(var_name) + r'\b', f"Unused catch variable {var_name!r} (CS0168)")

    def test_balanced_delimiters(self):
        for fname, fsrc in self.cs_files.items():
            fcode = strip_strings_and_comments(fsrc)
            for open_ch, close_ch, name in (("{", "}", "brace"), ("(", ")", "paren"), ("[", "]", "bracket")):
                depth = 0
                for ch in fcode:
                    if ch == open_ch:
                        depth += 1
                    elif ch == close_ch:
                        depth -= 1
                        self.assertGreaterEqual(depth, 0, f"Unmatched closing {name} in {fname}")
                self.assertEqual(depth, 0, f"Unclosed opening {name} in {fname}")

    def test_focus_window_preserve_state_has_attach_thread_input_fallback_and_detach(self):
        m = re.search(r'public static void FocusWindowPreserveState\(IntPtr hwnd\)\s*\{(.*?)\n        \}', self.src, re.DOTALL)
        self.assertIsNotNone(m, "FocusWindowPreserveState not found")
        body = m.group(1)
        for tok in (
            "GetCurrentThreadId()",
            "AttachThreadInput(curTid, fgTid, true)",
            "AttachThreadInput(curTid, fgTid, false)",
            "AttachThreadInput(curTid, tgtTid, true)",
            "AttachThreadInput(curTid, tgtTid, false)",
            "BringWindowToTop(hwnd)",
            "AllowSetForegroundWindow(-1)",
            "finally",
            "fgTid != 0u && fgTid != curTid",
        ):
            self.assertIn(tok, body, f"Missing {tok} in FocusWindowPreserveState")

    def test_focus_window_fallback_uses_unassigned_vk_via_checked_sendvkcombo(self):
        m = re.search(r'public static void FocusWindowPreserveState\(IntPtr hwnd\)\s*\{(.*?)\n        \}', self.src, re.DOTALL)
        self.assertIsNotNone(m)
        body = m.group(1)
        self.assertIn("SendVkCombo(new ushort[] { 0xE8 })", body)
        self.assertNotIn("0x12", body, "Must not send VK_MENU (Alt) which activates Win32 menu bars")
        self.assertNotIn("SendInput(", body)

    def test_setup_py_fail_hard_and_manifest_sync(self):
        setup_src = (REPO_ROOT / "setup.py").read_text(encoding="utf-8")
        manifest = (REPO_ROOT / "MANIFEST.in").read_text(encoding="utf-8")
        for req in ("cli/win-ssh-gui", "mcp/win_ssh_gui_mcp.py"):
            self.assertIn(req, manifest)
            self.assertIn(Path(req).name, setup_src)
        self.assertIn("windows/*.cs", manifest)
        for cs_name in EXPECTED_CS_FILES:
            self.assertIn(cs_name, setup_src)
        self.assertIn("FileNotFoundError", setup_src)

    def test_clipboard_paste_checks_sequence_number_and_multiformat(self):
        m = re.search(r'private static void RestoreClipboardOnSta\(ClipboardSnapshot snap, uint expectedSeq\)\s*\{(.*?)\n        \}', self.src, re.DOTALL)
        self.assertIsNotNone(m)
        body = m.group(1)
        self.assertIn("GetClipboardSequenceNumber() != expectedSeq", body)
        for fmt in ("UnicodeText", "Rtf", "Html", "ClonedImage", "FileDrop"):
            self.assertIn(fmt, body)

    def test_mouse_drag_has_finally_release_and_monitor_validation(self):
        m = re.search(r'public static void MouseDrag\([^)]+\)\s*\{(.*?)\n        \}', self.src, re.DOTALL)
        self.assertIsNotNone(m)
        body = m.group(1)
        self.assertIn("ValidatePointOnMonitor(x1, y1)", body)
        self.assertIn("ValidatePointOnMonitor(x2, y2)", body)
        self.assertIn("finally", body)
        self.assertIn("if (!released)", body)

    def test_uia_walk_redacts_password_and_guards_cycles(self):
        self.assertNotIn("RunUiaWalkManaged", self.src, "Legacy WPF UIA fallback must be removed in v3.0.0")
        self.assertNotIn("System.Windows.Automation", self.src, "WPF UIAutomationClient dependency must be removed in v3.0.0")

        m_com = re.search(r'private static bool TryRunUiaWalkCom\([^)]+\)\s*\{(.*?)\n        \}', self.src, re.DOTALL)
        self.assertIsNotNone(m_com)
        body_c = m_com.group(1)
        self.assertIn("if (!isPassword)", body_c)
        self.assertIn("seenIds.Add(ridKey)", body_c)
        self.assertIn("LeafControlTypeIds.Contains(ctId)", body_c)
        self.assertIn("put_ConnectionTimeout", body_c)
        self.assertIn("put_TransactionTimeout", body_c)

    def test_com_uia_vtable_slots_exact_count_and_no_interface_inheritance(self):
        # IUIAutomation2 must NOT inherit IUIAutomation in C# ComImport (must declare all 61 slots 3..63 flat)
        self.assertNotIn("interface IUIAutomation2 :", self.src)
        m2 = re.search(r'internal interface IUIAutomation2\s*\{(.*?)\}', self.src, re.DOTALL)
        self.assertIsNotNone(m2)
        methods_2 = re.findall(r'\b(?:void|int)\s+\w+\s*\(', m2.group(1))
        self.assertEqual(len(methods_2), 61, f"IUIAutomation2 must declare exact 61 vtable slots (3..63), got {len(methods_2)}")

        mel = re.search(r'internal interface IUIAutomationElement\s*\{(.*?)\}', self.src, re.DOTALL)
        self.assertIsNotNone(mel)
        methods_el = re.findall(r'\b(?:void|int)\s+\w+\s*\(', mel.group(1))
        self.assertEqual(len(methods_el), 17, f"IUIAutomationElement must declare exact 17 vtable slots (3..19), got {len(methods_el)}")

    def test_no_null_error_codes_in_fail_calls_and_preauth_deadline_enforced(self):
        self.assertNotIn("Fail(resp, null,", self.code, "All Fail() calls must specify a non-null structured error_code")
        self.assertIn("Stopwatch authSw = Stopwatch.StartNew();", self.src)
        self.assertIn('aex.ErrorCode == "request_too_large"', self.src)

    def test_community_and_agent_ergonomics_files_exist(self):
        for rel in ("llms.txt", "CONTRIBUTING.md", ".github/SECURITY.md", ".github/ISSUE_TEMPLATE/bug_report.yml", ".github/dependabot.yml"):
            self.assertTrue((REPO_ROOT / rel).is_file(), f"Missing {rel}")

    def test_execution_state_pulse_never_sets_es_continuous(self):
        self.assertNotIn("0x80000000", self.code, "Must not hold ES_CONTINUOUS persistently")
        self.assertNotIn("ES_CONTINUOUS", self.code, "Must not hold ES_CONTINUOUS persistently")

    def test_v21_dib_surface_disposed_and_caret_visibility_guarded(self):
        self.assertIn("_capSurface.Dispose();", self.src)
        self.assertIn("_winSurface.Dispose();", self.src)
        self.assertIn("Win32.SetStretchBltMode", self.src)
        self.assertIn("Win32.SetBrushOrgEx", self.src)
        self.assertIn("Win32.IsWindow(gti.hwndCaret) && Win32.IsWindowVisible(gti.hwndCaret)", self.src)
        self.assertIn("Win32.CheckTargetWindowAccess", self.src)

    def test_parse_combo_tokens_rejects_malformed_inputs(self):
        m = re.search(r'private static List<string> ParseComboTokens\(string combo\)\s*\{(.*?)\n        \}', self.src, re.DOTALL)
        self.assertIsNotNone(m)
        body = m.group(1)
        self.assertIn("string.IsNullOrWhiteSpace(combo)", body)
        self.assertIn("if (s[0] == '+')", body)
        self.assertGreaterEqual(body.count("Invalid key combo:"), 5)

    def test_bench_e2e_script_sanitized_and_compilable(self):
        bench = REPO_ROOT / "scripts" / "bench_e2e.py"
        self.assertTrue(bench.is_file(), "scripts/bench_e2e.py must exist")
        with tempfile.TemporaryDirectory() as td:
            py_compile.compile(str(bench), cfile=os.path.join(td, "bench_e2e.pyc"), doraise=True)
        txt = bench.read_text(encoding="utf-8")
        for forbidden in ("/home/anton", "sarychev", "hoh-laptop", "id_ed25519_laptop"):
            self.assertNotIn(forbidden, txt.lower(), f"Personal string {forbidden!r} found in scripts/bench_e2e.py")

    def test_wait_for_active_window_not_confused_with_shot_and_unauthed_error_closes(self):
        self.assertIn('GetStr(req, "action", "") != "wait_for" && GetBool(req, "active_window")', self.src)
        self.assertIn("if (!keepAlive || !sessionAuthed) closeAfter = true;", self.src)

    def test_v250_req_dedup_cache_and_deduplicated_replay(self):
        for tok in (
            "class ReqDedupCache",
            "TryBegin(string reqId",
            "Complete(Entry entry",
            "Abort(Entry entry",
            "MarkDeduplicatedJson",
            '\\"deduplicated\\":true',
            'action != "shutdown"',
            "_reqDedup.TryBegin",
            "_reqDedup.Complete",
            "_reqDedup.Abort",
        ):
            with self.subTest(token=tok):
                self.assertIn(tok, self.src)

    def test_v250_v2_only_default_and_allow_v1_opt_in(self):
        self.assertIn("private static bool _allowV1 = false;", self.src)
        self.assertIn('args[i] == "--allow-v1"', self.src)
        self.assertIn('args[i] == "--require-v2"', self.src)
        self.assertIn("else if (!sessionAuthed && !_allowV1)", self.src)
        self.assertIn('MakeFail("unauthorized",', self.src)

    def test_v250_expect_process_ambiguous_close_and_clipboard_private(self):
        for tok in (
            "PerformPointHitCheck",
            "CheckExpectProcessOnHwnd",
            '"expect_process"',
            '"wrong_target"',
            '"ambiguous_match"',
            '"candidates"',
            "IsClipboardMarkedPrivate",
            "ExcludeClipboardContentFromMonitorProcessing",
            '"clipboard_private"',
            "SetClipboardTextNoHistory",
            "CanIncludeInClipboardHistory",
            "CanUploadToCloudClipboard",
        ):
            with self.subTest(token=tok):
                self.assertIn(tok, self.src)

    def test_v250_winevent_hook_enum_display_monitors_and_dense_frame_hash(self):
        for tok in (
            "SetWinEventHook",
            "UnhookWinEvent",
            "EVENT_SYSTEM_FOREGROUND",
            "EVENT_OBJECT_NAMECHANGE",
            "WINEVENT_OUTOFCONTEXT",
            "AcquireWindowEventWaiter",
            "ReleaseWindowEventWaiter",
            "EnumDisplayMonitors",
            "MonitorEnumProc",
            "Win32.GdiFlush()",
            "ComputeFrameHash(DibSurface surf)",
            "CUIAutomation8",
            "IsHungAppWindow",
            '"target_elevated"',
            "PrintWindow",
        ):
            with self.subTest(token=tok):
                self.assertIn(tok, self.src)

    def test_v260_global_expect_target_and_batch_propagation(self):
        for tok in (
            "VerifyTargetExpectations",
            '"expect_pid"',
            '"expect_hwnd"',
            '"expected_pid"',
            '"expected_hwnd"',
            '"active_hwnd"',
            "IsTargetGuardedAction",
            "batchExpProc",
            "batchExpPid",
            "batchExpHwnd",
            "PerformPointHitCheck(dragX1, dragY1, req, resp)",
            "PerformPointHitCheck(scrollX, scrollY, req, resp)",
        ):
            with self.subTest(token=tok):
                self.assertIn(tok, self.src)

    def test_v260_wait_for_in_batch_unlocks_input_lock_and_clamps_timeout(self):
        for tok in (
            "MAX_BATCH_WAIT_STEP_MS = 15000",
            "MAX_BATCH_WAIT_TOTAL_MS = 60000",
            'action != "batch"',
            "Monitor.Exit(_inputLock); batchLockHeld = false;",
            "Win32.HasExpCur = false;",
            "if (batchLockHeld) Monitor.Exit(_inputLock);",
            "AttachPostAction(req, resp, batchDepth);",
        ):
            with self.subTest(token=tok):
                self.assertIn(tok, self.src)

    def test_v260_structured_window_selectors_and_redos_safe_regex(self):
        for tok in (
            "using System.Text.RegularExpressions;",
            "class WindowSelector",
            "CompileTitleRegex",
            "RegexOptions.IgnoreCase",
            "TimeSpan.FromMilliseconds(200)",
            "RegexMatchTimeoutException",
            "ParseWindowSelector",
            '"title_regex"',
            '"exclude_title"',
        ):
            with self.subTest(token=tok):
                self.assertIn(tok, self.src)

    def test_v260_clipboard_verified_len_and_uia_accelerator_access_keys(self):
        for tok in (
            "SetClipboardVerified",
            '"clipboard_len"',
            '"verified"',
            "30006, 30007",
            '"accelerator_key"',
            '"access_key"',
            "Thread.Sleep(5);",
        ):
            with self.subTest(token=tok):
                self.assertIn(tok, self.src)

    def test_v300_zero_wpf_refs_user_kill_switch_and_security_workflows(self):
        for rel in ("cli/win-ssh-gui", ".github/workflows/ci.yml", "scripts/bench_e2e.py"):
            txt = (REPO_ROOT / rel).read_text(encoding="utf-8")
            for wpf_dll in ("UIAutomationClient.dll", "UIAutomationTypes.dll", "WindowsBase.dll"):
                self.assertNotIn(wpf_dll, txt, f"{wpf_dll} must be removed from {rel}")

        for tok in (
            "USER_INTERRUPT_PX = 40",
            "GetCursorPos",
            "RecordExpectedCursor",
            "CheckCursorNotInterrupted",
            "HasExpCur",
            '"user_interrupted"',
            '"delta_px"',
            '"threshold_px"',
        ):
            with self.subTest(kill_switch=tok):
                self.assertIn(tok, self.src)

        self.assertTrue((REPO_ROOT / "SKILL.md").is_file(), "Root SKILL.md must exist")
        codeql = (REPO_ROOT / ".github" / "workflows" / "codeql.yml").read_text(encoding="utf-8")
        self.assertIn("security-events: write", codeql)
        self.assertIn("github/codeql-action", codeql)
        scorecard = (REPO_ROOT / ".github" / "workflows" / "scorecard.yml").read_text(encoding="utf-8")
        self.assertIn("ossf/scorecard-action", scorecard)
        self.assertIn("security-events: write", scorecard)

    def test_v310_mcp_registry_server_json_readme_marker_and_publish_workflow(self):
        srv_path = REPO_ROOT / "server.json"
        self.assertTrue(srv_path.is_file(), "Root server.json must exist")
        srv = json.loads(srv_path.read_text(encoding="utf-8"))
        self.assertEqual(srv["$schema"], "https://static.modelcontextprotocol.io/schemas/2025-12-11/server.schema.json")
        self.assertEqual(srv["name"], "io.github.Apartman36/skydesk")
        self.assertEqual(srv["title"], "SkyDesk")
        self.assertEqual(srv["version"], "5.2.1")
        self.assertTrue(1 <= len(srv["description"]) <= 100)
        self.assertEqual(srv["repository"], {"url": "https://github.com/Apartman36/skydesk", "source": "github"})
        self.assertIsInstance(srv.get("packages"), list)
        self.assertEqual(len(srv["packages"]), 1)
        pkg = srv["packages"][0]
        self.assertEqual(pkg["registryType"], "pypi")
        self.assertEqual(pkg["registryBaseUrl"], "https://pypi.org")
        self.assertEqual(pkg["identifier"], "skydesk")
        self.assertEqual(pkg["version"], "5.2.1")
        self.assertEqual(pkg["runtimeHint"], "uvx")
        self.assertEqual(pkg["transport"], {"type": "stdio"})

        readme = (REPO_ROOT / "README.md").read_text(encoding="utf-8")
        self.assertIn("<!-- mcp-name: io.github.Apartman36/skydesk -->", readme)
        self.assertIn(
            "[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/18632/badge)](https://www.bestpractices.dev/en/projects/18632)",
            readme,
        )

        pub = (REPO_ROOT / ".github" / "workflows" / "publish-pypi.yml").read_text(encoding="utf-8")
        for tok in (
            "publish-mcp-registry:",
            "needs: publish",
            "id-token: write",
            "mcp-publisher validate server.json",
            "mcp-publisher login github-oidc",
            "mcp-publisher publish",
        ):
            self.assertIn(tok, pub, f"Missing {tok!r} in publish-pypi.yml")

        with tempfile.TemporaryDirectory() as td:
            py_compile.compile(str(REPO_ROOT / "win_ssh_gui" / "recipes.py"), cfile=os.path.join(td, "recipes.pyc"), doraise=True)

    def test_docker_hygiene_ci_checkout_and_doc_sync(self):
        pub = (REPO_ROOT / ".github" / "workflows" / "publish-pypi.yml").read_text(encoding="utf-8")
        self.assertGreaterEqual(
            pub.count("persist-credentials: false"),
            pub.count("uses: actions/checkout@"),
            "Every actions/checkout in publish-pypi.yml should set persist-credentials: false",
        )

        dockerignore = (REPO_ROOT / ".dockerignore").read_text(encoding="utf-8")
        lines = [line.strip() for line in dockerignore.splitlines() if line.strip() and not line.strip().startswith("#")]
        self.assertIn(".git", lines)
        self.assertIn(".github/*", lines)
        self.assertIn("!.github/requirements-docker.txt", lines)
        self.assertIn("assets/", lines)
        self.assertIn("tests/", lines)

        dockerfile = (REPO_ROOT / "Dockerfile").read_text(encoding="utf-8")
        self.assertIn("USER appuser", dockerfile)
        self.assertNotIn("chown -R appuser", dockerfile, "Dockerfile should keep editable /app read-only for appuser")

        cs_src = self.src
        m_entries = re.search(r"private const int MAX_ENTRIES\s*=\s*(\d+);", cs_src)
        self.assertIsNotNone(m_entries, "Missing ReqDedupCache MAX_ENTRIES constant in windows/*.cs")
        max_entries_str = f"{m_entries.group(1)} entries"
        spec = (REPO_ROOT / "docs" / "SPEC.md").read_text(encoding="utf-8")
        sec = (REPO_ROOT / "docs" / "SECURITY.md").read_text(encoding="utf-8")
        self.assertIn(max_entries_str, spec, f"docs/SPEC.md ReqDedupCache count should match {max_entries_str!r}")
        self.assertIn(max_entries_str, sec, f"docs/SECURITY.md ReqDedupCache count should match {max_entries_str!r}")
        self.assertNotIn("Chebyshev", spec, "docs/SPEC.md should document Euclidean cursor kill-switch distance")
        self.assertIn("Euclidean", spec)

    def test_csharp_clipboard_privacy_bitmap_dispose_bg_annot_and_action_norm(self):
        # 1. SetClipboardTextNoHistory sets ExcludeClipboardContentFromMonitorProcessing when excludeMonitor is true
        m_nohist = re.search(
            r"public static void SetClipboardTextNoHistory\(string text, bool excludeMonitor\)\s*\{.*?\n        \}",
            self.src,
            re.DOTALL,
        )
        self.assertIsNotNone(m_nohist, "Missing SetClipboardTextNoHistory(string text, bool excludeMonitor)")
        self.assertIn("ExcludeClipboardContentFromMonitorProcessing", m_nohist.group(0))
        self.assertIn("CanIncludeInClipboardHistory", m_nohist.group(0))
        self.assertIn("CanUploadToCloudClipboard", m_nohist.group(0))

        # 2. OP_CLIP_SET uses SetClipboardTextNoHistory(toSet, false) (no Win+V/Cloud leak, keeps clipboard get working)
        m_clip_set = re.search(r"case OP_CLIP_SET:.*?break;", self.src, re.DOTALL)
        self.assertIsNotNone(m_clip_set, "Missing OP_CLIP_SET case")
        self.assertIn("SetClipboardTextNoHistory(toSet, false)", m_clip_set.group(0))

        # 3. CaptureClipboardOnSta disposes s.ClonedImage on clipboard write exception
        m_cap_clip = re.search(r"private static ClipboardSnapshot CaptureClipboardOnSta\(.*?\n        \}", self.src, re.DOTALL)
        self.assertIsNotNone(m_cap_clip, "Missing CaptureClipboardOnSta")
        self.assertIn("SetClipboardTextNoHistory(textToSet, true)", m_cap_clip.group(0))
        self.assertIn("s.ClonedImage.Dispose()", m_cap_clip.group(0))

        # 4. Background PrintWindow annotate does not overwrite foreground _annotMap cache
        self.assertIn("bool cacheAnnot = (bgWin == null || bgWin.Hwnd == Win32.GetForegroundWindow());", self.src)
        self.assertIn("if (cacheAnnot) resp[\"annotation_id\"] = annotationId;", self.src)

        # 5. HandleClientWorker and Dispatch both normalize action for shutdown dedup, closeAfter & CaptureIntoResp
        self.assertIn('action = GetStr(req, "action", "").Trim().ToLowerInvariant();', self.src)
        m_disp = re.search(r"private static Dictionary<string, object> Dispatch\(.*?\n        \}", self.src, re.DOTALL)
        self.assertIsNotNone(m_disp, "Missing Dispatch method")
        self.assertIn('string action = GetStr(req, "action", "").Trim().ToLowerInvariant();', m_disp.group(0))
        self.assertIn('req["action"] = action;', m_disp.group(0))

    def test_v320_wait_for_window_closed_support(self):
        m_wait = re.search(
            r"private static void HandleWaitFor\(.*?\n        \}",
            self.src,
            re.DOTALL,
        )
        self.assertIsNotNone(m_wait, "Missing HandleWaitFor method")
        body = m_wait.group(0)
        for tok in (
            'GetStr(req, "window_closed", "")',
            "WindowSelector closedSel =",
            "(closedSel != null)",
            'matchInfo["window_closed"] = winClosed',
        ):
            self.assertIn(tok, body, f"Missing {tok!r} in HandleWaitFor")

    def test_scorecard_fuzzing_and_signed_release_controls(self):
        for rel in (
            "fuzz/fuzz_parsers.py",
            ".clusterfuzzlite/project.yaml",
            ".clusterfuzzlite/Dockerfile",
            ".clusterfuzzlite/build.sh",
            ".github/workflows/cifuzz.yml",
        ):
            self.assertTrue((REPO_ROOT / rel).is_file(), f"Missing {rel}")

        fuzz_src = (REPO_ROOT / "fuzz" / "fuzz_parsers.py").read_text(encoding="utf-8")
        self.assertIn("import atheris", fuzz_src)
        with tempfile.TemporaryDirectory() as td:
            py_compile.compile(str(REPO_ROOT / "fuzz" / "fuzz_parsers.py"), cfile=os.path.join(td, "fuzz_parsers.pyc"), doraise=True)

        cfl_df = (REPO_ROOT / ".clusterfuzzlite" / "Dockerfile").read_text(encoding="utf-8")
        self.assertRegex(cfl_df, r"^FROM\s+gcr\.io/oss-fuzz-base/base-builder-python@sha256:[0-9a-f]{64}\b")

        for wf in (REPO_ROOT / ".github" / "workflows").glob("*.yml"):
            txt = wf.read_text(encoding="utf-8")
            self.assertRegex(txt, r"(?m)^permissions:\s*\n\s+contents:\s*read\b", f"Missing read-only top-level permissions in {wf.name}")
            for m in re.finditer(r"uses:\s*([^\s#]+)", txt):
                self.assertRegex(m.group(1), r"^[^@]+@[0-9a-f]{40}$", f"Unpinned action in {wf.name}: {m.group(1)}")

        pub = (REPO_ROOT / ".github" / "workflows" / "publish-pypi.yml").read_text(encoding="utf-8")
        for tok in ("sigstore/cosign-installer@", "actions/attest-build-provenance@", "cosign sign-blob", ".sigstore.json", ".intoto.jsonl"):
            self.assertIn(tok, pub, f"Missing {tok!r} in publish-pypi.yml")

    def test_v330_key_combo_alias_fallback_in_csharp(self):
        m_key = re.search(r'case "key":(.*?)case "clipboard":', self.src, re.DOTALL)
        self.assertIsNotNone(m_key, "Missing case \"key\": block")
        body = m_key.group(1)
        for tok in (
            'string comboRaw = GetStr(req, "combo", "");',
            'if (string.IsNullOrWhiteSpace(comboRaw)) comboRaw = GetStr(req, "key", "");',
            'if (string.IsNullOrWhiteSpace(comboRaw)) comboRaw = GetStr(req, "keys", "");',
            "ParseComboTokens(comboRaw)",
        ):
            self.assertIn(tok, body, f"Missing {tok!r} in C# case \"key\"")

    def test_v331_winui3_unicode_pacing_and_message_sync(self):
        self.assertIn("SendMessageTimeout(", self.src)
        m_flush = re.search(
            r"private static void FlushInputBatch\([^)]+\)\s*\{.*?\n        \}",
            self.src,
            re.DOTALL,
        )
        self.assertIsNotNone(m_flush, "Missing FlushInputBatch method")
        flush_body = m_flush.group(0)
        self.assertIn("Thread.Sleep(5);", flush_body)
        self.assertIn("SendMessageTimeout(syncHwnd, 0u, IntPtr.Zero, IntPtr.Zero, 2u, 100u, out r);", flush_body)

        m_send = re.search(
            r"public static void SendUnicodeText\(string text\)\s*\{.*?\n        \}",
            self.src,
            re.DOTALL,
        )
        self.assertIsNotNone(m_send, "Missing SendUnicodeText method")
        send_body = m_send.group(0)
        for tok in (
            "GetGUIThreadInfo(0u, ref gti)",
            "RichEditD2DPT",
            "InputSite",
            "CoreWindow",
            "Xaml",
            "WinUI",
            "|Notepad|",
            "maxChunk = 2",
            "syncHwnd = foc",
            "char.IsHighSurrogate(c)",
        ):
            self.assertIn(tok, send_body, f"Missing {tok!r} in SendUnicodeText")

    def test_v331_som_inset_badges_and_high_contrast_halo(self):
        m_ann = re.search(
            r"private static List<Dictionary<string, object>> AnnotateBitmapWithUia\(.*?\n        \}",
            self.src,
            re.DOTALL,
        )
        self.assertIsNotNone(m_ann, "Missing AnnotateBitmapWithUia method")
        body = m_ann.group(0)
        self.assertNotIn("dy - bh", body, "SoM badges must be inset inside elemRect, not drawn above into neighbor row")
        for tok in (
            "haloPen",
            "int ix = (dw >= bw + 6) ? 3 : ((dw >= bw + 4) ? 2 : 0);",
            "int iy = (dh >= bh + 6) ? 3 : ((dh >= bh + 4) ? 2 : 0);",
            "Math.Max(1, Math.Min(outW - bw - 2, dx + ix))",
            "Math.Max(1, Math.Min(outH - bh - 2, dy + iy))",
            "g.DrawRectangle(haloPen, bx - 1, by - 1, bw + 2, bh + 2);",
            "g.DrawRectangle(whitePen, bx, by, bw, bh);",
        ):
            self.assertIn(tok, body, f"Missing {tok!r} in AnnotateBitmapWithUia")

    def test_v340_chromium_lazy_axtree_retry_and_som_priority_cap(self):
        m_uia = re.search(
            r"private static List<Dictionary<string, object>> GetUiaElements\(.*?\n        \}",
            self.src,
            re.DOTALL,
        )
        self.assertIsNotNone(m_uia, "Missing GetUiaElements method")
        uia_body = m_uia.group(0)
        for tok in (
            "for (int attempt = 0; attempt < 2; attempt++)",
            "job.SawDocument",
            "job.InsideDocCount",
            "res.Count > 24",
            '"Chrome_WidgetWin_1"',
            '"|chrome|msedge|electron|code|"',
            "Thread.Sleep(150);",
        ):
            self.assertIn(tok, uia_body, f"Missing {tok!r} in GetUiaElements")

        m_ann = re.search(
            r"private static List<Dictionary<string, object>> AnnotateBitmapWithUia\(.*?\n        \}",
            self.src,
            re.DOTALL,
        )
        self.assertIsNotNone(m_ann, "Missing AnnotateBitmapWithUia method")
        ann_body = m_ann.group(0)
        self.assertIn("for (int pass = 0; pass < 2 && nextIdx < maxN; pass++)", ann_body)
        self.assertIn('"Text"', ann_body)
        self.assertIn('GetInt(req, "annotate_max", 60)', self.src)

    def test_v340_fail_closed_drag_non_editable_type_warning_and_open_windows_hint(self):
        m_drag = re.search(r'case "drag":(.*?)case "scroll":', self.src, re.DOTALL)
        self.assertIsNotNone(m_drag, 'Missing case "drag": block')
        drag_body = m_drag.group(1)
        for tok in (
            'ReqInt(req, "x1", out dragX1)',
            'ReqInt(req, "y1", out dragY1)',
            'ReqInt(req, "x2", out dragX2)',
            'ReqInt(req, "y2", out dragY2)',
            'Fail(resp, "invalid_argument"',
        ):
            self.assertIn(tok, drag_body, f"Missing {tok!r} in case drag")
        self.assertNotIn('GetInt(req, "x1", 0)', drag_body)

        m_type = re.search(r'case "type":(.*?)case "key":', self.src, re.DOTALL)
        self.assertIsNotNone(m_type, 'Missing case "type": block')
        type_body = m_type.group(1)
        self.assertIn('resp["warning"] = "uia_index matched non-editable role=" + mRole;', type_body)
        self.assertIn('"|edit|document|combobox|spinner|"', type_body)

        m_focus = re.search(r'case "focus":(.*?)case "click":', self.src, re.DOTALL)
        self.assertIsNotNone(m_focus, 'Missing case "focus": block')
        self.assertIn('resp["open_windows"] = OpenWins();', m_focus.group(1))
        self.assertIn('else if (aex.ErrorCode == "window_not_found") { resp["open_windows"] = OpenWins(); }', self.src)
        self.assertIn("Win32.EnumerateTopLevelWindows(null, 5, true)", self.src)

    def test_human_input_csharp5_formulas_and_safety_invariants(self):
        human_src = self.cs_files["HumanInput.cs"]
        prog_src = self.cs_files["Program.cs"]
        auth_src = self.cs_files["ProtocolAuth.cs"]

        # Profiles, named HumanParams struct, DPI normalization, SplitMix64, Box-Muller, calibrated Peekaboo cubic Bezier, Sigma-Lognormal + zero-velocity taper, Meyer sub-movement, OU drift, 8-12 Hz tremor, timers
        for tok in (
            '"subtle"',
            '"natural"',
            '"casual"',
            "internal struct HumanParams",
            "FittsA = 110f, FittsB = 45f, FittsC = 0.18f, DurMinMs = 120f, DurMaxMs = 650f",
            "FittsA = 260f, FittsB = 85f, FittsC = 0.40f, DurMinMs = 280f, DurMaxMs = 1500f",
            "FittsA = 340f, FittsB = 110f, FittsC = 0.55f, DurMinMs = 380f, DurMaxMs = 2100f",
            "OuTheta = 6.0f, OuSigmaDip = 3.0f, OuCapDip = 2.5f",
            "OuTheta = 4.5f, OuSigmaDip = 7.5f, OuCapDip = 6.5f",
            "OuTheta = 3.5f, OuSigmaDip = 12.5f, OuCapDip = 11.0f",
            "float pxToDip = 96f / (float)monDpi;",
            "double distDip = dist * pxToDip;",
            "0x9E3779B97F4A7C15UL",
            "0xBF58476D1CE4E5B9UL",
            "0x94D049BB133111EBUL",
            "Math.Sqrt(-2.0 * Math.Log(",
            "Math.Exp(sigma * NextGaussian())",
            "0.28 * dx",
            "0.22 * arc",
            "rng.Range(-0.88, -0.68)",
            "rng.Range(0.44, 0.56)",
            "double[] uProg = new double[steps + 1];",
            "uProg[steps] = 1.0;",
            "rng.Range(0.62, 0.70)",
            "rng.Range(0.14, 0.22)",
            "Math.Log(t2) + 1.45",
            "double uT = 1.0 - tk * tk * tk;",
            "vk *= uT * uT;",
            "(-theta * ou * dtSec) + (ouSig * sqrtDt * rng.NextGaussian())",
            "(allowOv ? 1.0 : 0.75)",
            "rng.Range(8.0, 12.0)",
            "Math.Sin(trOmega * (i * dtSec) + trPhi)",
            "Math.Sin(Math.PI * u)",
            '[DllImport("winmm.dll")]',
            "timeBeginPeriod(1u)",
            "timeEndPeriod(1u)",
            "GetDoubleClickTime()",
            "Math.Min(170.0, 0.5 * sysDbl)",
            "0xC001u",
            "Math.Abs((long)totalDelta)",
            "(rem + 19L) / 20L",
            "Win32.SendInputsChecked",
            "Win32.SendOneInput",
            "Win32.NormAbs",
            "Win32.CheckCursorNotInterrupted",
            "CheckCursorNotInterruptedLagSafe",
            "MonitorFromPoint(testPt, 2u",
            "GetMonitorInfo(hm, ref mi)",
            "JitterRectPoint(",
            "WindowFromPoint(opt) == Win32.WindowFromPoint(cpt)",
            "Math.Min(0.45 * dist, dist * ((6.8 * ovFrac + Math.Sqrt(46.24 * ovFrac * ovFrac + 34.56 * ovFrac)) / 6.0))",
            "(allowOv ? 1.0 : 0.4)",
            "!char.IsSurrogate(c)",
            "thheineranreon",
            "if (delta != 0 && deltaX != 0)",
            "if (raw is int)",
            "if (raw is long)",
            "SleepMs(ms, true, cur.X, cur.Y)",
            "MoveCursor(x2, y2, p, ref rng, false, pr.DragDurMult)",
        ):
            with self.subTest(human_tok=tok):
                self.assertIn(tok, human_src)

        # Symmetric minimum-jerk and uncorrelated white-noise jitter replaced by biomechanical model
        self.assertNotIn("10.0 + t * (-15.0 + 6.0 * t)", human_src)
        self.assertNotIn("rng.Range(-1.0, 1.0)", human_src)

        # Transparent ExtraInfoTag preserved in human mode (no IntPtr.Zero dwExtraInfo override)
        self.assertNotIn("MakeMouseInput(nx, ny, 0xC001u, 0u, IntPtr.Zero)", human_src)
        self.assertNotIn("MakeVkInput(vk, false, IntPtr.Zero)", human_src)
        self.assertNotIn("MakeUnicodeInput(c, false, IntPtr.Zero)", human_src)

        # Guaranteed release in finally on click, drag, and key combo
        for method in ("ClickAtCurrent", "DragFromCurrent", "SendVkCombo", "SendSingleKeyWithDwell"):
            m = re.search(rf'(?:public|private) static void {method}\([^)]+\)\s*\{{(.*?)\n        \}}', human_src, re.DOTALL)
            self.assertIsNotNone(m, f"Missing {method}")
            self.assertIn("finally", m.group(1), f"{method} missing finally release guard")

        # Program.cs re-runs PerformPointHitCheck after HumanInput.Approach before mouseDown
        # and checks IsForegroundStale on uia_index click/type and click_uia
        self.assertIn("private static bool IsForegroundStale(", prog_src)
        for case_name, next_case in (
            ("click", "click_uia"),
            ("click_uia", "drag"),
            ("drag", "scroll"),
            ("scroll", "type"),
            ("type", "key"),
        ):
            m_case = re.search(rf'case "{case_name}":(.*?)case "{next_case}":', prog_src, re.DOTALL)
            self.assertIsNotNone(m_case, f"Missing case {case_name}")
            body = m_case.group(1)
            app_idx = body.find("HumanInput.Approach(")
            self.assertGreaterEqual(app_idx, 0, f"case {case_name} missing HumanInput.Approach")
            recheck_idx = body.find("PerformPointHitCheck(", app_idx)
            self.assertGreater(recheck_idx, app_idx, f"case {case_name} must re-run PerformPointHitCheck after cursor flight")
            if case_name in ("click", "click_uia", "type"):
                stale_idx = body.find("IsForegroundStale(", app_idx)
                self.assertGreater(stale_idx, app_idx, f"case {case_name} must re-verify foreground window after cursor flight")

        # Batch propagates top-level human profile (including null/empty step values) & extended ReqDedupCache wait timeout
        self.assertIn("string batchHuman = HumanInput.ValidateProfileName(req);", prog_src)
        self.assertIn("HumanInput.ParseProfile(vStep)", prog_src)
        self.assertIn("HumanInput.TryGetSeed(vStep, out tmpSeed)", prog_src)
        self.assertIn("HumanInput.SleepPause(gapHp, ref batchRng, 2)", prog_src)
        self.assertIn("IntPtr fgPrePaste = Win32.GetForegroundWindow();", prog_src)
        self.assertIn("HumanInput.JitterRectPoint(", prog_src)
        self.assertIn("string.IsNullOrWhiteSpace((string)shObj)", prog_src)
        self.assertIn("DEDUP_WAIT_MS = 300000;", auth_src)
        self.assertIn("inFlight.Done.Wait(DEDUP_WAIT_MS)", auth_src)

        # Neutral documentation exists and documents OS SendInput / LLMHF_INJECTED limitations
        doc_path = REPO_ROOT / "docs" / "HUMAN_INPUT.md"
        self.assertTrue(doc_path.is_file(), "Missing docs/HUMAN_INPUT.md")
        doc_txt = doc_path.read_text(encoding="utf-8")
        self.assertNotIn("instant input injection", doc_txt.lower())
        for tok in (
            "instant synthetic input",
            "LLMHF_INJECTED",
            "0x57534732",
            "SendInput",
            "WIN_SSH_GUI_HUMAN",
            "feat/human-input",
            "feat/human-biomech",
            "Sigma-Lognormal",
            "Meyer",
            "Ornstein-Uhlenbeck",
            "8–12 Hz",
            "subtle",
            "natural",
            "casual",
        ):
            self.assertIn(tok, doc_txt)
        for forbidden in ("anti-detect", "bypass detection", "stealth mode", "evade bot"):
            self.assertNotIn(forbidden, doc_txt.lower())

    def test_v500_human_polish_gleb_features_and_realtime_invariants(self):
        human_src = (REPO_ROOT / "windows" / "HumanInput.cs").read_text(encoding="utf-8")
        input_src = (REPO_ROOT / "windows" / "InputSend.cs").read_text(encoding="utf-8")
        cap_src = (REPO_ROOT / "windows" / "CaptureAndSoM.cs").read_text(encoding="utf-8")
        uia_src = (REPO_ROOT / "windows" / "UiaTree.cs").read_text(encoding="utf-8")
        win_src = (REPO_ROOT / "windows" / "WindowManager.cs").read_text(encoding="utf-8")
        prog_src = (REPO_ROOT / "windows" / "Program.cs").read_text(encoding="utf-8")

        # 1. Human-biomech polish: cum > 0 guard, dual-4K soft retries, ~30-42% peak doc
        self.assertIn("if (cum > 0.0)", human_src)
        self.assertIn("moveDist >= 2600.0", human_src)
        self.assertIn("Win32.CheckHardwareKillSwitch();", human_src)
        human_doc = (REPO_ROOT / "docs" / "HUMAN_INPUT.md").read_text(encoding="utf-8")
        self.assertIn("30", human_doc)
        self.assertNotIn("~35–42%", human_doc)

        # 2. Gleb features: blank_frame/uniform_frame, diff_bbox, redact_passwords + redact_incomplete, shot_region
        for tok in ("CheckBlankOrUniformFrame(", '"blank_frame"', '"uniform_frame"', "ComputeDiffBbox(", '"diff_bbox"', '"diff_changed_ratio"',
                    "CollectFastWin32PasswordRects(", "RedactPasswordRectsOnBitmap(", '"redacted_passwords"', '"redact_incomplete"',
                    "PwdOnly = true", '"shot_region"', 'GetInt(req, "annotate_depth", 14)'):
            self.assertIn(tok, cap_src)
        self.assertIn("_prevFrameBuf = null;", prog_src)

        # 3. ensure_en_layout (hwndFocus + 0x03FFL + WM_NULL flush) + hardware kill-switch + SleepInterruptible
        for tok in ("CheckHardwareKillSwitch()", "GetAsyncKeyState(0x13)", "SleepInterruptible(",
                    "IsChordHotkey(", "PushEnLayout(IntPtr hwnd, bool enable, out IntPtr layoutHwnd)",
                    "gti.hwndFocus", "0x03FFL", "PopEnLayout(", "GetKeyboardLayoutList", '"00000409"'):
            self.assertIn(tok, input_src)
        self.assertIn("SendKeyWithLayout(", prog_src)
        self.assertIn("Win32.SendMessageTimeout(layoutHwnd, 0u", prog_src)
        self.assertIn("finally { Win32.PopEnLayout(layoutHwnd, origHkl); }", prog_src)

        # 4. Native CUIAutomation8 control patterns (P0-1 safe no-fallback on attempt, lock, fg check) + stable_frames + PwdOnly + Chrome RootWebArea traversal
        for tok in (
            "GetCurrentPattern(int pid,",
            "IUIAutomationInvokePattern", "fb377fbe-8ea6-46d5-9c73-6499642d3059",
            "IUIAutomationTogglePattern", "94cf8058-9b8d-4ab9-8bfd-4cd0a33c8c70",
            "IUIAutomationExpandCollapsePattern", "619be086-1f4e-4ee4-bafa-210128738730",
            "IUIAutomationSelectionItemPattern", "a8efa66a-0fda-421a-9194-38021f3578ea",
            "TryMarkPatternAttempted(UiaWalkJob job, Stopwatch uiaSw, Dictionary<string, object> matchedEntry)",
            "TryExecuteElementPattern(UiaWalkJob job, Stopwatch uiaSw, IUIAutomationElement el, string patName, Dictionary<string, object> matchedEntry, out bool attempted, out int hr)",
            "PatAttempted", "PatHr", "PatAbortCode", "AcquireInputLock", "PwdOnly",
            "Monitor.TryEnter(_inputLock, remMs, ref patLockTaken)",
            "Win32.GetForegroundWindow() != job.Hwnd",
            "ReleaseComSafe(raw);",
            "RawDepth", "isThinWrapper", "visited < 1200", "SawDocument", "InsideDocCount",
            '"stable_frames"', "PwdRects",
        ):
            self.assertIn(tok, uia_src)

        # 5. strict_window_bounds helper + exclude_process + web-domain TLD check + DPI-aware TryGetWindowRect
        for tok in ("ExclProc", '"exclude_process"', "SelectBestWindowCandidate(", "IsLikelyWebDomainQuery(",
                    "CheckWindowBoundsForPoint(", "IsStrictBoundsEnabled(",
                    '"strict_window_bounds"', '"out_of_bounds"', '"window_rect"'):
            self.assertIn(tok, win_src)
        m_twr = re.search(r"public static bool TryGetWindowRect\(.*?\n        \}", win_src, re.DOTALL)
        self.assertIsNotNone(m_twr)
        self.assertIn("EnsureThreadDpiAware();", m_twr.group(0))

        # 6. Program.cs: P0-1 pattern_failed, P1-3 global kill-switch & SleepInterruptible, P1-5 locked preserveFocus, P1-6 drag strict bounds, Baseline-2 depth=14
        for tok in ('"pace_ms"', '"preserve_user_focus"', '"focus_restored"', '"pattern_used"', '"pattern_fallback"',
                    '"pattern_failed"', '"pattern_hr"', '"uniform_frame"', '"redact_incomplete"',
                    "AcquireInputLock = (batchDepth == 0)",
                    "if (isMutating) Win32.CheckHardwareKillSwitch();",
                    "Win32.SleepInterruptible(paceMs);",
                    "Win32.SleepInterruptible(ClampWait(",
                    "if (IsStrictBoundsEnabled(req))",
                    "if (batchDepth == 0) Win32.HasExpCur = false;",
                    'GetInt(req, "depth", 14)'):
            self.assertIn(tok, prog_src)
        m_fin = re.search(r"if \(preserveFocus && savedUserFg != IntPtr\.Zero.*?\n            \}", prog_src, re.DOTALL)
        self.assertIsNotNone(m_fin)
        self.assertIn("lock (_inputLock)", m_fin.group(0))

        # 7. P1-3 & P2-6 in HumanInput.cs + InputSend.cs
        self.assertIn("moveDist >= 1200.0", human_src)
        self.assertIn("else Win32.CheckHardwareKillSwitch();", human_src)
        m_uni = re.search(r"public static void SendUnicodeText\(.*?\n        \}", input_src, re.DOTALL)
        self.assertIsNotNone(m_uni)
        self.assertIn("CheckMutatingAllowed();", m_uni.group(0))

        # 7. CI binary cap updated to 262144 (256 KB) with /warn:4 /warnaserror /optimize preserved
        ci_src = (REPO_ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
        self.assertIn("/warn:4 /warnaserror /optimize", ci_src)
        self.assertIn("262144", ci_src)
        self.assertIn('"realtime"', ci_src)

        # 8. Docs use .gemini/config/mcp_config.json (never wrong antigravity-cli path)
        for doc_rel in ("README.md", "SKILL.md", "CHANGELOG.md", "cli/win-ssh-gui"):
            txt = (REPO_ROOT / doc_rel).read_text(encoding="utf-8")
            self.assertNotIn("antigravity-cli/mcp_config.json", txt)
            self.assertNotIn("antigravity-cli\\mcp_config.json", txt)

    def test_v500_swarm_audit_p0_p1_p2_and_ram_diet_invariants(self):
        cap_src = (REPO_ROOT / "windows" / "CaptureAndSoM.cs").read_text(encoding="utf-8")
        uia_src = (REPO_ROOT / "windows" / "UiaTree.cs").read_text(encoding="utf-8")
        prog_src = (REPO_ROOT / "windows" / "Program.cs").read_text(encoding="utf-8")
        proto_src = (REPO_ROOT / "windows" / "ProtocolAuth.cs").read_text(encoding="utf-8")
        win_src = (REPO_ROOT / "windows" / "WindowManager.cs").read_text(encoding="utf-8")
        input_src = (REPO_ROOT / "windows" / "InputSend.cs").read_text(encoding="utf-8")

        # P0-1: bounded TryEnter on _inputLock (no unbounded Monitor.Enter), PatAttempted set BEFORE COM invoke, timed-out pattern walk returns wait_timeout without fallback click
        self.assertNotIn("Monitor.Enter(_inputLock", uia_src)
        self.assertIn("Monitor.TryEnter(_inputLock, remMs, ref patLockTaken)", uia_src)
        self.assertIn("if (!patLockTaken || IsUiaExpired(job, uiaSw))", uia_src)
        self.assertIn("if (p == null || !TryMarkPatternAttempted(job, uiaSw, matchedEntry)) return false;", uia_src)
        self.assertIn("if (patEx != null && cTimed)", prog_src)
        self.assertIn('Fail(resp, "wait_timeout", "UIA pattern walk timed out (fallback skipped)");', prog_src)

        # P1-1: CollectFastWin32PasswordRects called AFTER GetUiaElements in redactPasswords-only path
        m_red = re.search(r"else if \(redactPasswords\)\s*\{.*?pwdRects = pwdEx\.PwdRects;\s*\}", cap_src, re.DOTALL)
        self.assertIsNotNone(m_red)
        red_blk = m_red.group(0)
        self.assertLess(red_blk.index("GetUiaElements("), red_blk.index("CollectFastWin32PasswordRects("))

        # P1-2: strict ReqInt/ReqLong/ParseOptionalNonNegInt/Long across ProtocolAuth, WindowManager, and Program
        for tok in ("ReqLong(", "ParseOptionalNonNegInt(", "ParseOptionalNonNegLong("):
            self.assertIn(tok, proto_src)
        self.assertIn("ParseOptionalNonNegInt(req, \"expect_pid\")", win_src)
        self.assertIn("ParseOptionalNonNegLong(req, \"expect_hwnd\")", win_src)
        self.assertIn("ParseOptionalNonNegLong(req, \"hwnd\")", win_src)
        self.assertIn('!ReqInt(req, "x", out clickX) || !ReqInt(req, "y", out clickY)', prog_src)
        self.assertIn('!ReqInt(req, "x", out scrollX) || !ReqInt(req, "y", out scrollY)', prog_src)

        # P1-5: active_window + mutation_seq in ping & uia, incremented on mutations
        for tok in ("_mutationSeq", 'resp["active_window"] = Win32.GetWindowTitle(fg);', 'resp["mutation_seq"] = Interlocked.Read(ref _mutationSeq);',
                    'resp["mutation_seq"] = uiaMutSeq;', "Interlocked.Increment(ref _mutationSeq);"):
            self.assertIn(tok, prog_src)

        # Block B Item 9: RAM diet (no DibSurface.HashBuf, streaming 64KB _scanBuf, Marshal.ReadInt32, 4x BGR diff grid, _winSurface disposed in finally, skip large read-only _reqDedup, if_changed_from before UIA, window+region crop, Stride*h overflow guard)
        self.assertNotIn("HashBuf", cap_src)
        for tok in (
            "(long)w * 4L * h > int.MaxValue",
            "private static byte[] _scanBuf;",
            "Marshal.ReadInt32(surf.Bits,",
            "int step = (w >= 16 && h >= 16) ? 4 : 1;",
            "out bool hadPrev",
            'if (hadPrev) resp["diff_changed_ratio"] = diffRatio;',
            "_winSurface.Dispose();",
            "if (!string.IsNullOrEmpty(ifChangedFrom) && (annotate || redactPasswords))",
            "Rectangle crop = Rectangle.Intersect(winRect, region.Value);",
            'req.ContainsKey("shot_max_width")',
        ):
            self.assertIn(tok, cap_src)
        self.assertIn("if (!IsMutatingAction(action) && rawJsonToWrite.Length * 2 > 65536)", prog_src)
        self.assertIn("_reqDedup.Abort(dedupEntry);", prog_src)

        # Block B Item 10: BatchShotKeys clearing stale shot fields + annotated in BatchCopyKeys + clipboard restore retry
        self.assertIn("BatchShotKeys", prog_src)
        self.assertIn('"annotated"', prog_src)
        self.assertIn("foreach (string sk in BatchShotKeys) resp.Remove(sk);", prog_src)
        self.assertIn("catch (ExternalException) { if (tries < 2) Thread.Sleep(20); }", input_src)

        # Block B Item 11: Erroneous -21.3% Peak Private RAM claim removed from docs
        for doc_rel in ("README.md", "docs/BENCHMARKS.md", "CHANGELOG.md"):
            self.assertNotIn("-21.3%", (REPO_ROOT / doc_rel).read_text(encoding="utf-8"))

    def test_v500_skydesk_pyproject_and_brand_assets(self):
        pyproj = (REPO_ROOT / "pyproject.toml").read_text(encoding="utf-8")
        for tok in (
            'name = "skydesk"',
            'version = "5.2.1"',
            'Homepage = "https://github.com/Apartman36/skydesk"',
            'Repository = "https://github.com/Apartman36/skydesk"',
            'skydesk = "win_ssh_gui.entry:run_cli"',
            'skydesk-mcp = "win_ssh_gui.entry:run_mcp"',
            'win-ssh-gui = "win_ssh_gui.entry:run_cli"',
            'win-ssh-gui-mcp = "win_ssh_gui.entry:run_mcp"',
        ):
            self.assertIn(tok, pyproj, f"Missing {tok!r} in pyproject.toml")

        assets_dir = REPO_ROOT / "docs" / "assets"
        for fname in (
            "skydesk-icon.svg",
            "skydesk-icon.png",
            "skydesk-banner.svg",
            "skydesk-banner.png",
            "skydesk-banner-light.svg",
            "skydesk-banner-light.png",
            "chart_v520_overview.png",
            "chart_v520_overview_dark.png",
            "chart-v5-vs-deskdive-windowsmcp.png",
        ):
            p = assets_dir / fname
            self.assertTrue(p.is_file() and p.stat().st_size > 0, f"Missing brand/chart asset: {p}")

        readme = (REPO_ROOT / "README.md").read_text(encoding="utf-8")
        self.assertIn("docs/assets/skydesk-banner.png", readme)
        self.assertIn("docs/assets/skydesk-banner-light.png", readme)
        self.assertIn("docs/assets/chart_v520_overview.png", readme)
        self.assertIn("docs/assets/chart_v520_overview_dark.png", readme)
        self.assertIn("uvx --from skydesk skydesk-mcp", readme)
        for rel in ("README.zh-CN.md", "docs/i18n/README.ru.md", "docs/i18n/README.ja.md", "docs/METRICS.json", "scripts/check_consistency.py"):
            self.assertTrue((REPO_ROOT / rel).is_file(), f"Missing storefront/consistency file: {rel}")
        ci_txt = (REPO_ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
        self.assertIn("scripts/check_consistency.py", ci_txt)

    def test_v510_native_system_tray_gui_invariants(self):
        tray_src = self.cs_files["TrayUi.cs"]
        prog_src = self.cs_files["Program.cs"]
        input_src = self.cs_files["InputSend.cs"]
        win_src = self.cs_files["WindowManager.cs"]
        ci_src = (REPO_ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
        setup_src = (REPO_ROOT / "setup.py").read_text(encoding="utf-8")

        # 1. Zero Defender risk triggers & zero bloat controls across all windows/*.cs
        for forbidden in ("SetWindowsHookEx", "Process.Start", "DataGridView", "System.Windows.Automation", "[STAThread]"):
            self.assertNotIn(forbidden, self.src, f"Forbidden token {forbidden!r} found in windows/*.cs")

        # 2. Dedicated STA thread (never StaWorker) + headless guard + async Shell_TrayWnd wait
        for tok in (
            't.Name = "SkyDesk-TrayUI";',
            "t.SetApartmentState(ApartmentState.STA);",
            "CanHostTrayUi()",
            "Program.SelfSid == 0",
            "Environment.UserInteractive",
            "Win32.GetProcessWindowStation()",
            '"WinSta0"',
            '"Shell_TrayWnd"',
            '"GITHUB_ACTIONS"',
            '"SKYDESK_NO_TRAY"',
        ):
            with self.subTest(tray_guard=tok):
                self.assertIn(tok, tray_src)

        # 3. GDI HICON leak guard: Clone() + finally DestroyIcon()
        m_icon = re.search(r"private static Icon CreateOwnedIconFromBitmap\(Bitmap bmp\)\s*\{.*?\n        \}", tray_src, re.DOTALL)
        self.assertIsNotNone(m_icon, "CreateOwnedIconFromBitmap missing")
        icon_body = m_icon.group(0)
        self.assertIn("Icon.FromHandle(hIcon)", icon_body)
        self.assertIn("(Icon)tmp.Clone()", icon_body)
        self.assertIn("finally", icon_body)
        self.assertIn("Win32.DestroyIcon(hIcon)", icon_body)

        # 4. 4 visual states, WDA_EXCLUDEFROMCAPTURE ON by default, DWM Fluent 2 Glass & Per-Monitor DPI
        for tok in (
            "STATE_IDLE = 0",
            "STATE_ACTIVE = 1",
            "STATE_PAUSED = 2",
            "STATE_READONLY = 3",
            "WDA_EXCLUDEFROMCAPTURE = 0x00000011u",
            "if (!_allowCapture)",
            "Win32.SetWindowDisplayAffinity(Handle, TrayUi.WDA_EXCLUDEFROMCAPTURE)",
            "Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, 4)",
            "Win32.DwmSetWindowAttribute(Handle, 19, ref dark, 4)",
            "AutoScaleMode = AutoScaleMode.None;",
            "WM_DPICHANGED = 0x02E0u",
            "Win32.GetDpiForWindow(hwnd)",
            "ApplyDpiLayout(",
            "GraphicsUnit.Pixel",
            "PixelFormat.Format32bppPArgb",
            "TextRenderingHint.AntiAliasGridFit",
        ):
            with self.subTest(ui_tok=tok):
                self.assertIn(tok, tray_src)

        # 5. Ghost-free shutdown: WM_CANCELMODE + WM_TRAY_QUIT + WM_ENDSESSION + Visible=false before Dispose
        for tok in (
            "WM_CANCELMODE = 0x001Fu",
            "WM_ENDSESSION = 0x0016u",
            "WM_TRAY_QUIT = 0x8003u",
            "WM_TRAY_SHOW = 0x8002u",
            "_notifyIcon.Visible = false;",
            "_notifyIcon.Dispose();",
            "Application.ExitThread();",
            "TrayUi.StopAndJoin(1500);",
        ):
            self.assertIn(tok, self.src, f"Missing shutdown guard {tok!r}")
        vis_idx = tray_src.find("_notifyIcon.Visible = false;")
        disp_idx = tray_src.find("_notifyIcon.Dispose();")
        self.assertTrue(0 <= vis_idx < disp_idx, "_notifyIcon.Visible = false must precede _notifyIcon.Dispose()")

        # 6. Lock-free 64-slot ActionLogRing with zero secrets
        for tok in ("RING_SIZE = 64", "RING_MASK = 63", "SanitizeTag(", "Interlocked.Increment(ref _writeSeq)", "Interlocked.Exchange(ref _clearedSeq"):
            self.assertIn(tok, tray_src)
        self.assertNotIn('req["text"]', tray_src)
        self.assertNotIn('req["token"]', tray_src)

        # 7. Fail-closed _uiPaused & _uiReadOnly in Program.cs + InputSend.cs; zero TCP unpause/unlock
        for tok in (
            'args[i] == "--tray"',
            'args[i] == "--no-tray"',
            'args[i] == "--tray-allow-capture"',
            "private static volatile bool _uiPaused = false;",
            "private static volatile bool _uiReadOnly = false;",
            'resp["paused"] = _uiPaused;',
            'resp["read_only"] = _uiReadOnly;',
            'resp["tray"] = TrayUi.IsEnabled;',
            'Fail(resp, "read_only_mode"',
            "IsReadOnlyBlockedAction(",
            "OnHardwareKillSwitchTriggered()",
            "TrayUi.NotifyExistingInstanceShow(_port)",
        ):
            self.assertIn(tok, prog_src, f"Missing {tok!r} in Program.cs")
        self.assertNotIn('case "unpause":', prog_src)
        self.assertNotIn('case "resume":', prog_src)
        self.assertNotIn('case "unlock":', prog_src)
        self.assertIn("if (Program.IsUiPaused)", input_src)
        self.assertIn("Program.OnHardwareKillSwitchTriggered();", input_src)

        # 8. P/Invokes present in WindowManager.cs + TrayUi.cs packaged in setup.py & ci.yml
        for pinv in ("DestroyIcon(", "FindWindow(", "GetProcessWindowStation(", "DwmSetWindowAttribute(", "GetDpiForWindow(", "SetWindowDisplayAffinity(", "MonitorFromWindow("):
            self.assertIn(pinv, win_src, f"Missing P/Invoke {pinv!r} in WindowManager.cs")
        self.assertIn('"TrayUi.cs"', setup_src)
        self.assertIn("win_ssh_gui/data/windows/TrayUi.cs", ci_src)
        self.assertIn("262144", ci_src)

        # 9. Wave 3 audit hardening invariants (P0-1, P1-1..P1-5, P2-1..P2-6)
        uia_src = self.cs_files["UiaTree.cs"]
        # P0-1: click_uia pattern path checks IsUiReadOnly inside _inputLock; coord fallback re-checks _uiPaused/_uiReadOnly; MouseClick/MouseScroll check kill-switch
        self.assertIn("Program.IsUiReadOnly", uia_src)
        self.assertIn('abortCode = "read_only_mode"', uia_src)
        self.assertIn('else if (patEx.PatAbortCode == "read_only_mode") resp["read_only"] = true;', prog_src)
        click_uia_lock_idx = prog_src.find("Monitor.Enter(_inputLock, ref lockTaken);")
        self.assertGreater(click_uia_lock_idx, 0)
        click_uia_post_lock = prog_src[click_uia_lock_idx:click_uia_lock_idx + 1200]
        self.assertIn("if (_uiPaused)", click_uia_post_lock)
        self.assertIn("if (_uiReadOnly)", click_uia_post_lock)
        self.assertIn("SleepInterruptible(55);", input_src)
        self.assertIn("Program.IsPausedByHwKill", input_src)

        # P1-1: preserve_user_focus guarded by !_uiPaused && !_uiReadOnly at entry and inside finally lock
        self.assertIn('GetBool(req, "preserve_user_focus") && !_uiPaused && !_uiReadOnly', prog_src)
        finally_idx = prog_src.find("if (preserveFocus && savedUserFg != IntPtr.Zero && !_uiPaused && !_uiReadOnly")
        self.assertGreater(finally_idx, 0)
        self.assertIn("if (!_uiPaused && !_uiReadOnly)", prog_src[finally_idx:finally_idx + 700])

        # P1-2, P1-3, P1-4, P1-5, P2-1..P2-6 in TrayUi.cs
        for tok in (
            "HWND_STOPPED = -1L",
            "Interlocked.Exchange(ref _trayMsgHwndRaw, HWND_STOPPED)",
            "Interlocked.CompareExchange(ref _trayMsgHwndRaw, h, 0L)",
            "protected override void Dispose(bool disposing)",
            "ControlPanelForm p = _panel;",
            "Win32.PostMessage(_msgWin.Handle, TrayUi.WM_TRAY_QUIT",
            "catch (InvalidOperationException)",
            "sawUnpublished",
            "_panelHwndRaw",
            "GetTargetMonitorDpiSafe(",
            "Win32.SelfRid >= 0x3000",
        ):
            with self.subTest(audit_fix=tok):
                self.assertIn(tok, tray_src)
        # P1-5: ControlPanelForm.Dispose must call base.Dispose(disposing) BEFORE DisposeFonts()
        cf_idx = tray_src.find("internal sealed class ControlPanelForm")
        cf_disp_idx = tray_src.find("protected override void Dispose(bool disposing)", cf_idx)
        cf_disp = tray_src[cf_disp_idx:cf_disp_idx + 900]
        self.assertTrue(0 < cf_disp.find("base.Dispose(disposing);") < cf_disp.find("DisposeFonts();"))

    def test_v510_fluent2_glass_themes_and_win10_win11_invariants(self):
        tray_src = self.cs_files["TrayUi.cs"]
        win_src = self.cs_files["WindowManager.cs"]

        # 1. Accurate OS build detection via ntdll!RtlGetVersion (never Environment.OSVersion.Version)
        self.assertNotIn("Environment.OSVersion", self.src, "Must use RtlGetVersion instead of manifest-shimmed Environment.OSVersion")
        for tok in (
            '[DllImport("ntdll.dll")] public static extern int RtlGetVersion(ref RTL_OSVERSIONINFOW v);',
            "public struct RTL_OSVERSIONINFOW",
            "public static uint GetWindowsBuildNumber()",
            "DWMWA_USE_IMMERSIVE_DARK_MODE = 20",
            "DWMWA_WINDOW_CORNER_PREFERENCE = 33",
            "DWMWA_BORDER_COLOR = 34",
            "DWMWA_SYSTEMBACKDROP_TYPE = 38",
            "DwmExtendFrameIntoClientArea(",
            "ReleaseCapture(",
        ):
            with self.subTest(win_tok=tok):
                self.assertIn(tok, win_src)

        # 2. Win11 (22000+ / 22621+ Acrylic + Mica fallback) & Win10 graceful fallback + env test flag
        for tok in (
            "SKYDESK_TRAY_WIN10_FALLBACK",
            "Win32.GetWindowsBuildNumber()",
            "_isWin11 = (_osBuild >= 22000u);",
            "if (_osBuild >= 22621u)",
            "Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, 4)",
            "Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_BORDER_COLOR, ref borderCol, 4)",
            "Win32.DwmExtendFrameIntoClientArea(Handle, ref margins)",
            "Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref acrylic, 4)",
            "Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref mica, 4)",
            "UpdateWin10Region()",
            "0x00020000",  # CS_DROPSHADOW on Win10
        ):
            with self.subTest(dwm_tok=tok):
                self.assertIn(tok, tray_src)

        # 3. Dark & Light TrayTheme auto-detection from AppsUseLightTheme + instant header toggle + frameless Fluent 2 UI
        for tok in (
            "class TrayTheme",
            "AppsUseLightTheme",
            "DetectSystemDarkTheme()",
            "public static readonly TrayTheme Dark",
            "public static readonly TrayTheme Light",
            "HIT_THEME",
            "DrawThemeToggleButton(",
            "_ctx.IsDarkTheme = !_ctx.IsDarkTheme;",
            "FormBorderStyle = FormBorderStyle.None;",
            "Win32.ReleaseCapture();",
            "WM_NCLBUTTONDOWN",
            "WM_ERASEBKGND",
            "DrawBrandLogo(",
            "DrawStatusPill(",
            "DrawModeSwitcher(",
            "DrawSegmentedRow(",
            "DrawActivityFeed(",
            '"Segoe UI Variable Display"',
            '"Segoe UI Variable Text"',
            '"Cascadia Mono"',
            "_surface.Ensure(w, h);",
            "Win32.BitBlt(hdc, 0, 0, w, h, _surface.Hdc",
            "_surface.Dispose();",
        ):
            with self.subTest(fluent_tok=tok):
                self.assertIn(tok, tray_src)

    def test_v510_two_tab_layout_and_telemetry_invariants(self):
        tray_src = self.cs_files["TrayUi.cs"]

        # 1. Lock-free run burst grouping (>= 15s idle gap), blocked & view counters in ActionLogRing (zero secrets)
        for tok in (
            "public readonly int RunId;",
            "public readonly bool IsBlocked;",
            "RUN_GAP_MS = 15000L",
            "NextRunId(",
            "Interlocked.CompareExchange(ref _runState",
            "IsMetaAction(",
            "IsBlockedError(",
            "_statScreenViews",
            "_statBlocked",
            "_clearGen",
            "StartUtcTicks",
            'safeAct == "click" || safeAct == "click_uia" || safeAct == "drag" || safeAct == "scroll"',
            'safeAct == "key" || safeAct == "type"',
            'safeAct == "shot" || safeAct == "uia"',
        ):
            with self.subTest(ring_tok=tok):
                self.assertIn(tok, tray_src)

        # 2. 2-tab switcher (Overview | Connect), unified 3-mode switcher, First Run card, Sparkline, Run History, Guided Connect, ? Help + Motion Preview
        for tok in (
            "HIT_TAB_0",
            "HIT_TAB_1",
            "HIT_HELP",
            "SPARK_MAX_POINTS = 24",
            "DrawTabSwitcher(",
            '"Overview"',
            '"Connect"',
            "DrawModeSwitcher(",
            '"Control", "Watch only", "Stop"',
            "DrawSummaryAndSparklineCard(",
            "FirstRunSteps",
            "LinearGradientBrush",
            "DrawRunHistoryCard(",
            '"Run History"',
            "FormatHumanAction(",
            "DrawGuidedConnectCard(",
            '"1. App"',
            '"2. Tool set"',
            '"3. Motion"',
            '"4. Config"',
            "DrawCompactBridgeCard(",
            '"Copy diagnostics"',
            "DrawHelpOverlay(",
            "DrawMotionPreviewCanvas(",
            "GetDynamicHintText(",
            '"Stop SkyDesk"',
        ):
            with self.subTest(tab_tok=tok):
                self.assertIn(tok, tray_src)

        # 3. HitTest isolates Help vs Overview vs Connect controls so hidden regions cannot be clicked
        m_hit = re.search(r"private int HitTest\(Point pt\)\s*\{.*?\n        \}", tray_src, re.DOTALL)
        self.assertIsNotNone(m_hit, "HitTest method not found")
        hit_body = m_hit.group(0)
        self.assertIn("if (_showHelp)", hit_body)
        self.assertIn("if (_ctx.ActiveTab == 0)", hit_body)
        self.assertIn("HIT_TAB_0", hit_body)
        self.assertIn("HIT_TAB_1", hit_body)
        self.assertIn("HIT_MODE_BASE", hit_body)
        self.assertIn("HIT_COPY_MCP", hit_body)
        self.assertIn("HIT_MOTION_BASE", hit_body)

    def test_v510_review_p0_p1_p2_and_defender_safety_invariants(self):
        tray_src = self.cs_files["TrayUi.cs"]
        prog_src = self.cs_files["Program.cs"]
        input_src = self.cs_files["InputSend.cs"]
        human_src = self.cs_files["HumanInput.cs"]
        win_src = self.cs_files["WindowManager.cs"]

        # 1. Defender / WDA safety bans: zero ToolTip, zero HKCU\...\Run autostart, zero Startup .lnk, zero irm | iex
        for forbidden in (
            "new ToolTip",
            "System.Windows.Forms.ToolTip",
            "CurrentVersion\\Run",
            "CurrentVersion\\\\Run",
            "WScript.Shell",
            "irm ",
            "| iex",
        ):
            self.assertNotIn(forbidden, self.src, f"Forbidden Defender/WDA pattern {forbidden!r} found in windows/*.cs")

        # 2. P0-1: CheckMutatingAllowed prevents in-flight Read-Only bypass across InputSend, HumanInput, Program
        m_cma = re.search(r"public static void CheckMutatingAllowed\(\)\s*\{.*?\n        \}", input_src, re.DOTALL)
        self.assertIsNotNone(m_cma, "CheckMutatingAllowed missing in InputSend.cs")
        self.assertIn("CheckHardwareKillSwitch();", m_cma.group(0))
        self.assertIn("if (Program.IsUiReadOnly)", m_cma.group(0))
        self.assertIn('"read_only_mode"', m_cma.group(0))
        for fn in ("MouseClick", "MouseDrag", "MouseScroll", "SendUnicodeText"):
            m_fn = re.search(rf"public static void {fn}\([^)]+\)\s*\{{.*?\n        \}}", input_src, re.DOTALL)
            self.assertIsNotNone(m_fn, f"Missing {fn}")
            self.assertIn("CheckMutatingAllowed();", m_fn.group(0), f"{fn} must call CheckMutatingAllowed()")
        for fn in ("MoveCursor", "Approach", "ClickAtCurrent", "DragFromCurrent", "ScrollAtCurrent", "TypeText", "SendVkCombo"):
            m_fn = re.search(rf"(?:public|private) static void {fn}\([^)]+\)\s*\{{.*?\n        \}}", human_src, re.DOTALL)
            self.assertIsNotNone(m_fn, f"Missing {fn} in HumanInput.cs")
            self.assertIn("Win32.CheckMutatingAllowed();", m_fn.group(0), f"HumanInput.{fn} must call CheckMutatingAllowed()")
        self.assertIn('else if (aex.ErrorCode == "read_only_mode") { resp["read_only"] = true; }', prog_src)

        # 3. P1-1..P1-7 & Helium/Neon lifecycle fixes
        for tok in (
            "Application.ThreadException += OnTrayThreadException;",
            "ClientSize.Width <= 1 || ClientSize.Height <= 1",
            "if (w < 1f) w = 1f;",
            "RegisterWindowMessage(\"TaskbarCreated\")",
            "OnTaskbarCreated()",
            "ShowInTaskbar = false;",
            "MinimizeBox = false;",
            "AllowSetForegroundWindow(unchecked((int)pid))",
            "ShowAlreadyRunningHeadlessNotice(",
            "MouseButtons.Middle",
            "if (!Program.IsRunning || TrayUi.IsStopRequested)",
            "if (WindowState == FormWindowState.Minimized) return;",
            "if (!IsDisposed) Invalidate();",
            "public static bool BeginAction(string action)",
            "g.Clear(_isWin11 ? Color.FromArgb(0, 0, 0, 0) : TrayTheme.Opaque(t.BaseGlass));",
            "g.MeasureString(txt, font, int.MaxValue, mf).Width",
            "0xFF526071u",
            "\"--human\"",
            "\"--token-file\"",
            "IsUvxAvailable()",
            "OpenConfigFolderSafe(",
            "WingetUvInstallCmd",
        ):
            with self.subTest(fix_tok=tok):
                self.assertIn(tok, tray_src)

        # DoubleClick must NOT be subscribed alongside MouseClick (causes open/close flicker)
        self.assertNotIn("_notifyIcon.DoubleClick", tray_src)

        # P1-2: ControlPanelForm.Dispose order (_refreshTimer & Region=null BEFORE base.Dispose; _surface, _win10Region, fonts AFTER)
        cf_idx = tray_src.find("internal sealed class ControlPanelForm")
        cf_disp_idx = tray_src.find("protected override void Dispose(bool disposing)", cf_idx)
        cf_disp = tray_src[cf_disp_idx:cf_disp_idx + 900]
        base_pos = cf_disp.find("base.Dispose(disposing);")
        self.assertTrue(0 < cf_disp.find("_refreshTimer.Stop()") < base_pos)
        self.assertTrue(0 < cf_disp.find("Region = null;") < base_pos)
        self.assertTrue(base_pos < cf_disp.find("_surface.Dispose();"))
        self.assertTrue(base_pos < cf_disp.find("_win10Region.Dispose();"))
        self.assertTrue(base_pos < cf_disp.find("DisposeFonts();"))

        # P1-7: PrivateUsage / PROCESS_MEMORY_COUNTERS_EX / GetSelfPrivateRamMb
        for tok in ("PROCESS_MEMORY_COUNTERS_EX", "PrivateUsage", "GetSelfPrivateRamMb()", "RegisterWindowMessage(", "SHOpenFolderAndSelectItems("):
            self.assertIn(tok, win_src)
        self.assertIn("Win32.GetSelfPrivateRamMb()", tray_src)
        self.assertIn('resp["ram_mb"] = Win32.GetSelfPrivateRamMb();', self.cs_files["Program.cs"])

        # Single InstalledFontCollection call in ControlPanelForm static ctor
        self.assertEqual(tray_src.count("new InstalledFontCollection()"), 1)

    def test_v520_launch_createprocessw_and_ci_hardening_invariants(self):
        prog_src = self.cs_files["Program.cs"]
        win_src = self.cs_files["WindowManager.cs"]
        ci_src = (REPO_ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")

        # 1. launch uses native CreateProcessW (never Process.Start / cmd / powershell) and enforces CheckMutatingAllowed
        self.assertIn("CreateProcessW(", win_src)
        self.assertIn("public static void LaunchProcess(", win_src)
        self.assertNotIn("Process.Start", self.src)
        m_launch = re.search(r'case "launch":(.*?)case "batch":', prog_src, re.DOTALL)
        self.assertIsNotNone(m_launch, 'Missing case "launch": in Program.cs')
        launch_body = m_launch.group(1)
        self.assertIn("Win32.CheckMutatingAllowed();", launch_body)
        self.assertIn("Win32.LaunchProcess(", launch_body)
        self.assertIn("AttachPostAction(req, resp, batchDepth);", launch_body)

        # 2. CI enforces 256 KB cap, Python 3.11-3.13 matrix, macOS unit test job, 2 clean profiles + aliases + Codex server/discover -32601
        self.assertIn("262144", ci_src)
        self.assertIn("'3.13'", ci_src)
        macos_ci_src = (REPO_ROOT / ".github" / "workflows" / "macos.yml").read_text(encoding="utf-8")
        self.assertIn("macos-latest", macos_ci_src)
        self.assertIn('"--profile", "full"', ci_src)
        self.assertIn('"--allow-launch"', ci_src)
        self.assertIn('"server/discover"', ci_src)
        for alias in ('"core"', '"frontier"', '"local-sgr"', '"realtime"'):
            self.assertIn(alias, ci_src)

        # 3. Settings Auto-start label fits cleanly in 276px box without truncation
        self.assertIn('Starts on AI connect (use skydesk init)', self.cs_files["TrayUi.cs"])

    def test_v521_security_selfpid_unc_lolbins_takeover_and_tray_toolset_invariants(self):
        win_src = self.cs_files["WindowManager.cs"]
        prog_src = self.cs_files["Program.cs"]
        tray_src = self.cs_files["TrayUi.cs"]

        # 1. Hard-block UNC paths & 13 LOLBins (with and without .exe) in WindowManager.cs before any FS lookup
        for tok in (
            "BlockedLaunchLolBins",
            "IsUncPath(",
            "ExtractExeBasename(",
            "CheckLaunchPolicy(",
            '"launch_blocked"',
            "UNC paths are blocked in launch",
            "UNC paths are blocked in working_dir",
        ):
            with self.subTest(launch_policy=tok):
                self.assertIn(tok, win_src)
        for lolbin in (
            "powershell", "powershell.exe", "pwsh", "pwsh.exe",
            "cmd", "cmd.exe", "mshta", "mshta.exe",
            "wscript", "wscript.exe", "cscript", "cscript.exe",
            "regsvr32", "regsvr32.exe", "rundll32", "rundll32.exe",
            "certutil", "certutil.exe", "bitsadmin", "bitsadmin.exe",
            "msiexec", "msiexec.exe", "schtasks", "schtasks.exe",
            "wmic", "wmic.exe",
        ):
            with self.subTest(lolbin=lolbin):
                self.assertIn(f'"{lolbin}"', win_src)

        # 2. Block SelfPid in CheckTargetWindowAccess & focus + filter SelfPid out of EnumerateTopLevelWindows
        for tok in (
            "if (pid != 0u && pid == unchecked((uint)Program.SelfPid))",
            '"target_self_blocked"',
            "if (pid == unchecked((uint)Program.SelfPid)) return true;",
            "if (pid != unchecked((uint)Program.SelfPid))",
        ):
            with self.subTest(selfpid=tok):
                self.assertIn(tok, win_src)
        self.assertIn("targetWin.Pid == unchecked((uint)CurPid)", prog_src)
        self.assertIn('"target_self_blocked"', prog_src)

        # 3. Mouse Takeover Latch: 15.0s armed window + separate _mutatingInFlightOps so read-only ops never disarm
        for tok in (
            "TAKEOVER_WINDOW_TICKS = 15000L",
            "_mutatingInFlightOps",
            "MutatingInFlightOps",
            'act == "launch"',
            'case "launch": return !string.IsNullOrEmpty(e.Detail) ? ("launch " + e.Detail) : "Launch app";',
            'err == "target_self_blocked"',
            'err == "launch_blocked"',
            'case "target_self_blocked": return "Blocked: own panel";',
            'case "launch_blocked": return "Blocked: launch policy";',
        ):
            with self.subTest(takeover_or_launch=tok):
                self.assertIn(tok, tray_src)
        self.assertIn('action == "launch"', prog_src)
        self.assertIn("Win32.ExtractExeBasename(", prog_src)

        # 4. Watch only blocks clipboard(mode="get") AND shutdown respects locked / _uiPaused / _uiReadOnly
        m_ro = re.search(r"private static bool IsReadOnlyBlockedAction\(.*?\n        \}", prog_src, re.DOTALL)
        self.assertIsNotNone(m_ro, "IsReadOnlyBlockedAction missing in Program.cs")
        ro_body = m_ro.group(0)
        self.assertIn('if (action == "shutdown") return true;', ro_body)
        self.assertNotIn('mode == "get") return false;', ro_body)

        disp_start = prog_src.find("private static Dictionary<string, object> Dispatch(")
        self.assertGreaterEqual(disp_start, 0, "Dispatch missing in Program.cs")
        disp_body = prog_src[disp_start:disp_start + 3500]
        shut_idx = disp_body.find('if (action == "shutdown")')
        lock_idx = disp_body.find("if (locked &&")
        pause_idx = disp_body.find('if ((isMutating || action == "shutdown") && _uiPaused)')
        ro_idx = disp_body.find("if (_uiReadOnly && IsReadOnlyBlockedAction(")
        self.assertTrue(0 < lock_idx < pause_idx < ro_idx < shut_idx, "shutdown must be gated AFTER locked, _uiPaused, and _uiReadOnly checks")

        # 5. TrayUi.cs 2. Tool set simplified cleanly to Default | Full | Fast (matching CLI & README 100%)
        for tok in (
            'public static readonly string[] Profiles = new string[] { "default", "full", "fast" };',
            'public static readonly string[] ProfileLabels = new string[] { "Default", "Full", "Fast" };',
            'public string Profile = "default";',
            'if (profile == "full") { args.Add("--profile"); args.Add("full"); }',
            'else if (profile == "fast") { args.Add("--fast"); }',
        ):
            with self.subTest(tray_profile=tok):
                self.assertIn(tok, tray_src)


if __name__ == "__main__":
    unittest.main()
