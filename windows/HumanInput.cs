using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinSshGui
{
    internal static partial class Win32
    {
        [DllImport("winmm.dll")] internal static extern uint timeBeginPeriod(uint uPeriod);
        [DllImport("winmm.dll")] internal static extern uint timeEndPeriod(uint uPeriod);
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
        public int LogNormalMs(double med, double sigma, int minMs, int maxMs)
        {
            int ms = (int)Math.Round(med * Math.Exp(sigma * NextGaussian()));
            return ms < minMs ? minMs : (ms > maxMs ? maxMs : ms);
        }
    }

    internal sealed class HumanProfile
    {
        // Indices: 0:a 1:b 2:c 3:dMin 4:dMax 5:kArc 6:aMax 7:ovP 8:dOv 9:ovMin 10:ovMax 11:jAmp 12:rSet
        // 13:hMed 14:hMin 15:hMax 16:dwMed 17:dwMin 18:dwMax 19:dblMed 20:dragM 21:grab 22:drop
        // 23:wpm 24:kMed 25:kMin 26:kMax 27:thW 28:thMin 29:thMax 30:sMin 31:sMax 32:scMed 33:scMin 34:scMax
        public readonly string Name;
        public readonly double[] V;
        private HumanProfile(string n, double[] v) { Name = n; V = v; }

        public static readonly HumanProfile Subtle = new HumanProfile("subtle", new double[] {
            110, 45, 0.18, 120, 650, 0.06, 24, 0.05, 250, 0.02, 0.04, 0.20, 6,
            25, 12, 50, 55, 35, 95, 75, 1.20, 40, 35, 150, 35, 20, 60, 0, 0, 0, 40, 90, 35, 20, 65
        });
        public static readonly HumanProfile Natural = new HumanProfile("natural", new double[] {
            260, 85, 0.40, 280, 1500, 0.10, 42, 0.20, 120, 0.02, 0.06, 0.35, 6,
            55, 25, 110, 85, 50, 145, 105, 1.35, 75, 65, 95, 68, 38, 115, 12, 250, 450, 120, 260, 65, 35, 130
        });
        public static readonly HumanProfile Casual = new HumanProfile("casual", new double[] {
            340, 110, 0.55, 380, 2100, 0.14, 65, 0.35, 100, 0.03, 0.07, 0.65, 8,
            95, 45, 190, 105, 60, 190, 130, 1.50, 110, 95, 62, 92, 50, 155, 8, 350, 650, 180, 380, 95, 50, 190
        });
    }

    internal static class HumanInput
    {
        private const string CommonDigraphs =
            "|th|he|in|er|an|re|on|at|en|nd|ti|es|or|te|of|ed|is|it|al|ar|st|to|nt|ng|se|ha|as|ou|io|le|ve|co|me|de|hi|ri|ro|ic|ne|ea|ra|ce|li|ch|ll|be|ma|si|om|ur|" +
            "ст|но|то|на|ен|ов|ни|ра|во|ко|ро|ос|по|пр|ер|ал|ор|го|не|ет|";
        private const string ShiftedSymbols = "~!@#$%^&*()_+{}|:\"<>?";
        private static long _rngSeq = 0L;

        public static HumanProfile ParseProfile(Dictionary<string, object> req)
        {
            object raw;
            if (req == null || !req.TryGetValue("human", out raw) || raw == null) return null;
            string rs = raw as string;
            if (rs == null) throw new ArgumentException("Invalid human profile");
            string s = rs.Trim().ToLowerInvariant();
            if (s.Length == 0 || s == "off") return null;
            if (s == "subtle") return HumanProfile.Subtle;
            if (s == "natural") return HumanProfile.Natural;
            if (s == "casual") return HumanProfile.Casual;
            throw new ArgumentException("Invalid human profile: " + s);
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
            if (raw is bool) throw new ArgumentException("Invalid human_seed");
            try { seed = Convert.ToInt64(raw, CultureInfo.InvariantCulture); return true; }
            catch (Exception) { throw new ArgumentException("Invalid human_seed"); }
        }

        public static SplitMix64 CreateRng(Dictionary<string, object> req)
        {
            long seed;
            if (TryGetSeed(req, out seed)) return new SplitMix64(unchecked((ulong)seed));
            long seq = Interlocked.Increment(ref _rngSeq);
            return new SplitMix64(unchecked((ulong)Stopwatch.GetTimestamp() ^ ((ulong)(uint)Environment.TickCount << 32) ^ ((ulong)seq * 0x9E3779B97F4A7C15UL)));
        }

        private static bool BeginTimer1ms() { try { return Win32.timeBeginPeriod(1u) == 0u; } catch (Exception) { return false; } }
        private static void EndTimer1ms(bool active) { if (active) { try { Win32.timeEndPeriod(1u); } catch (Exception) { } } }

        private static void WaitUntilTicks(long targetTicks)
        {
            long rem = targetTicks - Stopwatch.GetTimestamp();
            if (rem <= 0L) return;
            double remMs = rem * 1000.0 / Stopwatch.Frequency;
            if (remMs >= 2.0) Thread.Sleep((int)remMs - 1);
            while (Stopwatch.GetTimestamp() < targetTicks) Thread.SpinWait(20);
        }

        private static void SleepMs(int ms, bool checkCur, int expX, int expY)
        {
            if (ms <= 0) return;
            long end = Stopwatch.GetTimestamp() + (long)Math.Round(ms * (Stopwatch.Frequency / 1000.0));
            if (!checkCur) { WaitUntilTicks(end); return; }
            long slice = (long)Math.Round(40.0 * (Stopwatch.Frequency / 1000.0));
            while (true)
            {
                long now = Stopwatch.GetTimestamp();
                if (now >= end) break;
                WaitUntilTicks(Math.Min(end, now + slice));
                Win32.CheckCursorNotInterrupted(expX, expY);
            }
        }

        private static void SendMoveAbs(int x, int y, Rectangle vs, bool hasVs)
        {
            if (hasVs)
            {
                int nx = Math.Max(0, Math.Min(65535, (int)Math.Floor((((x - vs.X) + 0.5) * 65536.0) / vs.Width)));
                int ny = Math.Max(0, Math.Min(65535, (int)Math.Floor((((y - vs.Y) + 0.5) * 65536.0) / vs.Height)));
                Win32.SendInputsChecked(new Win32.INPUT[] { Win32.MakeMouseInput(nx, ny, 0xC001u, 0u, IntPtr.Zero) });
            }
            else Win32.SetCursorChecked(x, y);
        }

        private static void SendMouseRaw(uint flags, uint md)
        {
            Win32.SendInputsChecked(new Win32.INPUT[] { Win32.MakeMouseInput(0, 0, flags, md, IntPtr.Zero) });
        }

        private static void MoveCursor(int tx, int ty, HumanProfile p, ref SplitMix64 rng, bool allowOv, double durMult)
        {
            double[] v = p.V;
            Win32.EnsureThreadDpiAware();
            Win32.POINT cur;
            if (!Win32.GetCursorPos(out cur)) { cur.X = tx; cur.Y = ty; }
            int sx = cur.X, sy = cur.Y, expX = sx, expY = sy;
            Win32.RecordExpectedCursor(expX, expY);

            double dx = tx - sx, dy = ty - sy, dist = Math.Sqrt(dx * dx + dy * dy);
            Rectangle vs = Win32.GetVirtualScreenBounds();
            bool hasVs = vs.Width > 0 && vs.Height > 0;
            if (dist < 1.5)
            {
                if (sx != tx || sy != ty) { SendMoveAbs(tx, ty, vs, hasVs); Win32.RecordExpectedCursor(tx, ty); }
                return;
            }

            double fitts = v[0] + v[1] * Math.Log(dist / 20.0 + 1.0, 2.0) + v[2] * dist;
            int durMs = (int)Math.Round(Math.Max(v[3] * durMult, Math.Min(v[4] * durMult, fitts * rng.Range(0.90, 1.10) * durMult)));
            int steps = Math.Max(8, Math.Min(240, (int)Math.Round(durMs / 8.0)));

            double dHatX = dx / dist, dHatY = dy / dist, nx = -dHatY, ny = dHatX;
            double arcMag = Math.Min(v[6], v[5] * dist) * rng.Range(0.4, 1.0);
            double arc = rng.NextDouble() < 0.5 ? -arcMag : arcMag;
            double ov = (allowOv && dist >= v[8] && rng.NextDouble() < v[7]) ? dist * rng.Range(v[9], v[10]) : 0.0;

            // Peekaboo single-segment soft overshoot cubic Bezier
            double c1x = sx + 0.28 * dx + arc * nx, c1y = sy + 0.28 * dy + arc * ny;
            double c2x = tx + ov * dHatX - 0.22 * arc * nx, c2y = ty + ov * dHatY - 0.22 * arc * ny;

            long startTicks = Stopwatch.GetTimestamp();
            long durTicks = Math.Max(1L, (long)Math.Round(durMs * (Stopwatch.Frequency / 1000.0)));
            long stepTicks = Math.Max(1L, durTicks / steps);

            for (int i = 1; i <= steps; i++)
            {
                long targetTicks = startTicks + (durTicks * i) / steps;
                long now = Stopwatch.GetTimestamp();
                if (i < steps && now >= targetTicks + stepTicks) continue;
                if (now < targetTicks) WaitUntilTicks(targetTicks);
                Win32.CheckCursorNotInterrupted(expX, expY);

                int ix, iy;
                if (i == steps) { ix = tx; iy = ty; }
                else
                {
                    double t = (double)i / steps, u = (t * t * t) * (10.0 + t * (-15.0 + 6.0 * t)), om = 1.0 - u;
                    double om2 = om * om, u2 = u * u;
                    double bx = om2 * om * sx + 3.0 * om2 * u * c1x + 3.0 * om * u2 * c2x + u2 * u * tx;
                    double by = om2 * om * sy + 3.0 * om2 * u * c1y + 3.0 * om * u2 * c2y + u2 * u * ty;
                    double jit = rng.Range(-1.0, 1.0) * v[11] * Math.Sin(Math.PI * u) * Math.Min(1.0, (dist * om) / v[12]);
                    ix = (int)Math.Round(bx + jit * nx);
                    iy = (int)Math.Round(by + jit * ny);
                    if (hasVs)
                    {
                        ix = Math.Max(vs.X, Math.Min(vs.X + vs.Width - 1, ix));
                        iy = Math.Max(vs.Y, Math.Min(vs.Y + vs.Height - 1, iy));
                    }
                }

                if (ix != expX || iy != expY || i == steps)
                {
                    SendMoveAbs(ix, iy, vs, hasVs);
                    Win32.POINT testPt; testPt.X = ix; testPt.Y = iy;
                    if (i < steps && Win32.MonitorFromPoint(testPt, Win32.MONITOR_DEFAULTTONULL) == IntPtr.Zero)
                    {
                        Win32.POINT clipped;
                        if (Win32.GetCursorPos(out clipped)) { expX = clipped.X; expY = clipped.Y; }
                        else { expX = ix; expY = iy; }
                    }
                    else { expX = ix; expY = iy; }
                    Win32.RecordExpectedCursor(expX, expY);
                }
            }
        }

        public static void Approach(int tx, int ty, HumanProfile p, ref SplitMix64 rng, bool allowOv)
        {
            double[] v = p.V;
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
            double[] v = p.V;
            Win32.CheckPointTargetAccess(x, y);
            Win32.CheckCursorNotInterrupted(x, y);
            uint down = mb ? 0x0020u : (rb ? 0x0008u : 0x0002u), up = mb ? 0x0040u : (rb ? 0x0010u : 0x0004u);
            int times = dbl ? 2 : 1;
            bool tb = BeginTimer1ms();
            try
            {
                for (int i = 0; i < times; i++)
                {
                    if (i > 0) Win32.CheckCursorNotInterrupted(x, y);
                    bool released = false;
                    SendMouseRaw(down, 0u);
                    try { SleepMs(rng.LogNormalMs(v[16], 0.25, (int)v[17], (int)v[18]), false, x, y); SendMouseRaw(up, 0u); released = true; }
                    finally { if (!released) { try { SendMouseRaw(up, 0u); } catch (Exception) { } } }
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
            double[] v = p.V;
            Win32.CheckPointTargetAccess(x1, y1);
            Win32.CheckCursorNotInterrupted(x1, y1);
            uint down = rb ? 0x0008u : 0x0002u, up = rb ? 0x0010u : 0x0004u;
            bool tb = BeginTimer1ms(), released = false;
            try
            {
                SendMouseRaw(down, 0u);
                try
                {
                    int grab = (int)v[21], drop = (int)v[22];
                    SleepMs(rng.LogNormalMs(grab, 0.20, Math.Max(20, grab / 2), grab * 2), true, x1, y1);
                    MoveCursor(x2, y2, p, ref rng, false, v[20]);
                    SleepMs(rng.LogNormalMs(drop, 0.20, Math.Max(15, drop / 2), drop * 2), true, x2, y2);
                    SendMouseRaw(up, 0u);
                    released = true;
                }
                finally { if (!released) { try { SendMouseRaw(up, 0u); } catch (Exception) { } } }
            }
            finally { EndTimer1ms(tb); }
        }

        private static void ScrollAxis(uint flag, int totalDelta, int x, int y, double[] v, ref SplitMix64 rng)
        {
            if (totalDelta == 0) return;
            int sign = totalDelta > 0 ? 1 : -1, rem = Math.Abs(totalDelta);
            int unit = rem > 2400 ? Math.Max(120, (rem + 19) / 20) : 120;
            while (rem > 0)
            {
                Win32.CheckCursorNotInterrupted(x, y);
                int chunk = Math.Min(rem, unit);
                SendMouseRaw(flag, unchecked((uint)(sign * chunk)));
                rem -= chunk;
                if (rem > 0) SleepMs(rng.LogNormalMs(v[32], 0.28, (int)v[33], (int)v[34]), true, x, y);
            }
        }

        public static void ScrollAtCurrent(int x, int y, int delta, int deltaX, HumanProfile p, ref SplitMix64 rng)
        {
            Win32.CheckPointTargetAccess(x, y);
            Win32.CheckCursorNotInterrupted(x, y);
            bool tb = BeginTimer1ms();
            try
            {
                ScrollAxis(0x0800u, delta, x, y, p.V, ref rng);
                ScrollAxis(0x01000u, deltaX, x, y, p.V, ref rng);
                Win32.RecordExpectedCursor(x, y);
            }
            finally { EndTimer1ms(tb); }
        }

        private static void SendSingleKeyWithDwell(Win32.INPUT down, Win32.INPUT up, int dwellMs)
        {
            bool released = false;
            Win32.SendInputsChecked(new Win32.INPUT[] { down });
            try { SleepMs(dwellMs, false, 0, 0); Win32.SendInputsChecked(new Win32.INPUT[] { up }); released = true; }
            finally { if (!released) { try { Win32.SendInputsChecked(new Win32.INPUT[] { up }); } catch (Exception) { } } }
        }

        public static void TypeText(string text, HumanProfile p, ref SplitMix64 rng)
        {
            if (string.IsNullOrEmpty(text)) return;
            double[] v = p.V;
            Win32.EnsureThreadDpiAware();
            bool trackCur = false;
            int curX = 0, curY = 0;
            Win32.POINT pt;
            if (Win32.GetCursorPos(out pt)) { curX = pt.X; curY = pt.Y; trackCur = true; }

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

                    int dwell = rng.LogNormalMs(v[24], 0.25, (int)v[25], (int)v[26]);
                    if (c == '\n' || c == '\r' || c == '\t')
                    {
                        ushort vk = (c == '\t') ? (ushort)0x09 : (ushort)0x0D;
                        SendSingleKeyWithDwell(Win32.MakeVkInput(vk, false, IntPtr.Zero), Win32.MakeVkInput(vk, true, IntPtr.Zero), dwell);
                    }
                    else if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        char low = text[++i];
                        Win32.SendInputsChecked(new Win32.INPUT[] {
                            Win32.MakeUnicodeInput(c, false, IntPtr.Zero), Win32.MakeUnicodeInput(c, true, IntPtr.Zero),
                            Win32.MakeUnicodeInput(low, false, IntPtr.Zero), Win32.MakeUnicodeInput(low, true, IntPtr.Zero)
                        });
                        SleepMs(dwell, false, 0, 0);
                    }
                    else SendSingleKeyWithDwell(Win32.MakeUnicodeInput(c, false, IntPtr.Zero), Win32.MakeUnicodeInput(c, true, IntPtr.Zero), dwell);

                    if (i + 1 >= text.Length) break;
                    char nextC = text[i + 1];
                    if (nextC == '\r' && i + 2 < text.Length && text[i + 2] == '\n') nextC = '\n';
                    if (!char.IsWhiteSpace(c)) inWord = true;
                    else if (inWord) { inWord = false; wordsSinceThink++; wordMult = rng.Range(0.85, 1.15); }

                    double fMed = baseFlight * wordMult;
                    char curL = char.ToLowerInvariant(c), nxtL = char.ToLowerInvariant(nextC);
                    if (nxtL == curL && !char.IsWhiteSpace(nextC)) fMed *= 0.80;
                    else if (CommonDigraphs.IndexOf("|" + curL + nxtL + "|", StringComparison.Ordinal) >= 0) fMed *= 0.85;
                    if (char.IsUpper(nextC) || ShiftedSymbols.IndexOf(nextC) >= 0) fMed *= 1.20;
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
            double[] v = p.V;
            bool tb = BeginTimer1ms();
            int pressed = 0, n = vks.Length;
            try
            {
                for (int i = 0; i < n - 1; i++)
                {
                    Win32.SendInputsChecked(new Win32.INPUT[] { Win32.MakeVkInput(vks[i], false, IntPtr.Zero) });
                    pressed = i + 1;
                    SleepMs(rng.LogNormalMs(v[24] * 0.65, 0.25, 18, 95), false, 0, 0);
                }
                Win32.SendInputsChecked(new Win32.INPUT[] { Win32.MakeVkInput(vks[n - 1], false, IntPtr.Zero) });
                pressed = n;
                SleepMs(rng.LogNormalMs(v[24], 0.25, (int)v[25], (int)v[26]), false, 0, 0);
                Win32.SendInputsChecked(new Win32.INPUT[] { Win32.MakeVkInput(vks[n - 1], true, IntPtr.Zero) });
                pressed = n - 1;
                for (int i = n - 2; i >= 0; i--)
                {
                    SleepMs(rng.LogNormalMs(v[24] * 0.50, 0.25, 14, 75), false, 0, 0);
                    Win32.SendInputsChecked(new Win32.INPUT[] { Win32.MakeVkInput(vks[i], true, IntPtr.Zero) });
                    pressed = i;
                }
            }
            finally
            {
                for (int i = pressed - 1; i >= 0; i--)
                {
                    try { Win32.SendInputsChecked(new Win32.INPUT[] { Win32.MakeVkInput(vks[i], true, IntPtr.Zero) }); }
                    catch (Exception) { }
                }
                EndTimer1ms(tb);
            }
        }

        public static void SleepPause(HumanProfile p, ref SplitMix64 rng, bool prePaste)
        {
            double[] v = p.V;
            bool tb = BeginTimer1ms();
            try
            {
                int ms = prePaste ? rng.LogNormalMs(v[13] * 2.0, 0.25, 50, 280) : rng.LogNormalMs(v[13], 0.28, (int)v[14], (int)v[15]);
                SleepMs(ms, false, 0, 0);
            }
            finally { EndTimer1ms(tb); }
        }
    }
}
