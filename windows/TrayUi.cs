using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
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

        public ActionLogEntry(long seq, long utcTicks, string action, int execMs, bool ok, string shortErr, int runId)
        {
            Seq = seq;
            UtcTicks = utcTicks;
            Action = action;
            ExecMs = execMs;
            Ok = ok;
            ShortErr = shortErr;
            RunId = runId;
        }
    }

    internal static class ActionLogRing
    {
        private const int RING_SIZE = 64;
        private const int RING_MASK = 63;
        private const long RUN_GAP_MS = 15000L;
        private static readonly long _startUtcTicks = DateTime.UtcNow.Ticks;
        private static readonly ActionLogEntry[] _slots = new ActionLogEntry[RING_SIZE];
        private static long _writeSeq = 0;
        private static long _clearedSeq = 0;
        private static long _runState = 0; // high 22 bits: runId, low 42 bits: last ms offset
        private static long _statActions = 0;
        private static long _statClicks = 0;
        private static long _statKeys = 0;
        private static long _statExecMs = 0;

        public static long WriteSeq { get { return Interlocked.Read(ref _writeSeq); } }
        public static long ClearedSeq { get { return Interlocked.Read(ref _clearedSeq); } }
        public static long StartUtcTicks { get { return _startUtcTicks; } }

        internal static bool IsMetaAction(string act)
        {
            return string.IsNullOrEmpty(act) || act.StartsWith("tray_", StringComparison.Ordinal) || act == "hw_kill_pause";
        }

        private static int NextRunId(long nowTicks, bool isMeta)
        {
            long nowMs = (nowTicks - _startUtcTicks) / TimeSpan.TicksPerMillisecond;
            if (nowMs < 0L) nowMs = 0L;
            while (true)
            {
                long cur = Interlocked.Read(ref _runState);
                int curRun = (int)(cur >> 42);
                long curMs = cur & 0x3FFFFFFFFFFL;
                if (isMeta) return curRun;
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
            int runId = NextRunId(nowTicks, isMeta);
            int ms = execMs < 0L ? 0 : (execMs > int.MaxValue ? int.MaxValue : (int)execMs);
            if (!isMeta)
            {
                Interlocked.Increment(ref _statActions);
                Interlocked.Add(ref _statExecMs, ms);
                if (safeAct == "click" || safeAct == "click_uia" || safeAct == "drag" || safeAct == "scroll")
                    Interlocked.Increment(ref _statClicks);
                else if (safeAct == "key" || safeAct == "type")
                    Interlocked.Increment(ref _statKeys);
            }
            long seq = Interlocked.Increment(ref _writeSeq);
            ActionLogEntry entry = new ActionLogEntry(seq, nowTicks, safeAct, ms, ok, safeErr, runId);
            Interlocked.Exchange(ref _slots[(int)(seq & RING_MASK)], entry);
        }

        public static void Clear()
        {
            Interlocked.Exchange(ref _clearedSeq, Interlocked.Read(ref _writeSeq));
            Interlocked.Exchange(ref _runState, 0L);
            Interlocked.Exchange(ref _statActions, 0L);
            Interlocked.Exchange(ref _statClicks, 0L);
            Interlocked.Exchange(ref _statKeys, 0L);
            Interlocked.Exchange(ref _statExecMs, 0L);
        }

        public static void GetStats(out long actions, out long clicks, out long keys, out long avgMs, out int runCount)
        {
            actions = Interlocked.Read(ref _statActions);
            clicks = Interlocked.Read(ref _statClicks);
            keys = Interlocked.Read(ref _statKeys);
            long totMs = Interlocked.Read(ref _statExecMs);
            avgMs = actions > 0L ? ((totMs + (actions / 2L)) / actions) : -1L;
            runCount = (int)(Interlocked.Read(ref _runState) >> 42);
        }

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

        public static string FormatEntries(List<ActionLogEntry> entries)
        {
            if (entries == null || entries.Count == 0) return "";
            StringBuilder sb = new StringBuilder(entries.Count * 52);
            for (int i = 0; i < entries.Count; i++)
            {
                ActionLogEntry e = entries[i];
                DateTime local = new DateTime(e.UtcTicks, DateTimeKind.Utc).ToLocalTime();
                sb.Append(e.RunId > 0 ? ("#" + e.RunId.ToString(CultureInfo.InvariantCulture)).PadRight(4) : "--  ");
                sb.Append(local.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
                sb.Append("  ");
                sb.Append(e.Action.PadRight(16));
                sb.Append(e.ExecMs.ToString(CultureInfo.InvariantCulture).PadLeft(5));
                sb.Append("ms  ");
                if (e.Ok) sb.Append("OK");
                else { sb.Append("ERR "); sb.Append(e.ShortErr ?? "error"); }
                sb.Append("\r\n");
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
        private static long _panelHwndRaw = 0L;
        private static int _inFlightOps = 0;
        private static long _lastActionTicks = 0L;
        private static int _notifiedActive = 0;
        private static Thread _trayThread;

        public static bool IsEnabled { get { return _enabled; } }
        public static bool AllowCapture { get { return _allowCapture; } }
        public static int InFlightOps { get { return Interlocked.CompareExchange(ref _inFlightOps, 0, 0); } }
        public static long LastActionTicks { get { return Interlocked.Read(ref _lastActionTicks); } }

        internal static bool TryPublishMessageHwnd(IntPtr hwnd)
        {
            long h = hwnd.ToInt64();
            if (h == 0L || h == HWND_STOPPED) return false;
            return Interlocked.CompareExchange(ref _trayMsgHwndRaw, h, 0L) == 0L;
        }

        internal static void ClearMessageHwnd(IntPtr hwnd)
        {
            long h = hwnd.ToInt64();
            if (h != 0L && h != HWND_STOPPED) Interlocked.CompareExchange(ref _trayMsgHwndRaw, 0L, h);
        }

        internal static void SetPanelHwnd(IntPtr hwnd)
        {
            Interlocked.Exchange(ref _panelHwndRaw, hwnd.ToInt64());
        }

        internal static void ResetActiveNotifyFlag()
        {
            Interlocked.Exchange(ref _notifiedActive, 0);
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
            string[] ciVars = new string[] { "CI", "GITHUB_ACTIONS", "TF_BUILD", "BUILD_BUILDID", "JENKINS_URL", "GITLAB_CI" };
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

        public static void NotifyExistingInstanceShow(int port)
        {
            try
            {
                IntPtr h = Win32.FindWindow(null, "SkyDeskTrayMsg_" + port);
                if (h != IntPtr.Zero) Win32.PostMessage(h, WM_TRAY_SHOW, IntPtr.Zero, IntPtr.Zero);
            }
            catch (Exception) { }
        }

        public static void Start(int port, bool allowCapture)
        {
            if (!CanHostTrayUi()) return;
            _allowCapture = allowCapture;
            _stopRequested = false;
            Interlocked.Exchange(ref _trayMsgHwndRaw, 0L);
            Interlocked.Exchange(ref _panelHwndRaw, 0L);
            Thread t = new Thread(delegate() { RunTrayThread(port); });
            t.Name = "SkyDesk-TrayUI";
            t.IsBackground = true;
            t.SetApartmentState(ApartmentState.STA);
            _trayThread = t;
            t.Start();
        }

        private static void RunTrayThread(int port)
        {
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
                    Application.Run(ctx);
                }
            }
            catch (Exception) { }
            finally
            {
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

        public static void BeginAction(string action)
        {
            if (!_enabled || action == "ping") return;
            Interlocked.Increment(ref _inFlightOps);
            Interlocked.Exchange(ref _lastActionTicks, DateTime.UtcNow.Ticks);
            if (Interlocked.CompareExchange(ref _notifiedActive, 1, 0) == 0)
            {
                PostStateMsg();
            }
        }

        public static void EndAction(string action, long execMs, bool ok, string errorCode)
        {
            if (!_enabled) return;
            if (action != "ping")
            {
                Interlocked.Exchange(ref _lastActionTicks, DateTime.UtcNow.Ticks);
                int left = Interlocked.Decrement(ref _inFlightOps);
                if (left < 0) Interlocked.Exchange(ref _inFlightOps, 0);
                ActionLogRing.Record(action, execMs, ok, errorCode);
            }
        }

        public static void RecordAction(string action, long execMs, bool ok, string errorCode)
        {
            if (!_enabled) return;
            ActionLogRing.Record(action, execMs, ok, errorCode);
        }

        public static void NotifyStateChanged()
        {
            if (!_enabled) return;
            PostStateMsg();
        }

        private static void PostStateMsg()
        {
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
            0x28FFFFFFu, // 5 CardBorder
            0x7A1E2C44u, // 6 TileFill
            0xA52C3E5Cu, // 7 TileHover
            0xBE182438u, // 8 TilePressed
            0x2CFFFFFFu, // 9 TileBorder
            0x58FFFFFFu, // 10 TileBorderHover
            0xA4090F1Cu, // 11 WellFill
            0x22FFFFFFu, // 12 WellBorder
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
            0xD223344Fu, // 37 TabActiveFill
            0x6438BDF8u, // 38 TabActiveBorder
            0xFF273752u, // 39 MenuSel
        };

        private static readonly uint[] PalLight = new uint[]
        {
            0xCEF4F7FBu, // 0 BaseGlass
            0xD7CBD5E1u, // 1 OuterBorder
            0xFFCBD5E1u, // 2 OuterBorderOpaque / MenuBorder
            0x220F172Au, // 3 Divider
            0xDAFFFFFFu, // 4 CardFill
            0xE1CBD5E1u, // 5 CardBorder
            0xE4F8FAFCu, // 6 TileFill
            0xF5EEF4FAu, // 7 TileHover
            0xF5E2E8F0u, // 8 TilePressed
            0xE6CBD5E1u, // 9 TileBorder
            0xFF94A3B8u, // 10 TileBorderHover
            0xD6EDF2F7u, // 11 WellFill
            0xE1CBD5E1u, // 12 WellBorder
            0xE8E0F2FEu, // 13 ChipSelFill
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
            0xFFD97706u, // 26 Amber
            0xECFEF3C7u, // 27 AmberBg
            0xFFFBBF24u, // 28 AmberBorder
            0xFF0F172Au, // 29 TextPrimary / MenuText
            0xFF334155u, // 30 TextSecondary
            0xFF475569u, // 31 TextMuted / MenuMuted
            0xDCE2E8F0u, // 32 ToggleTrackOff
            0xFF94A3B8u, // 33 ToggleBorderOff
            0xFF475569u, // 34 ToggleKnobOff
            0x160F172Au, // 35 IconBtnHover
            0x7864748Bu, // 36 ScrollThumb
            0xFAFFFFFFu, // 37 TabActiveFill
            0x7A0284C7u, // 38 TabActiveBorder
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
            float maxR = Math.Min(w, h) * 0.5f;
            float rad = r > maxR ? maxR : (r < 0.5f ? 0.5f : r);
            float d = rad * 2f;
            GraphicsPath gp = new GraphicsPath();
            gp.AddArc(x, y, d, d, 180f, 90f);
            gp.AddArc(x + w - d, y, d, d, 270f, 90f);
            gp.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
            gp.AddArc(x, y + h - d, d, d, 90f, 90f);
            gp.CloseFigure();
            return gp;
        }

        public static void DrawBrandLogo(Graphics g, RectangleF rc, bool isDark)
        {
            float s = rc.Width / 38f;
            using (GraphicsPath bgPath = CreateRoundedRectPath(rc.X, rc.Y, rc.Width, rc.Height, 9f * s))
            using (LinearGradientBrush bgBr = new LinearGradientBrush(
                rc,
                Color.FromArgb(255, 22, 37, 64),
                Color.FromArgb(255, 11, 20, 38),
                LinearGradientMode.Vertical))
            using (Pen bdPen = new Pen(isDark ? Color.FromArgb(56, 255, 255, 255) : Color.FromArgb(55, 15, 23, 42), Math.Max(1f, 1.1f * s)))
            {
                g.FillPath(bgBr, bgPath);
                g.DrawPath(bdPen, bgPath);
            }

            // Inner white desktop window outline with solid top bar & two dots
            float wx = rc.X + 7.5f * s;
            float wy = rc.Y + 8.5f * s;
            float ww = 21.5f * s;
            float wh = 18.0f * s;
            float wr = 3.2f * s;
            float barH = 4.8f * s;

            using (GraphicsPath winPath = CreateRoundedRectPath(wx, wy, ww, wh, wr))
            using (Pen winPen = new Pen(ColFrame, Math.Max(1.3f, 1.6f * s)))
            {
                g.DrawPath(winPen, winPath);
            }
            using (GraphicsPath barPath = new GraphicsPath())
            {
                float d = wr * 2f;
                barPath.AddArc(wx, wy, d, d, 180f, 90f);
                barPath.AddArc(wx + ww - d, wy, d, d, 270f, 90f);
                barPath.AddLine(wx + ww, wy + barH, wx, wy + barH);
                barPath.CloseFigure();
                using (SolidBrush barBr = new SolidBrush(ColFrame))
                    g.FillPath(barBr, barPath);
            }
            using (SolidBrush dotBr = new SolidBrush(Color.FromArgb(255, 16, 28, 48)))
            {
                float dotSz = 2.0f * s;
                g.FillEllipse(dotBr, wx + 2.8f * s, wy + 1.5f * s, dotSz, dotSz);
                g.FillEllipse(dotBr, wx + 6.2f * s, wy + 1.5f * s, dotSz, dotSz);
            }

            // Cutout halo + luminous sky-blue paper-plane cursor at bottom-right
            PointF[] plane = new PointF[]
            {
                new PointF(rc.X + 31.6f * s, rc.Y + 17.6f * s),
                new PointF(rc.X + 17.2f * s, rc.Y + 23.6f * s),
                new PointF(rc.X + 23.2f * s, rc.Y + 26.0f * s),
                new PointF(rc.X + 25.8f * s, rc.Y + 32.0f * s),
            };
            using (Pen haloPen = new Pen(Color.FromArgb(255, 13, 24, 44), Math.Max(2.2f, 3.0f * s)))
            {
                haloPen.LineJoin = LineJoin.Round;
                g.DrawPolygon(haloPen, plane);
            }
            using (SolidBrush planeBr = new SolidBrush(ColIdle))
                g.FillPolygon(planeBr, plane);
            using (Pen creasePen = new Pen(Color.FromArgb(180, 12, 74, 110), Math.Max(0.8f, 0.9f * s)))
                g.DrawLine(creasePen, plane[0], plane[2]);
        }

        public static Icon RenderStateIcon(int state, int size)
        {
            int px = size < 16 ? 16 : (size > 64 ? 64 : size);
            Color accent = ColIdle;
            if (state == TrayUi.STATE_ACTIVE) accent = ColActive;
            else if (state == TrayUi.STATE_PAUSED) accent = ColPaused;
            else if (state == TrayUi.STATE_READONLY) accent = ColReadOnly;

            using (Bitmap bmp = new Bitmap(px, px, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.Clear(Color.Transparent);

                    float s = px / 16f;
                    using (GraphicsPath bgPath = CreateRoundedRectPath(0.6f * s, 0.6f * s, 14.8f * s, 14.8f * s, 3.4f * s))
                    using (SolidBrush bgBr = new SolidBrush(ColDarkBg))
                    using (Pen bdPen = new Pen(accent, Math.Max(1.1f, 1.25f * s)))
                    {
                        g.FillPath(bgBr, bgPath);
                        g.DrawPath(bdPen, bgPath);
                    }

                    if (state == TrayUi.STATE_PAUSED)
                    {
                        using (GraphicsPath inner = CreateRoundedRectPath(2.0f * s, 2.0f * s, 12.0f * s, 12.0f * s, 2.4f * s))
                        using (SolidBrush redBr = new SolidBrush(ColPaused))
                            g.FillPath(redBr, inner);
                        using (SolidBrush barBr = new SolidBrush(Color.White))
                        {
                            g.FillRectangle(barBr, 4.7f * s, 4.2f * s, 2.4f * s, 7.6f * s);
                            g.FillRectangle(barBr, 8.9f * s, 4.2f * s, 2.4f * s, 7.6f * s);
                        }
                    }
                    else
                    {
                        using (Pen framePen = new Pen(ColFrame, Math.Max(1.2f, 1.45f * s)))
                        {
                            framePen.StartCap = LineCap.Round;
                            framePen.EndCap = LineCap.Round;
                            framePen.LineJoin = LineJoin.Round;
                            PointF[] framePts = new PointF[]
                            {
                                new PointF(6.2f * s, 5.2f * s),
                                new PointF(3.3f * s, 5.2f * s),
                                new PointF(3.3f * s, 12.4f * s),
                                new PointF(11.0f * s, 12.4f * s),
                                new PointF(11.0f * s, 10.2f * s),
                            };
                            g.DrawLines(framePen, framePts);
                        }

                        PointF[] wing = new PointF[]
                        {
                            new PointF(13.5f * s, 2.6f * s),
                            new PointF(7.2f * s, 5.4f * s),
                            new PointF(9.8f * s, 7.1f * s),
                            new PointF(11.4f * s, 9.6f * s),
                        };
                        using (SolidBrush wingBr = new SolidBrush(accent))
                            g.FillPolygon(wingBr, wing);

                        if (state == TrayUi.STATE_ACTIVE || state == TrayUi.STATE_READONLY)
                        {
                            using (SolidBrush dotBg = new SolidBrush(ColDarkBg))
                            using (SolidBrush dotBr = new SolidBrush(accent))
                            {
                                g.FillEllipse(dotBg, 9.5f * s, 9.5f * s, 5.5f * s, 5.5f * s);
                                g.FillEllipse(dotBr, 10.4f * s, 10.4f * s, 3.7f * s, 3.7f * s);
                            }
                        }
                    }
                }
                return CreateOwnedIconFromBitmap(bmp);
            }
        }
    }

    internal static class McpConfigBuilder
    {
        public static readonly string[] ClientKeys = new string[]
        {
            "claude_code", "codex", "claude_desktop", "cursor", "windsurf", "antigravity"
        };

        public static readonly string[] ClientLabels = new string[]
        {
            "Claude Code", "Codex CLI", "Claude Desktop", "Cursor", "Windsurf", "Antigravity"
        };

        public static readonly string[] Profiles = new string[] { "core", "realtime", "full" };

        private static List<string> BuildUvxArgs(string profile, int port)
        {
            List<string> args = new List<string>();
            args.Add("--from");
            args.Add("skydesk");
            args.Add("skydesk-mcp");
            args.Add("--local");
            args.Add("--auto-init");
            if (!string.IsNullOrEmpty(profile) && profile != "full")
            {
                args.Add("--profile");
                args.Add(profile);
            }
            if (port != 18799)
            {
                args.Add("--gui-port");
                args.Add(port.ToString(CultureInfo.InvariantCulture));
            }
            return args;
        }

        public static string GetClientPathHint(string clientKey)
        {
            switch (clientKey)
            {
                case "claude_code": return "Run in PowerShell / Terminal";
                case "codex": return "%USERPROFILE%\\.codex\\config.toml";
                case "claude_desktop": return "%APPDATA%\\Claude\\claude_desktop_config.json";
                case "cursor": return "%USERPROFILE%\\.cursor\\mcp.json";
                case "windsurf": return "%USERPROFILE%\\.codeium\\windsurf\\mcp_config.json";
                case "antigravity": return "%USERPROFILE%\\.gemini\\config\\mcp_config.json";
                default: return "";
            }
        }

        public static string BuildSnippet(string clientKey, string profile, int port)
        {
            List<string> args = BuildUvxArgs(profile, port);
            if (clientKey == "claude_code")
            {
                return "claude mcp add skydesk -- uvx " + string.Join(" ", args.ToArray());
            }
            if (clientKey == "codex")
            {
                StringBuilder toml = new StringBuilder();
                toml.AppendLine("[mcp_servers.skydesk]");
                toml.AppendLine("command = \"uvx\"");
                toml.Append("args = [");
                for (int i = 0; i < args.Count; i++)
                {
                    if (i > 0) toml.Append(", ");
                    toml.Append('"').Append(args[i]).Append('"');
                }
                toml.Append(']');
                return toml.ToString();
            }
            StringBuilder json = new StringBuilder();
            json.AppendLine("{");
            json.AppendLine("  \"mcpServers\": {");
            json.AppendLine("    \"skydesk\": {");
            json.AppendLine("      \"command\": \"uvx\",");
            json.Append("      \"args\": [");
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) json.Append(", ");
                json.Append('"').Append(args[i]).Append('"');
            }
            json.AppendLine("]");
            json.AppendLine("    }");
            json.AppendLine("  }");
            json.Append('}');
            return json.ToString();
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

        public TrayMessageWindow(TrayContext owner, int port)
        {
            _owner = owner;
            CreateParams cp = new CreateParams();
            cp.Caption = "SkyDeskTrayMsg_" + port;
            CreateHandle(cp);
        }

        protected override void WndProc(ref Message m)
        {
            uint msg = unchecked((uint)m.Msg);
            if (msg == TrayUi.WM_TRAY_STATE) { _owner.OnStateMessage(); return; }
            if (msg == TrayUi.WM_TRAY_SHOW) { _owner.ShowPanel(); return; }
            if (msg == TrayUi.WM_TRAY_QUIT) { _owner.ShutdownOnUiThread(); return; }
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
        private readonly ToolStripMenuItem _miStatus;
        private readonly System.Windows.Forms.Timer _idleRevertTimer;
        private ControlPanelForm _panel;
        private int _lastVisualState = -1;
        private bool _shutDown = false;
        private string _selectedProfile = "core";
        private bool _isDarkTheme;

        public string SelectedProfile
        {
            get { return _selectedProfile; }
            set { _selectedProfile = value; }
        }

        public bool IsDarkTheme
        {
            get { return _isDarkTheme; }
            set
            {
                _isDarkTheme = value;
                ApplyMenuTheme();
            }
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
                miOpen.Click += delegate(object sender, EventArgs e) { ShowPanel(); };

                _miPause = new ToolStripMenuItem("Pause Agent");
                _miPause.Click += delegate(object sender, EventArgs e)
                {
                    Program.SetUiPaused(!Program.IsUiPaused, false);
                    SyncVisualState();
                    if (_panel != null && !_panel.IsDisposed) _panel.RefreshImmediate();
                };

                _miReadOnly = new ToolStripMenuItem("Read-Only Mode");
                _miReadOnly.Click += delegate(object sender, EventArgs e)
                {
                    Program.SetUiReadOnly(!Program.IsUiReadOnly);
                    SyncVisualState();
                    if (_panel != null && !_panel.IsDisposed) _panel.RefreshImmediate();
                };

                ToolStripMenuItem miCopy = new ToolStripMenuItem("Copy MCP Config");
                for (int i = 0; i < McpConfigBuilder.ClientKeys.Length; i++)
                {
                    string cKey = McpConfigBuilder.ClientKeys[i];
                    ToolStripMenuItem sub = new ToolStripMenuItem(McpConfigBuilder.ClientLabels[i]);
                    sub.Click += delegate(object sender, EventArgs e)
                    {
                        string snip = McpConfigBuilder.BuildSnippet(cKey, _selectedProfile, _port);
                        TrayUi.CopyToClipboardSafe(snip);
                    };
                    miCopy.DropDownItems.Add(sub);
                }

                _miStatus = new ToolStripMenuItem("127.0.0.1:" + _port + " | Active");
                _miStatus.Enabled = false;

                ToolStripMenuItem miQuit = new ToolStripMenuItem("Quit Server");
                miQuit.Click += delegate(object sender, EventArgs e) { RequestQuit(); };

                _menu.Items.Add(miOpen);
                _menu.Items.Add(new ToolStripSeparator());
                _menu.Items.Add(_miPause);
                _menu.Items.Add(_miReadOnly);
                _menu.Items.Add(miCopy);
                _menu.Items.Add(new ToolStripSeparator());
                _menu.Items.Add(_miStatus);
                _menu.Items.Add(miQuit);
                _menu.Opening += delegate(object sender, System.ComponentModel.CancelEventArgs e) { SyncMenuLabels(); };

                _notifyIcon = new NotifyIcon();
                _notifyIcon.ContextMenuStrip = _menu;
                _notifyIcon.MouseClick += delegate(object sender, MouseEventArgs e)
                {
                    if (e.Button == MouseButtons.Left) TogglePanel();
                };
                _notifyIcon.DoubleClick += delegate(object sender, EventArgs e) { ShowPanel(); };

                _idleRevertTimer = new System.Windows.Forms.Timer();
                _idleRevertTimer.Interval = TrayUi.ACTIVE_HOLD_MS;
                _idleRevertTimer.Tick += delegate(object sender, EventArgs e) { OnIdleRevertTick(); };
            }
            catch
            {
                ShutdownOnUiThread();
                throw;
            }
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

        protected override void Dispose(bool disposing)
        {
            if (disposing) ShutdownOnUiThread();
            base.Dispose(disposing);
        }

        private string GetStateLabel(int st)
        {
            if (st == TrayUi.STATE_PAUSED) return "PAUSED";
            if (st == TrayUi.STATE_READONLY) return "READ-ONLY";
            if (st == TrayUi.STATE_ACTIVE) return "ACTIVE";
            return "ACTIVE";
        }

        private void SyncMenuLabels()
        {
            _miPause.Text = Program.IsUiPaused ? "Resume Agent" : "Pause Agent";
            _miReadOnly.Checked = Program.IsUiReadOnly;
            int st = TrayUi.GetVisualState();
            _miStatus.Text = "127.0.0.1:" + _port + " | " + GetStateLabel(st);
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
                string tip = "SkyDesk " + Program.AppVersion + " | :" + _port + " | " + GetStateLabel(st);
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
                TrayUi.ResetActiveNotifyFlag();
            }
        }

        private void OnIdleRevertTick()
        {
            if (_shutDown) { _idleRevertTimer.Stop(); return; }
            int st = TrayUi.GetVisualState();
            if (st != TrayUi.STATE_ACTIVE)
            {
                _idleRevertTimer.Stop();
                TrayUi.ResetActiveNotifyFlag();
                SyncVisualState();
                if (_panel != null && !_panel.IsDisposed) _panel.RefreshImmediate();
            }
        }

        public void TogglePanel()
        {
            if (_shutDown) return;
            if (_panel != null && !_panel.IsDisposed && _panel.Visible)
            {
                _panel.Close();
                return;
            }
            ShowPanel();
        }

        public void ShowPanel()
        {
            if (_shutDown) return;
            if (_panel == null || _panel.IsDisposed)
            {
                _panel = new ControlPanelForm(this, _port, _allowCapture, _windowIcon);
                _panel.FormClosed += delegate(object sender, FormClosedEventArgs e)
                {
                    ControlPanelForm closed = sender as ControlPanelForm;
                    if (object.ReferenceEquals(_panel, closed)) _panel = null;
                    TrayUi.SetPanelHwnd(IntPtr.Zero);
                    if (closed != null && !closed.IsDisposed) closed.Dispose();
                };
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
            TrayUi.SetPanelHwnd(IntPtr.Zero);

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
        private const int HIT_THEME = 2;
        private const int HIT_CLOSE = 3;
        private const int HIT_TAB_0 = 4;
        private const int HIT_TAB_1 = 5;
        private const int HIT_PAUSE = 6;
        private const int HIT_READONLY = 7;
        private const int HIT_PROF_BASE = 10;    // 10..12
        private const int HIT_CLIENT_BASE = 20;  // 20..25
        private const int HIT_COPY_MCP = 30;
        private const int HIT_COPY_LOG = 31;
        private const int HIT_CLEAR_LOG = 32;
        private const int HIT_QUIT = 33;

        private const int FEED_VISIBLE_ROWS = 5;
        private const int SPARK_MAX_POINTS = 24;

        private const int F_TITLE = 0;
        private const int F_STAT = 1;
        private const int F_SECTION = 2;
        private const int F_BOLD = 3;
        private const int F_REG = 4;
        private const int F_SMALL = 5;
        private const int F_MONO = 6;
        private const int F_MONO_SM = 7;

        private static readonly string FontDisplayFamily;
        private static readonly bool FontDisplayIsSemibold;
        private static readonly string FontSemiFamily;
        private static readonly bool FontSemiIsSemibold;
        private static readonly string FontTextFamily;
        private static readonly string FontMonoFamily;
        private static readonly float[] FontPx = new float[] { 19.5f, 16.0f, 13.2f, 12.0f, 12.0f, 10.8f, 11.5f, 10.6f };
        private static readonly float[] FontMinPx = new float[] { 14f, 12f, 11f, 10f, 10f, 9.5f, 9.5f, 9.0f };
        private static readonly string[] StatLabels = new string[] { "Actions", "Clicks", "Keys", "Avg Speed" };
        private static readonly string[] BridgeKeys = new string[] { "Endpoint", "PID", "RAM", "Privilege", "Session" };

        static ControlPanelForm()
        {
            FontDisplayFamily = ResolveFontFamily(new string[] { "Segoe UI Variable Display Semibold", "Segoe UI Semibold", "Segoe UI Variable Display", "Segoe UI" }, "Segoe UI");
            FontDisplayIsSemibold = (FontDisplayFamily.IndexOf("Semibold", StringComparison.OrdinalIgnoreCase) >= 0);
            FontSemiFamily = ResolveFontFamily(new string[] { "Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI Variable Text", "Segoe UI" }, "Segoe UI");
            FontSemiIsSemibold = (FontSemiFamily.IndexOf("Semibold", StringComparison.OrdinalIgnoreCase) >= 0);
            FontTextFamily = ResolveFontFamily(new string[] { "Segoe UI Variable Text", "Segoe UI" }, "Segoe UI");
            FontMonoFamily = ResolveFontFamily(new string[] { "Cascadia Mono", "Consolas" }, "Consolas");
        }

        private static string ResolveFontFamily(string[] candidates, string fallback)
        {
            try
            {
                using (InstalledFontCollection ifc = new InstalledFontCollection())
                {
                    FontFamily[] fams = ifc.Families;
                    for (int c = 0; c < candidates.Length; c++)
                    {
                        for (int i = 0; i < fams.Length; i++)
                        {
                            if (string.Equals(fams[i].Name, candidates[c], StringComparison.OrdinalIgnoreCase))
                                return fams[i].Name;
                        }
                    }
                }
            }
            catch (Exception) { }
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

        private readonly Font[] _fonts = new Font[8];
        private readonly DibSurface _surface = new DibSurface();
        private Region _win10Region;

        // Hit-tested scaled layout rects
        private Rectangle _rcHeader, _rcTheme, _rcClose, _rcQuit;
        private readonly Rectangle[] _rcTabs = new Rectangle[2];
        private Rectangle _rcPause, _rcReadOnly, _rcCopyLog, _rcClearLog;
        private readonly Rectangle[] _rcProfs = new Rectangle[3];
        private readonly Rectangle[] _rcClients = new Rectangle[6];
        private Rectangle _rcCopyMcp;

        private readonly System.Windows.Forms.Timer _refreshTimer;
        private readonly List<ActionLogEntry> _entries = new List<ActionLogEntry>(44);
        private readonly int[] _sparkBuf = new int[SPARK_MAX_POINTS];
        private int _activeTab = 0; // 0 = Overview, 1 = Connect
        private string _selectedClient = "cursor";
        private long _lastSeenSeq = -1L;
        private long _lastSeenCleared = -1L;
        private int _tickCount = 0;
        private int _feedScroll = 0;
        private int _hoverId = HIT_NONE;
        private int _pressedId = HIT_NONE;

        private long _copyMcpFeedbackUntil = 0L;
        private bool _copyMcpOk = true;
        private string _copyMcpHintText = "";
        private long _copyLogFeedbackUntil = 0L;
        private string _uptimeText = "Uptime 0m 00s";
        private string _ramText = "0.0 MB";
        private bool _isLocked = false;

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
            MinimizeBox = true;
            ShowInTaskbar = true;
            StartPosition = FormStartPosition.Manual;
            KeyPreview = true;
            BackColor = Color.Black;
            Text = "SkyDesk Control Panel";
            if (winIcon != null) Icon = winIcon;

            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.OptimizedDoubleBuffer, false);

            KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) { e.Handled = true; Close(); }
            };

            _refreshTimer = new System.Windows.Forms.Timer();
            _refreshTimer.Interval = 350;
            _refreshTimer.Tick += delegate(object sender, EventArgs e) { OnRefreshTick(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                if (!_isWin11)
                {
                    cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW for crisp Win10 fallback
                }
                return cp;
            }
        }

        private static uint GetWindowDpiSafe(IntPtr hwnd)
        {
            try
            {
                uint d = Win32.GetDpiForWindow(hwnd);
                if (d >= 72u && d <= 480u) return d;
            }
            catch (Exception) { }
            try
            {
                IntPtr hm = Win32.MonitorFromWindow(hwnd, 2u /* MONITOR_DEFAULTTONEAREST */);
                if (hm != IntPtr.Zero)
                {
                    uint dx, dy;
                    if (Win32.GetDpiForMonitor(hm, 0, out dx, out dy) == 0 && dx >= 72u && dx <= 480u) return dx;
                }
            }
            catch (Exception) { }
            return 96u;
        }

        private static uint GetTargetMonitorDpiSafe(IntPtr hwnd, out IntPtr targetMonitor)
        {
            targetMonitor = IntPtr.Zero;
            try
            {
                Win32.EnsureThreadDpiAware();
                Win32.POINT pt;
                if (Win32.GetCursorPos(out pt))
                {
                    targetMonitor = Win32.MonitorFromPoint(pt, 2u /* MONITOR_DEFAULTTONEAREST */);
                    if (targetMonitor != IntPtr.Zero)
                    {
                        uint dx, dy;
                        if (Win32.GetDpiForMonitor(targetMonitor, 0, out dx, out dy) == 0 && dx >= 72u && dx <= 480u)
                            return dx;
                    }
                }
            }
            catch (Exception) { }
            return GetWindowDpiSafe(hwnd);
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

            if (!_isWin11)
            {
                _backdropActive = false;
                return;
            }

            try
            {
                int round = 2; // DWMWCP_ROUND
                Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, 4);

                int borderCol = t.DwmBorderColorRef;
                Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_BORDER_COLOR, ref borderCol, 4);

                if (_osBuild >= 22621u)
                {
                    Win32.MARGINS margins = new Win32.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                    int hrExt = Win32.DwmExtendFrameIntoClientArea(Handle, ref margins);
                    int acrylic = 3; // DWMSBT_TRANSIENTWINDOW (Acrylic)
                    int hrBd = Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref acrylic, 4);
                    if (hrBd != 0)
                    {
                        int mica = 2; // DWMSBT_MAINWINDOW (Mica fallback)
                        hrBd = Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref mica, 4);
                    }
                    _backdropActive = (hrExt == 0 && hrBd == 0);
                }
                else
                {
                    _backdropActive = false;
                }
            }
            catch (Exception)
            {
                _backdropActive = false;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            TrayUi.SetPanelHwnd(Handle);
            ApplyDwmAttributes();

            if (!_allowCapture)
            {
                try { Win32.SetWindowDisplayAffinity(Handle, TrayUi.WDA_EXCLUDEFROMCAPTURE); }
                catch (Exception) { }
            }

            IntPtr targetMon;
            uint dpi = GetTargetMonitorDpiSafe(Handle, out targetMon);
            ApplyDpiLayout(dpi / 96.0f);
            _suppressDpiReposition = true;
            try { PositionNearTray(targetMon); }
            finally { _suppressDpiReposition = false; }
            RefreshImmediate();
            _refreshTimer.Start();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            TrayUi.SetPanelHwnd(IntPtr.Zero);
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
                    if (_suppressDpiReposition && Math.Abs(newScale - _scale) < 0.01f)
                        return;
                    Win32.RECT r = (Win32.RECT)Marshal.PtrToStructure(m.LParam, typeof(Win32.RECT));
                    ApplyDpiLayout(newScale);
                    Win32.SetWindowPos(Handle, IntPtr.Zero, r.Left, r.Top, Width, Height, 0x0014u /* SWP_NOZORDER | SWP_NOACTIVATE */);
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
            Region oldRgn = _win10Region;
            if (_isWin11)
            {
                if (Region != null) Region = null;
                _win10Region = null;
            }
            else
            {
                using (GraphicsPath gp = TrayIconRenderer.CreateRoundedRectPath(0f, 0f, ClientSize.Width, ClientSize.Height, S(12)))
                {
                    _win10Region = new Region(gp);
                }
                Region = _win10Region;
            }
            if (oldRgn != null && !object.ReferenceEquals(oldRgn, _win10Region))
                oldRgn.Dispose();
        }

        private void ApplyDpiLayout(float scale)
        {
            _scale = scale < 0.75f ? 0.75f : (scale > 3.5f ? 3.5f : scale);
            Font[] oldFonts = new Font[_fonts.Length];
            for (int i = 0; i < _fonts.Length; i++) oldFonts[i] = _fonts[i];

            SuspendLayout();
            try
            {
                FontStyle ds = FontDisplayIsSemibold ? FontStyle.Regular : FontStyle.Bold;
                FontStyle ss = FontSemiIsSemibold ? FontStyle.Regular : FontStyle.Bold;
                string[] fams = new string[] { FontDisplayFamily, FontDisplayFamily, FontSemiFamily, FontSemiFamily, FontTextFamily, FontTextFamily, FontMonoFamily, FontMonoFamily };
                FontStyle[] sts = new FontStyle[] { ds, ds, ss, ss, FontStyle.Regular, FontStyle.Regular, FontStyle.Regular, FontStyle.Regular };
                for (int i = 0; i < 8; i++)
                    _fonts[i] = new Font(fams[i], Math.Max(FontMinPx[i], FontPx[i] * _scale), sts[i], GraphicsUnit.Pixel);

                ClientSize = new Size(S(440), S(590));
                UpdateWin10Region();

                // Hit-tested rects only; static draw-only rects computed cleanly via R()
                _rcHeader = R(0, 0, 440, 66);
                _rcTheme = R(362, 19, 28, 28);
                _rcClose = R(396, 19, 28, 28);
                _rcTabs[0] = R(21, 79, 199, 28);
                _rcTabs[1] = R(220, 79, 199, 28);
                _rcPause = R(18, 122, 196, 46);
                _rcReadOnly = R(226, 122, 196, 46);
                _rcCopyLog = R(294, 379, 54, 24);
                _rcClearLog = R(354, 379, 52, 24);

                int[] pOff = new int[] { 0, 56, 130 };
                int[] pWid = new int[] { 56, 74, 54 };
                for (int i = 0; i < 3; i++) _rcProfs[i] = R(222 + pOff[i], 134, pWid[i], 26);
                for (int i = 0; i < 6; i++) _rcClients[i] = R(34 + (i % 3) * 127, 172 + (i / 3) * 44, 117, 34);
                _rcCopyMcp = R(302, 268, 104, 36);
                _rcQuit = R(368, 554, 54, 26);
            }
            finally
            {
                ResumeLayout(true);
                for (int i = 0; i < oldFonts.Length; i++)
                {
                    if (oldFonts[i] != null && !object.ReferenceEquals(oldFonts[i], _fonts[i]))
                        oldFonts[i].Dispose();
                }
            }
            Invalidate();
        }

        private void PositionNearTray(IntPtr targetMon)
        {
            Win32.EnsureThreadDpiAware();
            IntPtr hm = targetMon;
            if (hm == IntPtr.Zero)
            {
                Win32.POINT pt;
                if (!Win32.GetCursorPos(out pt)) { pt.X = 0; pt.Y = 0; }
                hm = Win32.MonitorFromPoint(pt, 2u /* MONITOR_DEFAULTTONEAREST */);
            }
            if (hm == IntPtr.Zero) return;
            Win32.MONITORINFOEX mi = new Win32.MONITORINFOEX();
            mi.cbSize = (uint)Marshal.SizeOf(typeof(Win32.MONITORINFOEX));
            if (!Win32.GetMonitorInfo(hm, ref mi)) return;

            int margin = S(14);
            int x = mi.rcWork.Right - Width - margin;
            int y = mi.rcWork.Bottom - Height - margin;
            if (x < mi.rcWork.Left + margin) x = mi.rcWork.Left + margin;
            if (y < mi.rcWork.Top + margin) y = mi.rcWork.Top + margin;
            Location = new Point(x, y);
        }

        private int HitTest(Point pt)
        {
            if (_rcClose.Contains(pt)) return HIT_CLOSE;
            if (_rcTheme.Contains(pt)) return HIT_THEME;
            if (_rcHeader.Contains(pt)) return HIT_HEADER;
            if (_rcTabs[0].Contains(pt)) return HIT_TAB_0;
            if (_rcTabs[1].Contains(pt)) return HIT_TAB_1;
            if (_rcQuit.Contains(pt)) return HIT_QUIT;

            if (_activeTab == 0)
            {
                if (_rcPause.Contains(pt)) return HIT_PAUSE;
                if (_rcReadOnly.Contains(pt)) return HIT_READONLY;
                if (_rcCopyLog.Contains(pt)) return HIT_COPY_LOG;
                if (_rcClearLog.Contains(pt)) return HIT_CLEAR_LOG;
            }
            else
            {
                for (int i = 0; i < 3; i++)
                    if (_rcProfs[i].Contains(pt)) return HIT_PROF_BASE + i;
                for (int i = 0; i < 6; i++)
                    if (_rcClients[i].Contains(pt)) return HIT_CLIENT_BASE + i;
                if (_rcCopyMcp.Contains(pt)) return HIT_COPY_MCP;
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
                Cursor = (hit > HIT_HEADER) ? Cursors.Hand : Cursors.Default;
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
            if (hit != HIT_NONE)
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
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_activeTab != 0) return;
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
            if (hit == HIT_THEME)
            {
                _ctx.IsDarkTheme = !_ctx.IsDarkTheme;
                ApplyDwmAttributes();
                Invalidate();
                return;
            }
            if (hit == HIT_TAB_0 || hit == HIT_TAB_1)
            {
                int nextTab = (hit == HIT_TAB_0) ? 0 : 1;
                if (_activeTab != nextTab)
                {
                    _activeTab = nextTab;
                    if (_activeTab == 1) RefreshSlowMetrics();
                    else RefreshUptime();
                    Invalidate();
                }
                return;
            }
            if (hit == HIT_PAUSE)
            {
                Program.SetUiPaused(!Program.IsUiPaused, false);
                _ctx.SyncVisualState();
                RefreshImmediate();
                return;
            }
            if (hit == HIT_READONLY)
            {
                Program.SetUiReadOnly(!Program.IsUiReadOnly);
                _ctx.SyncVisualState();
                RefreshImmediate();
                return;
            }
            if (hit >= HIT_PROF_BASE && hit < HIT_PROF_BASE + 3)
            {
                _ctx.SelectedProfile = McpConfigBuilder.Profiles[hit - HIT_PROF_BASE];
                _copyMcpFeedbackUntil = 0L;
                return;
            }
            if (hit >= HIT_CLIENT_BASE && hit < HIT_CLIENT_BASE + 6)
            {
                _selectedClient = McpConfigBuilder.ClientKeys[hit - HIT_CLIENT_BASE];
                _copyMcpFeedbackUntil = 0L;
                return;
            }
            if (hit == HIT_COPY_MCP) { OnCopyMcpClick(); return; }
            if (hit == HIT_COPY_LOG) { OnCopyLogClick(); return; }
            if (hit == HIT_CLEAR_LOG)
            {
                ActionLogRing.Clear();
                _feedScroll = 0;
                RefreshFeed(true);
                return;
            }
            if (hit == HIT_QUIT) { _ctx.RequestQuit(); }
        }

        private void OnCopyMcpClick()
        {
            string snip = McpConfigBuilder.BuildSnippet(_selectedClient, _ctx.SelectedProfile, _port);
            bool ok = TrayUi.CopyToClipboardSafe(snip);
            string label = _selectedClient;
            for (int i = 0; i < McpConfigBuilder.ClientKeys.Length; i++)
                if (McpConfigBuilder.ClientKeys[i] == _selectedClient) { label = McpConfigBuilder.ClientLabels[i]; break; }
            _copyMcpOk = ok;
            _copyMcpHintText = ok ? ("Copied! " + label + " (" + _ctx.SelectedProfile + ")") : "Clipboard busy, retry";
            _copyMcpFeedbackUntil = DateTime.UtcNow.Ticks + 2200L * TimeSpan.TicksPerMillisecond;
        }

        private void OnCopyLogClick()
        {
            string text = ActionLogRing.FormatEntries(_entries);
            if (string.IsNullOrEmpty(text)) return;
            if (TrayUi.CopyToClipboardSafe(text))
                _copyLogFeedbackUntil = DateTime.UtcNow.Ticks + 1800L * TimeSpan.TicksPerMillisecond;
        }

        public void RefreshImmediate()
        {
            RefreshUptime();
            RefreshSlowMetrics();
            RefreshFeed(false);
            Invalidate();
        }

        private void OnRefreshTick()
        {
            _tickCount++;
            bool dirty = false;
            if ((_tickCount % 3) == 0)
            {
                if (_activeTab == 0)
                {
                    string prevUp = _uptimeText;
                    RefreshUptime();
                    if (prevUp != _uptimeText) dirty = true;
                }
                else
                {
                    string prevRam = _ramText;
                    bool prevLock = _isLocked;
                    RefreshSlowMetrics();
                    if (prevRam != _ramText || prevLock != _isLocked) dirty = true;
                }
            }
            if (RefreshFeed(false)) dirty = true;
            long now = DateTime.UtcNow.Ticks;
            if (_copyMcpFeedbackUntil > 0L && now >= _copyMcpFeedbackUntil) { _copyMcpFeedbackUntil = 0L; dirty = true; }
            if (_copyLogFeedbackUntil > 0L && now >= _copyLogFeedbackUntil) { _copyLogFeedbackUntil = 0L; dirty = true; }
            if (dirty || TrayUi.InFlightOps > 0) Invalidate();
        }

        private void RefreshUptime()
        {
            long sec = (DateTime.UtcNow.Ticks - ActionLogRing.StartUtcTicks) / TimeSpan.TicksPerSecond;
            if (sec < 0L) sec = 0L;
            long d = sec / 86400L;
            long h = (sec % 86400L) / 3600L;
            long m = (sec % 3600L) / 60L;
            long s = sec % 60L;
            if (d > 0L)
                _uptimeText = string.Format(CultureInfo.InvariantCulture, "Uptime {0}d {1}h {2}m", d, h, m);
            else if (h > 0L)
                _uptimeText = string.Format(CultureInfo.InvariantCulture, "Uptime {0}h {1}m", h, m);
            else
                _uptimeText = string.Format(CultureInfo.InvariantCulture, "Uptime {0}m {1:00}s", m, s);
        }

        private void RefreshSlowMetrics()
        {
            _ramText = Win32.GetSelfRamMb().ToString("0.0", CultureInfo.InvariantCulture) + " MB";
            _isLocked = Program.IsDesktopLockedSafe();
        }

        private bool RefreshFeed(bool force)
        {
            long curSeq = ActionLogRing.WriteSeq;
            long curCleared = ActionLogRing.ClearedSeq;
            if (!force && curSeq == _lastSeenSeq && curCleared == _lastSeenCleared) return false;
            long snapSeq, snapCleared;
            ActionLogRing.Snapshot(_entries, 40, out snapSeq, out snapCleared);
            _lastSeenSeq = snapSeq;
            _lastSeenCleared = snapCleared;
            int maxScroll = Math.Max(0, _entries.Count - FEED_VISIBLE_ROWS);
            if (_feedScroll > maxScroll) _feedScroll = maxScroll;
            return true;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // Handled atomically in OnPaint via 32bpp premultiplied DIBSurface BitBlt
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w <= 0 || h <= 0 || _fonts[F_TITLE] == null) return;

            _surface.Ensure(w, h);
            using (Bitmap bmp = new Bitmap(w, h, _surface.Stride, PixelFormat.Format32bppPArgb, _surface.Bits))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(0, 0, 0, 0));
                PaintScene(g, w, h);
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

        private static void FillRoundRect(Graphics g, RectangleF rc, float r, Color fill, Color border, float borderW)
        {
            using (GraphicsPath gp = TrayIconRenderer.CreateRoundedRectPath(rc.X, rc.Y, rc.Width, rc.Height, r))
            {
                if (fill.A > 0)
                {
                    using (SolidBrush br = new SolidBrush(fill))
                        g.FillPath(br, gp);
                }
                if (border.A > 0 && borderW > 0f)
                {
                    using (Pen pen = new Pen(border, borderW))
                        g.DrawPath(pen, gp);
                }
            }
        }

        private static void DrawText(Graphics g, string text, Font font, Color col, RectangleF rc, StringAlignment align, bool ellipsis)
        {
            if (string.IsNullOrEmpty(text) || font == null) return;
            using (SolidBrush br = new SolidBrush(col))
            using (StringFormat sf = new StringFormat(StringFormatFlags.NoWrap))
            {
                sf.Alignment = align;
                sf.LineAlignment = StringAlignment.Center;
                sf.Trimming = ellipsis ? StringTrimming.EllipsisCharacter : StringTrimming.None;
                sf.HotkeyPrefix = HotkeyPrefix.None;
                g.DrawString(text, font, br, rc, sf);
            }
        }

        private void Box(Graphics g, RectangleF rc, float r, Color fill, Color border)
        {
            FillRoundRect(g, rc, r * _scale, fill, border, 1f);
        }

        private void Txt(Graphics g, string text, int fi, Color col, RectangleF rc, int al)
        {
            DrawText(g, text, _fonts[fi], col, rc, (StringAlignment)(al & 3), (al & 4) != 0);
        }

        private void Card(Graphics g, int y, int h, string title, TrayTheme t, bool glass)
        {
            Box(g, R(18, y, 404, h), 12f, t.Surf(4, glass), t[5]);
            Txt(g, title, F_SECTION, t[29], R(34, y + 11, 182, 24), 0);
        }

        private static void DrawLine(Graphics g, Color col, float w, float x1, float y1, float x2, float y2)
        {
            using (Pen pen = new Pen(col, w)) g.DrawLine(pen, x1, y1, x2, y2);
        }

        private static void FillDot(Graphics g, Color col, float cx, float cy, float r)
        {
            using (SolidBrush br = new SolidBrush(col)) g.FillEllipse(br, cx - r, cy - r, r * 2f, r * 2f);
        }

        private static float MeasureW(Graphics g, string txt, Font font)
        {
            using (StringFormat mf = new StringFormat(StringFormat.GenericTypographic))
                return g.MeasureString(txt, font, 200, mf).Width;
        }

        private void PaintScene(Graphics g, int w, int h)
        {
            TrayTheme t = TrayTheme.ForMode(_ctx.IsDarkTheme);
            bool glass = _isWin11 && _backdropActive;
            float s = _scale;
            long now = DateTime.UtcNow.Ticks;

            // 0. Base window surface
            if (_isWin11)
            {
                using (SolidBrush baseBr = new SolidBrush(t.Surf(0, glass)))
                    g.FillRectangle(baseBr, 0, 0, w, h);
                Box(g, new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 8f, Color.Transparent, t[1]);
            }
            else
            {
                FillRoundRect(g, new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 12f * s, t.Opaque(0), t[2], 1.2f);
            }

            // 1. Clean Header: Logo + Title + Version + Status Pill + Theme Toggle + Close X
            TrayIconRenderer.DrawBrandLogo(g, R(18, 14, 38, 38), t.IsDark);
            Txt(g, "SkyDesk", F_TITLE, t[29], R(68, 12, 150, 24), 0);
            Txt(g, "v" + Program.AppVersion, F_SMALL, t[31], R(69, 37, 110, 16), 0);

            DrawStatusPill(g, t, s);
            DrawThemeToggleButton(g, t, s);
            DrawCloseButton(g, t, s);
            DrawLine(g, t[3], 1f, 1f, S(66), w - 1f, S(66));

            // 2. Full-width 2-Tab Segmented Switcher
            DrawTabSwitcher(g, t, s, glass);

            // 3. Active Tab Content
            if (_activeTab == 0)
            {
                DrawPauseTile(g, t, s);
                DrawReadOnlyTile(g, t, s);
                DrawSessionStats(g, t, s, glass);
                DrawRunHistoryCard(g, t, s, glass, now);
            }
            else
            {
                DrawMcpConfigCard(g, t, s, glass, now);
                DrawBridgeDetails(g, t, s, glass);
            }

            // 4. Minimal Shared Footer
            Txt(g, "Kill-switch: Ctrl+Alt+Pause", F_SMALL, t[31], R(18, 554, 300, 26), 0);
            bool quitHov = (_hoverId == HIT_QUIT);
            Box(g, _rcQuit, 6f, quitHov ? t[22] : t[6], quitHov ? t[23] : t[9]);
            Txt(g, "Quit", F_SMALL, quitHov ? t[21] : t[30], _rcQuit, 1);
        }

        private void DrawTabSwitcher(Graphics g, TrayTheme t, float s, bool glass)
        {
            Box(g, R(18, 76, 404, 34), 9f, t.Surf(11, glass), t[12]);
            for (int i = 0; i < 2; i++)
            {
                bool active = (_activeTab == i);
                bool hov = (_hoverId == (i == 0 ? HIT_TAB_0 : HIT_TAB_1));
                Rectangle rc = _rcTabs[i];
                if (active)
                {
                    Box(g, rc, 7f, t[37], t[38]);
                    float indW = 28f * s, indH = Math.Max(2f, 2.2f * s);
                    FillRoundRect(g, new RectangleF(rc.X + (rc.Width - indW) * 0.5f, rc.Bottom - indH - 1.5f * s, indW, indH), indH * 0.5f, t[15], Color.Transparent, 0f);
                }
                else if (hov)
                {
                    Box(g, rc, 7f, t[35], Color.Transparent);
                }
                RectangleF tRc = active ? new RectangleF(rc.X, rc.Y - 1.2f * s, rc.Width, rc.Height) : (RectangleF)rc;
                Txt(g, i == 0 ? "Overview" : "Connect", active ? F_BOLD : F_REG, (active || hov) ? t[29] : t[31], tRc, 1);
            }
        }

        private void DrawSessionStats(Graphics g, TrayTheme t, float s, bool glass)
        {
            Card(g, 180, 178, "Session Stats", t, glass);
            Txt(g, _uptimeText, F_MONO_SM, t[31], R(210, 191, 196, 22), 2);

            long actions, clicks, keys, avgMs;
            int runCount;
            ActionLogRing.GetStats(out actions, out clicks, out keys, out avgMs, out runCount);

            string[] vals = new string[]
            {
                actions.ToString(CultureInfo.InvariantCulture),
                clicks.ToString(CultureInfo.InvariantCulture),
                keys.ToString(CultureInfo.InvariantCulture),
                avgMs >= 0L ? (avgMs.ToString(CultureInfo.InvariantCulture) + "ms") : "--"
            };
            for (int i = 0; i < 4; i++)
            {
                Rectangle tr = R(34 + i * 95, 218, 87, 52);
                Box(g, tr, 8f, t[6], t[9]);
                Txt(g, vals[i], F_STAT, (i == 3 && avgMs >= 0L) ? t[15] : t[29], new RectangleF(tr.X + 4f * s, tr.Y + 6f * s, tr.Width - 8f * s, 24f * s), 5);
                Txt(g, StatLabels[i], F_SMALL, t[31], new RectangleF(tr.X + 4f * s, tr.Y + 31f * s, tr.Width - 8f * s, 16f * s), 1);
            }

            DrawLatencySparkline(g, t, s, glass);
        }

        private void DrawLatencySparkline(Graphics g, TrayTheme t, float s, bool glass)
        {
            Rectangle well = R(34, 280, 372, 66);
            Box(g, well, 8f, t.Surf(11, glass), t[12]);

            int count = 0;
            for (int i = 0; i < _entries.Count && count < SPARK_MAX_POINTS; i++)
                if (!ActionLogRing.IsMetaAction(_entries[i].Action)) _sparkBuf[count++] = _entries[i].ExecMs;
            for (int l = 0, r = count - 1; l < r; l++, r--)
            {
                int tmp = _sparkBuf[l]; _sparkBuf[l] = _sparkBuf[r]; _sparkBuf[r] = tmp;
            }

            Txt(g, "Latency (last 24)", F_SMALL, t[31], new RectangleF(well.X + 10f * s, well.Y + 4f * s, 165f * s, 15f * s), 0);

            float plotL = well.X + 10f * s, plotR = well.Right - 10f * s;
            float plotT = well.Y + 22f * s, plotB = well.Bottom - 7f * s;
            float plotW = Math.Max(10f, plotR - plotL), plotH = Math.Max(10f, plotB - plotT);
            DrawLine(g, t[3], 1f, plotL, plotT + plotH * 0.5f, plotR, plotT + plotH * 0.5f);

            if (count == 0)
            {
                DrawLine(g, t.Alpha(15, 95), Math.Max(1.2f, 1.4f * s), plotL, plotB - 4f * s, plotR, plotB - 4f * s);
                Txt(g, "Waiting for agent activity...", F_SMALL, t[31], new RectangleF(plotL, plotT, plotW, plotH - 6f * s), 5);
                return;
            }

            int minMs = _sparkBuf[0], maxMs = _sparkBuf[0];
            for (int i = 1; i < count; i++)
            {
                if (_sparkBuf[i] < minMs) minMs = _sparkBuf[i];
                if (_sparkBuf[i] > maxMs) maxMs = _sparkBuf[i];
            }
            Txt(g, string.Format(CultureInfo.InvariantCulture, "min {0}ms / max {1}ms", minMs, maxMs), F_MONO_SM, t[30], new RectangleF(well.X + 175f * s, well.Y + 4f * s, well.Width - 185f * s, 15f * s), 2);

            float yBot = plotB - 2f * s, ySpan = Math.Max(4f, yBot - (plotT + 3f * s)), scaleMax = Math.Max(10f, (float)maxMs * 1.08f);
            int ptN = count == 1 ? 2 : count;
            PointF[] pts = new PointF[ptN];
            if (count == 1)
            {
                float y = yBot - (_sparkBuf[0] / scaleMax) * ySpan;
                pts[0] = new PointF(plotL, y); pts[1] = new PointF(plotR, y);
            }
            else
            {
                for (int i = 0; i < count; i++)
                    pts[i] = new PointF(plotL + (plotW * i) / (count - 1), yBot - (_sparkBuf[i] / scaleMax) * ySpan);
            }

            PointF[] poly = new PointF[ptN + 2];
            for (int i = 0; i < ptN; i++) poly[i] = pts[i];
            poly[ptN] = new PointF(pts[ptN - 1].X, plotB);
            poly[ptN + 1] = new PointF(pts[0].X, plotB);

            using (LinearGradientBrush fillBr = new LinearGradientBrush(new RectangleF(plotL, plotT, plotW, plotH + 2f), t.Alpha(15, t.IsDark ? 92 : 70), t.Alpha(15, 4), LinearGradientMode.Vertical))
                g.FillPolygon(fillBr, poly);

            using (Pen linePen = new Pen(t[15], Math.Max(1.6f, 1.9f * s)))
            {
                linePen.LineJoin = LineJoin.Round; linePen.StartCap = LineCap.Round; linePen.EndCap = LineCap.Round;
                g.DrawLines(linePen, pts);
            }

            PointF last = pts[ptN - 1];
            FillDot(g, t.Alpha(15, 85), last.X, last.Y, 4.5f * s);
            FillDot(g, t[15], last.X, last.Y, 2.4f * s);
        }

        private void DrawRunHistoryCard(Graphics g, TrayTheme t, float s, bool glass, long now)
        {
            Card(g, 368, 176, "Run History", t, glass);
            long a, c, k, avg; int runs;
            ActionLogRing.GetStats(out a, out c, out k, out avg, out runs);
            string runLbl = runs == 1 ? "1 run" : (runs.ToString(CultureInfo.InvariantCulture) + " runs");
            RectangleF runPill = new RectangleF(S(34) + MeasureW(g, "Run History", _fonts[F_SECTION]) + 10f * s, S(382), MeasureW(g, runLbl, _fonts[F_SMALL]) + 14f * s, 18f * s);
            Box(g, runPill, 9f, t[6], t[9]);
            Txt(g, runLbl, F_SMALL, t[31], runPill, 1);

            bool showLogFb = (_copyLogFeedbackUntil > now);
            DrawGhostButton(g, t, _rcCopyLog, showLogFb ? "Copied" : "Copy", _hoverId == HIT_COPY_LOG, _pressedId == HIT_COPY_LOG, showLogFb ? t[18] : t[30]);
            DrawGhostButton(g, t, _rcClearLog, "Clear", _hoverId == HIT_CLEAR_LOG, _pressedId == HIT_CLEAR_LOG, t[30]);

            DrawActivityFeed(g, t, s, glass);
        }

        private void DrawMcpConfigCard(Graphics g, TrayTheme t, float s, bool glass, long now)
        {
            Card(g, 122, 202, "1-Click MCP Config", t, glass);
            DrawSegmentedProfile(g, t, s, glass);

            for (int i = 0; i < 6; i++)
            {
                bool sel = (McpConfigBuilder.ClientKeys[i] == _selectedClient);
                bool hov = (_hoverId == HIT_CLIENT_BASE + i);
                bool prs = (_pressedId == HIT_CLIENT_BASE + i);
                FillRoundRect(g, _rcClients[i], 8f * s, sel ? t[13] : (prs ? t[8] : (hov ? t[7] : t[6])), sel ? t[15] : (hov ? t[10] : t[9]), sel ? 1.5f : 1f);
                Txt(g, McpConfigBuilder.ClientLabels[i], sel ? F_BOLD : F_REG, sel ? t[14] : t[29], _rcClients[i], 5);
            }

            bool showMcpFb = (_copyMcpFeedbackUntil > now);
            Rectangle pathBox = R(34, 268, 258, 36);
            Box(g, pathBox, 8f, t.Surf(11, glass), t[12]);
            Txt(g, showMcpFb ? _copyMcpHintText : McpConfigBuilder.GetClientPathHint(_selectedClient), F_MONO_SM, showMcpFb ? (_copyMcpOk ? t[18] : t[21]) : t[30], new RectangleF(pathBox.X + 10f * s, pathBox.Y, pathBox.Width - 20f * s, pathBox.Height), 4);

            bool copyHov = (_hoverId == HIT_COPY_MCP);
            Box(g, _rcCopyMcp, 8f, showMcpFb && _copyMcpOk ? t[18] : (copyHov ? t[16] : t[15]), Color.Transparent);
            Txt(g, (showMcpFb && _copyMcpOk) ? "Copied!" : "Copy Config", F_BOLD, t[17], _rcCopyMcp, 1);
        }

        private void DrawBridgeDetails(Graphics g, TrayTheme t, float s, bool glass)
        {
            Card(g, 336, 204, "Bridge Details", t, glass);
            Txt(g, "Loopback TCP", F_SMALL, t[31], R(220, 347, 186, 24), 2);

            Rectangle well = R(34, 380, 372, 146);
            Box(g, well, 8f, t.Surf(11, glass), t[12]);

            bool elevated = (Win32.SelfRid >= 0x3000);
            string[] vals = new string[]
            {
                "127.0.0.1:" + _port.ToString(CultureInfo.InvariantCulture),
                Program.SelfPid.ToString(CultureInfo.InvariantCulture),
                _ramText,
                elevated ? "Elevated" : "Non-Elevated",
                _isLocked ? "Desktop (Locked)" : "Desktop"
            };
            Color[] cols = new Color[] { t[29], t[29], t[29], elevated ? t[26] : t[18], _isLocked ? t[21] : t[18] };

            float rowH = 28f * s;
            for (int i = 0; i < 5; i++)
            {
                float ry = well.Y + 3f * s + i * rowH;
                if (i > 0) DrawLine(g, t[3], 1f, well.X + 12f * s, ry, well.Right - 12f * s, ry);
                Txt(g, BridgeKeys[i], F_REG, t[31], new RectangleF(well.X + 14f * s, ry, 120f * s, rowH), 0);
                Txt(g, vals[i], F_MONO, cols[i], new RectangleF(well.X + 138f * s, ry, well.Width - 152f * s, rowH), 6);
            }
        }

        private void DrawStatusPill(Graphics g, TrayTheme t, float s)
        {
            int st = TrayUi.GetVisualState();
            string label = st == TrayUi.STATE_PAUSED ? "PAUSED" : (st == TrayUi.STATE_READONLY ? "READ-ONLY" : "ACTIVE");
            int baseIdx = st == TrayUi.STATE_PAUSED ? 21 : (st == TrayUi.STATE_READONLY ? 26 : 18);
            Color fg = t[baseIdx];
            Rectangle badge = R(254, 19, 100, 28);
            Box(g, badge, 8f, t[baseIdx + 1], t[baseIdx + 2]);

            float dotR = 3.25f * s, gap = 6.5f * s;
            float startX = badge.X + Math.Max(8f * s, (badge.Width - (dotR * 2f + gap + MeasureW(g, label, _fonts[F_BOLD]))) * 0.5f);
            float cy = badge.Y + badge.Height * 0.5f;
            FillDot(g, t.Alpha(baseIdx, st == TrayUi.STATE_ACTIVE ? 110 : 65), startX + dotR, cy, dotR + 2.5f * s);
            FillDot(g, fg, startX + dotR, cy, dotR);
            Txt(g, label, F_BOLD, fg, new RectangleF(startX + dotR * 2f + gap - 2f * s, badge.Y, badge.Right - (startX + dotR * 2f + gap) + 2f * s, badge.Height), 0);
        }

        private void DrawThemeToggleButton(Graphics g, TrayTheme t, float s)
        {
            bool hov = (_hoverId == HIT_THEME);
            if (hov) Box(g, _rcTheme, 7f, t[35], Color.Transparent);
            Color fg = hov ? t[29] : t[31];
            float cx = _rcTheme.X + _rcTheme.Width * 0.5f, cy = _rcTheme.Y + _rcTheme.Height * 0.5f;

            if (t.IsDark)
            {
                float r = 3.4f * s;
                using (Pen p = new Pen(fg, Math.Max(1.2f, 1.4f * s)))
                {
                    p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                    g.DrawEllipse(p, cx - r, cy - r, r * 2f, r * 2f);
                    for (int i = 0; i < 8; i++)
                    {
                        double ang = i * (Math.PI / 4.0);
                        float cos = (float)Math.Cos(ang), sin = (float)Math.Sin(ang);
                        g.DrawLine(p, cx + cos * 5.4f * s, cy + sin * 5.4f * s, cx + cos * 7.2f * s, cy + sin * 7.2f * s);
                    }
                }
            }
            else
            {
                using (GraphicsPath moon = new GraphicsPath())
                using (SolidBrush br = new SolidBrush(fg))
                {
                    float r = 6.4f * s, ir = 5.4f * s;
                    moon.AddArc(cx - r, cy - r, r * 2f, r * 2f, 32f, 276f);
                    moon.AddArc(cx - ir + 3.0f * s, cy - ir - 1.5f * s, ir * 2f, ir * 2f, 282f, -214f);
                    moon.CloseFigure();
                    g.FillPath(br, moon);
                }
            }
        }

        private void DrawCloseButton(Graphics g, TrayTheme t, float s)
        {
            bool hov = (_hoverId == HIT_CLOSE);
            if (hov) Box(g, _rcClose, 7f, t[35], Color.Transparent);
            Color fg = hov ? t[29] : t[31];
            float cx = _rcClose.X + _rcClose.Width * 0.5f, cy = _rcClose.Y + _rcClose.Height * 0.5f, d = 4.8f * s;
            using (Pen p = new Pen(fg, Math.Max(1.3f, 1.5f * s)))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                g.DrawLine(p, cx - d, cy - d, cx + d, cy + d);
                g.DrawLine(p, cx + d, cy - d, cx - d, cy + d);
            }
        }

        private void DrawPauseTile(Graphics g, TrayTheme t, float s)
        {
            bool paused = Program.IsUiPaused;
            bool hov = (_hoverId == HIT_PAUSE), prs = (_pressedId == HIT_PAUSE);
            Color fg = paused ? (t.IsDark ? Color.White : t[21]) : t[29];
            FillRoundRect(g, _rcPause, 10f * s, paused ? (hov ? t[25] : t[24]) : (prs ? t[8] : (hov ? t[7] : t[6])), paused ? t[21] : (hov ? t[10] : t[9]), paused ? 1.4f : 1f);

            float ix = _rcPause.X + 18f * s, icy = _rcPause.Y + _rcPause.Height * 0.5f;
            if (!paused)
            {
                float bw = 4.2f * s, bh = 15.0f * s, by = icy - bh * 0.5f;
                using (Pen p = new Pen(fg, Math.Max(1.2f, 1.4f * s)))
                using (GraphicsPath b1 = TrayIconRenderer.CreateRoundedRectPath(ix, by, bw, bh, 1.6f * s))
                using (GraphicsPath b2 = TrayIconRenderer.CreateRoundedRectPath(ix + 7.2f * s, by, bw, bh, 1.6f * s))
                {
                    g.DrawPath(p, b1); g.DrawPath(p, b2);
                }
            }
            else
            {
                PointF[] tri = new PointF[] { new PointF(ix + 1f * s, icy - 7f * s), new PointF(ix + 12.5f * s, icy), new PointF(ix + 1f * s, icy + 7f * s) };
                using (SolidBrush br = new SolidBrush(fg)) g.FillPolygon(br, tri);
            }

            Txt(g, paused ? "Resume Agent" : "Pause Agent", F_SECTION, fg, new RectangleF(_rcPause.X + 42f * s, _rcPause.Y, _rcPause.Width - 52f * s, _rcPause.Height), 0);
        }

        private void DrawReadOnlyTile(Graphics g, TrayTheme t, float s)
        {
            bool ro = Program.IsUiReadOnly;
            bool hov = (_hoverId == HIT_READONLY), prs = (_pressedId == HIT_READONLY);
            FillRoundRect(g, _rcReadOnly, 10f * s, prs ? t[8] : (hov ? t[7] : t[6]), ro ? t[28] : (hov ? t[10] : t[9]), ro ? 1.3f : 1f);
            Rectangle tog = R(364, 134, 42, 22);
            Txt(g, "Read-Only", F_SECTION, t[29], new RectangleF(_rcReadOnly.X + 16f * s, _rcReadOnly.Y, tog.X - _rcReadOnly.X - 22f * s, _rcReadOnly.Height), 0);

            FillRoundRect(g, tog, tog.Height * 0.5f, ro ? t[26] : t[32], ro ? t[26] : t[33], ro ? 1f : 1.2f);
            float knobR = (hov ? 7.4f : 6.8f) * s, pad = tog.Height * 0.5f - knobR;
            FillDot(g, ro ? (t.IsDark ? t.Opaque(0) : Color.White) : t[34], ro ? (tog.Right - pad - knobR) : (tog.X + pad + knobR), tog.Y + tog.Height * 0.5f, knobR);
        }

        private void DrawSegmentedProfile(Graphics g, TrayTheme t, float s, bool glass)
        {
            Rectangle track = R(222, 134, 184, 26);
            Box(g, track, 13f, t.Surf(11, glass), t[12]);
            int activeIdx = 0;
            for (int i = 0; i < 3; i++) if (McpConfigBuilder.Profiles[i] == _ctx.SelectedProfile) activeIdx = i;

            for (int i = 1; i < 3; i++)
                if (activeIdx != i - 1 && activeIdx != i) DrawLine(g, t[3], 1f, _rcProfs[i].X, track.Y + 6f * s, _rcProfs[i].X, track.Bottom - 6f * s);

            for (int i = 0; i < 3; i++)
            {
                bool active = (i == activeIdx), hov = (_hoverId == HIT_PROF_BASE + i);
                if (active || hov)
                {
                    float m = (active ? 1.5f : 2f) * s;
                    RectangleF pr = new RectangleF(_rcProfs[i].X + m, _rcProfs[i].Y + m, _rcProfs[i].Width - 2f * m, _rcProfs[i].Height - 2f * m);
                    FillRoundRect(g, pr, pr.Height * 0.5f, active ? t[15] : t[35], Color.Transparent, 0f);
                }
                Txt(g, McpConfigBuilder.Profiles[i], active ? F_BOLD : F_SMALL, active ? t[17] : (hov ? t[29] : t[31]), _rcProfs[i], 1);
            }
        }

        private void DrawGhostButton(Graphics g, TrayTheme t, Rectangle rc, string text, bool hov, bool prs, Color fg)
        {
            Box(g, rc, 6f, prs ? t[8] : (hov ? t[7] : t[6]), hov ? t[10] : t[9]);
            Txt(g, text, F_SMALL, hov ? t[29] : fg, rc, 1);
        }

        private void DrawActivityFeed(Graphics g, TrayTheme t, float s, bool glass)
        {
            Rectangle well = R(32, 410, 376, 122);
            Box(g, well, 8f, t.Surf(11, glass), t[12]);

            if (_entries.Count == 0)
            {
                Txt(g, "Waiting for MCP / CLI commands...", F_MONO_SM, t[31], new RectangleF(well.X + 12f * s, well.Y, well.Width - 24f * s, well.Height), 4);
                return;
            }

            float rowH = 22f * s;
            int start = _feedScroll, end = Math.Min(_entries.Count, start + FEED_VISIBLE_ROWS);
            bool hasScroll = (_entries.Count > FEED_VISIBLE_ROWS);
            float xRun = well.X + 8f * s, xTime = xRun + 34f * s, xAct = xTime + 64f * s, xMs = xAct + 136f * s, xSt = xMs + 64f * s;
            float wSt = Math.Max(48f * s, well.Right - (hasScroll ? 12f * s : 6f * s) - xSt);
            Color runBg = t.Alpha(15, t.IsDark ? 54 : 34);

            for (int i = start; i < end; i++)
            {
                ActionLogEntry e = _entries[i];
                float ry = well.Y + 6f * s + (i - start) * rowH;

                RectangleF runRc = new RectangleF(xRun, ry + 3f * s, 28f * s, rowH - 6f * s);
                bool hasRun = (e.RunId > 0);
                Box(g, runRc, 4f, hasRun ? runBg : t[6], Color.Transparent);
                Txt(g, hasRun ? ("#" + e.RunId.ToString(CultureInfo.InvariantCulture)) : "--", F_MONO_SM, hasRun ? t[15] : t[31], runRc, 5);

                string stText = "OK"; Color stCol = t[18];
                if (e.Ok)
                {
                    if (e.Action == "tray_pause" || e.Action == "hw_kill_pause") { stText = "PAUSED"; stCol = t[21]; }
                    else if (e.Action == "tray_readonly_on") { stText = "RO"; stCol = t[26]; }
                }
                else
                {
                    if (e.ShortErr == "read_only_mode") { stText = "RO"; stCol = t[26]; }
                    else if (e.ShortErr == "user_interrupted") { stText = "PAUSED"; stCol = t[21]; }
                    else { stText = "ERR"; stCol = t[21]; }
                }

                Txt(g, new DateTime(e.UtcTicks, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture), F_MONO_SM, t[31], new RectangleF(xTime, ry, 58f * s, rowH), 0);
                Txt(g, e.Action, F_MONO_SM, t[29], new RectangleF(xAct, ry, 132f * s, rowH), 4);
                Txt(g, e.ExecMs.ToString(CultureInfo.InvariantCulture) + "ms", F_MONO_SM, t[30], new RectangleF(xMs, ry, 54f * s, rowH), 2);
                Txt(g, stText, F_MONO_SM, stCol, new RectangleF(xSt, ry, wSt, rowH), 4);
            }

            if (hasScroll)
            {
                float trackH = well.Height - 12f * s;
                float thumbH = Math.Max(18f * s, trackH * ((float)FEED_VISIBLE_ROWS / (float)_entries.Count));
                float ratio = (float)_feedScroll / (float)Math.Max(1, _entries.Count - FEED_VISIBLE_ROWS);
                Box(g, new RectangleF(well.Right - 7f * s, well.Y + 6f * s + ratio * (trackH - thumbH), 3.5f * s, thumbH), 1.75f, t[36], Color.Transparent);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _refreshTimer.Stop(); _refreshTimer.Dispose(); } catch (Exception) { }
                try { _surface.Dispose(); } catch (Exception) { }
                if (_win10Region != null) { try { _win10Region.Dispose(); } catch (Exception) { } _win10Region = null; }
            }
            base.Dispose(disposing);
            if (disposing)
            {
                DisposeFonts();
            }
        }
    }
}
