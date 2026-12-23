using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace FolderDupFinder.Tests
{
    /// <summary>
    /// 和 src 里的 Engine.cs、FileIo.cs、Cleanup.cs、Native.cs、Lang.cs 一起编译成控制台程序。
    /// 用法：EngineTests.exe 测试目录 [组名...]
    /// 组名：lang core cache folders bin alias move long speed，不写就全部跑。每组只用测试目录下自己的子文件夹，可以同时跑。
    /// bin 和 folders 两组会用到真正的回收站，结束时只清掉自己放进去的文件。
    /// </summary>
    static class EngineTests
    {
        static int passed, failed;
        static string root;

        // ================================================================ 工具

        static void Check(bool ok, string what)
        {
            if (ok) passed++; else failed++;
            Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + what);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inLen, byte[] outBuf, int outLen, out int ret, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetFilePointerEx(SafeFileHandle h, long d, out long n, uint m);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetEndOfFile(SafeFileHandle h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryExW(string name, IntPtr file, uint flags);
        [DllImport("kernel32.dll")]
        static extern bool FreeLibrary(IntPtr h);

        /// <summary>造一个“看起来很大、其实不占空间”的文件。两个这样的文件大小相同时内容也相同（全是 0）。</summary>
        static void Sparse(string p, long size)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(p));
            using (var h = CreateFileW(p, 0xC0000000, 0, IntPtr.Zero, 2, 0, IntPtr.Zero))
            {
                int r; long n;
                DeviceIoControl(h, 0x900C4, null, 0, null, 0, out r, IntPtr.Zero);
                SetFilePointerEx(h, size, out n, 0);
                if (!SetEndOfFile(h)) throw new IOException("sparse");
            }
        }

        static ScanResult Scan(string a, string b, Action<ScanOptions> tweak, HashCache cache = null)
        {
            var o = new ScanOptions { RootA = a, RootB = b };
            if (tweak != null) tweak(o);
            return new DupScanner(o, new ScanProgress(), CancellationToken.None, cache).Run();
        }

        static DupGroup GroupOf(ScanResult r, string relPathA)
        {
            return r.Groups.FirstOrDefault(g => g.Files.Any(f => f.Side == Side.A && f.RelPath == relPathA));
        }

        static bool SetEq(IEnumerable<string> got, IEnumerable<string> want)
        {
            var a = got.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            var b = want.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            return a.SequenceEqual(b, StringComparer.OrdinalIgnoreCase);
        }

        static byte[] Rand(int seed, int size)
        {
            var b = new byte[size];
            new Random(seed).NextBytes(b);
            return b;
        }

        static void W(string path, byte[] data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, data);
        }

        static void W(string path, string text) { W(path, Encoding.UTF8.GetBytes(text)); }

        static void RunCmd(string cmd)
        {
            var psi = new ProcessStartInfo("cmd.exe", "/c " + cmd) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var p = Process.Start(psi)) { p.StandardOutput.ReadToEnd(); p.WaitForExit(); }
        }

        /// <summary>清空并重建一个测试文件夹。遇到链接只删链接本身。</summary>
        static string Fresh(string name)
        {
            string d = Path.Combine(root, name);
            if (Directory.Exists(d)) Wipe(d);
            Directory.CreateDirectory(d);
            return d;
        }

        static void Wipe(string dir)
        {
            foreach (var it in FileIo.List(dir))
            {
                string p = FileIo.Join(dir, it.Name);
                if (it.IsDir && !it.IsLink) Wipe(p);
                else if (it.IsDir) FileIo.RemoveEmptyDir(p);
                else FileIo.DeleteForever(p);
            }
            FileIo.RemoveEmptyDir(dir);
        }

        /// <summary>勾选 B 里的全部副本（保留 A）。</summary>
        static void CheckB(ScanResult r)
        {
            foreach (var g in r.Groups)
                if (g.HasA) foreach (var f in g.Files) f.Checked = f.Side == Side.B;
        }

        static RemoveReport Remove(ScanResult r, RemoveOptions o)
        {
            var plan = RemovalPlan.Build(r);
            var rep = Remover.Run(r, plan, o, new RemoveProgress(), CancellationToken.None, IntPtr.Zero);
            r.ApplyRemovals();
            foreach (var e in rep.Errors) Console.WriteLine("        失败：" + e);
            foreach (var e in rep.FolderProblems) Console.WriteLine("        文件夹：" + e);
            return rep;
        }

        /// <summary>直接看回收站的记录文件，返回“原来的路径 → 回收站里的文件”。只取本次测试目录下的。</summary>
        static Dictionary<string, string> InBin(string under)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string bin = Path.Combine(Path.GetPathRoot(under), "$Recycle.Bin", WindowsIdentity.GetCurrent().User.Value);
            if (!Directory.Exists(bin)) return map;
            foreach (var f in Directory.GetFiles(bin, "$I*"))
            {
                try
                {
                    var b = File.ReadAllBytes(f);
                    int len = BitConverter.ToInt32(b, 24);
                    string orig = Encoding.Unicode.GetString(b, 28, len * 2).TrimEnd('\0');
                    if (orig.StartsWith(@"\\?\")) orig = orig.Substring(4);      // 超长路径在回收站里记的是带前缀的写法
                    if (orig.StartsWith(under + "\\", StringComparison.OrdinalIgnoreCase))
                        map[orig] = Path.Combine(bin, "$R" + Path.GetFileName(f).Substring(2));
                }
                catch (Exception) { }
            }
            return map;
        }

        static void PurgeMine(string under)
        {
            foreach (var kv in InBin(under))
            {
                if (File.Exists(kv.Value)) { File.SetAttributes(kv.Value, FileAttributes.Normal); File.Delete(kv.Value); }
                string info = Path.Combine(Path.GetDirectoryName(kv.Value), "$I" + Path.GetFileName(kv.Value).Substring(2));
                if (File.Exists(info)) File.Delete(info);
            }
        }

        // ================================================================ 对比

        static void Core()
        {
            string d = Fresh("core"), A = d + @"\A", B = d + @"\B";
            string same = string.Concat(Enumerable.Repeat("hello world ", 100));
            W(A + @"\same.txt", same); W(B + @"\same.txt", same);
            var r1 = Rand(1, 300 * 1024); W(A + @"\photo.jpg", r1); W(B + @"\手机\IMG_0001.jpg", r1);
            var r2 = Rand(2, 20 * 1024 * 1024); W(A + @"\big.bin", r2); W(B + @"\备份\big_copy.bin", r2);
            var r3 = Rand(3, 9 * 1024 * 1024); W(A + @"\mid_diff.bin", r3);
            var r3b = (byte[])r3.Clone(); r3b[4 * 1024 * 1024] ^= 0xFF; W(B + @"\mid_diff.bin", r3b);
            var r4 = Rand(4, 9 * 1024 * 1024 + 1); W(A + @"\head_diff.bin", r4);
            var r4b = (byte[])r4.Clone(); r4b[0] ^= 0xFF; W(B + @"\other.bin", r4b);
            W(A + @"\empty.txt", new byte[0]); W(B + @"\empty.txt", new byte[0]);
            W(A + @"\onlyA.txt", "only in A"); W(B + @"\onlyB.txt", "only in B!!");
            W(A + @"\dupA1.txt", "dup within A"); W(A + @"\sub\dupA2.txt", "dup within A");
            var r5 = Rand(5, 100 * 1024); W(A + @"\x.dat", r5); W(B + @"\x1.dat", r5); W(B + @"\sub\x2.dat", r5);
            var r6 = Rand(6, 50 * 1024); W(A + @"\hidden.dat", r6); File.SetAttributes(A + @"\hidden.dat", FileAttributes.Hidden);
            W(B + @"\hidden_copy.dat", r6);
            var r7 = Rand(7, 200 * 1024); W(A + @"\子文件夹\照片 (1).jpg", r7); W(B + @"\照片.jpg", r7);
            W(A + @"\samepath.txt", "version A"); W(B + @"\samepath.txt", "version B!");

            Console.WriteLine("[1] 默认设置（跨文件夹、含子文件夹、忽略空文件、跳过隐藏）");
            var r = Scan(A, B, null);
            Check(r.Groups.Count == 5, "找到 5 组，实际 " + r.Groups.Count);
            var g1 = GroupOf(r, "same.txt");
            Check(g1 != null && g1.Files.Count == 2 && g1.AllSameName, "same.txt 同名同内容");
            var g2 = GroupOf(r, "photo.jpg");
            Check(g2 != null && !g2.AllSameName && g2.Files.Any(f => f.RelPath == @"手机\IMG_0001.jpg"), @"photo.jpg 与 手机\IMG_0001.jpg（不同名）");
            var g3 = GroupOf(r, "big.bin");
            Check(g3 != null && g3.Files.Count == 2, "20MB 大文件匹配");
            var g4 = GroupOf(r, "x.dat");
            Check(g4 != null && g4.Files.Count == 3, "x.dat 在 B 里有 2 份（一组 3 个）");
            var g5 = GroupOf(r, @"子文件夹\照片 (1).jpg");
            Check(g5 != null && g5.Files.Any(f => f.RelPath == "照片.jpg"), "中文名、名字略有不同也能配上");
            Check(GroupOf(r, "mid_diff.bin") == null, "同名同大小、但中间差 1 字节：不算重复");
            Check(GroupOf(r, "samepath.txt") == null, "同名不同内容：不算重复");
            var onlyA = r.GetOnly(Side.A).Select(f => f.RelPath).ToList();
            var onlyB = r.GetOnly(Side.B).Select(f => f.RelPath).ToList();
            Check(SetEq(onlyA, new[] { "dupA1.txt", @"sub\dupA2.txt", "head_diff.bin", "mid_diff.bin", "onlyA.txt", "samepath.txt" }), "仅 A 有：" + string.Join(", ", onlyA));
            Check(SetEq(onlyB, new[] { "hidden_copy.dat", "mid_diff.bin", "onlyB.txt", "other.bin", "samepath.txt" }), "仅 B 有：" + string.Join(", ", onlyB));
            var midA = r.FilesA.First(f => f.RelPath == "mid_diff.bin");
            Check(midA.QuickHash != null && midA.FullHash != null, "抽样相同的文件进入了完整校验");
            var headA = r.FilesA.First(f => f.RelPath == "head_diff.bin");
            Check(headA.QuickHash != null && headA.FullHash == null, "开头不同的文件在抽样阶段就被排除（没有读全文件）");
            Check(midA.Note.Contains("相同位置"), "说明：" + midA.Note);
            Check(r.Skipped.Count == 0 && r.HiddenCount == 1, "没有跳过项；隐藏文件计数 1，实际 " + r.HiddenCount);
            Check(r.Groups.First().Id == 1 && r.Groups[0].Wasted >= r.Groups[r.Groups.Count - 1].Wasted, "按可腾出空间从大到小排序");
            Check(r.Groups.All(g => g.Files[0].Side == Side.A), "组内 A 排在前面");

            Console.WriteLine("[2] 单线程和多线程的结果、顺序完全一样");
            Func<ScanResult, string> dump = x => string.Join("|", x.FilesA.Concat(x.FilesB).Select(f => f.SideText + f.RelPath))
                + "#" + string.Join("|", x.Groups.Select(g => g.Id + g.Hash + string.Join(",", g.Files.Select(f => f.SideText + f.RelPath))));
            string one = dump(Scan(A, B, o => o.Threads = 1));
            Check(Enumerable.Range(0, 5).All(_ => dump(Scan(A, B, null)) == one), "连续 5 次多线程扫描都和单线程一致");

            Console.WriteLine("[3] 处理掉 B 里的 x 副本后刷新");
            r.MarkRemoved(g4.Files.Where(f => f.Side == Side.B).ToList());
            r.ApplyRemovals();
            Check(r.Groups.Count == 4, "剩 4 组，实际 " + r.Groups.Count);
            Check(r.GetOnly(Side.A).Any(f => f.RelPath == "x.dat"), "x.dat 变成“仅 A 有”");

            Console.WriteLine("[4] 各种选项");
            r = Scan(A, B, o => o.IncludeWithin = true);
            var gw = GroupOf(r, "dupA1.txt");
            Check(r.Groups.Count == 6 && gw != null && gw.Files.Count == 2 && gw.Files.All(f => f.Side == Side.A), "也找同一文件夹内部的重复：6 组，实际 " + r.Groups.Count);
            Check(r.GetOnly(Side.A).Count == 6, "仅 A 有仍是 6 个");
            r = Scan(A, B, o => o.Recursive = false);
            Check(r.Groups.Count == 2 && r.GetEmptyFolders().Count == 0, "不含子文件夹：2 组，实际 " + r.Groups.Count);
            r = Scan(A, B, o => o.SkipHidden = false);
            Check(r.Groups.Count == 6 && GroupOf(r, "hidden.dat") != null, "包含隐藏文件：6 组，实际 " + r.Groups.Count);
            r = Scan(A, B, o => o.IgnoreEmpty = false);
            Check(r.Groups.Count == 6 && GroupOf(r, "empty.txt") != null, "不忽略空文件：6 组，实际 " + r.Groups.Count);
            r = Scan(A, null, null);
            Check(r.Groups.Count == 1 && GroupOf(r, "dupA1.txt") != null && r.GetOnly(Side.A).Count == 0, "只在 A 内部查重：1 组，实际 " + r.Groups.Count);

            Console.WriteLine("[5] 停止、路径互相包含、读不了的文件");
            var cts = new CancellationTokenSource();
            cts.Cancel();
            bool canceled = false;
            try { new DupScanner(new ScanOptions { RootA = A, RootB = B }, new ScanProgress(), cts.Token).Run(); }
            catch (OperationCanceledException) { canceled = true; }
            Check(canceled, "可以中途停止");
            Check(DupScanner.Overlaps(A, Path.Combine(A, "sub")) && DupScanner.Overlaps(A, A + "\\") && !DupScanner.Overlaps(A, B)
                  && !DupScanner.Overlaps(d + @"\AB", A), "文件夹互相包含的检测");
            using (new FileStream(A + @"\same.txt", FileMode.Open, FileAccess.Read, FileShare.None))
                r = Scan(A, B, null);
            Check(r.Groups.Count == 4 && r.Skipped.Count == 1 && r.Skipped[0].Path.EndsWith("same.txt"), "被独占的文件记到“跳过 / 出错”里：" + r.Skipped.Select(s => s.Reason).FirstOrDefault());

            string cloud = B + @"\photo_cloud.jpg";
            W(cloud, r1); File.SetAttributes(cloud, FileAttributes.Offline);
            r = Scan(A, B, null);
            Check(GroupOf(r, "photo.jpg").Files.Count == 2 && r.Skipped.Count == 1 && r.Skipped[0].Reason.Contains("云端"), "标记为“内容不在本机”的文件会跳过，不去读它");
            FileIo.DeleteForever(cloud);

            Console.WriteLine("[6] 硬链接、目录联接不能当成重复");
            string ha = d + @"\HL\A", hb = d + @"\HL\B";
            W(ha + @"\f.bin", Rand(8, 4096)); Directory.CreateDirectory(hb);
            Check(CreateHardLink(hb + @"\link.bin", ha + @"\f.bin", IntPtr.Zero), "创建硬链接");
            r = Scan(ha, hb, null);
            Check(r.Groups.Count == 0 && r.AliasCount == 1, "硬链接：groups=" + r.Groups.Count + " alias=" + r.AliasCount);
            string ja = d + @"\J\A", jb = d + @"\J\B_junction";
            W(ja + @"\1.bin", Rand(9, 5000)); W(ja + @"\2.bin", Rand(10, 300 * 1024));
            RunCmd("mklink /J \"" + jb + "\" \"" + ja + "\"");
            r = Scan(ja, jb, null);
            Check(r.Groups.Count == 0 && r.AliasCount == 2, "B 是指向 A 的联接：groups=" + r.Groups.Count + " alias=" + r.AliasCount);
            Check(DupScanner.Overlaps(ja, jb), "开始对比之前就能发现 B 其实就是 A");
            Directory.Delete(jb, false);
            Check(File.Exists(ja + @"\1.bin"), "删除联接不影响原文件");
        }

        static void Cache()
        {
            Console.WriteLine("[缓存] 再次对比时，没变过的文件不用重新读");
            string d = Fresh("cache"), A = d + @"\A", B = d + @"\B";
            var data = Rand(1, 12 * 1024 * 1024);
            W(A + @"\a.bin", data); W(B + @"\b.bin", data); W(A + @"\s.txt", "small one"); W(B + @"\s2.txt", "small one");
            var cache = new HashCache();
            var r = Scan(A, B, null, cache);
            Check(r.Groups.Count == 2 && r.Reused == 0 && r.BytesRead > 24000000, "第一次：读了 " + Util.FormatSize(r.BytesRead));
            r = Scan(A, B, null, cache);
            Check(r.Groups.Count == 2 && r.Reused == 4 && r.BytesRead == 0, "第二次：直接用算好的指纹，读了 " + r.BytesRead + " 字节");

            // 改掉一个字节，再把修改时间改回去：大小、修改时间都一样，只有 NTFS 的变更时间不同
            var t = File.GetLastWriteTimeUtc(B + @"\b.bin");
            using (var fs = new FileStream(B + @"\b.bin", FileMode.Open, FileAccess.Write)) { fs.Seek(5000000, SeekOrigin.Begin); fs.WriteByte((byte)(data[5000000] ^ 1)); }
            File.SetLastWriteTimeUtc(B + @"\b.bin", t);
            r = Scan(A, B, null, cache);
            Check(r.Groups.Count == 1 && GroupOf(r, "a.bin") == null, "内容被改、修改时间又被改回去：仍能发现已经不一样");
        }

        // ================================================================ 空文件夹

        static void Folders()
        {
            Console.WriteLine("[空文件夹] 删完重复文件后，清理变空的文件夹（用真正的回收站）");
            string d = Fresh("folders"), A = d + @"\A", B = d + @"\B";
            for (int i = 0; i < 12; i++) W(A + @"\keep" + i + ".bin", Rand(100 + i, 3000 + i));
            Func<int, byte[]> dup = i => Rand(100 + i, 3000 + i);
            W(B + @"\单独\p0.bin", dup(0));                                                       // 变空，删
            W(B + @"\一层\二层\三层\p1.bin", dup(1));                                              // 一串都变空，全删
            W(B + @"\有别的\p2.bin", dup(2)); W(B + @"\有别的\unique.txt", "只有这里有");           // 还有别的文件，留
            W(B + @"\有隐藏\p3.bin", dup(3)); W(B + @"\有隐藏\secret.txt", "x"); File.SetAttributes(B + @"\有隐藏\secret.txt", FileAttributes.Hidden);   // 留
            W(B + @"\缩略图\p4.bin", dup(4)); W(B + @"\缩略图\Thumbs.db", "t"); W(B + @"\缩略图\desktop.ini", "i");        // 只剩系统小文件，删
            File.SetAttributes(B + @"\缩略图\Thumbs.db", FileAttributes.Hidden | FileAttributes.System);
            File.SetAttributes(B + @"\缩略图\desktop.ini", FileAttributes.Hidden | FileAttributes.System);
            W(B + @"\套着空的\p5.bin", dup(5)); Directory.CreateDirectory(B + @"\套着空的\本来就空\更里面");               // 整个没有文件了，一起删
            Directory.CreateDirectory(B + @"\原来就空的");                                          // 和这次删除无关，留
            W(B + @"\后来又加\p6.bin", dup(6));                                                    // 对比之后有新文件放进来，留
            W(B + @"\只读属性\p7.bin", dup(7)); File.SetAttributes(B + @"\只读属性", FileAttributes.Directory | FileAttributes.ReadOnly);   // 删
            W(B + @"\带链接\p8.bin", dup(8)); W(d + @"\外面\重要.txt", "别动我"); RunCmd("mklink /J \"" + B + "\\带链接\\link\" \"" + d + "\\外面\"");   // 留
            W(B + @"\父\子1\p9.bin", dup(9)); W(B + @"\父\子2\p10.bin", dup(10)); W(B + @"\父\子2\别的.txt", "留着");   // 子1 删，父和子2 留
            W(B + @"\p11.bin", dup(11));                                                         // 直接在根目录里

            var r = Scan(A, B, null);
            Check(r.Groups.Count == 12 && !r.Handled, "12 组重复，实际 " + r.Groups.Count);
            Check(SetEq(r.GetEmptyFolders().Select(n => n.SelfAndBelow().Count() + n.RelDir), new[] { "1原来就空的", @"2套着空的\本来就空" }), "对比时发现原来就空的文件夹：" + string.Join("、", r.GetEmptyFolders().Select(n => n.RelDir)));
            CheckB(r);
            var plan = RemovalPlan.Build(r);
            var want = new[] { "单独", "一层", "缩略图", "套着空的", "后来又加", "只读属性", @"父\子1" };
            Check(SetEq(plan.Emptied.Select(n => n.RelDir), want), "事先预告会变空的：" + string.Join("、", plan.Emptied.Select(n => n.RelDir)));
            W(B + @"\后来又加\new.txt", "对比之后才放进来的");
            var rep = Remover.Run(r, plan, new RemoveOptions { CleanFolders = true }, new RemoveProgress(), CancellationToken.None, IntPtr.Zero);
            r.ApplyRemovals();
            foreach (var p in rep.FolderProblems) Console.WriteLine("        没删：" + p.Substring(B.Length + 1));
            foreach (var p in rep.Errors) Console.WriteLine("        出错：" + p);
            Check(rep.Recycled == 12 && rep.Failed == 0, "12 个文件进了回收站，实际 " + rep.Recycled + "，失败 " + rep.Failed);
            Check(InBin(B).Count == 14, "回收站里能找到 14 个（12 个副本 + Thumbs.db + desktop.ini），实际 " + InBin(B).Count);
            foreach (var x in new[] { "单独", "一层", "缩略图", "套着空的", "只读属性", @"父\子1" }) Check(!Directory.Exists(B + "\\" + x), "已删除：" + x);
            foreach (var x in new[] { "有别的", "有隐藏", "原来就空的", "后来又加", "带链接", "父", @"父\子2" }) Check(Directory.Exists(B + "\\" + x), "还保留：" + x);
            Check(rep.FoldersRemoved == 10, "一共删了 10 个文件夹（含里层的），实际 " + rep.FoldersRemoved);
            Check(File.Exists(B + @"\有别的\unique.txt") && File.Exists(B + @"\有隐藏\secret.txt") && File.Exists(B + @"\后来又加\new.txt") && File.Exists(B + @"\父\子2\别的.txt"), "其他文件都在");
            Check(File.Exists(d + @"\外面\重要.txt"), "链接指向的外面的文件没有动");
            Check(Directory.GetFiles(A).Length == 12 && r.Groups.Count == 0 && r.Handled, "A 里的 12 份原件都在，重复的都处理完了");
            Check(SetEq(r.GetEmptyFolders().Select(n => n.RelDir), new[] { "原来就空的", "后来又加" }), "刷新后的空文件夹列表：" + string.Join("、", r.GetEmptyFolders().Select(n => n.RelDir)));

            Console.WriteLine("[空文件夹] 用“删除空文件夹”按钮清理剩下的");
            rep = Remover.CleanOnly(r, r.GetEmptyFolders(), new RemoveProgress(), IntPtr.Zero);
            r.ApplyRemovals();
            Check(!Directory.Exists(B + @"\原来就空的") && rep.FoldersRemoved == 1, "原来就空的也删掉了");
            Check(File.Exists(B + @"\后来又加\new.txt") && rep.FolderProblems.Count == 1, "其实不空的，删之前会发现：" + rep.FolderProblems.Select(p => p.Substring(B.Length + 1)).FirstOrDefault());

            Console.WriteLine("[空文件夹] 全部删光时，保留你选的那个文件夹本身；不勾选清理时不动文件夹");
            string A2 = d + @"\A2", B2 = d + @"\B2", B3 = d + @"\B3";
            W(A2 + @"\1.bin", dup(0)); W(B2 + @"\1.bin", dup(0)); W(B2 + @"\sub\2.bin", dup(0)); W(B3 + @"\sub\2.bin", dup(0));
            r = Scan(A2, B2, null); CheckB(r);
            rep = Remove(r, new RemoveOptions { CleanFolders = true });
            Check(Directory.Exists(B2) && Directory.GetFileSystemEntries(B2).Length == 0 && r.TopB.IsEmpty, "B2 空了，但它自己还在");
            r = Scan(A2, B3, null); CheckB(r);
            rep = Remove(r, new RemoveOptions { CleanFolders = false });
            Check(Directory.Exists(B3 + @"\sub") && rep.FoldersRemoved == 0 && r.GetEmptyFolders().Count == 1, "没勾选清理：文件夹还在，并出现在空文件夹列表里");
            PurgeMine(d);
        }

        // ================================================================ 回收站

        static void Bin()
        {
            Console.WriteLine("[回收站] 太大的文件、总量超过容量时，绝不能悄悄永久删除");
            string d = Fresh("bin"), A = d + @"\A", B = d + @"\B";
            long cap = BinInfo.ForDir(d).Capacity;
            Check(BinInfo.ForDir(d).Available && cap > 0, "读到这个盘的回收站容量：" + Util.FormatSize(cap));
            // 用不占空间的稀疏文件；为了不真的去读几百 GB，直接拼出对比结果
            var r = new ScanResult { Options = new ScanOptions { RootA = A, RootB = B } };
            r.TopA = new FolderNode(Side.A, null, A, ""); r.TopB = new FolderNode(Side.B, null, B, "");
            Action<string, long> pair = (name, size) =>
            {
                var g = new DupGroup { Id = r.Groups.Count + 1, Size = size };
                foreach (var top in new[] { r.TopA, r.TopB })
                {
                    string p = Path.Combine(top.Path, name);
                    if (size < 1000) W(p, new string('x', (int)size)); else Sparse(p, size);
                    var f = new FileEntry { Side = top.Side, Folder = top, Name = name, Size = size, MTime = File.GetLastWriteTimeUtc(p).ToFileTimeUtc(), Group = g, Checked = top.Side == Side.B };
                    top.AddItem(); g.Files.Add(f); (top.Side == Side.A ? r.FilesA : r.FilesB).Add(f);
                }
                g.Refresh(); r.Groups.Add(g);
            };
            long part = cap / 5 * 2;                                    // 三个加起来是容量的 1.2 倍
            pair("s1.txt", 11); pair("v1.bin", part); pair("s2.txt", 12); pair("huge.bin", cap + (1L << 30)); pair("v2.bin", part); pair("s3.txt", 13); pair("v3.bin", part);
            var plan = RemovalPlan.Build(r);
            Check(plan.NoBin.Count == 1 && plan.NoBin[0].Name == "huge.bin", "事先认出 huge.bin 比回收站还大");
            Check(plan.Overflow() != null, "事先发现总大小超过了回收站容量");
            var rep = Remover.Run(r, plan, new RemoveOptions(), new RemoveProgress(), CancellationToken.None, IntPtr.Zero);
            var bin = InBin(B);
            Check(rep.Recycled == 6 && rep.Deleted == 0 && rep.KeptNoBin == 1 && rep.Failed == 0, string.Format("进回收站 {0}、永久删除 {1}、没动 {2}、失败 {3}", rep.Recycled, rep.Deleted, rep.KeptNoBin, rep.Failed));
            Check(SetEq(bin.Keys.Select(k => Path.GetFileName(k)), new[] { "s1.txt", "s2.txt", "s3.txt", "v1.bin", "v2.bin", "v3.bin" }), "回收站里真的能找到这 6 个：" + string.Join(", ", bin.Keys.Select(k => Path.GetFileName(k))));
            Check(File.Exists(B + @"\huge.bin"), "放不进回收站的 huge.bin 原样留着");
            r.ApplyRemovals();
            plan = RemovalPlan.Build(r);
            rep = Remover.Run(r, plan, new RemoveOptions { ForeverIfNoBin = true }, new RemoveProgress(), CancellationToken.None, IntPtr.Zero);
            Check(rep.Deleted == 1 && !File.Exists(B + @"\huge.bin") && File.Exists(A + @"\huge.bin"), "单独同意永久删除后才删掉，A 里的还在");
            PurgeMine(d);

            Console.WriteLine("[回收站] 被占用、对比后改动、只读、中途停止");
            d = Fresh("bin2"); A = d + @"\A"; B = d + @"\B";
            for (int i = 0; i < 8; i++) { W(A + "\\" + i + ".bin", Rand(200 + i, 2000 + i)); W(B + "\\" + i + ".bin", Rand(200 + i, 2000 + i)); }
            File.SetAttributes(B + @"\3.bin", FileAttributes.ReadOnly);
            r = Scan(A, B, null); CheckB(r);
            plan = RemovalPlan.Build(r);
            W(B + @"\1.bin", Rand(999, 2001));                          // 确认框开着的时候副本被改了
            File.Delete(A + @"\2.bin");                                 // 要保留的那份被删了
            using (new FileStream(B + @"\0.bin", FileMode.Open, FileAccess.Read, FileShare.Read))
                rep = Remover.Run(r, plan, new RemoveOptions(), new RemoveProgress(), CancellationToken.None, IntPtr.Zero);
            foreach (var e in rep.Errors) Console.WriteLine("        没删：" + e.Substring(B.Length + 1));
            Check(rep.Recycled == 5 && rep.Failed == 3, "8 个里 5 个进回收站、3 个没动，实际 " + rep.Recycled + " / " + rep.Failed);
            Check(File.Exists(B + @"\0.bin") && File.Exists(B + @"\1.bin") && File.Exists(B + @"\2.bin"), "被占用的、改过的、另一份已经没了的，都留着");
            Check(!File.Exists(B + @"\3.bin") && InBin(B).ContainsKey(B + @"\3.bin"), "只读文件也能进回收站");
            PurgeMine(d);

            d = Fresh("bin3"); A = d + @"\A"; B = d + @"\B";
            for (int i = 0; i < 300; i++) { W(A + "\\" + i + ".bin", Rand(3000 + i, 500 + i)); W(B + "\\" + i + ".bin", Rand(3000 + i, 500 + i)); }
            r = Scan(A, B, null); CheckB(r);
            plan = RemovalPlan.Build(r);
            var cts = new CancellationTokenSource(); var prog = new RemoveProgress();
            var watcher = new Thread(() => { while (prog.Done < 20) Thread.Sleep(1); cts.Cancel(); }); watcher.IsBackground = true; watcher.Start();
            rep = Remover.Run(r, plan, new RemoveOptions { CleanFolders = true }, prog, cts.Token, IntPtr.Zero);
            int left = Directory.GetFiles(B).Length;
            Check(rep.Canceled && rep.Recycled >= 20 && rep.Recycled < 300 && left == 300 - rep.Recycled && InBin(B).Count == rep.Recycled && rep.Failed == 0,
                string.Format("中途停止：进回收站 {0} 个，剩 {1} 个，数目对得上，没有误报失败", rep.Recycled, left));
            r.ApplyRemovals();
            Check(r.Groups.Count == left, "剩下的 " + left + " 组还在列表里，可以接着删");
            PurgeMine(d);
        }

        static void Alias()
        {
            Console.WriteLine("[同一个文件的两个路径] 就算没认出来，删除时也必须留得下一份");
            string d = Fresh("alias"), A = d + @"\A";
            for (int i = 0; i < 3; i++) W(A + "\\" + i + ".bin", Rand(300 + i, 5000 + i));
            string net = @"\\localhost\" + A[0] + "$" + A.Substring(2);
            if (!Directory.Exists(net)) { Console.WriteLine("  （这台电脑访问不了 " + net.Substring(0, 14) + "…，跳过这一组）"); return; }
            Check(BinInfo.ForDir(net).Available == false, "网络位置：认出没有回收站");
            var r = Scan(A, net, null);
            Console.WriteLine("        扫描阶段：groups=" + r.Groups.Count + " alias=" + r.AliasCount);
            // 假设扫描阶段完全没认出来：手工拼成“重复”，并且同意永久删除，看最后一道保险
            r = new ScanResult { Options = new ScanOptions { RootA = A, RootB = net }, TopA = new FolderNode(Side.A, null, A, ""), TopB = new FolderNode(Side.B, null, net, "") };
            for (int i = 0; i < 3; i++)
            {
                var g = new DupGroup { Id = i + 1, Size = 5000 + i };
                foreach (var top in new[] { r.TopA, r.TopB })
                {
                    var f = new FileEntry { Side = top.Side, Folder = top, Name = i + ".bin", Size = 5000 + i, MTime = File.GetLastWriteTimeUtc(A + "\\" + i + ".bin").ToFileTimeUtc(), Group = g, Checked = top.Side == Side.B };
                    top.AddItem(); g.Files.Add(f);
                }
                g.Refresh(); r.Groups.Add(g);
            }
            var rep = Remove(r, new RemoveOptions { ForeverIfNoBin = true, CleanFolders = true });
            Check(rep.Ok == 0 && rep.Failed == 3 && Directory.GetFiles(A).Length == 3, "3 个文件一个都没丢（删除被挡住 " + rep.Failed + " 个）");
        }

        // ================================================================ 移动

        static void Move()
        {
            Console.WriteLine("[移动] 按原来的结构放好、写记录、清理空文件夹");
            string d = Fresh("move"), A = d + @"\A", B = d + @"\B";
            for (int i = 0; i < 5; i++) W(A + "\\" + i + ".bin", Rand(400 + i, 2000 + i));
            W(B + @"\x\y\0.bin", Rand(400, 2000)); W(B + @"\x\1.bin", Rand(401, 2001)); W(B + @"\2.bin", Rand(402, 2002)); W(B + @"\z\3.bin", Rand(403, 2003)); W(B + @"\z\Thumbs.db", "t"); W(B + @"\z\4.bin", Rand(404, 2004));
            var stamp = new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(B + @"\2.bin", stamp);
            var r = Scan(A, B, null); CheckB(r);
            // 存放位置选成 A、B 的上一层：旧版会把文件“移动”到 B 自己里面
            var rep = Remove(r, new RemoveOptions { MoveTo = d, CleanFolders = true });
            Check(rep.Moved == 5 && rep.Failed == 0, "移走 5 个，实际 " + rep.Moved);
            Check(File.Exists(rep.DestDir + @"\B\x\y\0.bin") && File.Exists(rep.DestDir + @"\B\2.bin") && File.Exists(rep.DestDir + @"\B\z\Thumbs.db"), "保持原来的子文件夹结构：" + Path.GetFileName(rep.DestDir) + @"\B\x\y\0.bin");
            Check(File.GetLastWriteTimeUtc(rep.DestDir + @"\B\2.bin") == stamp, "修改时间保持不变");
            Check(Directory.Exists(B) && Directory.GetFileSystemEntries(B).Length == 0 && rep.FoldersRemoved == 3, "B 里变空的 3 个文件夹清掉了，B 自己还在");
            var log = File.ReadAllLines(rep.LogPath);
            Check(log.Length == 1 + 5 + 1 + 3, "移动记录 " + (log.Length - 1) + " 行（5 个文件 + 1 个 Thumbs.db + 3 个文件夹）");
            Check(Directory.GetFiles(A).Length == 5, "A 里的 5 份都在");

            string other = Environment.GetEnvironmentVariable("DUPTEST_OTHER_DISK");
            if (string.IsNullOrEmpty(other)) { Console.WriteLine("  （没有给另一块硬盘的位置，跳过跨硬盘移动）"); return; }
            Console.WriteLine("[移动] 跨硬盘：按字节显示进度，可以中途停止");
            d = Fresh("move2"); A = d + @"\A"; B = d + @"\B";
            var big = new byte[64 * 1024 * 1024]; new Random(1).NextBytes(big);
            for (int i = 0; i < 4; i++) { big[0] = (byte)i; W(A + "\\big" + i, big); W(B + @"\s\big" + i, big); }
            string dest = Path.Combine(other, "moved");
            r = Scan(A, B, null); CheckB(r);
            var plan = RemovalPlan.Build(r);
            var cts = new CancellationTokenSource(); var prog = new RemoveProgress();
            long mid = 0;
            var watcher = new Thread(() => { while (true) { long b = Interlocked.Read(ref prog.BytesDone); if (b > 100L * 1024 * 1024) { mid = b; cts.Cancel(); return; } Thread.Sleep(0); } }); watcher.IsBackground = true; watcher.Start();
            rep = Remover.Run(r, plan, new RemoveOptions { MoveTo = dest, CleanFolders = true }, prog, cts.Token, IntPtr.Zero);
            int stay = Directory.GetFiles(B, "*", SearchOption.AllDirectories).Length, there = Directory.GetFiles(rep.DestDir + @"\B", "*", SearchOption.AllDirectories).Length;
            Check(rep.Canceled && rep.Moved < 4 && stay == 4 - rep.Moved && there == rep.Moved && rep.Failed == 0, "移到一半停止：移走 " + rep.Moved + " 个，原处还有 " + stay + " 个，没有半截文件");
            Check(mid % (64 * 1024 * 1024) != 0, "进度是按字节走的（停在 " + Util.FormatSize(mid) + "）");
            r.ApplyRemovals(); CheckB(r);
            rep = Remove(r, new RemoveOptions { MoveTo = dest, CleanFolders = true });
            Check(!Directory.Exists(B + @"\s") && Directory.GetFiles(dest, "big*", SearchOption.AllDirectories).Length == 4, "接着移完，4 个都在另一块硬盘上");
            var got = File.ReadAllBytes(Directory.GetFiles(dest, "big3", SearchOption.AllDirectories)[0]);
            Check(got.SequenceEqual(big), "移过去的内容一字节不差");

            // 正在运行的程序可以复制，但删不掉；这时 Windows 的移动功能照样返回成功
            Console.WriteLine("[移动] 跨硬盘：一个正被别的程序打开着，一个是正在运行的程序");
            d = Fresh("move3"); A = d + @"\A"; B = d + @"\B";
            byte[] exe = File.ReadAllBytes(System.Reflection.Assembly.GetExecutingAssembly().Location);
            for (int i = 0; i < 4; i++) { var data = i == 2 ? exe : Rand(600 + i, 3000 + i); W(A + "\\" + i + ".bin", data); W(B + "\\s" + i + "\\" + i + ".bin", data); }
            r = Scan(A, B, null); CheckB(r);
            IntPtr running = LoadLibraryExW(B + @"\s2\2.bin", IntPtr.Zero, 0x20);
            using (new FileStream(B + @"\s1\1.bin", FileMode.Open, FileAccess.Read, FileShare.Read))
                rep = Remove(r, new RemoveOptions { MoveTo = dest, CleanFolders = true });
            foreach (var e in rep.Errors) Console.WriteLine("        没移：" + e.Substring(B.Length + 1));
            Check(running != IntPtr.Zero && rep.Moved == 2 && rep.Failed == 2 && rep.FoldersRemoved == 2, "移走 " + rep.Moved + " 个，没移成 " + rep.Failed + " 个，清掉 " + rep.FoldersRemoved + " 个空文件夹");
            Check(File.ReadAllBytes(B + @"\s1\1.bin").SequenceEqual(Rand(601, 3001)) && File.ReadAllBytes(B + @"\s2\2.bin").SequenceEqual(exe), "没移成的两个完好地留在原处");
            Check(Directory.GetFiles(rep.DestDir, "*.bin", SearchOption.AllDirectories).Length == 2, "另一块硬盘上没有多出一份");
            Check(r.Groups.Count == 2 && r.Groups.All(g => g.Files.Count == 2), "它们还在列表里，关掉那个程序后可以再移");
            FreeLibrary(running);
            rep = Remove(r, new RemoveOptions { MoveTo = dest, CleanFolders = true });
            Check(rep.Moved == 2 && rep.Failed == 0 && Directory.GetFileSystemEntries(B).Length == 0, "不再占用之后，剩下的 2 个也移走了");
            Wipe(dest);
        }

        // ================================================================ 超长路径、特殊名字

        static void Long()
        {
            Console.WriteLine("[超长路径] 超过 260 个字符也能对比、移动、清理");
            string d = Fresh("long"), A = d + @"\A", B = d + @"\B";
            string deep = B;
            while (deep.Length < 400) deep += @"\很长的文件夹名字_" + new string('n', 40);
            FileIo.CreateDirs(deep);
            W(A + @"\a.bin", Rand(500, 5000)); W(A + @"\b.bin", Rand(501, 300 * 1024));
            W(d + @"\t1", Rand(500, 5000)); W(d + @"\t2", Rand(501, 300 * 1024));
            FileIo.Move(d + @"\t1", deep + @"\copy.bin", null); FileIo.Move(d + @"\t2", deep + @"\copy2.bin", null);
            var r = Scan(A, B, null);
            Check(r.Groups.Count == 2 && r.Skipped.Count == 0, "路径长度 " + (deep.Length + 9) + "：找到 " + r.Groups.Count + " 组，跳过 " + r.Skipped.Count);
            foreach (var f in GroupOf(r, "a.bin").Files) f.Checked = f.Side == Side.B;
            var rep = Remove(r, new RemoveOptions { CleanFolders = true });
            bool gone = FileIo.IsGone(deep + @"\copy.bin");
            Check(gone ? rep.Recycled == 1 && InBin(B).Count == 1 : rep.Failed == 1, "放进回收站：" + (gone ? "成功，回收站里能找到" : "系统不支持，文件没动，并说明了原因"));
            CheckB(r);
            int n = r.Groups.Count;
            rep = Remove(r, new RemoveOptions { MoveTo = d + @"\out", CleanFolders = true });
            Check(rep.Moved == n && rep.Failed == 0 && Directory.GetFileSystemEntries(B).Length == 0, "移走 " + rep.Moved + " 个，清掉 " + rep.FoldersRemoved + " 层空文件夹");
            PurgeMine(d);

            Console.WriteLine("[特殊名字] 末尾带空格或点的文件夹（从别的系统拷来的）");
            string A2 = d + @"\A2", B2 = d + @"\B2";
            W(A2 + @"\1.bin", Rand(502, 4000)); FileIo.CreateDirs(B2 + @"\末尾有空格 "); W(d + @"\t3", Rand(502, 4000)); FileIo.Move(d + @"\t3", B2 + @"\末尾有空格 \点结尾.", null);
            r = Scan(A2, B2, null);
            Check(r.Groups.Count == 1 && r.Skipped.Count == 0, "能读、能配对");
            CheckB(r);
            rep = Remove(r, new RemoveOptions { MoveTo = d + @"\out2", CleanFolders = true });
            Check(rep.Moved == 1 && !FileIo.DirExists(B2 + @"\末尾有空格 "), "能移走、能清理");
        }

        static void Speed()
        {
            Console.WriteLine("[速度] 两边各 2000 个文件，其中 1000 对内容相同但改了名");
            string d = Fresh("speed"), pa = d + @"\A", pb = d + @"\B";
            for (int i = 0; i < 2000; i++)
            {
                var data = Rand(1000 + i, 48 * 1024);
                W(Path.Combine(pa, "d" + (i % 20), "file" + i + ".dat"), data);
                if (i < 1000) W(Path.Combine(pb, "x" + (i % 7), "copy_of_" + i + ".dat"), data);
                else W(Path.Combine(pb, "y", "other" + i + ".dat"), Rand(9000 + i, 48 * 1024));
            }
            var sw = Stopwatch.StartNew();
            var r = Scan(pa, pb, null);
            Check(r.Groups.Count == 1000, "1000 组，实际 " + r.Groups.Count + "，用时 " + sw.ElapsedMilliseconds + " ms");
            var a = DiskInfo.Detect(pa);
            Console.WriteLine("        测试目录所在硬盘：" + a.Kind + "（" + a.Key + "）");
        }

        [STAThread]
        static void Lang()
        {
            Console.WriteLine("语言");
            Exception e = new FileError(() => L.T("en", "zh"));
            Check(e.Message == "zh" && FileIo.Message(5) == "没有权限", "中文");
            L.Zh = false;
            try
            {
                Check(e.Message == "en" && FileIo.Message(5) == "access denied", "同一个错误，切换后变成英文");
                Check(L.F("{0:N0} {0:file|files}", "", 1) == "1 file" && L.F("{0:N0} {0:file|files}", "", 0) == "0 files" && L.F("{0:N0} {0:file|files}, {1}", "", 1234, "a|b") == 1234.ToString("N0") + " files, a|b", "英文单数、复数");
                Check(Util.FormatDuration(TimeSpan.FromSeconds(1.5)) == "1 second" && Util.FormatDuration(TimeSpan.FromSeconds(3700)) == "1 h 1 min", "英文时间");
            }
            finally { L.Zh = true; }
        }

        static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            root = Path.GetFullPath(args[0]);
            L.Zh = true;
            var all = new Dictionary<string, Action> { { "lang", Lang }, { "core", Core }, { "cache", Cache }, { "folders", Folders }, { "bin", Bin }, { "alias", Alias }, { "move", Move }, { "long", Long }, { "speed", Speed } };
            foreach (var name in args.Length > 1 ? args.Skip(1) : all.Keys)
            {
                try { all[name](); }
                catch (Exception ex) { Check(false, name + " 出现异常：" + ex); }
            }
            Console.WriteLine();
            Console.WriteLine(failed == 0 ? "ALL PASSED (" + passed + ")" : failed + " FAILED, " + passed + " passed");
            return failed == 0 ? 0 : 1;
        }
    }
}
