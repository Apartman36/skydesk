using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace WinSshGui
{
    internal sealed class DibSurface : IDisposable
    {
        public IntPtr Hdc;
        public IntPtr HBitmap;
        public IntPtr OldBitmap;
        public IntPtr Bits;
        public int Width;
        public int Height;
        public int Stride;
        public byte[] HashBuf;

        public void Ensure(int w, int h)
        {
            if (w <= 0 || h <= 0) throw new ArgumentException("Bad DIB");
            if (Hdc != IntPtr.Zero && HBitmap != IntPtr.Zero && Bits != IntPtr.Zero && Width == w && Height == h)
                return;
            Dispose();

            IntPtr memDc = Win32.CreateCompatibleDC(IntPtr.Zero);
            if (memDc == IntPtr.Zero) throw new InvalidOperationException("DIB failed");

            Win32.BITMAPINFO bmi = new Win32.BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(Win32.BITMAPINFOHEADER));
            bmi.bmiHeader.biWidth = w;
            bmi.bmiHeader.biHeight = -h; // top-down 32bpp BGRA
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = 0u; // BI_RGB

            IntPtr bits;
            IntPtr hBmp = Win32.CreateDIBSection(memDc, ref bmi, 0u, out bits, IntPtr.Zero, 0u);
            IntPtr old = (hBmp != IntPtr.Zero && bits != IntPtr.Zero) ? Win32.SelectObject(memDc, hBmp) : IntPtr.Zero;
            if (old == IntPtr.Zero)
            {
                if (hBmp != IntPtr.Zero) Win32.DeleteObject(hBmp);
                Win32.DeleteDC(memDc);
                throw new InvalidOperationException("DIB failed");
            }

            Hdc = memDc;
            HBitmap = hBmp;
            OldBitmap = old;
            Bits = bits;
            Width = w;
            Height = h;
            Stride = w * 4;
            int totalBytes = Stride * h;
            if (HashBuf == null || HashBuf.Length < totalBytes || (HashBuf.Length > totalBytes * 4 && HashBuf.Length > 8 * 1024 * 1024))
                HashBuf = new byte[totalBytes];
        }

        public void Dispose()
        {
            if (Hdc != IntPtr.Zero)
            {
                if (OldBitmap != IntPtr.Zero) Win32.SelectObject(Hdc, OldBitmap);
                if (HBitmap != IntPtr.Zero) Win32.DeleteObject(HBitmap);
                Win32.DeleteDC(Hdc);
            }
            else if (HBitmap != IntPtr.Zero)
            {
                Win32.DeleteObject(HBitmap);
            }
            Hdc = IntPtr.Zero;
            HBitmap = IntPtr.Zero;
            OldBitmap = IntPtr.Zero;
            Bits = IntPtr.Zero;
            Width = 0;
            Height = 0;
            Stride = 0;
            HashBuf = null;
        }
    }

    internal static partial class Win32
    {
        [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr h);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr h);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr dc, [In] ref BITMAPINFO b, uint u, out IntPtr bits, IntPtr s, uint o);
        [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr dc, int x, int y, int w, int h, IntPtr sdc, int sx, int sy, uint r);
        [DllImport("gdi32.dll")] public static extern int SetStretchBltMode(IntPtr dc, int m);
        [DllImport("gdi32.dll")] public static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr p);
        [DllImport("gdi32.dll")] public static extern bool StretchBlt(IntPtr dc, int x, int y, int w, int h, IntPtr sdc, int sx, int sy, int sw, int sh, uint r);
        [DllImport("gdi32.dll")] public static extern bool GdiFlush();

        [StructLayout(LayoutKind.Sequential)] public struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, i1; public int i2, i3; public uint i4, i5; }
        [StructLayout(LayoutKind.Sequential)] public struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint c; }

        public const int STRETCH_HALFTONE = 4;
        public const uint PW_RENDERFULLCONTENT = 0x00000002u;
    }

    internal static partial class Program
    {
        private static readonly object _captureLock = new object();
        private static readonly object _aLock = new object();
        private static readonly DibSurface _capSurface = new DibSurface();
        private static readonly DibSurface _winSurface = new DibSurface();
        private static byte[] _prevFrameBuf;
        private static int _prevFrameW;
        private static int _prevFrameH;
        private static Rectangle _prevFrameBounds;
        private static string _annotId;
        private static IntPtr _aHwnd;
        private static string _aLay;
        private static DateTime _aTime;
        private static Dictionary<int, Dictionary<string, object>> _annotMap;
        private static readonly ImageCodecInfo JpgEnc;
        private static Font _bFont;

        private static Rectangle ResolveCaptureBounds(int mon, bool virt, bool actWin, Rectangle? reg)
        {
            Win32.EnsureThreadDpiAware();
            Rectangle vs = Win32.GetVirtualScreenBounds();
            if (reg.HasValue)
            {
                Rectangle clipped = Rectangle.Intersect(reg.Value, vs);
                if (clipped.Width <= 0 || clipped.Height <= 0)
                    throw new AgentException("invalid_region", "Invalid region", 0, 0);
                return clipped;
            }
            if (actWin)
            {
                IntPtr fg = Win32.GetForegroundWindow();
                Rectangle wr;
                if (fg == IntPtr.Zero || Win32.IsIconic(fg) || !Win32.TryGetWindowRect(fg, out wr))
                    throw new AgentException("invalid_window_rect", "Invalid window rect", 0, 0);
                Rectangle clipped = Rectangle.Intersect(wr, vs);
                if (clipped.Width <= 0 || clipped.Height <= 0)
                    throw new AgentException("invalid_window_rect", "Invalid window rect", 0, 0);
                return clipped;
            }
            if (virt)
            {
                if (vs.Width <= 0 || vs.Height <= 0) throw new AgentException("invalid_monitor", "No monitors", mon, 0);
                return vs;
            }
            if (mon == -1)
            {
                Rectangle pb;
                if (!TryGetPrimaryBounds(out pb)) throw new AgentException("invalid_monitor", "No monitors", -1, 0);
                return pb;
            }
            List<MonitorEntry> mons = Win32.EnumerateMonitors();
            if (mon < 0 || mon >= mons.Count)
                throw new AgentException("invalid_monitor", "Invalid monitor", mon, mons.Count);
            return mons[mon].Bounds;
        }

        private static string ComputeFrameHash(DibSurface surf)
        {
            Win32.GdiFlush();
            int w = surf.Width;
            int h = surf.Height;
            int total = surf.Stride * h;
            byte[] buf = surf.HashBuf;
            Marshal.Copy(surf.Bits, buf, 0, total);
            ulong hash = 14695981039346656037UL;
            hash ^= (uint)w; hash *= 1099511628211UL;
            hash ^= (uint)h; hash *= 1099511628211UL;
            int end8 = total - 7;
            int i = 0;
            for (; i < end8; i += 8)
            {
                ulong p0 = ((ulong)buf[i + 2] << 16) | ((ulong)buf[i + 1] << 8) | buf[i];
                ulong p1 = ((ulong)buf[i + 6] << 16) | ((ulong)buf[i + 5] << 8) | buf[i + 4];
                hash ^= (p0 | (p1 << 24));
                hash *= 1099511628211UL;
            }
            for (; i + 3 < total; i += 4)
            {
                ulong p = ((ulong)buf[i + 2] << 16) | ((ulong)buf[i + 1] << 8) | buf[i];
                hash ^= p;
                hash *= 1099511628211UL;
            }
            hash ^= (hash >> 33);
            hash *= 0xff51afd7ed558ccdUL;
            hash ^= (hash >> 33);
            return hash.ToString("x16", CultureInfo.InvariantCulture);
        }

        private static void CheckBlankOrUniformFrame(DibSurface surf, out bool isBlank, out bool isUniform)
        {
            isBlank = false;
            isUniform = false;
            int w = surf.Width, h = surf.Height;
            byte[] buf = surf.HashBuf;
            if (w <= 0 || h <= 0 || buf == null || buf.Length < surf.Stride * h) return;
            int x0 = w / 20, x1 = Math.Max(x0 + 1, w - x0);
            int y0 = h / 20, y1 = Math.Max(y0 + 1, h - y0);
            int stepX = Math.Max(1, (x1 - x0) / 16);
            int stepY = Math.Max(1, (y1 - y0) / 16);
            int firstIdx = y0 * surf.Stride + x0 * 4;
            byte b0 = buf[firstIdx], g0 = buf[firstIdx + 1], r0 = buf[firstIdx + 2];
            bool allBlack = true;
            bool allUniform = true;
            for (int y = y0; y < y1; y += stepY)
            {
                int row = y * surf.Stride;
                for (int x = x0; x < x1; x += stepX)
                {
                    int idx = row + x * 4;
                    byte b = buf[idx], g = buf[idx + 1], r = buf[idx + 2];
                    if (allBlack && (b > 4 || g > 4 || r > 4)) allBlack = false;
                    if (allUniform && (Math.Abs(b - b0) > 3 || Math.Abs(g - g0) > 3 || Math.Abs(r - r0) > 3)) allUniform = false;
                    if (!allBlack && !allUniform) return;
                }
            }
            isBlank = allBlack;
            isUniform = !allBlack && allUniform;
        }

        private static int[] ComputeDiffBbox(DibSurface surf, Rectangle bounds, double sx, double sy, out double changedRatio)
        {
            changedRatio = 0.0;
            int w = surf.Width, h = surf.Height, total = surf.Stride * h;
            byte[] cur = surf.HashBuf;
            if (w <= 0 || h <= 0 || cur == null || cur.Length < total) return null;

            int[] diffBox = null;
            if (_prevFrameBuf != null && _prevFrameW == w && _prevFrameH == h && _prevFrameBounds == bounds && _prevFrameBuf.Length >= total)
            {
                int step = (w * h > 300000) ? 2 : 1;
                int minX = w, minY = h, maxX = -1, maxY = -1;
                int changedPts = 0, totalPts = 0;
                for (int y = 0; y < h; y += step)
                {
                    int row = y * surf.Stride;
                    for (int x = 0; x < w; x += step)
                    {
                        totalPts++;
                        int idx = row + x * 4;
                        int db = cur[idx] - _prevFrameBuf[idx]; if (db < 0) db = -db;
                        int dg = cur[idx + 1] - _prevFrameBuf[idx + 1]; if (dg < 0) dg = -dg;
                        int dr = cur[idx + 2] - _prevFrameBuf[idx + 2]; if (dr < 0) dr = -dr;
                        if (db + dg + dr > 12)
                        {
                            changedPts++;
                            if (x < minX) minX = x;
                            if (y < minY) minY = y;
                            if (x > maxX) maxX = x;
                            if (y > maxY) maxY = y;
                        }
                    }
                }
                if (maxX >= minX && maxY >= minY)
                {
                    int px = bounds.X + (int)Math.Floor(minX * sx);
                    int py = bounds.Y + (int)Math.Floor(minY * sy);
                    int pw = Math.Max(1, Math.Min(bounds.Right - px, (int)Math.Ceiling((maxX - minX + step) * sx)));
                    int ph = Math.Max(1, Math.Min(bounds.Bottom - py, (int)Math.Ceiling((maxY - minY + step) * sy)));
                    diffBox = new int[] { px, py, pw, ph };
                    changedRatio = (totalPts > 0) ? Math.Round(changedPts / (double)totalPts, 4) : 0.0;
                }
            }

            if (_prevFrameBuf == null || _prevFrameBuf.Length < total || (_prevFrameBuf.Length > total * 4 && _prevFrameBuf.Length > 8 * 1024 * 1024))
                _prevFrameBuf = new byte[total];
            Buffer.BlockCopy(cur, 0, _prevFrameBuf, 0, total);
            _prevFrameW = w;
            _prevFrameH = h;
            _prevFrameBounds = bounds;
            return diffBox;
        }

        private static void CollectFastWin32PasswordRects(IntPtr targetHwnd, List<int[]> dst)
        {
            if (targetHwnd == IntPtr.Zero || Win32.IsHungAppWindow(targetHwnd)) return;
            uint pid;
            uint tid = Win32.GetWindowThreadProcessId(targetHwnd, out pid);
            if (tid == 0u) return;
            Win32.GUITHREADINFO gti = new Win32.GUITHREADINFO();
            gti.cbSize = (uint)Marshal.SizeOf(typeof(Win32.GUITHREADINFO));
            if (Win32.GetGUIThreadInfo(tid, ref gti) && gti.hwndFocus != IntPtr.Zero)
            {
                int style = Win32.GetWindowLong(gti.hwndFocus, -16 /* GWL_STYLE */);
                if ((style & 0x0020 /* ES_PASSWORD */) != 0)
                {
                    Win32.RECT wr;
                    if (Win32.GetWindowRect(gti.hwndFocus, out wr) && wr.Right > wr.Left && wr.Bottom > wr.Top)
                        dst.Add(new int[] { wr.Left, wr.Top, wr.Right - wr.Left, wr.Bottom - wr.Top });
                }
            }
        }

        private static int RedactPasswordRectsOnBitmap(Bitmap outBmp, Rectangle bounds, double sx, double sy, List<int[]> pwdRects)
        {
            if (pwdRects == null || pwdRects.Count == 0) return 0;
            int outW = outBmp.Width, outH = outBmp.Height, redacted = 0;
            using (Graphics g = Graphics.FromImage(outBmp))
            using (SolidBrush maskBrush = new SolidBrush(Color.Black))
            {
                for (int i = 0; i < pwdRects.Count; i++)
                {
                    int[] r = pwdRects[i];
                    if (r == null || r.Length < 4) continue;
                    Rectangle inter = Rectangle.Intersect(new Rectangle(r[0], r[1], r[2], r[3]), bounds);
                    if (inter.Width < 2 || inter.Height < 2) continue;
                    int dx = Math.Max(0, Math.Min(outW - 1, (int)Math.Floor((inter.X - bounds.X) / sx)));
                    int dy = Math.Max(0, Math.Min(outH - 1, (int)Math.Floor((inter.Y - bounds.Y) / sy)));
                    int dw = Math.Max(2, Math.Min(outW - dx, (int)Math.Ceiling(inter.Width / sx)));
                    int dh = Math.Max(2, Math.Min(outH - dy, (int)Math.Ceiling(inter.Height / sy)));
                    g.FillRectangle(maskBrush, dx, dy, dw, dh);
                    redacted++;
                }
            }
            return redacted;
        }

        private static bool BlitSurface(IntPtr dstHdc, int outW, int outH, IntPtr srcHdc, int sx, int sy, int sw, int sh)
        {
            if (outW == sw && outH == sh)
                return Win32.BitBlt(dstHdc, 0, 0, outW, outH, srcHdc, sx, sy, 0x00CC0020u /* SRCCOPY */);
            Win32.SetStretchBltMode(dstHdc, Win32.STRETCH_HALFTONE);
            Win32.SetBrushOrgEx(dstHdc, 0, 0, IntPtr.Zero);
            return Win32.StretchBlt(dstHdc, 0, 0, outW, outH, srcHdc, sx, sy, sw, sh, 0x00CC0020u /* SRCCOPY */);
        }

        private static void CaptureScreenToSurface(Rectangle b, int outW, int outH, DibSurface dst)
        {
            dst.Ensure(outW, outH);
            IntPtr screenDc = Win32.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) throw new AgentException("capture_failed", "Capture failed", 0, 0);
            try
            {
                if (!BlitSurface(dst.Hdc, outW, outH, screenDc, b.X, b.Y, b.Width, b.Height))
                    throw new AgentException("capture_failed", "Capture failed", 0, 0);
                Win32.GdiFlush();
            }
            finally { Win32.ReleaseDC(IntPtr.Zero, screenDc); }
        }

        private static void CalcScaledSize(int w, int h, int maxW, out int outW, out int outH)
        {
            outW = w; outH = h;
            if (maxW >= 64 && w > maxW) { outW = maxW; outH = Math.Max(1, (int)Math.Round(h * (maxW / (double)w))); }
        }

        private static string CaptureQuickFrameHash(int mon, bool virt, bool actWin, Rectangle? region, int maxW)
        {
            lock (_captureLock)
            {
                Rectangle b = ResolveCaptureBounds(mon, virt, actWin, region);
                int outW, outH;
                CalcScaledSize(b.Width, b.Height, maxW, out outW, out outH);
                CaptureScreenToSurface(b, outW, outH, _capSurface);
                return ComputeFrameHash(_capSurface);
            }
        }

        private static List<Dictionary<string, object>> AnnotateBitmapWithUia(
            Bitmap outBmp, Rectangle bounds, double sx, double sy,
            List<Dictionary<string, object>> uia, IntPtr fg, string lh, bool upd, int maxN, out string aid)
        {
            aid = RandHex(4);
            var indexed = new List<Dictionary<string, object>>();
            var byIndex = new Dictionary<int, Dictionary<string, object>>();
            int outW = outBmp.Width;
            int outH = outBmp.Height;
            if (_bFont == null)
                _bFont = new Font(FontFamily.GenericSansSerif, 9f, FontStyle.Bold, GraphicsUnit.Point);
            Font badgeFont = _bFont;

            using (Graphics g = Graphics.FromImage(outBmp))
            using (SolidBrush whiteBrush = new SolidBrush(Color.White))
            using (Pen whitePen = new Pen(Color.White, 1f))
            using (Pen haloPen = new Pen(Color.FromArgb(-16777216), 1f))
            {
                g.SmoothingMode = SmoothingMode.HighSpeed;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

                int nextIdx = 0;
                for (int pass = 0; pass < 2 && nextIdx < maxN; pass++)
                for (int i = 0; i < uia.Count && nextIdx < maxN; i++)
                {
                    Dictionary<string, object> el = uia[i];
                    bool isTxt = string.Equals(GetStr(el, "role", ""), "Text", StringComparison.OrdinalIgnoreCase);
                    if ((pass == 0) == isTxt) continue;
                    int[] r = el["rect"] as int[];
                    if (r == null || r.Length < 4) continue;
                    Rectangle inter = Rectangle.Intersect(new Rectangle(r[0], r[1], r[2], r[3]), bounds);
                    if (inter.Width < 4 || inter.Height < 4) continue;

                    string rl = "|" + GetStr(el, "role", "").ToLowerInvariant() + "|";
                    if (rl == "|document|" && inter.Width > bounds.Width * 0.85 && inter.Height > bounds.Height * 0.85)
                        continue;

                    int idx = ++nextIdx;
                    var copy = new Dictionary<string, object>(el);
                    copy["index"] = idx;
                    indexed.Add(copy);
                    byIndex[idx] = copy;

                    int dx = Math.Max(0, Math.Min(outW - 2, (int)Math.Round((inter.X - bounds.X) / sx)));
                    int dy = Math.Max(0, Math.Min(outH - 2, (int)Math.Round((inter.Y - bounds.Y) / sy)));
                    int dw = Math.Max(4, Math.Min(outW - dx - 1, (int)Math.Round(inter.Width / sx)));
                    int dh = Math.Max(4, Math.Min(outH - dy - 1, (int)Math.Round(inter.Height / sy)));

                    Color col = Color.FromArgb(unchecked((int)0xFF000000u) | (
                        "|button|splitbutton|".IndexOf(rl, StringComparison.Ordinal) >= 0 ? 0xE53935
                        : "|edit|combobox|document|".IndexOf(rl, StringComparison.Ordinal) >= 0 ? 0x1E88E5
                        : "|hyperlink|menuitem|tabitem|".IndexOf(rl, StringComparison.Ordinal) >= 0 ? 0x2E7D32
                        : "|checkbox|radiobutton|slider|spinner|".IndexOf(rl, StringComparison.Ordinal) >= 0 ? 0xF57C00 : 0x8E24AA));
                    using (Pen boxPen = new Pen(col, 2f))
                    using (SolidBrush badgeBg = new SolidBrush(col))
                    {
                        g.DrawRectangle(boxPen, dx, dy, dw, dh);
                        string lbl = idx.ToString(CultureInfo.InvariantCulture);
                        SizeF sz = g.MeasureString(lbl, badgeFont);
                        int bw = (int)Math.Ceiling(sz.Width) + 4;
                        int bh = (int)Math.Ceiling(sz.Height);
                        int ix = (dw >= bw + 6) ? 3 : ((dw >= bw + 4) ? 2 : 0);
                        int iy = (dh >= bh + 6) ? 3 : ((dh >= bh + 4) ? 2 : 0);
                        int bx = Math.Max(1, Math.Min(outW - bw - 2, dx + ix));
                        int by = Math.Max(1, Math.Min(outH - bh - 2, dy + iy));
                        g.DrawRectangle(haloPen, bx - 1, by - 1, bw + 2, bh + 2);
                        g.FillRectangle(badgeBg, bx, by, bw, bh);
                        g.DrawRectangle(whitePen, bx, by, bw, bh);
                        g.DrawString(lbl, badgeFont, whiteBrush, bx + 2, by);
                    }
                }
            }

            if (upd)
            {
                lock (_aLock)
                {
                    _annotId = aid; _aHwnd = fg; _aLay = lh; _aTime = DateTime.UtcNow; _annotMap = byIndex;
                }
            }
            return indexed;
        }

        private static void CaptureIntoResp(Dictionary<string, object> req, Dictionary<string, object> resp, Rectangle? region)
        {
            long quality = Math.Max(1L, Math.Min(100L, (long)GetInt(req, "quality", 82)));
            string format = GetStr(req, "format", "jpeg");
            int monitorIndex = GetInt(req, "monitor", -1);
            bool virtualScreen = GetBool(req, "virtual_screen");
            int maxWidth = GetInt(req, "max_width", 0);
            if (maxWidth == 0) maxWidth = GetInt(req, "shot_max_width", 0);
            bool activeWindow = GetBool(req, "shot_active_window") || (GetStr(req, "action", "") != "wait_for" && GetBool(req, "active_window"));
            bool isShotAction = (GetStr(req, "action", "") == "shot");
            WindowSelector winSel = isShotAction ? ParseWindowSelector(req, "window", true) : null;
            string ifChangedFrom = GetStr(req, "if_changed_from", "").Trim();
            bool annotate = GetBool(req, "annotate") || GetBool(req, "shot_annotate");
            bool wantDiffBbox = GetBool(req, "diff_bbox");
            bool explicitRedact = req.ContainsKey("redact_passwords");
            bool redactPasswords = explicitRedact ? GetBool(req, "redact_passwords") : annotate;

            WindowInfo bgWin = null;
            if (winSel != null && winSel.HasPos)
            {
                List<WindowInfo> matchedWins = Win32.EnumerateTopLevelWindows(winSel, 0, false);
                if (matchedWins.Count == 0)
                    throw new AgentException("window_not_found", "Window not found", 0, 0);
                bgWin = SelectBestWindowCandidate(matchedWins, winSel);
                if (Win32.IsIconic(bgWin.Hwnd))
                    throw new AgentException("window_minimized", "Window minimized", 0, 0);
                if (Win32.IsHungAppWindow(bgWin.Hwnd))
                    throw new AgentException("target_hung", "Target hung", 0, 0);
            }
            else if (winSel != null && winSel.HasNeg)
            {
                throw new AgentException("invalid_argument", "exclude_title/exclude_process needs selector", 0, 0);
            }

            List<Dictionary<string, object>> uiaForAnnotate = null;
            List<int[]> pwdRects = null;
            bool redactIncomplete = false;
            IntPtr targetHwndForAnnotate = (bgWin != null) ? bgWin.Hwnd : Win32.GetForegroundWindow();
            int annotMax = Math.Max(1, Math.Min(300, GetInt(req, "annotate_max", 60)));
            if (annotate)
            {
                UiaExtras annotEx = redactPasswords ? new UiaExtras() : null;
                bool tmpTrunc, tmpTimedOut;
                uiaForAnnotate = GetUiaElements(targetHwndForAnnotate, Math.Min(300, annotMax + 40), GetInt(req, "annotate_depth", 14), GetInt(req, "annotate_timeout_ms", 2000), out tmpTrunc, out tmpTimedOut, annotEx);
                if (annotEx != null)
                {
                    pwdRects = annotEx.PwdRects;
                    CollectFastWin32PasswordRects(targetHwndForAnnotate, pwdRects);
                    if (explicitRedact && (tmpTrunc || tmpTimedOut)) redactIncomplete = true;
                }
            }
            else if (redactPasswords)
            {
                UiaExtras pwdEx = new UiaExtras { PwdOnly = true };
                CollectFastWin32PasswordRects(targetHwndForAnnotate, pwdEx.PwdRects);
                bool pTrunc = false, pTimed = false, pErr = false;
                try { GetUiaElements(targetHwndForAnnotate, 300, 14, 1200, out pTrunc, out pTimed, pwdEx); }
                catch (Exception) { pErr = true; }
                if (pTrunc || pTimed || pErr) redactIncomplete = true;
                pwdRects = pwdEx.PwdRects;
            }
            if (redactIncomplete)
            {
                resp["redact_incomplete"] = true;
                resp["warning"] = "Password redaction UIA scan was incomplete";
            }

            lock (_captureLock)
            {
                Rectangle b;
                int outW, outH;
                DibSurface targetSurf = _capSurface;

                if (bgWin != null)
                {
                    Win32.EnsureThreadDpiAware();
                    Win32.RECT rawWr;
                    if (!Win32.GetWindowRect(bgWin.Hwnd, out rawWr) || rawWr.Right <= rawWr.Left || rawWr.Bottom <= rawWr.Top)
                        throw new AgentException("invalid_window_rect", "Invalid window rect", 0, 0);
                    int ww = rawWr.Right - rawWr.Left;
                    int wh = rawWr.Bottom - rawWr.Top;
                    b = new Rectangle(rawWr.Left, rawWr.Top, ww, wh);
                    _winSurface.Ensure(ww, wh);
                    bool printed = Win32.PrintWindow(bgWin.Hwnd, _winSurface.Hdc, Win32.PW_RENDERFULLCONTENT);
                    if (!printed) printed = Win32.PrintWindow(bgWin.Hwnd, _winSurface.Hdc, 0u);
                    if (!printed)
                        throw new AgentException("capture_failed", "PrintWindow failed", 0, 0);

                    CalcScaledSize(ww, wh, maxWidth, out outW, out outH);
                    if (outW != ww || outH != wh)
                    {
                        _capSurface.Ensure(outW, outH);
                        BlitSurface(_capSurface.Hdc, outW, outH, _winSurface.Hdc, 0, 0, ww, wh);
                        targetSurf = _capSurface;
                    }
                    else
                    {
                        targetSurf = _winSurface;
                    }
                    resp["captured_window"] = new Dictionary<string, object>
                    {
                        {"process", bgWin.Proc}, {"pid", (int)bgWin.Pid}, {"title", bgWin.Title},
                        {"hwnd", bgWin.Hwnd.ToInt64()}, {"background", true}
                    };
                }
                else
                {
                    b = ResolveCaptureBounds(monitorIndex, virtualScreen, activeWindow, region);
                    CalcScaledSize(b.Width, b.Height, maxWidth, out outW, out outH);
                    CaptureScreenToSurface(b, outW, outH, _capSurface);
                    targetSurf = _capSurface;
                }

                string frameHash = ComputeFrameHash(targetSurf);
                resp["frame_hash"] = frameHash;
                bool isBlankFrame, isUniformFrame;
                CheckBlankOrUniformFrame(targetSurf, out isBlankFrame, out isUniformFrame);
                if (isBlankFrame) resp["blank_frame"] = true;
                else if (isUniformFrame) resp["uniform_frame"] = true;
                if (!string.IsNullOrEmpty(ifChangedFrom) && string.Equals(frameHash, ifChangedFrom, StringComparison.OrdinalIgnoreCase))
                {
                    resp["unchanged"] = true;
                    return;
                }

                double sx = b.Width / (double)outW;
                double sy = b.Height / (double)outH;
                if (wantDiffBbox)
                {
                    double diffRatio;
                    int[] diffBox = ComputeDiffBbox(targetSurf, b, sx, sy, out diffRatio);
                    if (diffBox != null)
                    {
                        resp["diff_bbox"] = diffBox;
                        resp["diff_changed_ratio"] = diffRatio;
                    }
                }
                using (Bitmap outBmp = new Bitmap(outW, outH, targetSurf.Stride, PixelFormat.Format32bppRgb, targetSurf.Bits))
                {
                    if (redactPasswords && pwdRects != null && pwdRects.Count > 0)
                    {
                        int redCount = RedactPasswordRectsOnBitmap(outBmp, b, sx, sy, pwdRects);
                        if (redCount > 0) resp["redacted_passwords"] = redCount;
                    }
                    if (annotate && uiaForAnnotate != null)
                    {
                        bool cacheAnnot = (bgWin == null || bgWin.Hwnd == Win32.GetForegroundWindow());
                        string annotationId;
                        List<Dictionary<string, object>> elems = AnnotateBitmapWithUia(outBmp, b, sx, sy, uiaForAnnotate, targetHwndForAnnotate, ComputeLayoutHash(), cacheAnnot, annotMax, out annotationId);
                        resp["annotated"] = true;
                        if (cacheAnnot) resp["annotation_id"] = annotationId;
                        resp["elements"] = elems;
                    }

                    using (MemoryStream ms = new MemoryStream(65536))
                    {
                        bool usePng = string.Equals(format, "png", StringComparison.OrdinalIgnoreCase);
                        if (usePng) outBmp.Save(ms, ImageFormat.Png);
                        else
                        {
                            using (EncoderParameters ep = new EncoderParameters(1))
                            using (EncoderParameter qp = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality))
                            {
                                ep.Param[0] = qp;
                                outBmp.Save(ms, JpgEnc, ep);
                            }
                        }
                        int byteLen = (int)ms.Length;
                        resp["image"] = new Dictionary<string, object>
                        {
                            {"format", usePng ? "png" : "jpeg"}, {"bytes", byteLen},
                            {"x", b.X}, {"y", b.Y}, {"width", outW}, {"height", outH},
                            {"orig_width", b.Width}, {"orig_height", b.Height},
                            {"scale_x", Math.Round(sx, 6)}, {"scale_y", Math.Round(sy, 6)},
                            {"frame_hash", frameHash},
                            {"data_b64", Convert.ToBase64String(ms.GetBuffer(), 0, byteLen)}
                        };
                    }
                }
            }
        }

        private static bool TryResolveAnnotatedElement(int idx, string eaid, out Dictionary<string, object> m, out string ec, out string em)
        {
            m = null; ec = null; em = null;
            string aid, alayout; IntPtr ahwnd; DateTime atime; Dictionary<int, Dictionary<string, object>> amap;
            lock (_aLock) { aid = _annotId; ahwnd = _aHwnd; alayout = _aLay; atime = _aTime; amap = _annotMap; }

            if (amap == null || (DateTime.UtcNow - atime).TotalSeconds > 60.0)
            { ec = "stale_element"; em = "Stale annotation"; return false; }
            if (!string.IsNullOrEmpty(eaid) && !string.Equals(eaid.Trim(), aid, StringComparison.OrdinalIgnoreCase))
            { ec = "stale_element"; em = "Stale annotation"; return false; }
            if (ahwnd != IntPtr.Zero && Win32.GetForegroundWindow() != ahwnd)
            { ec = "stale_element"; em = "Window changed"; return false; }
            if (!string.Equals(ComputeLayoutHash(), alayout, StringComparison.OrdinalIgnoreCase))
            { ec = "stale_layout"; em = "Layout changed"; return false; }
            if (!amap.TryGetValue(idx, out m) || m == null)
            { ec = "element_not_found"; em = "Element not found: " + idx; return false; }
            return true;
        }

        private static bool TryComputeCenterFromElement(Dictionary<string, object> el, out int cx, out int cy)
        {
            cx = 0; cy = 0;
            if (el == null) return false;
            object rectObj;
            if (el.TryGetValue("rect", out rectObj))
            {
                int[] r = rectObj as int[];
                if (r != null && r.Length >= 4 && r[2] > 0 && r[3] > 0)
                {
                    cx = (int)Math.Round(r[0] + r[2] / 2.0);
                    cy = (int)Math.Round(r[1] + r[3] / 2.0);
                    return true;
                }
            }
            object centerObj;
            if (el.TryGetValue("center", out centerObj))
            {
                int[] c = centerObj as int[];
                if (c != null && c.Length >= 2)
                {
                    cx = c[0]; cy = c[1];
                    return true;
                }
            }
            return false;
        }

        private static bool TryResolveAnnotatedCenter(Dictionary<string, object> req, Dictionary<string, object> resp, out int cx, out int cy)
        {
            cx = 0; cy = 0;
            Dictionary<string, object> el; string ec, em;
            if (!TryResolveAnnotatedElement(GetInt(req, "uia_index", 0), GetStr(req, "annotation_id", ""), out el, out ec, out em))
            { Fail(resp, ec, em); return false; }
            if (!TryComputeCenterFromElement(el, out cx, out cy))
            { Fail(resp, "element_not_found", "Missing center"); return false; }
            resp["matched"] = el;
            return true;
        }

        private static void AttachPostAction(Dictionary<string, object> req, Dictionary<string, object> resp, int batchDepth)
        {
            bool wantShot = GetBool(req, "want_shot");
            if (batchDepth > 0 && !wantShot) return;
            if (wantShot)
            {
                Rectangle? postReg = null;
                string postRegErr;
                if (req.ContainsKey("shot_region") && !TryParseRectArray(req, "shot_region", out postReg, out postRegErr))
                    throw new AgentException("invalid_region", postRegErr, 0, 0);
                CaptureIntoResp(req, resp, postReg);
            }
            resp["screen"] = GetScreenInfo();
            AttachCurSession(resp);
            resp["layout_hash"] = ComputeLayoutHash();
        }
    }
}
