using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace FolderDupFinder
{
    /// <summary>文件夹里的一项（文件或子文件夹）。</summary>
    struct DirItem
    {
        public string Name;
        public FileAttributes Attr;
        public uint Tag;        // 重解析点的类型，普通文件为 0
        public long Size;
        public long MTime;      // 修改时间（FILETIME）

        public bool IsDir { get { return (Attr & FileAttributes.Directory) != 0; } }
        public bool IsHidden { get { return (Attr & (FileAttributes.Hidden | FileAttributes.System)) != 0; } }

        /// <summary>
        /// 是不是“指向别处”的链接（符号链接、目录联接、挂载点）。
        /// OneDrive 的文件和文件夹也带重解析点标记，但它们不是链接，要正常处理。
        /// </summary>
        public bool IsLink { get { return (Attr & FileAttributes.ReparsePoint) != 0 && (Tag & 0x20000000) != 0; } }

        /// <summary>内容只在云端、还没下载到本机。</summary>
        public bool IsCloudOnly { get { return (Attr & (FileAttributes.Offline | (FileAttributes)0x00400000)) != 0; } }
    }

    /// <summary>打开文件那一刻的“身份证”：大小、时间、物理文件编号。用来判断文件有没有变过、是不是同一个文件。</summary>
    struct FileStamp
    {
        public long Size;
        public long MTime;      // 修改时间
        public long CTime;      // NTFS 的“变更时间”，改内容、改时间、改名都会变，普通程序没法伪装
        public string Key;      // 卷序列号 + 文件编号；拿不到时为 null

        public bool SameAs(FileStamp o)
        {
            return Size == o.Size && MTime == o.MTime && CTime == o.CTime && Key == o.Key;
        }
    }

    /// <summary>
    /// 直接调用系统接口读写文件。路径统一加 \\?\ 前缀，这样超过 260 个字符的路径、
    /// 末尾带空格或点的名字都能处理，不依赖电脑上的设置。
    /// </summary>
    static class FileIo
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WIN32_FIND_DATA
        {
            public uint Attr;
            public uint CreateLow, CreateHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            public uint SizeHigh, SizeLow;
            public uint Reserved0, Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string ShortName;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct WIN32_FILE_ATTRIBUTE_DATA
        {
            public uint Attr;
            public uint CreateLow, CreateHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            public uint SizeHigh, SizeLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct FILE_BASIC_INFO { public long Creation, Access, Write, Change; public uint Attr; }

        [StructLayout(LayoutKind.Sequential)]
        struct FILE_ID_INFO { public ulong Volume, IdLow, IdHigh; }

        [StructLayout(LayoutKind.Sequential)]
        struct BY_HANDLE_FILE_INFORMATION
        {
            public uint Attr;
            public uint CreateLow, CreateHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            public uint Volume;
            public uint SizeHigh, SizeLow;
            public uint Links;
            public uint IndexHigh, IndexLow;
        }

        sealed class FindHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            FindHandle() : base(true) { }
            protected override bool ReleaseHandle() { return FindClose(handle); }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern FindHandle FindFirstFileExW(string name, int level, out WIN32_FIND_DATA data, int op, IntPtr filter, int flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool FindNextFileW(FindHandle h, out WIN32_FIND_DATA data);
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool FindClose(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool ReadFile(SafeFileHandle h, [Out] byte[] buffer, int count, out int read, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool SetFilePointerEx(SafeFileHandle h, long distance, IntPtr newPos, uint method);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetFileInformationByHandle(SafeFileHandle h, out BY_HANDLE_FILE_INFORMATION info);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int cls, out FILE_ID_INFO info, int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int cls, out FILE_BASIC_INFO info, int size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetFileAttributesExW(string name, int level, out WIN32_FILE_ATTRIBUTE_DATA data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool SetFileAttributesW(string name, uint attr);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool DeleteFileW(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool RemoveDirectoryW(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CreateDirectoryW(string name, IntPtr security);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, StringBuilder path, uint len, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetDiskFreeSpaceExW(string dir, out ulong freeForMe, out ulong total, out ulong free);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern uint GetDriveTypeW(string root);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetVolumeInformationW(string root, IntPtr name, int nameLen, IntPtr serial, IntPtr maxPart, IntPtr flags, StringBuilder fs, int fsLen);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] input, int inLen, byte[] output, int outLen, out int returned, IntPtr overlapped);

        delegate uint CopyProgress(long total, long done, long streamSize, long streamDone, uint stream, uint reason, IntPtr src, IntPtr dst, IntPtr data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool MoveFileWithProgressW(string from, string to, CopyProgress progress, IntPtr data, uint flags);

        const int ErrFileNotFound = 2, ErrPathNotFound = 3, ErrAccessDenied = 5, ErrNoMoreFiles = 18, ErrSharing = 32, ErrDirNotEmpty = 145, ErrAlreadyExists = 183, ErrAborted = 1235;
        const uint GenericRead = 0x80000000, ShareRead = 1, ShareWrite = 2, ShareDelete = 4, OpenExisting = 3;
        const uint FlagSequential = 0x08000000, FlagRandom = 0x10000000, FlagBackup = 0x02000000, FlagNoRecall = 0x00100000;

        // ---------------------------------------------------------------- 路径

        public static string Ext(string path)
        {
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)) return path;
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + path.Substring(2);
            return @"\\?\" + path;
        }

        public static string Join(string dir, string name)
        {
            return dir.EndsWith("\\", StringComparison.Ordinal) ? dir + name : dir + "\\" + name;
        }

        public static string ParentOf(string path)
        {
            int i = path.LastIndexOf('\\');
            return i < 0 ? path : path.Substring(0, i);
        }

        public static string NameOf(string path)
        {
            return path.Substring(path.LastIndexOf('\\') + 1);
        }

        /// <summary>解开 subst 盘符、目录联接、映射网络盘之后的真实位置；拿不到时返回 null。</summary>
        public static string RealPath(string dir)
        {
            using (var h = CreateFileW(Ext(dir), 0, ShareRead | ShareWrite | ShareDelete, IntPtr.Zero, OpenExisting, FlagBackup, IntPtr.Zero))
            {
                if (h.IsInvalid) return null;
                foreach (uint kind in new uint[] { 1, 0 })      // 1 = 卷 GUID 形式（本机硬盘），0 = 普通形式（网络位置）
                {
                    var sb = new StringBuilder(1024);
                    uint n = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, kind);
                    if (n > sb.Capacity) { sb = new StringBuilder((int)n + 1); n = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, kind); }
                    if (n > 0 && n < sb.Capacity) return sb.ToString();
                }
                return null;
            }
        }

        /// <summary>常见的错误用自己的说法，这样不管 Windows 是什么语言，都和界面一致。</summary>
        public static string Message(int error)
        {
            switch (error)
            {
                case 2: case 3: return L.T("it was not found", "找不到它");
                case 5: return L.T("access denied", "没有权限");
                case 19: return L.T("the disk is write-protected", "硬盘是只读的");
                case 21: return L.T("the disk is not ready", "硬盘没有准备好");
                case 32: case 33: return L.T("in use by another program", "正在被别的程序使用");
                case 39: case 112: return L.T("the disk is full", "硬盘空间不够了");
                case 53: case 59: case 64: case 67: return L.T("the network location is unavailable", "网络位置连不上");
                case 206: return L.T("the path is too long", "路径太长");
            }
            string m = new Win32Exception(error).Message;
            return string.IsNullOrEmpty(m) ? L.T("error code ", "错误代码 ") + error : m.TrimEnd('。', '.', ' ');
        }

        static IOException Fail(int error) { return new FileError(() => Message(error), unchecked((int)0x80070000) | error); }
        static IOException Fail() { return Fail(Marshal.GetLastWin32Error()); }

        // ---------------------------------------------------------------- 列文件夹

        /// <summary>列出一个文件夹里的所有东西（不含子文件夹里面的）。读不了时抛出 IOException。</summary>
        public static List<DirItem> List(string dir)
        {
            var list = new List<DirItem>();
            WIN32_FIND_DATA d;
            // 1 = 不要短文件名；2 = 一次多取一些，两者都是为了快
            using (var h = FindFirstFileExW(Join(Ext(dir), "*"), 1, out d, 0, IntPtr.Zero, 2))
            {
                if (h.IsInvalid)
                {
                    int e = Marshal.GetLastWin32Error();
                    if (e == ErrFileNotFound) return list;      // 空的盘根目录
                    throw Fail(e);
                }
                do
                {
                    if (d.Name == "." || d.Name == "..") continue;
                    list.Add(new DirItem
                    {
                        Name = d.Name,
                        Attr = (FileAttributes)d.Attr,
                        Tag = (d.Attr & (uint)FileAttributes.ReparsePoint) != 0 ? d.Reserved0 : 0,
                        Size = ((long)d.SizeHigh << 32) | d.SizeLow,
                        MTime = ((long)d.WriteHigh << 32) | d.WriteLow
                    });
                }
                while (FindNextFileW(h, out d));
                int err = Marshal.GetLastWin32Error();
                if (err != ErrNoMoreFiles) throw Fail(err);
            }
            return list;
        }

        // ---------------------------------------------------------------- 读文件

        /// <summary>打开文件准备读。random = 只零星读几处；false = 从头读到尾。</summary>
        public static SafeFileHandle OpenRead(string path, bool random)
        {
            var h = CreateFileW(Ext(path), GenericRead, ShareRead | ShareWrite | ShareDelete, IntPtr.Zero, OpenExisting,
                (random ? FlagRandom : FlagSequential) | FlagNoRecall, IntPtr.Zero);
            if (h.IsInvalid) { int e = Marshal.GetLastWin32Error(); h.Dispose(); throw Fail(e); }
            return h;
        }

        /// <summary>
        /// 打开一个文件并“按住”它：在句柄关闭之前，任何程序（包括我们自己）都删不掉、也移不走这个物理文件。
        /// </summary>
        public static SafeFileHandle Hold(string path)
        {
            var h = CreateFileW(Ext(path), GenericRead, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, FlagNoRecall, IntPtr.Zero);
            if (h.IsInvalid) { int e = Marshal.GetLastWin32Error(); h.Dispose(); throw Fail(e); }
            return h;
        }

        public static int Read(SafeFileHandle h, byte[] buffer, int count)
        {
            int n;
            if (!ReadFile(h, buffer, count, out n, IntPtr.Zero)) throw Fail();
            return n;
        }

        /// <summary>从指定位置读满 count 字节（除非到了文件末尾）。</summary>
        public static int ReadAt(SafeFileHandle h, long offset, byte[] buffer, int count)
        {
            if (!SetFilePointerEx(h, offset, IntPtr.Zero, 0)) throw Fail();
            int n = Read(h, buffer, count);
            while (n > 0 && n < count)      // 普通文件一次就能读满；个别网络位置可能分几次返回
            {
                var rest = new byte[count - n];
                int m = Read(h, rest, rest.Length);
                if (m <= 0) break;
                Buffer.BlockCopy(rest, 0, buffer, n, m);
                n += m;
            }
            return n;
        }

        public static FileStamp GetStamp(SafeFileHandle h)
        {
            BY_HANDLE_FILE_INFORMATION b;
            if (!GetFileInformationByHandle(h, out b)) throw Fail();
            var s = new FileStamp
            {
                Size = ((long)b.SizeHigh << 32) | b.SizeLow,
                MTime = ((long)b.WriteHigh << 32) | b.WriteLow
            };
            FILE_BASIC_INFO basic;
            if (GetFileInformationByHandleEx(h, 0, out basic, Marshal.SizeOf(typeof(FILE_BASIC_INFO)))) s.CTime = basic.Change;
            FILE_ID_INFO id;
            if (GetFileInformationByHandleEx(h, 18, out id, Marshal.SizeOf(typeof(FILE_ID_INFO))) && IsRealId(id.IdLow, id.IdHigh))
                s.Key = "x" + id.Volume.ToString("x") + ":" + id.IdHigh.ToString("x") + ":" + id.IdLow.ToString("x");
            else
            {
                ulong index = ((ulong)b.IndexHigh << 32) | b.IndexLow;
                if (IsRealId(index, 0)) s.Key = "i" + b.Volume.ToString("x") + ":" + index.ToString("x");
            }
            return s;
        }

        // 有些网络位置不支持文件编号，会返回全 0 或全 1，不能当真
        static bool IsRealId(ulong low, ulong high)
        {
            return !(low == 0 && high == 0) && low != ulong.MaxValue;
        }

        // ---------------------------------------------------------------- 查询 / 删除 / 移动

        public static bool TryGetInfo(string path, out long size, out long mtime, out FileAttributes attr)
        {
            WIN32_FILE_ATTRIBUTE_DATA d;
            if (!GetFileAttributesExW(Ext(path), 0, out d)) { size = 0; mtime = 0; attr = 0; return false; }
            size = ((long)d.SizeHigh << 32) | d.SizeLow;
            mtime = ((long)d.WriteHigh << 32) | d.WriteLow;
            attr = (FileAttributes)d.Attr;
            return true;
        }

        public static bool FileExists(string path)
        {
            long s, m; FileAttributes a;
            return TryGetInfo(path, out s, out m, out a) && (a & FileAttributes.Directory) == 0;
        }

        public static bool DirExists(string path)
        {
            long s, m; FileAttributes a;
            return TryGetInfo(path, out s, out m, out a) && (a & FileAttributes.Directory) != 0;
        }

        public static bool AnyExists(string path)
        {
            long s, m; FileAttributes a;
            return TryGetInfo(path, out s, out m, out a);
        }

        /// <summary>
        /// 确认文件已经不在了。只有系统明确回答“找不到”才算；
        /// 没有权限、网络断开之类的情况不能当成“已经删掉”。
        /// </summary>
        public static bool IsGone(string path)
        {
            long s, m; FileAttributes a;
            if (TryGetInfo(path, out s, out m, out a)) return false;
            int e = Marshal.GetLastWin32Error();
            if (e == ErrFileNotFound) return true;
            if (e != ErrPathNotFound) return false;
            // “路径不存在”有两种：文件夹被删了，或者整个 U 盘被拔了。后一种不能算。
            string p = path;
            while (true)
            {
                string up = ParentOf(p);
                if (up == p || up.Length < 2) return false;
                if (up.Length == 2 && up[1] == ':') return DirExists(up + "\\");
                if (DirExists(up)) return true;
                p = up;
            }
        }

        /// <summary>永久删除一个文件（不进回收站）。成功返回 null，失败返回原因。</summary>
        public static string DeleteForever(string path)
        {
            long s, m; FileAttributes attr;
            bool ro = TryGetInfo(path, out s, out m, out attr) && (attr & FileAttributes.ReadOnly) != 0;
            if (ro) SetFileAttributesW(Ext(path), (uint)(attr & ~FileAttributes.ReadOnly));
            if (DeleteFileW(Ext(path))) return null;
            int e = Marshal.GetLastWin32Error();
            if (ro) SetFileAttributesW(Ext(path), (uint)attr);
            return Message(e);
        }

        /// <summary>
        /// 删除一个空文件夹。用的是只能删空文件夹的系统接口：里面只要还有任何东西就会失败，不可能误删文件。
        /// 成功返回 null，失败返回原因。
        /// </summary>
        public static string RemoveEmptyDir(string path)
        {
            string p = Ext(path);
            long s, m; FileAttributes attr;
            bool ro = TryGetInfo(path, out s, out m, out attr) && (attr & FileAttributes.ReadOnly) != 0;
            if (ro) SetFileAttributesW(p, (uint)(attr & ~FileAttributes.ReadOnly));
            int e = 0;
            foreach (int wait in new[] { 20, 50, 100, 0 })
            {
                if (RemoveDirectoryW(p)) return null;
                e = Marshal.GetLastWin32Error();
                // 刚删掉的文件可能还有别的程序（杀毒、索引）开着，等一下再试
                if (wait == 0 || (e != ErrDirNotEmpty && e != ErrSharing && e != ErrAccessDenied)) break;
                System.Threading.Thread.Sleep(wait);
            }
            if (ro) SetFileAttributesW(p, (uint)attr);
            return e == ErrDirNotEmpty ? L.T("it is not empty", "里面还有东西") : Message(e);
        }

        public static void CreateDirs(string dir)
        {
            if (DirExists(dir)) return;
            string parent = ParentOf(dir);
            if (parent.Length > 2 && parent != dir) CreateDirs(parent);
            if (!CreateDirectoryW(Ext(dir), IntPtr.Zero))
            {
                int e = Marshal.GetLastWin32Error();
                if (e != ErrAlreadyExists) throw Fail(e);
            }
        }

        /// <summary>移动文件，跨硬盘时会先复制再删除。progress(已完成字节) 返回 false 表示取消。</summary>
        /// <returns>true = 完成；false = 中途取消（原文件不动）。</returns>
        public static bool Move(string from, string to, Func<long, bool> progress)
        {
            bool canceled = false;
            CopyProgress cb = delegate(long total, long done, long ss, long sd, uint stream, uint reason, IntPtr a, IntPtr b, IntPtr data)
            {
                if (progress == null || progress(done)) return 0;
                canceled = true;
                return 1;
            };
            bool ok = MoveFileWithProgressW(Ext(from), Ext(to), cb, IntPtr.Zero, 2 | 8);
            int e = Marshal.GetLastWin32Error();
            GC.KeepAlive(cb);
            if (ok)
            {
                if (!FileExists(from)) return true;
                // 跨硬盘是先复制、再删原文件。原文件删不掉时（比如它是正在运行的程序），系统照样返回成功。
                // 原文件还在，就撤掉刚复制过去的那一份，当作没移成
                DeleteForever(to);
                throw new FileError(() => L.T("it is in use and can't be moved", "它正在使用中，移不走"));
            }
            if (canceled || e == ErrAborted) return false;
            throw Fail(e);
        }

        /// <summary>所在硬盘的剩余空间和总容量；拿不到时返回 false。</summary>
        public static bool TryGetSpace(string dir, out long free, out long total)
        {
            ulong mine, all, f;
            string d = dir.EndsWith("\\", StringComparison.Ordinal) ? dir : dir + "\\";
            bool ok = GetDiskFreeSpaceExW(Ext(d), out mine, out all, out f);
            free = ok ? (long)Math.Min(mine, long.MaxValue) : 0;
            total = ok ? (long)Math.Min(all, long.MaxValue) : 0;
            return ok;
        }

        /// <summary>是不是固定在电脑上的硬盘（包括移动硬盘；U 盘、光盘、网络位置都不算）。</summary>
        public static bool IsFixed(string volume)
        {
            return GetDriveTypeW(volume.EndsWith("\\", StringComparison.Ordinal) ? volume : volume + "\\") == 3;
        }

        /// <summary>
        /// 这个卷会不会如实记录“变更时间”。NTFS 和 ReFS 会；U 盘常用的 FAT32、exFAT 不会，
        /// 在那上面有些软件能改了内容而不留痕迹，所以不能沿用以前算好的指纹。
        /// </summary>
        public static bool KeepsChangeTime(string volume)
        {
            var fs = new StringBuilder(64);
            string root = volume.EndsWith("\\", StringComparison.Ordinal) ? volume : volume + "\\";
            if (!GetVolumeInformationW(root, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, fs, fs.Capacity)) return false;
            string name = fs.ToString();
            return name.Equals("NTFS", StringComparison.OrdinalIgnoreCase) || name.Equals("ReFS", StringComparison.OrdinalIgnoreCase);
        }

        // ---------------------------------------------------------------- 硬盘

        /// <summary>物理硬盘的编号；拿不到返回 -1。只查询，不需要管理员权限。</summary>
        public static int DiskNumber(string volume)
        {
            using (var h = CreateFileW(volume, 0, ShareRead | ShareWrite | ShareDelete, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return -1;
                var o = new byte[12];
                int n;
                return DeviceIoControl(h, 0x2D1080, null, 0, o, o.Length, out n, IntPtr.Zero) && n >= 8 ? BitConverter.ToInt32(o, 4) : -1;
            }
        }

        /// <summary>property 7 = 有没有寻道延迟（机械硬盘有），8 = 支不支持 TRIM。返回 null 表示硬盘没有回答。</summary>
        public static bool? DiskProperty(string volume, byte property)
        {
            using (var h = CreateFileW(volume, 0, ShareRead | ShareWrite | ShareDelete, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return null;
                var q = new byte[12];
                q[0] = property;
                var r = new byte[12];
                int n;
                if (!DeviceIoControl(h, 0x2D1400, q, q.Length, r, r.Length, out n, IntPtr.Zero) || n < 9) return null;
                return r[8] != 0;
            }
        }
    }

    public enum DiskKind { Ssd, Hdd, Network, Unknown }

    /// <summary>文件夹在哪块硬盘上、是固态还是机械。决定同时读几个文件最快。</summary>
    public sealed class DiskInfo
    {
        public readonly string Key;     // 同一块物理硬盘的 Key 相同
        public readonly DiskKind Kind;
        public readonly bool KeepsChangeTime;

        public DiskInfo(string key, DiskKind kind, bool keepsChangeTime) { Key = key; Kind = kind; KeepsChangeTime = keepsChangeTime; }

        public bool IsSsd { get { return Kind == DiskKind.Ssd; } }

        public static DiskInfo Detect(string dir)
        {
            try
            {
                string real = FileIo.RealPath(dir) ?? dir;
                string vol = VolumeOf(real);
                if (vol != null)
                {
                    int no = FileIo.DiskNumber(vol);
                    bool? seek = FileIo.DiskProperty(vol, 7);
                    var kind = seek == false ? DiskKind.Ssd
                             : seek == true ? DiskKind.Hdd
                             : FileIo.DiskProperty(vol, 8) == true ? DiskKind.Ssd : DiskKind.Unknown;
                    return new DiskInfo(no >= 0 ? "disk" + no : vol, kind, FileIo.KeepsChangeTime(vol));
                }
                string p = real.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? real.Substring(8) : real.TrimStart('\\');
                var parts = p.Split('\\');
                string share = parts.Length > 1 ? parts[0] + "\\" + parts[1] : p;
                return new DiskInfo("net:" + share.ToLowerInvariant(), DiskKind.Network, FileIo.KeepsChangeTime("\\\\" + share));
            }
            catch { return new DiskInfo("?" + dir, DiskKind.Unknown, false); }
        }

        /// <summary>从真实路径里取出 \\?\Volume{...}；网络位置返回 null。</summary>
        public static string VolumeOf(string real)
        {
            if (real == null || !real.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)) return null;
            int i = real.IndexOf('}');
            return i < 0 ? null : real.Substring(0, i + 1);
        }
    }

    /// <summary>
    /// 某个位置的回收站情况。
    /// 实测发现：一批文件的总大小超过回收站容量时，Windows 会把整批都永久删除，
    /// 而且接口事先还说“能进回收站”。所以容量必须自己先核对。
    /// </summary>
    sealed class BinInfo
    {
        public bool Available;
        public long Capacity;       // 字节
        public string Volume;       // 属于哪个卷；A 和 B 在同一个盘上时是同一个回收站

        public static BinInfo ForDir(string dir)
        {
            var none = new BinInfo();
            try
            {
                string vol = DiskInfo.VolumeOf(FileIo.RealPath(dir));
                if (vol == null || !FileIo.IsFixed(vol)) return none;           // 网络位置、U 盘、光盘没有回收站
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer"))
                    if (k != null && Convert.ToInt32(k.GetValue("NoRecycleFiles", 0)) != 0) return none;
                string guid = vol.Substring(vol.IndexOf('{'));
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + guid))
                {
                    if (k != null && Convert.ToInt32(k.GetValue("NukeOnDelete", 0)) != 0) return none;     // 用户设置了“不移到回收站”
                    object cap = k == null ? null : k.GetValue("MaxCapacity");
                    if (cap != null) return new BinInfo { Available = true, Volume = vol, Capacity = Convert.ToInt64(cap) << 20 };
                }
                // 还没有记录时，按 Windows 的默认规则算：40 GB 以内取 10%，超出部分取 5%
                long free, total, first = 40L << 30;
                if (!FileIo.TryGetSpace(vol, out free, out total)) return none;
                return new BinInfo { Available = true, Volume = vol, Capacity = total <= first ? total / 10 : (4L << 30) + (total - first) / 20 };
            }
            catch { return none; }
        }
    }
}
