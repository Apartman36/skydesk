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
        private bool _hasSpare;
        private double _spare;
        public SplitMix64(ulong seed) { _s = seed; _hasSpare = false; _spare = 0.0; }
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
            if (_hasSpare) { _hasSpare = false; return _spare; }
            double u1 = NextDouble();
            if (u1 < 1e-12) u1 = 1e-12;
            double mag = Math.Sqrt(-2.0 * Math.Log(u1));
            double ang = 2.0 * Math.PI * NextDouble();
            _spare = mag * Math.Sin(ang);
            _hasSpare = true;
            return mag * Math.Cos(ang);
        }
        public int LogNormalMs(double m, double sigma, int lo, int hi)
        {
            return Win32.Clamp((int)Math.Round(m * Math.Exp(sigma * NextGaussian())), lo, hi);
        }
    }

    internal struct HumanParams
    {
        public float FittsA, FittsB, FittsC, DurMinMs, DurMaxMs;
        public float ArcRatio, ArcMaxDip;
        public float OvershootProb, OvershootMinDistDip, OvershootMinFrac, OvershootMaxFrac;
        public float TremorAmpDip, SettleRadiusDip;
        public float HoverMedMs, HoverMinMs, HoverMaxMs;
        public float ClickDwellMedMs, ClickDwellMinMs, ClickDwellMaxMs, DblClickGapMedMs;
        public float DragDurMult, DragGrabMs, DragDropMs;
        public float TargetWpm, KeyDwellMedMs, KeyDwellMinMs, KeyDwellMaxMs;
        public float ThinkWords, ThinkMinMs, ThinkMaxMs, SentenceMinMs, SentenceMaxMs;
        public float ScrollGapMedMs, ScrollGapMinMs, ScrollGapMaxMs;
        public float OuTheta, OuSigmaDip, OuCapDip;
    }

    internal sealed class HumanProfile
    {
        public readonly string Name;
        public readonly int Idx;
        public readonly HumanParams P;

        private HumanProfile(string n, int idx, HumanParams pr)
        {
            Name = n;
            Idx = idx;
            P = pr;
        }

        public static readonly HumanProfile Subtle = new HumanProfile("subtle", 0, new HumanParams
        {
            FittsA = 110f, FittsB = 45f, FittsC = 0.18f, DurMinMs = 120f, DurMaxMs = 650f,
            ArcRatio = 0.06f, ArcMaxDip = 24f,
            OvershootProb = 0.05f, OvershootMinDistDip = 250f, OvershootMinFrac = 0.02f, OvershootMaxFrac = 0.04f,
            TremorAmpDip = 0.20f, SettleRadiusDip = 6f,
            HoverMedMs = 25f, HoverMinMs = 12f, HoverMaxMs = 50f,
            ClickDwellMedMs = 55f, ClickDwellMinMs = 35f, ClickDwellMaxMs = 95f, DblClickGapMedMs = 75f,
            DragDurMult = 1.20f, DragGrabMs = 40f, DragDropMs = 35f,
            TargetWpm = 150f, KeyDwellMedMs = 35f, KeyDwellMinMs = 20f, KeyDwellMaxMs = 60f,
            ThinkWords = 0f, ThinkMinMs = 0f, ThinkMaxMs = 0f, SentenceMinMs = 40f, SentenceMaxMs = 90f,
            ScrollGapMedMs = 35f, ScrollGapMinMs = 20f, ScrollGapMaxMs = 65f,
            OuTheta = 6.0f, OuSigmaDip = 3.0f, OuCapDip = 2.5f
        });

        public static readonly HumanProfile Natural = new HumanProfile("natural", 1, new HumanParams
        {
            FittsA = 260f, FittsB = 85f, FittsC = 0.40f, DurMinMs = 280f, DurMaxMs = 1500f,
            ArcRatio = 0.10f, ArcMaxDip = 42f,
            OvershootProb = 0.20f, OvershootMinDistDip = 120f, OvershootMinFrac = 0.02f, OvershootMaxFrac = 0.06f,
            TremorAmpDip = 0.35f, SettleRadiusDip = 6f,
            HoverMedMs = 55f, HoverMinMs = 25f, HoverMaxMs = 110f,
            ClickDwellMedMs = 85f, ClickDwellMinMs = 50f, ClickDwellMaxMs = 145f, DblClickGapMedMs = 105f,
            DragDurMult = 1.35f, DragGrabMs = 75f, DragDropMs = 65f,
            TargetWpm = 95f, KeyDwellMedMs = 68f, KeyDwellMinMs = 38f, KeyDwellMaxMs = 115f,
            ThinkWords = 12f, ThinkMinMs = 250f, ThinkMaxMs = 450f, SentenceMinMs = 120f, SentenceMaxMs = 260f,
            ScrollGapMedMs = 65f, ScrollGapMinMs = 35f, ScrollGapMaxMs = 130f,
            OuTheta = 4.5f, OuSigmaDip = 7.5f, OuCapDip = 6.5f
        });

        public static readonly HumanProfile Casual = new HumanProfile("casual", 2, new HumanParams
        {
            FittsA = 340f, FittsB = 110f, FittsC = 0.55f, DurMinMs = 380f, DurMaxMs = 2100f,
            ArcRatio = 0.14f, ArcMaxDip = 65f,
            OvershootProb = 0.35f, OvershootMinDistDip = 100f, OvershootMinFrac = 0.03f, OvershootMaxFrac = 0.07f,
            TremorAmpDip = 0.65f, SettleRadiusDip = 8f,
            HoverMedMs = 95f, HoverMinMs = 45f, HoverMaxMs = 190f,
            ClickDwellMedMs = 105f, ClickDwellMinMs = 60f, ClickDwellMaxMs = 190f, DblClickGapMedMs = 130f,
            DragDurMult = 1.50f, DragGrabMs = 110f, DragDropMs = 95f,
            TargetWpm = 62f, KeyDwellMedMs = 92f, KeyDwellMinMs = 50f, KeyDwellMaxMs = 155f,
            ThinkWords = 8f, ThinkMinMs = 350f, ThinkMaxMs = 650f, SentenceMinMs = 180f, SentenceMaxMs = 380f,
            ScrollGapMedMs = 95f, ScrollGapMinMs = 50f, ScrollGapMaxMs = 190f,
            OuTheta = 3.5f, OuSigmaDip = 12.5f, OuCapDip = 11.0f
        });
    }

    internal static class HumanInput
    {
        private static readonly double TicksPerMs = Stopwatch.Frequency / 1000.0;
        private static readonly long HwCheckIntervalTicks = Math.Max(1L, (long)(32.0 * Stopwatch.Frequency / 1000.0));
        private static readonly HashSet<int> Digraphs;
        private static long _rngSeq = 0L;
        private static int _timerRef = 0;

        static HumanInput()
        {
            Digraphs = new HashSet<int>();
            string dg = "thheineranreonatenndtiesorteofedisitalarsttontngsehaasouiolevecomedehiriroicneea" +
                        "racelichllbemasiomurстнотонаеновниравокорооспопрералоргонеет";
            for (int di = 0; di + 1 < dg.Length; di += 2)
                Digraphs.Add(((int)dg[di] << 16) | dg[di + 1]);
        }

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

        private static bool BeginTimer1ms()
        {
            if (Interlocked.Increment(ref _timerRef) == 1)
            {
                try { if (Win32.timeBeginPeriod(1u) != 0u) { Interlocked.Decrement(ref _timerRef); return false; } }
                catch (Exception) { Interlocked.Decrement(ref _timerRef); return false; }
            }
            return true;
        }

        private static void EndTimer1ms(bool a)
        {
            if (a && Interlocked.Decrement(ref _timerRef) == 0)
            {
                try { Win32.timeEndPeriod(1u); } catch (Exception) { }
            }
        }

        private static void WaitUntilTicks(long t)
        {
            long rem = t - Stopwatch.GetTimestamp();
            while (rem > 0L)
            {
                double remMs = rem / TicksPerMs;
                if (remMs >= 2.0)
                {
                    Thread.Sleep((int)remMs - 1);
                }
                else if (remMs >= 0.5)
                {
                    Thread.Sleep(1);
                }
                else
                {
                    Thread.Yield();
                    if (Stopwatch.GetTimestamp() < t) Thread.Sleep(0);
                    break;
                }
                rem = t - Stopwatch.GetTimestamp();
            }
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

        private static void CheckCursorNotInterruptedLagSafe(int expX, int expY, int prevX, int prevY, double moveDist, bool checkHwKeys)
        {
            if (Program.IsUiPaused)
                throw new AgentException("user_interrupted", Program.IsPausedByHwKill ? "Paused (Ctrl+Alt+Pause/Backspace)" : "Paused from SkyDesk tray", 0, 0);
            if (Program.IsUiReadOnly)
                throw new AgentException("read_only_mode", "Read-only mode active in SkyDesk tray", 0, 0);
            if (checkHwKeys) Win32.CheckHardwareKillSwitch();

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
            DisplaySnapshot disp = Win32.GetDisplaySnapshot();
            uint monDpi;
            Rectangle monRect;
            Win32.TryFindMonitorAtPoint(cx, cy, disp, out monDpi, out monRect);
            double dipToPx = monDpi / 96.0;
            int cap = (int)Math.Round((p.Idx == 0 ? 4 : (p.Idx == 1 ? 8 : 10)) * dipToPx);
            int minDim = Math.Max(12, (int)Math.Round(12.0 * dipToPx));
            int dx = 0, dy = 0;
            if (r[2] >= minDim)
            {
                int mx = Math.Min(cap, r[2] / 5);
                dx = Win32.Clamp((int)Math.Round(rng.NextGaussian() * 0.45 * mx), -mx, mx);
            }
            if (r[3] >= minDim)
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
            Win32.EnsureThreadDpiAware();
            HumanParams pr = p.P;
            DisplaySnapshot disp = Win32.GetDisplaySnapshot();
            Rectangle vs = disp.VirtualBounds;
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

            // DPI-normalize distance (DIPs) and physical spatial amplitudes so 4K@200% matches 1080p@100%
            uint monDpi;
            Rectangle curMonRect;
            if (!Win32.TryFindMonitorAtPoint(tx, ty, disp, out monDpi, out curMonRect))
                Win32.TryFindMonitorAtPoint(sx, sy, disp, out monDpi, out curMonRect);
            float pxToDip = 96f / (float)monDpi;
            double dipToPx = monDpi / 96.0;
            double distDip = dist * pxToDip;

            double fitts = pr.FittsA + pr.FittsB * Math.Log(distDip / 20.0 + 1.0, 2.0) + pr.FittsC * distDip;
            int durMs = (int)Math.Round(Math.Max(pr.DurMinMs * durMult, Math.Min(pr.DurMaxMs * durMult, fitts * rng.Range(0.90, 1.10) * durMult)));
            int steps = Win32.Clamp((int)Math.Round(durMs / 8.0), 8, 240);

            double dHatX = dx / dist, dHatY = dy / dist, nx = -dHatY, ny = dHatX;
            double arcMaxPx = pr.ArcMaxDip * dipToPx;
            double arcMag = Math.Min(arcMaxPx, pr.ArcRatio * dist) * rng.Range(0.4, 1.0) * (allowOv ? 1.0 : 0.4);
            double arc = rng.NextDouble() < 0.5 ? -arcMag : arcMag;

            // Calibrated cubic Bezier overshoot: solve c2 extension alpha so Bezier peak matches target ovFrac
            double ovFrac = (allowOv && distDip >= pr.OvershootMinDistDip && rng.NextDouble() < pr.OvershootProb)
                ? rng.Range(pr.OvershootMinFrac, pr.OvershootMaxFrac)
                : 0.0;
            double ov = dist * ovFrac;
            double c2Ov = (ovFrac > 0.0)
                ? Math.Min(0.45 * dist, dist * ((6.8 * ovFrac + Math.Sqrt(46.24 * ovFrac * ovFrac + 34.56 * ovFrac)) / 6.0))
                : 0.0;

            // Peekaboo single-segment soft overshoot cubic Bezier
            double c1x = sx + 0.28 * dx + arc * nx, c1y = sy + 0.28 * dy + arc * ny;
            double c2x = tx + c2Ov * dHatX - 0.22 * arc * nx, c2y = ty + c2Ov * dHatY - 0.22 * arc * ny;

            // Plamondon Sigma-Lognormal velocity profile normalized on [0, 1] with smooth zero-velocity taper at t -> 1
            double mu1 = rng.Range(-0.88, -0.68), s1 = rng.Range(0.44, 0.56), t02 = 0.0, w2 = 0.0;
            if (ov * pxToDip >= 3.0) { t02 = rng.Range(0.62, 0.70); w2 = rng.Range(0.14, 0.22); }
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
                double uT = 1.0 - tk * tk * tk;
                vk *= uT * uT;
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

            // Ornstein-Uhlenbeck lateral drift + 8-12 Hz physiological tremor (DPI-normalized)
            double dtSec = (durMs / 1000.0) / steps, sqrtDt = Math.Sqrt(dtSec);
            double theta = pr.OuTheta;
            double ouSig = pr.OuSigmaDip * dipToPx;
            double ouCap = pr.OuCapDip * dipToPx * (allowOv ? 1.0 : 0.75);
            double ou = 0.0;
            double tremorAmpPx = pr.TremorAmpDip * dipToPx;
            double settlePx = Math.Max(1.0, pr.SettleRadiusDip * dipToPx);
            double tau = 2.0 * Math.PI, trOmega = tau * rng.Range(8.0, 12.0), trPhi = rng.NextDouble() * tau;

            long startTicks = Stopwatch.GetTimestamp();
            long lastHwCheck = startTicks;
            long durTicks = Math.Max(1L, (long)Math.Round(durMs * TicksPerMs));
            long stepTicks = Math.Max(1L, durTicks / steps);

            // Track starting monitor rect in-memory to avoid per-tick MonitorFromPoint syscalls
            uint tmpDpi;
            Win32.TryFindMonitorAtPoint(sx, sy, disp, out tmpDpi, out curMonRect);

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
                if (now < targetTicks)
                {
                    WaitUntilTicks(targetTicks);
                    now = Stopwatch.GetTimestamp();
                }
                bool checkHw = (i == steps) || (now - lastHwCheck >= HwCheckIntervalTicks);
                if (checkHw) lastHwCheck = now;
                CheckCursorNotInterruptedLagSafe(expX, expY, prevX, prevY, distDip, checkHw);

                int ix, iy;
                if (i == steps) { ix = tx; iy = ty; }
                else
                {
                    double u = uProg[i], om = 1.0 - u, b0 = om * om * om, b1 = 3.0 * om * om * u, b2 = 3.0 * om * u * u, b3 = u * u * u;
                    double bx = b0 * sx + b1 * c1x + b2 * c2x + b3 * tx, by = b0 * sy + b1 * c1y + b2 * c2y + b3 * ty;
                    double env = Math.Sin(Math.PI * u) * Math.Min(1.0, (dist * om) / settlePx);
                    double lat = (ou + tremorAmpPx * Math.Sin(trOmega * (i * dtSec) + trPhi)) * env;
                    ix = (int)Math.Round(bx + lat * nx);
                    iy = (int)Math.Round(by + lat * ny);
                    if (hasVs)
                    {
                        ix = Win32.Clamp(ix, vs.X, vs.X + vs.Width - 1);
                        iy = Win32.Clamp(iy, vs.Y, vs.Y + vs.Height - 1);
                    }
                    if (!curMonRect.Contains(ix, iy))
                    {
                        Rectangle nextMon;
                        if (Win32.TryFindMonitorAtPoint(ix, iy, disp, out tmpDpi, out nextMon))
                        {
                            curMonRect = nextMon;
                        }
                        else
                        {
                            Win32.POINT testPt; testPt.X = ix; testPt.Y = iy;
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
            HumanParams pr = p.P;
            bool tb = BeginTimer1ms();
            try
            {
                MoveCursor(tx, ty, p, ref rng, allowOv, 1.0);
                SleepMs(rng.LogNormalMs(pr.HoverMedMs, 0.30, (int)pr.HoverMinMs, (int)pr.HoverMaxMs), true, tx, ty);
            }
            finally { EndTimer1ms(tb); }
        }

        public static void ClickAtCurrent(int x, int y, bool rb, bool dbl, bool mb, HumanProfile p, ref SplitMix64 rng)
        {
            HumanParams pr = p.P;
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
                    try { SleepMs(rng.LogNormalMs(pr.ClickDwellMedMs, 0.25, (int)pr.ClickDwellMinMs, (int)pr.ClickDwellMaxMs), false, x, y); Win32.SendMouseEvent(up, 0u); released = true; }
                    finally { if (!released) { try { Win32.SendMouseEvent(up, 0u); } catch (Exception) { } } }
                    if (i == 0 && dbl)
                    {
                        uint sysDbl = Win32.GetDoubleClickTime();
                        if (sysDbl < 100u || sysDbl > 2000u) sysDbl = 500u;
                        int cap = Math.Max(55, (int)Math.Min(170.0, 0.5 * sysDbl));
                        SleepMs(rng.LogNormalMs(Math.Min(cap * 0.72, pr.DblClickGapMedMs), 0.22, Math.Min(45, cap), cap), true, x, y);
                    }
                }
                Win32.RecordExpectedCursor(x, y);
            }
            finally { EndTimer1ms(tb); }
        }

        public static void DragFromCurrent(int x1, int y1, int x2, int y2, bool rb, HumanProfile p, ref SplitMix64 rng)
        {
            HumanParams pr = p.P;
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
                    int grab = (int)pr.DragGrabMs, drop = (int)pr.DragDropMs;
                    SleepMs(rng.LogNormalMs(grab, 0.20, Math.Max(20, grab / 2), grab * 2), true, x1, y1);
                    Win32.CheckMutatingAllowed();
                    MoveCursor(x2, y2, p, ref rng, false, pr.DragDurMult);
                    SleepMs(rng.LogNormalMs(drop, 0.20, Math.Max(15, drop / 2), drop * 2), true, x2, y2);
                    Win32.SendMouseEvent(up, 0u);
                    released = true;
                }
                finally { if (!released) { try { Win32.SendMouseEvent(up, 0u); } catch (Exception) { } } }
            }
            finally { EndTimer1ms(tb); }
        }

        private static void ScrollAxis(uint flag, int totalDelta, int x, int y, HumanParams pr, ref SplitMix64 rng)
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
                if (rem > 0L) SleepMs(rng.LogNormalMs(pr.ScrollGapMedMs, 0.28, (int)pr.ScrollGapMinMs, (int)pr.ScrollGapMaxMs), true, x, y);
            }
        }

        public static void ScrollAtCurrent(int x, int y, int delta, int deltaX, HumanProfile p, ref SplitMix64 rng)
        {
            HumanParams pr = p.P;
            Win32.CheckMutatingAllowed();
            Win32.CheckPointTargetAccess(x, y);
            Win32.CheckCursorNotInterrupted(x, y);
            bool tb = BeginTimer1ms();
            try
            {
                ScrollAxis(0x0800u, delta, x, y, pr, ref rng);
                if (delta != 0 && deltaX != 0) SleepMs(rng.LogNormalMs(pr.ScrollGapMedMs, 0.28, (int)pr.ScrollGapMinMs, (int)pr.ScrollGapMaxMs), true, x, y);
                ScrollAxis(0x01000u, deltaX, x, y, pr, ref rng);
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

        private static void SendSurrogatePairWithDwell(char hi, char lo, int ms)
        {
            bool released = false;
            Win32.SendInputsChecked(new Win32.INPUT[] { Win32.MakeUnicodeInput(hi, false), Win32.MakeUnicodeInput(lo, false) });
            try
            {
                SleepMs(ms, false, 0, 0);
                Win32.SendInputsChecked(new Win32.INPUT[] { Win32.MakeUnicodeInput(lo, true), Win32.MakeUnicodeInput(hi, true) });
                released = true;
            }
            finally
            {
                if (!released)
                {
                    try { Win32.SendInputsChecked(new Win32.INPUT[] { Win32.MakeUnicodeInput(lo, true), Win32.MakeUnicodeInput(hi, true) }); }
                    catch (Exception) { }
                }
            }
        }

        public static void TypeText(string text, HumanProfile p, ref SplitMix64 rng)
        {
            if (string.IsNullOrEmpty(text)) return;
            HumanParams pr = p.P;
            Win32.EnsureThreadDpiAware();
            Win32.POINT pt;
            bool trackCur = Win32.GetCursorPos(out pt);
            int curX = trackCur ? pt.X : 0, curY = trackCur ? pt.Y : 0;

            // Calibrate base flight accounting for lognormal mean shift, word/punctuation overhead, sentence & think pauses
            int thW = (int)pr.ThinkWords;
            double thinkPerChar = (thW > 0) ? (((pr.ThinkMinMs + pr.ThinkMaxMs) * 0.5) / (thW * 5.5)) : 0.0;
            double sentPerChar = ((pr.SentenceMinMs + pr.SentenceMaxMs) * 0.5) / 80.0;
            double baseFlight = Math.Max(12.0, ((12000.0 / pr.TargetWpm) - (pr.KeyDwellMedMs * 1.032) - thinkPerChar - sentPerChar) * 0.94);
            int fMin = Math.Max(10, (int)Math.Round(baseFlight * 0.35)), fMaxBase = Math.Max(fMin + 40, (int)Math.Round(baseFlight * 3.2));
            double wordMult = rng.Range(0.85, 1.15);
            int wordsSinceThink = 0;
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

                    int dwell = rng.LogNormalMs(pr.KeyDwellMedMs, 0.25, (int)pr.KeyDwellMinMs, (int)pr.KeyDwellMaxMs);
                    bool wasSurr = false;
                    if (c == '\n' || c == '\r' || c == '\t')
                    {
                        ushort vk = (c == '\t') ? (ushort)0x09 : (ushort)0x0D;
                        SendSingleKeyWithDwell(Win32.MakeVkInput(vk, false), Win32.MakeVkInput(vk, true), dwell);
                    }
                    else if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        char low = text[++i];
                        wasSurr = true;
                        SendSurrogatePairWithDwell(c, low, dwell);
                    }
                    else SendSingleKeyWithDwell(Win32.MakeUnicodeInput(c, false), Win32.MakeUnicodeInput(c, true), dwell);

                    if (i + 1 >= text.Length) break;
                    char nextC = text[i + 1];
                    if (nextC == '\r' && i + 2 < text.Length && text[i + 2] == '\n') nextC = '\n';
                    if (wasSurr || !char.IsWhiteSpace(c)) inWord = true;
                    else if (inWord) { inWord = false; wordsSinceThink++; wordMult = rng.Range(0.85, 1.15); }

                    double fMed = baseFlight * wordMult;
                    if (!wasSurr && !char.IsSurrogate(c) && !char.IsSurrogate(nextC))
                    {
                        char curL = char.ToLowerInvariant(c), nxtL = char.ToLowerInvariant(nextC);
                        if (nxtL == curL && !char.IsWhiteSpace(nextC)) fMed *= 0.80;
                        else if (Digraphs.Contains(((int)curL << 16) | nxtL)) fMed *= 0.85;
                    }
                    if (!char.IsSurrogate(nextC) && (char.IsUpper(nextC) || "~!@#$%^&*()_+{}|:\"<>?".IndexOf(nextC) >= 0)) fMed *= 1.20;
                    if (nextC == ' ' || (!char.IsSurrogate(nextC) && char.IsPunctuation(nextC))) fMed *= 1.35;

                    int flight = rng.LogNormalMs(fMed, 0.30, fMin, Math.Max(fMaxBase, (int)Math.Round(fMed * 2.2)));
                    if (!wasSurr && (c == '.' || c == '!' || c == '?' || c == '\n' || c == '\r'))
                        flight += (int)Math.Round(rng.Range(pr.SentenceMinMs, pr.SentenceMaxMs));
                    if (thW > 0 && wordsSinceThink >= nextThink)
                    {
                        flight += (int)Math.Round(rng.Range(pr.ThinkMinMs, pr.ThinkMaxMs));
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
            HumanParams pr = p.P;
            bool tb = BeginTimer1ms();
            int pressed = 0, n = vks.Length;
            try
            {
                for (int i = 0; i < n - 1; i++)
                {
                    SendVk(vks[i], false);
                    pressed = i + 1;
                    SleepMs(rng.LogNormalMs(pr.KeyDwellMedMs * 0.65, 0.25, 18, 95), false, 0, 0);
                }
                SendVk(vks[n - 1], false);
                pressed = n;
                SleepMs(rng.LogNormalMs(pr.KeyDwellMedMs, 0.25, (int)pr.KeyDwellMinMs, (int)pr.KeyDwellMaxMs), false, 0, 0);
                SendVk(vks[n - 1], true);
                pressed = n - 1;
                for (int i = n - 2; i >= 0; i--)
                {
                    SleepMs(rng.LogNormalMs(pr.KeyDwellMedMs * 0.50, 0.25, 14, 75), false, 0, 0);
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
            HumanParams pr = p.P;
            int ms;
            if (mode == 1) ms = rng.LogNormalMs(pr.HoverMedMs * 2.0, 0.25, 50, 280);
            else if (mode == 2)
            {
                int lo = p.Idx == 0 ? 30 : (p.Idx == 1 ? 70 : 130);
                int hi = p.Idx == 0 ? 60 : (p.Idx == 1 ? 150 : 260);
                ms = rng.LogNormalMs((lo + hi) * 0.48, 0.25, lo, hi);
            }
            else ms = rng.LogNormalMs(pr.HoverMedMs, 0.28, (int)pr.HoverMinMs, (int)pr.HoverMaxMs);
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
