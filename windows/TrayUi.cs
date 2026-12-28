using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WinSshGui
{
    internal sealed class ActionLogEntry
    {
        public readonly long Seq;
        public readonly long UtcTicks;
        public readonly string Action;
        public readonly int ExecMs;
        public readonly bool Ok;
        public readonly string ShortErr;
        public readonly int RunId;
        public readonly bool IsBlocked;

        public ActionLogEntry(long seq, long utcTicks, string action, int execMs, bool ok, string shortErr, int runId, bool isBlocked)
        {
            Seq = seq;
            UtcTicks = utcTicks;
            Action = action;
            ExecMs = execMs;
            Ok = ok;
            ShortErr = shortErr;
            RunId = runId;
            IsBlocked = isBlocked;
        }
    }

    internal static class ActionLogRing
    {
        private const int RING_SIZE = 64;
        private const int RING_MASK = 63;
        private const long RUN_GAP_MS = 15000L;
        public static readonly long StartUtcTicks = DateTime.UtcNow.Ticks;
        private static readonly ActionLogEntry[] _slots = new ActionLogEntry[RING_SIZE];
        private static readonly object _statLock = new object();
        private static long _clearGen = 0;
        private static long _writeSeq = 0;
        private static long _clearedSeq = 0;
        private static long _runState = 0; // high 22 bits: runId, low 42 bits: last ms offset
        private static long _statActions = 0;
        private static long _statClicks = 0;
        private static long _statKeys = 0;
        private static long _statScreenViews = 0;
        private static long _statBlocked = 0;
        private static long _statExecMs = 0;
        private static long _lastAgentTicks = 0;

        public static long WriteSeq { get { return Interlocked.Read(ref _writeSeq); } }
        public static long ClearedSeq { get { return Interlocked.Read(ref _clearedSeq); } }

        internal static bool IsMetaAction(string act)
        {
            return string.IsNullOrEmpty(act) || act.StartsWith("tray_", StringComparison.Ordinal) || act == "hw_kill_pause";
        }

        internal static bool IsBlockedError(string err)
        {
            return err == "read_only_mode" || err == "user_interrupted" || err == "locked" ||
                   err == "invalid_argument" || err == "stale_layout" || err == "inactive_session";
        }

        private static int NextRunId(long nowTicks, bool noAdvance)
        {
            long nowMs = (nowTicks - StartUtcTicks) / TimeSpan.TicksPerMillisecond;
            if (nowMs < 0L) nowMs = 0L;
            while (true)
            {
                long cur = Interlocked.Read(ref _runState);
                int curRun = (int)(cur >> 42);
                long curMs = cur & 0x3FFFFFFFFFFL;
                if (noAdvance) return curRun;
                int nextRun = (curRun == 0 || (nowMs - curMs) >= RUN_GAP_MS) ? (curRun + 1) : curRun;
                long nextMs = nowMs > curMs ? nowMs : curMs;
                long next = ((long)nextRun << 42) | (nextMs & 0x3FFFFFFFFFFL);
                if (Interlocked.CompareExchange(ref _runState, next, cur) == cur)
                    return nextRun;
            }
        }

        private static string SanitizeTag(string raw, int maxLen)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            StringBuilder sb = new StringBuilder(Math.Min(raw.Length, maxLen));
            for (int i = 0; i < raw.Length && sb.Length < maxLen; i++)
            {
                char c = raw[i];
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
                    sb.Append(c);
            }
            return sb.ToString();
        }

        public static void Record(string action, long execMs, bool ok, string errorCode)
        {
            string safeAct = SanitizeTag(action, 24);
            if (safeAct.Length == 0) safeAct = "unknown";
            string safeErr = ok ? null : SanitizeTag(errorCode, 32);
            if (!ok && string.IsNullOrEmpty(safeErr)) safeErr = "error";
            long nowTicks = DateTime.UtcNow.Ticks;
            bool isMeta = IsMetaAction(safeAct);
            bool isBlocked = (!isMeta && !ok && IsBlockedError(safeErr));
            int ms = execMs < 0L ? 0 : (execMs > int.MaxValue ? int.MaxValue : (int)execMs);

            lock (_statLock)
            {
                int runId = NextRunId(nowTicks, isMeta || isBlocked);
                if (!isMeta)
                {
                    if (isBlocked)
                    {
                        _statBlocked++;
                    }
                    else
                    {
                        _statActions++;
                        _statExecMs += ms;
                        _lastAgentTicks = nowTicks;
                        if (safeAct == "click" || safeAct == "click_uia" || safeAct == "drag" || safeAct == "scroll")
                            _statClicks++;
                        else if (safeAct == "key" || safeAct == "type")
                            _statKeys++;
                        if (safeAct == "shot" || safeAct == "uia")
                            _statScreenViews++;
                    }
                }
                long seq = Interlocked.Increment(ref _writeSeq);
                ActionLogEntry entry = new ActionLogEntry(seq, nowTicks, safeAct, ms, ok, safeErr, runId, isBlocked);
                Interlocked.Exchange(ref _slots[(int)(seq & RING_MASK)], entry);
            }
        }

        public static void Clear()
        {
            lock (_statLock)
            {
                _clearGen++;
                Interlocked.Exchange(ref _clearedSeq, Interlocked.Read(ref _writeSeq));
                Interlocked.Exchange(ref _runState, 0L);
                _statActions = _statClicks = _statKeys = _statScreenViews = _statBlocked = _statExecMs = _lastAgentTicks = 0L;
            }
        }

        public static void GetStats(out long actions, out long screenViews, out long blocked, out long avgMs, out long lastAgentTicks)
        {
            lock (_statLock)
            {
                actions = _statActions;
                screenViews = _statScreenViews;
                blocked = _statBlocked;
                avgMs = actions > 0L ? ((_statExecMs + (actions / 2L)) / actions) : -1L;
                lastAgentTicks = _lastAgentTicks;
            }
        }

        public static int RunCount { get { return (int)(Interlocked.Read(ref _runState) >> 42); } }

        public static void Snapshot(List<ActionLogEntry> dst, int maxItems, out long latestSeq, out long clearedSeq)
        {
            dst.Clear();
            latestSeq = Interlocked.Read(ref _writeSeq);
            clearedSeq = Interlocked.Read(ref _clearedSeq);
            int cap = Math.Min(maxItems, RING_SIZE - 14);
            long minSeq = Math.Max(clearedSeq, latestSeq - cap);
            bool sawUnpublished = false;
            for (long s = latestSeq; s > minSeq && dst.Count < maxItems; s--)
            {
                ActionLogEntry e = Interlocked.CompareExchange(ref _slots[(int)(s & RING_MASK)], null, null);
                if (e != null && e.Seq == s) dst.Add(e);
                else sawUnpublished = true;
            }
            if (sawUnpublished) latestSeq = -1L;
        }

        private static readonly string[] HumanPairs = (
            "shot:Screenshot|uia:Read UI|click:Click|click_uia:Click button|type:Typed text|scroll:Scroll|drag:Drag|key:Key|" +
            "focus:Focus|wait_for:Wait for UI|clipboard:Clipboard|batch:Batch|status:Health check|sleep:Pause wait|" +
            "tray_pause:Stopped by you|hw_kill_pause:Kill-switch stop|tray_resume:Control resumed|tray_readonly_on:Watch only on|tray_readonly_off:Control enabled|" +
            "!read_only_mode:Blocked: watch only|!user_interrupted:Stopped by you|!locked:Screen locked|!target_elevated:Blocked: admin window|!stale_layout:Layout changed|!inactive_session:Inactive session"
        ).Split('|');

        public static string FormatHumanAction(ActionLogEntry e)
        {
            string k1 = (!e.Ok && !string.IsNullOrEmpty(e.ShortErr)) ? ("!" + e.ShortErr + ":") : null;
            string k2 = e.Action + ":";
            string m2 = null;
            for (int i = 0; i < HumanPairs.Length; i++)
            {
                string p = HumanPairs[i];
                if (k1 != null && p.StartsWith(k1, StringComparison.Ordinal)) return p.Substring(k1.Length);
                if (m2 == null && p.StartsWith(k2, StringComparison.Ordinal)) m2 = p.Substring(k2.Length);
            }
            return m2 ?? e.Action;
        }

        public static string FormatEntries(List<ActionLogEntry> entries)
        {
            if (entries == null || entries.Count == 0) return "";
            StringBuilder sb = new StringBuilder(entries.Count * 56);
            for (int i = 0; i < entries.Count; i++)
            {
                ActionLogEntry e = entries[i];
                string st = e.Ok ? "OK" : (e.ShortErr == "read_only_mode" ? "RO" : (e.ShortErr == "user_interrupted" ? "STOP" : ("ERR " + (e.ShortErr ?? "error"))));
                sb.AppendFormat(CultureInfo.InvariantCulture, "{0:HH:mm:ss}  {1,-22}{2,5}ms  {3}\r\n",
                    new DateTime(e.UtcTicks, DateTimeKind.Utc).ToLocalTime(), FormatHumanAction(e), e.ExecMs, st);
            }
            return sb.ToString();
        }
    }

    internal static class TrayUi
    {
        public const int STATE_IDLE = 0;
        public const int STATE_ACTIVE = 1;
        public const int STATE_PAUSED = 2;
        public const int STATE_READONLY = 3;

        public const uint WM_ERASEBKGND = 0x0014u;
        public const uint WM_ENDSESSION = 0x0016u;
        public const uint WM_CANCELMODE = 0x001Fu;
        public const uint WM_NCLBUTTONDOWN = 0x00A1u;
        public const uint WM_DPICHANGED = 0x02E0u;
        public const uint WM_TRAY_STATE = 0x8001u;
        public const uint WM_TRAY_SHOW = 0x8002u;
        public const uint WM_TRAY_QUIT = 0x8003u;
        public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011u;
        public const int ACTIVE_HOLD_MS = 1500;

        private const long HWND_STOPPED = -1L;
        private static volatile bool _enabled = false;
        private static volatile bool _stopRequested = false;
        private static volatile bool _allowCapture = false;
        private static long _trayMsgHwndRaw = 0L;
        internal static long _panelHwndRaw = 0L;
        private static int _inFlightOps = 0;
        private static long _lastActionTicks = 0L;
        internal static int _notifiedActive = 0;
        private static Thread _trayThread;

        public static bool IsEnabled { get { return _enabled; } }
        public static bool IsStopRequested { get { return _stopRequested; } }
        public static int InFlightOps { get { return Interlocked.CompareExchange(ref _inFlightOps, 0, 0); } }

        internal static bool TryPublishMessageHwnd(IntPtr hwnd)
        {
            long h = hwnd.ToInt64();
            return (h != 0L && h != HWND_STOPPED) && Interlocked.CompareExchange(ref _trayMsgHwndRaw, h, 0L) == 0L;
        }

        internal static void ClearMessageHwnd(IntPtr hwnd)
        {
            long h = hwnd.ToInt64();
            if (h != 0L && h != HWND_STOPPED) Interlocked.CompareExchange(ref _trayMsgHwndRaw, 0L, h);
        }

        internal static bool IsTruthyEnv(string name)
        {
            string v = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrEmpty(v)) return false;
            string s = v.Trim().ToLowerInvariant();
            return s != "0" && s != "false" && s != "no" && s != "off";
        }

        internal static uint GetEffectiveOsBuild()
        {
            if (IsTruthyEnv("SKYDESK_TRAY_WIN10_FALLBACK")) return 19045u;
            return Win32.GetWindowsBuildNumber();
        }

        public static bool CanHostTrayUi()
        {
            if (IsTruthyEnv("SKYDESK_NO_TRAY") || IsTruthyEnv("WIN_SSH_GUI_NO_TRAY")) return false;
            if (Program.SelfSid == 0) return false;
            if (!Environment.UserInteractive) return false;
            string[] ciVars = ("CI|" + "GITHUB_ACTIONS" + "|TF_BUILD|BUILD_BUILDID|JENKINS_URL|GITLAB_CI").Split('|');
            for (int i = 0; i < ciVars.Length; i++)
            {
                if (IsTruthyEnv(ciVars[i])) return false;
            }
            try
            {
                IntPtr hWinsta = Win32.GetProcessWindowStation();
                if (hWinsta == IntPtr.Zero) return false;
                byte[] flagBuf = new byte[16];
                uint needFlags;
                if (!Win32.GetUserObjectInformation(hWinsta, 1 /* UOI_FLAGS */, flagBuf, 12u, out needFlags) || needFlags < 12u)
                    return false;
                int winstaFlags = BitConverter.ToInt32(flagBuf, 8);
                if ((winstaFlags & 1 /* WSF_VISIBLE */) == 0) return false;

                byte[] nameBuf = new byte[256];
                uint needName;
                if (!Win32.GetUserObjectInformation(hWinsta, 2 /* UOI_NAME */, nameBuf, (uint)nameBuf.Length, out needName) || needName < 2u)
                    return false;
                int byteLen = (int)Math.Min((uint)nameBuf.Length, needName);
                string wsName = Encoding.Unicode.GetString(nameBuf, 0, byteLen).TrimEnd('\0');
                if (!wsName.StartsWith("WinSta0", StringComparison.OrdinalIgnoreCase)) return false;
            }
            catch (Exception) { return false; }
            return true;
        }

        public static bool NotifyExistingInstanceShow(int port)
        {
            try
            {
                IntPtr h = Win32.FindWindow(null, "SkyDeskTrayMsg_" + port);
                if (h != IntPtr.Zero)
                {
                    uint pid;
                    Win32.GetWindowThreadProcessId(h, out pid);
                    if (pid != 0u) Win32.AllowSetForegroundWindow(unchecked((int)pid));
                    Win32.PostMessage(h, WM_TRAY_SHOW, IntPtr.Zero, IntPtr.Zero);
                    return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        public static void ShowAlreadyRunningHeadlessNotice(int port)
        {
            try
            {
                MessageBox.Show(
                    "SkyDesk is already running headless on 127.0.0.1:" + port + " (no tray icon).\nRestart with --tray to open the Control Panel.",
                    "SkyDesk",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            catch (Exception) { }
        }

        private static int _startPort;
        private static bool _startAutoShow;

        public static void Start(int port, bool allowCapture, bool autoShowPanel)
        {
            if (!CanHostTrayUi()) return;
            _allowCapture = allowCapture;
            _startPort = port;
            _startAutoShow = autoShowPanel;
            _stopRequested = false;
            Interlocked.Exchange(ref _trayMsgHwndRaw, 0L);
            Interlocked.Exchange(ref _panelHwndRaw, 0L);
            Thread t = new Thread(RunTrayThread);
            t.Name = "SkyDesk-TrayUI";
            t.IsBackground = true;
            t.SetApartmentState(ApartmentState.STA);
            _trayThread = t;
            t.Start();
        }

        private static void OnTrayThreadException(object sender, ThreadExceptionEventArgs e)
        {
            // Suppress modal WinForms ThreadExceptionDialog so SkyDesk-TrayUI never blocks shutdown or controls
        }

        private static void RunTrayThread()
        {
            int port = _startPort;
            bool autoShowPanel = _startAutoShow;
            bool subEx = false;
            try
            {
                Win32.EnsureThreadDpiAware();
                bool hasTray = false;
                for (int i = 0; i < 10 && !_stopRequested; i++)
                {
                    if (Win32.FindWindow("Shell_TrayWnd", null) != IntPtr.Zero) { hasTray = true; break; }
                    Thread.Sleep(500);
                }
                if (!hasTray || _stopRequested || Interlocked.Read(ref _trayMsgHwndRaw) == HWND_STOPPED) return;

                Application.EnableVisualStyles();
                try { Application.SetCompatibleTextRenderingDefault(false); }
                catch (InvalidOperationException) { }
                try { Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException); }
                catch (InvalidOperationException) { }
                Application.ThreadException += OnTrayThreadException;
                subEx = true;

                using (TrayContext ctx = new TrayContext(port, _allowCapture))
                {
                    if (!ctx.TryActivate())
                    {
                        ctx.ShutdownOnUiThread();
                        return;
                    }
                    _enabled = true;
                    if (_stopRequested || Interlocked.Read(ref _trayMsgHwndRaw) == HWND_STOPPED)
                    {
                        _enabled = false;
                        ctx.ShutdownOnUiThread();
                        return;
                    }
                    ctx.SyncVisualState();
                    if (autoShowPanel) ctx.ShowPanel();
                    Application.Run(ctx);
                }
            }
            catch (Exception) { }
            finally
            {
                if (subEx)
                {
                    try { Application.ThreadException -= OnTrayThreadException; }
                    catch (Exception) { }
                }
                _enabled = false;
                Interlocked.Exchange(ref _panelHwndRaw, 0L);
            }
        }

        public static void StopAndJoin(int timeoutMs)
        {
            _stopRequested = true;
            _enabled = false;
            long prevPanel = Interlocked.Read(ref _panelHwndRaw);
            if (prevPanel != 0L)
            {
                try { Win32.PostMessage(new IntPtr(prevPanel), WM_CANCELMODE, IntPtr.Zero, IntPtr.Zero); }
                catch (Exception) { }
            }
            long prev = Interlocked.Exchange(ref _trayMsgHwndRaw, HWND_STOPPED);
            if (prev != 0L && prev != HWND_STOPPED)
            {
                IntPtr hwnd = new IntPtr(prev);
                try
                {
                    Win32.PostMessage(hwnd, WM_CANCELMODE, IntPtr.Zero, IntPtr.Zero);
                    Win32.PostMessage(hwnd, WM_TRAY_QUIT, IntPtr.Zero, IntPtr.Zero);
                }
                catch (Exception) { }
            }
            Thread t = _trayThread;
            if (t != null && t.IsAlive)
            {
                try { t.Join(timeoutMs); }
                catch (Exception) { }
            }
        }

        public static int GetVisualState()
        {
            if (Program.IsUiPaused) return STATE_PAUSED;
            if (Program.IsUiReadOnly) return STATE_READONLY;
            if (Interlocked.CompareExchange(ref _inFlightOps, 0, 0) > 0) return STATE_ACTIVE;
            long last = Interlocked.Read(ref _lastActionTicks);
            if (last > 0L && (DateTime.UtcNow.Ticks - last) < (long)ACTIVE_HOLD_MS * TimeSpan.TicksPerMillisecond)
                return STATE_ACTIVE;
            return STATE_IDLE;
        }

        private static readonly string[] StateLabels = "Ready|Working|Paused|Watch only".Split('|');

        public static string GetStateLabel(int st)
        {
            return (st >= 0 && st < StateLabels.Length) ? StateLabels[st] : "Ready";
        }

        public static bool BeginAction(string action)
        {
            if (!_enabled || action == "ping") return false;
            Interlocked.Increment(ref _inFlightOps);
            Interlocked.Exchange(ref _lastActionTicks, DateTime.UtcNow.Ticks);
            if (Interlocked.CompareExchange(ref _notifiedActive, 1, 0) == 0) NotifyStateChanged();
            return true;
        }

        public static void EndAction(string action, long execMs, bool ok, string errorCode)
        {
            if (!_enabled || action == "ping") return;
            Interlocked.Exchange(ref _lastActionTicks, DateTime.UtcNow.Ticks);
            if (Interlocked.Decrement(ref _inFlightOps) < 0) Interlocked.Exchange(ref _inFlightOps, 0);
            ActionLogRing.Record(action, execMs, ok, errorCode);
        }

        public static void RecordAction(string action, long execMs, bool ok, string errorCode)
        {
            if (_enabled) ActionLogRing.Record(action, execMs, ok, errorCode);
        }

        public static void NotifyStateChanged()
        {
            if (!_enabled) return;
            long raw = Interlocked.Read(ref _trayMsgHwndRaw);
            if (raw != 0L && raw != HWND_STOPPED)
            {
                try { Win32.PostMessage(new IntPtr(raw), WM_TRAY_STATE, IntPtr.Zero, IntPtr.Zero); }
                catch (Exception) { }
            }
        }

        public static bool CopyToClipboardSafe(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            try
            {
                Clipboard.SetDataObject(text, true, 3, 25);
                return true;
            }
            catch (ExternalException) { return false; }
            catch (Exception) { return false; }
        }

        public static bool IsUvxAvailable()
        {
            try
            {
                string up = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string lad = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string all = (string.IsNullOrEmpty(up) ? "" : up + "\\.local\\bin;" + up + "\\.cargo\\bin;") +
                             (string.IsNullOrEmpty(lad) ? "" : lad + "\\Microsoft\\WinGet\\Links;") +
                             (Environment.GetEnvironmentVariable("PATH") ?? "");
                string[] parts = all.Split(';');
                for (int i = 0; i < parts.Length; i++)
                {
                    string dir = parts[i].Trim().Trim('"');
                    if (dir.Length > 0 && File.Exists(Path.Combine(dir, "uvx.exe"))) return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        public static bool OpenConfigFolderSafe(string clientKey)
        {
            string hint = McpConfigBuilder.GetClientPathHint(clientKey);
            if (string.IsNullOrEmpty(hint) || hint.IndexOf('\\') < 0) return false;
            try
            {
                string cur = Environment.ExpandEnvironmentVariables(hint);
                string target = File.Exists(cur) ? cur : null;
                for (int g = 0; target == null && !string.IsNullOrEmpty(cur) && g < 8; g++)
                {
                    cur = Path.GetDirectoryName(cur);
                    if (!string.IsNullOrEmpty(cur) && Directory.Exists(cur)) target = cur;
                }
                if (string.IsNullOrEmpty(target)) return false;
                IntPtr pidl = Win32.ILCreateFromPathW(target);
                if (pidl == IntPtr.Zero) return false;
                try { return Win32.SHOpenFolderAndSelectItems(pidl, 0u, IntPtr.Zero, 0u) == 0; }
                finally { Win32.ILFree(pidl); }
            }
            catch (Exception) { return false; }
        }
    }

    internal sealed class TrayTheme
    {
        public readonly bool IsDark;
        public readonly int DwmBorderColorRef;
        private readonly Color[] _p;

        private static readonly uint[] PalDark = new uint[]
        {
            0xAC0F172Au, // 0 BaseGlass
            0x2EFFFFFFu, // 1 OuterBorder
            0xFF334155u, // 2 OuterBorderOpaque / MenuBorder
            0x1CFFFFFFu, // 3 Divider
            0x80162033u, // 4 CardFill
            0x26FFFFFFu, // 5 CardBorder
            0x7A1E2C44u, // 6 TileFill
            0xA52C3E5Cu, // 7 TileHover
            0xBE182438u, // 8 TilePressed
            0x28FFFFFFu, // 9 TileBorder
            0x54FFFFFFu, // 10 TileBorderHover
            0xA4090F1Cu, // 11 WellFill
            0x20FFFFFFu, // 12 WellBorder
            0xA8104266u, // 13 ChipSelFill
            0xFFF0F9FFu, // 14 ChipSelText
            0xFF38BDF8u, // 15 Accent
            0xFF60CDFCu, // 16 AccentHover
            0xFF071928u, // 17 AccentText
            0xFF34D399u, // 18 Emerald
            0xA010382Eu, // 19 EmeraldBg
            0xB92A8666u, // 20 EmeraldBorder
            0xFFF87171u, // 21 Coral
            0xA54C151Cu, // 22 CoralBg
            0xC3DC4444u, // 23 CoralBorder
            0xAF7F1D1Du, // 24 PausedTileFill
            0xCD992424u, // 25 PausedTileHover
            0xFFFBBF24u, // 26 Amber
            0xA04A300Cu, // 27 AmberBg
            0xC3D97706u, // 28 AmberBorder
            0xFFF8FAFCu, // 29 TextPrimary / MenuText
            0xFFCBD5E1u, // 30 TextSecondary
            0xFF94A3B8u, // 31 TextMuted / MenuMuted
            0x960F172Au, // 32 ToggleTrackOff
            0x9694A3B8u, // 33 ToggleBorderOff
            0xFFCBD5E1u, // 34 ToggleKnobOff
            0x24FFFFFFu, // 35 IconBtnHover
            0x6E94A3B8u, // 36 ScrollThumb
            0xD623344Fu, // 37 TabActiveFill
            0x5838BDF8u, // 38 TabActiveBorder
            0xFF273752u, // 39 MenuSel
        };

        private static readonly uint[] PalLight = new uint[]
        {
            0xCEF4F7FBu, // 0 BaseGlass
            0xD7CBD5E1u, // 1 OuterBorder
            0xFFCBD5E1u, // 2 OuterBorderOpaque / MenuBorder
            0x220F172Au, // 3 Divider
            0xDCFFFFFFu, // 4 CardFill
            0xE1CBD5E1u, // 5 CardBorder
            0xE8EEF4FAu, // 6 TileFill
            0xF6E2ECF7u, // 7 TileHover
            0xF6D5E3F2u, // 8 TilePressed
            0xE6CBD5E1u, // 9 TileBorder
            0xFF94A3B8u, // 10 TileBorderHover
            0xDCEBF1F7u, // 11 WellFill
            0xE1CBD5E1u, // 12 WellBorder
            0xEAE0F2FEu, // 13 ChipSelFill
            0xFF0369A1u, // 14 ChipSelText
            0xFF0284C7u, // 15 Accent
            0xFF0369A1u, // 16 AccentHover
            0xFFFFFFFFu, // 17 AccentText
            0xFF059669u, // 18 Emerald
            0xE8D1FAE5u, // 19 EmeraldBg
            0xFF6EE7B7u, // 20 EmeraldBorder
            0xFFDC2626u, // 21 Coral
            0xECFEE2E2u, // 22 CoralBg
            0xFFF87171u, // 23 CoralBorder
            0xECFEE2E2u, // 24 PausedTileFill
            0xF8FECACAu, // 25 PausedTileHover
            0xFFB45309u, // 26 Amber (high contrast on light)
            0xECFEF3C7u, // 27 AmberBg
            0xFFF59E0Bu, // 28 AmberBorder
            0xFF0F172Au, // 29 TextPrimary / MenuText
            0xFF334155u, // 30 TextSecondary
            0xFF526071u, // 31 TextMuted (#526071 WCAG AA >= 6.3:1)
            0xDCE2E8F0u, // 32 ToggleTrackOff
            0xFF94A3B8u, // 33 ToggleBorderOff
            0xFF475569u, // 34 ToggleKnobOff
            0x160F172Au, // 35 IconBtnHover
            0x7864748Bu, // 36 ScrollThumb
            0xFAFFFFFFu, // 37 TabActiveFill
            0x700284C7u, // 38 TabActiveBorder
            0xFFE0F2FEu, // 39 MenuSel
        };

        private TrayTheme(bool isDark)
        {
            IsDark = isDark;
            DwmBorderColorRef = isDark ? 0x00543B2B : 0x00E1D5CB;
            uint[] src = isDark ? PalDark : PalLight;
            _p = new Color[src.Length];
            for (int i = 0; i < src.Length; i++) _p[i] = Color.FromArgb(unchecked((int)src[i]));
        }

        public Color this[int idx] { get { return _p[idx]; } }
        public Color Opaque(int idx) { Color c = _p[idx]; return Color.FromArgb(255, c.R, c.G, c.B); }
        public Color Surf(int idx, bool glass) { return glass ? _p[idx] : Opaque(idx); }
        public Color Alpha(int idx, int a) { Color c = _p[idx]; return Color.FromArgb(a, c.R, c.G, c.B); }

        public static readonly TrayTheme Dark = new TrayTheme(true);
        public static readonly TrayTheme Light = new TrayTheme(false);

        public static TrayTheme ForMode(bool isDark) { return isDark ? Dark : Light; }

        public static bool DetectSystemDarkTheme()
        {
            string envTheme = Environment.GetEnvironmentVariable("SKYDESK_TRAY_THEME");
            if (!string.IsNullOrEmpty(envTheme))
            {
                string t = envTheme.Trim().ToLowerInvariant();
                if (t == "light") return false;
                if (t == "dark") return true;
            }
            try
            {
                object val = Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "AppsUseLightTheme",
                    null);
                if (val is int) return ((int)val) == 0;
            }
            catch (Exception) { }
            return true;
        }
    }

    internal static class TrayIconRenderer
    {
        public static readonly Color ColIdle = Color.FromArgb(56, 189, 248);      // #38BDF8
        public static readonly Color ColActive = Color.FromArgb(52, 211, 153);    // #34D399
        public static readonly Color ColPaused = Color.FromArgb(239, 68, 68);     // #EF4444
        public static readonly Color ColReadOnly = Color.FromArgb(245, 158, 11);  // #F59E0B
        private static readonly Color ColDarkBg = Color.FromArgb(15, 23, 42);     // #0F172A
        private static readonly Color ColFrame = Color.FromArgb(241, 245, 249);   // #F1F5F9

        private static Icon CreateOwnedIconFromBitmap(Bitmap bmp)
        {
            IntPtr hIcon = IntPtr.Zero;
            try
            {
                hIcon = bmp.GetHicon();
                using (Icon tmp = Icon.FromHandle(hIcon))
                {
                    return (Icon)tmp.Clone();
                }
            }
            finally
            {
                if (hIcon != IntPtr.Zero) Win32.DestroyIcon(hIcon);
            }
        }

        public static GraphicsPath CreateRoundedRectPath(float x, float y, float w, float h, float r)
        {
            if (w < 1f) w = 1f;
            if (h < 1f) h = 1f;
            float maxR = Math.Min(w, h) * 0.5f;
            float rad = r > maxR ? maxR : r;
            if (rad < 0.5f) rad = 0.5f;
            if (rad > maxR) rad = maxR;
            float d = rad * 2f;
            GraphicsPath gp = new GraphicsPath();
            gp.AddArc(x, y, d, d, 180f, 90f);
            gp.AddArc(x + w - d, y, d, d, 270f, 90f);
            gp.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
            gp.AddArc(x, y + h - d, d, d, 90f, 90f);
            gp.CloseFigure();
            return gp;
        }

        private static readonly Color[] StateCols = new Color[] { ColIdle, ColActive, ColPaused, ColReadOnly };
        private static readonly float[] LogoPlane = new float[] { 31.6f, 17.6f, 17.2f, 23.6f, 23.2f, 26.0f, 25.8f, 32.0f };
        private static readonly float[] IconFrame = new float[] { 6.2f, 5.2f, 3.3f, 5.2f, 3.3f, 12.4f, 11.0f, 12.4f, 11.0f, 10.2f };
        private static readonly float[] IconWing = new float[] { 13.5f, 2.6f, 7.2f, 5.4f, 9.8f, 7.1f, 11.4f, 9.6f };

        private static PointF[] ScalePts(float ox, float oy, float s, float[] xy)
        {
            PointF[] pts = new PointF[xy.Length / 2];
            for (int i = 0; i < pts.Length; i++) pts[i] = new PointF(ox + xy[i * 2] * s, oy + xy[i * 2 + 1] * s);
            return pts;
        }

        public static void DrawBrandLogo(Graphics g, RectangleF rc, bool isDark)
        {
            float s = rc.Width / 38f;
            float wx = rc.X + 7.5f * s, wy = rc.Y + 8.5f * s, ww = 21.5f * s, wh = 18.0f * s, wr = 3.2f * s, barH = 4.8f * s;
            using (Pen p = new Pen(isDark ? Color.FromArgb(52, 255, 255, 255) : Color.FromArgb(48, 15, 23, 42), Math.Max(1f, 1.1f * s)))
            using (SolidBrush br = new SolidBrush(ColFrame))
            {
                using (GraphicsPath bgPath = CreateRoundedRectPath(rc.X, rc.Y, rc.Width, rc.Height, 8f * s))
                using (LinearGradientBrush bgBr = new LinearGradientBrush(rc, Color.FromArgb(255, 22, 37, 64), Color.FromArgb(255, 11, 20, 38), LinearGradientMode.Vertical))
                {
                    g.FillPath(bgBr, bgPath);
                    g.DrawPath(p, bgPath);
                }

                p.Color = ColFrame; p.Width = Math.Max(1.3f, 1.6f * s);
                using (GraphicsPath winPath = CreateRoundedRectPath(wx, wy, ww, wh, wr)) g.DrawPath(p, winPath);
                using (GraphicsPath barPath = new GraphicsPath())
                {
                    float d = wr * 2f;
                    barPath.AddArc(wx, wy, d, d, 180f, 90f);
                    barPath.AddArc(wx + ww - d, wy, d, d, 270f, 90f);
                    barPath.AddLine(wx + ww, wy + barH, wx, wy + barH);
                    barPath.CloseFigure();
                    g.FillPath(br, barPath);
                }
                br.Color = Color.FromArgb(255, 16, 28, 48);
                float dotSz = 2.0f * s;
                g.FillEllipse(br, wx + 2.8f * s, wy + 1.5f * s, dotSz, dotSz);
                g.FillEllipse(br, wx + 6.2f * s, wy + 1.5f * s, dotSz, dotSz);

                PointF[] plane = ScalePts(rc.X, rc.Y, s, LogoPlane);
                p.Color = Color.FromArgb(255, 13, 24, 44); p.Width = Math.Max(2.2f, 3.0f * s); p.LineJoin = LineJoin.Round;
                g.DrawPolygon(p, plane);
                br.Color = ColIdle; g.FillPolygon(br, plane);
                p.Color = Color.FromArgb(180, 12, 74, 110); p.Width = Math.Max(0.8f, 0.9f * s);
                g.DrawLine(p, plane[0], plane[2]);
            }
        }

        public static Icon RenderStateIcon(int state, int size)
        {
            int px = size < 16 ? 16 : (size > 64 ? 64 : size);
            Color accent = (state >= 0 && state < 4) ? StateCols[state] : ColIdle;

            using (Bitmap bmp = new Bitmap(px, px, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                using (SolidBrush br = new SolidBrush(ColDarkBg))
                using (Pen p = new Pen(accent, Math.Max(1.1f, 1.25f * (px / 16f))))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.Clear(Color.Transparent);

                    float s = px / 16f;
                    using (GraphicsPath bgPath = CreateRoundedRectPath(0.6f * s, 0.6f * s, 14.8f * s, 14.8f * s, 3.4f * s))
                    {
                        g.FillPath(br, bgPath);
                        g.DrawPath(p, bgPath);
                    }

                    if (state == TrayUi.STATE_PAUSED)
                    {
                        br.Color = ColPaused;
                        using (GraphicsPath inner = CreateRoundedRectPath(2.0f * s, 2.0f * s, 12.0f * s, 12.0f * s, 2.4f * s)) g.FillPath(br, inner);
                        br.Color = Color.White;
                        g.FillRectangle(br, 4.7f * s, 4.2f * s, 2.4f * s, 7.6f * s);
                        g.FillRectangle(br, 8.9f * s, 4.2f * s, 2.4f * s, 7.6f * s);
                    }
                    else
                    {
                        p.Color = ColFrame; p.Width = Math.Max(1.2f, 1.45f * s);
                        p.StartCap = p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                        g.DrawLines(p, ScalePts(0f, 0f, s, IconFrame));
                        br.Color = accent;
                        g.FillPolygon(br, ScalePts(0f, 0f, s, IconWing));

                        if (state == TrayUi.STATE_ACTIVE || state == TrayUi.STATE_READONLY)
                        {
                            br.Color = ColDarkBg; g.FillEllipse(br, 9.5f * s, 9.5f * s, 5.5f * s, 5.5f * s);
                            br.Color = accent; g.FillEllipse(br, 10.4f * s, 10.4f * s, 3.7f * s, 3.7f * s);
                        }
                    }
                }
                return CreateOwnedIconFromBitmap(bmp);
            }
        }
    }

    internal static class McpConfigBuilder
    {
        public static readonly string[] ClientKeys = "claude_code|codex|claude_desktop|cursor|windsurf|antigravity".Split('|');
        public static readonly string[] ClientLabels = "Claude Code|Codex CLI|Claude Desktop|Cursor|Windsurf|Antigravity".Split('|');
        private static readonly string[] ClientPaths = (
            "Run in PowerShell / Terminal|%USERPROFILE%\\.codex\\config.toml|%APPDATA%\\Claude\\claude_desktop_config.json|" +
            "%USERPROFILE%\\.cursor\\mcp.json|%USERPROFILE%\\.codeium\\windsurf\\mcp_config.json|%USERPROFILE%\\.gemini\\config\\mcp_config.json"
        ).Split('|');
        public static readonly string[] Profiles = "core|realtime|full".Split('|');
        public static readonly string[] ProfileDescs = (
            "Recommended \u00B7 7 tools \u00B7 small context|Fast \u00B7 6 tools \u00B7 diffs & ROI|All 14 tools \u00B7 UIA, scroll, drag"
        ).Split('|');
        public static readonly string[] Motions = "off|subtle|natural|casual".Split('|');
        public static readonly string[] MotionDescs = (
            "Instant moves & typing \u00B7 fastest for automation|Slight curves & timing \u00B7 ~150 WPM|" +
            "Human curves & small overshoots \u00B7 ~95 WPM|Relaxed pace & visible corrections \u00B7 ~62 WPM"
        ).Split('|');
        public const string WingetUvInstallCmd = "winget install --id=astral-sh.uv -e";

        private static List<string> BuildUvxArgs(string profile, string motion, int port)
        {
            List<string> args = new List<string>(new string[] { "--from", "skydesk", "skydesk-mcp", "--local", "--auto-init" });
            if (!string.IsNullOrEmpty(profile) && profile != "full") { args.Add("--profile"); args.Add(profile); }
            if (!string.IsNullOrEmpty(motion) && motion != "off") { args.Add("--human"); args.Add(motion); }
            if (port != 18799) { args.Add("--gui-port"); args.Add(port.ToString(CultureInfo.InvariantCulture)); }
            string actualTok = Program.TokenPath;
            if (!string.IsNullOrEmpty(actualTok))
            {
                string fullActual = actualTok, defTok = "";
                try { fullActual = Path.GetFullPath(actualTok); } catch (Exception) { }
                try
                {
                    string lad = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (!string.IsNullOrEmpty(lad)) defTok = Path.GetFullPath(lad + "\\win-ssh-gui\\win-ssh-gui.token");
                }
                catch (Exception) { }
                if (string.IsNullOrEmpty(defTok) || !string.Equals(fullActual, defTok, StringComparison.OrdinalIgnoreCase))
                {
                    args.Add("--token-file");
                    args.Add(fullActual);
                }
            }
            return args;
        }

        public static string GetClientPathHint(string clientKey)
        {
            int idx = Array.IndexOf(ClientKeys, clientKey);
            return idx >= 0 ? ClientPaths[idx] : "";
        }

        public static string GetPasteHint(string clientKey)
        {
            if (clientKey == "claude_code") return "Paste and run in PowerShell / Terminal";
            if (clientKey == "codex") return "Paste into config.toml, then restart Codex";
            return "Paste inside \"mcpServers\", then restart app";
        }

        public static string BuildSnippet(string clientKey, string profile, string motion, int port)
        {
            List<string> args = BuildUvxArgs(profile, motion, port);
            StringBuilder sb = new StringBuilder(160);
            if (clientKey == "claude_code")
            {
                sb.Append("claude mcp add skydesk -- uvx");
                for (int i = 0; i < args.Count; i++)
                {
                    string a = args[i];
                    sb.Append(' ').Append(a.IndexOfAny(new char[] { ' ', '\t', '"', '&', '|', ';', '$', '(', ')' }) >= 0 ? ("\"" + a.Replace("\"", "\\\"") + "\"") : a);
                }
                return sb.ToString();
            }
            bool toml = (clientKey == "codex");
            sb.Append(toml ? "[mcp_servers.skydesk]\r\ncommand = \"uvx\"\r\nargs = [" : "{\r\n  \"mcpServers\": {\r\n    \"skydesk\": {\r\n      \"command\": \"uvx\",\r\n      \"args\": [");
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                string esc = toml ? args[i].Replace("\\", "/") : args[i].Replace("\\", "\\\\");
                sb.Append('"').Append(esc.Replace("\"", "\\\"")).Append('"');
            }
            sb.Append(toml ? "]" : "]\r\n    }\r\n  }\r\n}");
            return sb.ToString();
        }
    }

    internal sealed class ThemedColorTable : ProfessionalColorTable
    {
        private readonly TrayTheme _t;
        public ThemedColorTable(TrayTheme t) { _t = t; }
        public override Color ToolStripDropDownBackground { get { return _t.Opaque(4); } }
        public override Color ImageMarginGradientBegin { get { return _t.Opaque(4); } }
        public override Color ImageMarginGradientMiddle { get { return _t.Opaque(4); } }
        public override Color ImageMarginGradientEnd { get { return _t.Opaque(4); } }
        public override Color MenuBorder { get { return _t[2]; } }
        public override Color MenuItemBorder { get { return _t[15]; } }
        public override Color MenuItemSelected { get { return _t[39]; } }
        public override Color MenuItemSelectedGradientBegin { get { return _t[39]; } }
        public override Color MenuItemSelectedGradientEnd { get { return _t[39]; } }
        public override Color SeparatorDark { get { return _t[2]; } }
        public override Color SeparatorLight { get { return _t.Opaque(4); } }
        public override Color CheckBackground { get { return _t[15]; } }
        public override Color CheckSelectedBackground { get { return _t[16]; } }
    }

    internal sealed class ThemedMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly TrayTheme _t;
        public ThemedMenuRenderer(TrayTheme t) : base(new ThemedColorTable(t)) { _t = t; RoundedEdges = false; }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? _t[29] : _t[31];
            base.OnRenderItemText(e);
        }
        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = _t[31];
            base.OnRenderArrow(e);
        }
    }

    internal sealed class TrayMessageWindow : NativeWindow
    {
        private readonly TrayContext _owner;
        private readonly uint _wmTaskbarCreated;

        public TrayMessageWindow(TrayContext owner, int port)
        {
            _owner = owner;
            _wmTaskbarCreated = Win32.RegisterWindowMessage("TaskbarCreated");
            CreateParams cp = new CreateParams();
            cp.Caption = "SkyDeskTrayMsg_" + port;
            CreateHandle(cp);
        }

        protected override void WndProc(ref Message m)
        {
            uint msg = unchecked((uint)m.Msg);
            if (_wmTaskbarCreated != 0u && msg == _wmTaskbarCreated) { _owner.OnTaskbarCreated(); return; }
            if (msg == TrayUi.WM_TRAY_STATE) { _owner.OnStateMessage(); return; }
            if (msg == TrayUi.WM_TRAY_SHOW) { _owner.ShowPanel(); return; }
            if (msg == TrayUi.WM_TRAY_QUIT)
            {
                if (!Program.IsRunning || TrayUi.IsStopRequested) _owner.ShutdownOnUiThread();
                return;
            }
            if (msg == TrayUi.WM_ENDSESSION)
            {
                if (m.WParam != IntPtr.Zero)
                {
                    Program.RequestShutdownFromUi();
                    _owner.ShutdownOnUiThread();
                }
                return;
            }
            base.WndProc(ref m);
        }
    }

    internal sealed class TrayContext : ApplicationContext
    {
        private readonly int _port;
        private readonly bool _allowCapture;
        private readonly TrayMessageWindow _msgWin;
        private readonly Icon[] _stateIcons = new Icon[4];
        private readonly Icon _windowIcon;
        private readonly NotifyIcon _notifyIcon;
        private readonly ContextMenuStrip _menu;
        private readonly Font _boldMenuFont;
        private readonly ToolStripMenuItem _miPause;
        private readonly ToolStripMenuItem _miReadOnly;
        private readonly ToolStripMenuItem _miCopy;
        private readonly ToolStripMenuItem _miStatus;
        private readonly System.Windows.Forms.Timer _idleRevertTimer;
        private ControlPanelForm _panel;
        private int _lastVisualState = -1;
        private bool _shutDown = false;
        internal int ActiveTab = 0;
        internal string SelectedClient = "cursor";
        internal string SelectedProfile = "core";
        internal string SelectedMotion = "off";
        private bool _isDarkTheme;

        public bool IsDarkTheme
        {
            get { return _isDarkTheme; }
            set { _isDarkTheme = value; ApplyMenuTheme(); }
        }

        public TrayContext(int port, bool allowCapture)
        {
            _port = port;
            _allowCapture = allowCapture;
            _isDarkTheme = TrayTheme.DetectSystemDarkTheme();

            try
            {
                _msgWin = new TrayMessageWindow(this, port);

                int iconPx = Win32.GetSystemMetrics(49 /* SM_CXSMICON */);
                if (iconPx < 16 || iconPx > 48) iconPx = 16;
                for (int s = 0; s < 4; s++) _stateIcons[s] = TrayIconRenderer.RenderStateIcon(s, iconPx);
                _windowIcon = TrayIconRenderer.RenderStateIcon(TrayUi.STATE_IDLE, 32);

                _menu = new ContextMenuStrip();
                _menu.ShowImageMargin = true;
                ApplyMenuTheme();

                ToolStripMenuItem miOpen = new ToolStripMenuItem("Open Control Panel");
                _boldMenuFont = new Font(miOpen.Font, FontStyle.Bold);
                miOpen.Font = _boldMenuFont;
                miOpen.Tag = 1; miOpen.Click += OnMenuActionClick;

                _miPause = new ToolStripMenuItem("Stop Agent");
                _miPause.Tag = 2; _miPause.Click += OnMenuActionClick;

                _miReadOnly = new ToolStripMenuItem("Watch-Only Mode");
                _miReadOnly.Tag = 3; _miReadOnly.Click += OnMenuActionClick;

                _miCopy = new ToolStripMenuItem("Copy MCP Config");
                for (int i = 0; i < McpConfigBuilder.ClientKeys.Length; i++)
                {
                    ToolStripMenuItem sub = new ToolStripMenuItem(McpConfigBuilder.ClientLabels[i]);
                    sub.Tag = McpConfigBuilder.ClientKeys[i];
                    sub.Click += OnMenuActionClick;
                    _miCopy.DropDownItems.Add(sub);
                }

                _miStatus = new ToolStripMenuItem("127.0.0.1:" + _port + " | Ready");
                _miStatus.Enabled = false;

                ToolStripMenuItem miQuit = new ToolStripMenuItem("Stop SkyDesk");
                miQuit.Tag = 4; miQuit.Click += OnMenuActionClick;

                _menu.Items.AddRange(new ToolStripItem[] { miOpen, new ToolStripSeparator(), _miPause, _miReadOnly, _miCopy, new ToolStripSeparator(), _miStatus, miQuit });
                _menu.Opening += OnMenuOpening;

                _notifyIcon = new NotifyIcon();
                _notifyIcon.ContextMenuStrip = _menu;
                _notifyIcon.MouseClick += OnTrayMouseClick;

                _idleRevertTimer = new System.Windows.Forms.Timer();
                _idleRevertTimer.Interval = TrayUi.ACTIVE_HOLD_MS;
                _idleRevertTimer.Tick += OnIdleRevertTick;
            }
            catch
            {
                ShutdownOnUiThread();
                throw;
            }
        }

        private void OnMenuActionClick(object sender, EventArgs e)
        {
            ToolStripItem item = sender as ToolStripItem;
            if (item == null || item.Tag == null) return;
            string cKey = item.Tag as string;
            if (cKey != null) { TrayUi.CopyToClipboardSafe(McpConfigBuilder.BuildSnippet(cKey, SelectedProfile, SelectedMotion, _port)); return; }
            int id = (int)item.Tag;
            if (id == 1) ShowPanel();
            else if (id == 2) TogglePauseFromTray();
            else if (id == 3)
            {
                bool wantRo = Program.IsUiPaused || !Program.IsUiReadOnly;
                if (Program.IsUiReadOnly != wantRo) Program.SetUiReadOnly(wantRo);
                if (Program.IsUiPaused) Program.SetUiPaused(false, false);
                SyncVisualState();
                if (_panel != null && !_panel.IsDisposed) _panel.RefreshImmediate();
            }
            else if (id == 4) RequestQuit();
        }

        private void OnMenuOpening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            _miPause.Text = Program.IsUiPaused ? (Program.IsUiReadOnly ? "Resume Watch-Only" : "Resume Control") : "Stop Agent";
            _miReadOnly.Checked = !Program.IsUiPaused && Program.IsUiReadOnly;
            _miCopy.Text = "Copy MCP Config (" + SelectedProfile + ")";
            _miStatus.Text = "127.0.0.1:" + _port + " | " + TrayUi.GetStateLabel(TrayUi.GetVisualState());
        }

        private void OnTrayMouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) TogglePanel();
            else if (e.Button == MouseButtons.Middle) TogglePauseFromTray();
        }

        private void OnPanelFormClosed(object sender, FormClosedEventArgs e)
        {
            ControlPanelForm closed = sender as ControlPanelForm;
            if (object.ReferenceEquals(_panel, closed)) _panel = null;
            Interlocked.Exchange(ref TrayUi._panelHwndRaw, 0L);
            if (closed != null && !closed.IsDisposed) closed.Dispose();
        }

        private void TogglePauseFromTray()
        {
            Program.SetUiPaused(!Program.IsUiPaused, false);
            SyncVisualState();
            if (_panel != null && !_panel.IsDisposed) _panel.RefreshImmediate();
        }

        private void ApplyMenuTheme()
        {
            if (_menu == null || _menu.IsDisposed) return;
            TrayTheme t = TrayTheme.ForMode(_isDarkTheme);
            _menu.Renderer = new ThemedMenuRenderer(t);
            _menu.BackColor = t.Opaque(4);
            _menu.ForeColor = t[29];
        }

        public bool TryActivate()
        {
            if (_shutDown || _msgWin == null || _msgWin.Handle == IntPtr.Zero) return false;
            if (!TrayUi.TryPublishMessageHwnd(_msgWin.Handle)) return false;
            SyncVisualState();
            _notifyIcon.Visible = true;
            return true;
        }

        public void OnTaskbarCreated()
        {
            if (_shutDown || _notifyIcon == null) return;
            try
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Visible = true;
            }
            catch (Exception) { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) ShutdownOnUiThread();
            base.Dispose(disposing);
        }

        public void OnStateMessage()
        {
            if (_shutDown) return;
            SyncVisualState();
            if (_panel != null && !_panel.IsDisposed) _panel.RefreshImmediate();
        }

        public void SyncVisualState()
        {
            if (_shutDown) return;
            int st = TrayUi.GetVisualState();
            if (st != _lastVisualState)
            {
                _lastVisualState = st;
                _notifyIcon.Icon = _stateIcons[st];
                string tip = "SkyDesk " + Program.AppVersion + " | :" + _port + " | " + TrayUi.GetStateLabel(st);
                if (tip.Length > 63) tip = tip.Substring(0, 63);
                _notifyIcon.Text = tip;
            }
            if (st == TrayUi.STATE_ACTIVE)
            {
                if (!_idleRevertTimer.Enabled) _idleRevertTimer.Start();
            }
            else
            {
                if (_idleRevertTimer.Enabled) _idleRevertTimer.Stop();
                Interlocked.Exchange(ref TrayUi._notifiedActive, 0);
            }
        }

        private void OnIdleRevertTick(object sender, EventArgs e)
        {
            if (_shutDown) { _idleRevertTimer.Stop(); return; }
            int st = TrayUi.GetVisualState();
            if (st != TrayUi.STATE_ACTIVE)
            {
                _idleRevertTimer.Stop();
                Interlocked.Exchange(ref TrayUi._notifiedActive, 0);
                SyncVisualState();
                if (_panel != null && !_panel.IsDisposed) _panel.RefreshImmediate();
            }
        }

        public void TogglePanel()
        {
            if (_shutDown) return;
            if (_panel != null && !_panel.IsDisposed && _panel.Visible)
            {
                if (_panel.WindowState == FormWindowState.Minimized)
                {
                    ShowPanel();
                    return;
                }
                bool wasForeground = (Win32.GetForegroundWindow() == _panel.Handle) ||
                    ((DateTime.UtcNow.Ticks - _panel.LastDeactivateTicks) < 400L * TimeSpan.TicksPerMillisecond);
                if (wasForeground)
                {
                    _panel.Close();
                    return;
                }
            }
            ShowPanel();
        }

        public void ShowPanel()
        {
            if (_shutDown) return;
            if (_panel == null || _panel.IsDisposed)
            {
                _panel = new ControlPanelForm(this, _port, _allowCapture, _windowIcon);
                _panel.FormClosed += OnPanelFormClosed;
                _panel.Show();
            }
            else
            {
                if (_panel.WindowState == FormWindowState.Minimized) _panel.WindowState = FormWindowState.Normal;
                _panel.Show();
            }
            _panel.Activate();
            Win32.SetForegroundWindow(_panel.Handle);
        }

        public void RequestQuit()
        {
            Program.RequestShutdownFromUi();
            if (_msgWin != null && _msgWin.Handle != IntPtr.Zero)
            {
                Win32.PostMessage(_msgWin.Handle, TrayUi.WM_TRAY_QUIT, IntPtr.Zero, IntPtr.Zero);
            }
            else
            {
                ShutdownOnUiThread();
            }
        }

        private static void SafeDispose(IDisposable d)
        {
            if (d != null) { try { d.Dispose(); } catch (Exception) { } }
        }

        public void ShutdownOnUiThread()
        {
            if (_shutDown) return;
            _shutDown = true;
            if (_msgWin != null && _msgWin.Handle != IntPtr.Zero)
                TrayUi.ClearMessageHwnd(_msgWin.Handle);
            Interlocked.Exchange(ref TrayUi._panelHwndRaw, 0L);

            if (_idleRevertTimer != null) { try { _idleRevertTimer.Stop(); } catch (Exception) { } SafeDispose(_idleRevertTimer); }
            ControlPanelForm p = _panel;
            _panel = null;
            if (p != null) { try { if (!p.IsDisposed) p.Close(); } catch (Exception) { } SafeDispose(p); }
            if (_menu != null) { try { _menu.Close(); } catch (Exception) { } SafeDispose(_menu); }
            SafeDispose(_boldMenuFont);
            if (_notifyIcon != null)
            {
                try { _notifyIcon.Visible = false; _notifyIcon.Icon = null; _notifyIcon.Dispose(); }
                catch (Exception) { }
            }
            for (int i = 0; i < _stateIcons.Length; i++) { SafeDispose(_stateIcons[i]); _stateIcons[i] = null; }
            SafeDispose(_windowIcon);
            if (_msgWin != null && _msgWin.Handle != IntPtr.Zero) { try { _msgWin.DestroyHandle(); } catch (Exception) { } }
            ExitThread();
            Application.ExitThread();
        }
    }

    internal sealed class ControlPanelForm : Form
    {
        private const int HIT_NONE = 0;
        private const int HIT_HEADER = 1;
        private const int HIT_HELP = 2;
        private const int HIT_THEME = 3;
        private const int HIT_CLOSE = 4;
        private const int HIT_TAB_0 = 5;
        private const int HIT_TAB_1 = 6;
        private const int HIT_MODE_BASE = 10;    // 10=Control, 11=Watch only, 12=Stop
        private const int HIT_PROF_BASE = 15;    // 15..17
        private const int HIT_MOTION_BASE = 20;  // 20..23
        private const int HIT_CLIENT_BASE = 30;  // 30..35
        private const int HIT_PATH_BOX = 40;
        private const int HIT_COPY_MCP = 41;
        private const int HIT_COPY_UV = 42;
        private const int HIT_COPY_DIAG = 43;
        private const int HIT_COPY_LOG = 44;
        private const int HIT_CLEAR_LOG = 45;
        private const int HIT_HELP_BACK = 46;
        private const int HIT_QUIT = 47;
        private const int HIT_ROW_BASE = 60;     // 60..65

        private const int FEED_VISIBLE_ROWS = 6;
        private const int SPARK_MAX_POINTS = 24;
        private const int DEMO_PTS = 36;

        private const int F_TITLE = 0;
        private const int F_SECTION = 1;
        private const int F_BOLD = 2;
        private const int F_REG = 3;
        private const int F_SMALL = 4;
        private const int F_MONO_SM = 5;

        private static readonly string FontDisplayFamily;
        private static readonly bool FontDisplayIsSemibold;
        private static readonly string FontSemiFamily;
        private static readonly bool FontSemiIsSemibold;
        private static readonly string FontTextFamily;
        private static readonly string FontMonoFamily;
        private static readonly float[] FontPx = new float[] { 18.0f, 13.0f, 12.0f, 12.0f, 11.5f, 11.5f };
        private static readonly float[] FontMinPx = new float[] { 14f, 11f, 10.5f, 10.5f, 10.5f, 10.5f };
        private static readonly string[] ModeLabels = new string[] { "Control", "Watch only", "Stop" };
        private static readonly string[] FirstRunSteps = "Open Connect tab|Copy config into Cursor or Claude|Ask your AI: \"Take a screenshot\"".Split('|');
        private static readonly string[] DemoSpeedLabels = "Instant|150 WPM|95 WPM|62 WPM".Split('|');
        private static readonly float[] DemoParams = new float[]
        {
            0f, 0f, 0f, 0.025f,
            -10f, 4f, 0.5f, 0.026f,
            -22f, 14f, 1.2f, 0.017f,
            -30f, 22f, 2.2f, 0.012f
        };
        private static readonly string[] HelpModeDescs = (
            "Agent can see your screen and act|Screenshots & UI reads only, input blocked|Blocks all input & aborts active commands"
        ).Split('|');
        private static readonly int[] HelpModeCols = new int[] { 15, 26, 21 };
        private static readonly string[] HelpKeyCaps = "Ctrl+Alt+Pause|Middle-click|P, R, Ctrl+1/2".Split('|');
        private static readonly string[] HelpKeyDescs = (
            "Kill-switch during active commands|Instant Stop / Resume on tray icon|Quick panel shortcuts (Esc hides)"
        ).Split('|');
        private static readonly short[] FixedRects = new short[]
        {
            0, 0, 440, 62,     // 0 Header
            324, 17, 28, 28,   // 1 Help
            358, 17, 28, 28,   // 2 Theme
            392, 17, 28, 28,   // 3 Close
            20, 73, 200, 26,   // 4 Tab0
            220, 73, 200, 26,  // 5 Tab1
            300, 319, 52, 24,  // 6 CopyLog
            358, 319, 50, 24,  // 7 ClearLog
            24, 350, 392, 182, // 8 FeedWell
            32, 362, 252, 36,  // 9 PathBox
            292, 362, 116, 36, // 10 CopyMcp
            212, 405, 196, 26, // 11 CopyUv
            290, 468, 118, 26, // 12 CopyDiag
            356, 316, 52, 24,  // 13 HelpBack
            324, 553, 100, 26  // 14 Quit
        };
        private static readonly string[] StaticHints = (
            "Modes & motion preview (?)|Switch Dark / Light theme|Hide panel (runs in tray)|Overview & history (Ctrl+1)|MCP config & status (Ctrl+2)|" +
            "Open config folder|Copy MCP config|Copy winget install|Copy diagnostics|Copy history|Reset counters & history|Return to panel (Esc)|Stop SkyDesk completely"
        ).Split('|');
        private const string DemoSampleText = "Hello SkyDesk";
        private static readonly Color ColWin11CloseHover = Color.FromArgb(255, 196, 43, 28);
        private static readonly Color ColWin11ClosePress = Color.FromArgb(255, 168, 35, 21);

        static ControlPanelForm()
        {
            HashSet<string> installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (InstalledFontCollection ifc = new InstalledFontCollection())
                    foreach (FontFamily ff in ifc.Families) installed.Add(ff.Name);
            }
            catch (Exception) { }
            FontDisplayFamily = PickFont(installed, "Segoe UI Variable Display Semibold|Segoe UI Semibold|" + "Segoe UI Variable Display" + "|Segoe UI", "Segoe UI");
            FontDisplayIsSemibold = (FontDisplayFamily.IndexOf("Semibold", StringComparison.OrdinalIgnoreCase) >= 0);
            FontSemiFamily = PickFont(installed, "Segoe UI Variable Text Semibold|Segoe UI Semibold|" + "Segoe UI Variable Text" + "|Segoe UI", "Segoe UI");
            FontSemiIsSemibold = (FontSemiFamily.IndexOf("Semibold", StringComparison.OrdinalIgnoreCase) >= 0);
            FontTextFamily = PickFont(installed, "Segoe UI Variable Text" + "|Segoe UI", "Segoe UI");
            FontMonoFamily = PickFont(installed, "Cascadia Mono" + "|Consolas", "Consolas");
        }

        private static string PickFont(HashSet<string> installed, string candidates, string fallback)
        {
            string[] parts = candidates.Split('|');
            for (int i = 0; i < parts.Length; i++) if (installed.Contains(parts[i])) return parts[i];
            return fallback;
        }

        private readonly TrayContext _ctx;
        private readonly int _port;
        private readonly bool _allowCapture;
        private readonly uint _osBuild;
        private readonly bool _isWin11;
        private bool _backdropActive = false;

        private float _scale = 1.0f;
        private bool _suppressDpiReposition = false;
        internal long LastDeactivateTicks = 0L;

        private readonly Font[] _fonts = new Font[6];
        private readonly DibSurface _surface = new DibSurface();
        private Region _win10Region;

        // Scaled hit rectangles (fixed array + segmented groups)
        private readonly Rectangle[] _rcFix = new Rectangle[15];
        private readonly Rectangle[] _rcModes = new Rectangle[3];
        private readonly Rectangle[] _rcProfs = new Rectangle[3];
        private readonly Rectangle[] _rcMotions = new Rectangle[4];
        private readonly Rectangle[] _rcHelpMotions = new Rectangle[4];
        private readonly Rectangle[] _rcClients = new Rectangle[6];

        // Pre-allocated demo trajectory buffers (zero per-frame allocations)
        private readonly PointF[] _demoCurve = new PointF[DEMO_PTS];
        private readonly PointF[] _demoArrow = new PointF[4];
        private readonly System.Windows.Forms.Timer _refreshTimer;
        private readonly System.Windows.Forms.Timer _helpAnimTimer;
        private readonly List<ActionLogEntry> _entries = new List<ActionLogEntry>(44);
        private readonly int[] _sparkBuf = new int[SPARK_MAX_POINTS];
        private readonly long[] _fbUntil = new long[4]; // 0=Mcp, 1=Uv, 2=Diag, 3=Log

        private bool _showHelp = false;
        private float _demoPhase = 0.55f;
        private long _lastSeenSeq = -1L;
        private long _lastSeenCleared = -1L;
        private int _tickCount = 0;
        private int _feedScroll = 0;
        private int _hoverId = HIT_NONE;
        private int _pressedId = HIT_NONE;

        private bool _copyMcpOk = true;
        private double _privRamMb = 0.0;
        private bool _isLocked = false;
        private bool _hasUvx = true;
        private bool _uvxChecked = false;
        private Graphics _g;
        private TrayTheme _t;
        private bool _glass;
        private long _now;

        public ControlPanelForm(TrayContext ctx, int port, bool allowCapture, Icon winIcon)
        {
            _ctx = ctx;
            _port = port;
            _allowCapture = allowCapture;
            _osBuild = TrayUi.GetEffectiveOsBuild();
            _isWin11 = (_osBuild >= 22000u);

            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            KeyPreview = true;
            BackColor = Color.Black;
            Text = "SkyDesk Control Panel";
            if (winIcon != null) Icon = winIcon;

            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.OptimizedDoubleBuffer, false);

            _refreshTimer = new System.Windows.Forms.Timer();
            _refreshTimer.Interval = 350;
            _refreshTimer.Tick += OnRefreshTick;

            _helpAnimTimer = new System.Windows.Forms.Timer();
            _helpAnimTimer.Interval = 30;
            _helpAnimTimer.Tick += OnHelpAnimTick;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                if (_showHelp) SetHelpVisible(false);
                else Close();
                return;
            }
            if (e.Control && (e.KeyCode == Keys.D1 || e.KeyCode == Keys.D2))
            {
                e.Handled = true;
                SwitchTab(e.KeyCode == Keys.D1 ? 0 : 1);
                return;
            }
            if (!e.Control && !e.Alt && e.KeyCode == Keys.P)
            {
                e.Handled = true;
                Program.SetUiPaused(!Program.IsUiPaused, false);
                _ctx.SyncVisualState();
                RefreshImmediate();
                return;
            }
            if (!e.Control && !e.Alt && e.KeyCode == Keys.R)
            {
                e.Handled = true;
                bool wantRo = Program.IsUiPaused || !Program.IsUiReadOnly;
                if (Program.IsUiReadOnly != wantRo) Program.SetUiReadOnly(wantRo);
                if (Program.IsUiPaused) Program.SetUiPaused(false, false);
                _ctx.SyncVisualState();
                RefreshImmediate();
                return;
            }
            if (e.KeyCode == Keys.F1 || (!e.Control && !e.Alt && e.KeyCode == Keys.OemQuestion))
            {
                e.Handled = true;
                SetHelpVisible(!_showHelp);
            }
        }

        private void SwitchTab(int tab)
        {
            bool changed = (_ctx.ActiveTab != tab) || _showHelp;
            _ctx.ActiveTab = tab;
            if (_showHelp) SetHelpVisible(false);
            if (changed)
            {
                if (tab == 1) EnsureConnectData();
                Invalidate();
            }
        }

        private void SetHelpVisible(bool vis)
        {
            if (_showHelp == vis) return;
            _showHelp = vis;
            _hoverId = HIT_NONE;
            _pressedId = HIT_NONE;
            if (_showHelp) { _demoPhase = 0.52f; _helpAnimTimer.Start(); }
            else _helpAnimTimer.Stop();
            Invalidate();
        }

        private void OnHelpAnimTick(object sender, EventArgs e)
        {
            if (!_showHelp || IsDisposed || WindowState == FormWindowState.Minimized) { _helpAnimTimer.Stop(); return; }
            _demoPhase += DemoParams[Math.Max(0, Array.IndexOf(McpConfigBuilder.Motions, _ctx.SelectedMotion)) * 4 + 3];
            if (_demoPhase >= 1.0f) _demoPhase -= 1.0f;
            Invalidate();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            LastDeactivateTicks = DateTime.UtcNow.Ticks;
            base.OnDeactivate(e);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                if (!_isWin11) cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
                return cp;
            }
        }

        private static uint GetTargetMonitorDpiSafe(IntPtr hwnd, out IntPtr targetMonitor)
        {
            targetMonitor = IntPtr.Zero;
            uint dx, dy;
            try
            {
                Win32.EnsureThreadDpiAware();
                Win32.POINT pt;
                if (Win32.GetCursorPos(out pt))
                {
                    targetMonitor = Win32.MonitorFromPoint(pt, 2u);
                    if (targetMonitor != IntPtr.Zero && Win32.GetDpiForMonitor(targetMonitor, 0, out dx, out dy) == 0 && dx >= 72u && dx <= 480u)
                        return dx;
                }
            }
            catch (Exception) { }
            try
            {
                uint d = Win32.GetDpiForWindow(hwnd);
                if (d >= 72u && d <= 480u) return d;
                IntPtr hm = Win32.MonitorFromWindow(hwnd, 2u);
                if (hm != IntPtr.Zero && Win32.GetDpiForMonitor(hm, 0, out dx, out dy) == 0 && dx >= 72u && dx <= 480u) return dx;
            }
            catch (Exception) { }
            return 96u;
        }

        private void ApplyDwmAttributes()
        {
            if (!IsHandleCreated) return;
            TrayTheme t = TrayTheme.ForMode(_ctx.IsDarkTheme);
            int dark = t.IsDark ? 1 : 0;
            try
            {
                if (Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, 4) != 0)
                    Win32.DwmSetWindowAttribute(Handle, 19, ref dark, 4);
            }
            catch (Exception) { }

            if (!_isWin11) { _backdropActive = false; return; }

            try
            {
                int round = 2;
                Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, 4);
                int borderCol = t.DwmBorderColorRef;
                Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_BORDER_COLOR, ref borderCol, 4);

                if (_osBuild >= 22621u)
                {
                    Win32.MARGINS margins = new Win32.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                    int hrExt = Win32.DwmExtendFrameIntoClientArea(Handle, ref margins);
                    int acrylic = 3;
                    int hrBd = Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref acrylic, 4);
                    if (hrBd != 0)
                    {
                        int mica = 2;
                        hrBd = Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref mica, 4);
                    }
                    _backdropActive = (hrExt == 0 && hrBd == 0);
                }
                else _backdropActive = false;
            }
            catch (Exception) { _backdropActive = false; }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Interlocked.Exchange(ref TrayUi._panelHwndRaw, Handle.ToInt64());
            ApplyDwmAttributes();

            if (!_allowCapture)
            {
                try { Win32.SetWindowDisplayAffinity(Handle, TrayUi.WDA_EXCLUDEFROMCAPTURE); }
                catch (Exception) { }
            }

            IntPtr targetMon;
            uint dpi = GetTargetMonitorDpiSafe(Handle, out targetMon);
            ApplyDpiLayout(dpi / 96.0f, targetMon, null);
            _suppressDpiReposition = true;
            try
            {
                Win32.EnsureThreadDpiAware();
                IntPtr hm = targetMon;
                if (hm == IntPtr.Zero) { Win32.POINT pt; if (!Win32.GetCursorPos(out pt)) { pt.X = 0; pt.Y = 0; } hm = Win32.MonitorFromPoint(pt, 2u); }
                Win32.MONITORINFOEX mi = new Win32.MONITORINFOEX();
                mi.cbSize = (uint)Marshal.SizeOf(typeof(Win32.MONITORINFOEX));
                if (hm != IntPtr.Zero && Win32.GetMonitorInfo(hm, ref mi))
                {
                    int m = S(14);
                    Location = new Point(Math.Max(mi.rcWork.Left + m, mi.rcWork.Right - Width - m), Math.Max(mi.rcWork.Top + m, mi.rcWork.Bottom - Height - m));
                }
            }
            finally { _suppressDpiReposition = false; }
            if (_ctx.ActiveTab == 1) EnsureConnectData();
            RefreshImmediate();
            _refreshTimer.Start();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            Interlocked.Exchange(ref TrayUi._panelHwndRaw, 0L);
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            uint msg = unchecked((uint)m.Msg);
            if (msg == TrayUi.WM_ERASEBKGND)
            {
                m.Result = new IntPtr(1);
                return;
            }
            if (msg == TrayUi.WM_DPICHANGED && m.LParam != IntPtr.Zero)
            {
                int newDpi = m.WParam.ToInt32() & 0xFFFF;
                if (newDpi >= 72 && newDpi <= 480)
                {
                    float newScale = newDpi / 96.0f;
                    if (_suppressDpiReposition && Math.Abs(newScale - _scale) < 0.01f) return;
                    Win32.RECT r = (Win32.RECT)Marshal.PtrToStructure(m.LParam, typeof(Win32.RECT));
                    Win32.POINT cPt; cPt.X = (r.Left + r.Right) / 2; cPt.Y = (r.Top + r.Bottom) / 2;
                    IntPtr mon = Win32.MonitorFromPoint(cPt, 2u);
                    ApplyDpiLayout(newScale, mon, r);
                }
                return;
            }
            base.WndProc(ref m);
        }

        private int S(int px) { return (int)Math.Round(px * _scale); }
        private Rectangle R(int x, int y, int w, int h) { return new Rectangle(S(x), S(y), S(w), S(h)); }

        private void DisposeFonts()
        {
            for (int i = 0; i < _fonts.Length; i++)
            {
                if (_fonts[i] != null) { _fonts[i].Dispose(); _fonts[i] = null; }
            }
        }

        private void UpdateWin10Region()
        {
            if (!_isWin11 && (ClientSize.Width <= 1 || ClientSize.Height <= 1)) return;
            Region oldRgn = _win10Region;
            if (_isWin11)
            {
                if (Region != null) Region = null;
                _win10Region = null;
            }
            else
            {
                using (GraphicsPath gp = TrayIconRenderer.CreateRoundedRectPath(0f, 0f, ClientSize.Width, ClientSize.Height, S(12)))
                    _win10Region = new Region(gp);
                Region = _win10Region;
            }
            if (oldRgn != null && !object.ReferenceEquals(oldRgn, _win10Region)) oldRgn.Dispose();
        }

        private void ApplyDpiLayout(float scale, IntPtr targetMon, Win32.RECT? suggestedRect)
        {
            float clamped = scale < 0.75f ? 0.75f : (scale > 3.5f ? 3.5f : scale);
            IntPtr hm = targetMon;
            if (hm == IntPtr.Zero && IsHandleCreated)
                hm = Win32.MonitorFromWindow(Handle, 2u);
            if (hm != IntPtr.Zero)
            {
                Win32.MONITORINFOEX mi = new Win32.MONITORINFOEX();
                mi.cbSize = (uint)Marshal.SizeOf(typeof(Win32.MONITORINFOEX));
                if (Win32.GetMonitorInfo(hm, ref mi))
                {
                    float workW = mi.rcWork.Right - mi.rcWork.Left;
                    float workH = mi.rcWork.Bottom - mi.rcWork.Top;
                    if (workW > 200f && workH > 200f)
                    {
                        float maxScale = Math.Min((workW - 28f) / 440f, (workH - 28f) / 590f);
                        if (maxScale >= 0.65f && clamped > maxScale) clamped = maxScale;
                    }
                }
            }
            _scale = clamped;

            Font[] oldFonts = new Font[_fonts.Length];
            for (int i = 0; i < _fonts.Length; i++) oldFonts[i] = _fonts[i];

            SuspendLayout();
            try
            {
                FontStyle ds = FontDisplayIsSemibold ? FontStyle.Regular : FontStyle.Bold;
                FontStyle ss = FontSemiIsSemibold ? FontStyle.Regular : FontStyle.Bold;
                string[] fams = new string[] { FontDisplayFamily, FontSemiFamily, FontSemiFamily, FontTextFamily, FontTextFamily, FontMonoFamily };
                FontStyle[] sts = new FontStyle[] { ds, ss, ss, FontStyle.Regular, FontStyle.Regular, FontStyle.Regular };
                for (int i = 0; i < 6; i++)
                    _fonts[i] = new Font(fams[i], Math.Max(FontMinPx[i], FontPx[i] * _scale), sts[i], GraphicsUnit.Pixel);

                int newW = S(440);
                int newH = S(590);
                if (suggestedRect.HasValue && IsHandleCreated)
                {
                    _suppressDpiReposition = true;
                    try
                    {
                        Win32.SetWindowPos(Handle, IntPtr.Zero, suggestedRect.Value.Left, suggestedRect.Value.Top, newW, newH, 0x0014u /* SWP_NOZORDER | SWP_NOACTIVATE */);
                    }
                    finally { _suppressDpiReposition = false; }
                }
                else
                {
                    ClientSize = new Size(newW, newH);
                }
                UpdateWin10Region();

                for (int i = 0; i < 15; i++) _rcFix[i] = R(FixedRects[i * 4], FixedRects[i * 4 + 1], FixedRects[i * 4 + 2], FixedRects[i * 4 + 3]);
                for (int i = 0; i < 3; i++) { _rcModes[i] = R(20 + i * 133, 116, 133, 36); _rcProfs[i] = R(132 + i * 92, 225, 92, 28); }
                for (int i = 0; i < 4; i++) { _rcMotions[i] = R(132 + i * 69, 281, 69, 28); _rcHelpMotions[i] = R(32 + i * 94, 148, 94, 28); }
                for (int i = 0; i < 6; i++) _rcClients[i] = R(32 + (i % 3) * 128, 146 + (i / 3) * 38, 120, 32);
            }
            finally
            {
                ResumeLayout(true);
                for (int i = 0; i < oldFonts.Length; i++)
                    if (oldFonts[i] != null && !object.ReferenceEquals(oldFonts[i], _fonts[i])) oldFonts[i].Dispose();
            }
            Invalidate();
        }

        private static int HitArr(Rectangle[] arr, Point pt, int baseId)
        {
            for (int i = 0; i < arr.Length; i++) if (arr[i].Contains(pt)) return baseId + i;
            return HIT_NONE;
        }

        private int HitTest(Point pt)
        {
            if (_rcFix[3].Contains(pt)) return HIT_CLOSE;
            if (_rcFix[2].Contains(pt)) return HIT_THEME;
            if (_rcFix[1].Contains(pt)) return HIT_HELP;
            if (_rcFix[0].Contains(pt)) return HIT_HEADER;
            if (_rcFix[4].Contains(pt)) return HIT_TAB_0;
            if (_rcFix[5].Contains(pt)) return HIT_TAB_1;
            if (_rcFix[14].Contains(pt)) return HIT_QUIT;

            if (_showHelp)
            {
                int hm = HitArr(_rcHelpMotions, pt, HIT_MOTION_BASE);
                if (hm != HIT_NONE) return hm;
                return _rcFix[13].Contains(pt) ? HIT_HELP_BACK : HIT_NONE;
            }

            if (_ctx.ActiveTab == 0)
            {
                int mm = HitArr(_rcModes, pt, HIT_MODE_BASE);
                if (mm != HIT_NONE) return mm;
                if (_entries.Count > 0)
                {
                    if (_rcFix[6].Contains(pt)) return HIT_COPY_LOG;
                    if (_rcFix[7].Contains(pt)) return HIT_CLEAR_LOG;
                    if (_rcFix[8].Contains(pt))
                    {
                        int row = (int)Math.Floor((pt.Y - (_rcFix[8].Y + 7f * _scale)) / (28f * _scale));
                        if (row >= 0 && row < FEED_VISIBLE_ROWS && (_feedScroll + row) < _entries.Count)
                            return HIT_ROW_BASE + row;
                    }
                }
            }
            else
            {
                int h = HitArr(_rcClients, pt, HIT_CLIENT_BASE);
                if (h != HIT_NONE) return h;
                h = HitArr(_rcProfs, pt, HIT_PROF_BASE);
                if (h != HIT_NONE) return h;
                h = HitArr(_rcMotions, pt, HIT_MOTION_BASE);
                if (h != HIT_NONE) return h;
                if (_rcFix[9].Contains(pt)) return HIT_PATH_BOX;
                if (_rcFix[10].Contains(pt)) return HIT_COPY_MCP;
                if (!_hasUvx && _fbUntil[0] <= DateTime.UtcNow.Ticks && _rcFix[11].Contains(pt)) return HIT_COPY_UV;
                if (_rcFix[12].Contains(pt)) return HIT_COPY_DIAG;
            }
            return HIT_NONE;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int hit = HitTest(e.Location);
            if (hit != _hoverId)
            {
                _hoverId = hit;
                Cursor = (hit > HIT_HEADER && hit < HIT_ROW_BASE) ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverId != HIT_NONE || _pressedId != HIT_NONE)
            {
                _hoverId = HIT_NONE;
                _pressedId = HIT_NONE;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            int hit = HitTest(e.Location);
            if (hit == HIT_HEADER)
            {
                try
                {
                    Win32.ReleaseCapture();
                    Win32.SendMessage(Handle, TrayUi.WM_NCLBUTTONDOWN, new IntPtr(2 /* HTCAPTION */), IntPtr.Zero);
                }
                catch (Exception) { }
                return;
            }
            if (hit != HIT_NONE && hit < HIT_ROW_BASE)
            {
                _pressedId = hit;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            int hit = HitTest(e.Location);
            int pressed = _pressedId;
            _pressedId = HIT_NONE;
            if (pressed != HIT_NONE && hit == pressed)
            {
                ExecuteHitAction(hit);
            }
            if (!IsDisposed) Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_showHelp || _ctx.ActiveTab != 0) return;
            int maxScroll = Math.Max(0, _entries.Count - FEED_VISIBLE_ROWS);
            if (maxScroll <= 0) return;
            int step = e.Delta > 0 ? -1 : 1;
            int next = Math.Max(0, Math.Min(maxScroll, _feedScroll + step));
            if (next != _feedScroll)
            {
                _feedScroll = next;
                Invalidate();
            }
        }

        private void ExecuteHitAction(int hit)
        {
            if (hit == HIT_CLOSE) { Close(); return; }
            if (hit == HIT_HELP || hit == HIT_HELP_BACK) { SetHelpVisible(hit == HIT_HELP ? !_showHelp : false); return; }
            if (hit == HIT_THEME) { _ctx.IsDarkTheme = !_ctx.IsDarkTheme; ApplyDwmAttributes(); return; }
            if (hit == HIT_TAB_0 || hit == HIT_TAB_1) { SwitchTab(hit == HIT_TAB_0 ? 0 : 1); return; }
            if (hit >= HIT_MODE_BASE && hit < HIT_MODE_BASE + 3)
            {
                int m = hit - HIT_MODE_BASE;
                bool wantPause = (m == 2), wantRo = (m == 1);
                if (!wantPause && Program.IsUiReadOnly != wantRo) Program.SetUiReadOnly(wantRo);
                if (Program.IsUiPaused != wantPause) Program.SetUiPaused(wantPause, false);
                _ctx.SyncVisualState(); RefreshImmediate(); return;
            }
            if (hit >= HIT_PROF_BASE && hit < HIT_PROF_BASE + 3) { _ctx.SelectedProfile = McpConfigBuilder.Profiles[hit - HIT_PROF_BASE]; _fbUntil[0] = 0L; return; }
            if (hit >= HIT_MOTION_BASE && hit < HIT_MOTION_BASE + 4) { _ctx.SelectedMotion = McpConfigBuilder.Motions[hit - HIT_MOTION_BASE]; _fbUntil[0] = 0L; _demoPhase = 0f; return; }
            if (hit >= HIT_CLIENT_BASE && hit < HIT_CLIENT_BASE + 6) { _ctx.SelectedClient = McpConfigBuilder.ClientKeys[hit - HIT_CLIENT_BASE]; _fbUntil[0] = 0L; return; }
            if (hit == HIT_PATH_BOX && _ctx.SelectedClient != "claude_code")
            {
                if (!TrayUi.OpenConfigFolderSafe(_ctx.SelectedClient)) TrayUi.CopyToClipboardSafe(McpConfigBuilder.GetClientPathHint(_ctx.SelectedClient));
                return;
            }
            if (hit == HIT_COPY_MCP || hit == HIT_PATH_BOX)
            {
                _copyMcpOk = TrayUi.CopyToClipboardSafe(McpConfigBuilder.BuildSnippet(_ctx.SelectedClient, _ctx.SelectedProfile, _ctx.SelectedMotion, _port));
                _fbUntil[0] = DateTime.UtcNow.Ticks + 2400L * TimeSpan.TicksPerMillisecond; return;
            }
            if (hit == HIT_COPY_UV)
            {
                if (TrayUi.CopyToClipboardSafe(McpConfigBuilder.WingetUvInstallCmd)) _fbUntil[1] = DateTime.UtcNow.Ticks + 2200L * TimeSpan.TicksPerMillisecond;
                return;
            }
            if (hit == HIT_COPY_DIAG)
            {
                RefreshSlowMetrics();
                string diag = string.Format(CultureInfo.InvariantCulture,
                    "SkyDesk v{0} | OS Build {1} | Port {2} | PID {3} | Private RAM {4:0.0} MB | Privilege {5} | Session {6} | Mode {7}",
                    Program.AppVersion, _osBuild, _port, Program.SelfPid, _privRamMb,
                    Win32.SelfRid >= 0x3000 ? "Elevated" : "Standard", _isLocked ? "Locked" : "Desktop", TrayUi.GetStateLabel(TrayUi.GetVisualState()));
                if (TrayUi.CopyToClipboardSafe(diag)) _fbUntil[2] = DateTime.UtcNow.Ticks + 1800L * TimeSpan.TicksPerMillisecond;
                return;
            }
            if (hit == HIT_COPY_LOG)
            {
                string txt = ActionLogRing.FormatEntries(_entries);
                if (!string.IsNullOrEmpty(txt) && TrayUi.CopyToClipboardSafe(txt)) _fbUntil[3] = DateTime.UtcNow.Ticks + 1800L * TimeSpan.TicksPerMillisecond;
                return;
            }
            if (hit == HIT_CLEAR_LOG) { ActionLogRing.Clear(); _feedScroll = 0; RefreshFeed(true); return; }
            if (hit == HIT_QUIT) _ctx.RequestQuit();
        }

        private void EnsureConnectData()
        {
            if (!_uvxChecked) { _hasUvx = TrayUi.IsUvxAvailable(); _uvxChecked = true; }
            RefreshSlowMetrics();
        }

        public void RefreshImmediate()
        {
            RefreshSlowMetrics(); RefreshFeed(false);
            if (!IsDisposed) Invalidate();
        }

        private void OnRefreshTick(object sender, EventArgs e)
        {
            if (WindowState == FormWindowState.Minimized) return;
            _tickCount++;
            bool dirty = false;
            if ((_tickCount % 3) == 0)
            {
                if (_ctx.ActiveTab == 1 && !_showHelp)
                {
                    double prevRam = _privRamMb; bool prevLock = _isLocked;
                    RefreshSlowMetrics();
                    if (Math.Abs(prevRam - _privRamMb) >= 0.05 || prevLock != _isLocked) dirty = true;
                }
                if (ActionLogRing.WriteSeq > 0L) dirty = true;
            }
            if (RefreshFeed(false)) dirty = true;
            long now = DateTime.UtcNow.Ticks;
            for (int i = 0; i < 4; i++) if (_fbUntil[i] > 0L && now >= _fbUntil[i]) { _fbUntil[i] = 0L; dirty = true; }
            if (dirty || TrayUi.InFlightOps > 0) Invalidate();
        }

        private void RefreshSlowMetrics()
        {
            _privRamMb = Win32.GetSelfPrivateRamMb();
            _isLocked = Program.IsDesktopLockedSafe();
        }

        private bool RefreshFeed(bool force)
        {
            long curSeq = ActionLogRing.WriteSeq, curCleared = ActionLogRing.ClearedSeq;
            if (!force && curSeq == _lastSeenSeq && curCleared == _lastSeenCleared) return false;
            ActionLogRing.Snapshot(_entries, 40, out _lastSeenSeq, out _lastSeenCleared);
            int maxScroll = Math.Max(0, _entries.Count - FEED_VISIBLE_ROWS);
            if (_feedScroll > maxScroll) _feedScroll = maxScroll;
            return true;
        }

        private static string FormatAgo(long ticksUtc, long nowTicks)
        {
            if (ticksUtc <= 0L) return "";
            long sec = (nowTicks - ticksUtc) / TimeSpan.TicksPerSecond;
            if (sec < 0L) sec = 0L;
            if (sec < 60L) return sec.ToString(CultureInfo.InvariantCulture) + "s ago";
            if (sec < 3600L) return (sec / 60L).ToString(CultureInfo.InvariantCulture) + "m ago";
            return (sec / 3600L).ToString(CultureInfo.InvariantCulture) + "h ago";
        }

        private string GetDynamicHintText()
        {
            if (_hoverId >= HIT_MODE_BASE && _hoverId < HIT_MODE_BASE + 3)
                return ModeLabels[_hoverId - HIT_MODE_BASE] + ": " + HelpModeDescs[_hoverId - HIT_MODE_BASE];
            if (_hoverId >= HIT_PROF_BASE && _hoverId < HIT_PROF_BASE + 3) return McpConfigBuilder.ProfileDescs[_hoverId - HIT_PROF_BASE];
            if (_hoverId >= HIT_MOTION_BASE && _hoverId < HIT_MOTION_BASE + 4) return McpConfigBuilder.MotionDescs[_hoverId - HIT_MOTION_BASE];
            if (_hoverId >= HIT_CLIENT_BASE && _hoverId < HIT_CLIENT_BASE + 6) return "Config for " + McpConfigBuilder.ClientLabels[_hoverId - HIT_CLIENT_BASE];
            if (_hoverId >= HIT_HELP && _hoverId <= HIT_TAB_1) return (_hoverId == HIT_HELP && _showHelp) ? StaticHints[11] : StaticHints[_hoverId - HIT_HELP];
            if (_hoverId == HIT_PATH_BOX) return _ctx.SelectedClient == "claude_code" ? "Copy CLI command" : StaticHints[5];
            if (_hoverId >= HIT_COPY_MCP && _hoverId <= HIT_QUIT) return StaticHints[6 + (_hoverId - HIT_COPY_MCP)];
            return "Kill-switch: Ctrl+Alt+Pause \u00B7 Middle-click tray";
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // Handled atomically in OnPaint via 32bpp premultiplied DibSurface BitBlt
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w <= 0 || h <= 0 || _fonts[F_TITLE] == null) return;

            try
            {
                TrayTheme t = TrayTheme.ForMode(_ctx.IsDarkTheme);
                _surface.Ensure(w, h);
                using (Bitmap bmp = new Bitmap(w, h, _surface.Stride, PixelFormat.Format32bppPArgb, _surface.Bits))
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(_isWin11 ? Color.FromArgb(0, 0, 0, 0) : t.Opaque(0));
                    PaintScene(g, w, h, t);
                }

                IntPtr hdc = e.Graphics.GetHdc();
                try
                {
                    Win32.BitBlt(hdc, 0, 0, w, h, _surface.Hdc, 0, 0, 0x00CC0020u /* SRCCOPY */);
                }
                finally
                {
                    e.Graphics.ReleaseHdc(hdc);
                }
            }
            catch (Exception) { }
        }

        private void FillRoundRect(RectangleF rc, float r, Color fill, Color border, float borderW)
        {
            using (GraphicsPath gp = TrayIconRenderer.CreateRoundedRectPath(rc.X, rc.Y, rc.Width, rc.Height, r))
            {
                if (fill.A > 0) { using (SolidBrush br = new SolidBrush(fill)) _g.FillPath(br, gp); }
                if (border.A > 0 && borderW > 0f) { using (Pen pen = new Pen(border, borderW)) _g.DrawPath(pen, gp); }
            }
        }

        private void Box(RectangleF rc, float r, Color fill, Color border) { FillRoundRect(rc, r * _scale, fill, border, 1f); }
        private void BoxR(int x, int y, int w, int h, float r, Color fill, Color border) { FillRoundRect(R(x, y, w, h), r * _scale, fill, border, 1f); }

        private void Txt(string text, int fi, Color col, RectangleF rc, int al)
        {
            Font font = _fonts[fi];
            if (string.IsNullOrEmpty(text) || font == null) return;
            using (SolidBrush br = new SolidBrush(col))
            using (StringFormat sf = new StringFormat(StringFormatFlags.NoWrap))
            {
                sf.Alignment = (StringAlignment)(al & 3);
                sf.LineAlignment = StringAlignment.Center;
                sf.Trimming = (al & 8) != 0 ? StringTrimming.EllipsisPath : ((al & 4) != 0 ? StringTrimming.EllipsisCharacter : StringTrimming.None);
                sf.HotkeyPrefix = HotkeyPrefix.None;
                _g.DrawString(text, font, br, rc, sf);
            }
        }

        private void TxtR(string text, int fi, Color col, int x, int y, int w, int h, int al) { Txt(text, fi, col, R(x, y, w, h), al); }
        private void TxtF(string text, int fi, Color col, float x, float y, float w, float h, int al) { Txt(text, fi, col, new RectangleF(x, y, w, h), al); }

        private void Btn(Rectangle rc, string text, int fi, Color fill, Color bd, Color fg, bool prs)
        {
            Box(rc, 8f, fill, bd);
            Txt(text, fi, fg, prs ? new RectangleF(rc.X, rc.Y + _scale, rc.Width, rc.Height) : (RectangleF)rc, 1);
        }

        private void DrawLine(Color col, float w, float x1, float y1, float x2, float y2)
        {
            using (Pen pen = new Pen(col, w)) _g.DrawLine(pen, x1, y1, x2, y2);
        }

        private void FillDot(Color col, float cx, float cy, float r)
        {
            using (SolidBrush br = new SolidBrush(col)) _g.FillEllipse(br, cx - r, cy - r, r * 2f, r * 2f);
        }

        private void DrawCheckmark(Color col, float cx, float cy, float sz, float strokeW)
        {
            using (Pen p = new Pen(col, strokeW))
            {
                p.StartCap = p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                _g.DrawLine(p, cx - sz * 0.50f, cy + sz * 0.02f, cx - sz * 0.12f, cy + sz * 0.42f);
                _g.DrawLine(p, cx - sz * 0.12f, cy + sz * 0.42f, cx + sz * 0.55f, cy - sz * 0.40f);
            }
        }

        private float MeasureW(string txt, int fi)
        {
            Font font = _fonts[fi];
            if (string.IsNullOrEmpty(txt) || font == null) return 0f;
            using (StringFormat mf = new StringFormat(StringFormat.GenericTypographic))
                return _g.MeasureString(txt, font, int.MaxValue, mf).Width;
        }

        private void PaintScene(Graphics g, int w, int h, TrayTheme t)
        {
            _g = g; _t = t; _glass = _isWin11 && _backdropActive; _now = DateTime.UtcNow.Ticks;
            try
            {
                if (_isWin11)
                {
                    using (SolidBrush baseBr = new SolidBrush(t.Surf(0, _glass))) g.FillRectangle(baseBr, 0, 0, w, h);
                    Box(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 8f, Color.Transparent, t[1]);
                }
                else FillRoundRect(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 12f * _scale, t.Opaque(0), t[2], 1.2f);

                TrayIconRenderer.DrawBrandLogo(g, R(16, 14, 34, 34), t.IsDark);
                TxtR("SkyDesk", F_TITLE, t[29], 60, 12, 120, 22, 0);
                TxtR("v" + Program.AppVersion, F_SMALL, t[31], 61, 35, 84, 16, 0);

                DrawStatusPill();
                bool hHov = (_hoverId == HIT_HELP), hPrs = (_pressedId == HIT_HELP);
                Btn(_rcFix[1], "?", F_BOLD, _showHelp ? t[13] : ((hHov || hPrs) ? (hPrs ? t[8] : t[35]) : Color.Transparent), _showHelp ? t[15] : Color.Transparent, _showHelp ? t[15] : (hHov ? t[29] : t[31]), hPrs);
                DrawThemeToggleButton();
                Rectangle cRc = _rcFix[3]; bool cHov = (_hoverId == HIT_CLOSE), cPrs = (_pressedId == HIT_CLOSE);
                if (cHov || cPrs) Box(cRc, 8f, cPrs ? ColWin11ClosePress : ColWin11CloseHover, Color.Transparent);
                float cx = cRc.X + cRc.Width * 0.5f, cy = cRc.Y + cRc.Height * 0.5f + (cPrs ? _scale : 0f), cd = 4.6f * _scale;
                using (Pen cp = new Pen((cHov || cPrs) ? Color.White : t[31], Math.Max(1.3f, 1.5f * _scale)))
                {
                    cp.StartCap = cp.EndCap = LineCap.Round;
                    g.DrawLine(cp, cx - cd, cy - cd, cx + cd, cy + cd);
                    g.DrawLine(cp, cx + cd, cy - cd, cx - cd, cy + cd);
                }
                DrawLine(t[3], 1f, 1f, S(62), w - 1f, S(62));

                DrawTabSwitcher();

                if (_showHelp) DrawHelpOverlay();
                else if (_ctx.ActiveTab == 0) { DrawModeSwitcher(); DrawSummaryAndSparklineCard(); DrawRunHistoryCard(); }
                else { DrawGuidedConnectCard(); DrawCompactBridgeCard(); }

                DrawLine(t[3], 1f, S(16), S(546), w - S(16), S(546));
                TxtR(GetDynamicHintText(), F_SMALL, _hoverId > HIT_HEADER ? t[30] : t[31], 16, 552, 302, 28, 4);

                bool quitHov = (_hoverId == HIT_QUIT), quitPrs = (_pressedId == HIT_QUIT);
                Btn(_rcFix[14], "Stop SkyDesk", F_SMALL, (quitHov || quitPrs) ? t[22] : t[6], quitHov ? t[23] : Color.Transparent, quitHov ? t[21] : t[30], quitPrs);
            }
            finally { _g = null; _t = null; }
        }

        private void DrawStatusPill()
        {
            TrayTheme t = _t; float s = _scale;
            int st = TrayUi.GetVisualState();
            string label = TrayUi.GetStateLabel(st);
            Rectangle badge = R(194, 17, 118, 28);
            Color dotCol, fg, bg, bd;
            if (st == TrayUi.STATE_PAUSED) { dotCol = fg = t[21]; bg = t[22]; bd = t[23]; }
            else if (st == TrayUi.STATE_READONLY) { dotCol = fg = t[26]; bg = t[27]; bd = t[28]; }
            else if (st == TrayUi.STATE_ACTIVE) { dotCol = fg = t[18]; bg = t[19]; bd = t[20]; }
            else { dotCol = t[15]; fg = t[30]; bg = t.Alpha(15, t.IsDark ? 24 : 20); bd = Color.Transparent; }

            FillRoundRect(badge, badge.Height * 0.5f, bg, bd, bd.A > 0 ? 1f : 0f);
            float dotR = 3.2f * s, gap = 6.5f * s, txtW = MeasureW(label, F_BOLD);
            float startX = badge.X + Math.Max(10f * s, (badge.Width - (dotR * 2f + gap + txtW)) * 0.5f), cy = badge.Y + badge.Height * 0.5f;
            if (st == TrayUi.STATE_ACTIVE) FillDot(t.Alpha(18, 95), startX + dotR, cy, dotR + 2.4f * s);
            FillDot(dotCol, startX + dotR, cy, dotR);
            TxtF(label, F_BOLD, fg, startX + dotR * 2f + gap - s, badge.Y, badge.Right - (startX + dotR * 2f + gap), badge.Height, 0);
        }

        private void DrawThemeToggleButton()
        {
            TrayTheme t = _t; float s = _scale; Rectangle rc = _rcFix[2];
            bool hov = (_hoverId == HIT_THEME), prs = (_pressedId == HIT_THEME);
            if (hov || prs) Box(rc, 8f, prs ? t[8] : t[35], Color.Transparent);
            Color fg = hov ? t[29] : t[31];
            float cx = rc.X + rc.Width * 0.5f, cy = rc.Y + rc.Height * 0.5f + (prs ? s : 0f);
            if (t.IsDark)
            {
                float r = 3.4f * s;
                using (Pen p = new Pen(fg, Math.Max(1.3f, 1.5f * s)))
                {
                    p.StartCap = p.EndCap = LineCap.Round;
                    _g.DrawEllipse(p, cx - r, cy - r, r * 2f, r * 2f);
                    for (int i = 0; i < 8; i++)
                    {
                        double ang = i * (Math.PI / 4.0);
                        float cos = (float)Math.Cos(ang), sin = (float)Math.Sin(ang);
                        _g.DrawLine(p, cx + cos * 5.4f * s, cy + sin * 5.4f * s, cx + cos * 7.1f * s, cy + sin * 7.1f * s);
                    }
                }
            }
            else
            {
                using (GraphicsPath moon = new GraphicsPath())
                using (SolidBrush br = new SolidBrush(fg))
                {
                    float r = 6.2f * s, ir = 5.2f * s;
                    moon.AddArc(cx - r, cy - r, r * 2f, r * 2f, 32f, 276f);
                    moon.AddArc(cx - ir + 2.9f * s, cy - ir - 1.4f * s, ir * 2f, ir * 2f, 282f, -214f);
                    moon.CloseFigure();
                    _g.FillPath(br, moon);
                }
            }
        }

        private void DrawTabSwitcher()
        {
            TrayTheme t = _t;
            BoxR(16, 70, 408, 32, 8f, t.Surf(11, _glass), Color.Transparent);
            for (int i = 0; i < 2; i++)
            {
                bool active = (!_showHelp && _ctx.ActiveTab == i);
                int hid = i == 0 ? HIT_TAB_0 : HIT_TAB_1;
                bool hov = (_hoverId == hid), prs = (_pressedId == hid);
                Btn(_rcFix[4 + i], i == 0 ? "Overview" : "Connect", active ? F_BOLD : F_REG, active ? t[37] : (hov ? t[35] : Color.Transparent), Color.Transparent, (active || hov) ? t[29] : t[31], prs);
            }
        }

        private void DrawModeSwitcher()
        {
            TrayTheme t = _t; float s = _scale;
            Rectangle track = R(16, 112, 408, 44);
            FillRoundRect(track, track.Height * 0.5f, t.Surf(11, _glass), t[5], 1f);

            int activeMode = Program.IsUiPaused ? 2 : (Program.IsUiReadOnly ? 1 : 0);
            for (int i = 0; i < 3; i++)
            {
                bool active = (i == activeMode), hov = (_hoverId == HIT_MODE_BASE + i), prs = (_pressedId == HIT_MODE_BASE + i);
                Rectangle rc = _rcModes[i];
                int dotIdx = HelpModeCols[i];
                Color fg = hov ? t[29] : t[31];
                if (active)
                {
                    Color fill = i == 0 ? t[13] : (i == 1 ? t[27] : t[22]);
                    Color bd = i == 0 ? t[15] : (i == 1 ? t[28] : t[23]);
                    fg = i == 0 ? t[14] : t[dotIdx];
                    FillRoundRect(rc, rc.Height * 0.5f, fill, bd, 1.2f);
                }
                else if (hov || prs) FillRoundRect(rc, rc.Height * 0.5f, prs ? t[8] : t[35], Color.Transparent, 0f);

                float dy = prs ? s : 0f, dotR = 3.0f * s, gap = 6f * s;
                int fi = active ? F_BOLD : F_REG;
                float sx = rc.X + Math.Max(10f * s, (rc.Width - (dotR * 2f + gap + MeasureW(ModeLabels[i], fi))) * 0.5f);
                FillDot(active ? t[dotIdx] : t.Alpha(dotIdx, 150), sx + dotR, rc.Y + rc.Height * 0.5f + dy, dotR);
                TxtF(ModeLabels[i], fi, fg, sx + dotR * 2f + gap - s, rc.Y + dy, rc.Right - (sx + dotR * 2f + gap), rc.Height, 0);
            }
        }

        private void DrawSummaryAndSparklineCard()
        {
            TrayTheme t = _t; float s = _scale;
            BoxR(16, 168, 408, 128, 12f, t.Surf(4, _glass), t[5]);

            long actions, views, blocked, avgMs, lastAgent;
            ActionLogRing.GetStats(out actions, out views, out blocked, out avgMs, out lastAgent);

            string summary = actions == 0L
                ? (blocked == 0L ? "Ready \u00B7 No actions yet" : ("0 actions \u00B7 " + blocked + " blocked"))
                : ("Last action " + (lastAgent > 0L ? FormatAgo(lastAgent, _now) : "just now") + " \u00B7 " + actions + (actions == 1L ? " action \u00B7 " : " actions \u00B7 ") + views + (views == 1L ? " view \u00B7 " : " views \u00B7 ") + blocked + " blocked");
            TxtR(summary, F_SMALL, t[30], 32, 177, 376, 20, 4);

            Rectangle well = R(32, 204, 376, 80);
            Box(well, 8f, t.Surf(11, _glass), Color.Transparent);

            if (actions == 0L)
            {
                for (int i = 0; i < 3; i++)
                {
                    float ry = well.Y + 8f * s + i * 22f * s;
                    RectangleF numRc = new RectangleF(well.X + 12f * s, ry + 2f * s, 18f * s, 18f * s);
                    FillRoundRect(numRc, 4f * s, t[13], Color.Transparent, 0f);
                    Txt((i + 1).ToString(CultureInfo.InvariantCulture), F_BOLD, t[15], numRc, 1);
                    TxtF(FirstRunSteps[i], F_SMALL, i == 0 ? t[29] : t[30], well.X + 38f * s, ry, well.Width - 48f * s, 22f * s, 4);
                }
                return;
            }

            int count = 0, maxMs = 0;
            for (int i = 0; i < _entries.Count && count < SPARK_MAX_POINTS; i++)
            {
                ActionLogEntry e = _entries[i];
                if (!ActionLogRing.IsMetaAction(e.Action) && !e.IsBlocked)
                {
                    _sparkBuf[count++] = e.ExecMs;
                    if (e.ExecMs > maxMs) maxMs = e.ExecMs;
                }
            }
            TxtF("Latency", F_SMALL, t[31], well.X + 12f * s, well.Y + 5f * s, 110f * s, 16f * s, 0);
            if (count == 0) { Txt("No samples yet", F_SMALL, t[31], well, 1); return; }
            TxtF("avg " + Math.Max(0L, avgMs) + "ms \u00B7 peak " + maxMs + "ms", F_MONO_SM, t[31], well.X + 120f * s, well.Y + 5f * s, well.Width - 132f * s, 16f * s, 2);

            float plotL = well.X + 12f * s, plotR = well.Right - 12f * s, plotT = well.Y + 25f * s, plotB = well.Bottom - 8f * s;
            float plotW = Math.Max(10f, plotR - plotL), plotH = Math.Max(10f, plotB - plotT);
            DrawLine(t[3], 1f, plotL, plotT + plotH * 0.5f, plotR, plotT + plotH * 0.5f);

            float yBot = plotB - 2f * s, ySpan = Math.Max(4f, yBot - (plotT + 3f * s)), scaleMax = Math.Max(100f, maxMs * 1.1f);
            if (count == 1) { _sparkBuf[1] = _sparkBuf[0]; count = 2; }
            PointF[] pts = new PointF[count], poly = new PointF[count + 2];
            for (int i = 0; i < count; i++)
            {
                pts[i] = poly[i] = new PointF(plotL + (plotW * i) / (count - 1), yBot - (_sparkBuf[count - 1 - i] / scaleMax) * ySpan);
            }
            poly[count] = new PointF(pts[count - 1].X, plotB);
            poly[count + 1] = new PointF(pts[0].X, plotB);

            using (LinearGradientBrush fillBr = new LinearGradientBrush(new RectangleF(plotL, plotT, plotW, plotH + 2f), t.Alpha(15, t.IsDark ? 80 : 62), t.Alpha(15, 4), LinearGradientMode.Vertical))
                _g.FillPolygon(fillBr, poly);
            using (Pen linePen = new Pen(t[15], Math.Max(1.6f, 1.8f * s)))
            {
                linePen.LineJoin = LineJoin.Round; linePen.StartCap = linePen.EndCap = LineCap.Round;
                _g.DrawLines(linePen, pts);
            }
            FillDot(t.Alpha(15, 85), pts[count - 1].X, pts[count - 1].Y, 4.4f * s);
            FillDot(t[15], pts[count - 1].X, pts[count - 1].Y, 2.3f * s);
        }

        private void DrawRunHistoryCard()
        {
            TrayTheme t = _t; float s = _scale;
            BoxR(16, 308, 408, 232, 12f, t.Surf(4, _glass), t[5]);
            TxtR("Run History", F_SECTION, t[29], 32, 319, 120, 24, 0);

            int runs = ActionLogRing.RunCount;
            string runLbl = runs == 1 ? "1 run" : (runs + " runs");
            RectangleF runPill = new RectangleF(S(32) + MeasureW("Run History", F_SECTION) + 10f * s, S(322), MeasureW(runLbl, F_SMALL) + 14f * s, 19f * s);
            Box(runPill, 4f, t[6], Color.Transparent);
            Txt(runLbl, F_SMALL, t[31], runPill, 1);

            bool has = (_entries.Count > 0), fb = (_fbUntil[3] > _now);
            GhostBtn(_rcFix[6], fb ? "Copied" : "Copy", HIT_COPY_LOG, fb ? t[18] : t[30], has);
            GhostBtn(_rcFix[7], "Clear", HIT_CLEAR_LOG, t[30], has);

            DrawActivityFeed();
        }

        private void DrawActivityFeed()
        {
            TrayTheme t = _t; float s = _scale; Rectangle well = _rcFix[8];
            Box(well, 8f, t.Surf(11, _glass), Color.Transparent);
            if (_entries.Count == 0) { Txt("Waiting for AI commands...", F_SMALL, t[31], well, 1); return; }

            float rowH = 28f * s;
            int start = _feedScroll, end = Math.Min(_entries.Count, start + FEED_VISIBLE_ROWS);
            bool hasScroll = (_entries.Count > FEED_VISIBLE_ROWS);
            float rightPad = hasScroll ? 12f * s : 6f * s;
            float xTime = well.X + 10f * s, xAct = xTime + 64f * s, wSt = 46f * s, xSt = well.Right - rightPad - wSt, wMs = 54f * s, xMs = xSt - wMs - 6f * s, wAct = Math.Max(80f * s, xMs - xAct - 6f * s);

            for (int i = start; i < end; i++)
            {
                ActionLogEntry e = _entries[i]; int visRow = i - start; float ry = well.Y + 7f * s + visRow * rowH;
                if (_hoverId == HIT_ROW_BASE + visRow)
                    Box(new RectangleF(well.X + 4f * s, ry + s, well.Width - rightPad - 4f * s, rowH - 2f * s), 4f, t[35], Color.Transparent);

                string stText = "OK"; int stIdx = 18;
                if (e.Action == "tray_pause" || e.Action == "hw_kill_pause" || (!e.Ok && e.ShortErr == "user_interrupted")) { stText = "STOP"; stIdx = 21; }
                else if (e.Action == "tray_readonly_on" || (!e.Ok && e.ShortErr == "read_only_mode")) { stText = "RO"; stIdx = 26; }
                else if (!e.Ok) { stText = "ERR"; stIdx = 21; }

                TxtF(new DateTime(e.UtcTicks, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture), F_MONO_SM, t[31], xTime, ry, 60f * s, rowH, 0);
                TxtF(ActionLogRing.FormatHumanAction(e), F_REG, e.Ok ? t[29] : t[stIdx], xAct, ry, wAct, rowH, 4);
                if (e.ExecMs > 0 || !ActionLogRing.IsMetaAction(e.Action))
                    TxtF(e.ExecMs + "ms", F_MONO_SM, e.ExecMs > 300 ? t[26] : t[31], xMs, ry, wMs, rowH, 2);

                RectangleF pillRc = new RectangleF(xSt, ry + 5f * s, wSt, rowH - 10f * s);
                Box(pillRc, 4f, t.Alpha(stIdx, t.IsDark ? 40 : 32), Color.Transparent);
                Txt(stText, F_MONO_SM, t[stIdx], pillRc, 1);
            }

            if (hasScroll)
            {
                float trackH = well.Height - 14f * s, thumbH = Math.Max(20f * s, trackH * ((float)FEED_VISIBLE_ROWS / _entries.Count));
                float ratio = (float)_feedScroll / Math.Max(1, _entries.Count - FEED_VISIBLE_ROWS);
                Box(new RectangleF(well.Right - 7f * s, well.Y + 7f * s + ratio * (trackH - thumbH), 3.5f * s, thumbH), 1.75f, t[36], Color.Transparent);
            }
        }

        private void DrawGuidedConnectCard()
        {
            TrayTheme t = _t; float s = _scale;
            BoxR(16, 112, 408, 332, 12f, t.Surf(4, _glass), t[5]);
            TxtR("1. App", F_SECTION, t[29], 32, 122, 100, 20, 0);

            long actions, views, blocked, avgMs, lastAgent;
            ActionLogRing.GetStats(out actions, out views, out blocked, out avgMs, out lastAgent);
            bool connected = (actions > 0L);
            string connText = connected ? ("Connected \u00B7 " + FormatAgo(lastAgent, _now)) : "Waiting for AI client...";
            FillDot(connected ? t[18] : t[31], S(408) - MeasureW(connText, F_SMALL) - 10f * s, S(132), 3.0f * s);
            TxtR(connText, F_SMALL, connected ? t[18] : t[31], 160, 122, 248, 20, 2);

            for (int i = 0; i < 6; i++)
            {
                bool sel = (McpConfigBuilder.ClientKeys[i] == _ctx.SelectedClient), hov = (_hoverId == HIT_CLIENT_BASE + i), prs = (_pressedId == HIT_CLIENT_BASE + i);
                Rectangle rc = _rcClients[i];
                FillRoundRect(rc, 8f * s, sel ? t[13] : (prs ? t[8] : (hov ? t[7] : t[6])), sel ? t[15] : Color.Transparent, sel ? 1.5f : 0f);
                float dy = prs ? s : 0f;
                if (sel)
                {
                    DrawCheckmark(t[15], rc.X + 13f * s, rc.Y + rc.Height * 0.5f + dy, 8.5f * s, Math.Max(1.4f, 1.6f * s));
                    TxtF(McpConfigBuilder.ClientLabels[i], F_BOLD, t[14], rc.X + 22f * s, rc.Y + dy, rc.Width - 26f * s, rc.Height, 4);
                }
                else Txt(McpConfigBuilder.ClientLabels[i], F_REG, t[29], prs ? new RectangleF(rc.X, rc.Y + s, rc.Width, rc.Height) : (RectangleF)rc, 5);
            }

            TxtR("2. Tool set", F_BOLD, t[29], 32, 226, 94, 26, 0);
            int pIdx = Math.Max(0, Array.IndexOf(McpConfigBuilder.Profiles, _ctx.SelectedProfile));
            DrawSegmentedRow(R(132, 225, 276, 28), _rcProfs, McpConfigBuilder.Profiles, pIdx, HIT_PROF_BASE);
            TxtR(McpConfigBuilder.ProfileDescs[pIdx], F_SMALL, t[31], 32, 255, 376, 18, 4);

            TxtR("3. Motion", F_BOLD, t[29], 32, 282, 94, 26, 0);
            int mIdx = Math.Max(0, Array.IndexOf(McpConfigBuilder.Motions, _ctx.SelectedMotion));
            DrawSegmentedRow(R(132, 281, 276, 28), _rcMotions, McpConfigBuilder.Motions, mIdx, HIT_MOTION_BASE);
            TxtR(McpConfigBuilder.MotionDescs[mIdx], F_SMALL, t[31], 32, 311, 376, 18, 4);

            TxtR("4. Config", F_BOLD, t[29], 32, 338, 120, 20, 0);
            TxtR(_ctx.SelectedClient == "claude_code" ? "CLI command" : "Click path to open folder", F_SMALL, t[31], 160, 338, 248, 20, 2);

            Rectangle rcPath = _rcFix[9], rcCopy = _rcFix[10];
            bool pathHov = (_hoverId == HIT_PATH_BOX), pathPrs = (_pressedId == HIT_PATH_BOX);
            Box(rcPath, 8f, pathPrs ? t[8] : (pathHov ? t[7] : t.Surf(11, _glass)), pathHov ? t[10] : Color.Transparent);
            TxtF(McpConfigBuilder.GetClientPathHint(_ctx.SelectedClient), F_MONO_SM, pathHov ? t[29] : t[30], rcPath.X + 10f * s, rcPath.Y + (pathPrs ? s : 0f), rcPath.Width - 20f * s, rcPath.Height, 8);

            bool showMcpFb = (_fbUntil[0] > _now), copyHov = (_hoverId == HIT_COPY_MCP), copyPrs = (_pressedId == HIT_COPY_MCP);
            Color copyBg = (showMcpFb && _copyMcpOk) ? t[18] : (copyHov ? t[16] : t[15]);
            if (showMcpFb && _copyMcpOk)
            {
                Box(rcCopy, 8f, copyBg, Color.Transparent);
                float cDy = copyPrs ? s : 0f;
                DrawCheckmark(t[17], rcCopy.X + 24f * s, rcCopy.Y + rcCopy.Height * 0.5f + cDy, 9f * s, Math.Max(1.5f, 1.8f * s));
                TxtF("Copied!", F_BOLD, t[17], rcCopy.X + 34f * s, rcCopy.Y + cDy, rcCopy.Width - 40f * s, rcCopy.Height, 0);
                TxtR(McpConfigBuilder.GetPasteHint(_ctx.SelectedClient), F_SMALL, t[18], 32, 405, 376, 26, 4);
            }
            else
            {
                Btn(rcCopy, showMcpFb ? "Retry copy" : "Copy Config", F_BOLD, copyBg, Color.Transparent, t[17], copyPrs);
                if (!_hasUvx)
                {
                    bool uvFb = (_fbUntil[1] > _now), uvHov = (_hoverId == HIT_COPY_UV);
                    TxtR("uv not found", F_SMALL, t[26], 32, 405, 174, 26, 0);
                    Btn(_rcFix[11], uvFb ? "Copied winget install!" : "Copy winget install", F_SMALL, uvFb ? t[19] : (uvHov ? t[27] : t[6]), uvFb ? t[20] : t[28], uvFb ? t[18] : t[26], _pressedId == HIT_COPY_UV);
                }
                else TxtR("Starts automatically when your AI app connects", F_SMALL, t[31], 32, 405, 376, 26, 4);
            }
        }

        private void DrawCompactBridgeCard()
        {
            TrayTheme t = _t; float s = _scale;
            BoxR(16, 456, 408, 84, 12f, t.Surf(4, _glass), t[5]);
            FillDot(_isLocked ? t[21] : t[18], S(38), S(481), 3.3f * s);
            TxtR("Local \u00B7 127.0.0.1:" + _port + " \u00B7 " + _privRamMb.ToString("0.0", CultureInfo.InvariantCulture) + " MB priv", F_SMALL, t[29], 48, 469, 240, 24, 4);

            bool diagFb = (_fbUntil[2] > _now);
            GhostBtn(_rcFix[12], diagFb ? "Copied!" : "Copy diagnostics", HIT_COPY_DIAG, diagFb ? t[18] : t[30], true);

            bool elevated = (Win32.SelfRid >= 0x3000);
            string note = _isLocked ? "Screen locked \u00B7 agent paused" : (elevated ? "Elevated \u00B7 full window control" : "Standard user \u00B7 cannot control Admin windows");
            TxtR(note, F_SMALL, _isLocked ? t[21] : (elevated ? t[18] : t[31]), 32, 504, 300, 22, 4);
            TxtR("PID " + Program.SelfPid, F_MONO_SM, t[31], 334, 504, 74, 22, 2);
        }

        private void DrawHelpOverlay()
        {
            TrayTheme t = _t; float s = _scale;
            BoxR(16, 112, 408, 182, 12f, t.Surf(4, _glass), t[5]);
            TxtR("Motion Preview", F_SECTION, t[29], 32, 122, 180, 22, 0);
            TxtR("Interactive GDI+ demo", F_SMALL, t[31], 220, 122, 188, 22, 2);

            int mIdx = Math.Max(0, Array.IndexOf(McpConfigBuilder.Motions, _ctx.SelectedMotion));
            DrawSegmentedRow(R(32, 148, 376, 28), _rcHelpMotions, McpConfigBuilder.Motions, mIdx, HIT_MOTION_BASE);

            Rectangle canvas = R(32, 184, 376, 68);
            Box(canvas, 8f, t.Surf(11, _glass), Color.Transparent);
            DrawMotionPreviewCanvas(canvas, mIdx);
            TxtR(McpConfigBuilder.MotionDescs[mIdx], F_SMALL, t[30], 32, 260, 376, 24, 4);

            BoxR(16, 306, 408, 234, 12f, t.Surf(4, _glass), t[5]);
            TxtR("Modes & Shortcuts", F_SECTION, t[29], 32, 316, 220, 24, 0);
            GhostBtn(_rcFix[13], "Done", HIT_HELP_BACK, t[29], true);

            for (int i = 0; i < 3; i++)
            {
                float ry = S(348 + i * 29);
                FillDot(t[HelpModeCols[i]], S(38), ry + 13f * s, 3.4f * s);
                TxtF(ModeLabels[i], F_BOLD, t[29], S(48), ry, 86f * s, 26f * s, 0);
                TxtF(HelpModeDescs[i], F_SMALL, t[30], S(136), ry, 272f * s, 26f * s, 4);
            }

            DrawLine(t[3], 1f, S(32), S(442), S(408), S(442));

            for (int i = 0; i < 3; i++)
            {
                float ry = S(450 + i * 28);
                RectangleF cap = new RectangleF(S(32), ry + 3f * s, 118f * s, 21f * s);
                Box(cap, 4f, t[6], Color.Transparent);
                Txt(HelpKeyCaps[i], F_MONO_SM, t[29], cap, 1);
                TxtF(HelpKeyDescs[i], F_SMALL, t[30], S(158), ry, 250f * s, 26f * s, 4);
            }
        }

        private void DrawMotionPreviewCanvas(Rectangle canvas, int mIdx)
        {
            TrayTheme t = _t; float s = _scale;
            float tx0 = canvas.X + 18f * s, ty0 = canvas.Y + canvas.Height * 0.68f, tx1 = canvas.X + 196f * s, ty1 = canvas.Y + canvas.Height * 0.34f, sepX = canvas.X + 216f * s;
            DrawLine(t[3], 1f, sepX, canvas.Y + 10f * s, sepX, canvas.Bottom - 10f * s);

            int pi = mIdx * 4;
            float arc = DemoParams[pi] * s, ovX = DemoParams[pi + 1] * s, trem = DemoParams[pi + 2] * s, dx = tx1 - tx0, dy = ty1 - ty0;
            float c1x = tx0 + 0.30f * dx, c1y = ty0 + 0.30f * dy + arc, c2x = tx1 + ovX, c2y = ty1 - 0.30f * arc;

            for (int i = 0; i < DEMO_PTS; i++)
            {
                float u = i / (float)(DEMO_PTS - 1), om = 1f - u;
                if (mIdx == 0) _demoCurve[i] = new PointF(tx0 + dx * u, ty0 + dy * u);
                else
                {
                    float b0 = om * om * om, b1 = 3f * om * om * u, b2 = 3f * om * u * u, b3 = u * u * u;
                    _demoCurve[i] = new PointF(b0 * tx0 + b1 * c1x + b2 * c2x + b3 * tx1, b0 * ty0 + b1 * c1y + b2 * c2y + b3 * ty1 + trem * (float)(Math.Sin(u * 22.0) * Math.Sin(Math.PI * u)));
                }
            }

            FillDot(t[31], tx0, ty0, 3.0f * s);
            FillDot(t[15], tx1, ty1, 2.5f * s);

            float travel = Math.Min(1f, _demoPhase / 0.72f);
            float eased = mIdx == 0 ? (travel < 0.25f ? 0f : 1f) : (float)(1.0 - Math.Pow(1.0 - travel, 2.4));
            int trailCount = Math.Min(DEMO_PTS, Math.Max(2, (int)Math.Round(eased * (DEMO_PTS - 1)) + 1));
            PointF curPt = _demoCurve[trailCount - 1];
            _demoArrow[0] = curPt; _demoArrow[1] = new PointF(curPt.X, curPt.Y + 12f * s);
            _demoArrow[2] = new PointF(curPt.X + 3.4f * s, curPt.Y + 9.2f * s); _demoArrow[3] = new PointF(curPt.X + 8.5f * s, curPt.Y + 9.0f * s);

            using (Pen p = new Pen(t.Alpha(15, 130), Math.Max(1.2f, 1.3f * s)))
            using (SolidBrush curBr = new SolidBrush(Color.White))
            {
                _g.DrawEllipse(p, tx1 - 6f * s, ty1 - 6f * s, 12f * s, 12f * s);
                p.Color = t.Alpha(15, mIdx == 0 ? 60 : 85); p.DashStyle = DashStyle.Dot;
                _g.DrawLines(p, _demoCurve);
                p.DashStyle = DashStyle.Solid;
                if (mIdx > 0)
                {
                    p.Color = t[15]; p.Width = Math.Max(1.8f, 2.0f * s); p.StartCap = p.EndCap = LineCap.Round;
                    for (int i = 1; i < trailCount; i++) _g.DrawLine(p, _demoCurve[i - 1], _demoCurve[i]);
                }
                if (_demoPhase >= 0.72f)
                {
                    float pulse = (_demoPhase - 0.72f) / 0.28f, pr = (4f + pulse * 10f) * s;
                    p.Color = t.Alpha(18, Math.Max(0, (int)((1f - pulse) * 180f))); p.Width = Math.Max(1.3f, 1.5f * s);
                    _g.DrawEllipse(p, tx1 - pr, ty1 - pr, pr * 2f, pr * 2f);
                }
                p.Color = t.Opaque(0); p.Width = Math.Max(1.5f, 1.8f * s);
                _g.DrawPolygon(p, _demoArrow);
                _g.FillPolygon(curBr, _demoArrow);
            }

            float rx = sepX + 12f * s, rw = canvas.Right - rx - 10f * s;
            TxtF("Typing", F_SMALL, t[31], rx, canvas.Y + 8f * s, 60f * s, 16f * s, 0);
            TxtF(DemoSpeedLabels[mIdx], F_MONO_SM, t[15], rx + 48f * s, canvas.Y + 8f * s, rw - 48f * s, 16f * s, 2);

            int chars = mIdx == 0 ? (_demoPhase < 0.2f ? 0 : DemoSampleText.Length) : Math.Min(DemoSampleText.Length, (int)Math.Floor(_demoPhase * (DemoSampleText.Length + 3)));
            RectangleF typeRc = new RectangleF(rx, canvas.Y + 32f * s, rw, 24f * s);
            Box(typeRc, 4f, t[6], Color.Transparent);
            TxtF(DemoSampleText.Substring(0, chars) + ((((int)(_demoPhase * 12f)) & 1) == 0 ? "|" : ""), F_MONO_SM, t[29], typeRc.X + 8f * s, typeRc.Y, typeRc.Width - 14f * s, typeRc.Height, 4);
        }

        private void DrawSegmentedRow(Rectangle track, Rectangle[] segs, string[] labels, int activeIdx, int hitBase)
        {
            TrayTheme t = _t; float s = _scale;
            FillRoundRect(track, track.Height * 0.5f, t.Surf(11, _glass), Color.Transparent, 0f);
            for (int i = 0; i < segs.Length; i++)
            {
                bool active = (i == activeIdx), hov = (_hoverId == hitBase + i), prs = (_pressedId == hitBase + i);
                if (active || hov)
                {
                    float m = (active ? 2f : 2.5f) * s;
                    FillRoundRect(new RectangleF(segs[i].X + m, segs[i].Y + m, segs[i].Width - 2f * m, segs[i].Height - 2f * m), (segs[i].Height - 2f * m) * 0.5f, active ? t[15] : t[35], Color.Transparent, 0f);
                }
                Txt(labels[i], active ? F_BOLD : F_SMALL, active ? t[17] : (hov ? t[29] : t[31]), prs ? new RectangleF(segs[i].X, segs[i].Y + s, segs[i].Width, segs[i].Height) : (RectangleF)segs[i], 1);
            }
        }

        private void GhostBtn(Rectangle rc, string text, int hitId, Color fg, bool enabled)
        {
            TrayTheme t = _t; bool hov = enabled && (_hoverId == hitId), prs = enabled && (_pressedId == hitId);
            Btn(rc, text, F_SMALL, enabled ? (prs ? t[8] : (hov ? t[7] : t[6])) : t.Alpha(6, t.IsDark ? 60 : 120), Color.Transparent, enabled ? (hov ? t[29] : fg) : t.Alpha(31, 130), prs);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _refreshTimer.Stop(); _refreshTimer.Dispose(); } catch (Exception) { }
                try { _helpAnimTimer.Stop(); _helpAnimTimer.Dispose(); } catch (Exception) { }
                try { if (Region != null) Region = null; } catch (Exception) { }
            }
            base.Dispose(disposing);
            if (disposing)
            {
                try { _surface.Dispose(); } catch (Exception) { }
                if (_win10Region != null) { try { _win10Region.Dispose(); } catch (Exception) { } _win10Region = null; }
                DisposeFonts();
            }
        }
    }
}
