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

        public ActionLogEntry(long seq, long utcTicks, string action, int execMs, bool ok, string shortErr)
        {
            Seq = seq;
            UtcTicks = utcTicks;
            Action = action;
            ExecMs = execMs;
            Ok = ok;
            ShortErr = shortErr;
        }
    }

    internal static class ActionLogRing
    {
        private const int RING_SIZE = 64;
        private const int RING_MASK = 63;
        private static readonly ActionLogEntry[] _slots = new ActionLogEntry[RING_SIZE];
        private static long _writeSeq = 0;
        private static long _clearedSeq = 0;

        public static long WriteSeq { get { return Interlocked.Read(ref _writeSeq); } }
        public static long ClearedSeq { get { return Interlocked.Read(ref _clearedSeq); } }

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
            long seq = Interlocked.Increment(ref _writeSeq);
            int ms = execMs < 0L ? 0 : (execMs > int.MaxValue ? int.MaxValue : (int)execMs);
            ActionLogEntry entry = new ActionLogEntry(seq, DateTime.UtcNow.Ticks, safeAct, ms, ok, safeErr);
            Interlocked.Exchange(ref _slots[(int)(seq & RING_MASK)], entry);
        }

        public static void Clear()
        {
            Interlocked.Exchange(ref _clearedSeq, Interlocked.Read(ref _writeSeq));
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
            StringBuilder sb = new StringBuilder(entries.Count * 48);
            for (int i = 0; i < entries.Count; i++)
            {
                ActionLogEntry e = entries[i];
                DateTime local = new DateTime(e.UtcTicks, DateTimeKind.Utc).ToLocalTime();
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
        public readonly Color BaseGlass;
        public readonly Color BaseOpaque;
        public readonly Color OuterBorder;
        public readonly Color OuterBorderOpaque;
        public readonly int DwmBorderColorRef;
        public readonly Color Divider;
        public readonly Color CardFill;
        public readonly Color CardFillOpaque;
        public readonly Color CardBorder;
        public readonly Color TileFill;
        public readonly Color TileHover;
        public readonly Color TilePressed;
        public readonly Color TileBorder;
        public readonly Color TileBorderHover;
        public readonly Color WellFill;
        public readonly Color WellFillOpaque;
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
        public readonly Color ToggleKnobOn;
        public readonly Color IconBtnHover;
        public readonly Color ScrollThumb;
        public readonly Color MenuBg;
        public readonly Color MenuSel;
        public readonly Color MenuBorder;
        public readonly Color MenuText;
        public readonly Color MenuMuted;

        private static Color C(uint argb) { return Color.FromArgb(unchecked((int)argb)); }

        private TrayTheme(bool isDark)
        {
            IsDark = isDark;
            if (isDark)
            {
                BaseGlass = C(0xAC0F172Au); BaseOpaque = C(0xFF0F172Au);
                OuterBorder = C(0x2EFFFFFFu); OuterBorderOpaque = C(0xFF334155u);
                DwmBorderColorRef = 0x00543B2B; Divider = C(0x1CFFFFFFu);
                CardFill = C(0x80162033u); CardFillOpaque = C(0xFF162033u); CardBorder = C(0x28FFFFFFu);
                TileFill = C(0x7A1E2C44u); TileHover = C(0xA52C3E5Cu); TilePressed = C(0xBE182438u);
                TileBorder = C(0x2CFFFFFFu); TileBorderHover = C(0x58FFFFFFu);
                WellFill = C(0xA4090F1Cu); WellFillOpaque = C(0xFF0A101Cu); WellBorder = C(0x22FFFFFFu);
                ChipSelFill = C(0xA8104266u); ChipSelText = C(0xFFF0F9FFu);
                Accent = C(0xFF38BDF8u); AccentHover = C(0xFF60CDFCu); AccentText = C(0xFF071928u);
                Emerald = C(0xFF34D399u); EmeraldBg = C(0xA010382Eu); EmeraldBorder = C(0xB92A8666u);
                Coral = C(0xFFF87171u); CoralBg = C(0xA54C151Cu); CoralBorder = C(0xC3DC4444u);
                PausedTileFill = C(0xAF7F1D1Du); PausedTileHover = C(0xCD992424u);
                Amber = C(0xFFFBBF24u); AmberBg = C(0xA04A300Cu); AmberBorder = C(0xC3D97706u);
                TextPrimary = C(0xFFF8FAFCu); TextSecondary = C(0xFFCBD5E1u); TextMuted = C(0xFF94A3B8u);
                ToggleTrackOff = C(0x960F172Au); ToggleBorderOff = C(0x9694A3B8u);
                ToggleKnobOff = C(0xFFCBD5E1u); ToggleKnobOn = C(0xFF0F172Au);
                IconBtnHover = C(0x24FFFFFFu); ScrollThumb = C(0x6E94A3B8u);
                MenuBg = C(0xFF162033u); MenuSel = C(0xFF273752u); MenuBorder = C(0xFF334155u);
                MenuText = C(0xFFF8FAFCu); MenuMuted = C(0xFF94A3B8u);
            }
            else
            {
                BaseGlass = C(0xCEF4F7FBu); BaseOpaque = C(0xFFF4F7FBu);
                OuterBorder = C(0xD7CBD5E1u); OuterBorderOpaque = C(0xFFCBD5E1u);
                DwmBorderColorRef = 0x00E1D5CB; Divider = C(0x220F172Au);
                CardFill = C(0xDAFFFFFFu); CardFillOpaque = C(0xFFFFFFFFu); CardBorder = C(0xE1CBD5E1u);
                TileFill = C(0xE4F8FAFCu); TileHover = C(0xF5EEF4FAu); TilePressed = C(0xF5E2E8F0u);
                TileBorder = C(0xE6CBD5E1u); TileBorderHover = C(0xFF94A3B8u);
                WellFill = C(0xD6EDF2F7u); WellFillOpaque = C(0xFFEDF2F7u); WellBorder = C(0xE1CBD5E1u);
                ChipSelFill = C(0xE8E0F2FEu); ChipSelText = C(0xFF0369A1u);
                Accent = C(0xFF0284C7u); AccentHover = C(0xFF0369A1u); AccentText = C(0xFFFFFFFFu);
                Emerald = C(0xFF059669u); EmeraldBg = C(0xE8D1FAE5u); EmeraldBorder = C(0xFF6EE7B7u);
                Coral = C(0xFFDC2626u); CoralBg = C(0xECFEE2E2u); CoralBorder = C(0xFFF87171u);
                PausedTileFill = C(0xECFEE2E2u); PausedTileHover = C(0xF8FECACAu);
                Amber = C(0xFFD97706u); AmberBg = C(0xECFEF3C7u); AmberBorder = C(0xFFFBBF24u);
                TextPrimary = C(0xFF0F172Au); TextSecondary = C(0xFF334155u); TextMuted = C(0xFF475569u);
                ToggleTrackOff = C(0xDCE2E8F0u); ToggleBorderOff = C(0xFF94A3B8u);
                ToggleKnobOff = C(0xFF475569u); ToggleKnobOn = C(0xFFFFFFFFu);
                IconBtnHover = C(0x160F172Au); ScrollThumb = C(0x7864748Bu);
                MenuBg = C(0xFFFAFBFDu); MenuSel = C(0xFFE0F2FEu); MenuBorder = C(0xFFCBD5E1u);
                MenuText = C(0xFF0F172Au); MenuMuted = C(0xFF64748Bu);
            }
        }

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
        public override Color ToolStripDropDownBackground { get { return _t.MenuBg; } }
        public override Color ImageMarginGradientBegin { get { return _t.MenuBg; } }
        public override Color ImageMarginGradientMiddle { get { return _t.MenuBg; } }
        public override Color ImageMarginGradientEnd { get { return _t.MenuBg; } }
        public override Color MenuBorder { get { return _t.MenuBorder; } }
        public override Color MenuItemBorder { get { return _t.Accent; } }
        public override Color MenuItemSelected { get { return _t.MenuSel; } }
        public override Color MenuItemSelectedGradientBegin { get { return _t.MenuSel; } }
        public override Color MenuItemSelectedGradientEnd { get { return _t.MenuSel; } }
        public override Color SeparatorDark { get { return _t.MenuBorder; } }
        public override Color SeparatorLight { get { return _t.MenuBg; } }
        public override Color CheckBackground { get { return _t.Accent; } }
        public override Color CheckSelectedBackground { get { return _t.AccentHover; } }
    }

    internal sealed class ThemedMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly TrayTheme _t;
        public ThemedMenuRenderer(TrayTheme t) : base(new ThemedColorTable(t)) { _t = t; RoundedEdges = false; }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? _t.MenuText : _t.MenuMuted;
            base.OnRenderItemText(e);
        }
        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = _t.MenuMuted;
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
            _menu.BackColor = t.MenuBg;
            _menu.ForeColor = t.MenuText;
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

        public void ShutdownOnUiThread()
        {
            if (_shutDown) return;
            _shutDown = true;
            if (_msgWin != null && _msgWin.Handle != IntPtr.Zero)
                TrayUi.ClearMessageHwnd(_msgWin.Handle);
            TrayUi.SetPanelHwnd(IntPtr.Zero);

            if (_idleRevertTimer != null)
            {
                try { _idleRevertTimer.Stop(); _idleRevertTimer.Dispose(); } catch (Exception) { }
            }
            ControlPanelForm p = _panel;
            _panel = null;
            if (p != null)
            {
                try { if (!p.IsDisposed) p.Close(); if (!p.IsDisposed) p.Dispose(); } catch (Exception) { }
            }
            if (_menu != null)
            {
                try { _menu.Close(); _menu.Dispose(); } catch (Exception) { }
            }
            if (_boldMenuFont != null)
            {
                try { _boldMenuFont.Dispose(); } catch (Exception) { }
            }
            if (_notifyIcon != null)
            {
                try
                {
                    _notifyIcon.Visible = false;
                    _notifyIcon.Icon = null;
                    _notifyIcon.Dispose();
                }
                catch (Exception) { }
            }
            for (int i = 0; i < _stateIcons.Length; i++)
            {
                if (_stateIcons[i] != null) { try { _stateIcons[i].Dispose(); } catch (Exception) { } _stateIcons[i] = null; }
            }
            if (_windowIcon != null)
            {
                try { _windowIcon.Dispose(); } catch (Exception) { }
            }
            if (_msgWin != null && _msgWin.Handle != IntPtr.Zero)
            {
                try { _msgWin.DestroyHandle(); } catch (Exception) { }
            }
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
        private const int HIT_PAUSE = 4;
        private const int HIT_READONLY = 5;
        private const int HIT_PROF_BASE = 10;    // 10..12
        private const int HIT_CLIENT_BASE = 20;  // 20..25
        private const int HIT_COPY_MCP = 30;
        private const int HIT_COPY_LOG = 31;
        private const int HIT_CLEAR_LOG = 32;
        private const int HIT_QUIT = 33;

        private const int FEED_VISIBLE_ROWS = 4;

        private static readonly string FontDisplayFamily;
        private static readonly bool FontDisplayIsSemibold;
        private static readonly string FontSemiFamily;
        private static readonly bool FontSemiIsSemibold;
        private static readonly string FontTextFamily;
        private static readonly string FontMonoFamily;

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

        private Font _fTitle;
        private Font _fSection;
        private Font _fBold;
        private Font _fReg;
        private Font _fSmall;
        private Font _fMono;
        private Font _fMonoSmall;

        private readonly DibSurface _surface = new DibSurface();
        private Region _win10Region;

        // Scaled layout rects
        private Rectangle _rcHeader;
        private Rectangle _rcLogo;
        private Rectangle _rcTitle;
        private Rectangle _rcVer;
        private Rectangle _rcBadge;
        private Rectangle _rcTheme;
        private Rectangle _rcClose;
        private int _yDiv1;
        private Rectangle _rcMetrics;
        private int _yDiv2;
        private Rectangle _rcPause;
        private Rectangle _rcReadOnly;
        private Rectangle _rcToggle;
        private Rectangle _rcCardMcp;
        private Rectangle _rcMcpHdr;
        private Rectangle _rcSegTrack;
        private readonly Rectangle[] _rcProfs = new Rectangle[3];
        private readonly Rectangle[] _rcClients = new Rectangle[6];
        private Rectangle _rcPathBox;
        private Rectangle _rcCopyMcp;
        private Rectangle _rcCardFeed;
        private Rectangle _rcFeedHdr;
        private Rectangle _rcCopyLog;
        private Rectangle _rcClearLog;
        private Rectangle _rcFeedWell;
        private Rectangle _rcFooter;
        private Rectangle _rcQuit;

        private readonly System.Windows.Forms.Timer _refreshTimer;
        private readonly List<ActionLogEntry> _entries = new List<ActionLogEntry>(32);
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
        private string _metricsLine = "";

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

        private void DisposeFonts()
        {
            if (_fTitle != null) { _fTitle.Dispose(); _fTitle = null; }
            if (_fSection != null) { _fSection.Dispose(); _fSection = null; }
            if (_fBold != null) { _fBold.Dispose(); _fBold = null; }
            if (_fReg != null) { _fReg.Dispose(); _fReg = null; }
            if (_fSmall != null) { _fSmall.Dispose(); _fSmall = null; }
            if (_fMono != null) { _fMono.Dispose(); _fMono = null; }
            if (_fMonoSmall != null) { _fMonoSmall.Dispose(); _fMonoSmall = null; }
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
            Font oldTitle = _fTitle;
            Font oldSection = _fSection;
            Font oldBold = _fBold;
            Font oldReg = _fReg;
            Font oldSmall = _fSmall;
            Font oldMono = _fMono;
            Font oldMonoSmall = _fMonoSmall;

            SuspendLayout();
            try
            {
                FontStyle dispStyle = FontDisplayIsSemibold ? FontStyle.Regular : FontStyle.Bold;
                FontStyle semiStyle = FontSemiIsSemibold ? FontStyle.Regular : FontStyle.Bold;
                _fTitle = new Font(FontDisplayFamily, Math.Max(14f, 19.5f * _scale), dispStyle, GraphicsUnit.Pixel);
                _fSection = new Font(FontSemiFamily, Math.Max(11f, 13.5f * _scale), semiStyle, GraphicsUnit.Pixel);
                _fBold = new Font(FontSemiFamily, Math.Max(10f, 12.0f * _scale), semiStyle, GraphicsUnit.Pixel);
                _fReg = new Font(FontTextFamily, Math.Max(10f, 12.0f * _scale), FontStyle.Regular, GraphicsUnit.Pixel);
                _fSmall = new Font(FontTextFamily, Math.Max(9.5f, 11.2f * _scale), FontStyle.Regular, GraphicsUnit.Pixel);
                _fMono = new Font(FontMonoFamily, Math.Max(9.5f, 11.5f * _scale), FontStyle.Regular, GraphicsUnit.Pixel);
                _fMonoSmall = new Font(FontMonoFamily, Math.Max(9.0f, 11.0f * _scale), FontStyle.Regular, GraphicsUnit.Pixel);

                ClientSize = new Size(S(440), S(590));
                UpdateWin10Region();

                // 1. Header (0..70)
                _rcHeader = new Rectangle(0, 0, S(440), S(70));
                _rcLogo = new Rectangle(S(18), S(16), S(38), S(38));
                _rcTitle = new Rectangle(S(68), S(14), S(160), S(24));
                _rcVer = new Rectangle(S(69), S(39), S(120), S(16));
                _rcBadge = new Rectangle(S(256), S(21), S(98), S(28));
                _rcTheme = new Rectangle(S(362), S(21), S(28), S(28));
                _rcClose = new Rectangle(S(396), S(21), S(28), S(28));
                _yDiv1 = S(70);

                // 2. Telemetry Strip (71..107)
                _rcMetrics = new Rectangle(S(18), S(71), S(404), S(36));
                _yDiv2 = S(107);

                // 3. Primary Controls Row (121..169)
                _rcPause = new Rectangle(S(18), S(121), S(196), S(48));
                _rcReadOnly = new Rectangle(S(226), S(121), S(196), S(48));
                _rcToggle = new Rectangle(S(364), S(134), S(42), S(22));

                // 4. 1-Click MCP Config Card (183..377)
                _rcCardMcp = new Rectangle(S(18), S(183), S(404), S(194));
                _rcMcpHdr = new Rectangle(S(34), S(195), S(182), S(26));
                _rcSegTrack = new Rectangle(S(222), S(195), S(184), S(26));
                int[] pOff = new int[] { 0, 56, 130 };
                int[] pWid = new int[] { 56, 74, 54 };
                for (int i = 0; i < 3; i++)
                    _rcProfs[i] = new Rectangle(S(222 + pOff[i]), S(195), S(pWid[i]), S(26));

                for (int i = 0; i < 6; i++)
                {
                    int col = i % 3;
                    int row = i / 3;
                    _rcClients[i] = new Rectangle(S(34 + col * 127), S(234 + row * 44), S(117), S(34));
                }
                _rcPathBox = new Rectangle(S(34), S(326), S(258), S(36));
                _rcCopyMcp = new Rectangle(S(302), S(326), S(104), S(36));

                // 5. Live Activity Card (391..543)
                _rcCardFeed = new Rectangle(S(18), S(391), S(404), S(152));
                _rcFeedHdr = new Rectangle(S(34), S(402), S(180), S(26));
                _rcCopyLog = new Rectangle(S(294), S(402), S(54), S(26));
                _rcClearLog = new Rectangle(S(354), S(402), S(52), S(26));
                _rcFeedWell = new Rectangle(S(32), S(436), S(376), S(95));

                // 6. Footer (548..590)
                _rcFooter = new Rectangle(S(18), S(554), S(300), S(26));
                _rcQuit = new Rectangle(S(368), S(554), S(54), S(26));
            }
            finally
            {
                ResumeLayout(true);
                if (oldTitle != null && !object.ReferenceEquals(oldTitle, _fTitle)) oldTitle.Dispose();
                if (oldSection != null && !object.ReferenceEquals(oldSection, _fSection)) oldSection.Dispose();
                if (oldBold != null && !object.ReferenceEquals(oldBold, _fBold)) oldBold.Dispose();
                if (oldReg != null && !object.ReferenceEquals(oldReg, _fReg)) oldReg.Dispose();
                if (oldSmall != null && !object.ReferenceEquals(oldSmall, _fSmall)) oldSmall.Dispose();
                if (oldMono != null && !object.ReferenceEquals(oldMono, _fMono)) oldMono.Dispose();
                if (oldMonoSmall != null && !object.ReferenceEquals(oldMonoSmall, _fMonoSmall)) oldMonoSmall.Dispose();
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
            if (_rcPause.Contains(pt)) return HIT_PAUSE;
            if (_rcReadOnly.Contains(pt)) return HIT_READONLY;
            for (int i = 0; i < 3; i++)
                if (_rcProfs[i].Contains(pt)) return HIT_PROF_BASE + i;
            for (int i = 0; i < 6; i++)
                if (_rcClients[i].Contains(pt)) return HIT_CLIENT_BASE + i;
            if (_rcCopyMcp.Contains(pt)) return HIT_COPY_MCP;
            if (_rcCopyLog.Contains(pt)) return HIT_COPY_LOG;
            if (_rcClearLog.Contains(pt)) return HIT_CLEAR_LOG;
            if (_rcQuit.Contains(pt)) return HIT_QUIT;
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
            if (hit == HIT_CLOSE)
            {
                Close();
                return;
            }
            if (hit == HIT_THEME)
            {
                _ctx.IsDarkTheme = !_ctx.IsDarkTheme;
                ApplyDwmAttributes();
                Invalidate();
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
            if (hit == HIT_COPY_MCP)
            {
                OnCopyMcpClick();
                return;
            }
            if (hit == HIT_COPY_LOG)
            {
                OnCopyLogClick();
                return;
            }
            if (hit == HIT_CLEAR_LOG)
            {
                ActionLogRing.Clear();
                _feedScroll = 0;
                RefreshFeed(true);
                return;
            }
            if (hit == HIT_QUIT)
            {
                _ctx.RequestQuit();
            }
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
            {
                _copyLogFeedbackUntil = DateTime.UtcNow.Ticks + 1800L * TimeSpan.TicksPerMillisecond;
            }
        }

        public void RefreshImmediate()
        {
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
                string prev = _metricsLine;
                RefreshSlowMetrics();
                if (prev != _metricsLine) dirty = true;
            }
            if (RefreshFeed(false)) dirty = true;
            long now = DateTime.UtcNow.Ticks;
            if (_copyMcpFeedbackUntil > 0L && now >= _copyMcpFeedbackUntil)
            {
                _copyMcpFeedbackUntil = 0L;
                dirty = true;
            }
            if (_copyLogFeedbackUntil > 0L && now >= _copyLogFeedbackUntil)
            {
                _copyLogFeedbackUntil = 0L;
                dirty = true;
            }
            if (dirty || TrayUi.InFlightOps > 0) Invalidate();
        }

        private void RefreshSlowMetrics()
        {
            double ramMb = Win32.GetSelfRamMb();
            string elev = (Win32.SelfRid >= 0x3000) ? "Admin" : "Non-Elev";
            string lockTag = Program.IsDesktopLockedSafe() ? "   Locked" : "";
            _metricsLine = string.Format(
                CultureInfo.InvariantCulture,
                "127.0.0.1:{0}   PID {1}   {2:0.0} MB   {3}{4}",
                _port, Program.SelfPid, ramMb, elev, lockTag);
        }

        private bool RefreshFeed(bool force)
        {
            long curSeq = ActionLogRing.WriteSeq;
            long curCleared = ActionLogRing.ClearedSeq;
            if (!force && curSeq == _lastSeenSeq && curCleared == _lastSeenCleared) return false;
            long snapSeq, snapCleared;
            ActionLogRing.Snapshot(_entries, 30, out snapSeq, out snapCleared);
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
            if (w <= 0 || h <= 0 || _fTitle == null) return;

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

        private void PaintScene(Graphics g, int w, int h)
        {
            TrayTheme t = TrayTheme.ForMode(_ctx.IsDarkTheme);
            bool glass = _isWin11 && _backdropActive;
            float s = _scale;
            long now = DateTime.UtcNow.Ticks;

            // 0. Base window surface
            if (_isWin11)
            {
                using (SolidBrush baseBr = new SolidBrush(glass ? t.BaseGlass : t.BaseOpaque))
                    g.FillRectangle(baseBr, 0, 0, w, h);
                FillRoundRect(g, new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 8f * s, Color.Transparent, t.OuterBorder, 1f);
            }
            else
            {
                FillRoundRect(g, new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 12f * s, t.BaseOpaque, t.OuterBorderOpaque, 1.2f);
            }

            // 1. Header: Logo + Title + Version + Status Pill + Theme Toggle + Close X
            TrayIconRenderer.DrawBrandLogo(g, _rcLogo, t.IsDark);
            DrawText(g, "SkyDesk", _fTitle, t.TextPrimary, _rcTitle, StringAlignment.Near, false);
            DrawText(g, "v" + Program.AppVersion, _fSmall, t.TextMuted, _rcVer, StringAlignment.Near, false);

            DrawStatusPill(g, t, s);
            DrawThemeToggleButton(g, t, s);
            DrawCloseButton(g, t, s);

            using (Pen divPen = new Pen(t.Divider, 1f))
            {
                g.DrawLine(divPen, 1f, _yDiv1, w - 1f, _yDiv1);
                g.DrawLine(divPen, 1f, _yDiv2, w - 1f, _yDiv2);
            }

            // 2. Telemetry Strip
            DrawText(g, _metricsLine, _fMono, t.TextMuted, _rcMetrics, StringAlignment.Near, true);

            // 3. Primary Controls Row
            DrawPauseTile(g, t, s);
            DrawReadOnlyTile(g, t, s);

            // 4. 1-Click MCP Config Card
            FillRoundRect(g, _rcCardMcp, 12f * s, glass ? t.CardFill : t.CardFillOpaque, t.CardBorder, 1f);
            DrawText(g, "1-Click MCP Config", _fSection, t.TextPrimary, _rcMcpHdr, StringAlignment.Near, false);
            DrawSegmentedProfile(g, t, s, glass);

            for (int i = 0; i < 6; i++)
            {
                bool sel = (McpConfigBuilder.ClientKeys[i] == _selectedClient);
                bool hov = (_hoverId == HIT_CLIENT_BASE + i);
                bool prs = (_pressedId == HIT_CLIENT_BASE + i);
                Color cFill = sel ? t.ChipSelFill : (prs ? t.TilePressed : (hov ? t.TileHover : t.TileFill));
                Color cBd = sel ? t.Accent : (hov ? t.TileBorderHover : t.TileBorder);
                Color cFg = sel ? t.ChipSelText : t.TextPrimary;
                FillRoundRect(g, _rcClients[i], 8f * s, cFill, cBd, sel ? 1.5f : 1f);
                DrawText(g, McpConfigBuilder.ClientLabels[i], sel ? _fBold : _fReg, cFg, _rcClients[i], StringAlignment.Center, true);
            }

            bool showMcpFb = (_copyMcpFeedbackUntil > now);
            FillRoundRect(g, _rcPathBox, 8f * s, glass ? t.WellFill : t.WellFillOpaque, t.WellBorder, 1f);
            RectangleF pathTxtRc = new RectangleF(_rcPathBox.X + 10f * s, _rcPathBox.Y, _rcPathBox.Width - 20f * s, _rcPathBox.Height);
            string pathText = showMcpFb ? _copyMcpHintText : McpConfigBuilder.GetClientPathHint(_selectedClient);
            Color pathCol = showMcpFb ? (_copyMcpOk ? t.Emerald : t.Coral) : t.TextSecondary;
            DrawText(g, pathText, _fMonoSmall, pathCol, pathTxtRc, StringAlignment.Near, true);

            bool copyHov = (_hoverId == HIT_COPY_MCP);
            Color copyFill = showMcpFb && _copyMcpOk ? t.Emerald : (copyHov ? t.AccentHover : t.Accent);
            FillRoundRect(g, _rcCopyMcp, 8f * s, copyFill, Color.Transparent, 0f);
            DrawText(g, (showMcpFb && _copyMcpOk) ? "Copied!" : "Copy Config", _fBold, t.AccentText, _rcCopyMcp, StringAlignment.Center, false);

            // 5. Live Activity Card
            FillRoundRect(g, _rcCardFeed, 12f * s, glass ? t.CardFill : t.CardFillOpaque, t.CardBorder, 1f);
            DrawText(g, "Live Activity", _fSection, t.TextPrimary, _rcFeedHdr, StringAlignment.Near, false);

            bool showLogFb = (_copyLogFeedbackUntil > now);
            DrawGhostButton(g, t, s, _rcCopyLog, showLogFb ? "Copied" : "Copy", _hoverId == HIT_COPY_LOG, _pressedId == HIT_COPY_LOG, showLogFb ? t.Emerald : t.TextSecondary);
            DrawGhostButton(g, t, s, _rcClearLog, "Clear", _hoverId == HIT_CLEAR_LOG, _pressedId == HIT_CLEAR_LOG, t.TextSecondary);

            DrawActivityFeed(g, t, s, glass);

            // 6. Footer
            DrawText(g, "Kill-switch: Ctrl+Alt+Pause", _fSmall, t.TextMuted, _rcFooter, StringAlignment.Near, false);
            bool quitHov = (_hoverId == HIT_QUIT);
            Color quitFill = quitHov ? t.CoralBg : t.TileFill;
            Color quitBd = quitHov ? t.CoralBorder : t.TileBorder;
            Color quitFg = quitHov ? t.Coral : t.TextSecondary;
            FillRoundRect(g, _rcQuit, 6f * s, quitFill, quitBd, 1f);
            DrawText(g, "Quit", _fSmall, quitFg, _rcQuit, StringAlignment.Center, false);
        }

        private void DrawStatusPill(Graphics g, TrayTheme t, float s)
        {
            int st = TrayUi.GetVisualState();
            string label = "ACTIVE";
            Color fg = t.Emerald;
            Color bg = t.EmeraldBg;
            Color bd = t.EmeraldBorder;
            bool pulse = (st == TrayUi.STATE_ACTIVE);

            if (st == TrayUi.STATE_PAUSED)
            {
                label = "PAUSED";
                fg = t.Coral;
                bg = t.CoralBg;
                bd = t.CoralBorder;
            }
            else if (st == TrayUi.STATE_READONLY)
            {
                label = "READ-ONLY";
                fg = t.Amber;
                bg = t.AmberBg;
                bd = t.AmberBorder;
            }

            FillRoundRect(g, _rcBadge, 8f * s, bg, bd, 1f);

            float dotSz = 6.5f * s;
            float gap = 6.5f * s;
            SizeF lblSz;
            using (StringFormat mf = new StringFormat(StringFormat.GenericTypographic))
                lblSz = g.MeasureString(label, _fBold, 200, mf);
            float totalW = dotSz + gap + lblSz.Width;
            float startX = _rcBadge.X + Math.Max(8f * s, (_rcBadge.Width - totalW) * 0.5f);
            float dotY = _rcBadge.Y + (_rcBadge.Height - dotSz) * 0.5f;
            using (SolidBrush haloBr = new SolidBrush(Color.FromArgb(pulse ? 110 : 65, fg.R, fg.G, fg.B)))
                g.FillEllipse(haloBr, startX - 2.5f * s, dotY - 2.5f * s, dotSz + 5f * s, dotSz + 5f * s);
            using (SolidBrush dotBr = new SolidBrush(fg))
                g.FillEllipse(dotBr, startX, dotY, dotSz, dotSz);

            RectangleF txtRc = new RectangleF(startX + dotSz + gap - 2f * s, _rcBadge.Y, _rcBadge.Right - (startX + dotSz + gap) + 2f * s, _rcBadge.Height);
            DrawText(g, label, _fBold, fg, txtRc, StringAlignment.Near, false);
        }

        private void DrawThemeToggleButton(Graphics g, TrayTheme t, float s)
        {
            bool hov = (_hoverId == HIT_THEME);
            if (hov) FillRoundRect(g, _rcTheme, 7f * s, t.IconBtnHover, Color.Transparent, 0f);
            Color fg = hov ? t.TextPrimary : t.TextMuted;
            float cx = _rcTheme.X + _rcTheme.Width * 0.5f;
            float cy = _rcTheme.Y + _rcTheme.Height * 0.5f;

            if (t.IsDark)
            {
                // Draw crisp Sun icon (indicates clicking switches to Light theme)
                float r = 3.4f * s;
                using (Pen p = new Pen(fg, Math.Max(1.2f, 1.4f * s)))
                {
                    p.StartCap = LineCap.Round;
                    p.EndCap = LineCap.Round;
                    g.DrawEllipse(p, cx - r, cy - r, r * 2f, r * 2f);
                    float r1 = 5.4f * s;
                    float r2 = 7.2f * s;
                    for (int i = 0; i < 8; i++)
                    {
                        double ang = i * (Math.PI / 4.0);
                        float cos = (float)Math.Cos(ang);
                        float sin = (float)Math.Sin(ang);
                        g.DrawLine(p, cx + cos * r1, cy + sin * r1, cx + cos * r2, cy + sin * r2);
                    }
                }
            }
            else
            {
                // Draw crisp Crescent Moon icon (indicates clicking switches to Dark theme)
                using (GraphicsPath moon = new GraphicsPath())
                {
                    float r = 6.4f * s;
                    moon.AddArc(cx - r, cy - r, r * 2f, r * 2f, 32f, 276f);
                    float ir = 5.4f * s;
                    moon.AddArc(cx - ir + 3.0f * s, cy - ir - 1.5f * s, ir * 2f, ir * 2f, 282f, -214f);
                    moon.CloseFigure();
                    using (SolidBrush br = new SolidBrush(fg))
                        g.FillPath(br, moon);
                }
            }
        }

        private void DrawCloseButton(Graphics g, TrayTheme t, float s)
        {
            bool hov = (_hoverId == HIT_CLOSE);
            if (hov) FillRoundRect(g, _rcClose, 7f * s, t.IconBtnHover, Color.Transparent, 0f);
            Color fg = hov ? t.TextPrimary : t.TextMuted;
            float cx = _rcClose.X + _rcClose.Width * 0.5f;
            float cy = _rcClose.Y + _rcClose.Height * 0.5f;
            float d = 4.8f * s;
            using (Pen p = new Pen(fg, Math.Max(1.3f, 1.5f * s)))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                g.DrawLine(p, cx - d, cy - d, cx + d, cy + d);
                g.DrawLine(p, cx + d, cy - d, cx - d, cy + d);
            }
        }

        private void DrawPauseTile(Graphics g, TrayTheme t, float s)
        {
            bool paused = Program.IsUiPaused;
            bool hov = (_hoverId == HIT_PAUSE);
            bool prs = (_pressedId == HIT_PAUSE);

            Color fill = paused
                ? (hov ? t.PausedTileHover : t.PausedTileFill)
                : (prs ? t.TilePressed : (hov ? t.TileHover : t.TileFill));
            Color bd = paused ? t.Coral : (hov ? t.TileBorderHover : t.TileBorder);
            Color fg = paused ? (t.IsDark ? Color.White : t.Coral) : t.TextPrimary;

            FillRoundRect(g, _rcPause, 10f * s, fill, bd, paused ? 1.4f : 1f);

            float ix = _rcPause.X + 18f * s;
            float icy = _rcPause.Y + _rcPause.Height * 0.5f;
            if (!paused)
            {
                // Outlined rounded pause bars "||" matching Fluent 2 mockup
                float bw = 4.2f * s;
                float bh = 15.5f * s;
                float by = icy - bh * 0.5f;
                using (Pen p = new Pen(fg, Math.Max(1.2f, 1.4f * s)))
                {
                    using (GraphicsPath b1 = TrayIconRenderer.CreateRoundedRectPath(ix, by, bw, bh, 1.6f * s))
                        g.DrawPath(p, b1);
                    using (GraphicsPath b2 = TrayIconRenderer.CreateRoundedRectPath(ix + 7.2f * s, by, bw, bh, 1.6f * s))
                        g.DrawPath(p, b2);
                }
            }
            else
            {
                // Crisp play triangle when paused
                PointF[] tri = new PointF[]
                {
                    new PointF(ix + 1f * s, icy - 7f * s),
                    new PointF(ix + 12.5f * s, icy),
                    new PointF(ix + 1f * s, icy + 7f * s),
                };
                using (SolidBrush br = new SolidBrush(fg))
                    g.FillPolygon(br, tri);
            }

            RectangleF txtRc = new RectangleF(_rcPause.X + 42f * s, _rcPause.Y, _rcPause.Width - 52f * s, _rcPause.Height);
            DrawText(g, paused ? "Resume Agent" : "Pause Agent", _fSection, fg, txtRc, StringAlignment.Near, false);
        }

        private void DrawReadOnlyTile(Graphics g, TrayTheme t, float s)
        {
            bool ro = Program.IsUiReadOnly;
            bool hov = (_hoverId == HIT_READONLY);
            bool prs = (_pressedId == HIT_READONLY);

            Color fill = prs ? t.TilePressed : (hov ? t.TileHover : t.TileFill);
            Color bd = ro ? t.AmberBorder : (hov ? t.TileBorderHover : t.TileBorder);
            FillRoundRect(g, _rcReadOnly, 10f * s, fill, bd, ro ? 1.3f : 1f);

            RectangleF lblRc = new RectangleF(_rcReadOnly.X + 16f * s, _rcReadOnly.Y, _rcToggle.X - _rcReadOnly.X - 22f * s, _rcReadOnly.Height);
            DrawText(g, "Read-Only", _fSection, t.TextPrimary, lblRc, StringAlignment.Near, false);

            // Authentic Windows 11 pill ToggleSwitch
            float trR = _rcToggle.Height * 0.5f;
            Color trFill = ro ? t.Amber : t.ToggleTrackOff;
            Color trBd = ro ? t.Amber : t.ToggleBorderOff;
            FillRoundRect(g, _rcToggle, trR, trFill, trBd, ro ? 1f : 1.2f);

            float knobSz = (hov ? 14.8f : 13.6f) * s;
            float pad = (_rcToggle.Height - knobSz) * 0.5f;
            float knobX = ro ? (_rcToggle.Right - pad - knobSz) : (_rcToggle.X + pad);
            float knobY = _rcToggle.Y + pad;
            using (SolidBrush kBr = new SolidBrush(ro ? t.ToggleKnobOn : t.ToggleKnobOff))
                g.FillEllipse(kBr, knobX, knobY, knobSz, knobSz);
        }

        private void DrawSegmentedProfile(Graphics g, TrayTheme t, float s, bool glass)
        {
            FillRoundRect(g, _rcSegTrack, 13f * s, glass ? t.WellFill : t.WellFillOpaque, t.WellBorder, 1f);
            string curProf = _ctx.SelectedProfile;
            int activeIdx = 0;
            for (int i = 0; i < 3; i++)
                if (McpConfigBuilder.Profiles[i] == curProf) activeIdx = i;

            // Hairline separator between non-adjacent unselected segments
            using (Pen sepPen = new Pen(t.Divider, 1f))
            {
                for (int i = 1; i < 3; i++)
                {
                    if (activeIdx != i - 1 && activeIdx != i)
                    {
                        float sx = _rcProfs[i].X;
                        g.DrawLine(sepPen, sx, _rcSegTrack.Y + 6f * s, sx, _rcSegTrack.Bottom - 6f * s);
                    }
                }
            }

            for (int i = 0; i < 3; i++)
            {
                bool active = (i == activeIdx);
                bool hov = (_hoverId == HIT_PROF_BASE + i);
                if (active)
                {
                    RectangleF pillRc = new RectangleF(_rcProfs[i].X + 1.5f * s, _rcProfs[i].Y + 1.5f * s, _rcProfs[i].Width - 3f * s, _rcProfs[i].Height - 3f * s);
                    FillRoundRect(g, pillRc, pillRc.Height * 0.5f, t.Accent, Color.Transparent, 0f);
                }
                else if (hov)
                {
                    RectangleF hovRc = new RectangleF(_rcProfs[i].X + 2f * s, _rcProfs[i].Y + 2f * s, _rcProfs[i].Width - 4f * s, _rcProfs[i].Height - 4f * s);
                    FillRoundRect(g, hovRc, hovRc.Height * 0.5f, t.IconBtnHover, Color.Transparent, 0f);
                }
                Color fg = active ? t.AccentText : (hov ? t.TextPrimary : t.TextMuted);
                DrawText(g, McpConfigBuilder.Profiles[i], active ? _fBold : _fSmall, fg, _rcProfs[i], StringAlignment.Center, false);
            }
        }

        private void DrawGhostButton(Graphics g, TrayTheme t, float s, Rectangle rc, string text, bool hov, bool prs, Color fg)
        {
            Color fill = prs ? t.TilePressed : (hov ? t.TileHover : t.TileFill);
            Color bd = hov ? t.TileBorderHover : t.TileBorder;
            FillRoundRect(g, rc, 6f * s, fill, bd, 1f);
            DrawText(g, text, _fSmall, hov ? t.TextPrimary : fg, rc, StringAlignment.Center, false);
        }

        private void DrawActivityFeed(Graphics g, TrayTheme t, float s, bool glass)
        {
            FillRoundRect(g, _rcFeedWell, 8f * s, glass ? t.WellFill : t.WellFillOpaque, t.WellBorder, 1f);

            if (_entries.Count == 0)
            {
                RectangleF emptyRc = new RectangleF(_rcFeedWell.X + 12f * s, _rcFeedWell.Y, _rcFeedWell.Width - 24f * s, _rcFeedWell.Height);
                DrawText(g, "Waiting for MCP / CLI commands...", _fMonoSmall, t.TextMuted, emptyRc, StringAlignment.Near, true);
                return;
            }

            float padY = 5.5f * s;
            float rowH = 21f * s;
            int start = _feedScroll;
            int end = Math.Min(_entries.Count, start + FEED_VISIBLE_ROWS);
            bool hasScroll = (_entries.Count > FEED_VISIBLE_ROWS);
            float rightMargin = hasScroll ? 12f * s : 6f * s;

            float xTime = _rcFeedWell.X + 12f * s;
            float wTime = 66f * s;
            float xAct = xTime + wTime + 6f * s;
            float wAct = 114f * s;
            float xMs = xAct + wAct + 4f * s;
            float wMs = 56f * s;
            float xSt = xMs + wMs + 12f * s;
            float wSt = Math.Max(48f * s, _rcFeedWell.Right - rightMargin - xSt);

            for (int i = start; i < end; i++)
            {
                ActionLogEntry e = _entries[i];
                float ry = _rcFeedWell.Y + padY + (i - start) * rowH;

                DateTime local = new DateTime(e.UtcTicks, DateTimeKind.Utc).ToLocalTime();
                string ts = local.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                string ms = e.ExecMs.ToString(CultureInfo.InvariantCulture) + "ms";

                string stText;
                Color stCol;
                if (e.Ok)
                {
                    if (e.Action == "tray_pause" || e.Action == "hw_kill_pause") { stText = "PAUSED"; stCol = t.Coral; }
                    else if (e.Action == "tray_readonly_on") { stText = "RO"; stCol = t.Amber; }
                    else { stText = "OK"; stCol = t.Emerald; }
                }
                else
                {
                    if (e.ShortErr == "read_only_mode") { stText = "RO"; stCol = t.Amber; }
                    else if (e.ShortErr == "user_interrupted") { stText = "PAUSED"; stCol = t.Coral; }
                    else { stText = "ERR"; stCol = t.Coral; }
                }

                DrawText(g, ts, _fMonoSmall, t.TextMuted, new RectangleF(xTime, ry, wTime, rowH), StringAlignment.Near, false);
                DrawText(g, e.Action, _fMonoSmall, t.TextPrimary, new RectangleF(xAct, ry, wAct, rowH), StringAlignment.Near, true);
                DrawText(g, ms, _fMonoSmall, t.TextSecondary, new RectangleF(xMs, ry, wMs, rowH), StringAlignment.Far, false);
                DrawText(g, stText, _fMonoSmall, stCol, new RectangleF(xSt, ry, wSt, rowH), StringAlignment.Near, true);
            }

            if (hasScroll)
            {
                float trackH = _rcFeedWell.Height - 12f * s;
                float thumbH = Math.Max(18f * s, trackH * ((float)FEED_VISIBLE_ROWS / (float)_entries.Count));
                int maxScroll = Math.Max(1, _entries.Count - FEED_VISIBLE_ROWS);
                float ratio = (float)_feedScroll / (float)maxScroll;
                float thumbY = _rcFeedWell.Y + 6f * s + ratio * (trackH - thumbH);
                RectangleF thumbRc = new RectangleF(_rcFeedWell.Right - 7f * s, thumbY, 3.5f * s, thumbH);
                FillRoundRect(g, thumbRc, 1.75f * s, t.ScrollThumb, Color.Transparent, 0f);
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
