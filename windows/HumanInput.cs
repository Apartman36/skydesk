using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinSshGui
{
    internal static partial class Win32
    {
        [DllImport("winmm.dll")] internal static extern uint timeBeginPeriod(uint p);
        [DllImport("winmm.dll")] internal static extern uint timeEndPeriod(uint p);
        [DllImport("user32.dll")] internal static extern uint GetDoubleClickTime();
    }

    internal struct SplitMix64
    {
        private ulong _s;
        public SplitMix64(ulong seed) { _s = seed; }
        public ulong NextU64()
        {
            unchecked
            {
                ulong z = (_s += 0x9E3779B97F4A7C15UL);
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return z ^ (z >> 31);
            }
        }
        public double NextDouble() { return (NextU64() >> 11) * (1.0 / 9007199254740992.0); }
        public double Range(double lo, double hi) { return lo + NextDouble() * (hi - lo); }
        public double NextGaussian()
        {
            double u1 = NextDouble();
            if (u1 < 1e-12) u1 = 1e-12;
            return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * NextDouble());
        }
        public int LogNormalMs(double m, double sigma, int lo, int hi)
        {
            return Win32.Clamp((int)Math.Round(m * Math.Exp(sigma * NextGaussian())), lo, hi);
        }
    }

    internal sealed class HumanProfile
    {
        // Flat float[114] (3 x 38: subtle, natural, casual)
        // Indices: 0:a 1:b 2:c 3:dMin 4:dMax 5:kArc 6:aMax 7:ovP 8:dOv 9:ovMin 10:ovMax 11:jAmp 12:rSet
        // 13:hMed 14:hMin 15:hMax 16:dwMed 17:dwMin 18:dwMax 19:dblMed 20:dragM 21:grab 22:drop
        // 23:wpm 24:kMed 25:kMin 26:kMax 27:thW 28:thMin 29:thMax 30:sMin 31:sMax 32:scMed 33:scMin 34:scMax
        // 35:ouTh 36:ouSig 37:ouCap
        private static readonly float[] All = new float[] {
            110, 45, 0.18f, 120, 650, 0.06f, 24, 0.05f, 250, 0.02f, 0.04f, 0.20f, 6,
            25, 12, 50, 55, 35, 95, 75, 1.20f, 40, 35, 150, 35, 20, 60, 0, 0, 0, 40, 90, 35, 20, 65,
            6.0f, 3.0f, 2.5f,
            260, 85, 0.40f, 280, 1500, 0.10f, 42, 0.20f, 120, 0.02f, 0.06f, 0.35f, 6,
            55, 25, 110, 85, 50, 145, 105, 1.35f, 75, 65, 95, 68, 38, 115, 12, 250, 450, 120, 260, 65, 35, 130,
            4.5f, 7.5f, 6.5f,
            340, 110, 0.55f, 380, 2100, 0.14f, 65, 0.35f, 100, 0.03f, 0.07f, 0.65f, 8,
            95, 45, 190, 105, 60, 190, 130, 1.50f, 110, 95, 62, 92, 50, 155, 8, 350, 650, 180, 380, 95, 50, 190,
            3.5f, 12.5f, 11.0f
        };
        public readonly string Name;
        public readonly int Idx;
        public readonly float[] V;
        private HumanProfile(string n, int idx) { Name = n; Idx = idx; V = new float[38]; Array.Copy(All, idx * 38, V, 0, 38); }

        public static readonly HumanProfile Subtle = new HumanProfile("subtle", 0);
        public static readonly HumanProfile Natural = new HumanProfile("natural", 1);
        public static readonly HumanProfile Casual = new HumanProfile("casual", 2);
    }

    internal static class HumanInput
    {
        private static readonly double TicksPerMs = Stopwatch.Frequency / 1000.0;
        private static long _rngSeq = 0L;

        public static HumanProfile ParseProfile(Dictionary<string, object> req)
        {
            object raw;
            if (req == null || !req.TryGetValue("human", out raw) || raw == null) return null;
            string rs = raw as string;
            if (rs != null)
            {
                string s = rs.Trim().ToLowerInvariant();
                if (s.Length == 0 || s == "off") return null;
                if (s == "subtle") return HumanProfile.Subtle;
                if (s == "natural") return HumanProfile.Natural;
                if (s == "casual") return HumanProfile.Casual;
            }
            throw new ArgumentException("Invalid human profile");
        }

        public static string ValidateProfileName(Dictionary<string, object> req)
        {
            HumanProfile p = ParseProfile(req);
            return p != null ? p.Name : "";
        }

        public static bool TryGetSeed(Dictionary<string, object> req, out long seed)
        {
            seed = 0L;
            object raw;
            if (req == null || !req.TryGetValue("human_seed", out raw) || raw == null) return false;
            if (raw is int) { seed = (int)raw; return true; }
            if (raw is long) { seed = (long)raw; return true; }
            throw new ArgumentException("Invalid human_seed");
        }

        public static SplitMix64 CreateRng(Dictionary<string, object> req)
        {
            long seed;
            if (TryGetSeed(req, out seed)) return new SplitMix64(unchecked((ulong)seed));
            long seq = Interlocked.Increment(ref _rngSeq);
            return new SplitMix64(unchecked((ulong)Stopwatch.GetTimestamp() ^ ((ulong)(uint)Environment.TickCount << 32) ^ ((ulong)seq * 0x9E3779B97F4A7C15UL)));
        }

        private static bool BeginTimer1ms() { try { return Win32.timeBeginPeriod(1u) == 0u; } catch (Exception) { return false; } }
        private static void EndTimer1ms(bool a) { if (a) { try { Win32.timeEndPeriod(1u); } catch (Exception) { } } }

        private static void WaitUntilTicks(long t)
        {
            long rem = t - Stopwatch.GetTimestamp();
            if (rem <= 0L) return;
            double remMs = rem / TicksPerMs;
            if (remMs >= 2.0) Thread.Sleep((int)remMs - 1);
            while (Stopwatch.GetTimestamp() < t) Thread.SpinWait(20);
        }

        private static void SleepMs(int ms, bool chk, int x, int y)
        {
            if (ms <= 0) return;
            long end = Stopwatch.GetTimestamp() + (long)Math.Round(ms * TicksPerMs);
            if (!chk) { WaitUntilTicks(end); return; }
            long slice = Math.Max(1L, (long)(40.0 * TicksPerMs));
            while (true)
            {
                long now = Stopwatch.GetTimestamp();
                if (now >= end) break;
                WaitUntilTicks(Math.Min(end, now + slice));
                Win32.CheckCursorNotInterrupted(x, y);
            }
        }

        private static void SendMoveAbs(int x, int y, Rectangle vs, bool hasVs)
        {
            if (hasVs) Win32.SendOneInput(Win32.MakeMouseInput(Win32.NormAbs(x, vs.X, vs.Width), Win32.NormAbs(y, vs.Y, vs.Height), 0xC001u, 0u));
            else Win32.SetCursorChecked(x, y);
        }

        private static void SendVk(ushort vk, bool up)
        {
            Win32.SendOneInput(Win32.MakeVkInput(vk, up));
        }

        private static void CheckCursorNotInterruptedLagSafe(int expX, int expY, int prevX, int prevY, double moveDist)
        {
            Win32.CheckHardwareKillSwitch();
            Win32.EnsureThreadDpiAware();
            Win32.POINT cur;
            if (!Win32.GetCursorPos(out cur)) return;
            long threshSq = (long)Win32.USER_INTERRUPT_PX * Win32.USER_INTERRUPT_PX;
            long dx = (long)cur.X - expX, dy = (long)cur.Y - expY;
            if (dx * dx + dy * dy > threshSq)
            {
                long pdx = (long)cur.X - prevX, pdy = (long)cur.Y - prevY;
                int retries = (moveDist >= 2600.0) ? 3 : ((moveDist >= 1200.0 || (pdx * pdx + pdy * pdy <= 16L)) ? 2 : 0);
                for (int r = 0; r < retries; r++)
                {
                    Thread.Sleep(2);
                    if (!Win32.GetCursorPos(out cur)) return;
                    dx = (long)cur.X - expX; dy = (long)cur.Y - expY;
                    if (dx * dx + dy * dy <= threshSq) return;
                }
                Win32.CheckCursorNotInterrupted(expX, expY);
            }
        }

        public static void JitterRectPoint(int[] r, int cx, int cy, HumanProfile p, ref SplitMix64 rng, out int ox, out int oy)
        {
            ox = cx; oy = cy;
            if (r == null || r.Length < 4 || p == null) return;
            int cap = p.Idx == 0 ? 4 : (p.Idx == 1 ? 8 : 10);
            int dx = 0, dy = 0;
            if (r[2] >= 12)
            {
                int mx = Math.Min(cap, r[2] / 5);
                dx = Win32.Clamp((int)Math.Round(rng.NextGaussian() * 0.45 * mx), -mx, mx);
            }
            if (r[3] >= 12)
            {
                int my = Math.Min(cap, r[3] / 5);
                dy = Win32.Clamp((int)Math.Round(rng.NextGaussian() * 0.45 * my), -my, my);
            }
            if (dx == 0 && dy == 0) return;
            int candX = cx + dx, candY = cy + dy;
            Win32.EnsureThreadDpiAware();
            Win32.POINT opt; opt.X = candX; opt.Y = candY;
            Win32.POINT cpt; cpt.X = cx; cpt.Y = cy;
            if (Win32.MonitorFromPoint(opt, Win32.MONITOR_DEFAULTTONULL) != IntPtr.Zero &&
                Win32.WindowFromPoint(opt) == Win32.WindowFromPoint(cpt))
            {
                ox = candX; oy = candY;
            }
        }

        private static void MoveCursor(int tx, int ty, HumanProfile p, ref SplitMix64 rng, bool allowOv, double durMult)
        {
            Win32.CheckMutatingAllowed();
            float[] v = p.V;
            Rectangle vs = Win32.GetVirtualScreenBounds();
            bool hasVs = vs.Width > 0 && vs.Height > 0;
            Win32.POINT cur;
            if (!Win32.GetCursorPos(out cur))
            {
                SendMoveAbs(tx, ty, vs, hasVs);
                Win32.RecordExpectedCursor(tx, ty);
                return;
            }
            int sx = cur.X, sy = cur.Y, expX = sx, expY = sy, prevX = sx, prevY = sy;
            Win32.RecordExpectedCursor(expX, expY);

            double dx = tx - sx, dy = ty - sy, dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist < 1.5)
            {
                if (sx != tx || sy != ty) { SendMoveAbs(tx, ty, vs, hasVs); Win32.RecordExpectedCursor(tx, ty); }
                return;
            }

            double fitts = v[0] + v[1] * Math.Log(dist / 20.0 + 1.0, 2.0) + v[2] * dist;
            int durMs = (int)Math.Round(Math.Max(v[3] * durMult, Math.Min(v[4] * durMult, fitts * rng.Range(0.90, 1.10) * durMult)));
            int steps = Win32.Clamp((int)Math.Round(durMs / 8.0), 8, 240);

            double dHatX = dx / dist, dHatY = dy / dist, nx = -dHatY, ny = dHatX;
            double arcMag = Math.Min(v[6], v[5] * dist) * rng.Range(0.4, 1.0) * (allowOv ? 1.0 : 0.4);
            double arc = rng.NextDouble() < 0.5 ? -arcMag : arcMag;
            double ov = (allowOv && dist >= v[8] && rng.NextDouble() < v[7]) ? dist * rng.Range(v[9], v[10]) : 0.0;
            double c2Ov = Math.Min(0.22 * dist, 3.5 * ov);

            // Peekaboo single-segment soft overshoot cubic Bezier
            double c1x = sx + 0.28 * dx + arc * nx, c1y = sy + 0.28 * dy + arc * ny;
            double c2x = tx + c2Ov * dHatX - 0.22 * arc * nx, c2y = ty + c2Ov * dHatY - 0.22 * arc * ny;

            // Plamondon Sigma-Lognormal asymmetric velocity profile + optional Meyer corrective sub-movement
            double mu1 = rng.Range(-0.88, -0.68), s1 = rng.Range(0.44, 0.56), t02 = 0.0, w2 = 0.0;
            if (ov > 0.0) { t02 = rng.Range(0.62, 0.70); w2 = rng.Range(0.14, 0.22); }
            double[] uProg = new double[steps + 1];
            double cum = 0.0;
            for (int k = 1; k <= steps; k++)
            {
                double tk = (k - 0.5) / steps, d1 = (Math.Log(tk) - mu1) / s1;
                double vk = Math.Exp(-0.5 * d1 * d1) / (tk * s1);
                if (w2 > 0.0 && tk > t02 + 1e-6)
                {
                    double t2 = tk - t02, d2 = (Math.Log(t2) + 1.45) / 0.35;
                    vk += w2 * Math.Exp(-0.5 * d2 * d2) / (t2 * 0.35);
                }
                uProg[k] = (cum += vk);
            }
            if (cum > 0.0)
            {
                for (int k = 1; k < steps; k++) uProg[k] /= cum;
            }
            else
            {
                for (int k = 1; k < steps; k++) uProg[k] = (double)k / steps;
            }
            uProg[steps] = 1.0;

            // Ornstein-Uhlenbeck lateral drift + 8-12 Hz physiological tremor
            double dtSec = (durMs / 1000.0) / steps, sqrtDt = Math.Sqrt(dtSec);
            double theta = v[35], ouSig = v[36], ouCap = v[37] * (allowOv ? 1.0 : 0.75), ou = 0.0;
            double tau = 2.0 * Math.PI, trOmega = tau * rng.Range(8.0, 12.0), trPhi = rng.NextDouble() * tau;

            long startTicks = Stopwatch.GetTimestamp();
            long durTicks = Math.Max(1L, (long)Math.Round(durMs * TicksPerMs));
            long stepTicks = Math.Max(1L, durTicks / steps);

            for (int i = 1; i <= steps; i++)
            {
                if (i < steps)
                {
                    ou += (-theta * ou * dtSec) + (ouSig * sqrtDt * rng.NextGaussian());
                    if (ou > ouCap) ou = ouCap; else if (ou < -ouCap) ou = -ouCap;
                }
                long targetTicks = startTicks + (durTicks * i) / steps;
                long now = Stopwatch.GetTimestamp();
                if (i < steps && now >= targetTicks + stepTicks) continue;
                if (now < targetTicks) WaitUntilTicks(targetTicks);
                CheckCursorNotInterruptedLagSafe(expX, expY, prevX, prevY, dist);
                Win32.CheckMutatingAllowed();

                int ix, iy;
                if (i == steps) { ix = tx; iy = ty; }
                else
                {
                    double u = uProg[i], om = 1.0 - u, b0 = om * om * om, b1 = 3.0 * om * om * u, b2 = 3.0 * om * u * u, b3 = u * u * u;
                    double bx = b0 * sx + b1 * c1x + b2 * c2x + b3 * tx, by = b0 * sy + b1 * c1y + b2 * c2y + b3 * ty;
                    double env = Math.Sin(Math.PI * u) * Math.Min(1.0, (dist * om) / v[12]);
                    double lat = (ou + v[11] * Math.Sin(trOmega * (i * dtSec) + trPhi)) * env;
                    ix = (int)Math.Round(bx + lat * nx);
                    iy = (int)Math.Round(by + lat * ny);
                    if (hasVs)
                    {
                        ix = Win32.Clamp(ix, vs.X, vs.X + vs.Width - 1);
                        iy = Win32.Clamp(iy, vs.Y, vs.Y + vs.Height - 1);
                    }
                    Win32.POINT testPt; testPt.X = ix; testPt.Y = iy;
                    if (Win32.MonitorFromPoint(testPt, Win32.MONITOR_DEFAULTTONULL) == IntPtr.Zero)
                    {
                        IntPtr hm = Win32.MonitorFromPoint(testPt, 2u /* MONITOR_DEFAULTTONEAREST */);
                        if (hm != IntPtr.Zero)
                        {
                            Win32.MONITORINFOEX mi = new Win32.MONITORINFOEX();
                            mi.cbSize = (uint)Marshal.SizeOf(typeof(Win32.MONITORINFOEX));
                            if (Win32.GetMonitorInfo(hm, ref mi) && mi.rcMonitor.Right > mi.rcMonitor.Left && mi.rcMonitor.Bottom > mi.rcMonitor.Top)
                            {
                                ix = Win32.Clamp(ix, mi.rcMonitor.Left, mi.rcMonitor.Right - 1);
                                iy = Win32.Clamp(iy, mi.rcMonitor.Top, mi.rcMonitor.Bottom - 1);
                            }
                        }
                    }
                }

                if (ix != expX || iy != expY || i == steps)
                {
                    prevX = expX; prevY = expY;
                    SendMoveAbs(ix, iy, vs, hasVs);
                    expX = ix; expY = iy;
                    Win32.RecordExpectedCursor(expX, expY);
                }
            }
        }

        public static void Approach(int tx, int ty, HumanProfile p, ref SplitMix64 rng, bool allowOv)
        {
            Win32.CheckMutatingAllowed();
            float[] v = p.V;
            bool tb = BeginTimer1ms();
            try
            {
                MoveCursor(tx, ty, p, ref rng, allowOv, 1.0);
                SleepMs(rng.LogNormalMs(v[13], 0.30, (int)v[14], (int)v[15]), true, tx, ty);
            }
            finally { EndTimer1ms(tb); }
        }

        public static void ClickAtCurrent(int x, int y, bool rb, bool dbl, bool mb, HumanProfile p, ref SplitMix64 rng)
        {
            float[] v = p.V;
            Win32.CheckMutatingAllowed();
            Win32.CheckPointTargetAccess(x, y);
            Win32.CheckCursorNotInterrupted(x, y);
            uint down = mb ? 0x0020u : (rb ? 0x0008u : 0x0002u), up = down << 1;
            int times = dbl ? 2 : 1;
            bool tb = BeginTimer1ms();
            try
            {
                for (int i = 0; i < times; i++)
                {
                    if (i > 0) { Win32.CheckCursorNotInterrupted(x, y); Win32.CheckMutatingAllowed(); }
                    bool released = false;
                    Win32.SendMouseEvent(down, 0u);
                    try { SleepMs(rng.LogNormalMs(v[16], 0.25, (int)v[17], (int)v[18]), false, x, y); Win32.SendMouseEvent(up, 0u); released = true; }
                    finally { if (!released) { try { Win32.SendMouseEvent(up, 0u); } catch (Exception) { } } }
                    if (i == 0 && dbl)
                    {
                        uint sysDbl = Win32.GetDoubleClickTime();
                        if (sysDbl < 100u || sysDbl > 2000u) sysDbl = 500u;
                        int cap = Math.Max(55, (int)Math.Min(170.0, 0.5 * sysDbl));
                        SleepMs(rng.LogNormalMs(Math.Min(cap * 0.72, v[19]), 0.22, Math.Min(45, cap), cap), true, x, y);
                    }
                }
                Win32.RecordExpectedCursor(x, y);
            }
            finally { EndTimer1ms(tb); }
        }

        public static void DragFromCurrent(int x1, int y1, int x2, int y2, bool rb, HumanProfile p, ref SplitMix64 rng)
        {
            float[] v = p.V;
            Win32.CheckMutatingAllowed();
            Win32.CheckPointTargetAccess(x1, y1);
            Win32.CheckCursorNotInterrupted(x1, y1);
            uint down = rb ? 0x0008u : 0x0002u, up = down << 1;
            bool tb = BeginTimer1ms(), released = false;
            try
            {
                Win32.SendMouseEvent(down, 0u);
                try
                {
                    int grab = (int)v[21], drop = (int)v[22];
                    SleepMs(rng.LogNormalMs(grab, 0.20, Math.Max(20, grab / 2), grab * 2), true, x1, y1);
                    Win32.CheckMutatingAllowed();
                    MoveCursor(x2, y2, p, ref rng, false, v[20]);
                    SleepMs(rng.LogNormalMs(drop, 0.20, Math.Max(15, drop / 2), drop * 2), true, x2, y2);
                    Win32.SendMouseEvent(up, 0u);
                    released = true;
                }
                finally { if (!released) { try { Win32.SendMouseEvent(up, 0u); } catch (Exception) { } } }
            }
            finally { EndTimer1ms(tb); }
        }

        private static void ScrollAxis(uint flag, int totalDelta, int x, int y, float[] v, ref SplitMix64 rng)
        {
            if (totalDelta == 0) return;
            long sign = totalDelta > 0 ? 1L : -1L, rem = Math.Abs((long)totalDelta);
            long unit = rem > 2400L ? Math.Max(120L, (rem + 19L) / 20L) : 120L;
            while (rem > 0L)
            {
                Win32.CheckCursorNotInterrupted(x, y);
                Win32.CheckMutatingAllowed();
                long chunk = Math.Min(rem, unit);
                Win32.SendMouseEvent(flag, unchecked((uint)(int)(sign * chunk)));
                rem -= chunk;
                if (rem > 0L) SleepMs(rng.LogNormalMs(v[32], 0.28, (int)v[33], (int)v[34]), true, x, y);
            }
        }

        public static void ScrollAtCurrent(int x, int y, int delta, int deltaX, HumanProfile p, ref SplitMix64 rng)
        {
            float[] v = p.V;
            Win32.CheckMutatingAllowed();
            Win32.CheckPointTargetAccess(x, y);
            Win32.CheckCursorNotInterrupted(x, y);
            bool tb = BeginTimer1ms();
            try
            {
                ScrollAxis(0x0800u, delta, x, y, v, ref rng);
                if (delta != 0 && deltaX != 0) SleepMs(rng.LogNormalMs(v[32], 0.28, (int)v[33], (int)v[34]), true, x, y);
                ScrollAxis(0x01000u, deltaX, x, y, v, ref rng);
                Win32.RecordExpectedCursor(x, y);
            }
            finally { EndTimer1ms(tb); }
        }

        private static void SendSingleKeyWithDwell(Win32.INPUT d, Win32.INPUT u, int ms)
        {
            bool released = false;
            Win32.SendOneInput(d);
            try { SleepMs(ms, false, 0, 0); Win32.SendOneInput(u); released = true; }
            finally { if (!released) { try { Win32.SendOneInput(u); } catch (Exception) { } } }
        }

        public static void TypeText(string text, HumanProfile p, ref SplitMix64 rng)
        {
            if (string.IsNullOrEmpty(text)) return;
            float[] v = p.V;
            Win32.EnsureThreadDpiAware();
            Win32.POINT pt;
            bool trackCur = Win32.GetCursorPos(out pt);
            int curX = trackCur ? pt.X : 0, curY = trackCur ? pt.Y : 0;

            double baseFlight = Math.Max(15.0, (12000.0 / v[23]) - v[24]);
            int fMin = Math.Max(12, (int)Math.Round(baseFlight * 0.35)), fMaxBase = Math.Max(fMin + 40, (int)Math.Round(baseFlight * 3.2));
            double wordMult = rng.Range(0.85, 1.15);
            int thW = (int)v[27], wordsSinceThink = 0;
            int nextThink = thW > 0 ? Math.Max(3, (int)Math.Round(thW * rng.Range(0.7, 1.3))) : 0;
            bool inWord = false, tb = BeginTimer1ms();
            try
            {
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') continue;
                    if (trackCur) Win32.CheckCursorNotInterrupted(curX, curY);
                    else Win32.CheckHardwareKillSwitch();
                    Win32.CheckMutatingAllowed();

                    int dwell = rng.LogNormalMs(v[24], 0.25, (int)v[25], (int)v[26]);
                    if (c == '\n' || c == '\r' || c == '\t')
                    {
                        ushort vk = (c == '\t') ? (ushort)0x09 : (ushort)0x0D;
                        SendSingleKeyWithDwell(Win32.MakeVkInput(vk, false), Win32.MakeVkInput(vk, true), dwell);
                    }
                    else if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        char low = text[++i];
                        Win32.SendInputsChecked(new Win32.INPUT[] {
                            Win32.MakeUnicodeInput(c, false), Win32.MakeUnicodeInput(c, true),
                            Win32.MakeUnicodeInput(low, false), Win32.MakeUnicodeInput(low, true)
                        });
                        SleepMs(dwell, false, 0, 0);
                    }
                    else SendSingleKeyWithDwell(Win32.MakeUnicodeInput(c, false), Win32.MakeUnicodeInput(c, true), dwell);

                    if (i + 1 >= text.Length) break;
                    char nextC = text[i + 1];
                    if (nextC == '\r' && i + 2 < text.Length && text[i + 2] == '\n') nextC = '\n';
                    if (!char.IsWhiteSpace(c)) inWord = true;
                    else if (inWord) { inWord = false; wordsSinceThink++; wordMult = rng.Range(0.85, 1.15); }

                    double fMed = baseFlight * wordMult;
                    char curL = char.ToLowerInvariant(c), nxtL = char.ToLowerInvariant(nextC);
                    if (nxtL == curL && !char.IsWhiteSpace(nextC) && !char.IsSurrogate(c)) fMed *= 0.80;
                    else
                    {
                        string dg = "thheineranreonatenndtiesorteofedisitalarsttontngsehaasouiolevecomedehiriroicneea" +
                                    "racelichllbemasiomurстнотонаеновниравокорооспопрералоргонеет";
                        for (int di = 0; di < dg.Length; di += 2)
                            if (dg[di] == curL && dg[di + 1] == nxtL) { fMed *= 0.85; break; }
                    }
                    if (char.IsUpper(nextC) || "~!@#$%^&*()_+{}|:\"<>?".IndexOf(nextC) >= 0) fMed *= 1.20;
                    if (nextC == ' ' || char.IsPunctuation(nextC)) fMed *= 1.35;

                    int flight = rng.LogNormalMs(fMed, 0.30, fMin, Math.Max(fMaxBase, (int)Math.Round(fMed * 2.2)));
                    if (c == '.' || c == '!' || c == '?' || c == '\n' || c == '\r') flight += (int)Math.Round(rng.Range(v[30], v[31]));
                    if (thW > 0 && wordsSinceThink >= nextThink)
                    {
                        flight += (int)Math.Round(rng.Range(v[28], v[29]));
                        wordsSinceThink = 0;
                        nextThink = Math.Max(3, (int)Math.Round(thW * rng.Range(0.7, 1.3)));
                    }
                    SleepMs(flight, trackCur, curX, curY);
                }
            }
            finally { EndTimer1ms(tb); }
        }

        public static void SendVkCombo(ushort[] vks, HumanProfile p, ref SplitMix64 rng)
        {
            if (vks == null || vks.Length == 0) return;
            Win32.CheckMutatingAllowed();
            float[] v = p.V;
            bool tb = BeginTimer1ms();
            int pressed = 0, n = vks.Length;
            try
            {
                for (int i = 0; i < n - 1; i++)
                {
                    SendVk(vks[i], false);
                    pressed = i + 1;
                    SleepMs(rng.LogNormalMs(v[24] * 0.65, 0.25, 18, 95), false, 0, 0);
                }
                SendVk(vks[n - 1], false);
                pressed = n;
                SleepMs(rng.LogNormalMs(v[24], 0.25, (int)v[25], (int)v[26]), false, 0, 0);
                SendVk(vks[n - 1], true);
                pressed = n - 1;
                for (int i = n - 2; i >= 0; i--)
                {
                    SleepMs(rng.LogNormalMs(v[24] * 0.50, 0.25, 14, 75), false, 0, 0);
                    SendVk(vks[i], true);
                    pressed = i;
                }
            }
            finally
            {
                for (int i = pressed - 1; i >= 0; i--)
                {
                    try { SendVk(vks[i], true); }
                    catch (Exception) { }
                }
                EndTimer1ms(tb);
            }
        }

        public static void SleepPause(HumanProfile p, ref SplitMix64 rng, int mode)
        {
            float[] v = p.V;
            int ms;
            if (mode == 1) ms = rng.LogNormalMs(v[13] * 2.0, 0.25, 50, 280);
            else if (mode == 2)
            {
                int lo = p.Idx == 0 ? 30 : (p.Idx == 1 ? 70 : 130);
                int hi = p.Idx == 0 ? 60 : (p.Idx == 1 ? 150 : 260);
                ms = rng.LogNormalMs((lo + hi) * 0.48, 0.25, lo, hi);
            }
            else ms = rng.LogNormalMs(v[13], 0.28, (int)v[14], (int)v[15]);
            Win32.EnsureThreadDpiAware();
            Win32.POINT cur;
            bool tb = BeginTimer1ms();
            try
            {
                if (Win32.GetCursorPos(out cur)) SleepMs(ms, true, cur.X, cur.Y);
                else SleepMs(ms, false, 0, 0);
            }
            finally { EndTimer1ms(tb); }
        }
    }
}
