using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinSshGui
{
    // Verified COM vtable slots against C:\Windows\System32\UIAutomationCore.dll type library
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("352ffba8-0973-437c-a61f-f64cafd81df9")]
    internal interface IUIAutomationCondition { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("14314595-b4bc-4055-95f2-58f2e42c9855")]
    internal interface IUIAutomationElementArray
    {
        [PreserveSig] int get_Length(out int n);
        [PreserveSig] int GetElement(int i, out IUIAutomationElement el);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("b32a92b5-bc25-4078-9c08-d7ee95c48e03")]
    internal interface IUIAutomationCacheRequest
    {
        [PreserveSig] int AddProperty(int id);
        void a(); void b(); void c();
        [PreserveSig] int put_TreeScope(int s);
        void d();
        [PreserveSig] int put_TreeFilter(IUIAutomationCondition f);
        void e();
        [PreserveSig] int put_AutomationElementMode(int m);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e")]
    internal interface IUIAutomationElement
    {
        void a(); void b(); void c(); void d(); void e(); void f();
        [PreserveSig] int BuildUpdatedCache(IUIAutomationCacheRequest cr, out IUIAutomationElement r);
        void g(); void h(); void i();
        [PreserveSig] int GetCachedPropertyValueEx(int id, int ign, [MarshalAs(UnmanagedType.Struct)] out object v);
        void j(); void k();
        [PreserveSig] int GetCurrentPattern(int pid, [MarshalAs(UnmanagedType.IUnknown)] out object pat);
        void m(); void n();
        [PreserveSig] int GetCachedChildren(out IUIAutomationElementArray r);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("fb377fbe-8ea6-46d5-9c73-6499642d3059")]
    internal interface IUIAutomationInvokePattern
    {
        [PreserveSig] int Invoke();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("94cf8058-9b8d-4ab9-8bfd-4cd0a33c8c70")]
    internal interface IUIAutomationTogglePattern
    {
        [PreserveSig] int Toggle();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("619be086-1f4e-4ee4-bafa-210128738730")]
    internal interface IUIAutomationExpandCollapsePattern
    {
        [PreserveSig] int Expand();
        [PreserveSig] int Collapse();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("a8efa66a-0fda-421a-9194-38021f3578ea")]
    internal interface IUIAutomationSelectionItemPattern
    {
        [PreserveSig] int Select();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("34723aff-0c9d-49d0-9896-7ab52df8cd8a")]
    internal interface IUIAutomation2
    {
        void a(); void b(); void c(); void d(); void e(); void f(); void g();
        [PreserveSig] int ElementFromHandleBuildCache(IntPtr h, IUIAutomationCacheRequest cr, out IUIAutomationElement el);
        void h(); void i(); void j(); void k(); void l(); void m(); void n();
        [PreserveSig] int get_ControlViewCondition(out IUIAutomationCondition c);
        void o();
        [PreserveSig] int CreateCacheRequest(out IUIAutomationCacheRequest cr);
        void p(); void q(); void r(); void s(); void t(); void u(); void v(); void w();
        void x(); void y(); void z(); void A(); void B(); void C(); void D(); void E();
        void F(); void G(); void H(); void I(); void J(); void K(); void L(); void M();
        void N(); void O(); void P(); void Q(); void R(); void S(); void T(); void U();
        [PreserveSig] int CheckNotSupported([MarshalAs(UnmanagedType.Struct)] object v, out int r);
        void V(); void W(); void X(); void Y(); void Z(); void _0(); void _1();
        [PreserveSig] int put_ConnectionTimeout(uint t);
        void _2();
        [PreserveSig] int put_TransactionTimeout(uint t);
    }

    internal static partial class Win32
    {
        public static readonly Guid ClsidCUIAutomation8 = new Guid("e22ad333-b25f-460c-83d0-0581107395c9");
    }

    internal static partial class Program
    {
        private const int UIA_MAX_CONCURRENT = 4;
        private const int UIA_MAX_HUNG_RECOVERIES = 8;
        private static readonly SemaphoreSlim _uiaGate = new SemaphoreSlim(UIA_MAX_CONCURRENT, UIA_MAX_CONCURRENT);
        private static int _uiaHungCount = 0;
        internal static int HungUiaWorkerCount { get { return Interlocked.CompareExchange(ref _uiaHungCount, 0, 0); } }
        private static readonly Dictionary<int, string> InteractiveControlTypeIds;
        private static readonly HashSet<int> LeafControlTypeIds;

        private sealed class UiaComNode
        {
            public IUIAutomationElement El;
            public int Depth;
            public int RawDepth;
            public bool InDoc;
            public bool Cached;
        }

        internal sealed class UiaExtras
        {
            public string PatQuery;
            public string PatRole;
            public string PatName;
            public bool AcquireInputLock;
            public bool PwdOnly;
            public Dictionary<string, object> PatMatched;
            public bool PatAttempted;
            public bool PatInvoked;
            public int PatHr;
            public string PatAbortCode;
            public string PatAbortMsg;
            public readonly List<int[]> PwdRects = new List<int[]>();
        }

        private sealed class UiaWalkJob
        {
            public IntPtr Hwnd;
            public List<IntPtr> Pops;
            public int MaxN, MaxD, ToMs, Canc;
            public UiaExtras Ex;
            public readonly object Lk = new object();
            public readonly List<Dictionary<string, object>> Res = new List<Dictionary<string, object>>();
            public bool Tr, To, SawDocument;
            public int InsideDocCount;
            public bool WorkerFinished, GateReleased, MarkedHung;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        }

        internal static void ReleaseComSafe(object obj)
        {
            if (obj != null)
            {
                try { if (Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj); }
                catch (Exception) { }
            }
        }

        private static bool TryGetComCachedProp(IUIAutomation2 uia, IUIAutomationElement el, int propId, out object val)
        {
            val = null;
            try
            {
                object raw;
                if (el.GetCachedPropertyValueEx(propId, 1, out raw) != 0 || raw == null) return false;
                int isNs;
                if (uia.CheckNotSupported(raw, out isNs) == 0 && isNs != 0)
                {
                    ReleaseComSafe(raw);
                    return false;
                }
                val = raw;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool IsUiaExpired(UiaWalkJob job, Stopwatch uiaSw)
        {
            if (Interlocked.CompareExchange(ref job.Canc, 0, 0) != 0 || uiaSw.ElapsedMilliseconds >= job.ToMs)
            {
                job.To = true; job.Tr = true;
                return true;
            }
            return false;
        }

        private static string GetComStr(IUIAutomation2 uia, IUIAutomationElement el, int propId, string defVal)
        {
            object o;
            return TryGetComCachedProp(uia, el, propId, out o) ? (o.ToString() ?? "").Trim() : defVal;
        }

        private static bool GetComBool(IUIAutomation2 uia, IUIAutomationElement el, int propId, bool defVal)
        {
            object o;
            return (TryGetComCachedProp(uia, el, propId, out o) && (o is bool)) ? (bool)o : defVal;
        }

        private static int ScoreUiaMatch(string elRole, string elName, string elId, string q, string rf)
        {
            if (!string.IsNullOrEmpty(rf) && !string.Equals(elRole, rf, StringComparison.OrdinalIgnoreCase))
                return int.MaxValue;
            bool exact = string.Equals(elName, q, StringComparison.OrdinalIgnoreCase) || string.Equals(elId, q, StringComparison.OrdinalIgnoreCase);
            bool sub = exact || elName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 || elId.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
            if (!sub) return int.MaxValue;
            bool isText = string.Equals(elRole, "Text", StringComparison.OrdinalIgnoreCase);
            return exact ? (isText ? 2 : 1) : (isText ? 4 : 3);
        }

        private static bool TryMarkPatternAttempted(UiaWalkJob job, Stopwatch uiaSw, Dictionary<string, object> matchedEntry)
        {
            lock (job.Lk)
            {
                if (IsUiaExpired(job, uiaSw)) return false;
                job.Ex.PatMatched = matchedEntry;
                job.Ex.PatAttempted = true;
                return true;
            }
        }

        private static bool TryExecuteElementPattern(UiaWalkJob job, Stopwatch uiaSw, IUIAutomationElement el, string patName, Dictionary<string, object> matchedEntry, out bool attempted, out int hr)
        {
            attempted = false;
            hr = 0;
            int pid;
            if (patName == "invoke") pid = 10000;
            else if (patName == "toggle") pid = 10015;
            else if (patName == "expand") pid = 10005;
            else if (patName == "select") pid = 10010;
            else return false;

            object rawPat = null;
            try
            {
                hr = el.GetCurrentPattern(pid, out rawPat);
                if (hr != 0 || rawPat == null) return false;
                if (patName == "invoke")
                {
                    IUIAutomationInvokePattern p = rawPat as IUIAutomationInvokePattern;
                    if (p == null || !TryMarkPatternAttempted(job, uiaSw, matchedEntry)) return false;
                    attempted = true;
                    hr = p.Invoke();
                    return hr == 0;
                }
                if (patName == "toggle")
                {
                    IUIAutomationTogglePattern p = rawPat as IUIAutomationTogglePattern;
                    if (p == null || !TryMarkPatternAttempted(job, uiaSw, matchedEntry)) return false;
                    attempted = true;
                    hr = p.Toggle();
                    return hr == 0;
                }
                if (patName == "expand")
                {
                    IUIAutomationExpandCollapsePattern p = rawPat as IUIAutomationExpandCollapsePattern;
                    if (p == null || !TryMarkPatternAttempted(job, uiaSw, matchedEntry)) return false;
                    attempted = true;
                    hr = p.Expand();
                    return hr == 0;
                }
                if (patName == "select")
                {
                    IUIAutomationSelectionItemPattern p = rawPat as IUIAutomationSelectionItemPattern;
                    if (p == null || !TryMarkPatternAttempted(job, uiaSw, matchedEntry)) return false;
                    attempted = true;
                    hr = p.Select();
                    return hr == 0;
                }
                return false;
            }
            catch (COMException cex)
            {
                hr = cex.ErrorCode;
                return false;
            }
            catch (Exception)
            {
                hr = unchecked((int)0x80004005);
                return false;
            }
            finally { ReleaseComSafe(rawPat); }
        }

        private static bool TryRunUiaWalkCom(UiaWalkJob job, Stopwatch uiaSw)
        {
            object rawUia = null;
            IUIAutomation2 uia = null;
            IUIAutomationCacheRequest cr = null;
            IUIAutomationCondition ctrlCond = null;
            IUIAutomationElement bestPatEl = null;
            Dictionary<string, object> bestPatEntry = null;
            int bestPatScore = int.MaxValue;
            bool wantPat = (job.Ex != null && !string.IsNullOrEmpty(job.Ex.PatName) && !string.IsNullOrEmpty(job.Ex.PatQuery));
            bool pwdOnly = (job.Ex != null && job.Ex.PwdOnly);
            var queue = new Queue<UiaComNode>();

            try
            {
                Type t = Type.GetTypeFromCLSID(Win32.ClsidCUIAutomation8);
                if (t == null) return false;
                rawUia = Activator.CreateInstance(t);
                uia = rawUia as IUIAutomation2;
                if (uia == null) return false;

                uint rpcTo = (uint)Math.Max(200, Math.Min(500, job.ToMs));
                uia.put_ConnectionTimeout(rpcTo);
                uia.put_TransactionTimeout(rpcTo);

                if (uia.CreateCacheRequest(out cr) != 0 || cr == null) return false;
                if (uia.get_ControlViewCondition(out ctrlCond) != 0 || ctrlCond == null) return false;

                cr.put_TreeScope(3); // TreeScope_Element | TreeScope_Children (never Subtree)
                cr.put_TreeFilter(ctrlCond);
                cr.put_AutomationElementMode(1);
                int[] propIds = new int[] { 30000, 30001, 30003, 30005, 30006, 30007, 30010, 30011, 30019, 30022, 30045 };
                for (int i = 0; i < propIds.Length; i++) cr.AddProperty(propIds[i]);

                var seenIds = new HashSet<string>();
                if (job.Pops != null)
                {
                    for (int pi = 0; pi < job.Pops.Count; pi++)
                    {
                        if (IsUiaExpired(job, uiaSw)) break;
                        IntPtr pHwnd = job.Pops[pi];
                        if (pHwnd == IntPtr.Zero || Win32.IsHungAppWindow(pHwnd)) continue;
                        IUIAutomationElement pRoot;
                        if (uia.ElementFromHandleBuildCache(pHwnd, cr, out pRoot) == 0 && pRoot != null)
                            queue.Enqueue(new UiaComNode { El = pRoot, Depth = 0, Cached = true });
                    }
                }

                IUIAutomationElement root;
                int rootHr = uia.ElementFromHandleBuildCache(job.Hwnd, cr, out root);
                if (rootHr == 0 && root != null)
                {
                    queue.Enqueue(new UiaComNode { El = root, Depth = 0, Cached = true });
                }
                else if (queue.Count == 0)
                {
                    if (rootHr == unchecked((int)0x80131505) || uiaSw.ElapsedMilliseconds >= rpcTo - 30) { job.To = true; job.Tr = true; }
                    return true;
                }
                int visited = 0;

                while (queue.Count > 0 && visited < 1200)
                {
                    if (!pwdOnly)
                    {
                        int curCount;
                        lock (job.Lk) { curCount = job.Res.Count; }
                        if (curCount >= job.MaxN) { job.Tr = true; break; }
                    }
                    if (IsUiaExpired(job, uiaSw)) break;

                    UiaComNode item = queue.Dequeue();
                    IUIAutomationElement el = item.El;
                    int depth = item.Depth;
                    int rawDepth = item.RawDepth;
                    bool inDoc = item.InDoc;
                    bool childrenCached = item.Cached;
                    visited++;
                    int ctId = 0;
                    bool skipNode = false;
                    bool keepEl = false;

                    try
                    {
                        object ridObj;
                        if (TryGetComCachedProp(uia, el, 30000, out ridObj))
                        {
                            int[] rid = ridObj as int[];
                            if (rid != null && rid.Length > 0)
                            {
                                string ridKey = string.Join(".", rid);
                                if (!seenIds.Add(ridKey)) skipNode = true;
                            }
                        }

                        if (!skipNode)
                        {
                            object ctObj;
                            if (TryGetComCachedProp(uia, el, 30003, out ctObj))
                                ctId = Convert.ToInt32(ctObj, CultureInfo.InvariantCulture);

                            if (ctId == 50030) job.SawDocument = true;
                            bool isPassword = GetComBool(uia, el, 30019, false);
                            string roleName;
                            bool isInteractive = InteractiveControlTypeIds.TryGetValue(ctId, out roleName);
                            if ((isInteractive && !pwdOnly) || (isPassword && job.Ex != null))
                            {
                                bool isOffscreen = GetComBool(uia, el, 30022, false);
                                object rectObj;
                                double[] rArr = TryGetComCachedProp(uia, el, 30001, out rectObj) ? (rectObj as double[]) : null;
                                double rSum = (rArr != null && rArr.Length >= 4) ? (rArr[0] + rArr[1] + rArr[2] + rArr[3]) : double.NaN;
                                if (!isOffscreen && !double.IsNaN(rSum) && !double.IsInfinity(rSum) && rArr[2] >= 4.0 && rArr[3] >= 4.0)
                                {
                                    int[] rectInt = new int[] { (int)rArr[0], (int)rArr[1], (int)rArr[2], (int)rArr[3] };
                                    if (isPassword && job.Ex != null)
                                    {
                                        lock (job.Lk) { job.Ex.PwdRects.Add(rectInt); }
                                    }
                                    if (isInteractive && !pwdOnly)
                                    {
                                        string name = GetComStr(uia, el, 30005, "");
                                        string aid = GetComStr(uia, el, 30011, "");
                                        if (name.Length > 0 || aid.Length > 0 || ctId == 50004)
                                        {
                                            bool isEnabled = GetComBool(uia, el, 30010, true);
                                            string valStr = null;
                                            if (!isPassword) valStr = GetComStr(uia, el, 30045, null);
                                            string sName = TruncateSafe(name, 120);
                                            var entry = new Dictionary<string, object>
                                            {
                                                {"role", roleName}, {"name", sName}, {"id", aid}, {"enabled", isEnabled},
                                                {"rect", rectInt},
                                                {"center", new int[] { (int)Math.Round(rArr[0] + rArr[2] / 2.0), (int)Math.Round(rArr[1] + rArr[3] / 2.0) }}
                                            };
                                            if (isPassword) entry["is_password"] = true;
                                            if (!string.IsNullOrEmpty(valStr) && !string.Equals(valStr, sName, StringComparison.Ordinal))
                                                entry["value"] = TruncateSafe(valStr, 80);
                                            string accKey = GetComStr(uia, el, 30006, null);
                                            string acsKey = GetComStr(uia, el, 30007, null);
                                            if (!string.IsNullOrEmpty(accKey)) entry["accelerator_key"] = TruncateSafe(accKey, 40);
                                            if (!string.IsNullOrEmpty(acsKey)) entry["access_key"] = TruncateSafe(acsKey, 40);
                                            lock (job.Lk)
                                            {
                                                if (job.Res.Count < job.MaxN) { entry["index"] = job.Res.Count + 1; job.Res.Add(entry); }
                                            }
                                            if (inDoc && ctId != 50030) job.InsideDocCount++;
                                            if (wantPat)
                                            {
                                                int pScore = ScoreUiaMatch(roleName, sName, aid, job.Ex.PatQuery, job.Ex.PatRole);
                                                if (pScore < bestPatScore)
                                                {
                                                    ReleaseComSafe(bestPatEl);
                                                    bestPatEl = el;
                                                    bestPatEntry = entry;
                                                    bestPatScore = pScore;
                                                    keepEl = true;
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        if (wantPat && bestPatScore == 1) break;

                        if (!skipNode && depth < job.MaxD && rawDepth < 32 && !LeafControlTypeIds.Contains(ctId) && !IsUiaExpired(job, uiaSw))
                        {
                            IUIAutomationElement srcEl = el;
                            IUIAutomationElement updatedEl = null;
                            IUIAutomationElementArray kids = null;
                            try
                            {
                                if (!childrenCached)
                                {
                                    int updHr = el.BuildUpdatedCache(cr, out updatedEl);
                                    if (updHr == unchecked((int)0x80131505)) { job.To = true; job.Tr = true; }
                                    srcEl = (updHr == 0) ? updatedEl : null;
                                }
                                if (srcEl != null && srcEl.GetCachedChildren(out kids) == 0 && kids != null)
                                {
                                    int kLen;
                                    if (kids.get_Length(out kLen) == 0 && kLen > 0)
                                    {
                                        int lim = Math.Min(kLen, 80);
                                        if (kLen > 80) job.Tr = true;
                                        bool isThinWrapper = (ctId == 50025 || ctId == 50026 || ctId == 50030 || ctId == 50032 || ctId == 50033) && kLen <= 6;
                                        int childDepth = isThinWrapper ? depth : (depth + 1);
                                        bool childInDoc = inDoc || (ctId == 50030);
                                        for (int k = 0; k < lim; k++)
                                        {
                                            if (IsUiaExpired(job, uiaSw)) break;
                                            IUIAutomationElement child;
                                            if (kids.GetElement(k, out child) == 0 && child != null)
                                                queue.Enqueue(new UiaComNode { El = child, Depth = childDepth, RawDepth = rawDepth + 1, InDoc = childInDoc, Cached = false });
                                        }
                                    }
                                }
                            }
                            catch (Exception) { }
                            finally
                            {
                                ReleaseComSafe(kids);
                                ReleaseComSafe(updatedEl);
                            }
                        }
                    }
                    catch (Exception) { }
                    finally
                    {
                        if (!keepEl) ReleaseComSafe(el);
                    }
                }
                if (queue.Count > 0 && !(wantPat && bestPatScore == 1)) job.Tr = true;
                if (wantPat && bestPatEl != null && !IsUiaExpired(job, uiaSw))
                {
                    bool patLockTaken = false;
                    try
                    {
                        if (job.Ex.AcquireInputLock)
                        {
                            int remMs = job.ToMs - (int)uiaSw.ElapsedMilliseconds;
                            if (remMs <= 0) { job.To = true; job.Tr = true; return true; }
                            Monitor.TryEnter(_inputLock, remMs, ref patLockTaken);
                            if (!patLockTaken || IsUiaExpired(job, uiaSw)) { job.To = true; job.Tr = true; return true; }
                        }
                        else if (IsUiaExpired(job, uiaSw))
                        {
                            return true;
                        }
                        string abortCode = null, abortMsg = null;
                        if (IsLocked()) { abortCode = "locked"; abortMsg = "Locked"; }
                        else
                        {
                            try { Win32.CheckHardwareKillSwitch(); }
                            catch (AgentException aex) { abortCode = aex.ErrorCode; abortMsg = aex.Message; }
                            if (abortCode == null && Program.IsUiReadOnly)
                            {
                                abortCode = "read_only_mode";
                                abortMsg = "Read-only mode active in SkyDesk tray";
                            }
                        }
                        if (abortCode == null && job.Hwnd != IntPtr.Zero && Win32.GetForegroundWindow() != job.Hwnd)
                        {
                            abortCode = "stale_element";
                            abortMsg = "Window changed";
                        }
                        if (abortCode != null)
                        {
                            lock (job.Lk)
                            {
                                job.Ex.PatMatched = bestPatEntry;
                                job.Ex.PatAbortCode = abortCode;
                                job.Ex.PatAbortMsg = abortMsg;
                            }
                        }
                        else
                        {
                            bool attempted;
                            int patHr;
                            bool invoked = TryExecuteElementPattern(job, uiaSw, bestPatEl, job.Ex.PatName, bestPatEntry, out attempted, out patHr);
                            lock (job.Lk)
                            {
                                job.Ex.PatMatched = bestPatEntry;
                                if (attempted) job.Ex.PatAttempted = true;
                                job.Ex.PatInvoked = invoked;
                                job.Ex.PatHr = patHr;
                            }
                        }
                    }
                    finally
                    {
                        if (patLockTaken) Monitor.Exit(_inputLock);
                    }
                }
                return true;
            }
            catch (Exception) { return false; }
            finally
            {
                ReleaseComSafe(bestPatEl);
                while (queue.Count > 0) ReleaseComSafe(queue.Dequeue().El);
                ReleaseComSafe(ctrlCond);
                ReleaseComSafe(cr);
                ReleaseComSafe(rawUia);
            }
        }

        private static void RunUiaWalkWorker(object state)
        {
            UiaWalkJob job = (UiaWalkJob)state;
            try
            {
                Win32.EnsureThreadDpiAware();
                Stopwatch uiaSw = Stopwatch.StartNew();
                TryRunUiaWalkCom(job, uiaSw);
            }
            catch (Exception) { }
            finally
            {
                bool releaseGate = false;
                bool decHung = false;
                lock (job.Lk)
                {
                    job.WorkerFinished = true;
                    if (!job.GateReleased) { job.GateReleased = true; releaseGate = true; }
                    if (job.MarkedHung) { job.MarkedHung = false; decHung = true; }
                }
                job.Done.Set();
                if (releaseGate) _uiaGate.Release();
                if (decHung) Interlocked.Decrement(ref _uiaHungCount);
            }
        }

        private static List<Dictionary<string, object>> GetUiaElements(IntPtr th, int maxN, int maxD, int toMs, out bool tr, out bool to, UiaExtras ex)
        {
            tr = false;
            to = false;
            maxN = Math.Max(1, Math.Min(300, maxN));
            maxD = Math.Max(1, Math.Min(24, maxD));
            toMs = Math.Max(200, Math.Min(10000, toMs));

            IntPtr fgNow = Win32.GetForegroundWindow();
            bool isFgWalk = (th == IntPtr.Zero || th == fgNow);
            IntPtr hwnd = (th != IntPtr.Zero) ? th : fgNow;
            if (hwnd == IntPtr.Zero) return new List<Dictionary<string, object>>();
            IntPtr rootHwnd = Win32.GetRootHwnd(hwnd);
            if (Win32.IsHungAppWindow(rootHwnd) || Win32.IsHungAppWindow(hwnd))
                throw new AgentException("target_hung", "Target hung", 0, 0);

            List<IntPtr> popupHwnds = Win32.FindVisiblePopupMenuWindows(rootHwnd, isFgWalk);
            Stopwatch totalSw = Stopwatch.StartNew();
            List<Dictionary<string, object>> res = null;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                int bud = (attempt == 0) ? toMs : (toMs - (int)totalSw.ElapsedMilliseconds);
                if (bud < 200) break;
                if (!_uiaGate.Wait(Math.Min(bud, 1000)))
                {
                    if (attempt == 0) { to = true; tr = true; return new List<Dictionary<string, object>>(); }
                    break;
                }
                UiaExtras jobEx = (ex != null) ? new UiaExtras { PatQuery = ex.PatQuery, PatRole = ex.PatRole, PatName = ex.PatName, AcquireInputLock = ex.AcquireInputLock, PwdOnly = ex.PwdOnly } : null;
                UiaWalkJob job = new UiaWalkJob { Hwnd = hwnd, Pops = popupHwnds, MaxN = maxN, MaxD = maxD, ToMs = bud, Ex = jobEx };
                try { ThreadPool.QueueUserWorkItem(RunUiaWalkWorker, job); }
                catch (Exception)
                {
                    _uiaGate.Release();
                    throw;
                }
                bool aTimed, aTrunc;
                if (!job.Done.Wait(bud))
                {
                    Interlocked.Exchange(ref job.Canc, 1);
                    aTimed = true; aTrunc = true;
                    // Brief grace window for cooperative cancellation before reclaiming a hung COM RPC slot
                    if (!job.Done.Wait(150))
                    {
                        bool reclaimSlot = false;
                        lock (job.Lk)
                        {
                            if (!job.WorkerFinished && !job.GateReleased)
                            {
                                int curHung = Interlocked.Increment(ref _uiaHungCount);
                                job.MarkedHung = true;
                                if (curHung <= UIA_MAX_HUNG_RECOVERIES)
                                {
                                    job.GateReleased = true;
                                    reclaimSlot = true;
                                }
                            }
                        }
                        if (reclaimSlot) _uiaGate.Release();
                    }
                }
                else { aTimed = job.To; aTrunc = job.Tr; }
                List<Dictionary<string, object>> cur;
                List<int[]> curPwds = null;
                Dictionary<string, object> curPatMatched = null;
                bool curPatAttempted = false, curPatInvoked = false;
                int curPatHr = 0;
                string curPatAbortCode = null, curPatAbortMsg = null;
                lock (job.Lk)
                {
                    cur = new List<Dictionary<string, object>>(job.Res);
                    if (jobEx != null)
                    {
                        if (jobEx.PwdRects.Count > 0) curPwds = new List<int[]>(jobEx.PwdRects);
                        curPatMatched = jobEx.PatMatched;
                        curPatAttempted = jobEx.PatAttempted;
                        curPatInvoked = jobEx.PatInvoked;
                        curPatHr = jobEx.PatHr;
                        curPatAbortCode = jobEx.PatAbortCode;
                        curPatAbortMsg = jobEx.PatAbortMsg;
                    }
                }
                bool takeCur = (attempt == 0) || (cur.Count > res.Count) || curPatInvoked || curPatAttempted || !string.IsNullOrEmpty(curPatAbortCode) || (curPwds != null && ex != null && ex.PwdRects.Count == 0);
                if (takeCur)
                {
                    res = cur; tr = aTrunc; to = aTimed;
                    if (ex != null)
                    {
                        ex.PwdRects.Clear();
                        if (curPwds != null) ex.PwdRects.AddRange(curPwds);
                        ex.PatMatched = curPatMatched;
                        ex.PatAttempted = curPatAttempted;
                        ex.PatInvoked = curPatInvoked;
                        ex.PatHr = curPatHr;
                        ex.PatAbortCode = curPatAbortCode;
                        ex.PatAbortMsg = curPatAbortMsg;
                    }
                }
                if (attempt == 1) break;
                if (curPatInvoked || curPatAttempted || !string.IsNullOrEmpty(curPatAbortCode)) break;
                if (to) break;
                bool wantPatRetry = (ex != null && !string.IsNullOrEmpty(ex.PatQuery) && curPatMatched == null);
                bool domHydrated = (job.SawDocument && job.InsideDocCount > 0);
                if (ex != null && ex.PwdOnly && curPwds != null && curPwds.Count > 0) break;
                if (domHydrated && !wantPatRetry) break;
                if (!job.SawDocument && res.Count > 24 && !wantPatRetry) break;
                string cls = Win32.GetWindowClassName(rootHwnd);
                string proc = NormalizeProcessName(Win32.GetProcessNameFast(Win32.GetWindowPid(rootHwnd), null)).ToLowerInvariant();
                if (!string.Equals(cls, "Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase) &&
                    "|chrome|msedge|electron|code|".IndexOf("|" + proc + "|", StringComparison.Ordinal) < 0) break;
                if (toMs - (int)totalSw.ElapsedMilliseconds - 150 < 200) break;
                Thread.Sleep(150);
            }
            return res ?? new List<Dictionary<string, object>>();
        }

        private static List<Dictionary<string, object>> GetUiaElements(IntPtr th, int maxN, int maxD, int toMs, out bool tr, out bool to)
        {
            return GetUiaElements(th, maxN, maxD, toMs, out tr, out to, null);
        }

        private static Dictionary<string, object> SelectBestUiaMatch(List<Dictionary<string, object>> els, string q, string rf)
        {
            Dictionary<string, object> best = null;
            int bestScore = int.MaxValue;

            foreach (Dictionary<string, object> el in els)
            {
                int score = ScoreUiaMatch(GetStr(el, "role", ""), GetStr(el, "name", ""), GetStr(el, "id", ""), q, rf);
                if (score < bestScore) { bestScore = score; best = el; if (bestScore == 1) break; }
            }
            return best;
        }

        private static void HandleWaitFor(Dictionary<string, object> req, Dictionary<string, object> resp, Stopwatch sw, int batchDepth)
        {
            string winTitle = GetStr(req, "window_title", "").Trim();
            string activeWin = GetStr(req, "active_window", "").Trim();
            string winClosed = GetStr(req, "window_closed", "").Trim();
            WindowSelector baseSel = ParseWindowSelector(req, null, false);
            bool hasStructWin = baseSel.HasPos;
            string uiaText = GetStr(req, "uia_text", "").Trim();
            string roleFilter = GetStr(req, "role", "").Trim();
            bool frameChange = GetBool(req, "frame_change");
            string fromHash = GetStr(req, "from_frame_hash", "").Trim();
            int stableFrames = 0;
            if (req.ContainsKey("stable_frames") && req["stable_frames"] != null)
            {
                stableFrames = GetInt(req, "stable_frames", -1);
                if (stableFrames < 2 || stableFrames > 20)
                {
                    Fail(resp, "invalid_argument", "stable_frames must be 2..20");
                    return;
                }
            }

            if (string.IsNullOrEmpty(winTitle) && string.IsNullOrEmpty(activeWin) && string.IsNullOrEmpty(winClosed) && !hasStructWin && string.IsNullOrEmpty(uiaText) && !frameChange && stableFrames < 2)
            {
                Fail(resp, "invalid_argument", "Missing wait_for condition");
                return;
            }

            WindowSelector winSel = (!string.IsNullOrEmpty(winTitle) || (hasStructWin && string.IsNullOrEmpty(activeWin) && string.IsNullOrEmpty(winClosed))) ? baseSel.WithQuery(winTitle) : null;
            WindowSelector activeSel = !string.IsNullOrEmpty(activeWin) ? baseSel.WithQuery(activeWin) : null;
            WindowSelector closedSel = !string.IsNullOrEmpty(winClosed) ? baseSel.WithQuery(winClosed) : null;

            Rectangle? waitRegion; string regionErr;
            if (!TryParseRectArray(req, "region", out waitRegion, out regionErr))
            {
                Fail(resp, "invalid_region", regionErr);
                return;
            }

            int maxTo = (batchDepth > 0) ? MAX_BATCH_WAIT_STEP_MS : 30000;
            int timeoutMs = Math.Max(200, Math.Min(maxTo, GetInt(req, "timeout_ms", 5000)));
            int pollMs = Math.Max(50, Math.Min(2000, GetInt(req, "poll_ms", 200)));
            int monIdx = GetInt(req, "monitor", -1);
            bool virtScreen = GetBool(req, "virtual_screen");
            bool capActive = GetBool(req, "capture_active_window");
            int waitMaxW = GetInt(req, "max_width", 0);
            int uiaMax = GetInt(req, "max", 60);
            int uiaDepth = GetInt(req, "depth", 14);

            if (frameChange && string.IsNullOrEmpty(fromHash))
                fromHash = CaptureQuickFrameHash(monIdx, virtScreen, capActive, waitRegion, waitMaxW);

            string lastStableHash = null;
            int stableCount = 0;
            bool frameChangedSeen = !frameChange;

            bool useWinEvents = (winSel != null) || (activeSel != null) || (closedSel != null);
            if (useWinEvents) StaWorker.AcquireWindowEventWaiter();
            try
            {
                while (_running)
                {
                    if (IsLocked()) { resp["locked"] = true; Fail(resp, "locked", "Locked"); return; }
                    Win32.CheckHardwareKillSwitch();

                    long evSeq = useWinEvents ? StaWorker.GetWindowEventSeq() : 0L;
                    bool allMatched = true;
                    bool winCondMatched = true;
                    var matchInfo = new Dictionary<string, object>();

                    if (winSel != null)
                    {
                        List<WindowInfo> wins = Win32.EnumerateTopLevelWindows(winSel, 1, true);
                        if (wins.Count == 0) { allMatched = false; winCondMatched = false; }
                        else matchInfo["window"] = MakeFocusedDict(wins[0], false);
                    }
                    if (allMatched && activeSel != null)
                    {
                        IntPtr fg = Win32.GetForegroundWindow();
                        uint fgPid = Win32.GetWindowPid(fg);
                        string fgTitle = Win32.GetWindowTitle(fg);
                        string fgProc = Win32.GetProcessNameFast(fgPid, null);
                        if (fg == IntPtr.Zero || !activeSel.Matches(fg, fgProc, fgTitle))
                        { allMatched = false; winCondMatched = false; }
                        else { matchInfo["active_window"] = fgTitle; matchInfo["active_process"] = fgProc; matchInfo["active_pid"] = (int)fgPid; matchInfo["active_hwnd"] = fg.ToInt64(); }
                    }
                    if (allMatched && closedSel != null)
                    {
                        if (Win32.EnumerateTopLevelWindows(closedSel, 1, true).Count > 0) { allMatched = false; winCondMatched = false; }
                        else matchInfo["window_closed"] = winClosed;
                    }
                    if (allMatched && !string.IsNullOrEmpty(uiaText))
                    {
                        bool t1, t2;
                        Dictionary<string, object> found = SelectBestUiaMatch(GetUiaElements(IntPtr.Zero, uiaMax, uiaDepth, Math.Max(200, Math.Min(2000, timeoutMs - (int)sw.ElapsedMilliseconds)), out t1, out t2), uiaText, roleFilter);
                        if (found == null) allMatched = false;
                        else matchInfo["uia_element"] = found;
                    }

                    if (!allMatched)
                    {
                        lastStableHash = null;
                        stableCount = 0;
                    }
                    else if (frameChange || stableFrames >= 2)
                    {
                        string curHash = CaptureQuickFrameHash(monIdx, virtScreen, capActive, waitRegion, waitMaxW);
                        if (stableFrames >= 2)
                        {
                            if (!frameChangedSeen)
                            {
                                if (!string.Equals(curHash, fromHash, StringComparison.OrdinalIgnoreCase))
                                {
                                    frameChangedSeen = true;
                                    lastStableHash = curHash;
                                    stableCount = 1;
                                }
                                allMatched = false;
                            }
                            else
                            {
                                if (lastStableHash != null && string.Equals(curHash, lastStableHash, StringComparison.OrdinalIgnoreCase))
                                    stableCount++;
                                else
                                {
                                    lastStableHash = curHash;
                                    stableCount = 1;
                                }
                                if (stableCount >= stableFrames)
                                {
                                    if (frameChange) matchInfo["from_frame_hash"] = fromHash;
                                    matchInfo["frame_hash"] = curHash;
                                    matchInfo["stable_frames"] = stableCount;
                                }
                                else allMatched = false;
                            }
                        }
                        else if (frameChange)
                        {
                            if (string.Equals(curHash, fromHash, StringComparison.OrdinalIgnoreCase)) allMatched = false;
                            else { matchInfo["from_frame_hash"] = fromHash; matchInfo["frame_hash"] = curHash; }
                        }
                    }

                    if (allMatched)
                    {
                        resp["matched"] = true; resp["elapsed_ms"] = sw.ElapsedMilliseconds; resp["match"] = matchInfo;
                        if (useWinEvents) resp["event_driven"] = true;
                        AttachPostAction(req, resp, batchDepth);
                        return;
                    }

                    long elapsed = sw.ElapsedMilliseconds;
                    if (elapsed >= timeoutMs) break;
                    int sleepMs = (int)Math.Min((long)pollMs, timeoutMs - elapsed);
                    if (sleepMs > 0)
                    {
                        if (useWinEvents && (!winCondMatched || (string.IsNullOrEmpty(uiaText) && !frameChange && stableFrames < 2)))
                        {
                            int remEv = sleepMs;
                            while (remEv > 0 && _running)
                            {
                                int chunk = remEv > 200 ? 200 : remEv;
                                if (StaWorker.WaitWindowEventChange(evSeq, chunk)) break;
                                remEv -= chunk;
                                Win32.CheckHardwareKillSwitch();
                            }
                        }
                        else
                        {
                            int remSl = sleepMs;
                            while (remSl > 0 && _running)
                            {
                                int chunk = remSl > 50 ? 50 : remSl;
                                Thread.Sleep(chunk);
                                remSl -= chunk;
                                Win32.CheckHardwareKillSwitch();
                            }
                        }
                    }
                }
            }
            finally
            {
                if (useWinEvents) StaWorker.ReleaseWindowEventWaiter();
            }

            Fail(resp, "wait_timeout", "Wait timeout");
            resp["matched"] = false; resp["elapsed_ms"] = sw.ElapsedMilliseconds; resp["screen"] = GetScreenInfo();
        }
    }
}
