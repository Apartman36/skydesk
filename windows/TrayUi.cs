using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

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

        public const uint WM_CANCELMODE = 0x001Fu;
        public const uint WM_ENDSESSION = 0x0016u;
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

        private static bool IsTruthyEnv(string name)
        {
            string v = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrEmpty(v)) return false;
            string s = v.Trim().ToLowerInvariant();
            return s != "0" && s != "false" && s != "no" && s != "off";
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

    internal static class TrayIconRenderer
    {
        public static readonly Color ColIdle = Color.FromArgb(14, 165, 233);      // #0EA5E9
        public static readonly Color ColActive = Color.FromArgb(16, 185, 129);    // #10B981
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

        private static GraphicsPath CreateRoundedRectPath(float x, float y, float w, float h, float r)
        {
            float d = r * 2f;
            GraphicsPath gp = new GraphicsPath();
            gp.AddArc(x, y, d, d, 180f, 90f);
            gp.AddArc(x + w - d, y, d, d, 270f, 90f);
            gp.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
            gp.AddArc(x, y + h - d, d, d, 90f, 90f);
            gp.CloseFigure();
            return gp;
        }

        public static Icon RenderStateIcon(int state, int size)
        {
            int px = size < 16 ? 16 : (size > 64 ? 64 : size);
            Color accent = ColIdle;
            if (state == TrayUi.STATE_ACTIVE) accent = ColActive;
            else if (state == TrayUi.STATE_PAUSED) accent = ColPaused;
            else if (state == TrayUi.STATE_READONLY) accent = ColReadOnly;

            using (Bitmap bmp = new Bitmap(px, px, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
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
                        // Solid red badge inner tint + crisp white pause bars "||" for colorblind accessibility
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
                        // Simplified SkyDesk viewport frame + geometric cursor wing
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

    internal sealed class DarkColorTable : ProfessionalColorTable
    {
        private static readonly Color Bg = Color.FromArgb(30, 41, 59);
        private static readonly Color Sel = Color.FromArgb(51, 65, 85);
        private static readonly Color Border = Color.FromArgb(71, 85, 105);

        public override Color ToolStripDropDownBackground { get { return Bg; } }
        public override Color ImageMarginGradientBegin { get { return Bg; } }
        public override Color ImageMarginGradientMiddle { get { return Bg; } }
        public override Color ImageMarginGradientEnd { get { return Bg; } }
        public override Color MenuBorder { get { return Border; } }
        public override Color MenuItemBorder { get { return Color.FromArgb(14, 165, 233); } }
        public override Color MenuItemSelected { get { return Sel; } }
        public override Color MenuItemSelectedGradientBegin { get { return Sel; } }
        public override Color MenuItemSelectedGradientEnd { get { return Sel; } }
        public override Color SeparatorDark { get { return Border; } }
        public override Color SeparatorLight { get { return Bg; } }
        public override Color CheckBackground { get { return Color.FromArgb(14, 165, 233); } }
        public override Color CheckSelectedBackground { get { return Color.FromArgb(56, 189, 248); } }
    }

    internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColorTable()) { RoundedEdges = false; }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Color.FromArgb(248, 250, 252) : Color.FromArgb(148, 163, 184);
            base.OnRenderItemText(e);
        }
        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Color.FromArgb(148, 163, 184);
            base.OnRenderArrow(e);
        }
    }

    internal sealed class DarkCardPanel : Panel
    {
        private static readonly Color BorderCol = Color.FromArgb(51, 65, 85);

        public DarkCardPanel()
        {
            DoubleBuffered = true;
            BackColor = Color.FromArgb(30, 41, 59);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (Pen p = new Pen(BorderCol, 1f))
            {
                e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
            }
        }
    }

    internal sealed class ActionFeedBox : ListBox
    {
        private static readonly Color BgCol = Color.FromArgb(11, 18, 32);
        private static readonly Color AltBgCol = Color.FromArgb(15, 23, 42);
        private static readonly Color ColTime = Color.FromArgb(100, 116, 139);
        private static readonly Color ColAct = Color.FromArgb(248, 250, 252);
        private static readonly Color ColMs = Color.FromArgb(148, 163, 184);
        private static readonly Color ColOk = Color.FromArgb(16, 185, 129);
        private static readonly Color ColErr = Color.FromArgb(239, 68, 68);
        private float _scale = 1.0f;

        public ActionFeedBox()
        {
            DrawMode = DrawMode.OwnerDrawFixed;
            BorderStyle = BorderStyle.None;
            IntegralHeight = false;
            BackColor = BgCol;
            ForeColor = ColAct;
            SelectionMode = SelectionMode.None;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void SetScale(float scale)
        {
            _scale = scale;
            ItemHeight = Math.Max(16, (int)Math.Round(20.0f * scale));
        }

        private int S(int px) { return (int)Math.Round(px * _scale); }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            Color rowBg = (e.Index >= 0 && (e.Index & 1) == 1) ? AltBgCol : BgCol;
            using (SolidBrush br = new SolidBrush(rowBg))
                e.Graphics.FillRectangle(br, e.Bounds);

            if (e.Index < 0 || e.Index >= Items.Count) return;
            object item = Items[e.Index];
            TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;

            ActionLogEntry entry = item as ActionLogEntry;
            if (entry == null)
            {
                Rectangle emptyRc = new Rectangle(e.Bounds.X + S(6), e.Bounds.Y, Math.Max(10, e.Bounds.Width - S(12)), e.Bounds.Height);
                TextRenderer.DrawText(e.Graphics, item.ToString(), Font, emptyRc, ColTime, flags);
                return;
            }

            DateTime local = new DateTime(entry.UtcTicks, DateTimeKind.Utc).ToLocalTime();
            string ts = local.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            string ms = entry.ExecMs.ToString(CultureInfo.InvariantCulture) + "ms";
            string st = entry.Ok ? "OK" : ("ERR " + (entry.ShortErr ?? "err"));

            int x = e.Bounds.X + S(6);
            int y = e.Bounds.Y;
            int h = e.Bounds.Height;
            int wTime = S(66);
            int wAct = S(116);
            int wMs = S(58);
            int wSt = Math.Max(S(50), e.Bounds.Width - (wTime + wAct + wMs + S(18)));

            TextRenderer.DrawText(e.Graphics, ts, Font, new Rectangle(x, y, wTime, h), ColTime, flags);
            x += wTime + S(4);
            TextRenderer.DrawText(e.Graphics, entry.Action, Font, new Rectangle(x, y, wAct, h), ColAct, flags);
            x += wAct + S(4);
            TextRenderer.DrawText(e.Graphics, ms, Font, new Rectangle(x, y, wMs, h), ColMs, flags | TextFormatFlags.Right);
            x += wMs + S(8);
            TextRenderer.DrawText(e.Graphics, st, Font, new Rectangle(x, y, wSt, h), entry.Ok ? ColOk : ColErr, flags);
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

        public string SelectedProfile
        {
            get { return _selectedProfile; }
            set { _selectedProfile = value; }
        }

        public TrayContext(int port, bool allowCapture)
        {
            _port = port;
            _allowCapture = allowCapture;

            try
            {
                _msgWin = new TrayMessageWindow(this, port);

                int iconPx = Win32.GetSystemMetrics(49 /* SM_CXSMICON */);
                if (iconPx < 16 || iconPx > 48) iconPx = 16;
                for (int s = 0; s < 4; s++) _stateIcons[s] = TrayIconRenderer.RenderStateIcon(s, iconPx);
                _windowIcon = TrayIconRenderer.RenderStateIcon(TrayUi.STATE_IDLE, 32);

                _menu = new ContextMenuStrip();
                _menu.Renderer = new DarkMenuRenderer();
                _menu.ShowImageMargin = true;
                _menu.BackColor = Color.FromArgb(30, 41, 59);
                _menu.ForeColor = Color.FromArgb(248, 250, 252);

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

                _miStatus = new ToolStripMenuItem("127.0.0.1:" + _port + " | Listening");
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
            return "LISTENING";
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
        private static readonly Color ColBg = Color.FromArgb(15, 23, 42);
        private static readonly Color ColCard = Color.FromArgb(30, 41, 59);
        private static readonly Color ColBtnIdle = Color.FromArgb(30, 41, 59);
        private static readonly Color ColBtnBorder = Color.FromArgb(71, 85, 105);
        private static readonly Color ColSky = Color.FromArgb(14, 165, 233);
        private static readonly Color ColEmerald = Color.FromArgb(16, 185, 129);
        private static readonly Color ColRed = Color.FromArgb(239, 68, 68);
        private static readonly Color ColAmber = Color.FromArgb(245, 158, 11);
        private static readonly Color ColText = Color.FromArgb(248, 250, 252);
        private static readonly Color ColSub = Color.FromArgb(148, 163, 184);
        private static readonly Color ColMuted = Color.FromArgb(100, 116, 139);

        private readonly TrayContext _ctx;
        private readonly int _port;
        private readonly bool _allowCapture;
        private float _scale = 1.0f;
        private bool _suppressDpiReposition = false;

        private Font _fTitle;
        private Font _fSection;
        private Font _fBold;
        private Font _fReg;
        private Font _fSmall;
        private Font _fMono;

        private readonly DarkCardPanel _cardStatus;
        private readonly Label _lblTitle;
        private readonly Label _lblBadge;
        private readonly Label _lblMetrics;
        private readonly Label _lblContext;

        private readonly Button _btnPause;
        private readonly Button _btnReadOnly;

        private readonly DarkCardPanel _cardMcp;
        private readonly Label _lblMcpHdr;
        private readonly Button[] _btnProfiles = new Button[3];
        private readonly Button[] _btnClients = new Button[6];
        private readonly Label _lblMcpHint;
        private readonly Button _btnCopyMcp;

        private readonly DarkCardPanel _cardFeed;
        private readonly Label _lblFeedHdr;
        private readonly Button _btnCopyLog;
        private readonly Button _btnClearLog;
        private readonly ActionFeedBox _feedBox;

        private readonly Label _lblFooter;
        private readonly Button _btnQuit;

        private readonly System.Windows.Forms.Timer _refreshTimer;
        private readonly List<ActionLogEntry> _entries = new List<ActionLogEntry>(32);
        private string _selectedClient = "cursor";
        private long _lastSeenSeq = -1L;
        private long _lastSeenCleared = -1L;
        private int _tickCount = 0;
        private long _copyFeedbackUntilTicks = 0L;
        private string _lastExternalWin = "";

        public ControlPanelForm(TrayContext ctx, int port, bool allowCapture, Icon winIcon)
        {
            _ctx = ctx;
            _port = port;
            _allowCapture = allowCapture;

            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimizeBox = true;
            ShowInTaskbar = true;
            StartPosition = FormStartPosition.Manual;
            KeyPreview = true;
            DoubleBuffered = true;
            BackColor = ColBg;
            ForeColor = ColText;
            Text = "SkyDesk Control Panel";
            if (winIcon != null) Icon = winIcon;

            // 1. Status Card
            _cardStatus = new DarkCardPanel();
            _lblTitle = MakeLabel("SkyDesk v" + Program.AppVersion, ColText);
            _lblBadge = MakeLabel("LISTENING", Color.White);
            _lblBadge.TextAlign = ContentAlignment.MiddleCenter;
            _lblMetrics = MakeLabel("", ColSub);
            _lblContext = MakeLabel("", ColSub);
            _lblContext.AutoEllipsis = true;
            _cardStatus.Controls.Add(_lblTitle);
            _cardStatus.Controls.Add(_lblBadge);
            _cardStatus.Controls.Add(_lblMetrics);
            _cardStatus.Controls.Add(_lblContext);

            // 2. Instant Safety Controls
            _btnPause = MakeFlatButton("PAUSE AGENT", ColRed, Color.White, ColRed);
            _btnPause.Click += delegate(object sender, EventArgs e)
            {
                Program.SetUiPaused(!Program.IsUiPaused, false);
                _ctx.SyncVisualState();
                RefreshImmediate();
            };

            _btnReadOnly = MakeFlatButton("READ-ONLY: OFF", ColBtnIdle, ColText, ColBtnBorder);
            _btnReadOnly.Click += delegate(object sender, EventArgs e)
            {
                Program.SetUiReadOnly(!Program.IsUiReadOnly);
                _ctx.SyncVisualState();
                RefreshImmediate();
            };

            // 3. 1-Click Copy MCP Config Card
            _cardMcp = new DarkCardPanel();
            _lblMcpHdr = MakeLabel("1-Click Copy MCP Config", ColText);
            _cardMcp.Controls.Add(_lblMcpHdr);

            for (int i = 0; i < McpConfigBuilder.Profiles.Length; i++)
            {
                string prof = McpConfigBuilder.Profiles[i];
                Button b = MakeFlatButton(prof, ColBtnIdle, ColSub, ColBtnBorder);
                b.Click += delegate(object sender, EventArgs e)
                {
                    _ctx.SelectedProfile = prof;
                    SyncMcpButtons();
                };
                _btnProfiles[i] = b;
                _cardMcp.Controls.Add(b);
            }

            for (int i = 0; i < McpConfigBuilder.ClientKeys.Length; i++)
            {
                string cKey = McpConfigBuilder.ClientKeys[i];
                Button b = MakeFlatButton(McpConfigBuilder.ClientLabels[i], ColBtnIdle, ColText, ColBtnBorder);
                b.Click += delegate(object sender, EventArgs e)
                {
                    _selectedClient = cKey;
                    SyncMcpButtons();
                };
                _btnClients[i] = b;
                _cardMcp.Controls.Add(b);
            }

            _lblMcpHint = MakeLabel("", ColSub);
            _lblMcpHint.AutoEllipsis = true;
            _btnCopyMcp = MakeFlatButton("Copy Config", ColSky, Color.White, ColSky);
            _btnCopyMcp.Click += delegate(object sender, EventArgs e) { OnCopyMcpClick(); };
            _cardMcp.Controls.Add(_lblMcpHint);
            _cardMcp.Controls.Add(_btnCopyMcp);

            // 4. Live Activity Card
            _cardFeed = new DarkCardPanel();
            _lblFeedHdr = MakeLabel("Live Activity (last 30)", ColText);
            _btnCopyLog = MakeFlatButton("Copy Log", ColBg, ColSub, ColBtnBorder);
            _btnCopyLog.Click += delegate(object sender, EventArgs e) { OnCopyLogClick(); };
            _btnClearLog = MakeFlatButton("Clear", ColBg, ColSub, ColBtnBorder);
            _btnClearLog.Click += delegate(object sender, EventArgs e)
            {
                ActionLogRing.Clear();
                RefreshFeed(true);
            };
            _feedBox = new ActionFeedBox();
            _cardFeed.Controls.Add(_lblFeedHdr);
            _cardFeed.Controls.Add(_btnCopyLog);
            _cardFeed.Controls.Add(_btnClearLog);
            _cardFeed.Controls.Add(_feedBox);

            // 5. Footer
            _lblFooter = MakeLabel("Kill-switch: Ctrl+Alt+Pause | Mouse >40px", ColMuted);
            _btnQuit = MakeFlatButton("Quit Server", ColCard, Color.FromArgb(252, 165, 165), Color.FromArgb(153, 27, 27));
            _btnQuit.Click += delegate(object sender, EventArgs e) { _ctx.RequestQuit(); };

            Controls.Add(_cardStatus);
            Controls.Add(_btnPause);
            Controls.Add(_btnReadOnly);
            Controls.Add(_cardMcp);
            Controls.Add(_cardFeed);
            Controls.Add(_lblFooter);
            Controls.Add(_btnQuit);

            KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) { e.Handled = true; Close(); }
            };

            _refreshTimer = new System.Windows.Forms.Timer();
            _refreshTimer.Interval = 350;
            _refreshTimer.Tick += delegate(object sender, EventArgs e) { OnRefreshTick(); };
        }

        private static Label MakeLabel(string text, Color fg)
        {
            Label l = new Label();
            l.Text = text;
            l.ForeColor = fg;
            l.BackColor = Color.Transparent;
            l.AutoSize = false;
            l.UseMnemonic = false;
            return l;
        }

        private static Button MakeFlatButton(string text, Color bg, Color fg, Color border)
        {
            Button b = new Button();
            b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.BackColor = bg;
            b.ForeColor = fg;
            b.FlatAppearance.BorderColor = border;
            b.FlatAppearance.BorderSize = 1;
            b.UseVisualStyleBackColor = false;
            b.UseMnemonic = false;
            b.Padding = new Padding(0);
            b.TabStop = false;
            b.Cursor = Cursors.Hand;
            return b;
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

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            TrayUi.SetPanelHwnd(Handle);
            try
            {
                int dark = 1;
                if (Win32.DwmSetWindowAttribute(Handle, 20, ref dark, 4) != 0)
                    Win32.DwmSetWindowAttribute(Handle, 19, ref dark, 4);
                int round = 2;
                Win32.DwmSetWindowAttribute(Handle, 33, ref round, 4);
            }
            catch (Exception) { }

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
            SyncMcpButtons();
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
            if (unchecked((uint)m.Msg) == TrayUi.WM_DPICHANGED && m.LParam != IntPtr.Zero)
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

            SuspendLayout();
            try
            {
                _fTitle = new Font("Segoe UI", Math.Max(11f, 15.0f * _scale), FontStyle.Bold, GraphicsUnit.Pixel);
                _fSection = new Font("Segoe UI", Math.Max(10f, 12.5f * _scale), FontStyle.Bold, GraphicsUnit.Pixel);
                _fBold = new Font("Segoe UI", Math.Max(9.5f, 11.5f * _scale), FontStyle.Bold, GraphicsUnit.Pixel);
                _fReg = new Font("Segoe UI", Math.Max(9.5f, 11.5f * _scale), FontStyle.Regular, GraphicsUnit.Pixel);
                _fSmall = new Font("Segoe UI", Math.Max(9f, 10.5f * _scale), FontStyle.Regular, GraphicsUnit.Pixel);
                _fMono = new Font("Consolas", Math.Max(9f, 11.0f * _scale), FontStyle.Regular, GraphicsUnit.Pixel);

                ClientSize = new Size(S(440), S(540));

                // 1. Status Card (y=12..106)
                _cardStatus.Bounds = new Rectangle(S(14), S(12), S(412), S(94));
                _lblTitle.Font = _fTitle;
                _lblTitle.Bounds = new Rectangle(S(12), S(10), S(240), S(24));
                _lblBadge.Font = _fBold;
                _lblBadge.Bounds = new Rectangle(S(294), S(10), S(106), S(24));
                _lblMetrics.Font = _fMono;
                _lblMetrics.Bounds = new Rectangle(S(12), S(42), S(388), S(20));
                _lblContext.Font = _fSmall;
                _lblContext.Bounds = new Rectangle(S(12), S(66), S(388), S(18));

                // 2. Safety Controls (y=116..160)
                _btnPause.Font = _fSection;
                _btnPause.Bounds = new Rectangle(S(14), S(116), S(264), S(44));
                _btnReadOnly.Font = _fBold;
                _btnReadOnly.Bounds = new Rectangle(S(288), S(116), S(138), S(44));

                // 3. MCP Config Card (y=170..306)
                _cardMcp.Bounds = new Rectangle(S(14), S(170), S(412), S(136));
                _lblMcpHdr.Font = _fSection;
                _lblMcpHdr.Bounds = new Rectangle(S(12), S(10), S(196), S(22));
                int[] profX = new int[] { 216, 278, 352 };
                int[] profW = new int[] { 56, 68, 48 };
                for (int i = 0; i < 3; i++)
                {
                    _btnProfiles[i].Font = _fSmall;
                    _btnProfiles[i].Bounds = new Rectangle(S(profX[i]), S(9), S(profW[i]), S(24));
                }
                for (int i = 0; i < 6; i++)
                {
                    int col = i % 3;
                    int row = i / 3;
                    _btnClients[i].Font = _fReg;
                    _btnClients[i].Bounds = new Rectangle(S(12 + col * 132), S(42 + row * 31), S(124), S(26));
                }
                _lblMcpHint.Font = _fSmall;
                _lblMcpHint.Bounds = new Rectangle(S(12), S(108), S(284), S(20));
                _btnCopyMcp.Font = _fBold;
                _btnCopyMcp.Bounds = new Rectangle(S(302), S(104), S(98), S(24));

                // 4. Live Activity Card (y=316..498)
                _cardFeed.Bounds = new Rectangle(S(14), S(316), S(412), S(182));
                _lblFeedHdr.Font = _fSection;
                _lblFeedHdr.Bounds = new Rectangle(S(12), S(9), S(210), S(22));
                _btnCopyLog.Font = _fSmall;
                _btnCopyLog.Bounds = new Rectangle(S(264), S(7), S(76), S(24));
                _btnClearLog.Font = _fSmall;
                _btnClearLog.Bounds = new Rectangle(S(346), S(7), S(54), S(24));
                _feedBox.Font = _fMono;
                _feedBox.SetScale(_scale);
                _feedBox.Bounds = new Rectangle(S(10), S(37), S(392), S(135));

                // 5. Footer (y=506..532)
                _lblFooter.Font = _fSmall;
                _lblFooter.Bounds = new Rectangle(S(14), S(510), S(300), S(18));
                _btnQuit.Font = _fSmall;
                _btnQuit.Bounds = new Rectangle(S(326), S(506), S(100), S(26));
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
            }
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

            int margin = S(12);
            int x = mi.rcWork.Right - Width - margin;
            int y = mi.rcWork.Bottom - Height - margin;
            if (x < mi.rcWork.Left + margin) x = mi.rcWork.Left + margin;
            if (y < mi.rcWork.Top + margin) y = mi.rcWork.Top + margin;
            Location = new Point(x, y);
        }

        private void SyncMcpButtons()
        {
            string curProf = _ctx.SelectedProfile;
            for (int i = 0; i < McpConfigBuilder.Profiles.Length; i++)
            {
                bool active = (McpConfigBuilder.Profiles[i] == curProf);
                _btnProfiles[i].BackColor = active ? ColSky : ColBg;
                _btnProfiles[i].ForeColor = active ? Color.White : ColSub;
                _btnProfiles[i].FlatAppearance.BorderColor = active ? ColSky : ColBtnBorder;
            }
            for (int i = 0; i < McpConfigBuilder.ClientKeys.Length; i++)
            {
                bool active = (McpConfigBuilder.ClientKeys[i] == _selectedClient);
                _btnClients[i].BackColor = active ? Color.FromArgb(12, 74, 110) : ColBg;
                _btnClients[i].ForeColor = active ? Color.White : ColText;
                _btnClients[i].FlatAppearance.BorderColor = active ? ColSky : ColBtnBorder;
            }
            if (DateTime.UtcNow.Ticks >= _copyFeedbackUntilTicks)
            {
                _lblMcpHint.ForeColor = ColSub;
                _lblMcpHint.Text = McpConfigBuilder.GetClientPathHint(_selectedClient);
                _btnCopyMcp.BackColor = ColSky;
                _btnCopyMcp.FlatAppearance.BorderColor = ColSky;
                _btnCopyMcp.Text = "Copy Config";
            }
        }

        private void OnCopyMcpClick()
        {
            string snip = McpConfigBuilder.BuildSnippet(_selectedClient, _ctx.SelectedProfile, _port);
            bool ok = TrayUi.CopyToClipboardSafe(snip);
            string label = _selectedClient;
            for (int i = 0; i < McpConfigBuilder.ClientKeys.Length; i++)
                if (McpConfigBuilder.ClientKeys[i] == _selectedClient) { label = McpConfigBuilder.ClientLabels[i]; break; }
            _copyFeedbackUntilTicks = DateTime.UtcNow.Ticks + 2200L * TimeSpan.TicksPerMillisecond;
            if (ok)
            {
                _lblMcpHint.ForeColor = ColEmerald;
                _lblMcpHint.Text = "Copied! " + label + " (" + _ctx.SelectedProfile + ")";
                _btnCopyMcp.BackColor = ColEmerald;
                _btnCopyMcp.FlatAppearance.BorderColor = ColEmerald;
                _btnCopyMcp.Text = "Copied!";
            }
            else
            {
                _lblMcpHint.ForeColor = ColRed;
                _lblMcpHint.Text = "Clipboard busy, retry";
            }
        }

        private void OnCopyLogClick()
        {
            string text = ActionLogRing.FormatEntries(_entries);
            if (string.IsNullOrEmpty(text)) return;
            if (TrayUi.CopyToClipboardSafe(text))
            {
                _btnCopyLog.Text = "Copied!";
                _btnCopyLog.ForeColor = ColEmerald;
                _copyFeedbackUntilTicks = DateTime.UtcNow.Ticks + 1800L * TimeSpan.TicksPerMillisecond;
            }
        }

        public void RefreshImmediate()
        {
            SyncStatusAndControls();
            RefreshSlowMetrics();
            RefreshFeed(false);
        }

        private void OnRefreshTick()
        {
            _tickCount++;
            SyncStatusAndControls();
            if ((_tickCount % 3) == 0) RefreshSlowMetrics();
            RefreshFeed(false);
            if (_copyFeedbackUntilTicks > 0L && DateTime.UtcNow.Ticks >= _copyFeedbackUntilTicks)
            {
                _copyFeedbackUntilTicks = 0L;
                SyncMcpButtons();
                _btnCopyLog.Text = "Copy Log";
                _btnCopyLog.ForeColor = ColSub;
            }
        }

        private void SyncStatusAndControls()
        {
            int st = TrayUi.GetVisualState();
            if (st == TrayUi.STATE_PAUSED)
            {
                _lblBadge.Text = "PAUSED";
                _lblBadge.BackColor = ColRed;
                _lblBadge.ForeColor = Color.White;
            }
            else if (st == TrayUi.STATE_READONLY)
            {
                _lblBadge.Text = "READ-ONLY";
                _lblBadge.BackColor = ColAmber;
                _lblBadge.ForeColor = ColBg;
            }
            else if (st == TrayUi.STATE_ACTIVE)
            {
                _lblBadge.Text = "ACTIVE";
                _lblBadge.BackColor = ColEmerald;
                _lblBadge.ForeColor = Color.White;
            }
            else
            {
                _lblBadge.Text = "LISTENING";
                _lblBadge.BackColor = ColSky;
                _lblBadge.ForeColor = Color.White;
            }

            bool paused = Program.IsUiPaused;
            _btnPause.Text = paused ? "RESUME AGENT" : "PAUSE AGENT";
            _btnPause.BackColor = paused ? ColEmerald : ColRed;
            _btnPause.FlatAppearance.BorderColor = paused ? ColEmerald : ColRed;

            bool ro = Program.IsUiReadOnly;
            _btnReadOnly.Text = ro ? "READ-ONLY: ON" : "READ-ONLY: OFF";
            _btnReadOnly.BackColor = ro ? ColAmber : ColBtnIdle;
            _btnReadOnly.ForeColor = ro ? ColBg : ColText;
            _btnReadOnly.FlatAppearance.BorderColor = ro ? ColAmber : ColBtnBorder;
        }

        private void RefreshSlowMetrics()
        {
            double ramMb = Win32.GetSelfRamMb();
            _lblMetrics.Text = string.Format(
                CultureInfo.InvariantCulture,
                "127.0.0.1:{0}   PID {1}   RAM {2:0.0} MB",
                _port, Program.SelfPid, ramMb);

            string ctxSuffix;
            if (Program.IsDesktopLockedSafe())
            {
                ctxSuffix = "[Desktop Locked]";
            }
            else
            {
                IntPtr fg = Win32.GetForegroundWindow();
                if (fg != IntPtr.Zero && fg != Handle)
                {
                    string t = Win32.GetWindowTitle(fg);
                    if (!string.IsNullOrEmpty(t)) _lastExternalWin = t;
                }
                if (fg == Handle && !string.IsNullOrEmpty(_lastExternalWin))
                    ctxSuffix = _lastExternalWin + " (last)";
                else if (!string.IsNullOrEmpty(_lastExternalWin))
                    ctxSuffix = _lastExternalWin;
                else
                    ctxSuffix = "Desktop";
            }
            string elevLabel = (Win32.SelfRid >= 0x3000) ? "Elevated (Admin)" : "Non-Elevated (UIPI-safe)";
            _lblContext.Text = elevLabel + " | " + ctxSuffix;
        }

        private void RefreshFeed(bool force)
        {
            long curSeq = ActionLogRing.WriteSeq;
            long curCleared = ActionLogRing.ClearedSeq;
            if (!force && curSeq == _lastSeenSeq && curCleared == _lastSeenCleared) return;
            long snapSeq, snapCleared;
            ActionLogRing.Snapshot(_entries, 30, out snapSeq, out snapCleared);
            _lastSeenSeq = snapSeq;
            _lastSeenCleared = snapCleared;

            _feedBox.BeginUpdate();
            _feedBox.Items.Clear();
            if (_entries.Count == 0)
            {
                _feedBox.Items.Add("Waiting for MCP / CLI commands...");
            }
            else
            {
                for (int i = 0; i < _entries.Count; i++) _feedBox.Items.Add(_entries[i]);
            }
            _feedBox.EndUpdate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _refreshTimer.Stop(); _refreshTimer.Dispose(); } catch (Exception) { }
            }
            base.Dispose(disposing);
            if (disposing)
            {
                DisposeFonts();
            }
        }
    }
}
