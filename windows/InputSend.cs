using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace WinSshGui
{
    internal sealed class ClipboardSnapshot
    {
        public bool WasEmpty;
        public bool WasPrivate;
        public string Text;
        public string Rtf;
        public string Html;
        public Bitmap ClonedImage;
        public StringCollection FileDrop;
    }

    internal static class StaWorker
    {
        private sealed class WorkItem
        {
            public int Op;
            public IntPtr Hwnd;
            public string Text;
            public ClipboardSnapshot Snap;
            public uint Seq;
            public object Result;
            public Exception Error;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        }

        private const int OP_VDM_CHECK = 1;
        private const int OP_CLIP_GET = 2;
        private const int OP_CLIP_SET = 3;
        private const int OP_CLIP_SAVE_SET = 4;
        private const int OP_CLIP_RESTORE = 5;
        private const int OP_HOOK_ACQUIRE = 6;
        private const int OP_HOOK_RELEASE = 7;

        private static readonly object _initLock = new object();
        private static readonly object _queueLock = new object();
        private static readonly object _weLock = new object();
        private static readonly Queue<WorkItem> _queue = new Queue<WorkItem>();
        private static readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private static readonly Win32.WinEventDelegate _weCb = OnWinEvent;
        private static Thread _thread;
        private static volatile bool _stopped = false;
        private static object _vdmObj;
        private static IVirtualDesktopManager _vdm;
        private static bool _noVdm = false;
        private static IntPtr _hookFg = IntPtr.Zero;
        private static IntPtr _hookName = IntPtr.Zero;
        private static int _hkRef = 0;
        private static long _weSeq = 0;

        private static void OnWinEvent(IntPtr h, uint ev, IntPtr w, int obj, int ch, uint tid, uint t)
        {
            if (ev == Win32.EVENT_OBJECT_NAMECHANGE && (obj != 0 || ch != 0 || w == IntPtr.Zero))
                return;
            lock (_weLock)
            {
                _weSeq++;
                Monitor.PulseAll(_weLock);
            }
        }

        private static void UnhookWinEventsOnSta()
        {
            if (_hookFg != IntPtr.Zero) { Win32.UnhookWinEvent(_hookFg); _hookFg = IntPtr.Zero; }
            if (_hookName != IntPtr.Zero) { Win32.UnhookWinEvent(_hookName); _hookName = IntPtr.Zero; }
        }

        public static void Stop()
        {
            _stopped = true;
            try { _wake.Set(); } catch (Exception) { }
        }

        private static void PumpMessages()
        {
            Win32.MSG msg;
            while (Win32.PeekMessage(out msg, IntPtr.Zero, 0, 0, 1))
            {
                Win32.TranslateMessage(ref msg);
                Win32.DispatchMessage(ref msg);
            }
        }

        private static bool CheckVdmOnSta(IntPtr hwnd)
        {
            if (_vdm == null && !_noVdm)
            {
                try
                {
                    Type t = Type.GetTypeFromCLSID(Win32.ClsidVdm);
                    if (t == null) { _noVdm = true; return true; }
                    _vdmObj = Activator.CreateInstance(t);
                    _vdm = _vdmObj as IVirtualDesktopManager;
                    if (_vdm == null) { Program.ReleaseComSafe(_vdmObj); _vdmObj = null; _noVdm = true; return true; }
                }
                catch (Exception) { Program.ReleaseComSafe(_vdmObj); _vdmObj = null; _vdm = null; _noVdm = true; return true; }
            }
            if (_vdm == null) return true;
            try
            {
                bool onCurrent;
                return _vdm.IsWindowOnCurrentVirtualDesktop(hwnd, out onCurrent) == 0 ? onCurrent : true;
            }
            catch (Exception) { Program.ReleaseComSafe(_vdmObj); _vdmObj = null; _vdm = null; return true; }
        }

        private static string TryGetClipText(TextDataFormat fmt)
        {
            try { return Clipboard.ContainsText(fmt) ? Clipboard.GetText(fmt) : null; }
            catch (Exception) { return null; }
        }

        private static ClipboardSnapshot CaptureClipboardOnSta(string textToSet, out uint seqAfter)
        {
            ClipboardSnapshot s = new ClipboardSnapshot();
            s.WasPrivate = Win32.IsClipboardMarkedPrivate();
            try
            {
                IDataObject curObj = Clipboard.GetDataObject();
                string[] fmts = curObj != null ? curObj.GetFormats() : null;
                s.WasEmpty = (fmts == null || fmts.Length == 0);
            }
            catch (Exception) { s.WasEmpty = false; }

            s.Text = TryGetClipText(TextDataFormat.UnicodeText);
            s.Rtf = TryGetClipText(TextDataFormat.Rtf);
            s.Html = TryGetClipText(TextDataFormat.Html);
            try { if (Clipboard.ContainsImage()) { using (Image img = Clipboard.GetImage()) { if (img != null) s.ClonedImage = new Bitmap(img); } } } catch (Exception) { }
            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    StringCollection src = Clipboard.GetFileDropList();
                    if (src != null && src.Count > 0)
                    {
                        s.FileDrop = new StringCollection();
                        foreach (string f in src) s.FileDrop.Add(f);
                    }
                }
            }
            catch (Exception) { }

            try
            {
                if (string.IsNullOrEmpty(textToSet)) Clipboard.Clear();
                else Win32.SetClipboardTextNoHistory(textToSet, true);
                seqAfter = Win32.GetClipboardSequenceNumber();
            }
            catch (Exception)
            {
                if (s.ClonedImage != null) { try { s.ClonedImage.Dispose(); } catch (Exception) { } s.ClonedImage = null; }
                throw;
            }
            return s;
        }

        private static void DisposeSnapshotImage(ClipboardSnapshot snap)
        {
            if (snap != null && snap.ClonedImage != null)
            {
                try { snap.ClonedImage.Dispose(); } catch (Exception) { }
                snap.ClonedImage = null;
            }
        }

        private static void RestoreClipboardOnSta(ClipboardSnapshot snap, uint expectedSeq)
        {
            if (snap == null) return;
            try
            {
                if (Win32.GetClipboardSequenceNumber() != expectedSeq) return;
                bool hasAny = snap.Text != null || snap.Rtf != null || snap.Html != null || snap.ClonedImage != null || (snap.FileDrop != null && snap.FileDrop.Count > 0);
                if (hasAny)
                {
                    DataObject dobj = new DataObject();
                    if (snap.Text != null) dobj.SetText(snap.Text, TextDataFormat.UnicodeText);
                    if (snap.Rtf != null) dobj.SetText(snap.Rtf, TextDataFormat.Rtf);
                    if (snap.Html != null) dobj.SetText(snap.Html, TextDataFormat.Html);
                    if (snap.ClonedImage != null) dobj.SetImage(snap.ClonedImage);
                    if (snap.FileDrop != null && snap.FileDrop.Count > 0) dobj.SetFileDropList(snap.FileDrop);
                    if (snap.WasPrivate)
                    {
                        foreach (string k in new string[] { "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
                            dobj.SetData(k, new MemoryStream(new byte[4]));
                    }
                    for (int tries = 0; tries < 3; tries++)
                    {
                        try { Clipboard.SetDataObject(dobj, true); break; }
                        catch (ExternalException) { if (tries < 2) Thread.Sleep(20); }
                    }
                }
                else if (snap.WasEmpty)
                {
                    for (int tries = 0; tries < 3; tries++)
                    {
                        try { Clipboard.Clear(); break; }
                        catch (ExternalException) { if (tries < 2) Thread.Sleep(20); }
                    }
                }
            }
            finally
            {
                DisposeSnapshotImage(snap);
            }
        }

        private static void ExecuteItem(WorkItem item)
        {
            switch (item.Op)
            {
                case OP_VDM_CHECK: item.Result = CheckVdmOnSta(item.Hwnd); break;
                case OP_CLIP_GET:
                    if (Win32.IsClipboardMarkedPrivate()) throw new AgentException("clipboard_private", "Clipboard private", 0, 0);
                    item.Result = Clipboard.ContainsText() ? Clipboard.GetText(TextDataFormat.UnicodeText) : "";
                    break;
                case OP_CLIP_SET:
                    string toSet = item.Text ?? "";
                    if (toSet.Length == 0) Clipboard.Clear();
                    else Win32.SetClipboardTextNoHistory(toSet, false);
                    item.Result = string.Equals(Clipboard.ContainsText() ? Clipboard.GetText(TextDataFormat.UnicodeText) : "", toSet, StringComparison.Ordinal);
                    break;
                case OP_CLIP_SAVE_SET:
                    uint seq;
                    item.Result = CaptureClipboardOnSta(item.Text, out seq);
                    item.Seq = seq;
                    break;
                case OP_CLIP_RESTORE: RestoreClipboardOnSta(item.Snap, item.Seq); break;
                case OP_HOOK_ACQUIRE:
                    if (_hookFg == IntPtr.Zero) _hookFg = Win32.SetWinEventHook(Win32.EVENT_SYSTEM_FOREGROUND, Win32.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _weCb, 0u, 0u, Win32.WINEVENT_OUTOFCONTEXT);
                    if (_hookName == IntPtr.Zero) _hookName = Win32.SetWinEventHook(Win32.EVENT_OBJECT_NAMECHANGE, Win32.EVENT_OBJECT_NAMECHANGE, IntPtr.Zero, _weCb, 0u, 0u, Win32.WINEVENT_OUTOFCONTEXT);
                    break;
                case OP_HOOK_RELEASE:
                    bool shouldUnhook;
                    lock (_queueLock) { shouldUnhook = (_hkRef <= 0); }
                    if (shouldUnhook) UnhookWinEventsOnSta();
                    break;
            }
        }

        private static void RunLoop()
        {
            IntPtr[] handles = new IntPtr[] { _wake.SafeWaitHandle.DangerousGetHandle() };
            while (!_stopped)
            {
                PumpMessages();
                while (true)
                {
                    WorkItem item = null;
                    lock (_queueLock) { if (_queue.Count > 0) item = _queue.Dequeue(); }
                    if (item == null) break;
                    try { ExecuteItem(item); }
                    catch (Exception ex) { item.Error = ex; }
                    finally { item.Done.Set(); }
                    PumpMessages();
                }
                if (_stopped) break;
                Win32.MsgWaitForMultipleObjectsEx(1, handles, 0xFFFFFFFFu /* INFINITE */, 0x04FF, 0x0004);
            }
            // Drain any unexecuted items on shutdown so STA-owned resources (ClonedImage) never leak
            while (true)
            {
                WorkItem rem = null;
                lock (_queueLock) { if (_queue.Count > 0) rem = _queue.Dequeue(); }
                if (rem == null) break;
                if (rem.Op == OP_CLIP_RESTORE) DisposeSnapshotImage(rem.Snap);
                rem.Done.Set();
            }
            UnhookWinEventsOnSta();
            Program.ReleaseComSafe(_vdmObj); _vdmObj = null; _vdm = null;
        }

        private static void EnsureStarted()
        {
            if (_thread == null)
            {
                lock (_initLock)
                {
                    if (_thread == null)
                    {
                        Thread t = new Thread(RunLoop);
                        t.IsBackground = true;
                        t.SetApartmentState(ApartmentState.STA);
                        t.Start();
                        _thread = t;
                    }
                }
            }
        }

        private static WorkItem Submit(WorkItem item, int toMs)
        {
            EnsureStarted();
            lock (_queueLock) { _queue.Enqueue(item); }
            _wake.Set();
            if (!item.Done.Wait(toMs)) throw new TimeoutException("STA timeout");
            if (item.Error != null) throw item.Error;
            return item;
        }

        public static bool IsWindowOnCurrentDesktop(IntPtr h)
        {
            if (h == IntPtr.Zero || _noVdm) return true;
            try { WorkItem w = Submit(new WorkItem { Op = OP_VDM_CHECK, Hwnd = h }, 1500); return w.Result is bool ? (bool)w.Result : true; }
            catch (Exception) { return true; }
        }

        public static string GetClipboardText() { return (Submit(new WorkItem { Op = OP_CLIP_GET }, 3000).Result as string) ?? ""; }
        public static bool SetClipboardVerified(string s) { object r = Submit(new WorkItem { Op = OP_CLIP_SET, Text = s }, 3000).Result; return r is bool && (bool)r; }
        public static ClipboardSnapshot SaveAndSetClipboard(string s, out uint seq) { WorkItem w = Submit(new WorkItem { Op = OP_CLIP_SAVE_SET, Text = s }, 3000); seq = w.Seq; return (ClipboardSnapshot)w.Result; }

        // Transfers ownership of s.ClonedImage to StaWorker so timeout never causes use-after-dispose
        public static void RestoreClipboardIfUnchanged(ClipboardSnapshot s, uint seq)
        {
            if (s == null) return;
            if (_stopped) { DisposeSnapshotImage(s); return; }
            WorkItem item = new WorkItem { Op = OP_CLIP_RESTORE, Snap = s, Seq = seq };
            bool enqueued = false;
            try
            {
                EnsureStarted();
                lock (_queueLock)
                {
                    if (!_stopped) { _queue.Enqueue(item); enqueued = true; }
                }
                if (!enqueued) { DisposeSnapshotImage(s); return; }
                _wake.Set();
                item.Done.Wait(3000);
            }
            catch (Exception)
            {
                if (!enqueued) DisposeSnapshotImage(s);
            }
        }

        public static void AcquireWindowEventWaiter()
        {
            lock (_queueLock) { _hkRef++; }
            try { Submit(new WorkItem { Op = OP_HOOK_ACQUIRE }, 1000); } catch (Exception) { }
        }

        public static void ReleaseWindowEventWaiter()
        {
            bool needRelease = false;
            lock (_queueLock)
            {
                if (_hkRef > 0) _hkRef--;
                if (_hkRef == 0 && _thread != null && !_stopped)
                {
                    _queue.Enqueue(new WorkItem { Op = OP_HOOK_RELEASE });
                    needRelease = true;
                }
            }
            if (needRelease) { try { _wake.Set(); } catch (Exception) { } }
        }
        public static long GetWindowEventSeq() { lock (_weLock) { return _weSeq; } }

        public static bool WaitWindowEventChange(long seq, int toMs)
        {
            if (toMs <= 0) return false;
            lock (_weLock)
            {
                if (_weSeq != seq) return true;
                Monitor.Wait(_weLock, toMs);
                return _weSeq != seq;
            }
        }
    }

    internal static partial class Win32
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern uint RegisterClipboardFormat(string s);
        [DllImport("user32.dll")] public static extern bool IsClipboardFormatAvailable(uint f);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT pt);
        [DllImport("user32.dll")] public static extern uint SendInput(uint n, INPUT[] p, int cb);
        [DllImport("user32.dll")] public static extern uint MapVirtualKey(uint c, uint t);
        [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")] public static extern IntPtr GetKeyboardLayout(uint idThread);
        [DllImport("user32.dll")] public static extern int GetKeyboardLayoutList(int nBuff, [Out] IntPtr[] lpList);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr LoadKeyboardLayout(string pwszKLID, uint flags);

        [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public InputUnion u; }
        [StructLayout(LayoutKind.Explicit)] public struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; [FieldOffset(0)] public HARDWAREINPUT hi; }
        [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)] public struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)] public struct HARDWAREINPUT { public uint m; public ushort l, h; }

        public static readonly IntPtr ExtraInfoTag = new IntPtr(0x57534732);
        public const int USER_INTERRUPT_PX = 40;
        [ThreadStatic] internal static bool HasExpCur;
        [ThreadStatic] internal static int ExpCurX, ExpCurY;

        private static readonly ushort[] ExtendedVks = new ushort[]
        {
            0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2C, 0x2D, 0x2E,
            0x5B, 0x5C, 0x5D, 0x6F, 0x90, 0xA3, 0xA5
        };

        public static void RecordExpectedCursor(int x, int y) { HasExpCur = true; ExpCurX = x; ExpCurY = y; }

        public static void CheckHardwareKillSwitch()
        {
            if (Program.IsUiPaused)
            {
                throw new AgentException("user_interrupted", Program.IsPausedByHwKill ? "Paused (Ctrl+Alt+Pause/Backspace)" : "Paused from SkyDesk tray", 0, 0);
            }
            if ((GetAsyncKeyState(0x11) & 0x8000) != 0 &&
                (GetAsyncKeyState(0x12) & 0x8000) != 0 &&
                ((GetAsyncKeyState(0x13) & 0x8000) != 0 || (GetAsyncKeyState(0x08) & 0x8000) != 0))
            {
                Program.OnHardwareKillSwitchTriggered();
                throw new AgentException("user_interrupted", "Hardware kill-switch (Ctrl+Alt+Pause/Backspace)", 0, 0);
            }
        }

        public static void CheckMutatingAllowed()
        {
            CheckHardwareKillSwitch();
            if (Program.IsUiReadOnly)
            {
                throw new AgentException("read_only_mode", "Read-only mode active in SkyDesk tray", 0, 0);
            }
        }

        public static void CheckCursorNotInterrupted(int expX, int expY)
        {
            CheckHardwareKillSwitch();
            EnsureThreadDpiAware();
            POINT cur;
            if (!GetCursorPos(out cur)) return;
            long dx = (long)cur.X - expX;
            long dy = (long)cur.Y - expY;
            long distSq = dx * dx + dy * dy;
            if (distSq > (long)USER_INTERRUPT_PX * USER_INTERRUPT_PX)
            {
                int dist = (int)Math.Round(Math.Sqrt(distSq));
                throw new AgentException("user_interrupted", "Cursor moved " + dist + "px", dist, USER_INTERRUPT_PX);
            }
        }

        public static void SleepInterruptible(int ms)
        {
            if (ms <= 0) return;
            int rem = ms;
            while (rem > 0)
            {
                int slice = rem > 40 ? 40 : rem;
                Thread.Sleep(slice);
                rem -= slice;
                if (HasExpCur) CheckCursorNotInterrupted(ExpCurX, ExpCurY);
                else CheckHardwareKillSwitch();
            }
        }

        public static bool IsChordHotkey(ushort[] vks)
        {
            if (vks == null || vks.Length < 2) return false;
            bool hasMod = false, hasAlpha = false;
            for (int i = 0; i < vks.Length; i++)
            {
                ushort vk = vks[i];
                if (vk == 0x11 || vk == 0xA2 || vk == 0xA3 || vk == 0x12 || vk == 0xA4 || vk == 0xA5 || vk == 0x5B || vk == 0x5C)
                    hasMod = true;
                else if ((vk >= 0x41 && vk <= 0x5A) || (vk >= 0xBA && vk <= 0xDF))
                    hasAlpha = true;
            }
            return hasMod && hasAlpha;
        }

        private static IntPtr FindOrLoadEnHkl()
        {
            int cnt = GetKeyboardLayoutList(0, null);
            if (cnt > 0 && cnt <= 64)
            {
                IntPtr[] list = new IntPtr[cnt];
                int n = GetKeyboardLayoutList(cnt, list);
                IntPtr enAny = IntPtr.Zero;
                for (int i = 0; i < n; i++)
                {
                    int lid = unchecked((int)(list[i].ToInt64() & 0xFFFFL));
                    if (lid == 0x0409) return list[i];
                    if (enAny == IntPtr.Zero && (lid & 0x03FF) == 0x0009) enAny = list[i];
                }
                if (enAny != IntPtr.Zero) return enAny;
            }
            return LoadKeyboardLayout("00000409", 0x00000080u /* KLF_NOTELLSHELL */);
        }

        public static IntPtr PushEnLayout(IntPtr hwnd, bool enable, out IntPtr layoutHwnd)
        {
            layoutHwnd = hwnd;
            if (!enable || hwnd == IntPtr.Zero || IsHungAppWindow(hwnd)) return IntPtr.Zero;
            GUITHREADINFO gti = new GUITHREADINFO();
            gti.cbSize = (uint)Marshal.SizeOf(typeof(GUITHREADINFO));
            if (GetGUIThreadInfo(0u, ref gti) && gti.hwndFocus != IntPtr.Zero && IsWindow(gti.hwndFocus) && !IsHungAppWindow(gti.hwndFocus))
                layoutHwnd = gti.hwndFocus;
            uint pid;
            uint tid = GetWindowThreadProcessId(layoutHwnd, out pid);
            if (tid == 0u) return IntPtr.Zero;
            IntPtr origHkl = GetKeyboardLayout(tid);
            if (origHkl == IntPtr.Zero || (origHkl.ToInt64() & 0x03FFL) == 0x0009L) return IntPtr.Zero;
            IntPtr enHkl = FindOrLoadEnHkl();
            if (enHkl == IntPtr.Zero || enHkl == origHkl) return IntPtr.Zero;
            IntPtr r;
            SendMessageTimeout(layoutHwnd, 0x0050u /* WM_INPUTLANGCHANGEREQUEST */, IntPtr.Zero, enHkl, 0x0002u, 150u, out r);
            if (GetKeyboardLayout(tid) != enHkl)
            {
                PostMessage(layoutHwnd, 0x0050u, IntPtr.Zero, enHkl);
                for (int i = 0; i < 4 && GetKeyboardLayout(tid) != enHkl; i++) Thread.Sleep(5);
            }
            return origHkl;
        }

        public static void PopEnLayout(IntPtr hwnd, IntPtr origHkl)
        {
            if (origHkl == IntPtr.Zero || hwnd == IntPtr.Zero || !IsWindow(hwnd) || IsHungAppWindow(hwnd)) return;
            try
            {
                IntPtr r;
                if (SendMessageTimeout(hwnd, 0x0050u, IntPtr.Zero, origHkl, 0x0002u, 150u, out r) == IntPtr.Zero)
                    PostMessage(hwnd, 0x0050u, IntPtr.Zero, origHkl);
            }
            catch (Exception) { }
        }

        public static bool IsClipboardMarkedPrivate()
        {
            uint cfExclude = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
            return cfExclude != 0u && IsClipboardFormatAvailable(cfExclude);
        }

        public static void SetClipboardTextNoHistory(string text, bool excludeMonitor)
        {
            DataObject dobj = new DataObject();
            dobj.SetText(text ?? "", TextDataFormat.UnicodeText);
            if (excludeMonitor) dobj.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
            dobj.SetData("CanIncludeInClipboardHistory", new MemoryStream(new byte[4]));
            dobj.SetData("CanUploadToCloudClipboard", new MemoryStream(new byte[4]));
            Clipboard.SetDataObject(dobj, true, 5, 25);
        }

        internal static void SendInputsChecked(INPUT[] inputs)
        {
            if (inputs == null || inputs.Length == 0) return;
            uint expected = (uint)inputs.Length;
            uint sent = SendInput(expected, inputs, Marshal.SizeOf(typeof(INPUT)));
            if (sent < expected)
                throw new AgentException("input_blocked", "SendInput blocked", (int)sent, (int)expected);
        }

        internal static void SendOneInput(INPUT inp)
        {
            SendInputsChecked(new INPUT[] { inp });
        }

        internal static INPUT MakeMouseInput(int dx, int dy, uint f, uint md)
        {
            INPUT i = new INPUT();
            i.type = 0; i.u.mi.dx = dx; i.u.mi.dy = dy; i.u.mi.dwFlags = f; i.u.mi.mouseData = md; i.u.mi.dwExtraInfo = ExtraInfoTag;
            return i;
        }

        internal static int Clamp(int v, int lo, int hi) { return v < lo ? lo : (v > hi ? hi : v); }

        internal static int NormAbs(int c, int origin, int size)
        {
            return Clamp((int)Math.Floor((((c - origin) + 0.5) * 65536.0) / size), 0, 65535);
        }

        internal static void SendMouseEvent(uint f, uint md)
        {
            SendOneInput(MakeMouseInput(0, 0, f, md));
        }

        internal static void SetCursorChecked(int x, int y)
        {
            if (!SetCursorPos(x, y))
                throw new AgentException("input_blocked", "SetCursorPos failed", 0, 1);
        }

        public static void MouseClick(int x, int y, bool rb, bool dbl, bool mb)
        {
            CheckMutatingAllowed();
            ValidatePointOnMonitor(x, y);
            CheckPointTargetAccess(x, y);
            uint down = mb ? 0x0020u : (rb ? 0x0008u : 0x0002u);
            uint up = down << 1;
            Rectangle vs = GetVirtualScreenBounds();
            bool atomic = vs.Width > 0 && vs.Height > 0;
            int nx = atomic ? NormAbs(x, vs.X, vs.Width) : 0;
            int ny = atomic ? NormAbs(y, vs.Y, vs.Height) : 0;
            if (!atomic) { SetCursorChecked(x, y); Thread.Sleep(25); CheckMutatingAllowed(); }
            uint mf = 0xC001u; // MOUSEEVENTF_MOVE | ABSOLUTE | VIRTUALDESK
            int times = dbl ? 2 : 1;
            for (int i = 0; i < times; i++)
            {
                if (i > 0) CheckMutatingAllowed();
                SendInputsChecked(atomic
                    ? new INPUT[] { MakeMouseInput(nx, ny, mf, 0), MakeMouseInput(0, 0, down, 0), MakeMouseInput(0, 0, up, 0) }
                    : new INPUT[] { MakeMouseInput(0, 0, down, 0), MakeMouseInput(0, 0, up, 0) });
                RecordExpectedCursor(x, y);
                if (i == 0 && dbl) SleepInterruptible(55);
            }
        }

        public static void MouseDrag(int x1, int y1, int x2, int y2, int steps, int ms, bool rb)
        {
            CheckMutatingAllowed();
            ValidatePointOnMonitor(x1, y1);
            ValidatePointOnMonitor(x2, y2);
            CheckPointTargetAccess(x1, y1);
            steps = Clamp(steps, 2, 100);
            ms = Clamp(ms, 5, 200);
            uint down = rb ? 0x0008u : 0x0002u;
            uint up = down << 1;

            SetCursorChecked(x1, y1);
            int expX = x1;
            int expY = y1;
            RecordExpectedCursor(expX, expY);
            Thread.Sleep(35);
            CheckCursorNotInterrupted(expX, expY);
            CheckMutatingAllowed();
            SendMouseEvent(down, 0);
            bool released = false;
            try
            {
                Thread.Sleep(25);
                for (int i = 1; i <= steps; i++)
                {
                    CheckCursorNotInterrupted(expX, expY);
                    CheckMutatingAllowed();
                    int nx = x1 + (int)Math.Round((x2 - x1) * (i / (double)steps));
                    int ny = y1 + (int)Math.Round((y2 - y1) * (i / (double)steps));
                    SetCursorChecked(nx, ny);
                    expX = nx;
                    expY = ny;
                    RecordExpectedCursor(expX, expY);
                    Thread.Sleep(ms);
                }
                CheckCursorNotInterrupted(expX, expY);
                SendMouseEvent(up, 0);
                released = true;
            }
            finally
            {
                if (!released) { try { SendMouseEvent(up, 0); } catch (Exception) { } }
            }
        }

        public static void MouseScroll(int x, int y, int delta, int deltaX)
        {
            CheckMutatingAllowed();
            ValidatePointOnMonitor(x, y);
            CheckPointTargetAccess(x, y);
            SetCursorChecked(x, y);
            RecordExpectedCursor(x, y);
            SleepInterruptible(25);
            CheckMutatingAllowed();
            if (delta != 0) SendMouseEvent(0x0800u, unchecked((uint)delta));
            if (deltaX != 0) SendMouseEvent(0x01000u, unchecked((uint)deltaX));
        }

        internal static INPUT MakeVkInput(ushort vk, bool keyUp)
        {
            uint ext = Array.IndexOf(ExtendedVks, vk) >= 0 ? 0x0001u : 0u;
            ushort scan = (ushort)(MapVirtualKey(vk, 0) & 0xFF);
            INPUT inp = new INPUT();
            inp.type = 1;
            inp.u.ki.wVk = vk;
            inp.u.ki.wScan = scan;
            inp.u.ki.dwFlags = ext | (keyUp ? 0x0002u : 0u);
            inp.u.ki.dwExtraInfo = ExtraInfoTag;
            return inp;
        }

        internal static INPUT MakeUnicodeInput(char c, bool keyUp)
        {
            INPUT inp = new INPUT();
            inp.type = 1;
            inp.u.ki.wScan = (ushort)c;
            inp.u.ki.dwFlags = 0x0004u | (keyUp ? 0x0002u : 0u);
            inp.u.ki.dwExtraInfo = ExtraInfoTag;
            return inp;
        }

        private static void FlushInputBatch(List<INPUT> b, IntPtr syncHwnd, bool sl)
        {
            if (b.Count == 0) return;
            SendInputsChecked(b.ToArray());
            b.Clear();
            if (sl)
            {
                Thread.Sleep(5);
                if (syncHwnd != IntPtr.Zero) { IntPtr r; SendMessageTimeout(syncHwnd, 0u, IntPtr.Zero, IntPtr.Zero, 2u, 100u, out r); }
            }
        }

        public static void SendUnicodeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            GUITHREADINFO gti = new GUITHREADINFO();
            gti.cbSize = (uint)Marshal.SizeOf(typeof(GUITHREADINFO));
            IntPtr fg = GetForegroundWindow();
            IntPtr foc = (GetGUIThreadInfo(0u, ref gti) && gti.hwndFocus != IntPtr.Zero) ? gti.hwndFocus : fg;
            string cls = "|" + GetWindowClassName(foc) + "|" + GetWindowClassName(fg) + "|";
            int maxChunk = 128;
            IntPtr syncHwnd = IntPtr.Zero;
            foreach (string k in "RichEditD2DPT,InputSite,CoreWindow,Xaml,WinUI,ApplicationFrame,|Notepad|".Split(','))
                if (cls.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) { maxChunk = 2; syncHwnd = foc; break; }
            List<INPUT> batch = new List<INPUT>(maxChunk);
            for (int i = 0; i < text.Length; i++)
            {
                CheckMutatingAllowed();
                char c = text[i];
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') continue;
                if (c == '\n' || c == '\r' || c == '\t')
                {
                    ushort vk = (c == '\t') ? (ushort)0x09 : (ushort)0x0D;
                    batch.Add(MakeVkInput(vk, false));
                    batch.Add(MakeVkInput(vk, true));
                }
                else
                {
                    bool surr = char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
                    if (surr && batch.Count + 4 > maxChunk) FlushInputBatch(batch, syncHwnd, true);
                    batch.Add(MakeUnicodeInput(c, false)); batch.Add(MakeUnicodeInput(c, true));
                    if (surr) { char low = text[++i]; batch.Add(MakeUnicodeInput(low, false)); batch.Add(MakeUnicodeInput(low, true)); }
                }
                if (batch.Count >= maxChunk) FlushInputBatch(batch, syncHwnd, i + 1 < text.Length);
            }
            FlushInputBatch(batch, syncHwnd, false);
        }

        public static void SendVkCombo(ushort[] vks)
        {
            if (vks == null || vks.Length == 0) return;
            int n = vks.Length;
            INPUT[] inp = new INPUT[n * 2];
            for (int i = 0; i < n; i++) inp[i] = MakeVkInput(vks[i], false);
            for (int i = 0; i < n; i++) inp[n + i] = MakeVkInput(vks[n - 1 - i], true);
            SendInputsChecked(inp);
        }
    }

    internal static partial class Program
    {
        private static readonly Dictionary<string, ushort> VkMap;

        private static List<string> ParseComboTokens(string combo)
        {
            if (string.IsNullOrWhiteSpace(combo)) throw new ArgumentException("Invalid key combo: " + combo);
            string s = combo.Trim();
            var tokens = new List<string>();
            if (s == "+") { tokens.Add("+"); return tokens; }
            if (s[0] == '+') throw new ArgumentException("Invalid key combo: " + combo);

            int i = 0; int len = s.Length;
            while (i < len)
            {
                while (i < len && char.IsWhiteSpace(s[i])) i++;
                if (i >= len) throw new ArgumentException("Invalid key combo: " + combo);
                if (s[i] == '+')
                {
                    tokens.Add("+"); i++;
                    while (i < len && char.IsWhiteSpace(s[i])) i++;
                    if (i >= len) break;
                    if (s[i] != '+') throw new ArgumentException("Invalid key combo: " + combo);
                    i++;
                    while (i < len && char.IsWhiteSpace(s[i])) i++;
                    if (i >= len) throw new ArgumentException("Invalid key combo: " + combo);
                    continue;
                }
                int nextPlus = s.IndexOf('+', i);
                if (nextPlus < 0)
                {
                    string tail = s.Substring(i).Trim();
                    if (tail.Length == 0) throw new ArgumentException("Invalid key combo: " + combo);
                    tokens.Add(tail); break;
                }
                string part = s.Substring(i, nextPlus - i).Trim();
                if (part.Length == 0) throw new ArgumentException("Invalid key combo: " + combo);
                tokens.Add(part);
                i = nextPlus + 1;
                while (i < len && char.IsWhiteSpace(s[i])) i++;
                if (i >= len) throw new ArgumentException("Invalid key combo: " + combo);
            }
            return tokens;
        }
    }
}
