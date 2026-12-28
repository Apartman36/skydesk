using System;
using System.Collections.Generic;
using System.Diagnostics;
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

        public void Ensure(int w, int h)
        {
            if (w <= 0 || h <= 0 || (long)w * 4L * h > int.MaxValue) throw new ArgumentException("Bad DIB");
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
        private static long _winSurfaceLastUseTicks = 0L;
        private static readonly long WinSurfaceIdleTicks = Stopwatch.Frequency * 60L;
        private static byte[] _scanBuf;
        private static int _capGen = 0;
        private static byte[] _prevFrameBuf;
        private static int _prevFrameW;
        private static int _prevFrameH;
        private static int _prevFrameStep;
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
            DisplaySnapshot disp = Win32.GetDisplaySnapshot();
            Rectangle vs = disp.VirtualBounds;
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
            MonitorEntry[] mons = disp.Monitors;
            if (mon < 0 || mon >= mons.Length)
                throw new AgentException("invalid_monitor", "Invalid monitor", mon, mons.Length);
            return mons[mon].Bounds;
        }

        private static string ComputeFrameHash(DibSurface surf)
        {
            Win32.GdiFlush();
            int w = surf.Width;
            int h = surf.Height;
            long totalLong = (long)surf.Stride * h;
            if (w <= 0 || h <= 0 || totalLong <= 0 || totalLong > int.MaxValue || surf.Bits == IntPtr.Zero)
                return "0000000000000000";
            int total = (int)totalLong;
            if (_scanBuf == null || _scanBuf.Length < 65536) _scanBuf = new byte[65536];
            byte[] buf = _scanBuf;
            ulong hash = 14695981039346656037UL;
            hash ^= (uint)w; hash *= 1099511628211UL;
            hash ^= (uint)h; hash *= 1099511628211UL;
            int off = 0;
            while (off < total)
            {
                int chunk = Math.Min(65536, total - off);
                Marshal.Copy(IntPtr.Add(surf.Bits, off), buf, 0, chunk);
                int end8 = chunk - 7;
                int i = 0;
                for (; i < end8; i += 8)
                {
                    ulong p0 = ((ulong)buf[i + 2] << 16) | ((ulong)buf[i + 1] << 8) | buf[i];
                    ulong p1 = ((ulong)buf[i + 6] << 16) | ((ulong)buf[i + 5] << 8) | buf[i + 4];
                    hash ^= (p0 | (p1 << 24));
                    hash *= 1099511628211UL;
                }
                for (; i + 3 < chunk; i += 4)
                {
                    ulong p = ((ulong)buf[i + 2] << 16) | ((ulong)buf[i + 1] << 8) | buf[i];
                    hash ^= p;
                    hash *= 1099511628211UL;
                }
                off += chunk;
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
            if (w <= 0 || h <= 0 || surf.Bits == IntPtr.Zero || (long)surf.Stride * h > int.MaxValue) return;
            int x0 = w / 20, x1 = Math.Max(x0 + 1, w - x0);
            int y0 = h / 20, y1 = Math.Max(y0 + 1, h - y0);
            int stepX = Math.Max(1, (x1 - x0) / 16);
            int stepY = Math.Max(1, (y1 - y0) / 16);
            int px0 = Marshal.ReadInt32(surf.Bits, y0 * surf.Stride + x0 * 4);
            int b0 = px0 & 0xFF, g0 = (px0 >> 8) & 0xFF, r0 = (px0 >> 16) & 0xFF;
            bool allBlack = true;
            bool allUniform = true;
            for (int y = y0; y < y1; y += stepY)
            {
                int row = y * surf.Stride;
                for (int x = x0; x < x1; x += stepX)
                {
                    int px = Marshal.ReadInt32(surf.Bits, row + x * 4);
                    int b = px & 0xFF, g = (px >> 8) & 0xFF, r = (px >> 16) & 0xFF;
                    if (allBlack && (b > 4 || g > 4 || r > 4)) allBlack = false;
                    if (allUniform && (Math.Abs(b - b0) > 3 || Math.Abs(g - g0) > 3 || Math.Abs(r - r0) > 3)) allUniform = false;
                    if (!allBlack && !allUniform) return;
                }
            }
            isBlank = allBlack;
            isUniform = !allBlack && allUniform;
        }

        private static int[] ComputeDiffBbox(DibSurface surf, Rectangle bounds, double sx, double sy, out double changedRatio, out bool hadPrev)
        {
            changedRatio = 0.0;
            hadPrev = false;
            int w = surf.Width, h = surf.Height, stride = surf.Stride;
            if (w <= 0 || h <= 0 || surf.Bits == IntPtr.Zero || (long)stride * h > int.MaxValue) return null;

            int step = (w >= 16 && h >= 16) ? 4 : 1;
            int gw = (w + step - 1) / step;
            int gh = (h + step - 1) / step;
            long gridLong = (long)gw * gh * 3L;
            if (gridLong <= 0 || gridLong > int.MaxValue) return null;
            int gridBytes = (int)gridLong;

            int needScan = Math.Max(65536, stride * 2);
            if (_scanBuf == null || _scanBuf.Length < needScan) _scanBuf = new byte[needScan];
            byte[] rowBuf = _scanBuf;

            hadPrev = (_prevFrameBuf != null && _prevFrameW == w && _prevFrameH == h && _prevFrameStep == step && _prevFrameBounds == bounds && _prevFrameBuf.Length >= gridBytes);
            if (!hadPrev)
            {
                if (_prevFrameBuf == null || _prevFrameBuf.Length < gridBytes || (_prevFrameBuf.Length > gridBytes * 4 && _prevFrameBuf.Length > 2 * 1024 * 1024))
                    _prevFrameBuf = new byte[gridBytes];
            }

            int minGx = gw, minGy = gh, maxGx = -1, maxGy = -1;
            int changedPts = 0, totalPts = gw * gh;
            int gOff = 0;

            for (int gy = 0; gy < gh; gy++)
            {
                int y = gy * step;
                Marshal.Copy(IntPtr.Add(surf.Bits, y * stride), rowBuf, 0, stride);
                if (step == 4)
                {
                    int y2 = Math.Min(h - 1, y + 2);
                    Marshal.Copy(IntPtr.Add(surf.Bits, y2 * stride), rowBuf, stride, stride);
                    for (int gx = 0; gx < gw; gx++)
                    {
                        int x = gx * 4;
                        int x2 = Math.Min(w - 1, x + 2);
                        int o00 = x * 4;
                        int o10 = x2 * 4;
                        int o01 = stride + o00;
                        int o11 = stride + o10;
                        byte cb = (byte)((rowBuf[o00] + rowBuf[o10] + rowBuf[o01] + rowBuf[o11]) >> 2);
                        byte cg = (byte)((rowBuf[o00 + 1] + rowBuf[o10 + 1] + rowBuf[o01 + 1] + rowBuf[o11 + 1]) >> 2);
                        byte cr = (byte)((rowBuf[o00 + 2] + rowBuf[o10 + 2] + rowBuf[o01 + 2] + rowBuf[o11 + 2]) >> 2);
                        if (hadPrev)
                        {
                            int db = cb - _prevFrameBuf[gOff]; if (db < 0) db = -db;
                            int dg = cg - _prevFrameBuf[gOff + 1]; if (dg < 0) dg = -dg;
                            int dr = cr - _prevFrameBuf[gOff + 2]; if (dr < 0) dr = -dr;
                            if (db + dg + dr > 10)
                            {
                                changedPts++;
                                if (gx < minGx) minGx = gx;
                                if (gy < minGy) minGy = gy;
                                if (gx > maxGx) maxGx = gx;
                                if (gy > maxGy) maxGy = gy;
                            }
                        }
                        _prevFrameBuf[gOff] = cb;
                        _prevFrameBuf[gOff + 1] = cg;
                        _prevFrameBuf[gOff + 2] = cr;
                        gOff += 3;
                    }
                }
                else
                {
                    for (int gx = 0; gx < gw; gx++)
                    {
                        int o = gx * 4;
                        byte cb = rowBuf[o], cg = rowBuf[o + 1], cr = rowBuf[o + 2];
                        if (hadPrev)
                        {
                            int db = cb - _prevFrameBuf[gOff]; if (db < 0) db = -db;
                            int dg = cg - _prevFrameBuf[gOff + 1]; if (dg < 0) dg = -dg;
                            int dr = cr - _prevFrameBuf[gOff + 2]; if (dr < 0) dr = -dr;
                            if (db + dg + dr > 12)
                            {
                                changedPts++;
                                if (gx < minGx) minGx = gx;
                                if (gy < minGy) minGy = gy;
                                if (gx > maxGx) maxGx = gx;
                                if (gy > maxGy) maxGy = gy;
                            }
                        }
                        _prevFrameBuf[gOff] = cb;
                        _prevFrameBuf[gOff + 1] = cg;
                        _prevFrameBuf[gOff + 2] = cr;
                        gOff += 3;
                    }
                }
            }

            _prevFrameW = w;
            _prevFrameH = h;
            _prevFrameStep = step;
            _prevFrameBounds = bounds;

            if (hadPrev && maxGx >= minGx && maxGy >= minGy)
            {
                int minX = minGx * step;
                int minY = minGy * step;
                int maxXEnd = Math.Min(w, (maxGx + 1) * step);
                int maxYEnd = Math.Min(h, (maxGy + 1) * step);
                int px = bounds.X + (int)Math.Floor(minX * sx);
                int py = bounds.Y + (int)Math.Floor(minY * sy);
                int pw = Math.Max(1, Math.Min(bounds.Right - px, (int)Math.Ceiling((maxXEnd - minX) * sx)));
                int ph = Math.Max(1, Math.Min(bounds.Bottom - py, (int)Math.Ceiling((maxYEnd - minY) * sy)));
                changedRatio = (totalPts > 0) ? Math.Round(changedPts / (double)totalPts, 4) : 0.0;
                return new int[] { px, py, pw, ph };
            }
            return null;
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
                _capGen++;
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

            int[] palRgb = new int[] { 0xE53935, 0x1E88E5, 0x2E7D32, 0xF57C00, 0x8E24AA };
            Pen[] boxPens = new Pen[palRgb.Length];
            SolidBrush[] badgeBgs = new SolidBrush[palRgb.Length];
            try
            {
                for (int pi = 0; pi < palRgb.Length; pi++)
                {
                    Color pc = Color.FromArgb(unchecked((int)0xFF000000u) | palRgb[pi]);
                    boxPens[pi] = new Pen(pc, 2f);
                    badgeBgs[pi] = new SolidBrush(pc);
                }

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

                        int cIdx = "|button|splitbutton|".IndexOf(rl, StringComparison.Ordinal) >= 0 ? 0
                            : "|edit|combobox|document|".IndexOf(rl, StringComparison.Ordinal) >= 0 ? 1
                            : "|hyperlink|menuitem|tabitem|".IndexOf(rl, StringComparison.Ordinal) >= 0 ? 2
                            : "|checkbox|radiobutton|slider|spinner|".IndexOf(rl, StringComparison.Ordinal) >= 0 ? 3 : 4;
                        g.DrawRectangle(boxPens[cIdx], dx, dy, dw, dh);
                        string lbl = idx.ToString(CultureInfo.InvariantCulture);
                        SizeF sz = g.MeasureString(lbl, badgeFont);
                        int bw = (int)Math.Ceiling(sz.Width) + 4;
                        int bh = (int)Math.Ceiling(sz.Height);
                        int ix = (dw >= bw + 6) ? 3 : ((dw >= bw + 4) ? 2 : 0);
                        int iy = (dh >= bh + 6) ? 3 : ((dh >= bh + 4) ? 2 : 0);
                        int bx = Math.Max(1, Math.Min(outW - bw - 2, dx + ix));
                        int by = Math.Max(1, Math.Min(outH - bh - 2, dy + iy));
                        g.DrawRectangle(haloPen, bx - 1, by - 1, bw + 2, bh + 2);
                        g.FillRectangle(badgeBgs[cIdx], bx, by, bw, bh);
                        g.DrawRectangle(whitePen, bx, by, bw, bh);
                        g.DrawString(lbl, badgeFont, whiteBrush, bx + 2, by);
                    }
                }
            }
            finally
            {
                for (int pi = 0; pi < palRgb.Length; pi++)
                {
                    if (boxPens[pi] != null) boxPens[pi].Dispose();
                    if (badgeBgs[pi] != null) badgeBgs[pi].Dispose();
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

        private static void CaptureSurfaceLocked(
            WindowInfo bgWin, int monitorIndex, bool virtualScreen, bool activeWindow,
            Rectangle? region, int maxWidth, Dictionary<string, object> resp,
            out Rectangle b, out int outW, out int outH)
        {
            if (bgWin != null)
            {
                Win32.EnsureThreadDpiAware();
                Win32.RECT rawWr;
                if (!Win32.GetWindowRect(bgWin.Hwnd, out rawWr) || rawWr.Right <= rawWr.Left || rawWr.Bottom <= rawWr.Top)
                    throw new AgentException("invalid_window_rect", "Invalid window rect", 0, 0);
                int ww = rawWr.Right - rawWr.Left;
                int wh = rawWr.Bottom - rawWr.Top;
                Rectangle winRect = new Rectangle(rawWr.Left, rawWr.Top, ww, wh);
                int srcX = 0, srcY = 0, srcW = ww, srcH = wh;
                if (region.HasValue)
                {
                    Rectangle crop = Rectangle.Intersect(winRect, region.Value);
                    if (crop.Width <= 0 || crop.Height <= 0)
                        throw new AgentException("invalid_region", "Region does not intersect window", 0, 0);
                    b = crop;
                    srcX = crop.X - winRect.X;
                    srcY = crop.Y - winRect.Y;
                    srcW = crop.Width;
                    srcH = crop.Height;
                }
                else
                {
                    b = winRect;
                }

                try
                {
                    // Reuse _winSurface across PrintWindow calls (resized only when dimensions change)
                    _winSurface.Ensure(ww, wh);
                    _winSurfaceLastUseTicks = Stopwatch.GetTimestamp();
                    bool printed = Win32.PrintWindow(bgWin.Hwnd, _winSurface.Hdc, Win32.PW_RENDERFULLCONTENT);
                    if (!printed) printed = Win32.PrintWindow(bgWin.Hwnd, _winSurface.Hdc, 0u);
                    if (!printed)
                        throw new AgentException("capture_failed", "PrintWindow failed", 0, 0);

                    CalcScaledSize(srcW, srcH, maxWidth, out outW, out outH);
                    _capSurface.Ensure(outW, outH);
                    if (!BlitSurface(_capSurface.Hdc, outW, outH, _winSurface.Hdc, srcX, srcY, srcW, srcH))
                        throw new AgentException("capture_failed", "Capture failed", 0, 0);
                    Win32.GdiFlush();
                }
                catch
                {
                    _winSurface.Dispose();
                    throw;
                }
                _capGen++;
                resp["captured_window"] = new Dictionary<string, object>
                {
                    {"process", bgWin.Proc}, {"pid", (int)bgWin.Pid}, {"title", bgWin.Title},
                    {"hwnd", bgWin.Hwnd.ToInt64()}, {"background", true}
                };
            }
            else
            {
                if (_winSurface.Hdc != IntPtr.Zero && (Stopwatch.GetTimestamp() - _winSurfaceLastUseTicks) >= WinSurfaceIdleTicks)
                    _winSurface.Dispose();
                b = ResolveCaptureBounds(monitorIndex, virtualScreen, activeWindow, region);
                CalcScaledSize(b.Width, b.Height, maxWidth, out outW, out outH);
                CaptureScreenToSurface(b, outW, outH, _capSurface);
                _capGen++;
            }
        }

        private static void CaptureIntoResp(Dictionary<string, object> req, Dictionary<string, object> resp, Rectangle? region)
        {
            long quality = Math.Max(1L, Math.Min(100L, (long)GetInt(req, "quality", 82)));
            string format = GetStr(req, "format", "jpeg");
            int monitorIndex = GetInt(req, "monitor", -1);
            bool virtualScreen = GetBool(req, "virtual_screen");
            bool isShotAction = (GetStr(req, "action", "") == "shot");
            int maxWidth = (!isShotAction && req.ContainsKey("shot_max_width"))
                ? GetInt(req, "shot_max_width", 0)
                : GetInt(req, "max_width", 0);
            if (maxWidth == 0) maxWidth = GetInt(req, "shot_max_width", 0);
            bool activeWindow = GetBool(req, "shot_active_window") || (GetStr(req, "action", "") != "wait_for" && GetBool(req, "active_window"));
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

            // Fast-path: check if_changed_from BEFORE heavy UIA walk (annotate / redact_passwords)
            bool hasPreCapture = false;
            int preCapGen = 0;
            Rectangle preB = Rectangle.Empty;
            int preOutW = 0, preOutH = 0;
            string preFrameHash = null;
            bool preBlank = false, preUniform = false;
            if (!string.IsNullOrEmpty(ifChangedFrom) && (annotate || redactPasswords))
            {
                lock (_captureLock)
                {
                    CaptureSurfaceLocked(bgWin, monitorIndex, virtualScreen, activeWindow, region, maxWidth, resp, out preB, out preOutW, out preOutH);
                    preCapGen = _capGen;
                    preFrameHash = ComputeFrameHash(_capSurface);
                    CheckBlankOrUniformFrame(_capSurface, out preBlank, out preUniform);
                    hasPreCapture = true;
                }
                if (string.Equals(preFrameHash, ifChangedFrom, StringComparison.OrdinalIgnoreCase))
                {
                    resp["frame_hash"] = preFrameHash;
                    if (preBlank) resp["blank_frame"] = true;
                    else if (preUniform) resp["uniform_frame"] = true;
                    resp["unchanged"] = true;
                    return;
                }
            }

            List<Dictionary<string, object>> uiaForAnnotate = null;
            List<int[]> pwdRects = null;
            bool redactIncomplete = false;
            IntPtr targetHwndForAnnotate = (bgWin != null) ? bgWin.Hwnd : Win32.GetForegroundWindow();
            int annotMax = Math.Max(1, Math.Min(300, GetInt(req, "annotate_max", 60)));
            Stopwatch uiaPhaseSw = Stopwatch.StartNew();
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
                bool pTrunc = false, pTimed = false, pErr = false;
                try { GetUiaElements(targetHwndForAnnotate, 300, 14, 1200, out pTrunc, out pTimed, pwdEx); }
                catch (Exception) { pErr = true; }
                CollectFastWin32PasswordRects(targetHwndForAnnotate, pwdEx.PwdRects);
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
                string frameHash;
                bool isBlankFrame, isUniformFrame;
                // Re-capture fresh pixels after UIA annotation walk (or slow redaction walk) so badges always match the returned frame
                bool canReusePre = hasPreCapture && !annotate && uiaPhaseSw.ElapsedMilliseconds <= 50 &&
                    _capGen == preCapGen && _capSurface.Width == preOutW && _capSurface.Height == preOutH && _capSurface.Bits != IntPtr.Zero;
                if (canReusePre)
                {
                    b = preB; outW = preOutW; outH = preOutH;
                    frameHash = preFrameHash;
                    isBlankFrame = preBlank; isUniformFrame = preUniform;
                }
                else
                {
                    CaptureSurfaceLocked(bgWin, monitorIndex, virtualScreen, activeWindow, region, maxWidth, resp, out b, out outW, out outH);
                    frameHash = ComputeFrameHash(_capSurface);
                    CheckBlankOrUniformFrame(_capSurface, out isBlankFrame, out isUniformFrame);
                }

                resp["frame_hash"] = frameHash;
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
                    bool hadPrev;
                    int[] diffBox = ComputeDiffBbox(_capSurface, b, sx, sy, out diffRatio, out hadPrev);
                    if (diffBox != null) resp["diff_bbox"] = diffBox;
                    if (hadPrev) resp["diff_changed_ratio"] = diffRatio;
                }
                using (Bitmap outBmp = new Bitmap(outW, outH, _capSurface.Stride, PixelFormat.Format32bppRgb, _capSurface.Bits))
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
