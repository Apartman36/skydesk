using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace WinSshGui
{
    internal static partial class Program
    {
        private const string VERSION = "5.2.1";
        private const int MAX_BATCH_STEPS = 100;
        private const int MAX_BATCH_WAIT_STEP_MS = 15000;
        private const int MAX_BATCH_WAIT_TOTAL_MS = 60000;
        private const int MAX_CONCURRENT_CLIENTS = 32;
        private const int AUTH_DEADLINE_MS = 12000;
        private const int READ_DEADLINE_MS = 15000;
        private const int KEEP_ALIVE_IDLE_MS = 300000;
        private static int _port = 18799;
        private static string _tokP;
        private static volatile bool _running = true;
        private static volatile bool _uiPaused = false;
        private static volatile bool _pausedByHwKill = false;
        private static volatile bool _uiReadOnly = false;
        private static volatile TcpListener _listener;
        private static int _actCli = 0;
        private static readonly SemaphoreSlim _cSlots = new SemaphoreSlim(MAX_CONCURRENT_CLIENTS, MAX_CONCURRENT_CLIENTS);
        private static readonly object _inputLock = new object();
        private static long _mutationSeq = 0;
        private static readonly string[] BatchShotKeys = new string[] { "image", "frame_hash", "unchanged", "blank_frame", "uniform_frame", "diff_bbox", "diff_changed_ratio", "redacted_passwords", "redact_incomplete", "annotated", "annotation_id", "captured_window" };
        private static readonly string[] BatchCopyKeys = new string[] { "image", "frame_hash", "unchanged", "blank_frame", "uniform_frame", "diff_bbox", "diff_changed_ratio", "redacted_passwords", "redact_incomplete", "annotated", "annotation_id", "captured_window", "pattern_used", "pattern_fallback", "timed_out", "match", "warning", "pid", "exe" };
        private static readonly int CurPid;
        private static readonly int CurSid;

        internal static string AppVersion { get { return VERSION; } }
        internal static int Port { get { return _port; } }
        internal static string TokenPath { get { return _tokP ?? ""; } }
        internal static bool IsRunning { get { return _running; } }
        internal static int SelfPid { get { return CurPid; } }
        internal static int SelfSid { get { return CurSid; } }
        internal static int ActiveClientCount { get { return Interlocked.CompareExchange(ref _actCli, 0, 0); } }
        internal static bool IsUiPaused { get { return _uiPaused; } }
        internal static bool IsPausedByHwKill { get { return _pausedByHwKill; } }
        internal static bool IsUiReadOnly { get { return _uiReadOnly; } }
        internal static bool IsDesktopLockedSafe() { return IsLocked(); }

        internal static void SetUiPaused(bool paused, bool byHwKill)
        {
            if (paused)
            {
                _pausedByHwKill = byHwKill;
                _uiPaused = true;
            }
            else
            {
                _uiPaused = false;
                _pausedByHwKill = false;
            }
            TrayUi.RecordAction(paused ? (byHwKill ? "hw_kill_pause" : "tray_pause") : "tray_resume", 0, true, null);
            TrayUi.NotifyStateChanged();
        }

        internal static void SetUiReadOnly(bool readOnly)
        {
            _uiReadOnly = readOnly;
            TrayUi.RecordAction(readOnly ? "tray_readonly_on" : "tray_readonly_off", 0, true, null);
            TrayUi.NotifyStateChanged();
        }

        internal static void OnHardwareKillSwitchTriggered()
        {
            if (TrayUi.IsEnabled && !_uiPaused)
            {
                _pausedByHwKill = true;
                _uiPaused = true;
                TrayUi.RecordAction("hw_kill_pause", 0, true, null);
                TrayUi.NotifyStateChanged();
            }
        }

        internal static void RequestShutdownFromUi()
        {
            _running = false;
            StopListenerSafe();
        }

        static Program()
        {
            ImageCodecInfo[] encs = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < encs.Length; i++)
            {
                if (encs[i].FormatID == ImageFormat.Jpeg.Guid) { JpgEnc = encs[i]; break; }
            }

            VkMap = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
            string vkSpec =
                "0D:enter,return|1B:esc,escape|09:tab|08:backspace,back|2E:delete,del|2D:insert,ins|20:space|" +
                "2C:printscreen,prtsc,snapshot|26:up|28:down|25:left|27:right|24:home|23:end|" +
                "21:pgup,pageup,page_up|22:pgdn,pagedown,page_down|14:capslock,caps|90:numlock|91:scrolllock|13:pause,break|" +
                "11:ctrl,control|A2:lctrl|A3:rctrl|12:alt|A4:lalt|A5:ralt|10:shift|A0:lshift|A1:rshift|" +
                "5B:win,lwin|5C:rwin|5D:apps,menu,contextmenu|6A:multiply|6B:add|6D:subtract|6E:decimal|6F:divide|" +
                "AD:volumemute|AE:volumedown|AF:volumeup|B0:medianext|B1:mediaprev|B2:mediastop|B3:mediaplaypause|" +
                "A6:browserback|A7:browserforward|A8:browserrefresh|BE:.|BF:/|BD:-|BB:plus,+,=|BA:;|DE:'|DB:[|DD:]|DC:\\|C0:`";
            foreach (string grp in vkSpec.Split('|'))
            {
                ushort code = ushort.Parse(grp.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                foreach (string nm in grp.Substring(3).Split(',')) VkMap[nm] = code;
            }
            VkMap[","] = 0xBC;

            InteractiveControlTypeIds = new Dictionary<int, string>();
            string[] ctNames = "Button,CheckBox,ComboBox,Edit,Hyperlink,ListItem,MenuItem,RadioButton,Slider,Spinner,TabItem,Text,TreeItem,DataItem,Document,SplitButton,HeaderItem".Split(',');
            int[] ctIds = new int[] { 50000, 50002, 50003, 50004, 50005, 50007, 50011, 50013, 50015, 50016, 50019, 50020, 50024, 50029, 50030, 50031, 50035 };
            for (int i = 0; i < ctNames.Length; i++) InteractiveControlTypeIds[ctIds[i]] = ctNames[i];

            LeafControlTypeIds = new HashSet<int>(new int[] { 50000, 50002, 50004, 50005, 50006, 50012, 50013, 50014, 50015, 50020, 50038 });

            using (Process me = Process.GetCurrentProcess())
            {
                CurPid = me.Id;
                int fallbackSid = me.SessionId;
                try
                {
                    uint sid;
                    CurSid = Win32.ProcessIdToSessionId(unchecked((uint)CurPid), out sid) ? unchecked((int)sid) : fallbackSid;
                }
                catch (Exception) { CurSid = fallbackSid; }
            }
        }

        [MTAThread]
        public static void Main(string[] args)
        {
            Win32.InitProcessDpiAwareness();
            int minW, minIo;
            ThreadPool.GetMinThreads(out minW, out minIo);
            ThreadPool.SetMinThreads(Math.Max(minW, 32), Math.Max(minIo, 32));

            string sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
            _tokP = Path.Combine(sshDir, "win-ssh-gui.token");
            bool hasTokenArg = false;

            bool? trayArg = null;
            bool trayAllowCapture = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--port" && i + 1 < args.Length)
                {
                    int parsed;
                    if (int.TryParse(args[++i], out parsed) && parsed >= 1 && parsed <= 65535) _port = parsed;
                }
                else if (args[i] == "--token-file" && i + 1 < args.Length)
                {
                    _tokP = args[++i];
                    hasTokenArg = true;
                }
                else if (args[i] == "--allow-v1")
                {
                    _allowV1 = true;
                }
                else if (args[i] == "--require-v2")
                {
                    _allowV1 = false;
                }
                else if (args[i] == "--tray")
                {
                    trayArg = true;
                }
                else if (args[i] == "--no-tray")
                {
                    trayArg = false;
                }
                else if (args[i] == "--tray-allow-capture")
                {
                    trayAllowCapture = true;
                }
            }
            bool manualLaunch = (args.Length == 0);
            if (manualLaunch && !hasTokenArg)
            {
                try
                {
                    string lad = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (!string.IsNullOrEmpty(lad))
                    {
                        string localTok = Path.Combine(Path.Combine(lad, "win-ssh-gui"), "win-ssh-gui.token");
                        if (File.Exists(localTok) || !File.Exists(_tokP)) _tokP = localTok;
                    }
                }
                catch (Exception) { }
            }
            bool trayRequested = trayArg.HasValue ? trayArg.Value : manualLaunch;

            bool createdNew;
            using (Mutex mutex = new Mutex(true, "Local\\WinSshGui-Listener-" + _port, out createdNew))
            {
                if (!createdNew)
                {
                    bool notified = trayRequested && TrayUi.NotifyExistingInstanceShow(_port);
                    if (!notified && manualLaunch && TrayUi.CanHostTrayUi())
                        TrayUi.ShowAlreadyRunningHeadlessNotice(_port);
                    return;
                }

                // Bind listening socket FIRST so port conflicts never touch or overwrite the token file
                TcpListener listener = new TcpListener(IPAddress.Loopback, _port);
                listener.Server.ExclusiveAddressUse = true;
                _listener = listener;
                listener.Start();

                try
                {
                    string tokDir = Path.GetDirectoryName(_tokP);
                    if (!string.IsNullOrEmpty(tokDir)) EnsureTokenDirectorySecure(tokDir);
                    EnsurePathSafeNoReparsePoints(_tokP);

                    string token = "";
                    if (File.Exists(_tokP))
                    {
                        HardenTokenAcl(_tokP);
                        token = File.ReadAllText(_tokP, Encoding.UTF8).Trim().TrimStart('\uFEFF');
                    }
                    if (string.IsNullOrEmpty(token) || token.Length < 16)
                    {
                        token = RandHex(24);
                        WriteTokenSecurely(_tokP, token);
                    }
                    _tokB = Utf8.GetBytes(token);
                }
                catch
                {
                    StopListenerSafe();
                    throw;
                }

                if (trayRequested) TrayUi.Start(_port, trayAllowCapture, manualLaunch);

                while (_running)
                {
                    TcpClient accepted;
                    try { accepted = listener.AcceptTcpClient(); }
                    catch (Exception)
                    {
                        if (!_running) break;
                        Thread.Sleep(50);
                        continue;
                    }

                    if (!_cSlots.Wait(0))
                    {
                        try
                        {
                            accepted.NoDelay = true; accepted.SendTimeout = 200;
                            using (NetworkStream ns = accepted.GetStream())
                            {
                                byte[] msg = Utf8.GetBytes("{\"ok\":false,\"error_code\":\"server_busy\",\"error\":\"Server busy\"}\n");
                                ns.Write(msg, 0, msg.Length); ns.Flush();
                            }
                        }
                        catch (Exception) { }
                        finally { try { accepted.Close(); } catch (Exception) { } }
                        continue;
                    }

                    Interlocked.Increment(ref _actCli);
                    try { ThreadPool.QueueUserWorkItem(HandleClientWorker, accepted); }
                    catch (Exception)
                    {
                        try { accepted.Close(); } catch (Exception) { }
                        Interlocked.Decrement(ref _actCli);
                        _cSlots.Release();
                    }
                }

                StopListenerSafe();
                int shutdownWaitMs = 0;
                while (Interlocked.CompareExchange(ref _actCli, 0, 0) > 0 && shutdownWaitMs < 2000)
                {
                    Thread.Sleep(25);
                    shutdownWaitMs += 25;
                }
                TrayUi.StopAndJoin(1500);
                StaWorker.Stop();
                lock (_captureLock)
                {
                    _capSurface.Dispose();
                    _winSurface.Dispose();
                    _scanBuf = null;
                    _prevFrameBuf = null; _prevFrameW = 0; _prevFrameH = 0; _prevFrameStep = 0;
                    if (_bFont != null) { try { _bFont.Dispose(); } catch (Exception) { } _bFont = null; }
                }
            }
        }

        private static void StopListenerSafe()
        {
            TcpListener l = _listener;
            if (l != null)
            {
                try { l.Stop(); } catch (Exception) { }
            }
        }

        private static void HandleClientWorker(object state)
        {
            TcpClient client = (TcpClient)state;
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = AUTH_DEADLINE_MS;
                client.SendTimeout = 20000;
                JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
                BufferedLineReader reader = new BufferedLineReader();
                bool sessionAuthed = false, keepAlive = false;
                string pendingServerNonce = null;
                int challengeCount = 0, preAuthEmptyLines = 0;
                Stopwatch authSw = Stopwatch.StartNew();

                using (NetworkStream ns = client.GetStream())
                {
                    while (_running)
                    {
                        bool allowIdleClose = (keepAlive && sessionAuthed);
                        int idleTimeout, lineDeadline;
                        if (sessionAuthed)
                        {
                            idleTimeout = allowIdleClose ? KEEP_ALIVE_IDLE_MS : READ_DEADLINE_MS;
                            lineDeadline = READ_DEADLINE_MS;
                        }
                        else
                        {
                            int remAuth = AUTH_DEADLINE_MS - (int)authSw.ElapsedMilliseconds;
                            if (remAuth <= 0) { WriteRawJsonLine(ns, SerializeResponse(json, MakeFail("read_timeout", "Auth timeout"))); break; }
                            idleTimeout = remAuth;
                            lineDeadline = remAuth;
                        }
                        Dictionary<string, object> resp = null;
                        string rawJsonToWrite = null, action = "";
                        bool closeAfter = false;
                        try
                        {
                            string line = reader.ReadLine(ns, MAX_REQ_BYTES, idleTimeout, lineDeadline, allowIdleClose);
                            if (line == null) break;
                            if (string.IsNullOrWhiteSpace(line))
                            {
                                if (!sessionAuthed && ++preAuthEmptyLines > 32) { WriteRawJsonLine(ns, SerializeResponse(json, MakeFail("invalid_argument", "Too many empty lines"))); break; }
                                continue;
                            }
                            Dictionary<string, object> req;
                            try { req = json.Deserialize<Dictionary<string, object>>(line); }
                            catch (Exception jex) { resp = MakeFail("invalid_argument", "Invalid JSON: " + jex.Message); if (!keepAlive || !sessionAuthed) closeAfter = true; req = null; }
                            if (req == null && resp == null) { resp = MakeFail("invalid_argument", "Invalid JSON"); closeAfter = true; }
                            else if (req != null)
                            {
                                action = GetStr(req, "action", "").Trim().ToLowerInvariant();
                                if (GetBool(req, "keep_alive")) keepAlive = true;
                                if (action == "auth_challenge")
                                {
                                    string clientNonce = GetStr(req, "nonce", "").Trim();
                                    if (++challengeCount > 2 || clientNonce.Length < 16 || clientNonce.Length > 128) { resp = MakeFail("invalid_argument", "Invalid nonce"); closeAfter = true; }
                                    else
                                    {
                                        pendingServerNonce = RandHex(16);
                                        resp = new Dictionary<string, object> { {"ok", true}, {"action", "auth_challenge"}, {"protocol", 2}, {"proof", ComputeHmacHex(_tokB, "wsg-srv:" + clientNonce)}, {"server_nonce", pendingServerNonce} };
                                    }
                                }
                                else if (action == "auth")
                                {
                                    string expectedNonce = pendingServerNonce; pendingServerNonce = null;
                                    string cliProof = GetStr(req, "proof", "").Trim().ToLowerInvariant();
                                    if (!string.IsNullOrEmpty(expectedNonce) && !string.IsNullOrEmpty(cliProof) &&
                                        FixedTimeBytesEquals(Utf8.GetBytes(cliProof), Utf8.GetBytes(ComputeHmacHex(_tokB, "wsg-cli:" + expectedNonce))))
                                    {
                                        sessionAuthed = true; keepAlive = true;
                                        resp = new Dictionary<string, object> { { "ok", true }, { "action", "auth" }, { "authenticated", true }, { "protocol", 2 }, { "version", VERSION } };
                                    }
                                    else { resp = MakeFail("unauthorized", "Unauthorized"); closeAfter = true; }
                                }
                                else if (!sessionAuthed && !_allowV1) { resp = MakeFail("unauthorized", "v2 auth required"); closeAfter = true; }
                                else if (!sessionAuthed && (_tokB == null || !FixedTimeBytesEquals(Utf8.GetBytes(GetStr(req, "token", "")), _tokB))) { resp = MakeFail("unauthorized", "Unauthorized"); closeAfter = true; }
                                else
                                {
                                    if (keepAlive) sessionAuthed = true;
                                    string reqId = GetStr(req, "req_id", "").Trim();
                                    if (action != "shutdown" && reqId.Length > 0 && reqId.Length <= 128)
                                    {
                                        ReqDedupCache.Entry dedupEntry; string cachedJson;
                                        if (_reqDedup.TryBegin(reqId, out dedupEntry, out cachedJson)) rawJsonToWrite = MarkDeduplicatedJson(cachedJson);
                                        else
                                        {
                                            try
                                            {
                                                resp = Dispatch(req, 0); resp["req_id"] = reqId;
                                                rawJsonToWrite = SerializeResponse(json, resp);
                                                if (!IsMutatingAction(action) && rawJsonToWrite.Length * 2 > 65536)
                                                {
                                                    dedupEntry.LiveJson = rawJsonToWrite;
                                                    _reqDedup.Abort(dedupEntry);
                                                }
                                                else
                                                {
                                                    string cacheJson = (rawJsonToWrite.Length * 2 > 65536)
                                                        ? SerializeCompactDedupResponse(json, resp)
                                                        : rawJsonToWrite;
                                                    _reqDedup.Complete(dedupEntry, cacheJson);
                                                }
                                                dedupEntry = null;
                                            }
                                            finally { if (dedupEntry != null) _reqDedup.Abort(dedupEntry); }
                                        }
                                    }
                                    else { resp = Dispatch(req, 0); if (action == "shutdown") closeAfter = true; }
                                }
                            }
                        }
                        catch (AgentException aex) { resp = MakeFail(aex.ErrorCode, aex.Message); if (aex.ErrorCode == "request_too_large" || !keepAlive || !sessionAuthed) closeAfter = true; }
                        catch (TimeoutException tex) { resp = MakeFail("read_timeout", tex.Message); closeAfter = true; }
                        catch (InvalidDataException idex) { resp = MakeFail("truncated_request", idex.Message); closeAfter = true; }
                        catch (Exception ex) { resp = MakeFail("internal_error", ex.Message); if (!keepAlive || !sessionAuthed) closeAfter = true; }
                        if (rawJsonToWrite != null) WriteRawJsonLine(ns, rawJsonToWrite);
                        else if (resp != null) WriteRawJsonLine(ns, SerializeResponse(json, resp));
                        if (closeAfter || (!keepAlive && action != "auth_challenge")) break;
                    }
                }
            }
            catch (Exception) { }
            finally
            {
                try { client.Close(); } catch (Exception) { }
                Interlocked.Decrement(ref _actCli);
                _cSlots.Release();
                if (!_running) StopListenerSafe();
            }
        }

        private static bool IsMutatingAction(string action)
        {
            return IsTargetGuardedAction(action) || action == "focus" || action == "batch" || action == "clipboard" || action == "launch";
        }

        private static bool IsClipboardGet(string action, Dictionary<string, object> req)
        {
            if (action != "clipboard") return false;
            string m = req.ContainsKey("mode") ? GetStr(req, "mode", "").Trim().ToLowerInvariant() : (req.ContainsKey("text") ? "set" : "get");
            return m == "get";
        }

        private static bool IsReadOnlyBlockedAction(string action, Dictionary<string, object> req)
        {
            if (action == "shutdown") return true;
            if (!IsMutatingAction(action)) return false;
            if (action == "batch")
            {
                var stepsObj = req.ContainsKey("steps") ? req["steps"] as System.Collections.ArrayList : null;
                if (stepsObj != null && stepsObj.Count > 0)
                {
                    for (int i = 0; i < stepsObj.Count; i++)
                    {
                        var st = stepsObj[i] as Dictionary<string, object>;
                        if (st == null) return true;
                        string sa = GetStr(st, "action", "").Trim().ToLowerInvariant();
                        if (IsReadOnlyBlockedAction(sa, st)) return true;
                    }
                    return false;
                }
            }
            return true;
        }

        private static bool IsTargetGuardedAction(string action)
        {
            return action == "click" || action == "click_uia" || action == "drag" ||
                   action == "scroll" || action == "type" || action == "key" || action == "launch";
        }

        private static bool IsForegroundStale(IntPtr fgBefore, uint pidBefore, Dictionary<string, object> resp)
        {
            IntPtr fgNow = Win32.GetForegroundWindow();
            if (fgBefore != IntPtr.Zero && fgNow != fgBefore && Win32.GetWindowPid(fgNow) != pidBefore)
            {
                Fail(resp, "stale_element", "Window changed");
                return true;
            }
            return false;
        }

        private static int[] GetElRect(Dictionary<string, object> el)
        {
            object o; return (el != null && el.TryGetValue("rect", out o)) ? (o as int[]) : null;
        }

        private static void SendKeyOrHuman(ushort[] vks, HumanProfile hp, ref SplitMix64 rng)
        {
            if (hp != null) HumanInput.SendVkCombo(vks, hp, ref rng);
            else Win32.SendVkCombo(vks);
        }

        private static void SendKeyWithLayout(IntPtr fg, ushort[] vks, bool ensureEn, HumanProfile hp, ref SplitMix64 rng)
        {
            IntPtr layoutHwnd;
            IntPtr origHkl = Win32.PushEnLayout(fg, ensureEn, out layoutHwnd);
            try
            {
                SendKeyOrHuman(vks, hp, ref rng);
                if (origHkl != IntPtr.Zero)
                {
                    Thread.Sleep(25);
                    IntPtr r;
                    Win32.SendMessageTimeout(layoutHwnd, 0u /* WM_NULL */, IntPtr.Zero, IntPtr.Zero, 0x0002u, 100u, out r);
                }
            }
            finally { Win32.PopEnLayout(layoutHwnd, origHkl); }
        }

        private static void PauseOrSleep(HumanProfile hp, ref SplitMix64 rng, int ms)
        {
            if (hp != null) HumanInput.SleepPause(hp, ref rng, 0);
            else Win32.SleepInterruptible(ms);
        }

        private static bool CheckMutatingGuardrails(Dictionary<string, object> req, Dictionary<string, object> resp, int sid, bool act, Stopwatch sw)
        {
            string expectedLayout = GetStr(req, "expected_layout_hash", "").Trim();
            if (GetBool(req, "require_active_console") && !act)
            {
                Fail(resp, "inactive_session", "Inactive session");
                AttachSession(resp, sid, false); resp["exec_ms"] = sw.ElapsedMilliseconds;
                return false;
            }
            if (!string.IsNullOrEmpty(expectedLayout))
            {
                string currentLayout = ComputeLayoutHash();
                if (!string.Equals(expectedLayout, currentLayout, StringComparison.OrdinalIgnoreCase))
                {
                    Fail(resp, "stale_layout", "Layout changed");
                    resp["expected_layout_hash"] = expectedLayout; resp["layout_hash"] = currentLayout;
                    AttachSession(resp, sid, act); resp["exec_ms"] = sw.ElapsedMilliseconds;
                    return false;
                }
            }
            return true;
        }

        private static Dictionary<string, object> Dispatch(Dictionary<string, object> req, int batchDepth)
        {
            string action = GetStr(req, "action", "").Trim().ToLowerInvariant();
            req["action"] = action;
            if (action != "batch" && !(action == "click_uia" && batchDepth == 0) && IsMutatingAction(action))
            {
                lock (_inputLock) { return DispatchCore(req, batchDepth, action); }
            }
            return DispatchCore(req, batchDepth, action);
        }

        private static Dictionary<string, object> DispatchCore(Dictionary<string, object> req, int batchDepth, string action)
        {
            Stopwatch sw = Stopwatch.StartNew();
            bool locked = IsLocked();
            int sessionId; bool isActiveConsole;
            GetSessionState(out sessionId, out isActiveConsole);

            var resp = new Dictionary<string, object> { { "ok", true }, { "action", action }, { "locked", locked } };

            if (action == "ping")
            {
                IntPtr fg = Win32.GetForegroundWindow();
                resp["version"] = VERSION; resp["port"] = _port; resp["pid"] = CurPid;
                resp["ram_mb"] = Win32.GetSelfPrivateRamMb();
                resp["auth_v2_required"] = !_allowV1;
                resp["paused"] = _uiPaused;
                resp["read_only"] = _uiReadOnly;
                resp["tray"] = TrayUi.IsEnabled;
                AttachSession(resp, sessionId, isActiveConsole);
                resp["active_hwnd"] = fg.ToInt64();
                resp["active_window"] = Win32.GetWindowTitle(fg);
                resp["mutation_seq"] = Interlocked.Read(ref _mutationSeq);
                if (HungUiaWorkerCount > 0) resp["uia_degraded"] = true;
                resp["layout_hash"] = ComputeLayoutHash(); resp["exec_ms"] = sw.ElapsedMilliseconds;
                return resp;
            }
            bool isMutating = IsMutatingAction(action);
            if (locked && (isMutating || action == "shutdown" || action == "shot" || action == "uia" || action == "wait_for"))
            {
                Fail(resp, "locked", "Locked");
                AttachSession(resp, sessionId, isActiveConsole); resp["exec_ms"] = sw.ElapsedMilliseconds;
                if (batchDepth == 0) TrayUi.RecordAction(action, sw.ElapsedMilliseconds, false, "locked");
                return resp;
            }

            if ((isMutating || action == "shutdown") && _uiPaused)
            {
                Fail(resp, "user_interrupted", _pausedByHwKill ? "Paused (Ctrl+Alt+Pause/Backspace)" : "Paused from SkyDesk tray");
                resp["paused"] = true; resp["delta_px"] = 0; resp["threshold_px"] = 0;
                AttachSession(resp, sessionId, isActiveConsole); resp["exec_ms"] = sw.ElapsedMilliseconds;
                if (batchDepth == 0) TrayUi.RecordAction(action, sw.ElapsedMilliseconds, false, "user_interrupted");
                return resp;
            }

            if (_uiReadOnly && IsReadOnlyBlockedAction(action, req))
            {
                Fail(resp, "read_only_mode", "Read-only mode active in SkyDesk tray");
                resp["read_only"] = true;
                AttachSession(resp, sessionId, isActiveConsole); resp["exec_ms"] = sw.ElapsedMilliseconds;
                if (batchDepth == 0) TrayUi.RecordAction(action, sw.ElapsedMilliseconds, false, "read_only_mode");
                return resp;
            }

            if (action == "shutdown")
            {
                _running = false; resp["exec_ms"] = sw.ElapsedMilliseconds; return resp;
            }

            if (isMutating || action == "wait_for") Win32.SetThreadExecutionState(0x00000003u /* ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED */);

            if (isMutating && !(action == "click_uia" && batchDepth == 0))
            {
                if (!CheckMutatingGuardrails(req, resp, sessionId, isActiveConsole, sw))
                {
                    if (batchDepth == 0) TrayUi.RecordAction(action, sw.ElapsedMilliseconds, false, GetStr(resp, "error_code", ""));
                    return resp;
                }
            }

            string expectedLayout = GetStr(req, "expected_layout_hash", "").Trim();
            bool requireActiveConsole = GetBool(req, "require_active_console");
            bool preserveFocus = (batchDepth == 0 && isMutating && action != "focus" && GetBool(req, "preserve_user_focus") && !_uiPaused && !_uiReadOnly);
            IntPtr savedUserFg = preserveFocus ? Win32.GetForegroundWindow() : IntPtr.Zero;
            if (batchDepth == 0) Win32.HasExpCur = false;

            bool trayTracked = (batchDepth == 0) && TrayUi.BeginAction(action);
            string actionDetail = null;

            try
            {
                if (isMutating) Win32.CheckHardwareKillSwitch();
                switch (action)
                {
                    case "status":
                        resp["version"] = VERSION;
                        resp["paused"] = _uiPaused;
                        resp["read_only"] = _uiReadOnly;
                        resp["tray"] = TrayUi.IsEnabled;
                        if (HungUiaWorkerCount > 0) resp["uia_degraded"] = true;
                        AttachSession(resp, sessionId, isActiveConsole); resp["layout_hash"] = ComputeLayoutHash();
                        Dictionary<string, object> statusScreen = GetScreenInfo();
                        resp["screen"] = statusScreen;
                        resp["active_window_on_current_desktop"] = statusScreen["active_window_on_current_desktop"];
                        resp["monitors"] = GetMonitors();
                        var wins = new List<Dictionary<string, object>>();
                        List<WindowInfo> topWins = Win32.EnumerateTopLevelWindows(null, 30, true);
                        for (int wi = 0; wi < topWins.Count; wi++)
                        {
                            WindowInfo w = topWins[wi];
                            var wEntry = MakeFocusedDict(w, true);
                            Rectangle wRect;
                            if (Win32.TryGetWindowRect(w.Hwnd, out wRect))
                                wEntry["rect"] = new int[] { wRect.X, wRect.Y, wRect.Width, wRect.Height };
                            wins.Add(wEntry);
                        }
                        resp["windows"] = wins;
                        break;

                    case "shot":
                        Rectangle? shotRegion; string regionErr;
                        if (!TryParseRectArray(req, "region", out shotRegion, out regionErr))
                        { Fail(resp, "invalid_region", regionErr); break; }
                        CaptureIntoResp(req, resp, shotRegion);
                        resp["screen"] = GetScreenInfo(); AttachSession(resp, sessionId, isActiveConsole); resp["layout_hash"] = ComputeLayoutHash();
                        break;

                    case "uia":
                        bool uiaTruncated, uiaTimedOut;
                        long uiaMutSeq = Interlocked.Read(ref _mutationSeq);
                        resp["elements"] = GetUiaElements(IntPtr.Zero, GetInt(req, "max", 60), GetInt(req, "depth", 14), GetInt(req, "timeout_ms", 2500), out uiaTruncated, out uiaTimedOut);
                        resp["truncated"] = uiaTruncated; resp["timed_out"] = uiaTimedOut; resp["uia_backend"] = "com_uia8"; resp["mutation_seq"] = uiaMutSeq; resp["screen"] = GetScreenInfo(); resp["layout_hash"] = ComputeLayoutHash();
                        break;

                    case "wait_for":
                        HandleWaitFor(req, resp, sw, batchDepth);
                        break;

                    case "focus":
                        WindowSelector focusSel = ParseWindowSelector(req, "query", false);
                        if (!focusSel.HasPos) { Fail(resp, "invalid_argument", "Missing focus selector"); break; }
                        string fState = GetStr(req, "state", "focus").Trim().ToLowerInvariant();
                        if (string.IsNullOrEmpty(fState)) fState = "focus";
                        if (fState != "focus" && fState != "maximize" && fState != "minimize" && fState != "restore" && fState != "close")
                        { Fail(resp, "invalid_argument", "Invalid state"); break; }
                        Rectangle? fRect; string fRectErr;
                        if (!TryParseRectArray(req, "rect", out fRect, out fRectErr)) { Fail(resp, "invalid_argument", fRectErr); break; }
                        List<WindowInfo> matchedWins = Win32.EnumerateTopLevelWindows(focusSel, 0, false);
                        if (matchedWins.Count == 0) { Fail(resp, "window_not_found", "Window not found"); resp["open_windows"] = OpenWins(); break; }
                        WindowInfo targetWin = SelectBestWindowCandidate(matchedWins, focusSel);
                        if (targetWin.Pid == unchecked((uint)CurPid))
                        { Fail(resp, "target_self_blocked", "Cannot target SkyDesk own window"); break; }
                        if (fState == "close")
                        {
                            if (matchedWins.Count != 1)
                            {
                                var candidates = new List<string>();
                                int candLim = Math.Min(matchedWins.Count, 20);
                                for (int ci = 0; ci < candLim; ci++) candidates.Add(matchedWins[ci].Title);
                                Fail(resp, "ambiguous_match", "Ambiguous close");
                                resp["matched_count"] = matchedWins.Count; resp["candidates"] = candidates;
                                break;
                            }
                            Win32.CheckTargetWindowAccess(targetWin.Hwnd, true);
                            if (!Win32.PostMessage(targetWin.Hwnd, 0x0010u, IntPtr.Zero, IntPtr.Zero))
                            { Fail(resp, "input_blocked", "WM_CLOSE blocked"); break; }
                            Thread.Sleep(150);
                            resp["focused"] = MakeFocusedDict(targetWin, false);
                        }
                        else
                        {
                            if (Win32.IsHungAppWindow(targetWin.Hwnd)) { Fail(resp, "target_hung", "Target hung"); break; }
                            if (fRect.HasValue) Win32.CheckTargetWindowAccess(targetWin.Hwnd, true);
                            if (fState == "minimize")
                            {
                                Win32.ShowWindow(targetWin.Hwnd, 6);
                                Thread.Sleep(150);
                                resp["focused"] = MakeFocusedDict(targetWin, true);
                                resp["focused_verified"] = false;
                            }
                            else
                            {
                                if ((fState == "restore" || fRect.HasValue) && (Win32.IsZoomed(targetWin.Hwnd) || Win32.IsIconic(targetWin.Hwnd)))
                                    Win32.ShowWindow(targetWin.Hwnd, 9);
                                Win32.FocusWindowPreserveState(targetWin.Hwnd);
                                if (fRect.HasValue && !Win32.SetWindowPos(targetWin.Hwnd, IntPtr.Zero, fRect.Value.X, fRect.Value.Y, fRect.Value.Width, fRect.Value.Height, 0x0004u))
                                { Fail(resp, "input_blocked", "SetWindowPos failed"); break; }
                                if (fState == "maximize") Win32.ShowWindow(targetWin.Hwnd, 3);
                                Thread.Sleep(200);
                                var focusedObj = MakeFocusedDict(targetWin, true);
                                Rectangle afterRect;
                                if (Win32.TryGetWindowRect(targetWin.Hwnd, out afterRect))
                                    focusedObj["rect"] = new int[] { afterRect.X, afterRect.Y, afterRect.Width, afterRect.Height };
                                resp["focused"] = focusedObj;
                                resp["focused_verified"] = (Win32.GetForegroundWindow() == targetWin.Hwnd);
                            }
                        }
                        resp["state"] = fState;
                        resp["matched_count"] = matchedWins.Count;
                        AttachPostAction(req, resp, batchDepth);
                        break;

                    case "click":
                        HumanProfile clickHp = HumanInput.ParseProfile(req);
                        SplitMix64 clickRng = (clickHp != null) ? HumanInput.CreateRng(req) : default(SplitMix64);
                        int clickX, clickY;
                        bool clickByUia = GetInt(req, "uia_index", 0) > 0;
                        IntPtr clickFgBefore = IntPtr.Zero;
                        uint clickPidBefore = 0u;
                        if (clickByUia)
                        {
                            if (!TryResolveAnnotatedCenter(req, resp, out clickX, out clickY)) break;
                            clickFgBefore = Win32.GetForegroundWindow();
                            clickPidBefore = Win32.GetWindowPid(clickFgBefore);
                            if (clickHp != null) HumanInput.JitterRectPoint(GetElRect(resp["matched"] as Dictionary<string, object>), clickX, clickY, clickHp, ref clickRng, out clickX, out clickY);
                        }
                        else if (!ReqInt(req, "x", out clickX) || !ReqInt(req, "y", out clickY))
                        { Fail(resp, "invalid_argument", "click needs x,y or uia_index"); break; }
                        if (!PerformPointHitCheck(clickX, clickY, req, resp)) break;
                        bool cRb = GetBool(req, "right"), cDbl = GetBool(req, "double"), cMb = GetBool(req, "middle");
                        if (clickHp != null)
                        {
                            Win32.CheckPointTargetAccess(clickX, clickY);
                            HumanInput.Approach(clickX, clickY, clickHp, ref clickRng, true);
                            if (clickByUia && IsForegroundStale(clickFgBefore, clickPidBefore, resp)) break;
                            if (!PerformPointHitCheck(clickX, clickY, req, resp)) break;
                            HumanInput.ClickAtCurrent(clickX, clickY, cRb, cDbl, cMb, clickHp, ref clickRng);
                        }
                        else
                        {
                            Win32.MouseClick(clickX, clickY, cRb, cDbl, cMb);
                        }
                        Win32.SleepInterruptible(ClampWait(req, "wait_ms", 350));
                        AttachPostAction(req, resp, batchDepth);
                        break;

                    case "click_uia":
                        HumanProfile cuiaHp = HumanInput.ParseProfile(req);
                        string uq = GetStr(req, "query", "").Trim();
                        if (string.IsNullOrEmpty(uq)) { Fail(resp, "invalid_argument", "Empty query"); break; }
                        string uRole = GetStr(req, "role", "").Trim();
                        string patName = GetStr(req, "pattern", "").Trim().ToLowerInvariant();
                        if (!string.IsNullOrEmpty(patName) && patName != "invoke" && patName != "toggle" && patName != "expand" && patName != "select")
                        { Fail(resp, "invalid_argument", "Invalid pattern: " + patName); break; }
                        IntPtr fgBeforeWalk = Win32.GetForegroundWindow();
                        uint fgBeforePid = Win32.GetWindowPid(fgBeforeWalk);
                        UiaExtras patEx = null;
                        if (!string.IsNullOrEmpty(patName))
                        {
                            if (batchDepth == 0 && !CheckMutatingGuardrails(req, resp, sessionId, isActiveConsole, sw)) return resp;
                            if (!CheckExpectProcessOnHwnd(fgBeforeWalk, req, resp)) break;
                            Win32.CheckTargetWindowAccess(fgBeforeWalk, true);
                            patEx = new UiaExtras { PatQuery = uq, PatRole = uRole, PatName = patName, AcquireInputLock = (batchDepth == 0) };
                        }
                        bool cTrunc, cTimed;
                        List<Dictionary<string, object>> uiaElems = GetUiaElements(fgBeforeWalk, GetInt(req, "max", 120), GetInt(req, "depth", 14), GetInt(req, "timeout_ms", 2500), out cTrunc, out cTimed, patEx);
                        if (patEx != null && !string.IsNullOrEmpty(patEx.PatAbortCode))
                        {
                            if (patEx.PatAbortCode == "locked") resp["locked"] = true;
                            else if (patEx.PatAbortCode == "read_only_mode") resp["read_only"] = true;
                            else if (patEx.PatAbortCode == "user_interrupted")
                            {
                                if (_uiPaused) resp["paused"] = true;
                                resp["delta_px"] = 0;
                                resp["threshold_px"] = 0;
                            }
                            Fail(resp, patEx.PatAbortCode, patEx.PatAbortMsg ?? patEx.PatAbortCode);
                            break;
                        }
                        if (patEx != null && patEx.PatInvoked)
                        {
                            resp["pattern_used"] = patName;
                            resp["matched"] = patEx.PatMatched;
                            if (cTimed) resp["timed_out"] = true;
                            Win32.SleepInterruptible(ClampWait(req, "wait_ms", 350));
                            AttachPostAction(req, resp, batchDepth);
                            break;
                        }
                        if (patEx != null && patEx.PatAttempted)
                        {
                            Fail(resp, "pattern_failed", "UIA pattern invoked but failed/timed out (fallback skipped)");
                            resp["pattern_hr"] = patEx.PatHr;
                            if (patEx.PatMatched != null) resp["matched"] = patEx.PatMatched;
                            if (cTimed) resp["timed_out"] = true;
                            break;
                        }
                        if (patEx != null && cTimed)
                        {
                            Fail(resp, "wait_timeout", "UIA pattern walk timed out (fallback skipped)");
                            if (patEx.PatMatched != null) resp["matched"] = patEx.PatMatched;
                            resp["timed_out"] = true;
                            break;
                        }
                        if (patEx != null) resp["pattern_fallback"] = true;
                        Dictionary<string, object> matchedEl = (patEx != null && patEx.PatMatched != null) ? patEx.PatMatched : SelectBestUiaMatch(uiaElems, uq, uRole);
                        if (matchedEl == null)
                        {
                            Fail(resp, "element_not_found", "Not found: " + uq);
                            resp["scanned"] = uiaElems.Count; resp["truncated"] = cTrunc; resp["timed_out"] = cTimed;
                            break;
                        }
                        bool lockTaken = false;
                        try
                        {
                            if (batchDepth == 0)
                            {
                                Monitor.Enter(_inputLock, ref lockTaken);
                                if (IsLocked()) { resp["locked"] = true; Fail(resp, "locked", "Locked"); break; }
                            }
                            if (_uiPaused)
                            {
                                Fail(resp, "user_interrupted", _pausedByHwKill ? "Paused (Ctrl+Alt+Pause/Backspace)" : "Paused from SkyDesk tray");
                                resp["paused"] = true; resp["delta_px"] = 0; resp["threshold_px"] = 0;
                                break;
                            }
                            if (_uiReadOnly)
                            {
                                Fail(resp, "read_only_mode", "Read-only mode active in SkyDesk tray");
                                resp["read_only"] = true;
                                break;
                            }
                            if (batchDepth == 0)
                            {
                                int curSid; bool curActive; GetSessionState(out curSid, out curActive);
                                if (!CheckMutatingGuardrails(req, resp, curSid, curActive, sw)) return resp;
                            }
                            if (IsForegroundStale(fgBeforeWalk, fgBeforePid, resp)) break;
                            int uiaCx, uiaCy;
                            if (!TryComputeCenterFromElement(matchedEl, out uiaCx, out uiaCy))
                            { Fail(resp, "element_not_found", "Missing center"); break; }
                            SplitMix64 cuiaRng = (cuiaHp != null) ? HumanInput.CreateRng(req) : default(SplitMix64);
                            if (cuiaHp != null) HumanInput.JitterRectPoint(GetElRect(matchedEl), uiaCx, uiaCy, cuiaHp, ref cuiaRng, out uiaCx, out uiaCy);
                            if (!PerformPointHitCheck(uiaCx, uiaCy, req, resp)) break;
                            bool uRb = GetBool(req, "right"), uDbl = GetBool(req, "double"), uMb = GetBool(req, "middle");
                            if (cuiaHp != null)
                            {
                                Win32.CheckPointTargetAccess(uiaCx, uiaCy);
                                HumanInput.Approach(uiaCx, uiaCy, cuiaHp, ref cuiaRng, true);
                                if (IsForegroundStale(fgBeforeWalk, fgBeforePid, resp)) break;
                                if (!PerformPointHitCheck(uiaCx, uiaCy, req, resp)) break;
                                HumanInput.ClickAtCurrent(uiaCx, uiaCy, uRb, uDbl, uMb, cuiaHp, ref cuiaRng);
                            }
                            else
                            {
                                Win32.MouseClick(uiaCx, uiaCy, uRb, uDbl, uMb);
                            }
                            Win32.SleepInterruptible(ClampWait(req, "wait_ms", 350));
                            resp["matched"] = matchedEl; if (cTimed) resp["timed_out"] = true;
                            AttachPostAction(req, resp, batchDepth);
                        }
                        finally { if (lockTaken) Monitor.Exit(_inputLock); }
                        break;

                    case "drag":
                        HumanProfile dragHp = HumanInput.ParseProfile(req);
                        int dragX1, dragY1, dragX2, dragY2;
                        if (!ReqInt(req, "x1", out dragX1) || !ReqInt(req, "y1", out dragY1) ||
                            !ReqInt(req, "x2", out dragX2) || !ReqInt(req, "y2", out dragY2))
                        { Fail(resp, "invalid_argument", "drag needs x1,y1,x2,y2"); break; }
                        if (!PerformPointHitCheck(dragX1, dragY1, req, resp)) break;
                        if (IsStrictBoundsEnabled(req))
                        {
                            Win32.POINT dp1; dp1.X = dragX1; dp1.Y = dragY1;
                            IntPtr dragRoot = Win32.GetRootHwnd(Win32.WindowFromPoint(dp1));
                            if (!CheckWindowBoundsForPoint(dragX2, dragY2, dragRoot, req, resp)) break;
                        }
                        bool dragRb = GetBool(req, "right");
                        if (dragHp != null)
                        {
                            Win32.ValidatePointOnMonitor(dragX2, dragY2);
                            Win32.CheckPointTargetAccess(dragX1, dragY1);
                            SplitMix64 dragRng = HumanInput.CreateRng(req);
                            HumanInput.Approach(dragX1, dragY1, dragHp, ref dragRng, false);
                            if (!PerformPointHitCheck(dragX1, dragY1, req, resp)) break;
                            HumanInput.DragFromCurrent(dragX1, dragY1, dragX2, dragY2, dragRb, dragHp, ref dragRng);
                        }
                        else
                        {
                            Win32.MouseDrag(dragX1, dragY1, dragX2, dragY2, GetInt(req, "steps", 12), GetInt(req, "step_ms", 15), dragRb);
                        }
                        Win32.SleepInterruptible(ClampWait(req, "wait_ms", 250));
                        AttachPostAction(req, resp, batchDepth);
                        break;

                    case "scroll":
                        HumanProfile scrollHp = HumanInput.ParseProfile(req);
                        int scrollX, scrollY;
                        if (!ReqInt(req, "x", out scrollX) || !ReqInt(req, "y", out scrollY))
                        { Fail(resp, "invalid_argument", "scroll needs x,y"); break; }
                        if (!PerformPointHitCheck(scrollX, scrollY, req, resp)) break;
                        int scrollDy = GetInt(req, "delta", 0);
                        int scrollDx = GetInt(req, "delta_x", 0);
                        if (scrollDy == 0 && scrollDx == 0 && !req.ContainsKey("delta") && !req.ContainsKey("delta_x")) scrollDy = -600;
                        if (scrollHp != null)
                        {
                            Win32.CheckPointTargetAccess(scrollX, scrollY);
                            SplitMix64 scrollRng = HumanInput.CreateRng(req);
                            HumanInput.Approach(scrollX, scrollY, scrollHp, ref scrollRng, true);
                            if (!PerformPointHitCheck(scrollX, scrollY, req, resp)) break;
                            HumanInput.ScrollAtCurrent(scrollX, scrollY, scrollDy, scrollDx, scrollHp, ref scrollRng);
                        }
                        else
                        {
                            Win32.MouseScroll(scrollX, scrollY, scrollDy, scrollDx);
                        }
                        Win32.SleepInterruptible(ClampWait(req, "wait_ms", 300));
                        AttachPostAction(req, resp, batchDepth);
                        break;

                    case "type":
                        HumanProfile typeHp = HumanInput.ParseProfile(req);
                        SplitMix64 typeRng = (typeHp != null) ? HumanInput.CreateRng(req) : default(SplitMix64);
                        if (GetInt(req, "uia_index", 0) > 0)
                        {
                            int tx, ty;
                            if (!TryResolveAnnotatedCenter(req, resp, out tx, out ty)) break;
                            IntPtr typeFgBefore = Win32.GetForegroundWindow();
                            uint typePidBefore = Win32.GetWindowPid(typeFgBefore);
                            Dictionary<string, object> mEl = resp["matched"] as Dictionary<string, object>;
                            if (typeHp != null) HumanInput.JitterRectPoint(GetElRect(mEl), tx, ty, typeHp, ref typeRng, out tx, out ty);
                            if (!PerformPointHitCheck(tx, ty, req, resp)) break;
                            string mRole = GetStr(mEl, "role", "");
                            if (!string.IsNullOrEmpty(mRole) && "|edit|document|combobox|spinner|".IndexOf("|" + mRole.ToLowerInvariant() + "|", StringComparison.Ordinal) < 0)
                                resp["warning"] = "uia_index matched non-editable role=" + mRole;
                            if (typeHp != null)
                            {
                                Win32.CheckPointTargetAccess(tx, ty);
                                HumanInput.Approach(tx, ty, typeHp, ref typeRng, true);
                                if (IsForegroundStale(typeFgBefore, typePidBefore, resp)) break;
                                if (!PerformPointHitCheck(tx, ty, req, resp)) break;
                                HumanInput.ClickAtCurrent(tx, ty, false, false, false, typeHp, ref typeRng);
                            }
                            else
                            {
                                Win32.MouseClick(tx, ty, false, false, false);
                            }
                            PauseOrSleep(typeHp, ref typeRng, 60);
                        }
                        else if (!CheckExpectProcessOnHwnd(Win32.GetForegroundWindow(), req, resp))
                        {
                            break;
                        }
                        Win32.CheckTargetWindowAccess(Win32.GetForegroundWindow(), true);
                        bool typeEnsureEn = !req.ContainsKey("ensure_en_layout") || GetBool(req, "ensure_en_layout");
                        string typeText = GetStr(req, "text", "");
                        if (GetBool(req, "clear"))
                        {
                            Win32.CheckMutatingAllowed();
                            SendKeyWithLayout(Win32.GetForegroundWindow(), new ushort[] { 0x11, 0x41 }, typeEnsureEn, typeHp, ref typeRng); PauseOrSleep(typeHp, ref typeRng, 40);
                            Win32.CheckMutatingAllowed();
                            SendKeyOrHuman(new ushort[] { 0x08 }, typeHp, ref typeRng); PauseOrSleep(typeHp, ref typeRng, 40);
                        }
                        if (GetBool(req, "paste") && !string.IsNullOrEmpty(typeText))
                        {
                            Win32.CheckMutatingAllowed();
                            int pasteDelayMs = Win32.Clamp(GetInt(req, "paste_delay_ms", 150), 50, 1000);
                            if (typeHp != null)
                            {
                                HumanInput.SleepPause(typeHp, ref typeRng, 1);
                                Win32.CheckMutatingAllowed();
                                IntPtr fgPrePaste = Win32.GetForegroundWindow();
                                if (!CheckExpectProcessOnHwnd(fgPrePaste, req, resp)) break;
                                Win32.CheckTargetWindowAccess(fgPrePaste, true);
                            }
                            uint seqAfterSet;
                            ClipboardSnapshot snap = StaWorker.SaveAndSetClipboard(typeText, out seqAfterSet);
                            try
                            {
                                Win32.CheckMutatingAllowed();
                                SendKeyWithLayout(Win32.GetForegroundWindow(), new ushort[] { 0x11, 0x56 }, typeEnsureEn, typeHp, ref typeRng);
                                Win32.SleepInterruptible(pasteDelayMs);
                            }
                            finally
                            {
                                StaWorker.RestoreClipboardIfUnchanged(snap, seqAfterSet);
                            }
                        }
                        else
                        {
                            Win32.CheckMutatingAllowed();
                            if (typeHp != null) HumanInput.TypeText(typeText, typeHp, ref typeRng);
                            else Win32.SendUnicodeText(typeText);
                        }
                        if (GetBool(req, "press_enter"))
                        {
                            PauseOrSleep(typeHp, ref typeRng, 40);
                            Win32.CheckMutatingAllowed();
                            SendKeyOrHuman(new ushort[] { 0x0D }, typeHp, ref typeRng);
                        }
                        Win32.SleepInterruptible(ClampWait(req, "wait_ms", 150));
                        AttachPostAction(req, resp, batchDepth);
                        break;

                    case "key":
                        HumanProfile keyHp = HumanInput.ParseProfile(req);
                        IntPtr fgKey = Win32.GetForegroundWindow();
                        if (!CheckExpectProcessOnHwnd(fgKey, req, resp)) break;
                        Win32.CheckTargetWindowAccess(fgKey, true);
                        string comboRaw = GetStr(req, "combo", "");
                        if (string.IsNullOrWhiteSpace(comboRaw)) comboRaw = GetStr(req, "key", "");
                        if (string.IsNullOrWhiteSpace(comboRaw)) comboRaw = GetStr(req, "keys", "");
                        var vks = new List<ushort>();
                        foreach (string pt in ParseComboTokens(comboRaw))
                        {
                            if (pt.Length == 0) continue;
                            ushort vk = 0;
                            if (!VkMap.TryGetValue(pt, out vk))
                            {
                                int fn;
                                if (pt.Length == 1 && ((pt[0] >= 'a' && pt[0] <= 'z') || (pt[0] >= 'A' && pt[0] <= 'Z') || (pt[0] >= '0' && pt[0] <= '9'))) vk = (ushort)char.ToUpperInvariant(pt[0]);
                                else if ((pt[0] == 'f' || pt[0] == 'F') && pt.Length >= 2 && pt.Length <= 3 && int.TryParse(pt.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out fn) && fn >= 1 && fn <= 24) vk = (ushort)(0x6F + fn);
                                else if (pt.Length == 4 && pt.StartsWith("num", StringComparison.OrdinalIgnoreCase) && pt[3] >= '0' && pt[3] <= '9') vk = (ushort)(0x60 + (pt[3] - '0'));
                                else throw new ArgumentException("Unknown key: " + pt);
                            }
                            vks.Add(vk);
                        }
                        if (vks.Count == 0) throw new ArgumentException("Empty combo");
                        ushort[] vkArr = vks.ToArray();
                        bool keyEnsureEn = req.ContainsKey("ensure_en_layout") ? GetBool(req, "ensure_en_layout") : Win32.IsChordHotkey(vkArr);
                        SplitMix64 keyRng = (keyHp != null) ? HumanInput.CreateRng(req) : default(SplitMix64);
                        Win32.CheckMutatingAllowed();
                        SendKeyWithLayout(fgKey, vkArr, keyEnsureEn, keyHp, ref keyRng);
                        Win32.SleepInterruptible(ClampWait(req, "wait_ms", 200));
                        AttachPostAction(req, resp, batchDepth);
                        break;

                    case "clipboard":
                        string mode = req.ContainsKey("mode") ? GetStr(req, "mode", "").Trim().ToLowerInvariant() : (req.ContainsKey("text") ? "set" : "get");
                        if (mode == "set")
                        {
                            Win32.CheckMutatingAllowed();
                            string setText = GetStr(req, "text", "");
                            bool clipOk = StaWorker.SetClipboardVerified(setText);
                            resp["mode"] = "set";
                            resp["clipboard_len"] = setText.Length;
                            resp["verified"] = clipOk;
                        }
                        else if (mode == "get")
                        {
                            string gotText = StaWorker.GetClipboardText();
                            resp["mode"] = "get";
                            resp["text"] = gotText;
                            resp["clipboard_len"] = gotText.Length;
                        }
                        else { Fail(resp, "invalid_argument", "Invalid mode"); }
                        break;

                    case "sleep":
                        Win32.SleepInterruptible(ClampWait(req, "ms", 300));
                        break;

                    case "launch":
                        Win32.CheckMutatingAllowed();
                        if (!CheckExpectProcessOnHwnd(Win32.GetForegroundWindow(), req, resp)) break;
                        string launchExe = GetStr(req, "exe", "");
                        if (string.IsNullOrWhiteSpace(launchExe)) launchExe = GetStr(req, "path", "");
                        if (string.IsNullOrWhiteSpace(launchExe)) launchExe = GetStr(req, "app", "");
                        actionDetail = Win32.ExtractExeBasename(launchExe);
                        string launchWorkDir = GetStr(req, "working_dir", "");
                        if (string.IsNullOrWhiteSpace(launchWorkDir)) launchWorkDir = GetStr(req, "cwd", "");
                        string[] launchArgArr = null;
                        string launchRawArgs = null;
                        object rawArgsObj;
                        if (req.TryGetValue("args", out rawArgsObj) && rawArgsObj != null)
                        {
                            System.Collections.ArrayList al = rawArgsObj as System.Collections.ArrayList;
                            if (al != null)
                            {
                                launchArgArr = new string[al.Count];
                                bool badElem = false;
                                for (int ai = 0; ai < al.Count; ai++)
                                {
                                    if (al[ai] == null) { Fail(resp, "invalid_argument", "Null element in args"); badElem = true; break; }
                                    launchArgArr[ai] = al[ai].ToString();
                                }
                                if (badElem) break;
                            }
                            else if (rawArgsObj is string)
                            {
                                launchRawArgs = (string)rawArgsObj;
                            }
                            else
                            {
                                Fail(resp, "invalid_argument", "args must be array or string");
                                break;
                            }
                        }
                        int launchPid;
                        string launchResolvedExe;
                        Win32.LaunchProcess(launchExe, launchArgArr, launchRawArgs, launchWorkDir, out launchPid, out launchResolvedExe);
                        actionDetail = Win32.ExtractExeBasename(launchResolvedExe);
                        resp["pid"] = launchPid;
                        resp["exe"] = launchResolvedExe;
                        Win32.SleepInterruptible(ClampWait(req, "wait_ms", 300));
                        AttachPostAction(req, resp, batchDepth);
                        break;

                    case "batch":
                        if (batchDepth >= 1) { Fail(resp, "nested_batch", "Nested batch forbidden"); break; }
                        var stepsObj = req.ContainsKey("steps") ? req["steps"] as System.Collections.ArrayList : null;
                        if (stepsObj == null || stepsObj.Count > MAX_BATCH_STEPS) { Fail(resp, "invalid_argument", "Invalid steps"); break; }
                        string batchExpProc = GetStr(req, "expect_process", "").Trim();
                        int batchExpPid = ParseOptionalNonNegInt(req, "expect_pid");
                        long batchExpHwnd = ParseOptionalNonNegLong(req, "expect_hwnd");
                        int paceMs = GetInt(req, "pace_ms", 0);
                        if (paceMs < 0 || paceMs > 5000)
                        { Fail(resp, "invalid_argument", "pace_ms must be 0..5000"); break; }
                        bool hasBatchStrict = req.ContainsKey("strict_window_bounds");
                        bool batchStrict = hasBatchStrict && GetBool(req, "strict_window_bounds");
                        bool hasBatchEnsureEn = req.ContainsKey("ensure_en_layout");
                        bool batchEnsureEn = hasBatchEnsureEn && GetBool(req, "ensure_en_layout");
                        string batchHuman = HumanInput.ValidateProfileName(req);
                        HumanProfile batchHp = HumanInput.ParseProfile(req);
                        long batchSeed;
                        bool hasBatchSeed = HumanInput.TryGetSeed(req, out batchSeed);
                        int completedSteps = 0;
                        int failedStep = -1;
                        for (int vi = 0; vi < stepsObj.Count; vi++)
                        {
                            var vStep = stepsObj[vi] as Dictionary<string, object>;
                            if (vStep == null) { Fail(resp, "invalid_argument", "Invalid step"); failedStep = vi; break; }
                            try { HumanInput.ParseProfile(vStep); long tmpSeed; HumanInput.TryGetSeed(vStep, out tmpSeed); }
                            catch (ArgumentException vEx) { Fail(resp, "invalid_argument", vEx.Message); failedStep = vi; break; }
                        }
                        if (failedStep >= 0) { resp["failed_step_index"] = failedStep; resp["steps_done"] = 0; resp["completed_steps"] = 0; break; }
                        bool lastStepHadShot = false;
                        int batchWaitRemMs = MAX_BATCH_WAIT_TOTAL_MS;
                        bool batchLockHeld = false;
                        string prevStepAct = "";
                        SplitMix64 batchRng = HumanInput.CreateRng(req);
                        Win32.EnsureThreadDpiAware();
                        Win32.POINT initPt;
                        if (Win32.GetCursorPos(out initPt)) Win32.RecordExpectedCursor(initPt.X, initPt.Y);
                        else Win32.HasExpCur = false;
                        try
                        {
                            for (int stepIdx = 0; stepIdx < stepsObj.Count; stepIdx++)
                            {
                                if (!_running) break;
                                var stepReq = (Dictionary<string, object>)stepsObj[stepIdx];
                                var effectiveStep = new Dictionary<string, object>(stepReq);
                                string stepAct = GetStr(effectiveStep, "action", "").Trim().ToLowerInvariant();
                                if (stepAct == "shutdown")
                                {
                                    Fail(resp, "invalid_argument", "shutdown is not allowed inside batch");
                                    failedStep = stepIdx;
                                    break;
                                }
                                try
                                {
                                    Win32.CheckHardwareKillSwitch();
                                    if (stepIdx > 0)
                                    {
                                        if (Win32.HasExpCur) Win32.CheckCursorNotInterrupted(Win32.ExpCurX, Win32.ExpCurY);
                                        if (prevStepAct != "wait_for" && stepAct != "wait_for")
                                        {
                                            if (paceMs > 0 && prevStepAct != "sleep" && stepAct != "sleep")
                                                Win32.SleepInterruptible(paceMs);
                                            HumanProfile gapHp = batchHp;
                                            object gObj;
                                            if (stepReq.TryGetValue("human", out gObj) && gObj is string && !string.IsNullOrWhiteSpace((string)gObj))
                                                gapHp = HumanInput.ParseProfile(stepReq);
                                            if (gapHp != null) HumanInput.SleepPause(gapHp, ref batchRng, 2);
                                        }
                                    }
                                }
                                catch (AgentException kex)
                                {
                                    Fail(resp, kex.ErrorCode, kex.Message);
                                    resp["delta_px"] = kex.Arg1;
                                    resp["threshold_px"] = kex.Arg2;
                                    failedStep = stepIdx;
                                    break;
                                }
                                if (requireActiveConsole) effectiveStep["require_active_console"] = true;
                                if (!string.IsNullOrEmpty(expectedLayout))
                                {
                                    string childExp = GetStr(effectiveStep, "expected_layout_hash", "").Trim();
                                    if (string.IsNullOrEmpty(childExp)) effectiveStep["expected_layout_hash"] = expectedLayout;
                                    else if (!string.Equals(childExp, expectedLayout, StringComparison.OrdinalIgnoreCase))
                                    {
                                        string curL = ComputeLayoutHash();
                                        if (!string.Equals(expectedLayout, curL, StringComparison.OrdinalIgnoreCase))
                                        {
                                            Fail(resp, "stale_layout", "Layout changed");
                                            resp["expected_layout_hash"] = expectedLayout; resp["layout_hash"] = curL;
                                            failedStep = stepIdx;
                                            break;
                                        }
                                    }
                                }
                                if (IsTargetGuardedAction(stepAct))
                                {
                                    if (!string.IsNullOrEmpty(batchExpProc) && !effectiveStep.ContainsKey("expect_process")) effectiveStep["expect_process"] = batchExpProc;
                                    if (batchExpPid > 0 && !effectiveStep.ContainsKey("expect_pid")) effectiveStep["expect_pid"] = batchExpPid;
                                    if (batchExpHwnd > 0L && !effectiveStep.ContainsKey("expect_hwnd")) effectiveStep["expect_hwnd"] = batchExpHwnd;
                                    if (hasBatchStrict && !effectiveStep.ContainsKey("strict_window_bounds")) effectiveStep["strict_window_bounds"] = batchStrict;
                                    if (hasBatchEnsureEn && !effectiveStep.ContainsKey("ensure_en_layout")) effectiveStep["ensure_en_layout"] = batchEnsureEn;
                                    if (!string.IsNullOrEmpty(batchHuman))
                                    {
                                        object shObj;
                                        if (!effectiveStep.TryGetValue("human", out shObj) || shObj == null || (shObj is string && string.IsNullOrWhiteSpace((string)shObj)))
                                            effectiveStep["human"] = batchHuman;
                                    }
                                    if (hasBatchSeed)
                                    {
                                        object ssObj;
                                        if (!effectiveStep.TryGetValue("human_seed", out ssObj) || ssObj == null)
                                            effectiveStep["human_seed"] = unchecked(batchSeed + (long)(stepIdx + 1) * unchecked((long)0x9E3779B97F4A7C15UL));
                                    }
                                }

                                if (stepAct == "wait_for")
                                {
                                    if (batchLockHeld) { Monitor.Exit(_inputLock); batchLockHeld = false; }
                                    if (batchWaitRemMs < 200)
                                    {
                                        Fail(resp, "wait_timeout", "Wait budget exceeded");
                                        resp["matched"] = false;
                                        failedStep = stepIdx;
                                        break;
                                    }
                                    int reqTo = GetInt(effectiveStep, "timeout_ms", 5000);
                                    effectiveStep["timeout_ms"] = Math.Max(200, Math.Min(Math.Min(MAX_BATCH_WAIT_STEP_MS, batchWaitRemMs), reqTo));
                                }
                                else if (!batchLockHeld)
                                {
                                    Monitor.Enter(_inputLock, ref batchLockHeld);
                                }

                                Stopwatch stepSw = (stepAct == "wait_for") ? Stopwatch.StartNew() : null;
                                var r = Dispatch(effectiveStep, batchDepth + 1);
                                if (stepSw != null) batchWaitRemMs = Math.Max(0, batchWaitRemMs - (int)stepSw.ElapsedMilliseconds);

                                if (!(bool)r["ok"])
                                {
                                    resp["ok"] = false;
                                    resp["error"] = r.ContainsKey("error") ? r["error"] : "Step failed";
                                    failedStep = stepIdx;
                                    foreach (var kv in r)
                                    {
                                        string k = kv.Key;
                                        if (k != "ok" && k != "action" && k != "error" && k != "exec_ms" && k != "session_id" && k != "is_active_console" && k != "locked")
                                            resp[k] = kv.Value;
                                    }
                                    break;
                                }

                                completedSteps++;
                                prevStepAct = stepAct;
                                bool stepHasShot = r.ContainsKey("image") || r.ContainsKey("unchanged");
                                lastStepHadShot = stepHasShot;
                                if (stepHasShot)
                                {
                                    bool prevAnnot = resp.ContainsKey("annotated");
                                    foreach (string sk in BatchShotKeys) resp.Remove(sk);
                                    if (prevAnnot) { resp.Remove("elements"); resp.Remove("truncated"); }
                                }
                                foreach (string k in BatchCopyKeys)
                                    if (r.ContainsKey(k)) resp[k] = r[k];
                                if (r.ContainsKey("elements")) { resp["elements"] = r["elements"]; if (r.ContainsKey("truncated")) resp["truncated"] = r["truncated"]; }
                                if (stepAct == "clipboard")
                                {
                                    if (r.ContainsKey("text")) resp["clipboard_text"] = r["text"];
                                    if (r.ContainsKey("clipboard_len")) resp["clipboard_len"] = r["clipboard_len"];
                                    if (r.ContainsKey("verified")) resp["verified"] = r["verified"];
                                }
                            }
                        }
                        finally
                        {
                            Win32.HasExpCur = false;
                            if (batchLockHeld) Monitor.Exit(_inputLock);
                        }
                        if (failedStep >= 0) resp["failed_step_index"] = failedStep;
                        resp["steps_done"] = completedSteps; resp["completed_steps"] = completedSteps;
                        if ((bool)resp["ok"] && GetBool(req, "want_shot") && !lastStepHadShot)
                        { AttachPostAction(req, resp, 0); }
                        else
                        {
                            resp["screen"] = GetScreenInfo();
                            AttachCurSession(resp);
                            if (!resp.ContainsKey("layout_hash")) resp["layout_hash"] = ComputeLayoutHash();
                        }
                        break;

                    default:
                        Fail(resp, "invalid_argument", "Unknown action: " + action);
                        break;
                }
            }
            catch (AgentException aex)
            {
                Fail(resp, aex.ErrorCode, aex.Message);
                if (aex.ErrorCode == "input_blocked") { resp["inputs_sent"] = aex.Arg1; resp["inputs_expected"] = aex.Arg2; }
                else if (aex.ErrorCode == "invalid_monitor") { resp["monitor"] = aex.Arg1; resp["monitor_count"] = aex.Arg2; }
                else if (aex.ErrorCode == "point_off_screen") { resp["x"] = aex.Arg1; resp["y"] = aex.Arg2; }
                else if (aex.ErrorCode == "target_elevated") { resp["target_integrity"] = aex.Arg1; resp["agent_integrity"] = aex.Arg2; }
                else if (aex.ErrorCode == "user_interrupted") { resp["delta_px"] = aex.Arg1; resp["threshold_px"] = aex.Arg2; if (_uiPaused) resp["paused"] = true; }
                else if (aex.ErrorCode == "read_only_mode") { resp["read_only"] = true; }
                else if (aex.ErrorCode == "window_not_found") { resp["open_windows"] = OpenWins(); }
                AttachSession(resp, sessionId, isActiveConsole);
            }
            catch (ArgumentException argEx)
            {
                Fail(resp, "invalid_argument", argEx.Message);
                AttachSession(resp, sessionId, isActiveConsole);
            }
            finally
            {
                if (isMutating && batchDepth == 0 && !IsClipboardGet(action, req))
                    Interlocked.Increment(ref _mutationSeq);
                if (preserveFocus && savedUserFg != IntPtr.Zero && !_uiPaused && !_uiReadOnly && Win32.IsWindow(savedUserFg) && !Win32.IsIconic(savedUserFg) &&
                    !string.Equals(GetStr(resp, "error_code", ""), "user_interrupted", StringComparison.Ordinal) &&
                    !string.Equals(GetStr(resp, "error_code", ""), "read_only_mode", StringComparison.Ordinal))
                {
                    try
                    {
                        lock (_inputLock)
                        {
                            if (!_uiPaused && !_uiReadOnly)
                            {
                                if (Win32.GetForegroundWindow() != savedUserFg)
                                {
                                    Win32.FocusWindowPreserveState(savedUserFg);
                                    resp["focus_restored"] = (Win32.GetForegroundWindow() == savedUserFg);
                                }
                                else if ((bool)resp["ok"])
                                {
                                    resp["focus_restored"] = true;
                                }
                            }
                        }
                    }
                    catch (Exception) { resp["focus_restored"] = false; }
                }
                if (batchDepth == 0) Win32.HasExpCur = false;
                if (trayTracked)
                {
                    bool okFlag = resp.ContainsKey("ok") && resp["ok"] is bool && (bool)resp["ok"];
                    TrayUi.EndAction(action, sw.ElapsedMilliseconds, okFlag, okFlag ? null : GetStr(resp, "error_code", ""), actionDetail);
                }
            }

            resp["exec_ms"] = sw.ElapsedMilliseconds;
            return resp;
        }
    }
}
