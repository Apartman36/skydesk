using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace WinSshGui
{
    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("a5cd92ff-29be-454c-8d04-d82879fb3f1b")]
    internal interface IVirtualDesktopManager
    {
        [PreserveSig]
        int IsWindowOnCurrentVirtualDesktop(IntPtr w, [MarshalAs(UnmanagedType.Bool)] out bool ok);
        [PreserveSig]
        int GetWindowDesktopId(IntPtr w, out Guid id);
        [PreserveSig]
        int MoveWindowToDesktop(IntPtr w, [In] ref Guid id);
    }

    internal sealed class WindowInfo
    {
        public IntPtr Hwnd;
        public uint Pid;
        public string Proc;
        public string Title;
        public bool Clk;
    }

    internal sealed class WindowSelector
    {
        public string Query;
        public string Process;
        public Regex Rx;
        public string Excl;
        public string ExclProc;
        public long Hwnd;

        public bool HasPos
        {
            get { return !string.IsNullOrEmpty(Query) || !string.IsNullOrEmpty(Process) || Rx != null || Hwnd != 0L; }
        }

        public bool HasNeg
        {
            get { return !string.IsNullOrEmpty(Excl) || !string.IsNullOrEmpty(ExclProc); }
        }

        public WindowSelector WithQuery(string q)
        {
            return new WindowSelector { Query = q, Process = Process, Rx = Rx, Excl = Excl, ExclProc = ExclProc, Hwnd = Hwnd };
        }

        public bool Matches(IntPtr hWnd, string pname, string title)
        {
            if (Hwnd != 0L && hWnd.ToInt64() != Hwnd) return false;
            if (!string.IsNullOrEmpty(Process) &&
                !string.Equals(Program.NormalizeProcessName(pname), Program.NormalizeProcessName(Process), StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrEmpty(Query) &&
                pname.IndexOf(Query, StringComparison.OrdinalIgnoreCase) < 0 &&
                title.IndexOf(Query, StringComparison.OrdinalIgnoreCase) < 0)
                return false;
            if (!string.IsNullOrEmpty(Excl) &&
                title.IndexOf(Excl, StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            if (!string.IsNullOrEmpty(ExclProc))
            {
                string np = Program.NormalizeProcessName(pname);
                string[] eps = ExclProc.Split(',');
                for (int i = 0; i < eps.Length; i++)
                {
                    string cep = Program.NormalizeProcessName(eps[i]);
                    if (cep.Length > 0 && string.Equals(np, cep, StringComparison.OrdinalIgnoreCase)) return false;
                }
            }
            if (Rx != null)
            {
                try { if (!Rx.IsMatch(title)) return false; }
                catch (RegexMatchTimeoutException)
                {
                    throw new AgentException("invalid_argument", "title_regex timeout", 0, 0);
                }
            }
            return true;
        }
    }

    internal sealed class MonitorEntry
    {
        public IntPtr Hm;
        public Rectangle Bounds;
        public bool Primary;
        public string Dev;
        public uint DpiX;
        public uint DpiY;
    }

    internal sealed class DisplaySnapshot
    {
        public Rectangle VirtualBounds;
        public MonitorEntry[] Monitors;
        public string LayoutHash;
        public long TimestampTicks;
    }

    internal static partial class Win32
    {
        public delegate bool EnumWindowsProc(IntPtr h, IntPtr lp);
        public delegate bool MonitorEnumProc(IntPtr h, IntPtr dc, ref RECT r, IntPtr lp);
        public delegate void WinEventDelegate(IntPtr h, uint ev, IntPtr w, int obj, int ch, uint tid, uint t);

        [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] public static extern bool K32GetProcessMemoryInfo(IntPtr p, out PROCESS_MEMORY_COUNTERS c, uint cb);
        [DllImport("kernel32.dll")] public static extern bool K32GetProcessMemoryInfo(IntPtr p, out PROCESS_MEMORY_COUNTERS_EX c, uint cb);
        [DllImport("kernel32.dll")] public static extern bool ProcessIdToSessionId(uint pid, out uint sid);
        [DllImport("kernel32.dll")] public static extern uint WTSGetActiveConsoleSessionId();
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint a, bool inh, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool QueryFullProcessImageName(IntPtr p, uint f, StringBuilder sb, ref uint n);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint f);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CreateProcessW(
            string lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string lpCurrentDirectory,
            ref STARTUPINFOW lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool OpenProcessToken(IntPtr p, uint a, out IntPtr t);
        [DllImport("advapi32.dll")] public static extern bool GetTokenInformation(IntPtr t, int c, IntPtr b, uint n, out uint r);
        [DllImport("advapi32.dll")] public static extern IntPtr GetSidSubAuthorityCount(IntPtr s);
        [DllImport("advapi32.dll")] public static extern IntPtr GetSidSubAuthority(IntPtr s, uint i);
        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr f);
        [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr f);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern IntPtr OpenInputDesktop(uint f, bool inh, uint a);
        [DllImport("user32.dll")] public static extern bool CloseDesktop(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetUserObjectInformation(IntPtr h, int i, byte[] b, uint n, out uint r);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint c);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint f);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT pt);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int idx);
        [DllImport("user32.dll")] public static extern bool IsHungAppWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool GetGUIThreadInfo(uint tid, ref GUITHREADINFO g);
        [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr h, ref POINT pt);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder sb, int n);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lp);
        [DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr r, MonitorEnumProc cb, IntPtr lp);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfo(IntPtr h, ref MONITORINFOEX m);
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
        [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint mn, uint mx, IntPtr mod, WinEventDelegate cb, uint pid, uint tid, uint f);
        [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
        [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool f);
        [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int pid);
        [DllImport("user32.dll")] public static extern void SwitchToThisWindow(IntPtr h, bool f);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr h);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int a, out RECT r, int n);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int a, out int v, int n);
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int n);
        [DllImport("dwmapi.dll")] public static extern int DwmExtendFrameIntoClientArea(IntPtr h, ref MARGINS m);
        [DllImport("ntdll.dll")] public static extern int RtlGetVersion(ref RTL_OSVERSIONINFOW v);
        [DllImport("user32.dll")] public static extern bool ReleaseCapture();
        [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr wp, IntPtr lp);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr ins, int x, int y, int w, int cy, uint f);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr wp, IntPtr lp);
        [DllImport("user32.dll")] public static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr wp, IntPtr lp, uint f, uint to, out IntPtr r);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT pt, uint f);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr h, uint f);
        [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr h, uint aff);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern uint RegisterWindowMessage(string lpString);
        [DllImport("user32.dll")] public static extern IntPtr GetProcessWindowStation();
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr ILCreateFromPathW(string path);
        [DllImport("shell32.dll")] public static extern void ILFree(IntPtr pidl);
        [DllImport("shell32.dll")] public static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr apidl, uint dwFlags);
        [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr h, int t, out uint dx, out uint dy);
        [DllImport("shcore.dll")] public static extern int SetProcessDpiAwareness(int value);
        [DllImport("user32.dll")] public static extern uint MsgWaitForMultipleObjectsEx(uint n, IntPtr[] p, uint ms, uint m, uint f);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool PeekMessage(out MSG m, IntPtr h, uint mn, uint mx, uint rm);
        [DllImport("user32.dll")] public static extern bool TranslateMessage(ref MSG m);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr DispatchMessage(ref MSG m);

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_MEMORY_COUNTERS
        {
            public uint cb, pf;
            public UIntPtr pws, WorkingSetSize, p1, p2, p3, p4, p5, p6;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_MEMORY_COUNTERS_EX
        {
            public uint cb, pf;
            public UIntPtr pws, WorkingSetSize, p1, p2, p3, p4, p5, p6, PrivateUsage;
        }

        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] public struct MSG { public IntPtr h; public uint m; public IntPtr wp, lp; public uint t; public POINT pt; }
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] public struct MARGINS { public int Left, Right, Top, Bottom; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct RTL_OSVERSIONINFOW
        {
            public uint dwOSVersionInfoSize;
            public uint dwMajorVersion;
            public uint dwMinorVersion;
            public uint dwBuildNumber;
            public uint dwPlatformId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szCSDVersion;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] public struct MONITORINFOEX { public uint cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice; }
        [StructLayout(LayoutKind.Sequential)] public struct GUITHREADINFO { public uint cbSize, flags; public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret; public RECT rcCaret; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct STARTUPINFOW
        {
            public uint cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public uint dwX, dwY, dwXSize, dwYSize;
            public uint dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public ushort wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public uint dwProcessId;
            public uint dwThreadId;
        }

        public const int DWMWA_CLOAKED = 14;
        public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        public const int DWMWA_BORDER_COLOR = 34;
        public const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
        public const uint MONITOR_DEFAULTTONULL = 0;
        public const uint GW_ENABLEDPOPUP = 6u;
        public const uint EVENT_SYSTEM_FOREGROUND = 0x0003u;
        public const uint EVENT_OBJECT_NAMECHANGE = 0x800Cu;
        public const uint WINEVENT_OUTOFCONTEXT = 0x0000u;
        public static readonly Guid ClsidVdm = new Guid("aa509086-5ca9-4c25-8f95-589d3c07b48a");
        public static readonly int SelfRid;

        public static uint GetWindowsBuildNumber()
        {
            try
            {
                RTL_OSVERSIONINFOW vi = new RTL_OSVERSIONINFOW();
                vi.dwOSVersionInfoSize = (uint)Marshal.SizeOf(typeof(RTL_OSVERSIONINFOW));
                if (RtlGetVersion(ref vi) == 0 && vi.dwMajorVersion >= 10u)
                    return vi.dwBuildNumber;
            }
            catch (Exception) { }
            return 0u;
        }

        static Win32()
        {
            int rid = GetProcessIntegrityRid(unchecked((uint)Process.GetCurrentProcess().Id));
            SelfRid = rid > 0 ? rid : 0x2000;
        }

        public static int GetProcessIntegrityRid(uint pid)
        {
            if (pid == 0) return -1;
            IntPtr hProc = OpenProcess(0x1000u, false, pid);
            if (hProc == IntPtr.Zero)
            {
                int openErr = Marshal.GetLastWin32Error();
                return openErr == 5 ? 0x3000 : -1;
            }
            IntPtr hTok = IntPtr.Zero;
            IntPtr buf = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(hProc, 0x0008u, out hTok))
                {
                    int err = Marshal.GetLastWin32Error();
                    return err == 5 ? 0x3000 : -1;
                }
                uint len;
                GetTokenInformation(hTok, 25, IntPtr.Zero, 0, out len);
                if (len == 0) return -1;
                buf = Marshal.AllocHGlobal((int)len);
                if (!GetTokenInformation(hTok, 25, buf, len, out len)) return -1;
                IntPtr pSid = Marshal.ReadIntPtr(buf);
                if (pSid == IntPtr.Zero) return -1;
                IntPtr pCnt = GetSidSubAuthorityCount(pSid);
                if (pCnt == IntPtr.Zero) return -1;
                byte cnt = Marshal.ReadByte(pCnt);
                if (cnt == 0) return -1;
                IntPtr pRid = GetSidSubAuthority(pSid, (uint)(cnt - 1));
                return pRid != IntPtr.Zero ? Marshal.ReadInt32(pRid) : -1;
            }
            catch (Exception) { return -1; }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                if (hTok != IntPtr.Zero) CloseHandle(hTok);
                CloseHandle(hProc);
            }
        }

        public static IntPtr GetRootHwnd(IntPtr h)
        {
            if (h == IntPtr.Zero) return IntPtr.Zero;
            IntPtr r = GetAncestor(h, 2u /* GA_ROOT */);
            return r != IntPtr.Zero ? r : h;
        }

        public static void CheckTargetWindowAccess(IntPtr h, bool hung)
        {
            if (h == IntPtr.Zero) return;
            IntPtr root = GetRootHwnd(h);
            uint pid = GetWindowPid(root);
            if (pid != 0u && pid == unchecked((uint)Program.SelfPid))
                throw new AgentException("target_self_blocked", "Cannot target SkyDesk own window", unchecked((int)pid), Program.SelfPid);
            if (hung && IsHungAppWindow(root))
                throw new AgentException("target_hung", "Target hung", 0, 0);
            if (pid == 0u) return;
            int targetIl = GetProcessIntegrityRid(pid);
            if (targetIl > SelfRid)
                throw new AgentException("target_elevated", "Target elevated", targetIl, SelfRid);
        }

        public static void CheckPointTargetAccess(int x, int y)
        {
            POINT pt; pt.X = x; pt.Y = y;
            IntPtr hwnd = WindowFromPoint(pt);
            if (hwnd != IntPtr.Zero) CheckTargetWindowAccess(hwnd, true);
        }

        public static double GetSelfRamMb()
        {
            try
            {
                PROCESS_MEMORY_COUNTERS pmc;
                pmc.cb = (uint)Marshal.SizeOf(typeof(PROCESS_MEMORY_COUNTERS));
                if (K32GetProcessMemoryInfo(GetCurrentProcess(), out pmc, pmc.cb))
                    return Math.Round(pmc.WorkingSetSize.ToUInt64() / (1024.0 * 1024.0), 1);
            }
            catch (Exception) { }
            using (Process me = Process.GetCurrentProcess())
                return Math.Round(me.WorkingSet64 / (1024.0 * 1024.0), 1);
        }

        public static double GetSelfPrivateRamMb()
        {
            try
            {
                PROCESS_MEMORY_COUNTERS_EX pmc = new PROCESS_MEMORY_COUNTERS_EX();
                pmc.cb = (uint)Marshal.SizeOf(typeof(PROCESS_MEMORY_COUNTERS_EX));
                if (K32GetProcessMemoryInfo(GetCurrentProcess(), out pmc, pmc.cb) && pmc.PrivateUsage != UIntPtr.Zero)
                    return Math.Round(pmc.PrivateUsage.ToUInt64() / (1024.0 * 1024.0), 1);
            }
            catch (Exception) { }
            try
            {
                using (Process me = Process.GetCurrentProcess())
                    return Math.Round(me.PrivateMemorySize64 / (1024.0 * 1024.0), 1);
            }
            catch (Exception) { return GetSelfRamMb(); }
        }

        private static volatile int _threadDpiCtxState = 0; // 0=unknown, 1=PMv2 supported, -1=unsupported (Win8.1/Win10<=1607)
        private static int _procDpiFallbackDone = 0;
        private static readonly object _dispCacheLock = new object();
        private static DisplaySnapshot _dispCache;
        private static readonly long DispCacheTtlTicks = Math.Max(1L, Stopwatch.Frequency / 4);

        private static void ApplyLegacyProcessDpiFallbackOnce()
        {
            if (Interlocked.Exchange(ref _procDpiFallbackDone, 1) != 0) return;
            try
            {
                int hr = SetProcessDpiAwareness(2 /* PROCESS_PER_MONITOR_DPI_AWARE */);
                if (hr == 0 || hr == unchecked((int)0x80070005)) return;
            }
            catch (Exception) { }
            try { SetProcessDPIAware(); } catch (Exception) { }
        }

        public static void InitProcessDpiAwareness()
        {
            try
            {
                if (SetProcessDpiAwarenessContext(new IntPtr(-4)))
                {
                    _threadDpiCtxState = 1;
                    return;
                }
            }
            catch (EntryPointNotFoundException) { _threadDpiCtxState = -1; }
            catch (DllNotFoundException) { _threadDpiCtxState = -1; }
            catch (Exception) { }
            ApplyLegacyProcessDpiFallbackOnce();
        }

        public static void EnsureThreadDpiAware()
        {
            int st = _threadDpiCtxState;
            if (st < 0)
            {
                if (Interlocked.CompareExchange(ref _procDpiFallbackDone, 0, 0) == 0)
                    ApplyLegacyProcessDpiFallbackOnce();
                return;
            }
            try
            {
                SetThreadDpiAwarenessContext(new IntPtr(-4));
                if (st == 0) _threadDpiCtxState = 1;
            }
            catch (EntryPointNotFoundException)
            {
                _threadDpiCtxState = -1;
                ApplyLegacyProcessDpiFallbackOnce();
            }
            catch (DllNotFoundException)
            {
                _threadDpiCtxState = -1;
                ApplyLegacyProcessDpiFallbackOnce();
            }
            catch (Exception) { }
        }

        public static void ValidatePointOnMonitor(int x, int y)
        {
            POINT pt;
            pt.X = x;
            pt.Y = y;
            if (MonitorFromPoint(pt, MONITOR_DEFAULTTONULL) == IntPtr.Zero)
                throw new AgentException("point_off_screen", "Off screen", x, y);
        }

        public static void FocusWindowPreserveState(IntPtr hwnd)
        {
            if (IsIconic(hwnd)) ShowWindow(hwnd, 9);
            SwitchToThisWindow(hwnd, true);
            SetForegroundWindow(hwnd);
            if (GetForegroundWindow() == hwnd) return;

            uint curTid = GetCurrentThreadId();
            IntPtr fg = GetForegroundWindow();
            uint p;
            uint fgTid = (fg != IntPtr.Zero && !IsHungAppWindow(fg)) ? GetWindowThreadProcessId(fg, out p) : 0u;
            uint tgtTid = !IsHungAppWindow(hwnd) ? GetWindowThreadProcessId(hwnd, out p) : 0u;
            bool attFg = false, attTgt = false;
            try
            {
                if (fgTid != 0u && fgTid != curTid) attFg = AttachThreadInput(curTid, fgTid, true);
                if (tgtTid != 0u && tgtTid != curTid && tgtTid != fgTid) attTgt = AttachThreadInput(curTid, tgtTid, true);
                AllowSetForegroundWindow(-1);
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attTgt) AttachThreadInput(curTid, tgtTid, false);
                if (attFg) AttachThreadInput(curTid, fgTid, false);
            }
            if (GetForegroundWindow() == hwnd) return;

            // Unassigned VK 0xE8 refreshes foreground-lock input state without activating Win32 menu bars
            try { SendVkCombo(new ushort[] { 0xE8 }); AllowSetForegroundWindow(-1); BringWindowToTop(hwnd); SetForegroundWindow(hwnd); }
            catch (Exception) { }
        }

        public static string GetWindowTitle(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return "";
            int len = GetWindowTextLength(hwnd);
            if (len <= 0) return "";
            StringBuilder sb = new StringBuilder(Math.Min(len + 1, 513));
            GetWindowText(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        public static uint GetWindowPid(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return 0;
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            return pid;
        }

        public static string GetProcessNameFast(uint pid, Dictionary<uint, string> cache)
        {
            if (pid == 0) return "";
            string cached;
            if (cache != null && cache.TryGetValue(pid, out cached)) return cached;

            string name = "";
            IntPtr hProc = OpenProcess(0x1000u, false, pid);
            if (hProc != IntPtr.Zero)
            {
                try
                {
                    StringBuilder sb = new StringBuilder(512);
                    uint size = (uint)sb.Capacity;
                    if (QueryFullProcessImageName(hProc, 0, sb, ref size) && size > 0)
                        name = Path.GetFileNameWithoutExtension(sb.ToString()) ?? "";
                }
                finally { CloseHandle(hProc); }
            }
            if (string.IsNullOrEmpty(name))
            {
                try { using (Process pr = Process.GetProcessById(unchecked((int)pid))) name = pr.ProcessName ?? ""; }
                catch (Exception) { }
            }
            if (cache != null) cache[pid] = name;
            return name;
        }

        public static int GetWindowCloakedState(IntPtr hwnd)
        {
            try
            {
                int cloaked;
                if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out cloaked, Marshal.SizeOf(typeof(int))) == 0)
                    return cloaked;
            }
            catch (Exception) { }
            return 0;
        }

        private sealed class EnumState
        {
            public WindowSelector Sel;
            public int Lim;
            public bool NoCloak;
            public readonly List<WindowInfo> Res = new List<WindowInfo>();
            public readonly Dictionary<uint, string> Pids = new Dictionary<uint, string>();

            public bool Callback(IntPtr h, IntPtr lp)
            {
                if (h == IntPtr.Zero || !IsWindowVisible(h)) return true;
                string title = GetWindowTitle(h);
                if (string.IsNullOrEmpty(title)) return true;
                int cloaked = GetWindowCloakedState(h);
                if (NoCloak && cloaked != 0) return true;
                if (!NoCloak && (cloaked & 1) != 0) return true;

                uint pid;
                GetWindowThreadProcessId(h, out pid);
                if (pid == unchecked((uint)Program.SelfPid)) return true;
                string pname = GetProcessNameFast(pid, Pids);

                if (Sel == null || Sel.Matches(h, pname, title))
                {
                    Res.Add(new WindowInfo { Hwnd = h, Pid = pid, Proc = pname, Title = title, Clk = cloaked != 0 });
                    if (Lim > 0 && Res.Count >= Lim) return false;
                }
                return true;
            }
        }

        public static List<WindowInfo> EnumerateTopLevelWindows(WindowSelector sel, int lim, bool noCloak)
        {
            if (sel != null && sel.Hwnd != 0L)
            {
                var single = new List<WindowInfo>();
                IntPtr h = new IntPtr(sel.Hwnd);
                if (IsWindow(h) && IsWindowVisible(h))
                {
                    int cloaked = GetWindowCloakedState(h);
                    if (!(noCloak && cloaked != 0) && !(!noCloak && (cloaked & 1) != 0))
                    {
                        string title = GetWindowTitle(h);
                        uint pid = GetWindowPid(h);
                        if (pid != unchecked((uint)Program.SelfPid))
                        {
                            string pname = GetProcessNameFast(pid, null);
                            if (sel.Matches(h, pname, title))
                                single.Add(new WindowInfo { Hwnd = h, Pid = pid, Proc = pname, Title = title, Clk = cloaked != 0 });
                        }
                    }
                }
                return single;
            }
            EnumState st = new EnumState { Sel = sel, Lim = lim, NoCloak = noCloak };
            EnumWindowsProc cb = st.Callback;
            EnumWindows(cb, IntPtr.Zero);
            GC.KeepAlive(cb);
            return st.Res;
        }

        public static string GetWindowClassName(IntPtr h)
        {
            if (h == IntPtr.Zero) return "";
            StringBuilder sb = new StringBuilder(64);
            int n = GetClassName(h, sb, sb.Capacity);
            return n > 0 ? sb.ToString(0, n) : "";
        }

        public static Dictionary<string, object> MakeHitDict(IntPtr rh, uint pid, string pn)
        {
            return new Dictionary<string, object>
            {
                { "process", pn },
                { "pid", (int)pid },
                { "title", GetWindowTitle(rh) },
                { "hwnd", rh.ToInt64() }
            };
        }

        public static Dictionary<string, object> GetHitInfoAtPoint(int x, int y, out IntPtr rh, out IntPtr rw, out uint pid, out string pn)
        {
            POINT pt; pt.X = x; pt.Y = y;
            rw = WindowFromPoint(pt);
            rh = GetRootHwnd(rw);
            pid = GetWindowPid(rh);
            pn = GetProcessNameFast(pid, null);
            return MakeHitDict(rh, pid, pn);
        }

        private sealed class PopupEnumState
        {
            public IntPtr Fg, Own;
            public uint FgPid, OwnPid;
            public bool Glob, MenuAct;
            public readonly HashSet<IntPtr> Seen = new HashSet<IntPtr>();
            public readonly List<IntPtr> Pops = new List<IntPtr>();

            public void TryAdd(IntPtr h)
            {
                if (h != IntPtr.Zero && IsWindowVisible(h) && !IsHungAppWindow(h) && Seen.Add(h)) Pops.Add(h);
            }

            public bool Callback(IntPtr h, IntPtr lp)
            {
                if (Pops.Count >= 8) return false;
                if (h == IntPtr.Zero || Seen.Contains(h) || !IsWindowVisible(h)) return true;
                string cls = GetWindowClassName(h);
                bool isMenuCls = (cls == "#32768");
                bool isPopupCls = cls.Length > 0 && "|DropDown|ComboLBox|PopupHost|Xaml_WindowedPopupClass|Chrome_WidgetWin_2|".IndexOf("|" + cls + "|", StringComparison.Ordinal) >= 0;
                if (!isMenuCls && !isPopupCls && !(Glob && MenuAct)) return true;

                IntPtr owner = GetWindow(h, 4u /* GW_OWNER */);
                bool ownedByTarget = (owner != IntPtr.Zero && (owner == Fg || (Glob && Own != IntPtr.Zero && owner == Own)));
                uint hPid = (isMenuCls && Glob) ? 0u : GetWindowPid(h);
                bool samePid = (hPid != 0u && (hPid == FgPid || (Glob && OwnPid != 0u && hPid == OwnPid)));

                bool match = (Glob && isMenuCls) || ((isMenuCls || isPopupCls) && (ownedByTarget || samePid)) || (Glob && MenuAct && ownedByTarget);
                if (!match || IsHungAppWindow(h) || GetWindowCloakedState(h) != 0) return true;

                if (Seen.Add(h)) Pops.Add(h);
                return Pops.Count < 8;
            }
        }

        public static List<IntPtr> FindVisiblePopupMenuWindows(IntPtr fg, bool incGlob)
        {
            PopupEnumState st = new PopupEnumState { Fg = fg, FgPid = GetWindowPid(fg), Glob = incGlob };
            if (fg != IntPtr.Zero) st.Seen.Add(fg);

            GUITHREADINFO gti = new GUITHREADINFO();
            gti.cbSize = (uint)Marshal.SizeOf(typeof(GUITHREADINFO));
            if (GetGUIThreadInfo(0u, ref gti))
            {
                st.MenuAct = (gti.flags & 0x0014u /* GUI_INMENUMODE | GUI_POPUPMENUMODE */) != 0u;
                st.Own = gti.hwndMenuOwner;
                st.OwnPid = (st.Own != IntPtr.Zero) ? GetWindowPid(st.Own) : 0u;
                if (incGlob && st.MenuAct) st.TryAdd(st.Own);
                if (incGlob && gti.hwndCapture != IntPtr.Zero)
                {
                    IntPtr capRoot = GetRootHwnd(gti.hwndCapture);
                    if (string.Equals(GetWindowClassName(capRoot), "#32768", StringComparison.Ordinal)) st.TryAdd(capRoot);
                }
            }

            if (fg != IntPtr.Zero) st.TryAdd(GetWindow(fg, GW_ENABLEDPOPUP));

            EnumWindowsProc cb = st.Callback;
            EnumWindows(cb, IntPtr.Zero);
            GC.KeepAlive(cb);
            return st.Pops;
        }

        private static Rectangle GetVirtualScreenBoundsRaw()
        {
            int vx = GetSystemMetrics(76);
            int vy = GetSystemMetrics(77);
            int vw = GetSystemMetrics(78);
            int vh = GetSystemMetrics(79);
            if (vw > 0 && vh > 0) return new Rectangle(vx, vy, vw, vh);
            return Rectangle.Empty;
        }

        public static Rectangle GetVirtualScreenBounds()
        {
            EnsureThreadDpiAware();
            return GetVirtualScreenBoundsRaw();
        }

        private sealed class MonitorEnumState
        {
            public readonly List<MonitorEntry> Monitors = new List<MonitorEntry>();

            public bool Callback(IntPtr hm, IntPtr dc, ref RECT r, IntPtr d)
            {
                if (hm == IntPtr.Zero) return true;
                MONITORINFOEX mi = new MONITORINFOEX();
                mi.cbSize = (uint)Marshal.SizeOf(typeof(MONITORINFOEX));
                if (!GetMonitorInfo(hm, ref mi)) return true;
                int w = mi.rcMonitor.Right - mi.rcMonitor.Left;
                int h = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                if (w <= 0 || h <= 0) return true;

                uint dpiX = 96u;
                uint dpiY = 96u;
                try
                {
                    uint dx, dy;
                    if (GetDpiForMonitor(hm, 0, out dx, out dy) == 0 && dx > 0u && dy > 0u) { dpiX = dx; dpiY = dy; }
                }
                catch (Exception) { }

                Monitors.Add(new MonitorEntry
                {
                    Hm = hm,
                    Bounds = new Rectangle(mi.rcMonitor.Left, mi.rcMonitor.Top, w, h),
                    Primary = (mi.dwFlags & 1u) != 0u,
                    Dev = mi.szDevice ?? "",
                    DpiX = dpiX,
                    DpiY = dpiY
                });
                return true;
            }
        }

        public static DisplaySnapshot GetDisplaySnapshot()
        {
            EnsureThreadDpiAware();
            Rectangle vs = GetVirtualScreenBoundsRaw();
            long now = Stopwatch.GetTimestamp();
            lock (_dispCacheLock)
            {
                if (_dispCache != null && (now - _dispCache.TimestampTicks) < DispCacheTtlTicks && _dispCache.VirtualBounds == vs)
                    return _dispCache;
            }
            MonitorEnumState st = new MonitorEnumState();
            MonitorEnumProc cb = st.Callback;
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
            GC.KeepAlive(cb);
            MonitorEntry[] arr = st.Monitors.ToArray();
            string lh = Program.ComputeDisplayHash(vs, arr);
            DisplaySnapshot snap = new DisplaySnapshot
            {
                VirtualBounds = vs,
                Monitors = arr,
                LayoutHash = lh,
                TimestampTicks = Stopwatch.GetTimestamp()
            };
            lock (_dispCacheLock) { _dispCache = snap; }
            return snap;
        }

        public static bool TryFindMonitorAtPoint(int x, int y, DisplaySnapshot snap, out uint dpi, out Rectangle monRect)
        {
            dpi = 96u;
            monRect = Rectangle.Empty;
            if (snap != null && snap.Monitors != null)
            {
                MonitorEntry[] ms = snap.Monitors;
                for (int i = 0; i < ms.Length; i++)
                {
                    if (ms[i].Bounds.Contains(x, y))
                    {
                        dpi = (ms[i].DpiX >= 72u && ms[i].DpiX <= 480u) ? ms[i].DpiX : 96u;
                        monRect = ms[i].Bounds;
                        return true;
                    }
                }
            }
            return false;
        }

        public static List<MonitorEntry> EnumerateMonitors()
        {
            return new List<MonitorEntry>(GetDisplaySnapshot().Monitors);
        }

        private static bool ContainsControlChars(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c < 0x20 || c == 0x7F) return true;
            }
            return false;
        }

        private static string QuoteWin32Arg(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return "\"\"";
            bool needQuote = false;
            for (int i = 0; i < arg.Length; i++)
            {
                char c = arg[i];
                if (c == ' ' || c == '\t' || c == '"') { needQuote = true; break; }
            }
            if (!needQuote) return arg;
            StringBuilder sb = new StringBuilder(arg.Length + 8);
            sb.Append('"');
            int bs = 0;
            for (int i = 0; i < arg.Length; i++)
            {
                char c = arg[i];
                if (c == '\\') bs++;
                else if (c == '"')
                {
                    sb.Append('\\', bs * 2 + 1);
                    sb.Append('"');
                    bs = 0;
                }
                else
                {
                    if (bs > 0) { sb.Append('\\', bs); bs = 0; }
                    sb.Append(c);
                }
            }
            if (bs > 0) sb.Append('\\', bs * 2);
            sb.Append('"');
            return sb.ToString();
        }

        private static string TryLookupAppPathRegistry(string fileName)
        {
            string subKey = "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\App Paths\\" + fileName;
            RegistryKey[] roots = new RegistryKey[] { Registry.CurrentUser, Registry.LocalMachine };
            for (int i = 0; i < roots.Length; i++)
            {
                try
                {
                    using (RegistryKey rk = roots[i].OpenSubKey(subKey, false))
                    {
                        if (rk == null) continue;
                        string val = rk.GetValue(null) as string;
                        if (string.IsNullOrWhiteSpace(val)) continue;
                        val = Environment.ExpandEnvironmentVariables(val.Trim().Trim('"'));
                        if (val.Length > 0 && File.Exists(val)) return Path.GetFullPath(val);
                    }
                }
                catch (Exception) { }
            }
            return null;
        }

        private static readonly HashSet<string> BlockedLaunchLolBins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "powershell", "powershell.exe",
            "pwsh", "pwsh.exe",
            "cmd", "cmd.exe",
            "mshta", "mshta.exe",
            "wscript", "wscript.exe",
            "cscript", "cscript.exe",
            "regsvr32", "regsvr32.exe",
            "rundll32", "rundll32.exe",
            "certutil", "certutil.exe",
            "bitsadmin", "bitsadmin.exe",
            "msiexec", "msiexec.exe",
            "schtasks", "schtasks.exe",
            "wmic", "wmic.exe"
        };

        private static bool IsUncPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string t = path.Trim();
            if (t.Length < 2) return false;
            return (t[0] == '\\' || t[0] == '/') && (t[1] == '\\' || t[1] == '/');
        }

        public static string ExtractExeBasename(string exeOrPath)
        {
            if (string.IsNullOrWhiteSpace(exeOrPath)) return "";
            string norm = exeOrPath.Trim().Replace('/', '\\');
            int sep = norm.LastIndexOf('\\');
            string baseName = (sep >= 0) ? norm.Substring(sep + 1) : norm;
            int colon = baseName.LastIndexOf(':');
            if (colon >= 0) baseName = baseName.Substring(colon + 1);
            return baseName.Trim().TrimEnd('.');
        }

        private static void CheckLaunchPolicy(string exeOrPath)
        {
            if (IsUncPath(exeOrPath))
                throw new AgentException("launch_blocked", "UNC paths are blocked in launch", 0, 0);
            string baseName = ExtractExeBasename(exeOrPath);
            if (!string.IsNullOrEmpty(baseName) && BlockedLaunchLolBins.Contains(baseName))
                throw new AgentException("launch_blocked", "Executable blocked by launch policy: " + baseName, 0, 0);
        }

        private static string ResolveExecutablePath(string exe)
        {
            if (string.IsNullOrWhiteSpace(exe))
                throw new AgentException("invalid_argument", "Missing exe", 0, 0);
            string trimmed = exe.Trim();
            if (trimmed.Length > 1024 || ContainsControlChars(trimmed) || trimmed.IndexOf('"') >= 0)
                throw new AgentException("invalid_argument", "Invalid exe", 0, 0);
            CheckLaunchPolicy(trimmed);
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (c == '<' || c == '>' || c == '|' || c == '*' || c == '?')
                    throw new AgentException("invalid_argument", "Invalid characters in exe", 0, 0);
            }

            bool hasPath = (trimmed.IndexOf('\\') >= 0 || trimmed.IndexOf('/') >= 0 || trimmed.IndexOf(':') >= 0);
            if (hasPath)
            {
                string full;
                try { full = Path.GetFullPath(trimmed); }
                catch (Exception) { throw new AgentException("invalid_argument", "Invalid exe path", 0, 0); }
                CheckLaunchPolicy(full);
                if (File.Exists(full)) return full;
                if (!Path.HasExtension(full) && File.Exists(full + ".exe"))
                {
                    CheckLaunchPolicy(full + ".exe");
                    return full + ".exe";
                }
                throw new AgentException("launch_failed", "Executable not found: " + trimmed, 0, 0);
            }

            for (int i = 0; i < trimmed.Length; i++)
                if (char.IsWhiteSpace(trimmed[i]))
                    throw new AgentException("invalid_argument", "Bare exe name must not contain whitespace", 0, 0);

            string[] cands = Path.HasExtension(trimmed)
                ? new string[] { trimmed }
                : new string[] { trimmed + ".exe", trimmed };

            var searchDirs = new List<string>();
            try { string sys = Environment.SystemDirectory; if (!string.IsNullOrEmpty(sys)) searchDirs.Add(sys); } catch (Exception) { }
            try { string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows); if (!string.IsNullOrEmpty(win)) searchDirs.Add(win); } catch (Exception) { }
            string pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathEnv))
            {
                string[] parts = pathEnv.Split(';');
                for (int i = 0; i < parts.Length; i++)
                {
                    string d = parts[i].Trim().Trim('"');
                    if (d.Length > 0 && !IsUncPath(d)) searchDirs.Add(d);
                }
            }

            for (int ci = 0; ci < cands.Length; ci++)
            {
                string cn = cands[ci];
                for (int di = 0; di < searchDirs.Count; di++)
                {
                    try
                    {
                        string p = Path.Combine(searchDirs[di], cn);
                        if (File.Exists(p))
                        {
                            string resolved = Path.GetFullPath(p);
                            CheckLaunchPolicy(resolved);
                            return resolved;
                        }
                    }
                    catch (AgentException) { throw; }
                    catch (Exception) { }
                }
                string regPath = TryLookupAppPathRegistry(cn);
                if (regPath != null)
                {
                    CheckLaunchPolicy(regPath);
                    return regPath;
                }
            }
            throw new AgentException("launch_failed", "Executable not found: " + trimmed, 0, 0);
        }

        public static void LaunchProcess(string exe, string[] argList, string rawArgs, string workingDir, out int pid, out string resolvedExe)
        {
            pid = 0;
            if (!string.IsNullOrWhiteSpace(workingDir) && IsUncPath(workingDir))
                throw new AgentException("launch_blocked", "UNC paths are blocked in working_dir", 0, 0);
            resolvedExe = ResolveExecutablePath(exe);
            CheckLaunchPolicy(resolvedExe);

            string workDirFull = null;
            if (!string.IsNullOrWhiteSpace(workingDir))
            {
                string wd = workingDir.Trim();
                if (wd.Length > 1024 || ContainsControlChars(wd) || wd.IndexOf('"') >= 0)
                    throw new AgentException("invalid_argument", "Invalid working_dir", 0, 0);
                if (IsUncPath(wd))
                    throw new AgentException("launch_blocked", "UNC paths are blocked in working_dir", 0, 0);
                try { workDirFull = Path.GetFullPath(wd); }
                catch (Exception) { throw new AgentException("invalid_argument", "Invalid working_dir", 0, 0); }
                if (IsUncPath(workDirFull))
                    throw new AgentException("launch_blocked", "UNC paths are blocked in working_dir", 0, 0);
                if (!Directory.Exists(workDirFull))
                    throw new AgentException("invalid_argument", "Working directory not found", 0, 0);
            }

            StringBuilder cmdLine = new StringBuilder(QuoteWin32Arg(resolvedExe));
            if (argList != null)
            {
                for (int i = 0; i < argList.Length; i++)
                {
                    string a = argList[i];
                    if (ContainsControlChars(a))
                        throw new AgentException("invalid_argument", "Control characters not allowed in args", 0, 0);
                    cmdLine.Append(' ').Append(QuoteWin32Arg(a));
                    if (cmdLine.Length > 32766)
                        throw new AgentException("invalid_argument", "Command line too long", 0, 0);
                }
            }
            else if (!string.IsNullOrEmpty(rawArgs))
            {
                if (ContainsControlChars(rawArgs))
                    throw new AgentException("invalid_argument", "Control characters not allowed in args", 0, 0);
                cmdLine.Append(' ').Append(rawArgs);
                if (cmdLine.Length > 32766)
                    throw new AgentException("invalid_argument", "Command line too long", 0, 0);
            }

            CheckMutatingAllowed();
            STARTUPINFOW si = new STARTUPINFOW();
            si.cb = (uint)Marshal.SizeOf(typeof(STARTUPINFOW));
            si.dwFlags = 0x00000001u; // STARTF_USESHOWWINDOW
            si.wShowWindow = 1; // SW_SHOWNORMAL
            PROCESS_INFORMATION pi;
            if (!CreateProcessW(resolvedExe, cmdLine, IntPtr.Zero, IntPtr.Zero, false, 0x04000000u /* CREATE_DEFAULT_ERROR_MODE */, IntPtr.Zero, workDirFull, ref si, out pi))
            {
                int winErr = Marshal.GetLastWin32Error();
                if (winErr == 740 || winErr == 5 || winErr == 1260 || winErr == 4551)
                {
                    string bmsg = (winErr == 740) ? "Elevation required (win32=740)" : ("Launch blocked by OS policy/permissions (win32=" + winErr + ")");
                    throw new AgentException("launch_blocked", bmsg, winErr, 0);
                }
                throw new AgentException("launch_failed", "CreateProcessW failed (win32=" + winErr + ")", winErr, 0);
            }
            try { pid = unchecked((int)pi.dwProcessId); }
            finally
            {
                if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
            }
        }

        public static bool TryGetWindowRect(IntPtr hwnd, out Rectangle rect)
        {
            EnsureThreadDpiAware();
            rect = Rectangle.Empty;
            if (hwnd == IntPtr.Zero) return false;
            RECT r = new RECT();
            bool got = false;
            try { got = (DwmGetWindowAttribute(hwnd, 9, out r, Marshal.SizeOf(typeof(RECT))) == 0 && r.Right > r.Left && r.Bottom > r.Top); } catch (Exception) { }
            if (!got) got = (GetWindowRect(hwnd, out r) && r.Right > r.Left && r.Bottom > r.Top);
            if (got) { rect = new Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top); return true; }
            return false;
        }
    }

    internal static partial class Program
    {
        private static void AttachSession(Dictionary<string, object> r, int sid, bool act)
        {
            r["session_id"] = sid;
            r["is_active_console"] = act;
        }

        private static void AttachCurSession(Dictionary<string, object> r)
        {
            int sid; bool act;
            GetSessionState(out sid, out act);
            AttachSession(r, sid, act);
        }

        private static Dictionary<string, object> MakeFocusedDict(WindowInfo w, bool ws)
        {
            var d = Win32.MakeHitDict(w.Hwnd, w.Pid, w.Proc);
            d["title"] = w.Title;
            if (ws) { d["maximized"] = Win32.IsZoomed(w.Hwnd); d["minimized"] = Win32.IsIconic(w.Hwnd); }
            return d;
        }

        private static bool IsLocked()
        {
            IntPtr hDesk = IntPtr.Zero;
            try
            {
                hDesk = Win32.OpenInputDesktop(0, false, 0x0001u);
                if (hDesk == IntPtr.Zero) return true;

                byte[] buf = new byte[256];
                uint needed;
                if (!Win32.GetUserObjectInformation(hDesk, 2, buf, (uint)buf.Length, out needed))
                    return true;
                if (needed < 2) return true;

                int byteLen = (int)Math.Min((uint)buf.Length, needed);
                string deskName = Encoding.Unicode.GetString(buf, 0, byteLen).TrimEnd('\0');
                if (!string.Equals(deskName, "Default", StringComparison.OrdinalIgnoreCase))
                    return true;

                return false;
            }
            catch (Exception) { return true; }
            finally
            {
                if (hDesk != IntPtr.Zero) Win32.CloseDesktop(hDesk);
            }
        }

        private static void GetSessionState(out int sidOut, out bool act)
        {
            uint sid = unchecked((uint)CurSid);
            try { uint resolved; if (Win32.ProcessIdToSessionId(unchecked((uint)CurPid), out resolved)) sid = resolved; } catch (Exception) { }
            uint activeConsole = 0xFFFFFFFFu;
            try { activeConsole = Win32.WTSGetActiveConsoleSessionId(); } catch (Exception) { }
            sidOut = unchecked((int)sid);
            act = (activeConsole != 0xFFFFFFFFu && activeConsole == sid);
        }

        private static bool TryGetPrimaryBounds(out Rectangle bounds)
        {
            DisplaySnapshot snap = Win32.GetDisplaySnapshot();
            MonitorEntry[] mons = snap.Monitors;
            for (int i = 0; i < mons.Length; i++)
                if (mons[i].Primary && mons[i].Bounds.Width > 0 && mons[i].Bounds.Height > 0) { bounds = mons[i].Bounds; return true; }
            for (int i = 0; i < mons.Length; i++)
                if (mons[i].Bounds.Width > 0 && mons[i].Bounds.Height > 0) { bounds = mons[i].Bounds; return true; }
            if (snap.VirtualBounds.Width > 0 && snap.VirtualBounds.Height > 0) { bounds = snap.VirtualBounds; return true; }
            bounds = Rectangle.Empty;
            return false;
        }

        private static int CompareMon(MonitorEntry a, MonitorEntry b)
        {
            int c;
            if ((c = a.Bounds.X.CompareTo(b.Bounds.X)) != 0) return c;
            if ((c = a.Bounds.Y.CompareTo(b.Bounds.Y)) != 0) return c;
            if ((c = a.Bounds.Width.CompareTo(b.Bounds.Width)) != 0) return c;
            if ((c = a.Bounds.Height.CompareTo(b.Bounds.Height)) != 0) return c;
            if ((c = (a.Primary ? -1 : 0).CompareTo(b.Primary ? -1 : 0)) != 0) return c;
            if ((c = a.DpiX.CompareTo(b.DpiX)) != 0) return c;
            return a.DpiY.CompareTo(b.DpiY);
        }

        internal static string ComputeDisplayHash(Rectangle vs, MonitorEntry[] mons)
        {
            MonitorEntry[] sorted = new MonitorEntry[mons.Length];
            Array.Copy(mons, sorted, mons.Length);
            Array.Sort(sorted, CompareMon);
            StringBuilder sb = new StringBuilder();
            sb.AppendFormat(CultureInfo.InvariantCulture, "vs:{0},{1},{2},{3}|", vs.X, vs.Y, vs.Width, vs.Height);
            for (int i = 0; i < sorted.Length; i++)
            {
                if (i > 0) sb.Append(';');
                MonitorEntry m = sorted[i];
                sb.AppendFormat(CultureInfo.InvariantCulture, "m:{0},{1},{2},{3},{4},{5},{6}", m.Bounds.X, m.Bounds.Y, m.Bounds.Width, m.Bounds.Height, m.Primary ? 1 : 0, (int)m.DpiX, (int)m.DpiY);
            }
            using (SHA256 sha = SHA256.Create())
                return ToHex(sha.ComputeHash(Utf8.GetBytes(sb.ToString())), 6);
        }

        private static string ComputeLayoutHash()
        {
            return Win32.GetDisplaySnapshot().LayoutHash;
        }

        private static List<Dictionary<string, object>> GetMonitors()
        {
            MonitorEntry[] mons = Win32.GetDisplaySnapshot().Monitors;
            var list = new List<Dictionary<string, object>>(mons.Length);
            for (int i = 0; i < mons.Length; i++)
            {
                MonitorEntry m = mons[i];
                Rectangle b = m.Bounds;
                list.Add(new Dictionary<string, object>
                {
                    {"index", i}, {"primary", m.Primary},
                    {"x", b.X}, {"y", b.Y}, {"width", b.Width}, {"height", b.Height},
                    {"dpi_x", (int)m.DpiX}, {"dpi_y", (int)m.DpiY}, {"device", m.Dev}
                });
            }
            return list;
        }

        private static Dictionary<string, object> GetScreenInfo()
        {
            Rectangle b;
            TryGetPrimaryBounds(out b);
            IntPtr hwnd = Win32.GetForegroundWindow();
            uint pid = Win32.GetWindowPid(hwnd);
            var info = new Dictionary<string, object>
            {
                {"width", b.Width}, {"height", b.Height},
                {"active_window", Win32.GetWindowTitle(hwnd)},
                {"active_process", Win32.GetProcessNameFast(pid, null)},
                {"active_pid", pid},
                {"active_hwnd", hwnd.ToInt64()},
                {"active_maximized", hwnd != IntPtr.Zero && Win32.IsZoomed(hwnd)},
                {"active_window_on_current_desktop", StaWorker.IsWindowOnCurrentDesktop(hwnd)}
            };
            if (hwnd != IntPtr.Zero)
            {
                IntPtr popup = Win32.GetWindow(hwnd, Win32.GW_ENABLEDPOPUP);
                if (popup != IntPtr.Zero && popup != hwnd && Win32.IsWindowVisible(popup))
                    info["modal_popup"] = new Dictionary<string, object> { { "title", Win32.GetWindowTitle(popup) }, { "hwnd", popup.ToInt64() } };
            }
            Win32.GUITHREADINFO gti = new Win32.GUITHREADINFO();
            gti.cbSize = (uint)Marshal.SizeOf(typeof(Win32.GUITHREADINFO));
            if (Win32.GetGUIThreadInfo(0u, ref gti))
            {
                info["in_menu_mode"] = (gti.flags & 0x0004u) != 0u;
                info["in_popup_menu"] = (gti.flags & 0x0010u) != 0u;
                if (gti.hwndMenuOwner != IntPtr.Zero && Win32.IsWindow(gti.hwndMenuOwner))
                    info["menu_owner_hwnd"] = gti.hwndMenuOwner.ToInt64();
                if (gti.hwndFocus != IntPtr.Zero && Win32.IsWindow(gti.hwndFocus))
                    info["focused_control_hwnd"] = gti.hwndFocus.ToInt64();
                if (gti.hwndCaret != IntPtr.Zero && Win32.IsWindow(gti.hwndCaret) && Win32.IsWindowVisible(gti.hwndCaret))
                {
                    int cw = gti.rcCaret.Right - gti.rcCaret.Left;
                    int ch = gti.rcCaret.Bottom - gti.rcCaret.Top;
                    if (cw >= 0 && ch > 0)
                    {
                        Win32.POINT cPt; cPt.X = gti.rcCaret.Left; cPt.Y = gti.rcCaret.Top;
                        if (Win32.ClientToScreen(gti.hwndCaret, ref cPt))
                        {
                            info["caret_rect"] = new int[] { cPt.X, cPt.Y, Math.Max(1, cw), ch };
                            info["caret_blinking"] = (gti.flags & 0x0001u) != 0u;
                        }
                    }
                }
            }
            return info;
        }

        private static Regex CompileTitleRegex(string pattern)
        {
            if (string.IsNullOrEmpty(pattern)) return null;
            if (pattern.Length > 512)
                throw new AgentException("invalid_argument", "title_regex too long", 0, 0);
            try { return new Regex(pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)); }
            catch (ArgumentException ex)
            {
                throw new AgentException("invalid_argument", "Invalid regex: " + ex.Message, 0, 0);
            }
        }

        private static WindowSelector ParseWindowSelector(Dictionary<string, object> req, string qk, bool allowD)
        {
            var sel = new WindowSelector();
            Dictionary<string, object> sub = null;
            object rawQ;
            if (!string.IsNullOrEmpty(qk) && req != null && req.TryGetValue(qk, out rawQ) && rawQ != null)
            {
                if (allowD && rawQ is Dictionary<string, object>)
                    sub = (Dictionary<string, object>)rawQ;
                else
                    sel.Query = rawQ.ToString().Trim();
            }
            if (sub != null)
            {
                sel.Query = GetStr(sub, "query", "").Trim();
                sel.Process = GetStr(sub, "process", "").Trim();
                sel.Excl = GetStr(sub, "exclude_title", "").Trim();
                sel.ExclProc = GetStr(sub, "exclude_process", "").Trim();
                sel.Hwnd = ParseOptionalNonNegLong(sub, "hwnd");
                string subRx = GetStr(sub, "title_regex", "").Trim();
                if (!string.IsNullOrEmpty(subRx)) sel.Rx = CompileTitleRegex(subRx);
            }
            string topProc = GetStr(req, "process", "").Trim();
            if (!string.IsNullOrEmpty(topProc)) sel.Process = topProc;
            string topExcl = GetStr(req, "exclude_title", "").Trim();
            if (!string.IsNullOrEmpty(topExcl)) sel.Excl = topExcl;
            string topExclProc = GetStr(req, "exclude_process", "").Trim();
            if (!string.IsNullOrEmpty(topExclProc)) sel.ExclProc = topExclProc;
            long topHwnd = ParseOptionalNonNegLong(req, "hwnd");
            if (topHwnd > 0L) sel.Hwnd = topHwnd;
            string topRx = GetStr(req, "title_regex", "").Trim();
            if (!string.IsNullOrEmpty(topRx)) sel.Rx = CompileTitleRegex(topRx);
            return sel;
        }

        internal static string NormalizeProcessName(string name)
        {
            string s = (name ?? "").Trim();
            if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && s.Length > 4)
                s = s.Substring(0, s.Length - 4);
            return s;
        }

        private static bool VerifyTargetExpectations(IntPtr rh, IntPtr rw, uint pid, string hp, Dictionary<string, object> req, Dictionary<string, object> resp)
        {
            string expectProc = GetStr(req, "expect_process", "").Trim();
            int expectPid = ParseOptionalNonNegInt(req, "expect_pid");
            long expectHwnd = ParseOptionalNonNegLong(req, "expect_hwnd");
            if (!string.IsNullOrEmpty(expectProc) &&
                !string.Equals(NormalizeProcessName(hp), NormalizeProcessName(expectProc), StringComparison.OrdinalIgnoreCase))
            {
                resp["expected_process"] = expectProc;
                Fail(resp, "wrong_target", "Target mismatch");
                return false;
            }
            if (expectPid > 0 && (int)pid != expectPid)
            {
                resp["expected_pid"] = expectPid;
                Fail(resp, "wrong_target", "Target mismatch");
                return false;
            }
            if (expectHwnd > 0L && rh.ToInt64() != expectHwnd && rw.ToInt64() != expectHwnd)
            {
                resp["expected_hwnd"] = expectHwnd;
                Fail(resp, "wrong_target", "Target mismatch");
                return false;
            }
            return true;
        }

        private static bool IsLikelyWebDomainQuery(string q)
        {
            if (string.IsNullOrEmpty(q)) return false;
            if (q.IndexOf("://", StringComparison.Ordinal) > 0) return true;
            if (q.IndexOf(' ') >= 0) return false;
            int dot = q.LastIndexOf('.');
            if (dot <= 0 || dot >= q.Length - 2) return false;
            int end = q.IndexOf('/', dot + 1);
            string tld = (end > dot ? q.Substring(dot + 1, end - dot - 1) : q.Substring(dot + 1)).ToLowerInvariant();
            if (tld.Length < 2 || tld.Length > 6) return false;
            return "|com|io|org|net|gg|ai|dev|app|ru|co|me|tv|uk|de|fr|jp|edu|gov|xyz|site|online|info|pro|cloud|shop|live|game|games|".IndexOf("|" + tld + "|", StringComparison.Ordinal) >= 0;
        }

        private static WindowInfo SelectBestWindowCandidate(List<WindowInfo> wins, WindowSelector sel)
        {
            WindowInfo best = wins[0];
            int bestScore = int.MaxValue;
            string q = (sel != null && !string.IsNullOrEmpty(sel.Query)) ? sel.Query : "";
            string qNorm = NormalizeProcessName(q);
            bool hasProc = (sel != null && !string.IsNullOrEmpty(sel.Process));
            bool domainLike = (!hasProc && IsLikelyWebDomainQuery(q));
            for (int i = 0; i < wins.Count; i++)
            {
                WindowInfo c = wins[i];
                int score = (!c.Clk && StaWorker.IsWindowOnCurrentDesktop(c.Hwnd)) ? 0 : 100;
                if (q.Length > 0)
                {
                    string pNorm = NormalizeProcessName(c.Proc);
                    if (string.Equals(pNorm, qNorm, StringComparison.OrdinalIgnoreCase)) score += 0;
                    else if (string.Equals(c.Title, q, StringComparison.OrdinalIgnoreCase)) score += 1;
                    else if (c.Title.StartsWith(q, StringComparison.OrdinalIgnoreCase)) score += 3;
                    else score += 6;
                    if (domainLike)
                    {
                        string pl = pNorm.ToLowerInvariant();
                        if ("|chrome|msedge|firefox|brave|opera|vivaldi|arc|".IndexOf("|" + pl + "|", StringComparison.Ordinal) < 0)
                            score += 2;
                    }
                }
                if (score < bestScore) { bestScore = score; best = c; if (bestScore == 0) break; }
            }
            return best;
        }

        private static bool CheckWindowBoundsForPoint(int x, int y, IntPtr fallbackHwnd, Dictionary<string, object> req, Dictionary<string, object> resp)
        {
            long expH = ParseOptionalNonNegLong(req, "expect_hwnd");
            IntPtr boundHwnd = (expH > 0L) ? new IntPtr(expH) : fallbackHwnd;
            Rectangle wr;
            if (boundHwnd != IntPtr.Zero && Win32.TryGetWindowRect(boundHwnd, out wr) && !wr.Contains(x, y))
            {
                resp["window_rect"] = new int[] { wr.X, wr.Y, wr.Width, wr.Height };
                resp["out_of_bounds"] = true;
                Fail(resp, "wrong_target", "Point outside target window bounds");
                return false;
            }
            return true;
        }

        private static bool IsStrictBoundsEnabled(Dictionary<string, object> req)
        {
            if (req != null && req.ContainsKey("strict_window_bounds"))
                return GetBool(req, "strict_window_bounds");
            return !string.IsNullOrEmpty(GetStr(req, "expect_process", "").Trim()) ||
                   ParseOptionalNonNegInt(req, "expect_pid") > 0 ||
                   ParseOptionalNonNegLong(req, "expect_hwnd") > 0L;
        }

        private static bool PerformPointHitCheck(int x, int y, Dictionary<string, object> req, Dictionary<string, object> resp)
        {
            Win32.ValidatePointOnMonitor(x, y);
            IntPtr rootHwnd, rawHwnd;
            uint hitPid;
            string hitProc;
            resp["hit"] = Win32.GetHitInfoAtPoint(x, y, out rootHwnd, out rawHwnd, out hitPid, out hitProc);
            if (!VerifyTargetExpectations(rootHwnd, rawHwnd, hitPid, hitProc, req, resp)) return false;
            if (IsStrictBoundsEnabled(req) && !CheckWindowBoundsForPoint(x, y, rootHwnd, req, resp)) return false;
            return true;
        }

        private static bool CheckExpectProcessOnHwnd(IntPtr hwnd, Dictionary<string, object> req, Dictionary<string, object> resp)
        {
            string expectProc = GetStr(req, "expect_process", "").Trim();
            int expectPid = ParseOptionalNonNegInt(req, "expect_pid");
            long expectHwnd = ParseOptionalNonNegLong(req, "expect_hwnd");
            if (string.IsNullOrEmpty(expectProc) && expectPid == 0 && expectHwnd == 0L) return true;
            IntPtr root = Win32.GetRootHwnd(hwnd);
            uint hitPid = Win32.GetWindowPid(root);
            string hitProc = Win32.GetProcessNameFast(hitPid, null);
            resp["hit"] = Win32.MakeHitDict(root, hitPid, hitProc);
            return VerifyTargetExpectations(root, hwnd, hitPid, hitProc, req, resp);
        }

        private static List<string> OpenWins()
        {
            List<WindowInfo> w = Win32.EnumerateTopLevelWindows(null, 5, true);
            var t = new List<string>(w.Count);
            for (int i = 0; i < w.Count; i++) t.Add(w[i].Title);
            return t;
        }
    }
}
