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
    internal enum BadgeKind
    {
        Ok = 0,
        ReadOnly = 1,
        Stop = 2,
        Error = 3
    }

    internal enum ThemeMode
    {
        Auto = 0,
        Dark = 1,
        Light = 2
    }

    internal enum FontRole
    {
        Title = 0,
        Section = 1,
        Bold = 2,
        Regular = 3,
        Small = 4,
        MonoSmall = 5
    }

    internal enum ClientFormat
    {
        Cli = 0,
        Toml = 1,
        Json = 2,
        VsCodeJson = 3
    }

    internal static class TrayWin32
    {
        [DllImport("user32.dll")]
        public static extern bool InSendMessage();

        [DllImport("shell32.dll")]
        public static extern IntPtr ILFindLastID(IntPtr pidl);
    }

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
        public readonly string Detail;

        public ActionLogEntry(long seq, long utcTicks, string action, int execMs, bool ok, string shortErr, int runId, bool isBlocked, string detail)
        {
            Seq = seq;
            UtcTicks = utcTicks;
            Action = action;
            ExecMs = execMs;
            Ok = ok;
            ShortErr = shortErr;
            RunId = runId;
            IsBlocked = isBlocked;
            Detail = detail;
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
        public static long ClearGen { get { lock (_statLock) { return _clearGen; } } }

        internal static bool IsMetaAction(string act)
        {
            return string.IsNullOrEmpty(act) ||
                   act.StartsWith("tray_", StringComparison.Ordinal) ||
                   act == "hw_kill_pause" ||
                   act == "takeover_pause";
        }

        internal static bool IsBlockedError(string err)
        {
            return err == "read_only_mode" ||
                   err == "user_interrupted" ||
                   err == "locked" ||
                   err == "target_elevated" ||
                   err == "target_self_blocked" ||
                   err == "launch_blocked" ||
                   err == "wrong_target" ||
                   err == "input_blocked" ||
                   err == "stale_layout" ||
                   err == "inactive_session";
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

        private static string SanitizeDetail(string raw, int maxLen)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            StringBuilder sb = new StringBuilder(Math.Min(raw.Length, maxLen));
            for (int i = 0; i < raw.Length && sb.Length < maxLen; i++)
            {
                char c = raw[i];
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.')
                    sb.Append(c);
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }

        public static void Record(string action, long execMs, bool ok, string errorCode)
        {
            Record(action, execMs, ok, errorCode, null);
        }

        public static void Record(string action, long execMs, bool ok, string errorCode, string detail)
        {
            string safeAct = SanitizeTag(action, 24);
            if (safeAct.Length == 0) safeAct = "unknown";
            string safeErr = ok ? null : SanitizeTag(errorCode, 32);
            if (!ok && string.IsNullOrEmpty(safeErr)) safeErr = "error";
            string safeDetail = SanitizeDetail(detail, 32);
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
                ActionLogEntry entry = new ActionLogEntry(seq, nowTicks, safeAct, ms, ok, safeErr, runId, isBlocked, safeDetail);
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

        public static long LastAgentTicks
        {
            get { lock (_statLock) { return _lastAgentTicks; } }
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

        public static void GetBadge(ActionLogEntry e, out string badge, out BadgeKind kind)
        {
            if (e.Action == "tray_pause" || e.Action == "hw_kill_pause" || e.Action == "takeover_pause" ||
                (!e.Ok && e.ShortErr == "user_interrupted"))
            {
                badge = "STOP";
                kind = BadgeKind.Stop;
            }
            else if (e.Action == "tray_readonly_on" || e.Action == "tray_resume_ro" ||
                     (!e.Ok && e.ShortErr == "read_only_mode"))
            {
                badge = "RO";
                kind = BadgeKind.ReadOnly;
            }
            else if (!e.Ok)
            {
                badge = "ERR";
                kind = BadgeKind.Error;
            }
            else
            {
                badge = "OK";
                kind = BadgeKind.Ok;
            }
        }

        public static string FormatHumanAction(ActionLogEntry e)
        {
            if (!e.Ok && !string.IsNullOrEmpty(e.ShortErr))
            {
                switch (e.ShortErr)
                {
                    case "read_only_mode": return "Blocked: watch only";
                    case "user_interrupted": return "Blocked: paused";
                    case "locked": return "Screen locked";
                    case "target_elevated": return "Blocked: admin window";
                    case "target_self_blocked": return "Blocked: own panel";
                    case "launch_blocked": return "Blocked: launch policy";
                    case "input_blocked": return "Blocked: input denied";
                    case "stale_layout": return "Layout changed";
                    case "inactive_session": return "Inactive session";
                }
            }
            switch (e.Action)
            {
                case "shot": return "Screenshot";
                case "uia": return "Read UI";
                case "click": return "Click";
                case "click_uia": return "Click button";
                case "type": return "Typed text";
                case "scroll": return "Scroll";
                case "drag": return "Drag";
                case "key": return "Key";
                case "focus": return "Focus";
                case "launch": return !string.IsNullOrEmpty(e.Detail) ? ("launch " + e.Detail) : "Launch app";
                case "wait_for": return "Wait for UI";
                case "clipboard": return "Clipboard";
                case "batch": return "Batch";
                case "status": return "Health check";
                case "sleep": return "Pause wait";
                case "tray_pause": return "Paused by you";
                case "hw_kill_pause": return "Kill-switch stop";
                case "takeover_pause": return "Mouse takeover stop";
                case "tray_resume": return "Control resumed";
                case "tray_resume_ro": return "Watch only resumed";
                case "tray_readonly_on": return "Watch only on";
                case "tray_readonly_off": return "Control enabled";
                default: return e.Action;
            }
        }

        public static string FormatEntries(List<ActionLogEntry> entries)
        {
            if (entries == null || entries.Count == 0) return "";
            StringBuilder sb = new StringBuilder(entries.Count * 64);
            for (int i = 0; i < entries.Count; i++)
            {
                ActionLogEntry e = entries[i];
                string badge;
                BadgeKind kind;
                GetBadge(e, out badge, out kind);
                DateTime localTs = new DateTime(e.UtcTicks, DateTimeKind.Utc).ToLocalTime();
                string label = FormatHumanAction(e);
                string tag = (kind == BadgeKind.Error)
                    ? ("[ERR " + (e.ShortErr ?? "error") + "]")
                    : ("[" + badge + "]");
                if (IsMetaAction(e.Action) && e.ExecMs == 0)
                {
                    sb.AppendFormat(CultureInfo.InvariantCulture, "{0:HH:mm:ss}  {1,-29}  {2}\r\n", localTs, label, tag);
                }
                else
                {
                    sb.AppendFormat(CultureInfo.InvariantCulture, "{0:HH:mm:ss}  {1,-22}{2,5}ms  {3}\r\n", localTs, label, e.ExecMs, tag);
                }
            }
            return sb.ToString();
        }
    }

    internal sealed class TrayPrefsData
    {
        public ThemeMode Theme = ThemeMode.Auto;
        public string Client = "cursor";
        public string Profile = "default";
        public string Motion = "off";
        public bool PinOnTop = false;
        public bool TakeoverLatch = true;
    }

    internal static class TrayPrefs
    {
        private static readonly object _ioLock = new object();

        public static string GetPrefsPath()
        {
            try
            {
                string lad = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(lad))
                    return Path.Combine(Path.Combine(lad, "win-ssh-gui"), "tray.prefs");
            }
            catch (Exception) { }
            return "";
        }

        public static TrayPrefsData Load()
        {
            TrayPrefsData d = new TrayPrefsData();
            string path = GetPrefsPath();
            if (string.IsNullOrEmpty(path)) return d;
            lock (_ioLock)
            {
                try
                {
                    if (!File.Exists(path)) return d;
                    string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string ln = lines[i].Trim();
                        if (ln.Length == 0 || ln[0] == '#') continue;
                        int eq = ln.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = ln.Substring(0, eq).Trim().ToLowerInvariant();
                        string v = ln.Substring(eq + 1).Trim().ToLowerInvariant();
                        if (k == "theme")
                        {
                            if (v == "dark") d.Theme = ThemeMode.Dark;
                            else if (v == "light") d.Theme = ThemeMode.Light;
                            else d.Theme = ThemeMode.Auto;
                        }
                        else if (k == "client" && McpConfigBuilder.IsValidClientKey(v))
                        {
                            d.Client = v;
                        }
                        else if (k == "profile")
                        {
                            if (v == "core" || v == "frontier" || v == "local-sgr" || v == "local_sgr") v = "default";
                            else if (v == "realtime") v = "fast";
                            if (Array.IndexOf(McpConfigBuilder.Profiles, v) >= 0) d.Profile = v;
                        }
                        else if (k == "motion" && Array.IndexOf(McpConfigBuilder.Motions, v) >= 0)
                        {
                            d.Motion = v;
                        }
                        else if (k == "pin")
                        {
                            d.PinOnTop = (v == "1" || v == "true");
                        }
                        else if (k == "takeover_latch")
                        {
                            d.TakeoverLatch = (v != "0" && v != "false");
                        }
                    }
                }
                catch (Exception) { }
            }
            return d;
        }

        public static void Save(TrayPrefsData d)
        {
            if (d == null) return;
            string path = GetPrefsPath();
            if (string.IsNullOrEmpty(path)) return;
            string themeStr = d.Theme == ThemeMode.Dark ? "dark" : (d.Theme == ThemeMode.Light ? "light" : "auto");
            StringBuilder sb = new StringBuilder(128);
            sb.Append("theme=").Append(themeStr).Append("\r\n");
            sb.Append("client=").Append(d.Client).Append("\r\n");
            sb.Append("profile=").Append(d.Profile).Append("\r\n");
            sb.Append("motion=").Append(d.Motion).Append("\r\n");
            sb.Append("pin=").Append(d.PinOnTop ? "1" : "0").Append("\r\n");
            sb.Append("takeover_latch=").Append(d.TakeoverLatch ? "1" : "0").Append("\r\n");
            lock (_ioLock)
            {
                try
                {
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    string tmp = path + ".tmp";
                    File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                    File.Copy(tmp, path, true);
                    try { File.Delete(tmp); } catch (Exception) { }
                }
                catch (Exception) { }
            }
        }
    }

    internal sealed class TrayStartArgs
    {
        public readonly int Port;
        public readonly bool AllowCapture;
        public readonly bool AutoShowPanel;

        public TrayStartArgs(int port, bool allowCapture, bool autoShowPanel)
        {
            Port = port;
            AllowCapture = allowCapture;
            AutoShowPanel = autoShowPanel;
        }
    }

    internal static class TrayUi
    {
        public const int STATE_IDLE = 0;
        public const int STATE_ACTIVE = 1;
        public const int STATE_PAUSED = 2;
        public const int STATE_READONLY = 3;

        public const uint WM_QUERYENDSESSION = 0x0011u;
        public const uint WM_ERASEBKGND = 0x0014u;
        public const uint WM_ENDSESSION = 0x0016u;
        public const uint WM_SETTINGCHANGE = 0x001Au;
        public const uint WM_CANCELMODE = 0x001Fu;
        public const uint WM_NCLBUTTONDOWN = 0x00A1u;
        public const uint WM_DPICHANGED = 0x02E0u;
        public const uint WM_TRAY_STATE = 0x8001u;
        public const uint WM_TRAY_SHOW = 0x8002u;
        public const uint WM_TRAY_QUIT = 0x8003u;
        public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011u;
        public const int ACTIVE_HOLD_MS = 1500;
        private const long TAKEOVER_WINDOW_TICKS = 15000L * TimeSpan.TicksPerMillisecond;
        private const int TAKEOVER_BASE_PX = 40;

        private const long HWND_STOPPED = -1L;
        private static volatile bool _enabled = false;
        private static volatile bool _stopRequested = false;
        private static volatile bool _takeoverLatchEnabled = true;
        private static long _trayMsgHwndRaw = 0L;
        internal static long _panelHwndRaw = 0L;
        private static int _inFlightOps = 0;
        private static int _mutatingInFlightOps = 0;
        private static long _lastActionTicks = 0L;
        internal static int _notifiedActive = 0;
        private static Thread _trayThread;

        // Compound transition log dedup + takeover latch override
        [ThreadStatic] private static bool _suppressNextRecord;
        [ThreadStatic] private static string _overrideNextRecord;

        // Between-commands physical mouse takeover state (guarded by _takeoverLock)
        private static readonly object _takeoverLock = new object();
        private static bool _takeoverArmed = false;
        private static int _takeoverAnchorX = 0;
        private static int _takeoverAnchorY = 0;
        private static long _takeoverAnchorTicks = 0L;

        public static bool IsEnabled { get { return _enabled; } }
        public static bool IsStopRequested { get { return _stopRequested; } }
        public static int InFlightOps { get { return Interlocked.CompareExchange(ref _inFlightOps, 0, 0); } }
        public static int MutatingInFlightOps { get { return Interlocked.CompareExchange(ref _mutatingInFlightOps, 0, 0); } }
        public static bool TakeoverLatchEnabled
        {
            get { return _takeoverLatchEnabled; }
            set { _takeoverLatchEnabled = value; if (!value) DisarmMouseTakeover(); }
        }

        internal static bool IsSafetyPollNeeded()
        {
            if (InFlightOps > 0) return true;
            lock (_takeoverLock)
            {
                if (_takeoverArmed && (DateTime.UtcNow.Ticks - _takeoverAnchorTicks) <= TAKEOVER_WINDOW_TICKS)
                    return true;
                _takeoverArmed = false;
            }
            long last = Interlocked.Read(ref _lastActionTicks);
            return last > 0L && (DateTime.UtcNow.Ticks - last) < (long)ACTIVE_HOLD_MS * TimeSpan.TicksPerMillisecond;
        }

        private static bool IsMutatingUiAction(string act)
        {
            return act == "click" || act == "click_uia" || act == "drag" ||
                   act == "scroll" || act == "type" || act == "key" || act == "batch" || act == "launch";
        }

        internal static void DisarmMouseTakeover()
        {
            lock (_takeoverLock) { _takeoverArmed = false; }
        }

        private static void ArmMouseTakeoverAnchor()
        {
            if (!_takeoverLatchEnabled || Program.IsUiPaused || Program.IsUiReadOnly) return;
            try
            {
                Win32.EnsureThreadDpiAware();
                Win32.POINT pt;
                if (!Win32.GetCursorPos(out pt)) return;
                lock (_takeoverLock)
                {
                    _takeoverAnchorX = pt.X;
                    _takeoverAnchorY = pt.Y;
                    _takeoverAnchorTicks = DateTime.UtcNow.Ticks;
                    _takeoverArmed = true;
                }
            }
            catch (Exception) { }
        }

        private static bool IsPointOnOwnPanel(Win32.POINT pt)
        {
            long raw = Interlocked.Read(ref _panelHwndRaw);
            if (raw == 0L) return false;
            try
            {
                IntPtr panelHwnd = new IntPtr(raw);
                IntPtr hit = Win32.WindowFromPoint(pt);
                if (hit == IntPtr.Zero) return false;
                if (hit == panelHwnd) return true;
                IntPtr root = Win32.GetAncestor(hit, 2u /* GA_ROOT */);
                return root == panelHwnd;
            }
            catch (Exception) { return false; }
        }

        private static int GetTakeoverThresholdPx(Win32.POINT pt)
        {
            try
            {
                IntPtr mon = Win32.MonitorFromPoint(pt, 2u);
                if (mon != IntPtr.Zero)
                {
                    uint dx, dy;
                    if (Win32.GetDpiForMonitor(mon, 0, out dx, out dy) == 0 && dx >= 96u && dx <= 480u)
                    {
                        int scaled = (int)Math.Round(TAKEOVER_BASE_PX * (dx / 96.0));
                        return scaled >= TAKEOVER_BASE_PX ? scaled : TAKEOVER_BASE_PX;
                    }
                }
            }
            catch (Exception) { }
            return TAKEOVER_BASE_PX;
        }

        internal static bool CheckLaptopKillSwitch()
        {
            if (!_enabled || Program.IsUiPaused) return false;
            try
            {
                bool ctrl = (Win32.GetAsyncKeyState(0x11 /* VK_CONTROL */) & 0x8000) != 0;
                bool alt = (Win32.GetAsyncKeyState(0x12 /* VK_MENU */) & 0x8000) != 0;
                if (ctrl && alt)
                {
                    bool pauseKey = (Win32.GetAsyncKeyState(0x13 /* VK_PAUSE */) & 0x8000) != 0;
                    bool backKey = (Win32.GetAsyncKeyState(0x08 /* VK_BACK */) & 0x8000) != 0;
                    if (pauseKey || backKey)
                    {
                        DisarmMouseTakeover();
                        Program.OnHardwareKillSwitchTriggered();
                        return true;
                    }
                }
            }
            catch (Exception) { }
            return false;
        }

        internal static bool CheckMouseTakeoverBetweenActions()
        {
            if (!_enabled || !_takeoverLatchEnabled || Program.IsUiPaused || Program.IsUiReadOnly || MutatingInFlightOps > 0)
            {
                DisarmMouseTakeover();
                return false;
            }
            int ax, ay;
            long aTicks;
            lock (_takeoverLock)
            {
                if (!_takeoverArmed) return false;
                if ((DateTime.UtcNow.Ticks - _takeoverAnchorTicks) > TAKEOVER_WINDOW_TICKS)
                {
                    _takeoverArmed = false;
                    return false;
                }
                ax = _takeoverAnchorX;
                ay = _takeoverAnchorY;
                aTicks = _takeoverAnchorTicks;
            }
            try
            {
                Win32.EnsureThreadDpiAware();
                Win32.POINT cur;
                if (!Win32.GetCursorPos(out cur)) return false;
                long dx = (long)cur.X - ax;
                long dy = (long)cur.Y - ay;
                int thresh = GetTakeoverThresholdPx(cur);
                if ((dx * dx + dy * dy) <= (long)thresh * thresh) return false;
                if (IsPointOnOwnPanel(cur)) return false;
                lock (_takeoverLock)
                {
                    if (!_takeoverArmed || _takeoverAnchorTicks != aTicks || MutatingInFlightOps > 0) return false;
                    _takeoverArmed = false;
                }
                LatchMouseTakeoverStop();
                return true;
            }
            catch (Exception) { return false; }
        }

        private static void LatchMouseTakeoverStop()
        {
            if (!_enabled || Program.IsUiPaused) return;
            DisarmMouseTakeover();
            _overrideNextRecord = "takeover_pause";
            try { Program.SetUiPaused(true, false); }
            finally { _overrideNextRecord = null; }
        }

        internal static void ExecuteCompoundUiMode(bool wantPause, bool wantReadOnly)
        {
            if (wantPause)
            {
                DisarmMouseTakeover();
                if (!Program.IsUiPaused) Program.SetUiPaused(true, false);
                return;
            }
            if (Program.IsUiPaused)
            {
                if (wantReadOnly)
                {
                    if (!Program.IsUiReadOnly)
                    {
                        // Control -> Stop -> Watch only: single clean "Watch only on" row
                        Program.SetUiReadOnly(true);
                        _suppressNextRecord = true;
                        try { Program.SetUiPaused(false, false); }
                        finally { _suppressNextRecord = false; }
                    }
                    else
                    {
                        // Watch only -> Stop -> Watch only: single "Watch only resumed" row
                        Program.SetUiPaused(false, false);
                    }
                }
                else
                {
                    if (Program.IsUiReadOnly)
                    {
                        // Watch only -> Stop -> Control: single clean "Control resumed" row
                        _suppressNextRecord = true;
                        try { Program.SetUiReadOnly(false); }
                        finally { _suppressNextRecord = false; }
                    }
                    Program.SetUiPaused(false, false);
                }
                return;
            }
            if (Program.IsUiReadOnly != wantReadOnly) Program.SetUiReadOnly(wantReadOnly);
        }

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

        private static readonly string[] CiEnvVars = new string[]
        {
            "CI", "GITHUB_ACTIONS", "TF_BUILD", "BUILD_BUILDID", "JENKINS_URL", "GITLAB_CI"
        };

        public static bool CanHostTrayUi()
        {
            if (IsTruthyEnv("SKYDESK_NO_TRAY") || IsTruthyEnv("WIN_SSH_GUI_NO_TRAY")) return false;
            if (Program.SelfSid == 0) return false;
            if (!Environment.UserInteractive) return false;
            for (int i = 0; i < CiEnvVars.Length; i++)
            {
                if (IsTruthyEnv(CiEnvVars[i])) return false;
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

        public static void Start(int port, bool allowCapture, bool autoShowPanel)
        {
            if (!CanHostTrayUi()) return;
            _stopRequested = false;
            Interlocked.Exchange(ref _trayMsgHwndRaw, 0L);
            Interlocked.Exchange(ref _panelHwndRaw, 0L);
            Thread t = new Thread(RunTrayThread);
            t.Name = "SkyDesk-TrayUI";
            t.IsBackground = true;
            t.SetApartmentState(ApartmentState.STA);
            _trayThread = t;
            t.Start(new TrayStartArgs(port, allowCapture, autoShowPanel));
        }

        private static void OnTrayThreadException(object sender, ThreadExceptionEventArgs e)
        {
            // Suppress modal WinForms ThreadExceptionDialog so SkyDesk-TrayUI never blocks shutdown or controls
        }

        private static void RunTrayThread(object state)
        {
            TrayStartArgs startArgs = state as TrayStartArgs;
            if (startArgs == null) return;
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

                using (TrayContext ctx = new TrayContext(startArgs.Port, startArgs.AllowCapture))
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
                    if (startArgs.AutoShowPanel) ctx.ShowPanel();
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
                DisarmMouseTakeover();
                Interlocked.Exchange(ref _panelHwndRaw, 0L);
            }
        }

        public static void StopAndJoin(int timeoutMs)
        {
            _stopRequested = true;
            _enabled = false;
            DisarmMouseTakeover();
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

        private static readonly string[] StateLabels = new string[] { "Ready", "Working", "Paused", "Watch only" };

        public static string GetStateLabel(int st)
        {
            return (st >= 0 && st < StateLabels.Length) ? StateLabels[st] : "Ready";
        }

        public static bool BeginAction(string action)
        {
            if (!_enabled || action == "ping") return false;
            CheckLaptopKillSwitch();
            if (IsMutatingUiAction(action))
            {
                CheckMouseTakeoverBetweenActions();
                DisarmMouseTakeover();
                Interlocked.Increment(ref _mutatingInFlightOps);
            }
            Interlocked.Increment(ref _inFlightOps);
            Interlocked.Exchange(ref _lastActionTicks, DateTime.UtcNow.Ticks);
            if (Interlocked.CompareExchange(ref _notifiedActive, 1, 0) == 0) NotifyStateChanged();
            return true;
        }

        public static void EndAction(string action, long execMs, bool ok, string errorCode)
        {
            EndAction(action, execMs, ok, errorCode, null);
        }

        public static void EndAction(string action, long execMs, bool ok, string errorCode, string detail)
        {
            if (!_enabled || action == "ping") return;
            Interlocked.Exchange(ref _lastActionTicks, DateTime.UtcNow.Ticks);
            int remaining = Interlocked.Decrement(ref _inFlightOps);
            if (remaining < 0)
            {
                Interlocked.Exchange(ref _inFlightOps, 0);
                remaining = 0;
            }
            int mutRemaining = MutatingInFlightOps;
            if (IsMutatingUiAction(action))
            {
                mutRemaining = Interlocked.Decrement(ref _mutatingInFlightOps);
                if (mutRemaining < 0)
                {
                    Interlocked.Exchange(ref _mutatingInFlightOps, 0);
                    mutRemaining = 0;
                }
            }
            ActionLogRing.Record(action, execMs, ok, errorCode, detail);

            if (!ok && errorCode == "user_interrupted" && _takeoverLatchEnabled &&
                !Program.IsUiPaused && !Program.IsUiReadOnly)
            {
                // Mid-flight physical mouse takeover detected by InputSend/HumanInput -> latch Stop
                LatchMouseTakeoverStop();
            }
            else if (ok && mutRemaining == 0 && IsMutatingUiAction(action) &&
                     _takeoverLatchEnabled && !Program.IsUiPaused && !Program.IsUiReadOnly)
            {
                // Arm 15s post-action anchor to catch physical mouse grab across LLM turns & read-only shots
                ArmMouseTakeoverAnchor();
                NotifyStateChanged();
            }
        }

        public static void RecordAction(string action, long execMs, bool ok, string errorCode)
        {
            if (!_enabled) return;
            if (_suppressNextRecord) return;
            string effective = action;
            if (!string.IsNullOrEmpty(_overrideNextRecord))
            {
                effective = _overrideNextRecord;
                _overrideNextRecord = null;
            }
            else if (effective == "tray_resume" && Program.IsUiReadOnly)
            {
                effective = "tray_resume_ro";
            }
            ActionLogRing.Record(effective, execMs, ok, errorCode);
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

        private static string TryFindMsixClaudeConfig()
        {
            try
            {
                string lad = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(lad)) return null;
                string pkgs = Path.Combine(lad, "Packages");
                if (!Directory.Exists(pkgs)) return null;
                string[] dirs = Directory.GetDirectories(pkgs, "Claude_*");
                for (int i = 0; i < dirs.Length; i++)
                {
                    string candidate = Path.Combine(dirs[i], "LocalCache\\Roaming\\Claude\\claude_desktop_config.json");
                    if (File.Exists(candidate)) return candidate;
                }
            }
            catch (Exception) { }
            return null;
        }

        private static bool OpenDirectoryInExplorerSafe(string dirPath)
        {
            IntPtr folderPidl = Win32.ILCreateFromPathW(dirPath);
            if (folderPidl == IntPtr.Zero) return false;
            try
            {
                // Passing cidl=1 with a child item opens dirPath itself (not its parent!)
                string firstChild = null;
                try
                {
                    foreach (string entry in Directory.EnumerateFileSystemEntries(dirPath))
                    {
                        firstChild = entry;
                        break;
                    }
                }
                catch (Exception) { }

                if (!string.IsNullOrEmpty(firstChild))
                {
                    IntPtr childFullPidl = Win32.ILCreateFromPathW(firstChild);
                    if (childFullPidl != IntPtr.Zero)
                    {
                        IntPtr apidlBuf = IntPtr.Zero;
                        try
                        {
                            IntPtr childRelPidl = TrayWin32.ILFindLastID(childFullPidl);
                            if (childRelPidl != IntPtr.Zero)
                            {
                                apidlBuf = Marshal.AllocHGlobal(IntPtr.Size);
                                Marshal.WriteIntPtr(apidlBuf, childRelPidl);
                                if (Win32.SHOpenFolderAndSelectItems(folderPidl, 1u, apidlBuf, 0u) == 0)
                                    return true;
                            }
                        }
                        finally
                        {
                            if (apidlBuf != IntPtr.Zero) Marshal.FreeHGlobal(apidlBuf);
                            Win32.ILFree(childFullPidl);
                        }
                    }
                }

                // Empty folder: attempt self-selection with a 2-byte zeroed ITEMIDLIST
                IntPtr emptyPidl = IntPtr.Zero;
                IntPtr emptyArr = IntPtr.Zero;
                try
                {
                    emptyPidl = Marshal.AllocCoTaskMem(2);
                    Marshal.WriteInt16(emptyPidl, 0);
                    emptyArr = Marshal.AllocHGlobal(IntPtr.Size);
                    Marshal.WriteIntPtr(emptyArr, emptyPidl);
                    if (Win32.SHOpenFolderAndSelectItems(folderPidl, 1u, emptyArr, 0u) == 0)
                        return true;
                }
                finally
                {
                    if (emptyArr != IntPtr.Zero) Marshal.FreeHGlobal(emptyArr);
                    if (emptyPidl != IntPtr.Zero) Marshal.FreeCoTaskMem(emptyPidl);
                }

                // Final fallback: reveal empty folder inside its parent
                return Win32.SHOpenFolderAndSelectItems(folderPidl, 0u, IntPtr.Zero, 0u) == 0;
            }
            finally
            {
                Win32.ILFree(folderPidl);
            }
        }

        public static bool OpenConfigFolderSafe(string clientKey)
        {
            if (!McpConfigBuilder.HasFolderPath(clientKey)) return false;
            string hint = McpConfigBuilder.GetClientPathHint(clientKey);
            try
            {
                string cur = Environment.ExpandEnvironmentVariables(hint);
                if (!File.Exists(cur) && clientKey == "claude_desktop")
                {
                    string msix = TryFindMsixClaudeConfig();
                    if (!string.IsNullOrEmpty(msix)) cur = msix;
                }
                if (File.Exists(cur))
                {
                    IntPtr pidl = Win32.ILCreateFromPathW(cur);
                    if (pidl == IntPtr.Zero) return false;
                    try { return Win32.SHOpenFolderAndSelectItems(pidl, 0u, IntPtr.Zero, 0u) == 0; }
                    finally { Win32.ILFree(pidl); }
                }

                string targetDir = null;
                for (int g = 0; !string.IsNullOrEmpty(cur) && g < 8; g++)
                {
                    cur = Path.GetDirectoryName(cur);
                    if (!string.IsNullOrEmpty(cur) && Directory.Exists(cur)) { targetDir = cur; break; }
                }
                if (string.IsNullOrEmpty(targetDir)) return false;
                return OpenDirectoryInExplorerSafe(targetDir);
            }
            catch (Exception) { return false; }
        }
    }

    internal sealed class TrayTheme
    {
        public readonly bool IsDark;
        public readonly int DwmBorderColorRef;
        public readonly Color BaseGlass;
        public readonly Color OuterBorder;
        public readonly Color OuterBorderOpaque;
        public readonly Color Divider;
        public readonly Color CardFill;
        public readonly Color CardBorder;
        public readonly Color TileFill;
        public readonly Color TileHover;
        public readonly Color TilePressed;
        public readonly Color TileBorder;
        public readonly Color TileBorderHover;
        public readonly Color WellFill;
        public readonly Color WellBorder;
        public readonly Color ChipSelFill;
        public readonly Color ChipSelText;
        public readonly Color Accent;
        public readonly Color AccentHover;
        public readonly Color AccentText;
        public readonly Color Emerald;
        public readonly Color EmeraldBg;
        public readonly Color EmeraldBorder;
        public readonly Color Coral;
        public readonly Color CoralBg;
        public readonly Color CoralBorder;
        public readonly Color PausedTileFill;
        public readonly Color PausedTileHover;
        public readonly Color Amber;
        public readonly Color AmberBg;
        public readonly Color AmberBorder;
        public readonly Color TextPrimary;
        public readonly Color TextSecondary;
        public readonly Color TextMuted;
        public readonly Color ToggleTrackOff;
        public readonly Color ToggleBorderOff;
        public readonly Color ToggleKnobOff;
        public readonly Color IconBtnHover;
        public readonly Color ScrollThumb;
        public readonly Color TabActiveFill;
        public readonly Color TabActiveBorder;
        public readonly Color MenuSel;

        private static Color Argb(uint hex) { return Color.FromArgb(unchecked((int)hex)); }

        private TrayTheme(bool isDark)
        {
            IsDark = isDark;
            DwmBorderColorRef = isDark ? 0x00543B2B : 0x00E1D5CB;
            if (isDark)
            {
                BaseGlass = Argb(0xAC0F172Au);
                OuterBorder = Argb(0x2EFFFFFFu);
                OuterBorderOpaque = Argb(0xFF334155u);
                Divider = Argb(0x1CFFFFFFu);
                CardFill = Argb(0x80162033u);
                CardBorder = Argb(0x26FFFFFFu);
                TileFill = Argb(0x7A1E2C44u);
                TileHover = Argb(0xA52C3E5Cu);
                TilePressed = Argb(0xBE182438u);
                TileBorder = Argb(0x28FFFFFFu);
                TileBorderHover = Argb(0x54FFFFFFu);
                WellFill = Argb(0xA4090F1Cu);
                WellBorder = Argb(0x20FFFFFFu);
                ChipSelFill = Argb(0xA8104266u);
                ChipSelText = Argb(0xFFF0F9FFu);
                Accent = Argb(0xFF38BDF8u);
                AccentHover = Argb(0xFF60CDFCu);
                AccentText = Argb(0xFF071928u);
                Emerald = Argb(0xFF34D399u);
                EmeraldBg = Argb(0xA010382Eu);
                EmeraldBorder = Argb(0xB92A8666u);
                Coral = Argb(0xFFF87171u);
                CoralBg = Argb(0xA54C151Cu);
                CoralBorder = Argb(0xC3DC4444u);
                PausedTileFill = Argb(0xAF7F1D1Du);
                PausedTileHover = Argb(0xCD992424u);
                Amber = Argb(0xFFFBBF24u);
                AmberBg = Argb(0xA04A300Cu);
                AmberBorder = Argb(0xC3D97706u);
                TextPrimary = Argb(0xFFF8FAFCu);
                TextSecondary = Argb(0xFFCBD5E1u);
                TextMuted = Argb(0xFF94A3B8u);
                ToggleTrackOff = Argb(0x960F172Au);
                ToggleBorderOff = Argb(0x9694A3B8u);
                ToggleKnobOff = Argb(0xFFCBD5E1u);
                IconBtnHover = Argb(0x24FFFFFFu);
                ScrollThumb = Argb(0x6E94A3B8u);
                TabActiveFill = Argb(0xD623344Fu);
                TabActiveBorder = Argb(0x5838BDF8u);
                MenuSel = Argb(0xFF273752u);
            }
            else
            {
                BaseGlass = Argb(0xCEF4F7FBu);
                OuterBorder = Argb(0xD7CBD5E1u);
                OuterBorderOpaque = Argb(0xFFCBD5E1u);
                Divider = Argb(0x220F172Au);
                CardFill = Argb(0xDCFFFFFFu);
                CardBorder = Argb(0xE1CBD5E1u);
                TileFill = Argb(0xE8EEF4FAu);
                TileHover = Argb(0xF6E2ECF7u);
                TilePressed = Argb(0xF6D5E3F2u);
                TileBorder = Argb(0xE6CBD5E1u);
                TileBorderHover = Argb(0xFF94A3B8u);
                WellFill = Argb(0xDCEBF1F7u);
                WellBorder = Argb(0xE1CBD5E1u);
                ChipSelFill = Argb(0xEAE0F2FEu);
                ChipSelText = Argb(0xFF0369A1u);
                Accent = Argb(0xFF0284C7u);
                AccentHover = Argb(0xFF0369A1u);
                AccentText = Argb(0xFFFFFFFFu);
                Emerald = Argb(0xFF059669u);
                EmeraldBg = Argb(0xE8D1FAE5u);
                EmeraldBorder = Argb(0xFF6EE7B7u);
                Coral = Argb(0xFFDC2626u);
                CoralBg = Argb(0xECFEE2E2u);
                CoralBorder = Argb(0xFFF87171u);
                PausedTileFill = Argb(0xECFEE2E2u);
                PausedTileHover = Argb(0xF8FECACAu);
                Amber = Argb(0xFFB45309u);
                AmberBg = Argb(0xECFEF3C7u);
                AmberBorder = Argb(0xFFF59E0Bu);
                TextPrimary = Argb(0xFF0F172Au);
                TextSecondary = Argb(0xFF334155u);
                TextMuted = Argb(0xFF526071u); // WCAG AA >= 6.3:1
                ToggleTrackOff = Argb(0xDCE2E8F0u);
                ToggleBorderOff = Argb(0xFF94A3B8u);
                ToggleKnobOff = Argb(0xFF475569u);
                IconBtnHover = Argb(0x160F172Au);
                ScrollThumb = Argb(0x7864748Bu);
                TabActiveFill = Argb(0xFAFFFFFFu);
                TabActiveBorder = Argb(0x700284C7u);
                MenuSel = Argb(0xFFE0F2FEu);
            }
        }

        public static Color Opaque(Color c) { return Color.FromArgb(255, c.R, c.G, c.B); }
        public static Color Surf(Color c, bool glass) { return glass ? c : Opaque(c); }
        public static Color Alpha(Color c, int a) { return Color.FromArgb(a, c.R, c.G, c.B); }

        public Color BadgeColor(BadgeKind kind)
        {
            if (kind == BadgeKind.ReadOnly) return Amber;
            if (kind == BadgeKind.Stop || kind == BadgeKind.Error) return Coral;
            return Emerald;
        }

        public static readonly TrayTheme Dark = new TrayTheme(true);
        public static readonly TrayTheme Light = new TrayTheme(false);

        public static TrayTheme ForMode(bool isDark) { return isDark ? Dark : Light; }

        public static bool TryGetEnvThemeOverride(out bool isDark)
        {
            string envTheme = Environment.GetEnvironmentVariable("SKYDESK_TRAY_THEME");
            if (!string.IsNullOrEmpty(envTheme))
            {
                string t = envTheme.Trim().ToLowerInvariant();
                if (t == "light") { isDark = false; return true; }
                if (t == "dark") { isDark = true; return true; }
            }
            isDark = true;
            return false;
        }

        public static bool DetectSystemDarkTheme()
        {
            bool envDark;
            if (TryGetEnvThemeOverride(out envDark)) return envDark;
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

        public static bool DetectTaskbarLightTheme()
        {
            try
            {
                object val = Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "SystemUsesLightTheme",
                    null);
                if (val is int) return ((int)val) != 0;
            }
            catch (Exception) { }
            return false;
        }

        public static bool IsTransparencyEnabled()
        {
            try
            {
                if (SystemInformation.HighContrast) return false;
                object val = Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "EnableTransparency",
                    null);
                if (val is int) return ((int)val) != 0;
            }
            catch (Exception) { }
            return true;
        }
    }

    internal static class TrayIconRenderer
    {
        public static readonly Color ColIdle = Color.FromArgb(56, 189, 248);         // #38BDF8
        public static readonly Color ColActive = Color.FromArgb(52, 211, 153);       // #34D399
        public static readonly Color ColPaused = Color.FromArgb(239, 68, 68);        // #EF4444
        public static readonly Color ColReadOnly = Color.FromArgb(245, 158, 11);     // #F59E0B
        private static readonly Color ColIdleLight = Color.FromArgb(2, 132, 199);    // #0284C7
        private static readonly Color ColActiveLight = Color.FromArgb(5, 150, 105);  // #059669
        private static readonly Color ColPausedLight = Color.FromArgb(220, 38, 38);  // #DC2626
        private static readonly Color ColReadOnlyLight = Color.FromArgb(217, 119, 6);// #D97706
        private static readonly Color ColDarkBg = Color.FromArgb(15, 23, 42);        // #0F172A
        private static readonly Color ColLightBg = Color.FromArgb(248, 250, 252);    // #F8FAFC
        private static readonly Color ColFrameDark = Color.FromArgb(241, 245, 249);  // #F1F5F9
        private static readonly Color ColFrameLight = Color.FromArgb(15, 23, 42);    // #0F172A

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

        private static readonly Color[] StateColsDark = new Color[] { ColIdle, ColActive, ColPaused, ColReadOnly };
        private static readonly Color[] StateColsLight = new Color[] { ColIdleLight, ColActiveLight, ColPausedLight, ColReadOnlyLight };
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
            using (SolidBrush br = new SolidBrush(ColFrameDark))
            {
                using (GraphicsPath bgPath = CreateRoundedRectPath(rc.X, rc.Y, rc.Width, rc.Height, 8f * s))
                using (LinearGradientBrush bgBr = new LinearGradientBrush(rc, Color.FromArgb(255, 22, 37, 64), Color.FromArgb(255, 11, 20, 38), LinearGradientMode.Vertical))
                {
                    g.FillPath(bgBr, bgPath);
                    g.DrawPath(p, bgPath);
                }

                p.Color = ColFrameDark; p.Width = Math.Max(1.3f, 1.6f * s);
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
            return RenderStateIcon(state, size, false);
        }

        public static Icon RenderStateIcon(int state, int size, bool lightTaskbar)
        {
            int px = size < 16 ? 16 : (size > 64 ? 64 : size);
            Color[] pal = lightTaskbar ? StateColsLight : StateColsDark;
            Color accent = (state >= 0 && state < 4) ? pal[state] : pal[0];
            Color tileBg = lightTaskbar ? ColLightBg : ColDarkBg;
            Color frameCol = lightTaskbar ? ColFrameLight : ColFrameDark;

            using (Bitmap bmp = new Bitmap(px, px, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                using (SolidBrush br = new SolidBrush(tileBg))
                using (Pen p = new Pen(accent, Math.Max(1.1f, 1.3f * (px / 16f))))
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
                        br.Color = accent;
                        using (GraphicsPath inner = CreateRoundedRectPath(2.0f * s, 2.0f * s, 12.0f * s, 12.0f * s, 2.4f * s)) g.FillPath(br, inner);
                        br.Color = Color.White;
                        g.FillRectangle(br, 4.7f * s, 4.2f * s, 2.4f * s, 7.6f * s);
                        g.FillRectangle(br, 8.9f * s, 4.2f * s, 2.4f * s, 7.6f * s);
                    }
                    else
                    {
                        p.Color = frameCol; p.Width = Math.Max(1.2f, 1.45f * s);
                        p.StartCap = p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                        g.DrawLines(p, ScalePts(0f, 0f, s, IconFrame));
                        br.Color = accent;
                        g.FillPolygon(br, ScalePts(0f, 0f, s, IconWing));

                        if (state == TrayUi.STATE_ACTIVE || state == TrayUi.STATE_READONLY)
                        {
                            br.Color = tileBg; g.FillEllipse(br, 9.5f * s, 9.5f * s, 5.5f * s, 5.5f * s);
                            br.Color = accent; g.FillEllipse(br, 10.4f * s, 10.4f * s, 3.7f * s, 3.7f * s);
                        }
                    }
                }
                return CreateOwnedIconFromBitmap(bmp);
            }
        }
    }

    internal struct PrimaryClientGroup
    {
        public readonly string Key;
        public readonly string Label;
        public readonly string Subtitle;

        public PrimaryClientGroup(string key, string label, string subtitle)
        {
            Key = key;
            Label = label;
            Subtitle = subtitle;
        }
    }

    internal struct ClientSpec
    {
        public readonly string Key;
        public readonly string GroupKey;
        public readonly string MenuLabel;
        public readonly string PathHint;
        public readonly string PasteHint;
        public readonly ClientFormat Format;

        public ClientSpec(string key, string groupKey, string menuLabel, string pathHint, string pasteHint, ClientFormat format)
        {
            Key = key;
            GroupKey = groupKey;
            MenuLabel = menuLabel;
            PathHint = pathHint;
            PasteHint = pasteHint;
            Format = format;
        }
    }

    internal static class McpConfigBuilder
    {
        // Owner's approved 2x3 grid in 1. App:
        // Claude | Codex | Cursor
        // LM Studio | Antigravity | Other JSON
        public static readonly PrimaryClientGroup[] PrimaryGroups = new PrimaryClientGroup[]
        {
            new PrimaryClientGroup("claude", "Claude", ""),
            new PrimaryClientGroup("codex", "Codex", "Shared by Codex Desktop, CLI, and IDE"),
            new PrimaryClientGroup("cursor", "Cursor", "Works with Cursor and Grok Build (.cursor/mcp.json)"),
            new PrimaryClientGroup("lm_studio", "LM Studio", "Program sidebar > Install > Edit mcp.json"),
            new PrimaryClientGroup("antigravity", "Antigravity", "Shared by Antigravity App, IDE, and CLI"),
            new PrimaryClientGroup("other", "Other JSON", "")
        };

        public static readonly string[] ClaudeSubKeys = new string[] { "claude_code", "claude_desktop" };
        public static readonly string[] ClaudeSubLabels = new string[] { "Code", "Desktop" };
        public static readonly string[] OtherSubKeys = new string[] { "vscode", "devin", "generic" };
        public static readonly string[] OtherSubLabels = new string[] { "VS Code", "Devin", "Generic" };

        public static readonly ClientSpec[] Clients = new ClientSpec[]
        {
            new ClientSpec("claude_code", "claude", "Claude Code",
                "Run in PowerShell / Terminal",
                "Paste and run in PowerShell / Terminal",
                ClientFormat.Cli),
            new ClientSpec("claude_desktop", "claude", "Claude Desktop",
                "%APPDATA%\\Claude\\claude_desktop_config.json",
                "Paste inside \"mcpServers\", then quit tray & reopen",
                ClientFormat.Json),
            new ClientSpec("codex", "codex", "Codex",
                "%USERPROFILE%\\.codex\\config.toml",
                "Paste into config.toml, then restart Codex",
                ClientFormat.Toml),
            new ClientSpec("cursor", "cursor", "Cursor",
                "%USERPROFILE%\\.cursor\\mcp.json",
                "Paste inside \"mcpServers\", then restart app",
                ClientFormat.Json),
            new ClientSpec("lm_studio", "lm_studio", "LM Studio",
                "%USERPROFILE%\\.lmstudio\\mcp.json",
                "Paste inside \"mcpServers\" (Program > Install)",
                ClientFormat.Json),
            new ClientSpec("antigravity", "antigravity", "Antigravity",
                "%USERPROFILE%\\.gemini\\config\\mcp_config.json",
                "Paste inside \"mcpServers\", then restart app",
                ClientFormat.Json),
            new ClientSpec("vscode", "other", "VS Code (Copilot)",
                "%USERPROFILE%\\.copilot\\mcp-config.json",
                "Paste inside \"mcpServers\", then reload VS Code",
                ClientFormat.VsCodeJson),
            new ClientSpec("devin", "other", "Devin Desktop",
                "%APPDATA%\\devin\\mcp_config.json",
                "Paste inside \"mcpServers\", then restart app",
                ClientFormat.Json),
            new ClientSpec("generic", "other", "Other JSON",
                "Standard mcpServers JSON (Cline, Roo, etc.)",
                "Paste inside your client's \"mcpServers\" JSON",
                ClientFormat.Json)
        };

        public static readonly string[] Profiles = new string[] { "default", "full", "fast" };
        public static readonly string[] ProfileLabels = new string[] { "Default", "Full", "Fast" };
        public static readonly string[] ProfileDescs = new string[]
        {
            "Recommended \u00B7 7 lean tools \u00B7 compact e1..eN & auto-guards",
            "All 14 tools \u00B7 UIA, wait_for, clipboard, batch",
            "Fast loop \u00B7 7 tools \u00B7 0ms wait, diffs & auto-skip"
        };
        public static readonly string[] Motions = new string[] { "off", "subtle", "natural", "casual" };
        public static readonly string[] MotionDescs = new string[]
        {
            "Instant moves & typing \u00B7 fastest for automation",
            "Slight curves & timing \u00B7 ~150 WPM",
            "Human curves & small overshoots \u00B7 ~95 WPM",
            "Relaxed pace & visible corrections \u00B7 ~62 WPM"
        };
        public const string WingetUvInstallCmd = "winget install --id=astral-sh.uv -e";

        private static int FindClientIndex(string clientKey)
        {
            for (int i = 0; i < Clients.Length; i++)
            {
                if (Clients[i].Key == clientKey) return i;
            }
            return -1;
        }

        public static bool IsValidClientKey(string clientKey)
        {
            return FindClientIndex(clientKey) >= 0;
        }

        public static string GetGroupKey(string clientKey)
        {
            int idx = FindClientIndex(clientKey);
            return idx >= 0 ? Clients[idx].GroupKey : "cursor";
        }

        public static string GetClientPathHint(string clientKey)
        {
            int idx = FindClientIndex(clientKey);
            return idx >= 0 ? Clients[idx].PathHint : "";
        }

        public static bool HasFolderPath(string clientKey)
        {
            string hint = GetClientPathHint(clientKey);
            return !string.IsNullOrEmpty(hint) && hint.IndexOf('\\') >= 0;
        }

        public static string GetPasteHint(string clientKey)
        {
            int idx = FindClientIndex(clientKey);
            return idx >= 0 ? Clients[idx].PasteHint : "Paste inside \"mcpServers\", then restart app";
        }

        public static string GetConfigHeaderHint(string clientKey)
        {
            if (clientKey == "claude_code") return "CLI command (global user scope)";
            if (!HasFolderPath(clientKey)) return "Click box to copy JSON";
            return "Click path to open folder";
        }

        private static List<string> BuildUvxArgs(string profile, string motion, int port)
        {
            List<string> args = new List<string>(new string[] { "--from", "skydesk", "skydesk-mcp", "--local", "--auto-init" });
            if (profile == "full") { args.Add("--profile"); args.Add("full"); }
            else if (profile == "fast") { args.Add("--fast"); }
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

        public static string BuildSnippet(string clientKey, string profile, string motion, int port)
        {
            int idx = FindClientIndex(clientKey);
            ClientFormat fmt = idx >= 0 ? Clients[idx].Format : ClientFormat.Json;
            List<string> args = BuildUvxArgs(profile, motion, port);
            StringBuilder sb = new StringBuilder(192);
            if (fmt == ClientFormat.Cli)
            {
                sb.Append("claude mcp add --scope user skydesk -- uvx");
                for (int i = 0; i < args.Count; i++)
                {
                    string a = args[i];
                    sb.Append(' ').Append(a.IndexOfAny(new char[] { ' ', '\t', '"', '&', '|', ';', '$', '(', ')' }) >= 0 ? ("\"" + a.Replace("\"", "\\\"") + "\"") : a);
                }
                return sb.ToString();
            }
            if (fmt == ClientFormat.Toml)
            {
                sb.Append("[mcp_servers.skydesk]\r\ncommand = \"uvx\"\r\nargs = [");
                for (int i = 0; i < args.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append('"').Append(args[i].Replace("\\", "/").Replace("\"", "\\\"")).Append('"');
                }
                sb.Append(']');
                return sb.ToString();
            }
            sb.Append("{\r\n  \"mcpServers\": {\r\n    \"skydesk\": {\r\n");
            if (fmt == ClientFormat.VsCodeJson)
                sb.Append("      \"type\": \"stdio\",\r\n");
            sb.Append("      \"command\": \"uvx\",\r\n      \"args\": [");
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append('"').Append(args[i].Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
            }
            sb.Append("]\r\n    }\r\n  }\r\n}");
            return sb.ToString();
        }
    }

    internal sealed class ThemedColorTable : ProfessionalColorTable
    {
        private readonly TrayTheme _t;
        public ThemedColorTable(TrayTheme t) { _t = t; }
        public override Color ToolStripDropDownBackground { get { return TrayTheme.Opaque(_t.CardFill); } }
        public override Color ImageMarginGradientBegin { get { return TrayTheme.Opaque(_t.CardFill); } }
        public override Color ImageMarginGradientMiddle { get { return TrayTheme.Opaque(_t.CardFill); } }
        public override Color ImageMarginGradientEnd { get { return TrayTheme.Opaque(_t.CardFill); } }
        public override Color MenuBorder { get { return _t.OuterBorderOpaque; } }
        public override Color MenuItemBorder { get { return _t.Accent; } }
        public override Color MenuItemSelected { get { return _t.MenuSel; } }
        public override Color MenuItemSelectedGradientBegin { get { return _t.MenuSel; } }
        public override Color MenuItemSelectedGradientEnd { get { return _t.MenuSel; } }
        public override Color SeparatorDark { get { return _t.OuterBorderOpaque; } }
        public override Color SeparatorLight { get { return TrayTheme.Opaque(_t.CardFill); } }
        public override Color CheckBackground { get { return _t.Accent; } }
        public override Color CheckSelectedBackground { get { return _t.AccentHover; } }
    }

    internal sealed class ThemedMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly TrayTheme _t;
        public ThemedMenuRenderer(TrayTheme t) : base(new ThemedColorTable(t)) { _t = t; RoundedEdges = false; }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? _t.TextPrimary : _t.TextMuted;
            base.OnRenderItemText(e);
        }
        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = _t.TextMuted;
            base.OnRenderArrow(e);
        }
    }

    internal sealed class TrayMessageWindow : NativeWindow
    {
        private readonly TrayContext _owner;
        private readonly uint _wmTaskbarCreated;
        private bool _sawQueryEndSession = false;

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
            if (msg == TrayUi.WM_SETTINGCHANGE)
            {
                string param = null;
                try { if (m.LParam != IntPtr.Zero) param = Marshal.PtrToStringUni(m.LParam); }
                catch (Exception) { }
                if (string.IsNullOrEmpty(param) || string.Equals(param, "ImmersiveColorSet", StringComparison.OrdinalIgnoreCase))
                    _owner.OnSystemThemeChanged();
                base.WndProc(ref m);
                return;
            }
            if (msg == TrayUi.WM_QUERYENDSESSION)
            {
                // Only record genuine OS session shutdown/logoff (reject spoofed PostMessage/SendMessage)
                if (TrayWin32.InSendMessage() && Win32.GetSystemMetrics(0x2000 /* SM_SHUTTINGDOWN */) != 0)
                    _sawQueryEndSession = true;
                m.Result = new IntPtr(1);
                return;
            }
            if (msg == TrayUi.WM_ENDSESSION)
            {
                bool ending = (m.WParam != IntPtr.Zero);
                bool genuine = ending && _sawQueryEndSession && TrayWin32.InSendMessage() &&
                               Win32.GetSystemMetrics(0x2000 /* SM_SHUTTINGDOWN */) != 0;
                _sawQueryEndSession = false;
                if (genuine)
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
        private readonly bool _allowCaptureArg;
        private readonly TrayMessageWindow _msgWin;
        private readonly Icon[] _stateIcons = new Icon[4];
        private readonly Icon _windowIcon;
        private readonly NotifyIcon _notifyIcon;
        private readonly ContextMenuStrip _menu;
        private readonly Font _boldMenuFont;
        private readonly ToolStripMenuItem _miPause;
        private readonly ToolStripMenuItem _miReadOnly;
        private readonly ToolStripMenuItem _miPin;
        private readonly ToolStripMenuItem _miCopy;
        private readonly ToolStripMenuItem _miStatus;
        private readonly System.Windows.Forms.Timer _idleRevertTimer;
        private readonly System.Windows.Forms.Timer _safetyPollTimer;
        private ControlPanelForm _panel;
        private int _lastVisualState = -1;
        private bool _shutDown = false;
        private bool _lastTaskbarLight;
        private int _iconPx;

        internal int ActiveTab = 0;
        internal ThemeMode ActiveThemeMode;
        internal string SelectedClient;
        internal string LastClaudeClient = "claude_code";
        internal string LastOtherClient = "vscode";
        internal string SelectedProfile;
        internal string SelectedMotion;
        internal bool PinOnTop;
        internal bool SessionAllowCapture;
        internal bool LastCaptureExcluded = false;
        internal bool LastWdaUnsupported = false;
        private bool _isDarkTheme;

        public bool IsDarkTheme
        {
            get { return _isDarkTheme; }
            set
            {
                _isDarkTheme = value;
                ActiveThemeMode = value ? ThemeMode.Dark : ThemeMode.Light;
                SavePrefs();
                ApplyMenuTheme();
            }
        }

        public void SetThemeMode(ThemeMode mode)
        {
            ActiveThemeMode = mode;
            if (mode == ThemeMode.Dark) _isDarkTheme = true;
            else if (mode == ThemeMode.Light) _isDarkTheme = false;
            else _isDarkTheme = TrayTheme.DetectSystemDarkTheme();
            SavePrefs();
            ApplyMenuTheme();
            if (_panel != null && !_panel.IsDisposed) _panel.OnThemeOrBackdropChanged();
        }

        public void SetPinOnTop(bool pin)
        {
            if (PinOnTop == pin) return;
            PinOnTop = pin;
            SavePrefs();
            if (_panel != null && !_panel.IsDisposed) _panel.ApplyPinState();
        }

        public void SetTakeoverLatch(bool enabled)
        {
            TrayUi.TakeoverLatchEnabled = enabled;
            SavePrefs();
        }

        public void SetSelectedClient(string clientKey)
        {
            if (!McpConfigBuilder.IsValidClientKey(clientKey)) return;
            SelectedClient = clientKey;
            string grp = McpConfigBuilder.GetGroupKey(clientKey);
            if (grp == "claude") LastClaudeClient = clientKey;
            else if (grp == "other") LastOtherClient = clientKey;
            SavePrefs();
        }

        public void SetSelectedProfile(string profile)
        {
            SelectedProfile = profile;
            SavePrefs();
        }

        public void SetSelectedMotion(string motion)
        {
            SelectedMotion = motion;
            SavePrefs();
        }

        internal void SavePrefs()
        {
            TrayPrefsData d = new TrayPrefsData();
            d.Theme = ActiveThemeMode;
            d.Client = SelectedClient;
            d.Profile = SelectedProfile;
            d.Motion = SelectedMotion;
            d.PinOnTop = PinOnTop;
            d.TakeoverLatch = TrayUi.TakeoverLatchEnabled;
            TrayPrefs.Save(d);
        }

        public TrayContext(int port, bool allowCapture)
        {
            _port = port;
            _allowCaptureArg = allowCapture;
            SessionAllowCapture = allowCapture;

            TrayPrefsData prefs = TrayPrefs.Load();
            SelectedClient = prefs.Client;
            if (McpConfigBuilder.GetGroupKey(SelectedClient) == "claude") LastClaudeClient = SelectedClient;
            else if (McpConfigBuilder.GetGroupKey(SelectedClient) == "other") LastOtherClient = SelectedClient;
            SelectedProfile = prefs.Profile;
            SelectedMotion = prefs.Motion;
            PinOnTop = prefs.PinOnTop;
            TrayUi.TakeoverLatchEnabled = prefs.TakeoverLatch;

            bool envDark;
            if (TrayTheme.TryGetEnvThemeOverride(out envDark))
            {
                ActiveThemeMode = envDark ? ThemeMode.Dark : ThemeMode.Light;
                _isDarkTheme = envDark;
            }
            else
            {
                ActiveThemeMode = prefs.Theme;
                if (ActiveThemeMode == ThemeMode.Dark) _isDarkTheme = true;
                else if (ActiveThemeMode == ThemeMode.Light) _isDarkTheme = false;
                else _isDarkTheme = TrayTheme.DetectSystemDarkTheme();
            }

            try
            {
                _msgWin = new TrayMessageWindow(this, port);

                _iconPx = Win32.GetSystemMetrics(49 /* SM_CXSMICON */);
                if (_iconPx < 16 || _iconPx > 48) _iconPx = 16;
                _lastTaskbarLight = TrayTheme.DetectTaskbarLightTheme();
                for (int s = 0; s < 4; s++) _stateIcons[s] = TrayIconRenderer.RenderStateIcon(s, _iconPx, _lastTaskbarLight);
                _windowIcon = TrayIconRenderer.RenderStateIcon(TrayUi.STATE_IDLE, 32, false);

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

                _miPin = new ToolStripMenuItem("Pin Panel on Top");
                _miPin.Tag = 5; _miPin.Click += OnMenuActionClick;

                _miCopy = new ToolStripMenuItem("Copy MCP Config");
                for (int i = 0; i < McpConfigBuilder.Clients.Length; i++)
                {
                    ToolStripMenuItem sub = new ToolStripMenuItem(McpConfigBuilder.Clients[i].MenuLabel);
                    sub.Tag = McpConfigBuilder.Clients[i].Key;
                    sub.Click += OnMenuActionClick;
                    _miCopy.DropDownItems.Add(sub);
                }

                ToolStripMenuItem miDiag = new ToolStripMenuItem("Copy Diagnostics");
                miDiag.Tag = 6; miDiag.Click += OnMenuActionClick;

                _miStatus = new ToolStripMenuItem("127.0.0.1:" + _port + " | Ready");
                _miStatus.Enabled = false;

                ToolStripMenuItem miQuit = new ToolStripMenuItem("Stop SkyDesk");
                miQuit.Tag = 4; miQuit.Click += OnMenuActionClick;

                _menu.Items.AddRange(new ToolStripItem[]
                {
                    miOpen,
                    new ToolStripSeparator(),
                    _miPause,
                    _miReadOnly,
                    _miPin,
                    new ToolStripSeparator(),
                    _miCopy,
                    miDiag,
                    new ToolStripSeparator(),
                    _miStatus,
                    miQuit
                });
                _menu.Opening += OnMenuOpening;

                _notifyIcon = new NotifyIcon();
                _notifyIcon.ContextMenuStrip = _menu;
                _notifyIcon.MouseClick += OnTrayMouseClick;

                _idleRevertTimer = new System.Windows.Forms.Timer();
                _idleRevertTimer.Interval = TrayUi.ACTIVE_HOLD_MS;
                _idleRevertTimer.Tick += OnIdleRevertTick;

                _safetyPollTimer = new System.Windows.Forms.Timer();
                _safetyPollTimer.Interval = 50;
                _safetyPollTimer.Tick += OnSafetyPollTick;
            }
            catch
            {
                ShutdownOnUiThread();
                throw;
            }
        }

        private void RebuildStateIcons()
        {
            if (_shutDown) return;
            Icon[] old = new Icon[4];
            for (int s = 0; s < 4; s++)
            {
                old[s] = _stateIcons[s];
                _stateIcons[s] = TrayIconRenderer.RenderStateIcon(s, _iconPx, _lastTaskbarLight);
            }
            int st = TrayUi.GetVisualState();
            _lastVisualState = st;
            if (_notifyIcon != null) _notifyIcon.Icon = _stateIcons[st];
            for (int s = 0; s < 4; s++) SafeDispose(old[s]);
        }

        public void OnSystemThemeChanged()
        {
            if (_shutDown) return;
            bool tbLight = TrayTheme.DetectTaskbarLightTheme();
            if (tbLight != _lastTaskbarLight)
            {
                _lastTaskbarLight = tbLight;
                RebuildStateIcons();
            }
            bool envDark;
            if (ActiveThemeMode == ThemeMode.Auto && !TrayTheme.TryGetEnvThemeOverride(out envDark))
            {
                bool sysDark = TrayTheme.DetectSystemDarkTheme();
                if (sysDark != _isDarkTheme)
                {
                    _isDarkTheme = sysDark;
                    ApplyMenuTheme();
                }
            }
            if (_panel != null && !_panel.IsDisposed) _panel.OnThemeOrBackdropChanged();
        }

        internal string BuildDiagnosticsString()
        {
            uint osBuild = TrayUi.GetEffectiveOsBuild();
            double ram = Win32.GetSelfPrivateRamMb();
            bool locked = Program.IsDesktopLockedSafe();
            string capStatus = SessionAllowCapture
                ? "Visible(session)"
                : (LastWdaUnsupported ? "Unsupported(<2004)" : (LastCaptureExcluded ? "Hidden" : (osBuild >= 19041u ? "Hidden" : "Unsupported(<2004)")));
            return string.Format(CultureInfo.InvariantCulture,
                "SkyDesk v{0} | OS Build {1} | Port {2} | PID {3} | Private RAM {4:0.0} MB | Privilege {5} | Session {6} | Mode {7} | Capture {8}",
                Program.AppVersion, osBuild, _port, Program.SelfPid, ram,
                Win32.SelfRid >= 0x3000 ? "Elevated" : "Standard",
                locked ? "Locked" : "Desktop",
                TrayUi.GetStateLabel(TrayUi.GetVisualState()),
                capStatus);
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
            else if (id == 3) ToggleWatchOnlyFromTray();
            else if (id == 4) RequestQuit();
            else if (id == 5) SetPinOnTop(!PinOnTop);
            else if (id == 6) TrayUi.CopyToClipboardSafe(BuildDiagnosticsString());
        }

        private void OnMenuOpening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            _miPause.Text = Program.IsUiPaused ? (Program.IsUiReadOnly ? "Resume Watch-Only" : "Resume Control") : "Stop Agent";
            _miReadOnly.Checked = !Program.IsUiPaused && Program.IsUiReadOnly;
            _miPin.Checked = PinOnTop;
            _miCopy.Text = SelectedMotion == "off"
                ? ("Copy MCP Config (" + SelectedProfile + ")")
                : ("Copy MCP Config (" + SelectedProfile + " \u00B7 " + SelectedMotion + ")");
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

        internal void TogglePauseFromTray()
        {
            if (Program.IsUiPaused)
                TrayUi.ExecuteCompoundUiMode(false, Program.IsUiReadOnly);
            else
                TrayUi.ExecuteCompoundUiMode(true, false);
            SyncVisualState();
            if (_panel != null && !_panel.IsDisposed) _panel.RefreshImmediate();
        }

        internal void ToggleWatchOnlyFromTray()
        {
            bool wantRo = Program.IsUiPaused || !Program.IsUiReadOnly;
            TrayUi.ExecuteCompoundUiMode(false, wantRo);
            SyncVisualState();
            if (_panel != null && !_panel.IsDisposed) _panel.RefreshImmediate();
        }

        private void ApplyMenuTheme()
        {
            if (_menu == null || _menu.IsDisposed) return;
            TrayTheme t = TrayTheme.ForMode(_isDarkTheme);
            _menu.Renderer = new ThemedMenuRenderer(t);
            _menu.BackColor = TrayTheme.Opaque(t.CardFill);
            _menu.ForeColor = t.TextPrimary;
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
            if (TrayUi.IsSafetyPollNeeded())
            {
                if (!_safetyPollTimer.Enabled) _safetyPollTimer.Start();
            }
            else if (_safetyPollTimer.Enabled)
            {
                _safetyPollTimer.Stop();
            }
        }

        private void OnSafetyPollTick(object sender, EventArgs e)
        {
            if (_shutDown || !TrayUi.IsSafetyPollNeeded())
            {
                if (_safetyPollTimer != null) _safetyPollTimer.Stop();
                return;
            }
            if (TrayUi.CheckLaptopKillSwitch() || TrayUi.CheckMouseTakeoverBetweenActions())
            {
                SyncVisualState();
                if (_panel != null && !_panel.IsDisposed) _panel.RefreshImmediate();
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
                _panel = new ControlPanelForm(this, _port, _allowCaptureArg, _windowIcon);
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
            if (_safetyPollTimer != null) { try { _safetyPollTimer.Stop(); } catch (Exception) { } SafeDispose(_safetyPollTimer); }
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

    internal struct MotionDemoSpec
    {
        public readonly float Arc;
        public readonly float OvershootX;
        public readonly float Tremor;
        public readonly float Speed;
        public readonly string SpeedLabel;

        public MotionDemoSpec(float arc, float overshootX, float tremor, float speed, string speedLabel)
        {
            Arc = arc;
            OvershootX = overshootX;
            Tremor = tremor;
            Speed = speed;
            SpeedLabel = speedLabel;
        }
    }

    internal struct PanelLayout
    {
        public Rectangle Header;
        public Rectangle PinBtn;
        public Rectangle SettingsBtn;
        public Rectangle HelpBtn;
        public Rectangle ThemeBtn;
        public Rectangle CloseBtn;
        public Rectangle TabOverview;
        public Rectangle TabConnect;
        public Rectangle CopyLogBtn;
        public Rectangle ClearLogBtn;
        public Rectangle FeedWell;
        public Rectangle SubToggleTrack;
        public Rectangle PathBox;
        public Rectangle CopyMcpBtn;
        public Rectangle CopyUvBtn;
        public Rectangle CopyDiagBtn;
        public Rectangle HelpCanvas;
        public Rectangle HelpBackBtn;
        public Rectangle SettingsBackBtn;
        public Rectangle SettingsThemeTrack;
        public Rectangle SettingsTakeoverToggle;
        public Rectangle SettingsPinToggle;
        public Rectangle SettingsCaptureToggle;
        public Rectangle QuitBtn;
    }

    internal sealed class ControlPanelForm : Form
    {
        private const int HIT_NONE = 0;
        private const int HIT_HEADER = 1;
        private const int HIT_PIN = 2;
        private const int HIT_SETTINGS = 3;
        private const int HIT_HELP = 4;
        private const int HIT_THEME = 5;
        private const int HIT_CLOSE = 6;
        private const int HIT_TAB_0 = 7;
        private const int HIT_TAB_1 = 8;
        private const int HIT_MODE_BASE = 10;      // 10=Control, 11=Watch only, 12=Stop
        private const int HIT_PROF_BASE = 15;      // 15..17
        private const int HIT_MOTION_BASE = 20;    // 20..23
        private const int HIT_CLIENT_BASE = 30;    // 30..35 (2x3 primary grid)
        private const int HIT_SUB_BASE = 36;       // 36..38 (Claude 2-sub / Other 3-sub)
        private const int HIT_PATH_BOX = 40;
        private const int HIT_COPY_MCP = 41;
        private const int HIT_COPY_UV = 42;
        private const int HIT_COPY_DIAG = 43;
        private const int HIT_COPY_LOG = 44;
        private const int HIT_CLEAR_LOG = 45;
        private const int HIT_HELP_BACK = 46;
        private const int HIT_QUIT = 47;
        private const int HIT_SCROLL_BAR = 48;
        private const int HIT_SET_BACK = 50;
        private const int HIT_SET_THEME_BASE = 51; // 51=Auto, 52=Dark, 53=Light
        private const int HIT_SET_TAKEOVER = 54;
        private const int HIT_SET_PIN = 55;
        private const int HIT_SET_CAPTURE = 56;
        private const int HIT_ROW_BASE = 60;       // 60..65

        private const int FEED_VISIBLE_ROWS = 6;
        private const int SPARK_MAX_POINTS = 24;
        private const int DEMO_PTS = 36;

        private static readonly string FontDisplayFamily;
        private static readonly bool FontDisplayIsSemibold;
        private static readonly string FontSemiFamily;
        private static readonly bool FontSemiIsSemibold;
        private static readonly string FontTextFamily;
        private static readonly string FontMonoFamily;
        private static readonly float[] FontPx = new float[] { 18.0f, 13.0f, 12.0f, 12.0f, 11.5f, 11.5f };
        private static readonly float[] FontMinPx = new float[] { 14f, 11f, 10.5f, 10.5f, 10.5f, 10.5f };
        private static readonly string[] ModeLabels = new string[] { "Control", "Watch only", "Stop" };
        private static readonly string[] ThemeModeLabels = new string[] { "Auto", "Dark", "Light" };
        private static readonly string[] FirstRunSteps = new string[]
        {
            "Open Connect tab",
            "Copy config into Claude, Codex, or Cursor",
            "Ask your AI: \"Take a screenshot\""
        };
        private static readonly MotionDemoSpec[] DemoSpecs = new MotionDemoSpec[]
        {
            new MotionDemoSpec(0f, 0f, 0f, 0.025f, "Instant"),
            new MotionDemoSpec(-10f, 4f, 0.5f, 0.026f, "150 WPM"),
            new MotionDemoSpec(-22f, 14f, 1.2f, 0.017f, "95 WPM"),
            new MotionDemoSpec(-30f, 22f, 2.2f, 0.012f, "62 WPM")
        };
        private static readonly string[] HelpModeDescs = new string[]
        {
            "Agent can see your screen and act",
            "Screenshots & UI reads only, input blocked",
            "Blocks all input & aborts active commands"
        };
        private static readonly string[] HelpKeyCaps = new string[]
        {
            "Ctrl+Alt+Pause/Bksp",
            "Middle-click tray",
            "P, R, T, Ctrl+1/2"
        };
        private static readonly string[] HelpKeyDescs = new string[]
        {
            "Kill-switch (laptop & desktop)",
            "Instant Stop / Resume from tray",
            "Pause, Watch only, Pin, switch tabs"
        };
        private const string DemoSampleText = "Hello SkyDesk";
        private static readonly Color ColWin11CloseHover = Color.FromArgb(255, 196, 43, 28);
        private static readonly Color ColWin11ClosePress = Color.FromArgb(255, 168, 35, 21);
        private static readonly Color ColCursorOutline = Color.FromArgb(255, 15, 23, 42);

        static ControlPanelForm()
        {
            HashSet<string> installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (InstalledFontCollection ifc = new InstalledFontCollection())
                    foreach (FontFamily ff in ifc.Families) installed.Add(ff.Name);
            }
            catch (Exception) { }
            FontDisplayFamily = PickFont(installed, new string[] { "Segoe UI Variable Display Semibold", "Segoe UI Semibold", "Segoe UI Variable Display", "Segoe UI" }, "Segoe UI");
            FontDisplayIsSemibold = (FontDisplayFamily.IndexOf("Semibold", StringComparison.OrdinalIgnoreCase) >= 0);
            FontSemiFamily = PickFont(installed, new string[] { "Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI Variable Text", "Segoe UI" }, "Segoe UI");
            FontSemiIsSemibold = (FontSemiFamily.IndexOf("Semibold", StringComparison.OrdinalIgnoreCase) >= 0);
            FontTextFamily = PickFont(installed, new string[] { "Segoe UI Variable Text", "Segoe UI" }, "Segoe UI");
            FontMonoFamily = PickFont(installed, new string[] { "Cascadia Mono", "Consolas" }, "Consolas");
        }

        private static string PickFont(HashSet<string> installed, string[] candidates, string fallback)
        {
            for (int i = 0; i < candidates.Length; i++) if (installed.Contains(candidates[i])) return candidates[i];
            return fallback;
        }

        private readonly TrayContext _ctx;
        private readonly int _port;
        private readonly bool _allowCapture;
        private readonly uint _osBuild;
        private readonly bool _isWin11;
        private bool _backdropActive = false;
        private bool _captureExcluded = false;
        private bool _wdaUnsupported = false;

        private float _scale = 1.0f;
        private bool _suppressDpiReposition = false;
        internal long LastDeactivateTicks = 0L;

        private readonly Font[] _fonts = new Font[6];
        private readonly StringFormat[] _sfCache = new StringFormat[6];
        private readonly DibSurface _surface = new DibSurface();
        private Bitmap _helpCanvasBg;
        private Region _win10Region;

        private PanelLayout _lay;
        private readonly Rectangle[] _rcModes = new Rectangle[3];
        private readonly Rectangle[] _rcProfs = new Rectangle[3];
        private readonly Rectangle[] _rcMotions = new Rectangle[4];
        private readonly Rectangle[] _rcHelpMotions = new Rectangle[4];
        private readonly Rectangle[] _rcClients = new Rectangle[6];
        private readonly Rectangle[] _rcClaudeSub = new Rectangle[2];
        private readonly Rectangle[] _rcOtherSub = new Rectangle[3];
        private readonly Rectangle[] _rcSetTheme = new Rectangle[3];

        // Pre-allocated demo trajectory buffers (zero per-frame allocations)
        private readonly PointF[] _demoCurve = new PointF[DEMO_PTS];
        private readonly PointF[] _demoArrow = new PointF[4];
        private readonly System.Windows.Forms.Timer _refreshTimer;
        private readonly System.Windows.Forms.Timer _helpAnimTimer;
        private readonly List<ActionLogEntry> _entries = new List<ActionLogEntry>(44);
        private readonly int[] _sparkBuf = new int[SPARK_MAX_POINTS];

        // Feedback expiry timestamps
        private long _fbMcpUntil = 0L;
        private long _fbUvUntil = 0L;
        private long _fbDiagUntil = 0L;
        private long _fbLogUntil = 0L;

        private bool _showHelp = false;
        private bool _showSettings = false;
        private bool _fullRepaint = true;
        private float _demoPhase = 0.55f;
        private long _lastSeenSeq = -1L;
        private long _lastSeenCleared = -1L;
        private long _lastPaintedSeq = -2L;
        private long _lastPaintedCleared = -2L;
        private int _lastPaintedVisualState = -1;
        private string _lastPaintedAgo = "";
        private int _tickCount = 0;
        private int _feedScroll = 0;
        private int _hoverId = HIT_NONE;
        private int _pressedId = HIT_NONE;
        private bool _draggingScroll = false;
        private float _scrollDragOffsetY = 0f;

        private bool _copyMcpOk = true;
        private double _privRamMb = 0.0;
        private bool _isLocked = false;
        private volatile bool _hasUvx = true;
        private bool _uvxCheckStarted = false;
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
            TopMost = ctx.PinOnTop;
            StartPosition = FormStartPosition.Manual;
            KeyPreview = true;
            BackColor = Color.Black;
            Text = "SkyDesk Control Panel";
            if (winIcon != null) Icon = winIcon;

            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.OptimizedDoubleBuffer, false);

            InitStringFormats();

            _refreshTimer = new System.Windows.Forms.Timer();
            _refreshTimer.Interval = 350;
            _refreshTimer.Tick += OnRefreshTick;

            _helpAnimTimer = new System.Windows.Forms.Timer();
            _helpAnimTimer.Interval = 30;
            _helpAnimTimer.Tick += OnHelpAnimTick;
        }

        private void InitStringFormats()
        {
            // 0=Left, 1=Center, 2=Right, 3=Left+EllipsisChar, 4=Center+EllipsisChar, 5=Left+EllipsisPath
            StringAlignment[] aligns = new StringAlignment[]
            {
                StringAlignment.Near, StringAlignment.Center, StringAlignment.Far,
                StringAlignment.Near, StringAlignment.Center, StringAlignment.Near
            };
            StringTrimming[] trims = new StringTrimming[]
            {
                StringTrimming.None, StringTrimming.None, StringTrimming.None,
                StringTrimming.EllipsisCharacter, StringTrimming.EllipsisCharacter, StringTrimming.EllipsisPath
            };
            for (int i = 0; i < _sfCache.Length; i++)
            {
                StringFormat sf = new StringFormat(StringFormatFlags.NoWrap);
                sf.Alignment = aligns[i];
                sf.LineAlignment = StringAlignment.Center;
                sf.Trimming = trims[i];
                sf.HotkeyPrefix = HotkeyPrefix.None;
                _sfCache[i] = sf;
            }
        }

        private void DisposeStringFormats()
        {
            for (int i = 0; i < _sfCache.Length; i++)
            {
                if (_sfCache[i] != null) { _sfCache[i].Dispose(); _sfCache[i] = null; }
            }
        }

        private void DisposeHelpCanvasBg()
        {
            if (_helpCanvasBg != null) { _helpCanvasBg.Dispose(); _helpCanvasBg = null; }
        }

        private void InvalidateFull()
        {
            _fullRepaint = true;
            if (!IsDisposed) Invalidate();
        }

        internal void OnThemeOrBackdropChanged()
        {
            DisposeHelpCanvasBg();
            ApplyDwmAttributes();
            InvalidateFull();
        }

        internal void ApplyPinState()
        {
            if (IsDisposed) return;
            if (TopMost != _ctx.PinOnTop) TopMost = _ctx.PinOnTop;
            InvalidateFull();
        }

        private void ApplySessionCaptureAffinity()
        {
            if (!IsHandleCreated) return;
            bool wantExclude = !_ctx.SessionAllowCapture;
            try
            {
                bool ok = Win32.SetWindowDisplayAffinity(Handle, wantExclude ? TrayUi.WDA_EXCLUDEFROMCAPTURE : 0u);
                if (wantExclude)
                {
                    _captureExcluded = ok;
                    if (!ok) _wdaUnsupported = true;
                }
                else
                {
                    _captureExcluded = false;
                }
            }
            catch (Exception)
            {
                _captureExcluded = false;
                if (wantExclude) _wdaUnsupported = true;
            }
            _ctx.LastCaptureExcluded = _captureExcluded;
            _ctx.LastWdaUnsupported = _wdaUnsupported;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                if (_showHelp) SetHelpVisible(false);
                else if (_showSettings) SetSettingsVisible(false);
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
                _ctx.TogglePauseFromTray();
                return;
            }
            if (!e.Control && !e.Alt && e.KeyCode == Keys.R)
            {
                e.Handled = true;
                _ctx.ToggleWatchOnlyFromTray();
                return;
            }
            if (!e.Control && !e.Alt && e.KeyCode == Keys.T)
            {
                e.Handled = true;
                _ctx.SetPinOnTop(!_ctx.PinOnTop);
                return;
            }
            if (e.KeyCode == Keys.F1)
            {
                e.Handled = true;
                SetHelpVisible(!_showHelp);
            }
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (e.KeyChar == '?')
            {
                e.Handled = true;
                SetHelpVisible(!_showHelp);
            }
        }

        private void SwitchTab(int tab)
        {
            bool changed = (_ctx.ActiveTab != tab) || _showHelp || _showSettings;
            _ctx.ActiveTab = tab;
            if (_showHelp) SetHelpVisible(false);
            if (_showSettings) SetSettingsVisible(false);
            if (changed)
            {
                if (tab == 1) EnsureConnectData();
                InvalidateFull();
            }
        }

        private void SetHelpVisible(bool vis)
        {
            if (_showHelp == vis) return;
            if (vis && _showSettings) _showSettings = false;
            _showHelp = vis;
            _hoverId = HIT_NONE;
            _pressedId = HIT_NONE;
            DisposeHelpCanvasBg();
            if (_showHelp) { _demoPhase = 0.52f; _helpAnimTimer.Start(); }
            else _helpAnimTimer.Stop();
            InvalidateFull();
        }

        private void SetSettingsVisible(bool vis)
        {
            if (_showSettings == vis) return;
            if (vis && _showHelp) SetHelpVisible(false);
            _showSettings = vis;
            _hoverId = HIT_NONE;
            _pressedId = HIT_NONE;
            InvalidateFull();
        }

        private void OnHelpAnimTick(object sender, EventArgs e)
        {
            if (!_showHelp || IsDisposed || WindowState == FormWindowState.Minimized) { _helpAnimTimer.Stop(); return; }
            int mIdx = Math.Max(0, Array.IndexOf(McpConfigBuilder.Motions, _ctx.SelectedMotion));
            _demoPhase += DemoSpecs[mIdx].Speed;
            if (_demoPhase >= 1.0f) _demoPhase -= 1.0f;
            if (_helpCanvasBg != null && !_fullRepaint)
                Invalidate(_lay.HelpCanvas);
            else
                InvalidateFull();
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

            // Separate try/catch blocks so Win 8.1 / Win10 <= 1511 cleanly falls back to GetDpiForMonitor
            try
            {
                uint d = Win32.GetDpiForWindow(hwnd);
                if (d >= 72u && d <= 480u) return d;
            }
            catch (Exception) { }
            try
            {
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
                    if (TrayTheme.IsTransparencyEnabled())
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
                else _backdropActive = false;
            }
            catch (Exception) { _backdropActive = false; }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Interlocked.Exchange(ref TrayUi._panelHwndRaw, Handle.ToInt64());
            TopMost = _ctx.PinOnTop;
            ApplyDwmAttributes();

            if (!_allowCapture)
            {
                if (!_ctx.SessionAllowCapture)
                {
                    try
                    {
                        _captureExcluded = Win32.SetWindowDisplayAffinity(Handle, TrayUi.WDA_EXCLUDEFROMCAPTURE);
                        if (!_captureExcluded) _wdaUnsupported = true;
                    }
                    catch (Exception)
                    {
                        _captureExcluded = false;
                        _wdaUnsupported = true;
                    }
                }
            }
            _ctx.LastCaptureExcluded = _captureExcluded;
            _ctx.LastWdaUnsupported = _wdaUnsupported;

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
            DisposeHelpCanvasBg();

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

                _lay.Header = R(0, 0, 440, 62);
                _lay.PinBtn = R(278, 18, 26, 26);
                _lay.SettingsBtn = R(308, 18, 26, 26);
                _lay.HelpBtn = R(338, 18, 26, 26);
                _lay.ThemeBtn = R(368, 18, 26, 26);
                _lay.CloseBtn = R(398, 18, 26, 26);
                _lay.TabOverview = R(20, 73, 200, 26);
                _lay.TabConnect = R(220, 73, 200, 26);
                _lay.CopyLogBtn = R(300, 319, 52, 24);
                _lay.ClearLogBtn = R(358, 319, 50, 24);
                _lay.FeedWell = R(24, 350, 392, 182);
                _lay.SubToggleTrack = R(132, 213, 276, 24);
                _lay.PathBox = R(32, 367, 252, 34);
                _lay.CopyMcpBtn = R(292, 367, 116, 34);
                _lay.CopyUvBtn = R(212, 407, 196, 26);
                _lay.CopyDiagBtn = R(290, 468, 118, 26);
                _lay.HelpCanvas = R(32, 184, 376, 68);
                _lay.HelpBackBtn = R(356, 316, 52, 24);
                _lay.SettingsBackBtn = R(356, 122, 52, 24);
                _lay.SettingsThemeTrack = R(210, 166, 198, 28);
                _lay.SettingsTakeoverToggle = R(364, 224, 44, 24);
                _lay.SettingsPinToggle = R(364, 282, 44, 24);
                _lay.SettingsCaptureToggle = R(364, 340, 44, 24);
                _lay.QuitBtn = R(324, 553, 100, 26);

                for (int i = 0; i < 3; i++)
                {
                    _rcModes[i] = R(20 + i * 133, 116, 133, 36);
                    _rcProfs[i] = R(132 + i * 92, 245, 92, 26);
                    _rcOtherSub[i] = R(132 + i * 92, 213, 92, 24);
                    _rcSetTheme[i] = R(210 + i * 66, 166, 66, 28);
                }
                for (int i = 0; i < 2; i++)
                {
                    _rcClaudeSub[i] = R(132 + i * 138, 213, 138, 24);
                }
                for (int i = 0; i < 4; i++)
                {
                    _rcMotions[i] = R(132 + i * 69, 295, 69, 26);
                    _rcHelpMotions[i] = R(32 + i * 94, 148, 94, 28);
                }
                for (int i = 0; i < 6; i++)
                {
                    _rcClients[i] = R(32 + (i % 3) * 128, 141 + (i / 3) * 36, 120, 30);
                }
            }
            finally
            {
                ResumeLayout(true);
                for (int i = 0; i < oldFonts.Length; i++)
                    if (oldFonts[i] != null && !object.ReferenceEquals(oldFonts[i], _fonts[i])) oldFonts[i].Dispose();
            }
            InvalidateFull();
        }

        private bool GetFeedScrollMetrics(out float trackTop, out float trackH, out float thumbTop, out float thumbH, out Rectangle hitRect)
        {
            Rectangle well = _lay.FeedWell;
            float s = _scale;
            if (_entries.Count <= FEED_VISIBLE_ROWS)
            {
                trackTop = trackH = thumbTop = thumbH = 0f;
                hitRect = Rectangle.Empty;
                return false;
            }
            trackTop = well.Y + 7f * s;
            trackH = Math.Max(20f * s, well.Height - 14f * s);
            thumbH = Math.Max(20f * s, trackH * ((float)FEED_VISIBLE_ROWS / _entries.Count));
            int maxScroll = Math.Max(1, _entries.Count - FEED_VISIBLE_ROWS);
            float ratio = (float)_feedScroll / maxScroll;
            thumbTop = trackTop + ratio * (trackH - thumbH);
            int hitW = Math.Max(12, S(14));
            hitRect = new Rectangle(well.Right - hitW, well.Y + S(4), hitW, well.Height - S(8));
            return true;
        }

        private static int HitArr(Rectangle[] arr, Point pt, int baseId)
        {
            for (int i = 0; i < arr.Length; i++) if (arr[i].Contains(pt)) return baseId + i;
            return HIT_NONE;
        }

        private int HitTest(Point pt)
        {
            if (_lay.CloseBtn.Contains(pt)) return HIT_CLOSE;
            if (_lay.ThemeBtn.Contains(pt)) return HIT_THEME;
            if (_lay.HelpBtn.Contains(pt)) return HIT_HELP;
            if (_lay.SettingsBtn.Contains(pt)) return HIT_SETTINGS;
            if (_lay.PinBtn.Contains(pt)) return HIT_PIN;
            if (_lay.Header.Contains(pt)) return HIT_HEADER;
            if (_lay.TabOverview.Contains(pt)) return HIT_TAB_0;
            if (_lay.TabConnect.Contains(pt)) return HIT_TAB_1;
            if (_lay.QuitBtn.Contains(pt)) return HIT_QUIT;

            if (_showHelp)
            {
                int hm = HitArr(_rcHelpMotions, pt, HIT_MOTION_BASE);
                if (hm != HIT_NONE) return hm;
                return _lay.HelpBackBtn.Contains(pt) ? HIT_HELP_BACK : HIT_NONE;
            }

            if (_showSettings)
            {
                if (_lay.SettingsBackBtn.Contains(pt)) return HIT_SET_BACK;
                int tm = HitArr(_rcSetTheme, pt, HIT_SET_THEME_BASE);
                if (tm != HIT_NONE) return tm;
                if (_lay.SettingsTakeoverToggle.Contains(pt)) return HIT_SET_TAKEOVER;
                if (_lay.SettingsPinToggle.Contains(pt)) return HIT_SET_PIN;
                if (!_wdaUnsupported && _lay.SettingsCaptureToggle.Contains(pt)) return HIT_SET_CAPTURE;
                return HIT_NONE;
            }

            if (_ctx.ActiveTab == 0)
            {
                int mm = HitArr(_rcModes, pt, HIT_MODE_BASE);
                if (mm != HIT_NONE) return mm;
                if (_entries.Count > 0)
                {
                    if (_lay.CopyLogBtn.Contains(pt)) return HIT_COPY_LOG;
                    if (_lay.ClearLogBtn.Contains(pt)) return HIT_CLEAR_LOG;
                    float trT, trH, thT, thH;
                    Rectangle scrollHit;
                    if (GetFeedScrollMetrics(out trT, out trH, out thT, out thH, out scrollHit) && scrollHit.Contains(pt))
                        return HIT_SCROLL_BAR;
                    if (_lay.FeedWell.Contains(pt))
                    {
                        int row = (int)Math.Floor((pt.Y - (_lay.FeedWell.Y + 7f * _scale)) / (28f * _scale));
                        if (row >= 0 && row < FEED_VISIBLE_ROWS && (_feedScroll + row) < _entries.Count)
                            return HIT_ROW_BASE + row;
                    }
                }
            }
            else
            {
                int h = HitArr(_rcClients, pt, HIT_CLIENT_BASE);
                if (h != HIT_NONE) return h;
                string grp = McpConfigBuilder.GetGroupKey(_ctx.SelectedClient);
                if (grp == "claude")
                {
                    h = HitArr(_rcClaudeSub, pt, HIT_SUB_BASE);
                    if (h != HIT_NONE) return h;
                }
                else if (grp == "other")
                {
                    h = HitArr(_rcOtherSub, pt, HIT_SUB_BASE);
                    if (h != HIT_NONE) return h;
                }
                h = HitArr(_rcProfs, pt, HIT_PROF_BASE);
                if (h != HIT_NONE) return h;
                h = HitArr(_rcMotions, pt, HIT_MOTION_BASE);
                if (h != HIT_NONE) return h;
                if (_lay.PathBox.Contains(pt)) return HIT_PATH_BOX;
                if (_lay.CopyMcpBtn.Contains(pt)) return HIT_COPY_MCP;
                if (!_hasUvx && _fbMcpUntil <= DateTime.UtcNow.Ticks && _lay.CopyUvBtn.Contains(pt)) return HIT_COPY_UV;
                if (_lay.CopyDiagBtn.Contains(pt)) return HIT_COPY_DIAG;
            }
            return HIT_NONE;
        }

        private void UpdateScrollFromMouseY(int mouseY)
        {
            float trT, trH, thT, thH;
            Rectangle scrollHit;
            if (!GetFeedScrollMetrics(out trT, out trH, out thT, out thH, out scrollHit)) return;
            float usable = Math.Max(1f, trH - thH);
            float ratio = (mouseY - _scrollDragOffsetY - trT) / usable;
            if (ratio < 0f) ratio = 0f;
            if (ratio > 1f) ratio = 1f;
            int maxScroll = Math.Max(0, _entries.Count - FEED_VISIBLE_ROWS);
            int next = (int)Math.Round(ratio * maxScroll);
            if (next != _feedScroll)
            {
                _feedScroll = next;
                InvalidateFull();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_draggingScroll)
            {
                UpdateScrollFromMouseY(e.Y);
                return;
            }
            int hit = HitTest(e.Location);
            if (hit != _hoverId)
            {
                _hoverId = hit;
                Cursor = (hit > HIT_HEADER && hit < HIT_ROW_BASE) ? Cursors.Hand : Cursors.Default;
                InvalidateFull();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_draggingScroll) return;
            if (_hoverId != HIT_NONE || _pressedId != HIT_NONE)
            {
                _hoverId = HIT_NONE;
                _pressedId = HIT_NONE;
                Cursor = Cursors.Default;
                InvalidateFull();
            }
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (_draggingScroll)
            {
                _draggingScroll = false;
                InvalidateFull();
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
            if (hit == HIT_SCROLL_BAR)
            {
                float trT, trH, thT, thH;
                Rectangle scrollHit;
                if (GetFeedScrollMetrics(out trT, out trH, out thT, out thH, out scrollHit))
                {
                    _draggingScroll = true;
                    if (e.Y >= thT && e.Y <= thT + thH)
                        _scrollDragOffsetY = e.Y - thT;
                    else
                    {
                        _scrollDragOffsetY = thH * 0.5f;
                        UpdateScrollFromMouseY(e.Y);
                    }
                    Capture = true;
                    InvalidateFull();
                }
                return;
            }
            if (hit != HIT_NONE && hit < HIT_ROW_BASE)
            {
                _pressedId = hit;
                InvalidateFull();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            if (_draggingScroll)
            {
                _draggingScroll = false;
                Capture = false;
                if (!IsDisposed) InvalidateFull();
                return;
            }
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
            if (_showHelp || _showSettings || _ctx.ActiveTab != 0) return;
            int maxScroll = Math.Max(0, _entries.Count - FEED_VISIBLE_ROWS);
            if (maxScroll <= 0) return;
            int step = e.Delta > 0 ? -1 : 1;
            int next = Math.Max(0, Math.Min(maxScroll, _feedScroll + step));
            if (next != _feedScroll)
            {
                _feedScroll = next;
                InvalidateFull();
            }
        }

        private void ExecuteHitAction(int hit)
        {
            _fullRepaint = true;
            if (hit == HIT_CLOSE) { Close(); return; }
            if (hit == HIT_PIN) { _ctx.SetPinOnTop(!_ctx.PinOnTop); return; }
            if (hit == HIT_SETTINGS || hit == HIT_SET_BACK) { SetSettingsVisible(hit == HIT_SETTINGS ? !_showSettings : false); return; }
            if (hit == HIT_HELP || hit == HIT_HELP_BACK) { SetHelpVisible(hit == HIT_HELP ? !_showHelp : false); return; }
            if (hit == HIT_THEME) { _ctx.IsDarkTheme = !_ctx.IsDarkTheme; OnThemeOrBackdropChanged(); return; }
            if (hit == HIT_TAB_0 || hit == HIT_TAB_1) { SwitchTab(hit == HIT_TAB_0 ? 0 : 1); return; }

            if (hit >= HIT_SET_THEME_BASE && hit < HIT_SET_THEME_BASE + 3)
            {
                _ctx.SetThemeMode((ThemeMode)(hit - HIT_SET_THEME_BASE));
                return;
            }
            if (hit == HIT_SET_TAKEOVER)
            {
                _ctx.SetTakeoverLatch(!TrayUi.TakeoverLatchEnabled);
                return;
            }
            if (hit == HIT_SET_PIN)
            {
                _ctx.SetPinOnTop(!_ctx.PinOnTop);
                return;
            }
            if (hit == HIT_SET_CAPTURE && !_wdaUnsupported)
            {
                _ctx.SessionAllowCapture = !_ctx.SessionAllowCapture;
                ApplySessionCaptureAffinity();
                return;
            }

            if (hit >= HIT_MODE_BASE && hit < HIT_MODE_BASE + 3)
            {
                int m = hit - HIT_MODE_BASE;
                TrayUi.ExecuteCompoundUiMode(m == 2, m == 1);
                _ctx.SyncVisualState();
                RefreshImmediate();
                return;
            }
            if (hit >= HIT_PROF_BASE && hit < HIT_PROF_BASE + 3)
            {
                _ctx.SetSelectedProfile(McpConfigBuilder.Profiles[hit - HIT_PROF_BASE]);
                _fbMcpUntil = 0L;
                return;
            }
            if (hit >= HIT_MOTION_BASE && hit < HIT_MOTION_BASE + 4)
            {
                _ctx.SetSelectedMotion(McpConfigBuilder.Motions[hit - HIT_MOTION_BASE]);
                _fbMcpUntil = 0L;
                _demoPhase = 0f;
                return;
            }
            if (hit >= HIT_CLIENT_BASE && hit < HIT_CLIENT_BASE + 6)
            {
                string grpKey = McpConfigBuilder.PrimaryGroups[hit - HIT_CLIENT_BASE].Key;
                if (grpKey == "claude") _ctx.SetSelectedClient(_ctx.LastClaudeClient);
                else if (grpKey == "other") _ctx.SetSelectedClient(_ctx.LastOtherClient);
                else _ctx.SetSelectedClient(grpKey);
                _fbMcpUntil = 0L;
                return;
            }
            if (hit >= HIT_SUB_BASE && hit < HIT_SUB_BASE + 3)
            {
                int subIdx = hit - HIT_SUB_BASE;
                string grp = McpConfigBuilder.GetGroupKey(_ctx.SelectedClient);
                if (grp == "claude" && subIdx < McpConfigBuilder.ClaudeSubKeys.Length)
                    _ctx.SetSelectedClient(McpConfigBuilder.ClaudeSubKeys[subIdx]);
                else if (grp == "other" && subIdx < McpConfigBuilder.OtherSubKeys.Length)
                    _ctx.SetSelectedClient(McpConfigBuilder.OtherSubKeys[subIdx]);
                _fbMcpUntil = 0L;
                return;
            }
            if (hit == HIT_PATH_BOX && McpConfigBuilder.HasFolderPath(_ctx.SelectedClient))
            {
                if (!TrayUi.OpenConfigFolderSafe(_ctx.SelectedClient))
                    TrayUi.CopyToClipboardSafe(McpConfigBuilder.GetClientPathHint(_ctx.SelectedClient));
                return;
            }
            if (hit == HIT_COPY_MCP || hit == HIT_PATH_BOX)
            {
                _copyMcpOk = TrayUi.CopyToClipboardSafe(McpConfigBuilder.BuildSnippet(_ctx.SelectedClient, _ctx.SelectedProfile, _ctx.SelectedMotion, _port));
                _fbMcpUntil = DateTime.UtcNow.Ticks + 2400L * TimeSpan.TicksPerMillisecond;
                return;
            }
            if (hit == HIT_COPY_UV)
            {
                if (TrayUi.CopyToClipboardSafe(McpConfigBuilder.WingetUvInstallCmd))
                    _fbUvUntil = DateTime.UtcNow.Ticks + 2200L * TimeSpan.TicksPerMillisecond;
                return;
            }
            if (hit == HIT_COPY_DIAG)
            {
                RefreshSlowMetrics();
                if (TrayUi.CopyToClipboardSafe(_ctx.BuildDiagnosticsString()))
                    _fbDiagUntil = DateTime.UtcNow.Ticks + 1800L * TimeSpan.TicksPerMillisecond;
                return;
            }
            if (hit == HIT_COPY_LOG)
            {
                string txt = ActionLogRing.FormatEntries(_entries);
                if (!string.IsNullOrEmpty(txt) && TrayUi.CopyToClipboardSafe(txt))
                    _fbLogUntil = DateTime.UtcNow.Ticks + 1800L * TimeSpan.TicksPerMillisecond;
                return;
            }
            if (hit == HIT_CLEAR_LOG) { ActionLogRing.Clear(); _feedScroll = 0; RefreshFeed(true); return; }
            if (hit == HIT_QUIT) _ctx.RequestQuit();
        }

        private void EnsureConnectData()
        {
            if (!_uvxCheckStarted)
            {
                _uvxCheckStarted = true;
                ThreadPool.QueueUserWorkItem(CheckUvxAsync);
            }
            RefreshSlowMetrics();
        }

        private void CheckUvxAsync(object state)
        {
            bool found = TrayUi.IsUvxAvailable();
            bool changed = (_hasUvx != found);
            _hasUvx = found;
            if (changed && !IsDisposed && IsHandleCreated)
            {
                try { BeginInvoke(new MethodInvoker(InvalidateFull)); }
                catch (Exception) { }
            }
        }

        public void RefreshImmediate()
        {
            RefreshSlowMetrics();
            RefreshFeed(false);
            InvalidateFull();
        }

        private void OnRefreshTick(object sender, EventArgs e)
        {
            if (WindowState == FormWindowState.Minimized) return;
            _tickCount++;
            bool dirty = false;

            if (RefreshFeed(false)) dirty = true;

            int curState = TrayUi.GetVisualState();
            if (curState != _lastPaintedVisualState) dirty = true;

            long curSeq = ActionLogRing.WriteSeq;
            long curCleared = ActionLogRing.ClearedSeq;
            if (curSeq != _lastPaintedSeq || curCleared != _lastPaintedCleared) dirty = true;

            long now = DateTime.UtcNow.Ticks;
            if (!_showHelp && !_showSettings)
            {
                long lastAgent = ActionLogRing.LastAgentTicks;
                string curAgo = lastAgent > 0L ? FormatAgo(lastAgent, now) : "";
                if (curAgo != _lastPaintedAgo) dirty = true;
            }

            if ((_tickCount % 3) == 0 && _ctx.ActiveTab == 1 && !_showHelp && !_showSettings)
            {
                double prevRam = _privRamMb;
                bool prevLock = _isLocked;
                RefreshSlowMetrics();
                if (Math.Abs(prevRam - _privRamMb) >= 0.05 || prevLock != _isLocked) dirty = true;
            }

            if (_fbMcpUntil > 0L && now >= _fbMcpUntil) { _fbMcpUntil = 0L; dirty = true; }
            if (_fbUvUntil > 0L && now >= _fbUvUntil) { _fbUvUntil = 0L; dirty = true; }
            if (_fbDiagUntil > 0L && now >= _fbDiagUntil) { _fbDiagUntil = 0L; dirty = true; }
            if (_fbLogUntil > 0L && now >= _fbLogUntil) { _fbLogUntil = 0L; dirty = true; }

            if (dirty || TrayUi.InFlightOps > 0) InvalidateFull();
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
            if (_hoverId >= HIT_PROF_BASE && _hoverId < HIT_PROF_BASE + 3)
                return McpConfigBuilder.ProfileDescs[_hoverId - HIT_PROF_BASE];
            if (_hoverId >= HIT_MOTION_BASE && _hoverId < HIT_MOTION_BASE + 4)
                return McpConfigBuilder.MotionDescs[_hoverId - HIT_MOTION_BASE];
            if (_hoverId >= HIT_CLIENT_BASE && _hoverId < HIT_CLIENT_BASE + 6)
                return "Config for " + McpConfigBuilder.PrimaryGroups[_hoverId - HIT_CLIENT_BASE].Label;
            if (_hoverId >= HIT_SUB_BASE && _hoverId < HIT_SUB_BASE + 3)
            {
                string grp = McpConfigBuilder.GetGroupKey(_ctx.SelectedClient);
                int idx = _hoverId - HIT_SUB_BASE;
                if (grp == "claude" && idx < McpConfigBuilder.ClaudeSubLabels.Length)
                    return idx == 0 ? "Claude Code CLI (--scope user)" : "Claude Desktop app & Cowork";
                if (grp == "other" && idx < McpConfigBuilder.OtherSubLabels.Length)
                    return idx == 0 ? "VS Code / Copilot (.copilot/mcp-config.json)" : (idx == 1 ? "Devin Desktop (ex-Windsurf)" : "Generic mcpServers JSON (Cline, Roo, etc.)");
            }
            if (_hoverId == HIT_PIN) return _ctx.PinOnTop ? "Unpin panel from top (T)" : "Pin panel on top (invisible to agent, T)";
            if (_hoverId == HIT_SETTINGS) return _showSettings ? "Return to panel (Esc)" : "Preferences & safety settings";
            if (_hoverId == HIT_HELP) return _showHelp ? "Return to panel (Esc)" : "Modes & motion preview (?)";
            if (_hoverId == HIT_THEME) return "Switch Dark / Light theme";
            if (_hoverId == HIT_CLOSE) return "Hide panel (runs in tray)";
            if (_hoverId == HIT_TAB_0) return "Overview & history (Ctrl+1)";
            if (_hoverId == HIT_TAB_1) return "MCP config & status (Ctrl+2)";
            if (_hoverId == HIT_PATH_BOX) return McpConfigBuilder.HasFolderPath(_ctx.SelectedClient) ? "Open config folder" : "Copy config snippet";
            if (_hoverId == HIT_COPY_MCP) return "Copy MCP config";
            if (_hoverId == HIT_COPY_UV) return "Copy winget install";
            if (_hoverId == HIT_COPY_DIAG) return "Copy diagnostics";
            if (_hoverId == HIT_COPY_LOG) return "Copy history";
            if (_hoverId == HIT_CLEAR_LOG) return "Reset counters & history";
            if (_hoverId == HIT_HELP_BACK || _hoverId == HIT_SET_BACK) return "Return to panel (Esc)";
            if (_hoverId == HIT_QUIT) return "Stop SkyDesk completely";
            if (_hoverId == HIT_SCROLL_BAR) return "Drag to scroll Run History";
            if (_hoverId == HIT_SET_TAKEOVER) return "Latch Stop when mouse moves >40px during runs";
            if (_hoverId == HIT_SET_PIN) return "Keep Control Panel above other windows";
            if (_hoverId == HIT_SET_CAPTURE) return "Session-only toggle for screen recording";
            return "Kill-switch: Ctrl+Alt+Pause or Backspace";
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // Handled atomically in OnPaint via 32bpp premultiplied DibSurface BitBlt
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w <= 0 || h <= 0 || _fonts[(int)FontRole.Title] == null) return;

            try
            {
                TrayTheme t = TrayTheme.ForMode(_ctx.IsDarkTheme);
                bool surfaceReady = (_surface.Width == w && _surface.Height == h && _surface.Bits != IntPtr.Zero);
                Rectangle canvas = _lay.HelpCanvas;
                bool partialHelp = _showHelp && !_fullRepaint && surfaceReady && _helpCanvasBg != null &&
                                   canvas.Width > 0 && canvas.Height > 0 &&
                                   canvas.Contains(e.ClipRectangle);

                if (partialHelp)
                {
                    using (Bitmap bmp = new Bitmap(w, h, _surface.Stride, PixelFormat.Format32bppPArgb, _surface.Bits))
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.SetClip(canvas);
                        g.CompositingMode = CompositingMode.SourceCopy;
                        g.DrawImageUnscaled(_helpCanvasBg, canvas.X, canvas.Y);
                        g.CompositingMode = CompositingMode.SourceOver;
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.CompositingQuality = CompositingQuality.HighQuality;
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        _g = g; _t = t; _glass = _isWin11 && _backdropActive; _now = DateTime.UtcNow.Ticks;
                        try
                        {
                            int mIdx = Math.Max(0, Array.IndexOf(McpConfigBuilder.Motions, _ctx.SelectedMotion));
                            DrawMotionPreviewCanvas(canvas, mIdx);
                        }
                        finally { _g = null; _t = null; }
                    }

                    IntPtr hdcP = e.Graphics.GetHdc();
                    try
                    {
                        Win32.BitBlt(hdcP, canvas.X, canvas.Y, canvas.Width, canvas.Height, _surface.Hdc, canvas.X, canvas.Y, 0x00CC0020u /* SRCCOPY */);
                    }
                    finally
                    {
                        e.Graphics.ReleaseHdc(hdcP);
                    }
                    return;
                }

                _fullRepaint = false;
                _surface.Ensure(w, h);
                using (Bitmap bmp = new Bitmap(w, h, _surface.Stride, PixelFormat.Format32bppPArgb, _surface.Bits))
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(_isWin11 ? Color.FromArgb(0, 0, 0, 0) : TrayTheme.Opaque(t.BaseGlass));
                    PaintScene(g, bmp, w, h, t);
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

        private void Txt(string text, FontRole role, Color col, RectangleF rc, int sfIdx)
        {
            Font font = _fonts[(int)role];
            if (string.IsNullOrEmpty(text) || font == null) return;
            using (SolidBrush br = new SolidBrush(col))
                _g.DrawString(text, font, br, rc, _sfCache[sfIdx]);
        }

        private void TxtR(string text, FontRole role, Color col, int x, int y, int w, int h, int sfIdx) { Txt(text, role, col, R(x, y, w, h), sfIdx); }
        private void TxtF(string text, FontRole role, Color col, float x, float y, float w, float h, int sfIdx) { Txt(text, role, col, new RectangleF(x, y, w, h), sfIdx); }

        private void Btn(Rectangle rc, string text, FontRole role, Color fill, Color bd, Color fg, bool prs)
        {
            Box(rc, 8f, fill, bd);
            Txt(text, role, fg, prs ? new RectangleF(rc.X, rc.Y + _scale, rc.Width, rc.Height) : (RectangleF)rc, 1);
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

        private float MeasureW(string txt, FontRole role)
        {
            Font font = _fonts[(int)role];
            if (string.IsNullOrEmpty(txt) || font == null) return 0f;
            using (StringFormat mf = new StringFormat(StringFormat.GenericTypographic))
                return _g.MeasureString(txt, font, int.MaxValue, mf).Width;
        }

        private void PaintScene(Graphics g, Bitmap surfaceBmp, int w, int h, TrayTheme t)
        {
            _g = g; _t = t; _glass = _isWin11 && _backdropActive; _now = DateTime.UtcNow.Ticks;
            _lastPaintedSeq = ActionLogRing.WriteSeq;
            _lastPaintedCleared = ActionLogRing.ClearedSeq;
            _lastPaintedVisualState = TrayUi.GetVisualState();
            long lastAg = ActionLogRing.LastAgentTicks;
            _lastPaintedAgo = lastAg > 0L ? FormatAgo(lastAg, _now) : "";

            try
            {
                if (_isWin11)
                {
                    using (SolidBrush baseBr = new SolidBrush(TrayTheme.Surf(t.BaseGlass, _glass))) g.FillRectangle(baseBr, 0, 0, w, h);
                    Box(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 8f, Color.Transparent, t.OuterBorder);
                }
                else
                {
                    FillRoundRect(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 12f * _scale, TrayTheme.Opaque(t.BaseGlass), t.OuterBorderOpaque, 1.2f);
                }

                TrayIconRenderer.DrawBrandLogo(g, R(16, 14, 34, 34), t.IsDark);
                TxtR("SkyDesk", FontRole.Title, t.TextPrimary, 58, 12, 92, 22, 0);
                TxtR("v" + Program.AppVersion, FontRole.Small, t.TextMuted, 59, 35, 84, 16, 0);

                DrawStatusPill();
                DrawPinButton();
                DrawSettingsButton();
                bool hHov = (_hoverId == HIT_HELP), hPrs = (_pressedId == HIT_HELP);
                Btn(_lay.HelpBtn, "?", FontRole.Bold, _showHelp ? t.ChipSelFill : ((hHov || hPrs) ? (hPrs ? t.TilePressed : t.IconBtnHover) : Color.Transparent), _showHelp ? t.Accent : Color.Transparent, _showHelp ? t.Accent : (hHov ? t.TextPrimary : t.TextMuted), hPrs);
                DrawThemeToggleButton();
                DrawCloseButton();
                DrawLine(t.Divider, 1f, 1f, S(62), w - 1f, S(62));

                DrawTabSwitcher();

                if (_showHelp) DrawHelpOverlay(surfaceBmp);
                else if (_showSettings) DrawSettingsOverlay();
                else if (_ctx.ActiveTab == 0) { DrawModeSwitcher(); DrawSummaryAndSparklineCard(); DrawRunHistoryCard(); }
                else { DrawGuidedConnectCard(); DrawCompactBridgeCard(); }

                DrawLine(t.Divider, 1f, S(16), S(546), w - S(16), S(546));
                TxtR(GetDynamicHintText(), FontRole.Small, _hoverId > HIT_HEADER ? t.TextSecondary : t.TextMuted, 16, 552, 302, 28, 3);

                bool quitHov = (_hoverId == HIT_QUIT), quitPrs = (_pressedId == HIT_QUIT);
                Btn(_lay.QuitBtn, "Stop SkyDesk", FontRole.Small, (quitHov || quitPrs) ? t.CoralBg : t.TileFill, quitHov ? t.CoralBorder : Color.Transparent, quitHov ? t.Coral : t.TextSecondary, quitPrs);
            }
            finally { _g = null; _t = null; }
        }

        private void DrawStatusPill()
        {
            TrayTheme t = _t; float s = _scale;
            int st = TrayUi.GetVisualState();
            string label = TrayUi.GetStateLabel(st);
            Rectangle badge = R(154, 18, 108, 26);
            Color dotCol, fg, bg, bd;
            if (st == TrayUi.STATE_PAUSED) { dotCol = fg = t.Coral; bg = t.CoralBg; bd = t.CoralBorder; }
            else if (st == TrayUi.STATE_READONLY) { dotCol = fg = t.Amber; bg = t.AmberBg; bd = t.AmberBorder; }
            else if (st == TrayUi.STATE_ACTIVE) { dotCol = fg = t.Emerald; bg = t.EmeraldBg; bd = t.EmeraldBorder; }
            else { dotCol = t.Accent; fg = t.TextSecondary; bg = TrayTheme.Alpha(t.Accent, t.IsDark ? 24 : 20); bd = Color.Transparent; }

            FillRoundRect(badge, badge.Height * 0.5f, bg, bd, bd.A > 0 ? 1f : 0f);
            float dotR = 3.0f * s, gap = 6.0f * s, txtW = MeasureW(label, FontRole.Bold);
            float startX = badge.X + Math.Max(8f * s, (badge.Width - (dotR * 2f + gap + txtW)) * 0.5f), cy = badge.Y + badge.Height * 0.5f;
            if (st == TrayUi.STATE_ACTIVE) FillDot(TrayTheme.Alpha(t.Emerald, 95), startX + dotR, cy, dotR + 2.2f * s);
            FillDot(dotCol, startX + dotR, cy, dotR);
            TxtF(label, FontRole.Bold, fg, startX + dotR * 2f + gap - s, badge.Y, badge.Right - (startX + dotR * 2f + gap), badge.Height, 0);
        }

        private void DrawPinButton()
        {
            TrayTheme t = _t; float s = _scale; Rectangle rc = _lay.PinBtn;
            bool pinned = _ctx.PinOnTop, hov = (_hoverId == HIT_PIN), prs = (_pressedId == HIT_PIN);
            Color bg = pinned ? t.ChipSelFill : ((hov || prs) ? (prs ? t.TilePressed : t.IconBtnHover) : Color.Transparent);
            Color bd = pinned ? t.Accent : Color.Transparent;
            if (bg.A > 0 || bd.A > 0) Box(rc, 8f, bg, bd);
            Color fg = pinned ? t.Accent : (hov ? t.TextPrimary : t.TextMuted);
            float cx = rc.X + rc.Width * 0.5f, cy = rc.Y + rc.Height * 0.5f + (prs ? s : 0f);
            using (Pen p = new Pen(fg, Math.Max(1.25f, 1.4f * s)))
            {
                p.StartCap = p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                if (pinned)
                {
                    // Upright locked pushpin
                    _g.DrawLine(p, cx - 3.6f * s, cy - 4.4f * s, cx + 3.6f * s, cy - 4.4f * s);
                    _g.DrawLine(p, cx - 2.4f * s, cy - 4.4f * s, cx - 3.0f * s, cy + 0.6f * s);
                    _g.DrawLine(p, cx + 2.4f * s, cy - 4.4f * s, cx + 3.0f * s, cy + 0.6f * s);
                    _g.DrawLine(p, cx - 4.4f * s, cy + 0.8f * s, cx + 4.4f * s, cy + 0.8f * s);
                    _g.DrawLine(p, cx, cy + 0.8f * s, cx, cy + 5.4f * s);
                }
                else
                {
                    // Angled unpinned pushpin
                    _g.DrawLine(p, cx - 0.5f * s, cy - 5.2f * s, cx + 5.0f * s, cy + 0.3f * s);
                    _g.DrawLine(p, cx + 0.5f * s, cy - 4.2f * s, cx - 2.6f * s, cy - 1.0f * s);
                    _g.DrawLine(p, cx + 4.0f * s, cy - 0.7f * s, cx + 0.8f * s, cy + 2.4f * s);
                    _g.DrawLine(p, cx - 3.8f * s, cy - 2.0f * s, cx + 1.8f * s, cy + 3.6f * s);
                    _g.DrawLine(p, cx - 1.0f * s, cy + 0.8f * s, cx - 4.8f * s, cy + 4.6f * s);
                }
            }
        }

        private void DrawSettingsButton()
        {
            TrayTheme t = _t; float s = _scale; Rectangle rc = _lay.SettingsBtn;
            bool active = _showSettings, hov = (_hoverId == HIT_SETTINGS), prs = (_pressedId == HIT_SETTINGS);
            Color bg = active ? t.ChipSelFill : ((hov || prs) ? (prs ? t.TilePressed : t.IconBtnHover) : Color.Transparent);
            Color bd = active ? t.Accent : Color.Transparent;
            if (bg.A > 0 || bd.A > 0) Box(rc, 8f, bg, bd);
            Color fg = active ? t.Accent : (hov ? t.TextPrimary : t.TextMuted);
            float cx = rc.X + rc.Width * 0.5f, cy = rc.Y + rc.Height * 0.5f + (prs ? s : 0f);
            float rIn = 2.6f * s, rMid = 4.4f * s, rOut = 6.2f * s;
            using (Pen p = new Pen(fg, Math.Max(1.25f, 1.4f * s)))
            {
                p.StartCap = p.EndCap = LineCap.Round;
                _g.DrawEllipse(p, cx - rIn, cy - rIn, rIn * 2f, rIn * 2f);
                for (int i = 0; i < 6; i++)
                {
                    double ang = i * (Math.PI / 3.0);
                    float cos = (float)Math.Cos(ang), sin = (float)Math.Sin(ang);
                    _g.DrawLine(p, cx + cos * rMid, cy + sin * rMid, cx + cos * rOut, cy + sin * rOut);
                }
            }
        }

        private void DrawThemeToggleButton()
        {
            TrayTheme t = _t; float s = _scale; Rectangle rc = _lay.ThemeBtn;
            bool hov = (_hoverId == HIT_THEME), prs = (_pressedId == HIT_THEME);
            if (hov || prs) Box(rc, 8f, prs ? t.TilePressed : t.IconBtnHover, Color.Transparent);
            Color fg = hov ? t.TextPrimary : t.TextMuted;
            float cx = rc.X + rc.Width * 0.5f, cy = rc.Y + rc.Height * 0.5f + (prs ? s : 0f);
            if (t.IsDark)
            {
                float r = 3.2f * s;
                using (Pen p = new Pen(fg, Math.Max(1.25f, 1.4f * s)))
                {
                    p.StartCap = p.EndCap = LineCap.Round;
                    _g.DrawEllipse(p, cx - r, cy - r, r * 2f, r * 2f);
                    for (int i = 0; i < 8; i++)
                    {
                        double ang = i * (Math.PI / 4.0);
                        float cos = (float)Math.Cos(ang), sin = (float)Math.Sin(ang);
                        _g.DrawLine(p, cx + cos * 5.0f * s, cy + sin * 5.0f * s, cx + cos * 6.6f * s, cy + sin * 6.6f * s);
                    }
                }
            }
            else
            {
                using (GraphicsPath moon = new GraphicsPath())
                using (SolidBrush br = new SolidBrush(fg))
                {
                    float r = 5.8f * s, ir = 4.9f * s;
                    moon.AddArc(cx - r, cy - r, r * 2f, r * 2f, 32f, 276f);
                    moon.AddArc(cx - ir + 2.7f * s, cy - ir - 1.3f * s, ir * 2f, ir * 2f, 282f, -214f);
                    moon.CloseFigure();
                    _g.FillPath(br, moon);
                }
            }
        }

        private void DrawCloseButton()
        {
            TrayTheme t = _t; Rectangle cRc = _lay.CloseBtn;
            bool cHov = (_hoverId == HIT_CLOSE), cPrs = (_pressedId == HIT_CLOSE);
            if (cHov || cPrs) Box(cRc, 8f, cPrs ? ColWin11ClosePress : ColWin11CloseHover, Color.Transparent);
            float cx = cRc.X + cRc.Width * 0.5f, cy = cRc.Y + cRc.Height * 0.5f + (cPrs ? _scale : 0f), cd = 4.3f * _scale;
            using (Pen cp = new Pen((cHov || cPrs) ? Color.White : t.TextMuted, Math.Max(1.3f, 1.45f * _scale)))
            {
                cp.StartCap = cp.EndCap = LineCap.Round;
                _g.DrawLine(cp, cx - cd, cy - cd, cx + cd, cy + cd);
                _g.DrawLine(cp, cx + cd, cy - cd, cx - cd, cy + cd);
            }
        }

        private void DrawTabSwitcher()
        {
            TrayTheme t = _t;
            BoxR(16, 70, 408, 32, 8f, TrayTheme.Surf(t.WellFill, _glass), Color.Transparent);
            Rectangle[] tabs = new Rectangle[] { _lay.TabOverview, _lay.TabConnect };
            for (int i = 0; i < 2; i++)
            {
                bool active = (!_showHelp && !_showSettings && _ctx.ActiveTab == i);
                int hid = i == 0 ? HIT_TAB_0 : HIT_TAB_1;
                bool hov = (_hoverId == hid), prs = (_pressedId == hid);
                Btn(tabs[i], i == 0 ? "Overview" : "Connect", active ? FontRole.Bold : FontRole.Regular, active ? t.TabActiveFill : (hov ? t.IconBtnHover : Color.Transparent), Color.Transparent, (active || hov) ? t.TextPrimary : t.TextMuted, prs);
            }
        }

        private Color ModeDotColor(int modeIdx)
        {
            if (modeIdx == 1) return _t.Amber;
            if (modeIdx == 2) return _t.Coral;
            return _t.Accent;
        }

        private void DrawModeSwitcher()
        {
            TrayTheme t = _t; float s = _scale;
            Rectangle track = R(16, 112, 408, 44);
            FillRoundRect(track, track.Height * 0.5f, TrayTheme.Surf(t.WellFill, _glass), t.CardBorder, 1f);

            int activeMode = Program.IsUiPaused ? 2 : (Program.IsUiReadOnly ? 1 : 0);
            for (int i = 0; i < 3; i++)
            {
                bool active = (i == activeMode), hov = (_hoverId == HIT_MODE_BASE + i), prs = (_pressedId == HIT_MODE_BASE + i);
                Rectangle rc = _rcModes[i];
                Color dotCol = ModeDotColor(i);
                Color fg = hov ? t.TextPrimary : t.TextMuted;
                if (active)
                {
                    Color fill = i == 0 ? t.ChipSelFill : (i == 1 ? t.AmberBg : t.CoralBg);
                    Color bd = i == 0 ? t.Accent : (i == 1 ? t.AmberBorder : t.CoralBorder);
                    fg = i == 0 ? t.ChipSelText : dotCol;
                    FillRoundRect(rc, rc.Height * 0.5f, fill, bd, 1.2f);
                }
                else if (hov || prs) FillRoundRect(rc, rc.Height * 0.5f, prs ? t.TilePressed : t.IconBtnHover, Color.Transparent, 0f);

                float dy = prs ? s : 0f, dotR = 3.0f * s, gap = 6f * s;
                FontRole role = active ? FontRole.Bold : FontRole.Regular;
                float sx = rc.X + Math.Max(10f * s, (rc.Width - (dotR * 2f + gap + MeasureW(ModeLabels[i], role))) * 0.5f);
                FillDot(active ? dotCol : TrayTheme.Alpha(dotCol, t.IsDark ? 165 : 225), sx + dotR, rc.Y + rc.Height * 0.5f + dy, dotR);
                TxtF(ModeLabels[i], role, fg, sx + dotR * 2f + gap - s, rc.Y + dy, rc.Right - (sx + dotR * 2f + gap), rc.Height, 0);
            }
        }

        private void DrawSummaryAndSparklineCard()
        {
            TrayTheme t = _t; float s = _scale;
            BoxR(16, 168, 408, 128, 12f, TrayTheme.Surf(t.CardFill, _glass), t.CardBorder);

            long actions, views, blocked, avgMs, lastAgent;
            ActionLogRing.GetStats(out actions, out views, out blocked, out avgMs, out lastAgent);

            string summary = actions == 0L
                ? (blocked == 0L ? "Ready \u00B7 No actions yet" : ("0 actions \u00B7 " + blocked + " blocked"))
                : ("Last action " + (lastAgent > 0L ? FormatAgo(lastAgent, _now) : "just now") + " \u00B7 " + actions + (actions == 1L ? " action \u00B7 " : " actions \u00B7 ") + views + (views == 1L ? " view \u00B7 " : " views \u00B7 ") + blocked + " blocked");
            TxtR(summary, FontRole.Small, t.TextSecondary, 32, 177, 376, 20, 3);

            Rectangle well = R(32, 204, 376, 80);
            Box(well, 8f, TrayTheme.Surf(t.WellFill, _glass), Color.Transparent);

            if (actions == 0L)
            {
                for (int i = 0; i < 3; i++)
                {
                    float ry = well.Y + 8f * s + i * 22f * s;
                    RectangleF numRc = new RectangleF(well.X + 12f * s, ry + 2f * s, 18f * s, 18f * s);
                    FillRoundRect(numRc, 4f * s, t.ChipSelFill, Color.Transparent, 0f);
                    Txt((i + 1).ToString(CultureInfo.InvariantCulture), FontRole.Bold, t.Accent, numRc, 1);
                    TxtF(FirstRunSteps[i], FontRole.Small, i == 0 ? t.TextPrimary : t.TextSecondary, well.X + 38f * s, ry, well.Width - 48f * s, 22f * s, 3);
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
            TxtF("Latency", FontRole.Small, t.TextMuted, well.X + 12f * s, well.Y + 5f * s, 110f * s, 16f * s, 0);
            if (count == 0) { Txt("No samples yet", FontRole.Small, t.TextMuted, well, 1); return; }
            TxtF("avg " + Math.Max(0L, avgMs) + "ms \u00B7 peak " + maxMs + "ms", FontRole.MonoSmall, t.TextMuted, well.X + 120f * s, well.Y + 5f * s, well.Width - 132f * s, 16f * s, 2);

            float plotL = well.X + 12f * s, plotR = well.Right - 12f * s, plotT = well.Y + 25f * s, plotB = well.Bottom - 8f * s;
            float plotW = Math.Max(10f, plotR - plotL), plotH = Math.Max(10f, plotB - plotT);
            DrawLine(t.Divider, 1f, plotL, plotT + plotH * 0.5f, plotR, plotT + plotH * 0.5f);

            float yBot = plotB - 2f * s, ySpan = Math.Max(4f, yBot - (plotT + 3f * s)), scaleMax = Math.Max(100f, maxMs * 1.1f);
            if (count == 1) { _sparkBuf[1] = _sparkBuf[0]; count = 2; }
            PointF[] pts = new PointF[count], poly = new PointF[count + 2];
            for (int i = 0; i < count; i++)
            {
                pts[i] = poly[i] = new PointF(plotL + (plotW * i) / (count - 1), yBot - (_sparkBuf[count - 1 - i] / scaleMax) * ySpan);
            }
            poly[count] = new PointF(pts[count - 1].X, plotB);
            poly[count + 1] = new PointF(pts[0].X, plotB);

            using (LinearGradientBrush fillBr = new LinearGradientBrush(new RectangleF(plotL, plotT, plotW, plotH + 2f), TrayTheme.Alpha(t.Accent, t.IsDark ? 80 : 62), TrayTheme.Alpha(t.Accent, 4), LinearGradientMode.Vertical))
                _g.FillPolygon(fillBr, poly);
            using (Pen linePen = new Pen(t.Accent, Math.Max(1.6f, 1.8f * s)))
            {
                linePen.LineJoin = LineJoin.Round; linePen.StartCap = linePen.EndCap = LineCap.Round;
                _g.DrawLines(linePen, pts);
            }
            FillDot(TrayTheme.Alpha(t.Accent, 85), pts[count - 1].X, pts[count - 1].Y, 4.4f * s);
            FillDot(t.Accent, pts[count - 1].X, pts[count - 1].Y, 2.3f * s);
        }

        private void DrawRunHistoryCard()
        {
            TrayTheme t = _t; float s = _scale;
            BoxR(16, 308, 408, 232, 12f, TrayTheme.Surf(t.CardFill, _glass), t.CardBorder);
            TxtR("Run History", FontRole.Section, t.TextPrimary, 32, 319, 120, 24, 0);

            int runs = ActionLogRing.RunCount;
            string runLbl = runs == 1 ? "1 run" : (runs + " runs");
            RectangleF runPill = new RectangleF(S(32) + MeasureW("Run History", FontRole.Section) + 10f * s, S(322), MeasureW(runLbl, FontRole.Small) + 14f * s, 19f * s);
            Box(runPill, 4f, t.TileFill, Color.Transparent);
            Txt(runLbl, FontRole.Small, t.TextMuted, runPill, 1);

            bool has = (_entries.Count > 0), fb = (_fbLogUntil > _now);
            GhostBtn(_lay.CopyLogBtn, fb ? "Copied" : "Copy", HIT_COPY_LOG, fb ? t.Emerald : t.TextSecondary, has);
            GhostBtn(_lay.ClearLogBtn, "Clear", HIT_CLEAR_LOG, t.TextSecondary, has);

            DrawActivityFeed();
        }

        private void DrawActivityFeed()
        {
            TrayTheme t = _t; float s = _scale; Rectangle well = _lay.FeedWell;
            Box(well, 8f, TrayTheme.Surf(t.WellFill, _glass), Color.Transparent);
            if (_entries.Count == 0) { Txt("Waiting for AI commands...", FontRole.Small, t.TextMuted, well, 1); return; }

            float rowH = 28f * s;
            int start = _feedScroll, end = Math.Min(_entries.Count, start + FEED_VISIBLE_ROWS);
            float trT, trH, thT, thH;
            Rectangle scrollHit;
            bool hasScroll = GetFeedScrollMetrics(out trT, out trH, out thT, out thH, out scrollHit);
            float rightPad = hasScroll ? 14f * s : 6f * s;
            float xTime = well.X + 10f * s, xAct = xTime + 64f * s, wSt = 46f * s, xSt = well.Right - rightPad - wSt, wMs = 54f * s, xMs = xSt - wMs - 6f * s, wAct = Math.Max(80f * s, xMs - xAct - 6f * s);

            for (int i = start; i < end; i++)
            {
                ActionLogEntry e = _entries[i]; int visRow = i - start; float ry = well.Y + 7f * s + visRow * rowH;
                if (_hoverId == HIT_ROW_BASE + visRow)
                    Box(new RectangleF(well.X + 4f * s, ry + s, well.Width - rightPad - 4f * s, rowH - 2f * s), 4f, t.IconBtnHover, Color.Transparent);

                string stText;
                BadgeKind kind;
                ActionLogRing.GetBadge(e, out stText, out kind);
                Color stCol = t.BadgeColor(kind);

                TxtF(new DateTime(e.UtcTicks, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture), FontRole.MonoSmall, t.TextMuted, xTime, ry, 60f * s, rowH, 0);
                TxtF(ActionLogRing.FormatHumanAction(e), FontRole.Regular, e.Ok ? t.TextPrimary : stCol, xAct, ry, wAct, rowH, 3);
                if (e.ExecMs > 0 || !ActionLogRing.IsMetaAction(e.Action))
                    TxtF(e.ExecMs + "ms", FontRole.MonoSmall, e.ExecMs > 300 ? t.Amber : t.TextMuted, xMs, ry, wMs, rowH, 2);

                RectangleF pillRc = new RectangleF(xSt, ry + 5f * s, wSt, rowH - 10f * s);
                Box(pillRc, 4f, TrayTheme.Alpha(stCol, t.IsDark ? 40 : 32), Color.Transparent);
                Txt(stText, FontRole.MonoSmall, stCol, pillRc, 1);
            }

            if (hasScroll)
            {
                bool activeScroll = _draggingScroll || (_hoverId == HIT_SCROLL_BAR);
                float thumbW = (activeScroll ? 5.2f : 3.5f) * s;
                float thumbX = well.Right - (activeScroll ? 8.0f : 7.0f) * s;
                Color thumbCol = _draggingScroll ? t.Accent : (activeScroll ? t.TextMuted : t.ScrollThumb);
                Box(new RectangleF(thumbX, thT, thumbW, thH), thumbW * 0.5f, thumbCol, Color.Transparent);
            }
        }

        private void DrawGuidedConnectCard()
        {
            TrayTheme t = _t; float s = _scale;
            BoxR(16, 112, 408, 334, 12f, TrayTheme.Surf(t.CardFill, _glass), t.CardBorder);
            TxtR("1. App", FontRole.Section, t.TextPrimary, 32, 119, 100, 18, 0);

            long actions, views, blocked, avgMs, lastAgent;
            ActionLogRing.GetStats(out actions, out views, out blocked, out avgMs, out lastAgent);
            bool connected = (actions > 0L);
            string connText = connected ? ("Connected \u00B7 " + FormatAgo(lastAgent, _now)) : "Waiting for AI client...";
            FillDot(connected ? t.Emerald : t.TextMuted, S(408) - MeasureW(connText, FontRole.Small) - 10f * s, S(128), 3.0f * s);
            TxtR(connText, FontRole.Small, connected ? t.Emerald : t.TextMuted, 160, 119, 248, 18, 2);

            string selGroup = McpConfigBuilder.GetGroupKey(_ctx.SelectedClient);
            int selGroupIdx = 0;
            for (int i = 0; i < 6; i++)
            {
                bool sel = (McpConfigBuilder.PrimaryGroups[i].Key == selGroup);
                if (sel) selGroupIdx = i;
                bool hov = (_hoverId == HIT_CLIENT_BASE + i), prs = (_pressedId == HIT_CLIENT_BASE + i);
                Rectangle rc = _rcClients[i];
                FillRoundRect(rc, 8f * s, sel ? t.ChipSelFill : (prs ? t.TilePressed : (hov ? t.TileHover : t.TileFill)), sel ? t.Accent : Color.Transparent, sel ? 1.5f : 0f);
                float dy = prs ? s : 0f;
                if (sel)
                {
                    DrawCheckmark(t.Accent, rc.X + 13f * s, rc.Y + rc.Height * 0.5f + dy, 8.2f * s, Math.Max(1.4f, 1.6f * s));
                    TxtF(McpConfigBuilder.PrimaryGroups[i].Label, FontRole.Bold, t.ChipSelText, rc.X + 22f * s, rc.Y + dy, rc.Width - 26f * s, rc.Height, 3);
                }
                else
                {
                    Txt(McpConfigBuilder.PrimaryGroups[i].Label, FontRole.Regular, t.TextPrimary, prs ? new RectangleF(rc.X, rc.Y + s, rc.Width, rc.Height) : (RectangleF)rc, 4);
                }
            }

            // Inline sub-toggle row right below the 2x3 grid
            if (selGroup == "claude")
            {
                TxtR("Claude app", FontRole.Small, t.TextMuted, 32, 213, 94, 24, 0);
                int cIdx = Math.Max(0, Array.IndexOf(McpConfigBuilder.ClaudeSubKeys, _ctx.SelectedClient));
                DrawSegmentedRow(_lay.SubToggleTrack, _rcClaudeSub, McpConfigBuilder.ClaudeSubLabels, cIdx, HIT_SUB_BASE);
            }
            else if (selGroup == "other")
            {
                TxtR("Format", FontRole.Small, t.TextMuted, 32, 213, 94, 24, 0);
                int oIdx = Math.Max(0, Array.IndexOf(McpConfigBuilder.OtherSubKeys, _ctx.SelectedClient));
                DrawSegmentedRow(_lay.SubToggleTrack, _rcOtherSub, McpConfigBuilder.OtherSubLabels, oIdx, HIT_SUB_BASE);
            }
            else
            {
                TxtR(McpConfigBuilder.PrimaryGroups[selGroupIdx].Subtitle, FontRole.Small, t.TextMuted, 32, 213, 376, 24, 3);
            }

            TxtR("2. Tool set", FontRole.Bold, t.TextPrimary, 32, 245, 94, 26, 0);
            int pIdx = Math.Max(0, Array.IndexOf(McpConfigBuilder.Profiles, _ctx.SelectedProfile));
            DrawSegmentedRow(R(132, 245, 276, 26), _rcProfs, McpConfigBuilder.ProfileLabels, pIdx, HIT_PROF_BASE);
            TxtR(McpConfigBuilder.ProfileDescs[pIdx], FontRole.Small, t.TextMuted, 32, 273, 376, 16, 3);

            TxtR("3. Motion", FontRole.Bold, t.TextPrimary, 32, 295, 94, 26, 0);
            int mIdx = Math.Max(0, Array.IndexOf(McpConfigBuilder.Motions, _ctx.SelectedMotion));
            DrawSegmentedRow(R(132, 295, 276, 26), _rcMotions, McpConfigBuilder.Motions, mIdx, HIT_MOTION_BASE);
            TxtR(McpConfigBuilder.MotionDescs[mIdx], FontRole.Small, t.TextMuted, 32, 323, 376, 16, 3);

            TxtR("4. Config", FontRole.Bold, t.TextPrimary, 32, 346, 120, 18, 0);
            TxtR(McpConfigBuilder.GetConfigHeaderHint(_ctx.SelectedClient), FontRole.Small, t.TextMuted, 160, 346, 248, 18, 2);

            Rectangle rcPath = _lay.PathBox, rcCopy = _lay.CopyMcpBtn;
            bool pathHov = (_hoverId == HIT_PATH_BOX), pathPrs = (_pressedId == HIT_PATH_BOX);
            Box(rcPath, 8f, pathPrs ? t.TilePressed : (pathHov ? t.TileHover : TrayTheme.Surf(t.WellFill, _glass)), pathHov ? t.TileBorderHover : Color.Transparent);
            TxtF(McpConfigBuilder.GetClientPathHint(_ctx.SelectedClient), FontRole.MonoSmall, pathHov ? t.TextPrimary : t.TextSecondary, rcPath.X + 10f * s, rcPath.Y + (pathPrs ? s : 0f), rcPath.Width - 20f * s, rcPath.Height, 5);

            bool showMcpFb = (_fbMcpUntil > _now), copyHov = (_hoverId == HIT_COPY_MCP), copyPrs = (_pressedId == HIT_COPY_MCP);
            Color copyBg = (showMcpFb && _copyMcpOk) ? t.Emerald : (copyHov ? t.AccentHover : t.Accent);
            if (showMcpFb && _copyMcpOk)
            {
                Box(rcCopy, 8f, copyBg, Color.Transparent);
                float cDy = copyPrs ? s : 0f;
                DrawCheckmark(t.AccentText, rcCopy.X + 24f * s, rcCopy.Y + rcCopy.Height * 0.5f + cDy, 9f * s, Math.Max(1.5f, 1.8f * s));
                TxtF("Copied!", FontRole.Bold, t.AccentText, rcCopy.X + 34f * s, rcCopy.Y + cDy, rcCopy.Width - 40f * s, rcCopy.Height, 0);
                TxtR(McpConfigBuilder.GetPasteHint(_ctx.SelectedClient), FontRole.Small, t.Emerald, 32, 407, 376, 26, 3);
            }
            else
            {
                Btn(rcCopy, showMcpFb ? "Retry copy" : "Copy Config", FontRole.Bold, copyBg, Color.Transparent, t.AccentText, copyPrs);
                if (!_hasUvx)
                {
                    bool uvFb = (_fbUvUntil > _now), uvHov = (_hoverId == HIT_COPY_UV);
                    TxtR("uv not found", FontRole.Small, t.Amber, 32, 407, 174, 26, 0);
                    Btn(_lay.CopyUvBtn, uvFb ? "Copied winget install!" : "Copy winget install", FontRole.Small, uvFb ? t.EmeraldBg : (uvHov ? t.AmberBg : t.TileFill), uvFb ? t.EmeraldBorder : t.AmberBorder, uvFb ? t.Emerald : t.Amber, _pressedId == HIT_COPY_UV);
                }
                else TxtR("Starts automatically when your AI app connects", FontRole.Small, t.TextMuted, 32, 407, 376, 26, 3);
            }
        }

        private void DrawCompactBridgeCard()
        {
            TrayTheme t = _t; float s = _scale;
            BoxR(16, 456, 408, 84, 12f, TrayTheme.Surf(t.CardFill, _glass), t.CardBorder);
            FillDot(_isLocked ? t.Coral : t.Emerald, S(38), S(481), 3.3f * s);
            TxtR("Local \u00B7 127.0.0.1:" + _port + " \u00B7 " + _privRamMb.ToString("0.0", CultureInfo.InvariantCulture) + " MB priv", FontRole.Small, t.TextPrimary, 48, 469, 240, 24, 3);

            bool diagFb = (_fbDiagUntil > _now);
            GhostBtn(_lay.CopyDiagBtn, diagFb ? "Copied!" : "Copy diagnostics", HIT_COPY_DIAG, diagFb ? t.Emerald : t.TextSecondary, true);

            bool elevated = (Win32.SelfRid >= 0x3000);
            string note = _isLocked ? "Screen locked \u00B7 agent paused" : (elevated ? "Elevated \u00B7 full window control" : "Standard user \u00B7 cannot control Admin windows");
            TxtR(note, FontRole.Small, _isLocked ? t.Coral : (elevated ? t.Emerald : t.TextMuted), 32, 504, 300, 22, 3);
            TxtR("PID " + Program.SelfPid, FontRole.MonoSmall, t.TextMuted, 334, 504, 74, 22, 2);
        }

        private void DrawFluentToggle(Rectangle rc, bool isOn, bool amberOn, bool disabled, bool hov)
        {
            TrayTheme t = _t; float s = _scale;
            float r = rc.Height * 0.5f;
            Color trackFill, trackBd, knobCol;
            if (disabled)
            {
                trackFill = TrayTheme.Alpha(t.ToggleTrackOff, 110);
                trackBd = TrayTheme.Alpha(t.ToggleBorderOff, 90);
                knobCol = TrayTheme.Alpha(t.ToggleKnobOff, 120);
            }
            else if (isOn)
            {
                trackFill = amberOn ? t.Amber : (hov ? t.AccentHover : t.Accent);
                trackBd = Color.Transparent;
                knobCol = t.AccentText;
            }
            else
            {
                trackFill = hov ? t.TileHover : t.ToggleTrackOff;
                trackBd = hov ? t.TextMuted : t.ToggleBorderOff;
                knobCol = t.ToggleKnobOff;
            }
            FillRoundRect(rc, r, trackFill, trackBd, trackBd.A > 0 ? 1.2f : 0f);
            float pad = 4f * s;
            float knobR = (rc.Height * 0.5f) - pad;
            if (knobR < 3f) knobR = 3f;
            float cx = isOn ? (rc.Right - pad - knobR) : (rc.X + pad + knobR);
            FillDot(knobCol, cx, rc.Y + rc.Height * 0.5f, knobR);
        }

        private void DrawSettingsOverlay()
        {
            TrayTheme t = _t;
            BoxR(16, 112, 408, 286, 12f, TrayTheme.Surf(t.CardFill, _glass), t.CardBorder);
            TxtR("Settings", FontRole.Section, t.TextPrimary, 32, 122, 220, 24, 0);
            GhostBtn(_lay.SettingsBackBtn, "Done", HIT_SET_BACK, t.TextPrimary, true);

            // Row 1: Theme Auto | Dark | Light
            TxtR("Theme", FontRole.Bold, t.TextPrimary, 32, 162, 168, 18, 0);
            TxtR("Sync with Windows or override", FontRole.Small, t.TextMuted, 32, 181, 174, 16, 3);
            DrawSegmentedRow(_lay.SettingsThemeTrack, _rcSetTheme, ThemeModeLabels, (int)_ctx.ActiveThemeMode, HIT_SET_THEME_BASE);

            DrawLine(t.Divider, 1f, S(32), S(208), S(408), S(208));

            // Row 2: Mouse takeover latch
            TxtR("Mouse takeover latch", FontRole.Bold, t.TextPrimary, 32, 218, 316, 18, 0);
            TxtR(TrayUi.TakeoverLatchEnabled ? "Latch Stop if you move mouse >40px during runs" : "Abort current command only (do not latch Stop)", FontRole.Small, t.TextMuted, 32, 237, 324, 16, 3);
            DrawFluentToggle(_lay.SettingsTakeoverToggle, TrayUi.TakeoverLatchEnabled, false, false, _hoverId == HIT_SET_TAKEOVER);

            DrawLine(t.Divider, 1f, S(32), S(266), S(408), S(266));

            // Row 3: Pin on top
            TxtR("Pin on top", FontRole.Bold, t.TextPrimary, 32, 276, 316, 18, 0);
            TxtR(_ctx.PinOnTop ? "Pinned above windows (hotkey T)" : "Normal window stacking (hotkey T)", FontRole.Small, t.TextMuted, 32, 295, 324, 16, 3);
            DrawFluentToggle(_lay.SettingsPinToggle, _ctx.PinOnTop, false, false, _hoverId == HIT_SET_PIN);

            DrawLine(t.Divider, 1f, S(32), S(324), S(408), S(324));

            // Row 4: Session-only Visible for recording
            TxtR("Visible for recording", FontRole.Bold, t.TextPrimary, 32, 334, 316, 18, 0);
            string capSub;
            Color capSubCol;
            if (_wdaUnsupported)
            {
                capSub = "Capture exclusion unavailable on Windows <2004";
                capSubCol = t.Amber;
            }
            else if (_ctx.SessionAllowCapture)
            {
                capSub = "Session only \u00B7 visible in screenshots (resets on restart)";
                capSubCol = t.Amber;
            }
            else
            {
                capSub = "Hidden from agent screenshots (WDA active)";
                capSubCol = t.Emerald;
            }
            TxtR(capSub, FontRole.Small, capSubCol, 32, 353, 324, 16, 3);
            DrawFluentToggle(_lay.SettingsCaptureToggle, _ctx.SessionAllowCapture, true, _wdaUnsupported, _hoverId == HIT_SET_CAPTURE);

            // Card 2: Startup & Safety info (no registry writes!)
            BoxR(16, 410, 408, 130, 12f, TrayTheme.Surf(t.CardFill, _glass), t.CardBorder);
            TxtR("Startup & Safety", FontRole.Section, t.TextPrimary, 32, 420, 220, 22, 0);
            TxtR("Auto-start", FontRole.Bold, t.TextSecondary, 32, 450, 96, 20, 0);
            TxtR("Starts on AI connect (use skydesk init)", FontRole.Small, t.TextMuted, 132, 450, 276, 20, 3);
            TxtR("Kill-switch", FontRole.Bold, t.TextSecondary, 32, 476, 96, 20, 0);
            TxtR("Ctrl+Alt+Pause or Ctrl+Alt+Backspace", FontRole.MonoSmall, t.TextPrimary, 132, 476, 276, 20, 3);
            TxtR("Prefs file", FontRole.Bold, t.TextSecondary, 32, 502, 96, 20, 0);
            TxtR("%LOCALAPPDATA%\\win-ssh-gui\\tray.prefs", FontRole.MonoSmall, t.TextMuted, 132, 502, 276, 20, 5);
        }

        private void CaptureHelpCanvasBackground(Bitmap surfaceBmp, Rectangle canvas)
        {
            if (canvas.Width <= 0 || canvas.Height <= 0) return;
            if (_helpCanvasBg == null || _helpCanvasBg.Width != canvas.Width || _helpCanvasBg.Height != canvas.Height)
            {
                DisposeHelpCanvasBg();
                _helpCanvasBg = new Bitmap(canvas.Width, canvas.Height, PixelFormat.Format32bppPArgb);
            }
            using (Graphics bgG = Graphics.FromImage(_helpCanvasBg))
            {
                bgG.CompositingMode = CompositingMode.SourceCopy;
                bgG.DrawImage(surfaceBmp, new Rectangle(0, 0, canvas.Width, canvas.Height), canvas, GraphicsUnit.Pixel);
            }
        }

        private void DrawHelpOverlay(Bitmap surfaceBmp)
        {
            TrayTheme t = _t; float s = _scale;
            BoxR(16, 112, 408, 182, 12f, TrayTheme.Surf(t.CardFill, _glass), t.CardBorder);
            TxtR("Motion Preview", FontRole.Section, t.TextPrimary, 32, 122, 180, 22, 0);
            TxtR("Interactive GDI+ demo", FontRole.Small, t.TextMuted, 220, 122, 188, 22, 2);

            int mIdx = Math.Max(0, Array.IndexOf(McpConfigBuilder.Motions, _ctx.SelectedMotion));
            DrawSegmentedRow(R(32, 148, 376, 28), _rcHelpMotions, McpConfigBuilder.Motions, mIdx, HIT_MOTION_BASE);

            Rectangle canvas = _lay.HelpCanvas;
            Box(canvas, 8f, TrayTheme.Surf(t.WellFill, _glass), Color.Transparent);
            CaptureHelpCanvasBackground(surfaceBmp, canvas);
            DrawMotionPreviewCanvas(canvas, mIdx);
            TxtR(McpConfigBuilder.MotionDescs[mIdx], FontRole.Small, t.TextSecondary, 32, 260, 376, 24, 3);

            BoxR(16, 306, 408, 234, 12f, TrayTheme.Surf(t.CardFill, _glass), t.CardBorder);
            TxtR("Modes & Shortcuts", FontRole.Section, t.TextPrimary, 32, 316, 220, 24, 0);
            GhostBtn(_lay.HelpBackBtn, "Done", HIT_HELP_BACK, t.TextPrimary, true);

            for (int i = 0; i < 3; i++)
            {
                float ry = S(348 + i * 29);
                FillDot(ModeDotColor(i), S(38), ry + 13f * s, 3.4f * s);
                TxtF(ModeLabels[i], FontRole.Bold, t.TextPrimary, S(48), ry, 86f * s, 26f * s, 0);
                TxtF(HelpModeDescs[i], FontRole.Small, t.TextSecondary, S(136), ry, 272f * s, 26f * s, 3);
            }

            DrawLine(t.Divider, 1f, S(32), S(442), S(408), S(442));

            for (int i = 0; i < 3; i++)
            {
                float ry = S(450 + i * 28);
                RectangleF cap = new RectangleF(S(32), ry + 3f * s, 138f * s, 21f * s);
                Box(cap, 4f, t.TileFill, Color.Transparent);
                Txt(HelpKeyCaps[i], FontRole.MonoSmall, t.TextPrimary, cap, 1);
                TxtF(HelpKeyDescs[i], FontRole.Small, t.TextSecondary, S(178), ry, 230f * s, 26f * s, 3);
            }
        }

        private void DrawMotionPreviewCanvas(Rectangle canvas, int mIdx)
        {
            TrayTheme t = _t; float s = _scale;
            float tx0 = canvas.X + 18f * s, ty0 = canvas.Y + canvas.Height * 0.68f, tx1 = canvas.X + 196f * s, ty1 = canvas.Y + canvas.Height * 0.34f, sepX = canvas.X + 216f * s;
            DrawLine(t.Divider, 1f, sepX, canvas.Y + 10f * s, sepX, canvas.Bottom - 10f * s);

            MotionDemoSpec spec = DemoSpecs[mIdx];
            float arc = spec.Arc * s, ovX = spec.OvershootX * s, trem = spec.Tremor * s, dx = tx1 - tx0, dy = ty1 - ty0;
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

            FillDot(t.TextMuted, tx0, ty0, 3.0f * s);
            FillDot(t.Accent, tx1, ty1, 2.5f * s);

            float travel = Math.Min(1f, _demoPhase / 0.72f);
            float eased = mIdx == 0 ? (travel < 0.25f ? 0f : 1f) : (float)(1.0 - Math.Pow(1.0 - travel, 2.4));
            int trailCount = Math.Min(DEMO_PTS, Math.Max(2, (int)Math.Round(eased * (DEMO_PTS - 1)) + 1));
            PointF curPt = _demoCurve[trailCount - 1];
            _demoArrow[0] = curPt; _demoArrow[1] = new PointF(curPt.X, curPt.Y + 12f * s);
            _demoArrow[2] = new PointF(curPt.X + 3.4f * s, curPt.Y + 9.2f * s); _demoArrow[3] = new PointF(curPt.X + 8.5f * s, curPt.Y + 9.0f * s);

            using (Pen p = new Pen(TrayTheme.Alpha(t.Accent, 130), Math.Max(1.2f, 1.3f * s)))
            using (SolidBrush curBr = new SolidBrush(Color.White))
            {
                _g.DrawEllipse(p, tx1 - 6f * s, ty1 - 6f * s, 12f * s, 12f * s);
                p.Color = TrayTheme.Alpha(t.Accent, mIdx == 0 ? 60 : 85); p.DashStyle = DashStyle.Dot;
                _g.DrawLines(p, _demoCurve);
                p.DashStyle = DashStyle.Solid;
                if (mIdx > 0)
                {
                    p.Color = t.Accent; p.Width = Math.Max(1.8f, 2.0f * s); p.StartCap = p.EndCap = LineCap.Round;
                    for (int i = 1; i < trailCount; i++) _g.DrawLine(p, _demoCurve[i - 1], _demoCurve[i]);
                }
                if (_demoPhase >= 0.72f)
                {
                    float pulse = (_demoPhase - 0.72f) / 0.28f, pr = (4f + pulse * 10f) * s;
                    p.Color = TrayTheme.Alpha(t.Emerald, Math.Max(0, (int)((1f - pulse) * 180f))); p.Width = Math.Max(1.3f, 1.5f * s);
                    _g.DrawEllipse(p, tx1 - pr, ty1 - pr, pr * 2f, pr * 2f);
                }
                // High-contrast #0F172A cursor outline in both Dark and Light themes
                p.Color = ColCursorOutline; p.Width = Math.Max(1.6f, 1.9f * s);
                _g.DrawPolygon(p, _demoArrow);
                _g.FillPolygon(curBr, _demoArrow);
            }

            float rx = sepX + 12f * s, rw = canvas.Right - rx - 10f * s;
            TxtF("Typing", FontRole.Small, t.TextMuted, rx, canvas.Y + 8f * s, 60f * s, 16f * s, 0);
            TxtF(spec.SpeedLabel, FontRole.MonoSmall, t.Accent, rx + 48f * s, canvas.Y + 8f * s, rw - 48f * s, 16f * s, 2);

            int chars = mIdx == 0 ? (_demoPhase < 0.2f ? 0 : DemoSampleText.Length) : Math.Min(DemoSampleText.Length, (int)Math.Floor(_demoPhase * (DemoSampleText.Length + 3)));
            RectangleF typeRc = new RectangleF(rx, canvas.Y + 32f * s, rw, 24f * s);
            Box(typeRc, 4f, t.TileFill, Color.Transparent);
            TxtF(DemoSampleText.Substring(0, chars) + ((((int)(_demoPhase * 12f)) & 1) == 0 ? "|" : ""), FontRole.MonoSmall, t.TextPrimary, typeRc.X + 8f * s, typeRc.Y, typeRc.Width - 14f * s, typeRc.Height, 3);
        }

        private void DrawSegmentedRow(Rectangle track, Rectangle[] segs, string[] labels, int activeIdx, int hitBase)
        {
            TrayTheme t = _t; float s = _scale;
            FillRoundRect(track, track.Height * 0.5f, TrayTheme.Surf(t.WellFill, _glass), Color.Transparent, 0f);
            for (int i = 0; i < segs.Length; i++)
            {
                bool active = (i == activeIdx), hov = (_hoverId == hitBase + i), prs = (_pressedId == hitBase + i);
                if (active || hov)
                {
                    float m = (active ? 2f : 2.5f) * s;
                    FillRoundRect(new RectangleF(segs[i].X + m, segs[i].Y + m, segs[i].Width - 2f * m, segs[i].Height - 2f * m), (segs[i].Height - 2f * m) * 0.5f, active ? t.Accent : t.IconBtnHover, Color.Transparent, 0f);
                }
                Txt(labels[i], active ? FontRole.Bold : FontRole.Small, active ? t.AccentText : (hov ? t.TextPrimary : t.TextMuted), prs ? new RectangleF(segs[i].X, segs[i].Y + s, segs[i].Width, segs[i].Height) : (RectangleF)segs[i], 1);
            }
        }

        private void GhostBtn(Rectangle rc, string text, int hitId, Color fg, bool enabled)
        {
            TrayTheme t = _t; bool hov = enabled && (_hoverId == hitId), prs = enabled && (_pressedId == hitId);
            Btn(rc, text, FontRole.Small, enabled ? (prs ? t.TilePressed : (hov ? t.TileHover : t.TileFill)) : TrayTheme.Alpha(t.TileFill, t.IsDark ? 60 : 120), Color.Transparent, enabled ? (hov ? t.TextPrimary : fg) : TrayTheme.Alpha(t.TextMuted, 130), prs);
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
                try { DisposeHelpCanvasBg(); } catch (Exception) { }
                if (_win10Region != null) { try { _win10Region.Dispose(); } catch (Exception) { } _win10Region = null; }
                DisposeFonts();
                DisposeStringFormats();
            }
        }
    }
}
