using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace FolderDupFinder
{
    static class NativeMethods
    {
        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

        public const int EM_SETCUEBANNER = 0x1501;

        [StructLayout(LayoutKind.Sequential)]
        struct FLASHWINFO { public int cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }

        [DllImport("user32.dll")]
        static extern bool FlashWindowEx(ref FLASHWINFO info);

        /// <summary>让任务栏图标闪几下，直到用户切回来。</summary>
        public static void Flash(IntPtr hwnd)
        {
            var f = new FLASHWINFO { cbSize = Marshal.SizeOf(typeof(FLASHWINFO)), hwnd = hwnd, dwFlags = 2 | 12, uCount = 3 };
            FlashWindowEx(ref f);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SHGetFileInfoW(string path, uint attr, ref SHFILEINFO info, int size, uint flags);
        [DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr h);

        /// <summary>按扩展名取系统图标，不会去读文件本身。folder = true 时取文件夹图标。</summary>
        public static Bitmap TypeIcon(string ext, bool folder, bool large)
        {
            var info = new SHFILEINFO();
            // 图标 | 大图标或小图标 | 只看名字和属性，不碰文件
            var r = SHGetFileInfoW(folder ? "folder" : "file" + ext, folder ? 0x10u : 0x80u, ref info, Marshal.SizeOf(typeof(SHFILEINFO)), 0x100u | (large ? 0u : 1u) | 0x10u);
            if (r == IntPtr.Zero || info.hIcon == IntPtr.Zero) return null;
            try { using (var ic = Icon.FromHandle(info.hIcon)) return ic.ToBitmap(); }
            finally { DestroyIcon(info.hIcon); }
        }
    }

    /// <summary>
    /// 任务栏图标上的进度条。系统不支持时什么都不做。
    /// 这些调用要等资源管理器回应，它忙的时候会一直等，所以放在单独的线程里，免得界面跟着卡住。
    /// </summary>
    static class TaskbarProgress
    {
        [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ITaskbarList3
        {
            void HrInit();
            void AddTab(IntPtr hwnd);
            void DeleteTab(IntPtr hwnd);
            void ActivateTab(IntPtr hwnd);
            void SetActiveAlt(IntPtr hwnd);
            void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool full);
            void SetProgressValue(IntPtr hwnd, ulong done, ulong total);
            void SetProgressState(IntPtr hwnd, int state);
        }

        [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
        class TaskbarListClass { }

        const int None = -2, Unknown = -1;

        static readonly object gate = new object();
        static Thread worker;
        static IntPtr window;
        static int wanted;          // 0..1000，或者上面两个值
        static bool pending;

        /// <param name="permille">0..1000；小于 0 表示还不知道总量</param>
        public static void Set(IntPtr hwnd, int permille) { Ask(hwnd, Math.Max(Unknown, permille)); }

        public static void Clear(IntPtr hwnd) { Ask(hwnd, None); }

        /// <summary>只记下最新的要求就返回。上一次还没做完时，中间的就跳过。</summary>
        static void Ask(IntPtr hwnd, int value)
        {
            lock (gate)
            {
                window = hwnd; wanted = value; pending = true;
                Monitor.Pulse(gate);
                if (worker != null) return;
                worker = new Thread(Run) { IsBackground = true };
                worker.SetApartmentState(ApartmentState.STA);
                worker.Start();
            }
        }

        static void Run()
        {
            ITaskbarList3 bar;
            try { bar = (ITaskbarList3)new TaskbarListClass(); bar.HrInit(); }
            catch (Exception) { return; }
            while (true)
            {
                IntPtr hwnd;
                int value;
                lock (gate)
                {
                    while (!pending) Monitor.Wait(gate);
                    pending = false; hwnd = window; value = wanted;
                }
                try
                {
                    bar.SetProgressState(hwnd, value == None ? 0 : value == Unknown ? 1 : 2);
                    if (value >= 0) bar.SetProgressValue(hwnd, (ulong)value, 1000);
                }
                catch (Exception) { }       // 画不出进度条不影响使用
            }
        }
    }

    /// <summary>
    /// 把文件放进回收站。调用前必须保证：每个文件、以及一批的总大小，都不超过回收站容量（见 BinInfo）。
    /// 要在 STA 线程里调用。
    /// </summary>
    static class RecycleBin
    {
        public sealed class Result
        {
            public readonly Dictionary<string, string> Errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> Nuked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // 没进回收站、被直接删掉的
            public bool NoBin;      // 系统说这里没有回收站，已经停下，剩下的没有动
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(IntPtr pbc, IntPtr bhid, IntPtr riid, out IntPtr ppv);
            void GetParent(out IntPtr ppsi);
            void GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        }

        [ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileOperationProgressSink
        {
            [PreserveSig] int StartOperations();
            [PreserveSig] int FinishOperations(int hr);
            [PreserveSig] int PreRenameItem(uint flags, IntPtr item, IntPtr name);
            [PreserveSig] int PostRenameItem(uint flags, IntPtr item, IntPtr name, int hr, IntPtr created);
            [PreserveSig] int PreMoveItem(uint flags, IntPtr item, IntPtr dest, IntPtr name);
            [PreserveSig] int PostMoveItem(uint flags, IntPtr item, IntPtr dest, IntPtr name, int hr, IntPtr created);
            [PreserveSig] int PreCopyItem(uint flags, IntPtr item, IntPtr dest, IntPtr name);
            [PreserveSig] int PostCopyItem(uint flags, IntPtr item, IntPtr dest, IntPtr name, int hr, IntPtr created);
            [PreserveSig] int PreDeleteItem(uint flags, IntPtr item);
            [PreserveSig] int PostDeleteItem(uint flags, IntPtr item, int hr, IntPtr created);
            [PreserveSig] int PreNewItem(uint flags, IntPtr dest, IntPtr name);
            [PreserveSig] int PostNewItem(uint flags, IntPtr dest, IntPtr name, IntPtr template, uint attr, int hr, IntPtr created);
            [PreserveSig] int UpdateProgress(uint total, uint done);
            [PreserveSig] int ResetTimer();
            [PreserveSig] int PauseTimer();
            [PreserveSig] int ResumeTimer();
        }

        [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileOperation
        {
            void Advise(IFileOperationProgressSink sink, out uint cookie);
            void Unadvise(uint cookie);
            void SetOperationFlags(uint flags);
            void SetProgressMessage(IntPtr message);
            void SetProgressDialog(IntPtr dialog);
            void SetProperties(IntPtr props);
            void SetOwnerWindow(IntPtr hwnd);
            void ApplyPropertiesToItem(IntPtr item);
            void ApplyPropertiesToItems(IntPtr items);
            void RenameItem(IntPtr item, IntPtr name, IntPtr sink);
            void RenameItems(IntPtr items, IntPtr name);
            void MoveItem(IntPtr item, IntPtr dest, IntPtr name, IntPtr sink);
            void MoveItems(IntPtr items, IntPtr dest);
            void CopyItem(IntPtr item, IntPtr dest, IntPtr name, IntPtr sink);
            void CopyItems(IntPtr items, IntPtr dest);
            void DeleteItem(IShellItem item, IntPtr sink);
            void DeleteItems(IntPtr items);
            void NewItem(IntPtr dest, uint attr, IntPtr name, IntPtr template, IntPtr sink);
            [PreserveSig] int PerformOperations();
            void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
        }

        [ComImport, Guid("3ad05575-8857-4850-9277-11b85bdb8e09")]
        class FileOperationClass { }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItem item);

        const int Abort = unchecked((int)0x80004004);
        const uint RecycleIfPossible = 0x80;

        // 不显示进度窗口 | 不逐个确认 | 放进回收站 | 出错不弹窗（我们自己汇总） | 不连带删除“网页关联文件夹”
        // | 万一要永久删除，必须先由 Windows 弹窗问用户 | 删除时放进回收站
        const uint Flags = 0x4 | 0x10 | 0x40 | 0x400 | 0x2000 | 0x4000 | 0x80000;

        sealed class Sink : IFileOperationProgressSink
        {
            public Result Res;
            public List<string> Queue;
            public Func<bool> OnItem;
            bool stop;
            int index = -1;

            public int PreDeleteItem(uint flags, IntPtr item)
            {
                if (stop) return Abort;
                if ((flags & RecycleIfPossible) != 0) return 0;
                Res.NoBin = true;       // 不能放进回收站，会被永久删除：拒绝，整批停下
                return Abort;
            }

            public int PostDeleteItem(uint flags, IntPtr item, int hr, IntPtr created)
            {
                index++;
                try
                {
                    if (hr < 0) { if (hr != Abort) Res.Errors[NameOf(item)] = Explain(hr); }
                    else if (created == IntPtr.Zero) Res.Nuked.Add(NameOf(item));
                    if (hr != Abort && !OnItem()) stop = true;
                }
                catch (Exception) { stop = true; }
                return 0;
            }

            string NameOf(IntPtr item)
            {
                try
                {
                    var si = (IShellItem)Marshal.GetObjectForIUnknown(item);
                    try
                    {
                        string s;
                        si.GetDisplayName(0x80058000, out s);
                        foreach (var q in Queue) if (string.Equals(q, s, StringComparison.OrdinalIgnoreCase)) return q;
                    }
                    finally { Marshal.ReleaseComObject(si); }
                }
                catch (Exception) { }
                return index < Queue.Count ? Queue[index] : "";
            }

            public int StartOperations() { return 0; }
            public int FinishOperations(int hr) { return 0; }
            public int PreRenameItem(uint a, IntPtr b, IntPtr c) { return 0; }
            public int PostRenameItem(uint a, IntPtr b, IntPtr c, int d, IntPtr e) { return 0; }
            public int PreMoveItem(uint a, IntPtr b, IntPtr c, IntPtr d) { return 0; }
            public int PostMoveItem(uint a, IntPtr b, IntPtr c, IntPtr d, int e, IntPtr f) { return 0; }
            public int PreCopyItem(uint a, IntPtr b, IntPtr c, IntPtr d) { return 0; }
            public int PostCopyItem(uint a, IntPtr b, IntPtr c, IntPtr d, int e, IntPtr f) { return 0; }
            public int PreNewItem(uint a, IntPtr b, IntPtr c) { return 0; }
            public int PostNewItem(uint a, IntPtr b, IntPtr c, IntPtr d, uint e, int f, IntPtr g) { return 0; }
            public int UpdateProgress(uint a, uint b) { return 0; }
            public int ResetTimer() { return 0; }
            public int PauseTimer() { return 0; }
            public int ResumeTimer() { return 0; }
        }

        /// <param name="onItem">每处理完一个调用一次，返回 false 表示停下</param>
        public static Result Delete(IList<string> paths, IntPtr owner, Func<bool> onItem)
        {
            var res = new Result();
            var op = (IFileOperation)new FileOperationClass();
            try
            {
                var sink = new Sink { Res = res, Queue = new List<string>(), OnItem = onItem };
                uint cookie;
                op.Advise(sink, out cookie);
                op.SetOperationFlags(Flags);
                if (owner != IntPtr.Zero) op.SetOwnerWindow(owner);
                foreach (var p in paths)
                {
                    IShellItem item;
                    int hr = SHCreateItemFromParsingName(p, IntPtr.Zero, typeof(IShellItem).GUID, out item);
                    if (hr != 0) { res.Errors[p] = p.Length >= 260 ? L.T("the path is too long for the Recycle Bin; use Move instead", "路径太长，回收站不支持，可以改用“移到别处”") : Explain(hr); continue; }
                    try { op.DeleteItem(item, IntPtr.Zero); sink.Queue.Add(p); }
                    catch (COMException ex) { res.Errors[p] = Explain(ex.ErrorCode); }
                    finally { Marshal.ReleaseComObject(item); }
                }
                if (sink.Queue.Count > 0) op.PerformOperations();
                op.Unadvise(cookie);
            }
            finally { Marshal.ReleaseComObject(op); }
            return res;
        }

        static string Explain(int hr)
        {
            switch ((uint)hr)
            {
                case 0x80270027: case 0x80070020: return L.T("in use by another program", "文件正在被别的程序使用");
                case 0x80270002: case 0x80270021: case 0x80070005: return L.T("access denied", "没有权限");
                case 0x80270023: case 0x80070002: case 0x80070003: return L.T("it no longer exists", "文件已经不在了");
                case 0x8027001D: return L.T("the path is too long for the Recycle Bin; use Move instead", "路径太长，回收站不支持，可以改用“移到别处”");
            }
            if (((uint)hr & 0xFFFF0000) == 0x80070000) return FileIo.Message(hr & 0xFFFF);
            return L.F("Windows did not delete it (code 0x{0:X8})", "系统没有删除它（代码 0x{0:X8}）", hr);
        }
    }

    /// <summary>Win10/11 样式的“选择文件夹”对话框，失败时退回老式对话框。</summary>
    static class FolderPicker
    {
        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        class FileOpenDialogCoClass { }

        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr parent);
            void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
            void SetFileTypeIndex(uint iFileType);
            void GetFileTypeIndex(out uint piFileType);
            void Advise(IntPtr pfde, out uint pdwCookie);
            void Unadvise(uint dwCookie);
            void SetOptions(uint fos);
            void GetOptions(out uint pfos);
            void SetDefaultFolder(IShellItem psi);
            void SetFolder(IShellItem psi);
            void GetFolder(out IShellItem ppsi);
            void GetCurrentSelection(out IShellItem ppsi);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
            void GetResult(out IShellItem ppsi);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid bhid, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            void GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
            void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            void Compare(IShellItem psi, uint hint, out int piOrder);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName([MarshalAs(UnmanagedType.LPWStr)] string pszPath, IntPtr pbc,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

        const uint FOS_NOCHANGEDIR = 0x8, FOS_PICKFOLDERS = 0x20, FOS_FORCEFILESYSTEM = 0x40, FOS_PATHMUSTEXIST = 0x800;
        const uint SIGDN_FILESYSPATH = 0x80058000;

        public static string Pick(IWin32Window owner, string title, string initial)
        {
            IFileDialog dlg = null;
            try
            {
                dlg = (IFileDialog)new FileOpenDialogCoClass();
            }
            catch
            {
                dlg = null;
            }
            if (dlg == null) return PickOld(owner, title, initial);
            try
            {
                uint opts;
                dlg.GetOptions(out opts);
                dlg.SetOptions(opts | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR);
                dlg.SetTitle(title);
                if (!string.IsNullOrEmpty(initial) && Directory.Exists(initial))
                {
                    try
                    {
                        IShellItem item;
                        SHCreateItemFromParsingName(initial, IntPtr.Zero, typeof(IShellItem).GUID, out item);
                        dlg.SetFolder(item);
                    }
                    catch { }
                }
                int hr = dlg.Show(owner == null ? IntPtr.Zero : owner.Handle);
                if (hr != 0) return null;
                IShellItem res;
                dlg.GetResult(out res);
                string path;
                res.GetDisplayName(SIGDN_FILESYSPATH, out path);
                return path;
            }
            catch
            {
                return PickOld(owner, title, initial);
            }
            finally
            {
                try { Marshal.ReleaseComObject(dlg); } catch { }
            }
        }

        static string PickOld(IWin32Window owner, string title, string initial)
        {
            using (var fb = new FolderBrowserDialog { Description = title, ShowNewFolderButton = true })
            {
                if (!string.IsNullOrEmpty(initial) && Directory.Exists(initial)) fb.SelectedPath = initial;
                return fb.ShowDialog(owner) == DialogResult.OK ? fb.SelectedPath : null;
            }
        }
    }
}
