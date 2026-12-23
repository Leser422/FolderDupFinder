using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace FolderDupFinder
{
    public enum Side { A = 0, B = 1 }

    /// <summary>扫描到的一个文件夹。记着里面还有多少东西，用来判断它是不是空的。</summary>
    public sealed class FolderNode
    {
        public readonly Side Side;
        public readonly FolderNode Parent;      // 根目录为 null
        public readonly string Path;
        public readonly string RelDir;          // 相对 A/B 根目录的路径（根目录为 ""）
        public readonly List<FolderNode> Children = new List<FolderNode>(0);
        public int Junk;                        // Thumbs.db、desktop.ini 这类系统自动生成的小文件个数
        public bool Removed;

        int items;                              // 直接放在里面的东西：文件、链接、没进去看的隐藏文件夹……（不算 Junk）
        int busyChildren;                       // 里面还有东西的子文件夹个数
        internal List<FileEntry> Files;         // 只在扫描时临时用

        public FolderNode(Side side, FolderNode parent, string path, string relDir)
        {
            Side = side; Parent = parent; Path = path; RelDir = relDir;
        }

        public bool IsRoot { get { return Parent == null; } }

        /// <summary>里面（包括所有子文件夹）一个文件都没有。</summary>
        public bool IsEmpty { get { return items == 0 && busyChildren == 0; } }

        internal int Load { get { return items + busyChildren; } }

        /// <summary>扫描时调用：里面又多了一样东西。</summary>
        internal void AddItem() { items++; }

        /// <summary>全部扫描完后，从最里层往外调用一遍。</summary>
        internal void TellParent()
        {
            if (Parent != null && !IsEmpty) Parent.busyChildren++;
        }

        public void TakeItem()
        {
            items--;
            if (IsEmpty && Parent != null) Parent.ChildEmptied();
        }

        void ChildEmptied()
        {
            busyChildren--;
            if (IsEmpty && Parent != null) Parent.ChildEmptied();
        }

        /// <summary>自己和下面所有子文件夹（已经删掉的不算）。</summary>
        public IEnumerable<FolderNode> SelfAndBelow()
        {
            var stack = new Stack<FolderNode>();
            stack.Push(this);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (n.Removed) continue;
                yield return n;
                foreach (var c in n.Children) stack.Push(c);
            }
        }
    }

    /// <summary>扫描到的一个文件。</summary>
    public sealed class FileEntry
    {
        public Side Side;
        public FolderNode Folder;
        public string Name;
        public long Size;
        public long MTime;          // 修改时间（FILETIME）
        public string QuickHash;    // 文件几处抽样的指纹
        public string FullHash;     // 整个文件的 SHA-256
        public string FileKey;      // 卷序列号 + 文件编号，用来识别“同一个物理文件”
        public DupGroup Group;
        public bool Checked;
        public bool Removed;
        public bool Failed;
        public byte SameName;       // 另一边有没有同名但内容不同的文件：0 没有，1 在相同位置，2 在别的位置

        public string Note
        {
            get
            {
                string other = Side == Side.A ? "B" : "A";
                return SameName == 1 ? L.F("Same name and place in {0}, but different content", "{0} 中相同位置有同名文件，但内容不同", other)
                     : SameName == 2 ? L.F("Same name elsewhere in {0}, but different content", "{0} 中别的位置有同名文件，但内容不同", other) : "";
            }
        }


        public string RelDir { get { return Folder.RelDir; } }
        public string FullPath { get { return FileIo.Join(Folder.Path, Name); } }
        public string RelPath { get { return RelDir.Length == 0 ? Name : RelDir + "\\" + Name; } }
        public string SideText { get { return Side == Side.A ? "A" : "B"; } }

        public DateTime Modified
        {
            get
            {
                try { return DateTime.FromFileTime(MTime); }
                catch (ArgumentOutOfRangeException) { return DateTime.MinValue; }
            }
        }

        /// <summary>大小和修改时间和对比时一样，说明没被动过。</summary>
        public bool IsUnchanged()
        {
            long size, mtime; FileAttributes attr;
            return FileIo.TryGetInfo(FullPath, out size, out mtime, out attr)
                && (attr & FileAttributes.Directory) == 0 && size == Size && mtime == MTime;
        }
    }

    /// <summary>一组内容完全相同的文件。</summary>
    public sealed class DupGroup
    {
        public int Id;
        public long Size;
        public string Hash;
        public List<FileEntry> Files = new List<FileEntry>();
        public bool HasA;
        public bool HasB;
        public bool AllSameName;

        /// <summary>每组只留一份时可以腾出的空间。</summary>
        public long Wasted { get { return Files.Count > 1 ? Size * (Files.Count - 1) : 0; } }

        public void Refresh()
        {
            HasA = false; HasB = false; AllSameName = true;
            foreach (var f in Files)
            {
                if (f.Side == Side.A) HasA = true; else HasB = true;
                if (!string.Equals(f.Name, Files[0].Name, StringComparison.OrdinalIgnoreCase)) AllSameName = false;
            }
        }
    }

    public sealed class ScanOptions
    {
        public string RootA;
        public string RootB;              // 为空 = 只在 A 内部查重
        public bool Recursive = true;
        public bool IncludeWithin;        // 同一文件夹内部的重复也列出来
        public bool IgnoreEmpty = true;
        public bool SkipHidden = true;
        public int Threads;               // 0 = 按硬盘类型自动决定

        public bool SingleFolder { get { return string.IsNullOrEmpty(RootB); } }
        public bool Within { get { return IncludeWithin || SingleFolder; } }
    }

    public sealed class SkipEntry
    {
        public string Side;
        public string Path;
        public Func<string> Why;            // 显示时才取文字，切换语言后也会跟着变
        public string Reason { get { return Why(); } }
    }

    public sealed class ScanResult
    {
        public ScanOptions Options;
        public List<FileEntry> FilesA = new List<FileEntry>();
        public List<FileEntry> FilesB = new List<FileEntry>();
        public List<FolderNode> Folders = new List<FolderNode>();     // A、B 里的所有子文件夹（不含根目录）
        public FolderNode TopA, TopB;
        public List<DupGroup> Groups = new List<DupGroup>();
        public List<SkipEntry> Skipped = new List<SkipEntry>();
        public TimeSpan Elapsed;
        public int AliasCount;
        public int HiddenCount;          // 按设置没有参与对比的隐藏/系统项目
        public long BytesRead;           // 实际从硬盘读了多少
        public long Reused;              // 有多少个文件直接用了之前算好的指纹
        public bool Handled;             // 对比之后已经删掉或移走过重复的文件

        /// <summary>这些文件能不能算作一组“重复”。</summary>
        public bool Qualifies(IList<FileEntry> files)
        {
            if (files.Count < 2) return false;
            if (Options.Within) return true;
            bool a = false, b = false;
            foreach (var f in files)
            {
                if (f.Side == Side.A) a = true; else b = true;
                if (a && b) return true;
            }
            return false;
        }

        /// <summary>在另一个文件夹里找不到内容相同副本的文件。</summary>
        public List<FileEntry> GetOnly(Side side)
        {
            var list = new List<FileEntry>();
            if (Options.SingleFolder) return list;
            foreach (var f in side == Side.A ? FilesA : FilesB)
            {
                if (f.Removed || f.Failed) continue;
                if (Options.IgnoreEmpty && f.Size == 0) continue;
                var g = f.Group;
                if (g != null && (side == Side.A ? g.HasB : g.HasA)) continue;
                list.Add(f);
            }
            return list;
        }

        /// <summary>现在的空文件夹。空文件夹套空文件夹时只列最外层的。</summary>
        public List<FolderNode> GetEmptyFolders()
        {
            var list = Folders.Where(n => n.IsEmpty && !n.Removed && (n.Parent.IsRoot || !n.Parent.IsEmpty)).ToList();
            list.Sort(ByFolder);
            return list;
        }

        /// <summary>如果把这些文件都拿走，哪些文件夹会因此变空（只列最外层的）。</summary>
        public List<FolderNode> PredictEmptied(IEnumerable<FileEntry> files)
        {
            var left = new Dictionary<FolderNode, int>();
            var emptied = new HashSet<FolderNode>();
            foreach (var f in files)
            {
                if (EmptyFolders.IsJunk(f.Name)) continue;
                for (var n = f.Folder; !n.IsRoot; n = n.Parent)
                {
                    int c;
                    if (!left.TryGetValue(n, out c)) c = n.Load;
                    left[n] = --c;
                    if (c > 0) break;
                    emptied.Add(n);
                }
            }
            var list = emptied.Where(n => !emptied.Contains(n.Parent)).ToList();
            list.Sort(ByFolder);
            return list;
        }

        /// <summary>
        /// 这些文件已经不在了：更新文件夹里的计数，返回因此变空的文件夹（只列最外层的）。
        /// </summary>
        public List<FolderNode> MarkRemoved(IEnumerable<FileEntry> files)
        {
            var touched = new HashSet<FolderNode>();
            foreach (var f in files)
            {
                if (f.Removed) continue;
                f.Removed = true;
                f.Checked = false;
                if (EmptyFolders.IsJunk(f.Name)) f.Folder.Junk--; else f.Folder.TakeItem();
                touched.Add(f.Folder);
            }
            var tops = new HashSet<FolderNode>();
            foreach (var t in touched)
            {
                if (t.IsRoot || !t.IsEmpty) continue;
                var n = t;
                while (!n.Parent.IsRoot && n.Parent.IsEmpty) n = n.Parent;
                tops.Add(n);
            }
            var list = tops.ToList();
            list.Sort(ByFolder);
            return list;
        }

        public void ComputeNotes()
        {
            if (Options.SingleFolder) return;
            NotesFor(FilesA, FilesB);
            NotesFor(FilesB, FilesA);
        }

        void NotesFor(List<FileEntry> mine, List<FileEntry> other)
        {
            var byRel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var byName = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in other)
            {
                if (f.Removed || f.Failed) continue;
                if (Options.IgnoreEmpty && f.Size == 0) continue;
                byRel.Add(f.RelPath);
                byName.Add(f.Name);
            }
            foreach (var f in mine)
            {
                if (byRel.Contains(f.RelPath)) f.SameName = 1;
                else if (byName.Contains(f.Name)) f.SameName = 2;
                else f.SameName = 0;
            }
        }

        /// <summary>删除/移动之后，把已经处理掉的文件从结果里拿掉。</summary>
        public void ApplyRemovals()
        {
            foreach (var g in Groups)
            {
                if (g.Files.RemoveAll(f => f.Removed) == 0) continue;
                g.Refresh();
                if (Qualifies(g.Files)) continue;
                foreach (var f in g.Files) { f.Group = null; f.Checked = false; }
                g.Files.Clear();
            }
            if (Groups.RemoveAll(g => g.Files.Count == 0) > 0) Handled = true;
            FilesA.RemoveAll(f => f.Removed);
            FilesB.RemoveAll(f => f.Removed);
            Folders.RemoveAll(n => n.Removed);
            ComputeNotes();
        }

        static int ByFolder(FolderNode x, FolderNode y)
        {
            int c = x.Side.CompareTo(y.Side);
            return c != 0 ? c : string.Compare(x.RelDir, y.RelDir, StringComparison.CurrentCultureIgnoreCase);
        }
    }

    /// <summary>扫描进度（后台线程写，界面线程读）。</summary>
    public sealed class ScanProgress
    {
        public volatile int Stage;          // 1 列文件  2 快速比对  3 完整校验
        public long Found;
        public long Total;                  // 第 2 步是文件数，第 3 步是字节数
        public long Done;
        public long FilesTotal;
        public long FilesDone;
        public long WorkTotal;              // 用来估算剩余时间：字节数 + 每个文件的固定开销
        public long WorkDone;
        public volatile object CurrentItem; // 正在处理的文件或文件夹
        readonly Stopwatch watch = new Stopwatch();

        public void Begin(int stage, long total, long filesTotal, long workTotal)
        {
            Interlocked.Exchange(ref Total, total);
            Interlocked.Exchange(ref Done, 0);
            Interlocked.Exchange(ref FilesTotal, filesTotal);
            Interlocked.Exchange(ref FilesDone, 0);
            Interlocked.Exchange(ref WorkTotal, workTotal);
            Interlocked.Exchange(ref WorkDone, 0);
            lock (watch) watch.Restart();
            Stage = stage;
        }

        public string Current
        {
            get
            {
                object o = CurrentItem;
                var f = o as FileEntry;
                return f != null ? f.FullPath : (o as string) ?? "";
            }
        }

        public double StageSeconds { get { lock (watch) return watch.Elapsed.TotalSeconds; } }
    }

    /// <summary>
    /// 记住这次运行期间算过的指纹：再次对比时，没变过的文件不用重新读。
    /// 只放在内存里，关掉程序就没了。文件的大小、修改时间、变更时间、文件编号有一样变了就作废。
    /// </summary>
    public sealed class HashCache
    {
        sealed class Item
        {
            public FileStamp Stamp;
            public string Quick, Full;
        }

        readonly ConcurrentDictionary<string, Item> map = new ConcurrentDictionary<string, Item>(StringComparer.Ordinal);

        internal string Get(string path, FileStamp stamp, bool full)
        {
            Item it;
            if (!map.TryGetValue(path, out it) || !it.Stamp.SameAs(stamp)) return null;
            return full ? it.Full : it.Quick;
        }

        internal void Set(string path, FileStamp stamp, string quick, string full)
        {
            Item old;
            var it = new Item { Stamp = stamp, Quick = quick, Full = full };
            if (map.TryGetValue(path, out old) && old.Stamp.SameAs(stamp))
            {
                if (it.Quick == null) it.Quick = old.Quick;
                if (it.Full == null) it.Full = old.Full;
            }
            map[path] = it;
        }

        internal void TrimIfHuge() { if (map.Count > 500000) map.Clear(); }
    }

    sealed class HashContext : IDisposable
    {
        public readonly byte[] Buffer = new byte[1024 * 1024];
        public readonly HashAlgorithm Sha;

        public HashContext()
        {
            try { Sha = new SHA256Cng(); }
            catch { Sha = SHA256.Create(); }
        }

        public void Dispose() { Sha.Dispose(); }
    }

    /// <summary>
    /// 查重核心：
    /// 1) 列出所有文件；2) 只有大小相同的文件才可能内容相同；
    /// 3) 较大的文件先抽样比较，快速排除；4) 剩下的计算完整 SHA-256 确认。
    /// 每块硬盘单独排队：固态硬盘同时读很多个，机械硬盘一次只读一个大文件，不同硬盘互不等待。
    /// </summary>
    public sealed class DupScanner
    {
        public const int QuickChunk = 64 * 1024;
        public const long QuickThreshold = 256 * 1024;       // 大于这个大小的文件先抽样
        public const long PairDirect = 8L * 1024 * 1024;     // 只有两个候选、又不太大：多半就是相同的，直接完整校验
        public const long MoreSamples = 64L * 1024 * 1024;   // 很大的文件中间再多取三处
        public const long SmallOnHdd = 1024 * 1024;          // 机械硬盘上，这么小的文件可以几个一起读

        static readonly HashSet<string> SystemDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "$RECYCLE.BIN", "RECYCLER", "System Volume Information" };

        readonly ScanOptions opt;
        readonly ScanProgress prog;
        readonly CancellationToken ct;
        readonly HashCache cache;
        readonly ScanResult res;
        readonly object skipLock = new object();
        DiskInfo diskA, diskB;

        public DupScanner(ScanOptions options, ScanProgress progress, CancellationToken token)
            : this(options, progress, token, null) { }

        public DupScanner(ScanOptions options, ScanProgress progress, CancellationToken token, HashCache hashCache)
        {
            opt = options;
            prog = progress ?? new ScanProgress();
            ct = token;
            cache = hashCache ?? new HashCache();
            res = new ScanResult { Options = options };
        }

        public ScanResult Run()
        {
            var sw = Stopwatch.StartNew();
            ct.ThrowIfCancellationRequested();
            cache.TrimIfHuge();
            diskA = DiskInfo.Detect(opt.RootA);
            diskB = opt.SingleFolder ? diskA : DiskInfo.Detect(opt.RootB);

            // 第 1 步：列出文件。两边不在同一块机械硬盘上时，同时进行
            prog.Begin(1, 0, 0, 0);
            res.TopA = new FolderNode(Side.A, null, opt.RootA, "");
            var listers = new List<Action>(Listers(res.TopA, diskA));
            if (!opt.SingleFolder)
            {
                res.TopB = new FolderNode(Side.B, null, opt.RootB, "");
                var more = Listers(res.TopB, diskB);
                if (diskA.Key != diskB.Key || diskA.IsSsd) listers.AddRange(more);
                else { RunThreads(listers); listers = more; }
            }
            RunThreads(listers);
            ct.ThrowIfCancellationRequested();
            Collect(res.TopA, res.FilesA);
            if (res.TopB != null) Collect(res.TopB, res.FilesB);

            // 只有大小相同的文件才需要进一步比较
            var all = new List<FileEntry>(res.FilesA.Count + res.FilesB.Count);
            foreach (var f in res.FilesA) if (f.Size > 0 || !opt.IgnoreEmpty) all.Add(f);
            foreach (var f in res.FilesB) if (f.Size > 0 || !opt.IgnoreEmpty) all.Add(f);
            all.Sort((x, y) => x.Size.CompareTo(y.Size));
            var quick = new List<FileEntry>();
            var full = new List<FileEntry>();
            foreach (var l in Runs(all, (x, y) => x.Size == y.Size))
            {
                if (!res.Qualifies(l)) continue;
                long size = l[0].Size;
                bool direct = size <= QuickThreshold || (l.Count == 2 && size <= PairDirect);
                (direct ? full : quick).AddRange(l);
            }

            // 第 2 步：较大的文件先抽样比较
            prog.Begin(2, quick.Count, quick.Count, quick.Count);
            RunOnDisks(quick, true, QuickHashFile);
            quick.RemoveAll(f => f.Failed);
            quick.Sort((x, y) => { int c = x.Size.CompareTo(y.Size); return c != 0 ? c : string.CompareOrdinal(x.QuickHash, y.QuickHash); });
            foreach (var l in Runs(quick, (x, y) => x.Size == y.Size && x.QuickHash == y.QuickHash))
                if (res.Qualifies(l)) full.AddRange(l);

            // 第 3 步：完整 SHA-256
            long bytes = 0, work = 0;
            foreach (var f in full) { bytes += f.Size; work += WorkOf(f); }
            prog.Begin(3, bytes, full.Count, work);
            RunOnDisks(full, false, FullHashFile);
            full.RemoveAll(f => f.Failed);
            full.Sort((x, y) => { int c = x.Size.CompareTo(y.Size); return c != 0 ? c : string.CompareOrdinal(x.FullHash, y.FullHash); });

            foreach (var l in Runs(full, (x, y) => x.Size == y.Size && x.FullHash == y.FullHash))
            {
                l.Sort(GroupOrder);
                var files = RemoveAliases(l);
                if (!res.Qualifies(files)) continue;
                var g = new DupGroup { Size = files[0].Size, Hash = files[0].FullHash, Files = files };
                g.Refresh();
                foreach (var f in files) f.Group = g;
                res.Groups.Add(g);
            }
            res.Groups.Sort(delegate(DupGroup x, DupGroup y)
            {
                int c = y.Wasted.CompareTo(x.Wasted);
                if (c != 0) return c;
                c = y.Size.CompareTo(x.Size);
                if (c != 0) return c;
                c = string.Compare(x.Files[0].Name, y.Files[0].Name, StringComparison.CurrentCultureIgnoreCase);
                return c != 0 ? c : string.CompareOrdinal(x.Hash, y.Hash);
            });
            for (int i = 0; i < res.Groups.Count; i++) res.Groups[i].Id = i + 1;
            res.Skipped.Sort((x, y) =>
            {
                int c = string.CompareOrdinal(x.Side, y.Side);
                return c != 0 ? c : string.Compare(x.Path, y.Path, StringComparison.OrdinalIgnoreCase);
            });
            res.ComputeNotes();
            res.Elapsed = sw.Elapsed;
            return res;
        }

        // ---------------------------------------------------------------- 列文件

        /// <summary>还没看过的文件夹。固态硬盘和网络位置由几个线程一起看，机械硬盘只用一个线程。</summary>
        sealed class FolderQueue
        {
            readonly Stack<FolderNode> todo = new Stack<FolderNode>();
            int working;

            public FolderQueue(FolderNode top) { todo.Push(top); }

            /// <summary>取下一个；全部看完了返回 null。</summary>
            public FolderNode Take(CancellationToken ct)
            {
                lock (todo)
                {
                    while (todo.Count == 0 && working > 0 && !ct.IsCancellationRequested) Monitor.Wait(todo, 100);
                    if (todo.Count == 0 || ct.IsCancellationRequested) return null;
                    working++;
                    return todo.Pop();
                }
            }

            public void Done(FolderNode n)
            {
                lock (todo)
                {
                    working--;
                    for (int i = n.Children.Count - 1; i >= 0; i--) todo.Push(n.Children[i]);
                    Monitor.PulseAll(todo);
                }
            }
        }

        List<Action> Listers(FolderNode top, DiskInfo disk)
        {
            var queue = new FolderQueue(top);
            int threads = opt.Threads > 0 ? opt.Threads
                        : disk.IsSsd ? Math.Max(2, Math.Min(8, Environment.ProcessorCount))
                        : disk.Kind == DiskKind.Network ? 4 : 1;
            var jobs = new List<Action>();
            for (int i = 0; i < threads; i++)
                jobs.Add(() =>
                {
                    FolderNode n;
                    while ((n = queue.Take(ct)) != null)
                    {
                        try { ListOne(n); }
                        finally { queue.Done(n); }
                    }
                });
            return jobs;
        }

        /// <summary>看一个文件夹，把里面的东西记到它自己身上（不碰别的文件夹，所以可以并行）。</summary>
        void ListOne(FolderNode cur)
        {
            prog.CurrentItem = cur.Path;
            List<DirItem> items;
            try { items = FileIo.List(cur.Path); }
            catch (IOException ex)
            {
                cur.AddItem();      // 看不到里面有什么，就不能当成空文件夹
                AddSkip(cur.Side, cur.Path, () => L.T("Could not read this folder: ", "无法读取这个文件夹：") + ex.Message);
                return;
            }
            foreach (var it in items)
            {
                bool junk = !it.IsDir && EmptyFolders.IsJunk(it.Name);
                if (junk) cur.Junk++;
                if (opt.SkipHidden && it.IsHidden)
                {
                    if (!junk) { cur.AddItem(); Interlocked.Increment(ref res.HiddenCount); }
                    continue;
                }
                if (it.IsDir)
                {
                    if (it.IsLink)
                    {
                        cur.AddItem();
                        if (opt.Recursive) AddSkip(cur.Side, FileIo.Join(cur.Path, it.Name), () => L.T("Linked folder (junction or symbolic link), skipped so nothing is counted twice", "这是链接文件夹（Junction / 符号链接），为避免重复统计已跳过"));
                    }
                    else if (!opt.Recursive || SystemDirs.Contains(it.Name)) cur.AddItem();
                    else
                        cur.Children.Add(new FolderNode(cur.Side, cur, FileIo.Join(cur.Path, it.Name),
                            cur.RelDir.Length == 0 ? it.Name : cur.RelDir + "\\" + it.Name));
                    continue;
                }
                if (!junk) cur.AddItem();
                if (it.IsLink)
                {
                    AddSkip(cur.Side, FileIo.Join(cur.Path, it.Name), () => L.T("Symbolic link, skipped", "这是符号链接，已跳过"));
                    continue;
                }
                if (it.IsCloudOnly)
                {
                    AddSkip(cur.Side, FileIo.Join(cur.Path, it.Name), () => L.T("Only in the cloud. Reading it would start a download, so it was skipped", "文件只在云端（没有下载到本机），读取会触发下载，已跳过"));
                    continue;
                }
                if (cur.Files == null) cur.Files = new List<FileEntry>();
                cur.Files.Add(new FileEntry { Side = cur.Side, Folder = cur, Name = it.Name, Size = it.Size, MTime = it.MTime });
            }
            if (cur.Files != null) Interlocked.Add(ref prog.Found, cur.Files.Count);
        }

        /// <summary>按文件夹的先后顺序汇总成一个列表，结果和用几个线程扫描无关。</summary>
        void Collect(FolderNode top, List<FileEntry> files)
        {
            var order = new List<FolderNode>();
            var stack = new Stack<FolderNode>();
            stack.Push(top);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                order.Add(n);
                if (n.Files != null) { files.AddRange(n.Files); n.Files = null; }
                for (int i = n.Children.Count - 1; i >= 0; i--) stack.Push(n.Children[i]);
            }
            for (int i = order.Count - 1; i >= 0; i--) order[i].TellParent();
            order.RemoveAt(0);
            res.Folders.AddRange(order);
        }

        // ---------------------------------------------------------------- 按硬盘排队

        /// <summary>一块硬盘的任务队列。</summary>
        sealed class Lane
        {
            public DiskInfo Disk;
            public readonly List<FileEntry> Files = new List<FileEntry>();
            public List<FileEntry> Shared;      // 所有线程一起处理
            public List<FileEntry> Single;      // 只由一个线程按顺序处理（机械硬盘上的大文件）
            public int NextShared = -1, NextSingle = -1;
        }

        void RunOnDisks(List<FileEntry> items, bool quick, Action<FileEntry, HashContext> work)
        {
            if (items.Count == 0) return;
            var laneA = new Lane { Disk = diskA };
            var laneB = diskB.Key == diskA.Key ? laneA : new Lane { Disk = diskB };
            foreach (var f in items) (f.Side == Side.A ? laneA : laneB).Files.Add(f);

            var jobs = new List<Action>();
            foreach (var lane in laneA == laneB ? new[] { laneA } : new[] { laneA, laneB })
            {
                if (lane.Files.Count == 0) continue;
                int threads;
                if (lane.Disk.IsSsd)
                {
                    // 固态硬盘：先处理大的，免得最后只剩一个大文件在单独跑
                    lane.Files.Sort((x, y) => y.Size.CompareTo(x.Size));
                    lane.Shared = lane.Files;
                    lane.Single = new List<FileEntry>();
                    threads = Math.Max(2, Math.Min(16, Environment.ProcessorCount));
                }
                else
                {
                    // 机械硬盘和网络位置：按路径顺序读，大文件一次只读一个，避免磁头来回跑。
                    // 小文件要反过来：多发几个请求，机械硬盘会自己排出最省路的先后顺序（实测同时读 16 个比 4 个快）
                    lane.Files.Sort(ByPath);
                    lane.Shared = quick ? lane.Files : lane.Files.Where(f => f.Size <= SmallOnHdd).ToList();
                    lane.Single = quick ? new List<FileEntry>() : lane.Files.Where(f => f.Size > SmallOnHdd).ToList();
                    threads = lane.Disk.Kind == DiskKind.Hdd ? 16 : 4;
                }
                if (opt.Threads > 0) threads = opt.Threads;
                threads = Math.Max(1, Math.Min(threads, lane.Shared.Count));
                for (int i = 0; i < threads; i++)
                {
                    var ln = lane;
                    bool first = i == 0;
                    jobs.Add(() => LaneWorker(ln, first, work));
                }
            }
            RunThreads(jobs);
            ct.ThrowIfCancellationRequested();
        }

        void LaneWorker(Lane lane, bool first, Action<FileEntry, HashContext> work)
        {
            using (var ctx = new HashContext())
            {
                int i;
                while (!ct.IsCancellationRequested && (i = Interlocked.Increment(ref lane.NextShared)) < lane.Shared.Count)
                    work(lane.Shared[i], ctx);
                while (first && !ct.IsCancellationRequested && (i = Interlocked.Increment(ref lane.NextSingle)) < lane.Single.Count)
                    work(lane.Single[i], ctx);
            }
        }

        /// <summary>每个任务开一个线程，全部做完才返回。优先级调低一点，扫描时电脑仍然顺手。</summary>
        static void RunThreads(IList<Action> jobs)
        {
            Exception error = null;
            var threads = new List<Thread>();
            foreach (var job in jobs)
            {
                var j = job;
                var t = new Thread(() =>
                {
                    try { j(); }
                    catch (Exception ex) { Interlocked.CompareExchange(ref error, ex, null); }
                });
                t.IsBackground = true;
                t.Priority = ThreadPriority.BelowNormal;
                t.Start();
                threads.Add(t);
            }
            foreach (var t in threads) t.Join();
            if (error is OutOfMemoryException) throw new OutOfMemoryException(L.T("Not enough memory", "内存不够了"), error);
            if (error != null) throw new InvalidOperationException(error.Message, error);
        }

        // ---------------------------------------------------------------- 计算指纹

        // 除了读内容，每个文件还有打开、寻道的固定开销，折算成字节数算进进度里，剩余时间才估得准
        long WorkOf(FileEntry f)
        {
            var d = f.Side == Side.A ? diskA : diskB;
            return f.Size + (d.IsSsd ? 256 * 1024 : 2 * 1024 * 1024);
        }

        FileStamp OpenedStamp(Microsoft.Win32.SafeHandles.SafeFileHandle h, FileEntry f)
        {
            var st = FileIo.GetStamp(h);
            if (st.Size != f.Size) throw new FileError(() => L.T("its size changed during the scan", "文件大小在扫描后发生了变化"));
            f.MTime = st.MTime;     // 文件夹列表里的时间偶尔是旧的，以打开后看到的为准
            f.FileKey = st.Key;
            return st;
        }

        string Known(FileEntry f, string path, FileStamp st, bool full)
        {
            return (f.Side == Side.A ? diskA : diskB).KeepsChangeTime ? cache.Get(path, st, full) : null;
        }

        void QuickHashFile(FileEntry f, HashContext ctx)
        {
            prog.CurrentItem = f;
            string path = f.FullPath;
            try
            {
                using (var h = FileIo.OpenRead(path, true))
                {
                    var st = OpenedStamp(h, f);
                    f.QuickHash = Known(f, path, st, false);
                    if (f.QuickHash == null)
                    {
                        long tail = f.Size - QuickChunk;
                        var offsets = f.Size < MoreSamples
                            ? new[] { 0, tail }
                            : new[] { 0, f.Size / 4 & ~4095L, f.Size / 2 & ~4095L, f.Size / 4 * 3 & ~4095L, tail };
                        ctx.Sha.Initialize();
                        foreach (long o in offsets)
                        {
                            if (ct.IsCancellationRequested) return;
                            int n = FileIo.ReadAt(h, o, ctx.Buffer, QuickChunk);
                            ctx.Sha.TransformBlock(ctx.Buffer, 0, n, null, 0);
                            Interlocked.Add(ref res.BytesRead, n);
                        }
                        ctx.Sha.TransformFinalBlock(ctx.Buffer, 0, 0);
                        f.QuickHash = ToHex(ctx.Sha.Hash);
                        cache.Set(path, st, f.QuickHash, null);
                    }
                }
            }
            catch (Exception ex) { MarkFailed(f, ex); }
            Interlocked.Increment(ref prog.Done);
            Interlocked.Increment(ref prog.WorkDone);
            Interlocked.Increment(ref prog.FilesDone);
        }

        void FullHashFile(FileEntry f, HashContext ctx)
        {
            prog.CurrentItem = f;
            string path = f.FullPath;
            long counted = 0;
            try
            {
                using (var h = FileIo.OpenRead(path, false))
                {
                    var st = OpenedStamp(h, f);
                    f.FullHash = Known(f, path, st, true);
                    if (f.FullHash != null) Interlocked.Increment(ref res.Reused);
                    else
                    {
                        ctx.Sha.Initialize();
                        int n;
                        while ((n = FileIo.Read(h, ctx.Buffer, ctx.Buffer.Length)) > 0)
                        {
                            if (ct.IsCancellationRequested) return;
                            ctx.Sha.TransformBlock(ctx.Buffer, 0, n, null, 0);
                            counted += n;
                            Interlocked.Add(ref prog.Done, n);
                            Interlocked.Add(ref prog.WorkDone, n);
                        }
                        ctx.Sha.TransformFinalBlock(ctx.Buffer, 0, 0);
                        Interlocked.Add(ref res.BytesRead, counted);
                        // 读完再核对一次：读的过程中文件有没有被别的程序改过
                        var after = FileIo.GetStamp(h);
                        if (counted != f.Size || after.Size != st.Size || after.MTime != st.MTime)
                            throw new FileError(() => L.T("another program changed it while it was being read", "读取过程中文件被别的程序改动了"));
                        f.FullHash = ToHex(ctx.Sha.Hash);
                        cache.Set(path, st, null, f.FullHash);
                    }
                }
            }
            catch (Exception ex) { MarkFailed(f, ex); }
            finally
            {
                Interlocked.Add(ref prog.Done, f.Size - counted);
                Interlocked.Add(ref prog.WorkDone, WorkOf(f) - counted);
                Interlocked.Increment(ref prog.FilesDone);
            }
        }

        /// <summary>同一个物理文件（硬链接、或 A/B 通过链接指向同一处）只保留一个，避免“删一个等于全删”。</summary>
        List<FileEntry> RemoveAliases(List<FileEntry> files)
        {
            var seen = new Dictionary<string, FileEntry>();
            var keep = new List<FileEntry>();
            foreach (var f in files)
            {
                FileEntry first;
                if (f.FileKey != null && seen.TryGetValue(f.FileKey, out first))
                {
                    res.AliasCount++;
                    f.Failed = true;
                    AddSkip(f.Side, f.FullPath, () => L.F("The same physical file as \"{1}\" in {0} (hard link or linked path), ignored", "和 {0} 里的“{1}”是同一个物理文件（硬链接或链接路径），已忽略", first.SideText, first.RelPath));
                    continue;
                }
                if (f.FileKey != null) seen[f.FileKey] = f;
                keep.Add(f);
            }
            return keep;
        }

        void MarkFailed(FileEntry f, Exception ex)
        {
            f.Failed = true;
            AddSkip(f.Side, f.FullPath, () => L.T("Could not read: ", "读取失败：") + ex.Message);
        }

        void AddSkip(Side side, string path, Func<string> reason)
        {
            lock (skipLock) res.Skipped.Add(new SkipEntry { Side = side == Side.A ? "A" : "B", Path = path, Why = reason });
        }

        // ---------------------------------------------------------------- 工具

        /// <summary>把排好序的列表切成一段一段“相同”的。</summary>
        static IEnumerable<List<FileEntry>> Runs(List<FileEntry> sorted, Func<FileEntry, FileEntry, bool> same)
        {
            for (int i = 0; i < sorted.Count; )
            {
                int j = i + 1;
                while (j < sorted.Count && same(sorted[i], sorted[j])) j++;
                if (j - i > 1) yield return sorted.GetRange(i, j - i);
                i = j;
            }
        }

        static int ByPath(FileEntry x, FileEntry y)
        {
            int c = x.Side.CompareTo(y.Side);
            if (c != 0) return c;
            c = string.Compare(x.RelDir, y.RelDir, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : string.Compare(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>组内顺序：A 在前，然后按路径。</summary>
        public static int GroupOrder(FileEntry x, FileEntry y) { return ByPath(x, y); }

        const string HexDigits = "0123456789abcdef";

        static string ToHex(byte[] b)
        {
            var c = new char[b.Length * 2];
            for (int i = 0; i < b.Length; i++)
            {
                c[i * 2] = HexDigits[b[i] >> 4];
                c[i * 2 + 1] = HexDigits[b[i] & 15];
            }
            return new string(c);
        }

        public static string NormalizeDir(string path)
        {
            string full = Path.GetFullPath(path.Trim());
            if (!full.EndsWith("\\")) full += "\\";
            return full;
        }

        public static bool IsInside(string path, string root)
        {
            return NormalizeDir(path).StartsWith(NormalizeDir(root), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>path 是不是在 root 里面，或者就是它。subst 盘符、联接、映射网络盘会先还原成真实位置再比较。</summary>
        public static bool IsInsideReal(string path, string root)
        {
            if (IsInside(path, root)) return true;
            string p = FileIo.RealPath(path), r = FileIo.RealPath(root);
            return p != null && r != null && (p.TrimEnd('\\') + "\\").StartsWith(r.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>两个文件夹是不是同一个，或者一个包含另一个。</summary>
        public static bool Overlaps(string a, string b)
        {
            return IsInsideReal(a, b) || IsInsideReal(b, a);
        }
    }

    static class Util
    {
        static readonly string[] Units = { "KB", "MB", "GB", "TB", "PB" };

        public static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            double v = bytes;
            int i = -1;
            do { v /= 1024; i++; } while (v >= 1024 && i < Units.Length - 1);
            return (v >= 100 ? v.ToString("0") : v >= 10 ? v.ToString("0.0") : v.ToString("0.00")) + " " + Units[i];
        }

        public static string FormatDuration(TimeSpan t)
        {
            if (t.TotalSeconds < 1) return L.T("less than 1 second", "不到 1 秒");
            if (t.TotalMinutes < 1) return L.F("{0} {0:second|seconds}", "{0} 秒", (int)t.TotalSeconds);
            if (t.TotalHours < 1) return L.F("{0} min {1} s", "{0} 分 {1} 秒", (int)t.TotalMinutes, t.Seconds);
            return L.F("{0} h {1} min", "{0} 小时 {1} 分", (int)t.TotalHours, t.Minutes);
        }

        public static string Csv(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0) return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }

        public static string Shorten(string s, int max)
        {
            if (s == null || s.Length <= max) return s ?? "";
            return "…" + s.Substring(s.Length - max + 1);
        }
    }
}
