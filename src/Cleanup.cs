using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace FolderDupFinder
{
    /// <summary>空文件夹的判断和检查。</summary>
    static class EmptyFolders
    {
        // 系统自动生成、没有用户内容的小文件。文件夹里只剩这些时，在资源管理器里看就是空的，所以也当作空的
        static readonly HashSet<string> JunkNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Thumbs.db", "ehthumbs.db", "desktop.ini", ".DS_Store" };

        public static bool IsJunk(string name) { return JunkNames.Contains(name); }

        public sealed class Check
        {
            public readonly List<string> Dirs = new List<string>();     // 自己和所有子文件夹，外层在前
            public readonly List<string> Junk = new List<string>();
            public string Problem;                                      // 不为 null 表示不能删，以及原因
        }

        /// <summary>
        /// 看一遍硬盘上现在的真实情况。只要发现一个真正的文件（包括隐藏文件）、一个链接，
        /// 或者有哪个子文件夹看不了，就说明不能删。
        /// </summary>
        public static Check Inspect(string top)
        {
            var c = new Check();
            var stack = new Stack<string>();
            stack.Push(top);
            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                c.Dirs.Add(dir);
                List<DirItem> items;
                try { items = FileIo.List(dir); }
                catch (Exception ex) { c.Problem = ex.Message; return c; }
                foreach (var it in items)
                {
                    string path = FileIo.Join(dir, it.Name);
                    if (it.IsDir && !it.IsLink) stack.Push(path);
                    else if (!it.IsDir && !it.IsLink && IsJunk(it.Name)) c.Junk.Add(path);
                    else { c.Problem = L.F("it still contains \"{0}\"", "里面还有“{0}”", it.Name) + (it.IsHidden ? L.T(" (hidden)", "（隐藏的）") : ""); return c; }
                }
            }
            return c;
        }
    }

    /// <summary>准备处理的文件清单，以及事先的安全检查结果。</summary>
    sealed class RemovalPlan
    {
        public readonly List<FileEntry> Files = new List<FileEntry>();
        public readonly List<int> AllChecked = new List<int>();         // 整组都被勾选的组号，这种情况不允许继续
        public int Changed;                                             // 对比之后变过、已经自动排除的
        public readonly List<FileEntry> NoBin = new List<FileEntry>();  // 放不进回收站的（位置没有回收站，或文件比回收站还大）
        public BinInfo BinA, BinB;
        public List<FolderNode> Emptied;                                // 全部处理完会变空的文件夹
        public List<FolderNode> EmptiedKeepNoBin;                       // 放不进回收站的那些不动时，会变空的文件夹

        public static RemovalPlan Build(ScanResult r)
        {
            var p = new RemovalPlan();
            foreach (var g in r.Groups)
            {
                var del = g.Files.Where(f => f.Checked).ToList();
                if (del.Count == 0) continue;
                if (del.Count == g.Files.Count) { p.AllChecked.Add(g.Id); continue; }
                if (!g.Files.Any(f => !f.Checked && f.IsUnchanged())) { p.Changed += del.Count; continue; }
                foreach (var f in del)
                    if (f.IsUnchanged()) p.Files.Add(f); else p.Changed++;
            }
            p.BinA = BinInfo.ForDir(r.Options.RootA);
            p.BinB = r.Options.SingleFolder ? p.BinA : BinInfo.ForDir(r.Options.RootB);
            foreach (var f in p.Files)
            {
                var bin = p.BinOf(f);
                if (!bin.Available || f.Size > bin.Capacity) p.NoBin.Add(f);
            }
            p.Emptied = r.PredictEmptied(p.Files);
            p.EmptiedKeepNoBin = p.NoBin.Count == 0 ? p.Emptied : r.PredictEmptied(p.Files.Except(p.NoBin));
            return p;
        }

        public BinInfo BinOf(FileEntry f) { return f.Side == Side.A ? BinA : BinB; }
        public int CountOf(Side s) { return Files.Count(f => f.Side == s); }
        public long BytesOf(Side s) { return Files.Where(f => f.Side == s).Sum(f => f.Size); }
        public long Bytes { get { return Files.Sum(f => f.Size); } }

        /// <summary>要进回收站的文件比回收站还大时，返回那个回收站；否则返回 null。</summary>
        public BinInfo Overflow()
        {
            foreach (var bin in new[] { BinA, BinB })
            {
                if (!bin.Available) continue;
                long sum = Files.Where(f => BinOf(f).Volume == bin.Volume && f.Size <= bin.Capacity).Sum(f => f.Size);
                if (sum > bin.Capacity) return bin;
            }
            return null;
        }
    }

    sealed class RemoveOptions
    {
        public string MoveTo;           // 不为 null = 移动到这里；null = 放进回收站
        public bool CleanFolders;       // 顺便删掉因此变空的文件夹
        public bool ForeverIfNoBin;     // 放不进回收站的文件永久删除（用户单独勾选同意过）
    }

    sealed class RemoveProgress
    {
        public int Total;
        public int Done;
        public long BytesTotal;         // 移动大文件时按字节显示进度
        public long BytesDone;
        public volatile string Text = "";
    }

    sealed class RemoveReport
    {
        public int Recycled, Moved, Deleted;            // 进回收站 / 移走 / 永久删除 的文件数
        public long Bytes;                              // 一共处理掉多少
        public long BinBytes;                           // 其中进回收站的有多少
        public int KeptNoBin;                           // 放不进回收站、没有动的文件数
        public int Failed;
        public readonly List<string> Errors = new List<string>();
        public int FoldersRemoved;
        public readonly List<string> FolderProblems = new List<string>();
        public bool Canceled;
        public string Broken;                           // 中途出了意外时的原因
        public string DestDir, LogPath;

        public int Ok { get { return Recycled + Moved + Deleted; } }
    }

    /// <summary>真正动手删除 / 移动的地方。要在 STA 线程里运行（回收站接口的要求）。</summary>
    sealed class Remover
    {
        const int BatchCount = 200;

        readonly ScanResult result;
        readonly RemovalPlan plan;
        readonly RemoveOptions opt;
        readonly RemoveProgress prog;
        readonly CancellationToken ct;
        readonly IntPtr owner;
        readonly RemoveReport rep = new RemoveReport();
        readonly List<FileEntry> gone = new List<FileEntry>();
        readonly StringBuilder log = new StringBuilder();

        Remover(ScanResult r, RemovalPlan p, RemoveOptions o, RemoveProgress pr, CancellationToken token, IntPtr hwnd)
        {
            result = r; plan = p; opt = o; prog = pr; ct = token; owner = hwnd;
        }

        public static RemoveReport Run(ScanResult r, RemovalPlan p, RemoveOptions o, RemoveProgress pr, CancellationToken token, IntPtr hwnd)
        {
            return new Remover(r, p, o, pr, token, hwnd).Go();
        }

        /// <summary>只清理空文件夹（空文件夹页面上的按钮）。里面的 Thumbs.db 之类放进回收站，没有回收站的位置就直接删掉。</summary>
        public static RemoveReport CleanOnly(ScanResult r, List<FolderNode> tops, RemoveProgress pr, IntPtr hwnd)
        {
            var me = new Remover(r, null, new RemoveOptions { CleanFolders = true, ForeverIfNoBin = true }, pr, CancellationToken.None, hwnd);
            me.CleanFolders(tops);
            return me.rep;
        }

        RemoveReport Go()
        {
            prog.Total = plan.Files.Count;
            prog.BytesTotal = plan.Bytes;
            try { if (opt.MoveTo != null) MoveAll(); else DeleteAll(); }
            catch (Exception ex)
            {
                // 中途出了意外：哪些已经不在了，以硬盘上的实际情况为准
                rep.Broken = ex.Message;
                var known = new HashSet<FileEntry>(gone);
                foreach (var f in plan.Files)
                    if (!known.Contains(f) && FileIo.IsGone(f.FullPath)) { if (opt.MoveTo != null) rep.Moved++; else rep.Recycled++; Success(f, opt.MoveTo == null); }
            }
            rep.Canceled = ct.IsCancellationRequested;

            var tops = result.MarkRemoved(gone);
            if (opt.CleanFolders && tops.Count > 0) CleanFolders(tops);
            if (opt.MoveTo != null)
            {
                if (rep.Moved > 0) WriteLog();
                else RemoveOwnDest();
            }
            return rep;
        }

        // ---------------------------------------------------------------- 删除

        void DeleteAll()
        {
            prog.Text = L.T("Moving to the Recycle Bin…", "正在放进回收站…");
            var noBin = new HashSet<FileEntry>(plan.NoBin);
            foreach (Side side in new[] { Side.A, Side.B })
            {
                // 一批的总大小绝不能超过回收站容量，否则 Windows 会把整批都永久删除
                long limit = (side == Side.A ? plan.BinA : plan.BinB).Capacity / 10 * 9;
                var batch = new List<FileEntry>();
                long size = 0;
                foreach (var f in plan.Files)
                {
                    if (f.Side != side || noBin.Contains(f)) continue;
                    if (batch.Count > 0 && (batch.Count >= BatchCount || size + f.Size > limit))
                    {
                        Batch(batch, Recycle);
                        batch.Clear(); size = 0;
                    }
                    batch.Add(f); size += f.Size;
                }
                Batch(batch, Recycle);
            }
            if (!opt.ForeverIfNoBin) { rep.KeptNoBin += plan.NoBin.Count; return; }
            prog.Text = L.T("Permanently deleting files that can't go to the Recycle Bin…", "正在永久删除放不进回收站的文件…");
            for (int i = 0; i < plan.NoBin.Count; i += BatchCount)
                Batch(plan.NoBin.GetRange(i, Math.Min(BatchCount, plan.NoBin.Count - i)), DeleteForever);
        }

        /// <summary>
        /// 处理一批文件。动手之前，先把每组要保留的那一份“按住”，处理完才松开。
        /// 这样哪怕 A 和 B 其实是同一个文件的两个路径，或者别的程序正好在删，也一定留得下一份。
        /// </summary>
        void Batch(List<FileEntry> files, Action<List<FileEntry>> action)
        {
            if (files.Count == 0 || ct.IsCancellationRequested) return;
            using (var keep = new Keepers())
            {
                var ready = new List<FileEntry>();
                foreach (var f in files)
                {
                    string why = !f.IsUnchanged() ? L.T("changed after the comparison, left alone", "对比之后被改动过，没有处理")
                               : !keep.Hold(f.Group) ? L.T("the copy to keep can't be opened or has changed, left alone", "要保留的那一份打不开或者变过，没有处理") : null;
                    if (why == null) { ready.Add(f); continue; }
                    Fail(f, why);
                    if (opt.MoveTo == null) Interlocked.Increment(ref prog.Done);
                }
                if (ready.Count > 0) action(ready);
            }
        }

        void Recycle(List<FileEntry> files)
        {
            var res = RecycleBin.Delete(files.Select(f => f.FullPath).ToList(), owner,
                () => { Interlocked.Increment(ref prog.Done); return !ct.IsCancellationRequested; });
            foreach (var f in files)
            {
                string path = f.FullPath, why;
                if (FileIo.IsGone(path))
                {
                    bool nuked = res.Nuked.Contains(path);
                    if (nuked) rep.Deleted++; else rep.Recycled++;
                    Success(f, !nuked);
                }
                else if (res.NoBin) rep.KeptNoBin++;
                else if (res.Errors.TryGetValue(path, out why)) Fail(f, why);
                else if (!ct.IsCancellationRequested) Fail(f, L.T("Windows did not delete it", "系统没有删除它"));
            }
        }

        void DeleteForever(List<FileEntry> files)
        {
            foreach (var f in files)
            {
                if (ct.IsCancellationRequested) return;
                string why = FileIo.DeleteForever(f.FullPath);
                if (why == null) { rep.Deleted++; Success(f, false); } else Fail(f, why);
                Interlocked.Increment(ref prog.Done);
            }
        }

        void Success(FileEntry f, bool toBin)
        {
            gone.Add(f);
            rep.Bytes += f.Size;
            if (toBin) rep.BinBytes += f.Size;
        }

        void Fail(FileEntry f, string why)
        {
            rep.Failed++;
            rep.Errors.Add(f.FullPath + L.T(": ", "：") + why);
        }

        // ---------------------------------------------------------------- 移动

        void MoveAll()
        {
            prog.Text = L.T("Moving files…", "正在移动文件…");
            // 每次都放进一个新的子文件夹：不会和以前移过的混在一起，也不会撞上 A、B 本身
            rep.DestDir = UniquePath(FileIo.Join(opt.MoveTo, L.T("Moved duplicates_", "移出的重复文件_") + DateTime.Now.ToString("yyyyMMdd_HHmmss")));
            log.AppendLine(L.T("Original location,Moved to", "原来的位置,移动到"));
            foreach (var f in plan.Files)
            {
                if (ct.IsCancellationRequested) return;
                long before = Interlocked.Read(ref prog.BytesDone);
                Batch(new List<FileEntry> { f }, MoveOne);
                Interlocked.Exchange(ref prog.BytesDone, before + f.Size);
                Interlocked.Increment(ref prog.Done);
            }
        }

        void MoveOne(List<FileEntry> one)
        {
            var f = one[0];
            string from = f.FullPath;
            long before = Interlocked.Read(ref prog.BytesDone);
            try
            {
                string to = UniquePath(FileIo.Join(FileIo.Join(rep.DestDir, f.SideText), f.RelPath));
                FileIo.CreateDirs(FileIo.ParentOf(to));
                bool ok = FileIo.Move(from, to, done =>
                {
                    Interlocked.Exchange(ref prog.BytesDone, before + done);
                    return !ct.IsCancellationRequested;
                });
                if (!ok) return;
                rep.Moved++;
                Success(f, false);
                Log(from, to);
            }
            catch (Exception ex) { Fail(f, ex.Message); }
        }

        void Log(string from, string to)
        {
            log.Append(Util.Csv(from)).Append(',').Append(Util.Csv(to)).AppendLine();
        }

        void WriteLog()
        {
            try
            {
                rep.LogPath = FileIo.Join(rep.DestDir, L.T("Move log.csv", "移动记录.csv"));
                File.WriteAllText(rep.LogPath, log.ToString(), new UTF8Encoding(true));
            }
            catch { rep.LogPath = null; }
        }

        /// <summary>一个都没移成时，把刚才自己建的空文件夹收拾掉。</summary>
        void RemoveOwnDest()
        {
            if (rep.DestDir == null || !FileIo.DirExists(rep.DestDir)) return;
            var c = EmptyFolders.Inspect(rep.DestDir);
            if (c.Problem == null && c.Junk.Count == 0)
                for (int i = c.Dirs.Count - 1; i >= 0; i--) FileIo.RemoveEmptyDir(c.Dirs[i]);
        }

        static string UniquePath(string p)
        {
            if (!FileIo.AnyExists(p)) return p;
            string dir = FileIo.ParentOf(p), name = FileIo.NameOf(p), ext = "";
            int dot = name.LastIndexOf('.');
            if (dot > 0) { ext = name.Substring(dot); name = name.Substring(0, dot); }
            for (int i = 2; ; i++)
            {
                string c = FileIo.Join(dir, name + " (" + i + ")" + ext);
                if (!FileIo.AnyExists(c)) return c;
            }
        }

        // ---------------------------------------------------------------- 清理空文件夹

        /// <summary>
        /// 删除空文件夹。先按硬盘上的真实情况重新检查，不符合的一律不动；
        /// 真正删的时候用只能删空文件夹的系统接口，所以不可能误删文件。
        /// </summary>
        void CleanFolders(List<FolderNode> tops)
        {
            prog.Text = L.T("Removing empty folders…", "正在清理空文件夹…");
            var ready = new List<KeyValuePair<FolderNode, EmptyFolders.Check>>();
            foreach (var top in tops)
            {
                if (!FileIo.DirExists(top.Path)) { MarkVanished(top); continue; }
                var c = EmptyFolders.Inspect(top.Path);
                if (c.Problem != null) FolderProblem(top.Path, c.Problem);
                else ready.Add(new KeyValuePair<FolderNode, EmptyFolders.Check>(top, c));
            }

            var junkErrors = ClearJunk(ready);
            foreach (var kv in ready)
            {
                string why = null;
                var dirs = kv.Value.Dirs;
                foreach (var j in kv.Value.Junk)
                    if (junkErrors.TryGetValue(j, out why)) { why = L.F("{0} inside could not be handled: {1}", "里面的 {0} 处理不了：{1}", FileIo.NameOf(j), why); break; }
                for (int i = dirs.Count - 1; i >= 0 && why == null; i--)
                {
                    why = FileIo.RemoveEmptyDir(dirs[i]);
                    if (why != null) break;
                    rep.FoldersRemoved++;
                    if (opt.MoveTo != null) Log(dirs[i], L.T("(became empty, folder removed)", "（变空了，已删除这个文件夹）"));
                }
                if (why != null) FolderProblem(kv.Key.Path, why);
                MarkVanished(kv.Key);
            }
        }

        /// <summary>处理空文件夹里残留的 Thumbs.db 之类：移动时跟着一起移走，删除时放进回收站。返回没处理成的。</summary>
        Dictionary<string, string> ClearJunk(List<KeyValuePair<FolderNode, EmptyFolders.Check>> ready)
        {
            var errors = new Dictionary<string, string>();
            foreach (var bySide in ready.GroupBy(kv => kv.Key.Side))
            {
                var junk = bySide.SelectMany(kv => kv.Value.Junk).ToList();
                if (junk.Count == 0) continue;
                var root = bySide.Key == Side.A ? result.TopA : result.TopB;
                if (opt.MoveTo != null)
                {
                    foreach (var j in junk)
                    {
                        try
                        {
                            string rel = j.Substring(root.Path.TrimEnd('\\').Length + 1);
                            string to = UniquePath(FileIo.Join(FileIo.Join(rep.DestDir, bySide.Key == Side.A ? "A" : "B"), rel));
                            FileIo.CreateDirs(FileIo.ParentOf(to));
                            FileIo.Move(j, to, null);
                            Log(j, to);
                        }
                        catch (Exception ex) { errors[j] = ex.Message; }
                    }
                    continue;
                }
                bool bin = BinInfo.ForDir(root.Path).Available;
                if (!bin && !opt.ForeverIfNoBin)
                {
                    foreach (var j in junk) errors[j] = L.T("there is no Recycle Bin at this location", "这个位置没有回收站");
                    continue;
                }
                if (!bin)
                {
                    foreach (var j in junk) { string e = FileIo.DeleteForever(j); if (e != null) errors[j] = e; }
                    continue;
                }
                for (int i = 0; i < junk.Count; i += BatchCount)
                {
                    var part = junk.GetRange(i, Math.Min(BatchCount, junk.Count - i));
                    var res = RecycleBin.Delete(part, owner, () => true);
                    foreach (var j in part)
                        if (!FileIo.IsGone(j)) errors[j] = res.Errors.ContainsKey(j) ? res.Errors[j] : L.T("it can't go to the Recycle Bin", "放不进回收站");
                }
            }
            return errors;
        }

        void FolderProblem(string path, string why)
        {
            rep.FolderProblems.Add(path + L.T(": ", "：") + why);
        }

        static void MarkVanished(FolderNode top)
        {
            foreach (var n in top.SelfAndBelow().ToList())
                if (!FileIo.DirExists(n.Path)) n.Removed = true;
        }
    }

    /// <summary>处理期间“按住”每组要保留的那一份：句柄开着的时候，这个物理文件谁也删不掉。</summary>
    sealed class Keepers : IDisposable
    {
        readonly Dictionary<DupGroup, SafeFileHandle> held = new Dictionary<DupGroup, SafeFileHandle>();

        public bool Hold(DupGroup g)
        {
            if (held.ContainsKey(g)) return true;
            foreach (var f in g.Files)
            {
                if (f.Checked || f.Removed) continue;
                SafeFileHandle h = null;
                try
                {
                    h = FileIo.Hold(f.FullPath);
                    var st = FileIo.GetStamp(h);
                    if (st.Size == f.Size && st.MTime == f.MTime) { held[g] = h; return true; }
                }
                catch (IOException) { }
                if (h != null) h.Dispose();
            }
            return false;
        }

        public void Dispose()
        {
            foreach (var h in held.Values) h.Dispose();
            held.Clear();
        }
    }
}
