using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace FolderDupFinder
{
    /// <summary>
    /// 界面自测，不在正式版里。和 src\*.cs 一起编译，加上 /define:SELFTEST。
    /// 窗口放在屏幕外面，照真实的点击流程走一遍，每一步存一张图和一行记录。
    /// 几个一起跑时用 --at 把窗口错开，不然模拟的点击会落到别的窗口上。
    /// 用法：exe --selftest A B 输出目录 移动目标 [--scale=1.5] [--size=宽x高] [--at=横坐标] [--lang=zh]
    /// </summary>
    sealed partial class MainForm
    {
        bool testing, testForever, testInDialog;
        string testA, testB, testOut, testDest;
        int testDialogs;
        readonly StringBuilder testLog = new StringBuilder();

        void Note(string s)
        {
            testLog.AppendLine(s.Replace("\n", " / "));
            if (!L.Zh && Glued(s)) testLog.AppendLine("  FAIL  英文标点后面少了空格");
        }

        public void EnableSelfTest(string[] args)
        {
            int i = Array.IndexOf(args, "--selftest");
            if (i < 0) return;
            testing = true;
            Application.ThreadException += (s, e) => Note("EXCEPTION 界面出错：" + e.Exception);     // 记下来，不弹窗口等人点
            testA = args[i + 1]; testB = args[i + 2]; testOut = args[i + 3]; testDest = args[i + 4];
            foreach (var a in args.Where(x => x.StartsWith("--size=")))
            {
                var p = a.Substring(7).Split('x');
                MinimumSize = Size.Empty;
                Size = new Size(Theme.S(int.Parse(p[0])), Theme.S(int.Parse(p[1])));
            }
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-4000, -9000);
            foreach (var a in args.Where(x => x.StartsWith("--at="))) Left = int.Parse(a.Substring(5));
            ShowInTaskbar = false;
            Shown += async delegate
            {
                Directory.CreateDirectory(testOut);
                WatchForHang();
                try { await RunSelfTest(); Note("DONE"); }
                catch (Exception ex) { Note("EXCEPTION " + ex); }
                File.WriteAllText(Path.Combine(testOut, "selftest.log"), testLog.ToString(), new UTF8Encoding(true));
                // 最后在对比进行到一半时关窗口：应该停下来，然后自己退出。没退出的话，运行脚本会等到超时
                string big = Environment.GetEnvironmentVariable("DUPTEST_BIG");
                if (!string.IsNullOrEmpty(big))
                {
                    pathA.Box.Text = big + "\\A"; pathB.Box.Text = big + "\\B";
                    Start();
                    await Task.Delay(150);
                    File.AppendAllText(Path.Combine(testOut, "selftest.log"), "关窗口时" + (busy ? "正在对比" : "已经空闲"), new UTF8Encoding(false));
                }
                Close();
            };
        }

        /// <summary>超过 15 秒没有进展，就把界面线程停在哪里记到 hang.txt。</summary>
        void WatchForHang()
        {
            var ui = Thread.CurrentThread;
            var watch = new Thread(() =>
            {
                for (int last = -1, still = 0; still < 15; Thread.Sleep(1000))
                {
                    int now = testLog.Length;
                    still = now == last ? still + 1 : 0;
                    last = now;
                }
                var p = scanProg;
                string text = "busy=" + busy + " 对话框=" + testInDialog + (p == null ? "" : " 步骤=" + p.Stage + " 文件=" + p.FilesDone + "/" + p.FilesTotal + " 正在处理=" + p.Current) + "\r\n";
#pragma warning disable 618
                ui.Suspend();
                try { text += new System.Diagnostics.StackTrace(ui, false); }
                finally { ui.Resume(); }
#pragma warning restore 618
                File.WriteAllText(Path.Combine(testOut, "hang.txt"), text + "\r\n" + testLog, new UTF8Encoding(true));
            });
            watch.IsBackground = true;
            watch.Start();
        }

        async Task Idle() { await Task.Delay(60); while (busy || testInDialog) await Task.Delay(30); await Task.Delay(60); }

        void State(string what)
        {
            Note(string.Format("{0}: 组={1} 显示行={2} 仅A={3} 仅B={4} 空文件夹={5} 跳过={6} 勾选={7} | {8} | 状态：{9}", what, result == null ? -1 : result.Groups.Count, dupRows.Count,
                onlyA.Shown.Count, onlyB.Shown.Count, emptyShown.Count, skipShown.Count, dupRows.Count(r => r.File.Checked), lblChecked.Text, lblStatus.Text));
        }

        async Task RunSelfTest()
        {
            await Task.Delay(200);
            Fits(this, "开始画面");
            Note("scale=" + Theme.Scale + " size=" + Size);
            Snap(this, "01_intro");
            pathA.Box.Text = testA; pathB.Box.Text = testB;
            Start(); await Idle();
            State("对比"); Note("总览：" + overview.AccessibleName);
            for (int i = 0; i < 100 && (FileIcons.For("a.jpg") == null || FileIcons.Folder == null); i++) await Task.Delay(50);
            Expect(FileIcons.For("a.jpg") != null && FileIcons.Folder != null, "文件图标在单独的线程里取到");
            Snap(this, "02_result");
            overview.ShowProgress(L.T("Step 3 of 3: comparing full content", "第 3 步，共 3 步：核对完整内容"), 0.63, L.T("1,234 / 5,678 files, 8.12 GB / 12.9 GB, 1.35 GB per second, about 24 seconds left", "1,234 / 5,678 个文件，8.12 GB / 12.9 GB，每秒 1.35 GB，大约还要 24 秒"), testA + "\\2023 夏天\\视频\\海边日落_4K.mp4");
            btnStop.Visible = btnStop.Enabled = true; btnStart.Visible = false;
            Snap(this, "03_progress");
            btnStop.Visible = false; btnStart.Visible = true;
            overview.ShowResult(result, onlyA.All, onlyB.All);

            Fits(this, "有结果时");
            await HandsOn();
            await SwitchTwice();
            CheckSide(Side.B); State("保留A勾选B"); Snap(this, "04_checked");
            CheckSide(Side.A); State("保留B勾选A");
            KeepBest((x, y) => x.Name.Length.CompareTo(y.Name.Length)); State("留名字最短");
            Note("  留下：" + string.Join("、", result.Groups.Select(g => g.Files.First(f => !f.Checked).Name)));
            ClearChecks();
            var dir = result.FilesB.Select(f => f.Folder).First(n => !n.IsRoot);
            CheckFolder(dir, false); State("勾选文件夹 " + dir.RelDir);
            ClearChecks();
            foreach (var g in result.Groups) foreach (var f in g.Files) f.Checked = true;
            UpdateChecked(); State("全勾上");
            RemoveChecked(false); await Idle();
            ClearChecks();

            txtFilter.Box.Text = "IMG"; SetFilter(); State("筛选 IMG"); Snap(this, "05_filter");
            txtFilter.Box.Text = ""; SetFilter();
            SetNameMode(2); State("只看不同名"); SetNameMode(0);
            int shot = 6;
            foreach (var t in new[] { tabA, tabB, tabEmpty, tabSkip }) { t.Checked = true; await Task.Delay(50); Fits(this, t.Text); Snap(this, "0" + shot++ + "_tab"); }
            tabDup.Checked = true;
            WriteCsv(Path.Combine(testOut, "report.csv"));

            // 先删一半（其中一部分被筛选条件藏着），再移走另一半
            CheckSide(Side.B);
            foreach (var g in result.Groups.Where(x => x.Id % 2 == 0)) foreach (var f in g.Files) f.Checked = false;
            txtFilter.Box.Text = "IMG"; SetFilter();
            RemoveChecked(false); await Idle(); State("删除后"); Snap(this, "20_after_delete");
            txtFilter.Box.Text = ""; SetFilter();
            CheckSide(Side.B);
            RemoveChecked(true); await Idle(); State("移走后"); Note("总览：" + overview.AccessibleName);
            tabEmpty.Checked = true; Snap(this, "21_empty_left");
            CleanEmpty(emptyShown.ToList()); await Idle(); State("清空文件夹后");

            // 没有回收站的位置：只能永久删除，要单独同意。用 \\localhost 上的管理共享来模拟网络位置
            string net = Environment.GetEnvironmentVariable("DUPTEST_NET");
            if (!string.IsNullOrEmpty(net))
            {
                pathA.Box.Text = Path.Combine(testA, "..", "netA"); pathB.Box.Text = net;
                Start(); await Idle();
                CheckSide(Side.B); State("网络位置");
                RemoveChecked(false); await Idle(); State("不同意永久删除");
                testForever = true;
                CheckSide(Side.B); RemoveChecked(false); await Idle(); State("同意永久删除");
                testForever = false;
            }

            pathA.Box.Text = testA; pathB.Box.Text = "";
            Start(); await Idle(); State("只在 A 内部"); Snap(this, "30_single");

            // 停止：回到开始的样子，不留旧结果
            string big = Environment.GetEnvironmentVariable("DUPTEST_BIG");
            if (!string.IsNullOrEmpty(big))
            {
                pathA.Box.Text = big + "\\A"; pathB.Box.Text = big + "\\B";
                Start(); await Task.Delay(250); Snap(this, "31_running"); StopWork(); await Idle(); State("停止"); Snap(this, "32_stopped");
                var bar = (Thread)typeof(TaskbarProgress).GetField("worker", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).GetValue(null);
                Expect(bar != null && bar.IsAlive, "任务栏进度在单独的线程里更新");
            }
            string rows = Environment.GetEnvironmentVariable("DUPTEST_ROWS");
            if (!string.IsNullOrEmpty(rows)) Stress(int.Parse(rows));

            pathB.Box.Text = pathA.Box.Text; Start(); await Idle();
            pathA.Box.Text = "Z:\\没有这个"; Start(); await Idle();
        }

        // ---------------------------------------------------------------- 真的点鼠标、按键盘

        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

        [DllImport("user32.dll")]
        static extern IntPtr WindowFromPoint(Point p);

        void ClickAt(Control c, Point p)
        {
            var top = WindowFromPoint(c.PointToScreen(p));      // 这个位置被别的窗口挡住时，系统不会算作点击
            if (top != c.Handle) Note("点击位置不对或被挡住：" + p + " 屏幕上 " + c.PointToScreen(p) + " 最上面的窗口=" + top + " 应该是=" + c.Handle + " 窗口在 " + Bounds);
            var at = (IntPtr)(p.Y << 16 | (p.X & 0xFFFF));
            SendMessage(c.Handle, 0x200, IntPtr.Zero, at);
            SendMessage(c.Handle, 0x201, (IntPtr)1, at);
            SendMessage(c.Handle, 0x202, IntPtr.Zero, at);
            Application.DoEvents();
        }

        static void Press(Control c, Keys k)
        {
            SendMessage(c.Handle, 0x100, (IntPtr)(int)k, IntPtr.Zero);
            SendMessage(c.Handle, 0x101, (IntPtr)(int)k, IntPtr.Zero);
            Application.DoEvents();
        }

        static Point Middle(Rectangle r) { return new Point(r.X + r.Width / 2, r.Y + r.Height / 2); }
        Point CellAt(int col, int row) { return Middle(gridDup.GetCellDisplayRectangle(col, row, true)); }
        int CheckedCount { get { return dupRows.Count(r => r.File.Checked); } }

        void Expect(bool ok, string what) { Note((ok ? "  PASS  " : "  FAIL  ") + what); }

        void Drop(Field target, params string[] paths)
        {
            DropFolders(new DragEventArgs(new DataObject(DataFormats.FileDrop, paths), 0, 0, 0, DragDropEffects.Copy, DragDropEffects.Copy), target);
        }

        async Task HandsOn()
        {
            ClickAt(gridDup, CellAt(ColCheck, 1));
            Expect(CheckedCount == 1 && dupRows[1].File.Checked, "点方框：勾上这一行");
            ClickAt(gridDup, CellAt(ColName, 2));
            Expect(CheckedCount == 1 && gridDup.SelectedIndices().SequenceEqual(new[] { 2 }), "点文件名：只选中，不勾选");
            ClickAt(gridDup, CellAt(ColCheck, 1));
            Expect(CheckedCount == 0, "再点一次方框：取消勾选");

            gridDup.ClearSelection();
            foreach (int i in new[] { 1, 3, 4 }) gridDup.Rows[i].Selected = true;
            Press(gridDup, Keys.Space);
            Expect(CheckedCount == 3 && dupRows[3].File.Checked, "空格键：选中的 3 行都勾上");
            Press(gridDup, Keys.Space);
            Expect(CheckedCount == 0, "再按空格键：都取消");

            ClickAt(gridDup, CellAt(ColSize, -1));
            var sizes = dupRows.Where(r => r.First).Select(r => r.Group.Size).ToList();
            Expect(sizes.SequenceEqual(sizes.OrderByDescending(x => x)), "点“大小”标题：从大到小");
            ClickAt(gridDup, CellAt(ColSize, -1));
            sizes = dupRows.Where(r => r.First).Select(r => r.Group.Size).ToList();
            Expect(sizes.SequenceEqual(sizes.OrderBy(x => x)), "再点一次：从小到大");
            ClickAt(gridDup, CellAt(ColGroup, -1));
            Expect(dupRows[0].Group.Id == 1, "点“组”标题：回到原来的顺序");

            ClickAt(tabEmpty, new Point(tabEmpty.Width / 2, tabEmpty.Height / 2));
            Expect(tabEmpty.Checked && tabEmpty.Page.Visible && !tabDup.Page.Visible, "点页签：切换页面");
            Snap(this, "03_tab_clicked");       // 屏幕外的窗口不会自动重画，先画一次，总览才知道每一段在哪
            ClickAt(overview, new Point(Theme.S(60), Theme.S(52)));
            Expect(tabA.Checked, "点总览横条左边那段：切到“仅 A 有”");
            ClickAt(overview, new Point(overview.Width * 4 / 10, Theme.S(52)));
            Expect(tabDup.Checked, "点横条中间那段：切到“内容相同的文件”");
            ClickAt(overview, new Point(overview.Width - Theme.S(30), Theme.S(52)));
            Expect(tabB.Checked, "点横条右边那段：切到“仅 B 有”");
            ClickAt(overview, new Point(Theme.S(60), Theme.S(84)));
            Expect(tabA.Checked, "点横条下面的文字，效果一样");
            tabDup.Checked = true;

            txtFilter.Box.Text = "VID";
            await Task.Delay(400);
            Expect(dupRows.Count == 2 && result.Groups.Count == 17, "输入筛选：过一会儿自动生效，显示整组");
            Press(txtFilter.Box, Keys.Escape);
            Expect(txtFilter.Box.Text == "" && dupRows.Count == 35, "Esc：清掉筛选");

            Drop(null, testB, testA);
            Expect(pathA.Box.Text == testB && pathB.Box.Text == testA, "拖进两个文件夹：A、B 都填上");
            pathA.Box.Text = pathB.Box.Text = "";
            Drop(null, testA); Drop(null, testB);
            Expect(pathA.Box.Text == testA && pathB.Box.Text == testB, "一个一个拖到窗口上：先填 A，再填 B");
            Drop(pathB, Path.Combine(testA, "2024 春节", "红包.jpg"));
            Expect(pathB.Box.Text == Path.Combine(testA, "2024 春节"), "拖进一个文件：用它所在的文件夹");
            pathB.Box.Text = "\"" + testB + "\"";
            var before = result;
            Press(pathB.Box, Keys.Enter);
            await Idle();
            Expect(result != before && result != null, "路径框里按回车（路径带引号）：开始对比");
            Expect(result != null && result.Groups.Count == 17 && result.Reused > 0, "重新对比：结果一样，沿用了 " + (result == null ? 0 : result.Reused) + " 个文件的指纹");
        }

        /// <summary>点语言按钮切过去再切回来：文字全换掉，填好的内容、结果和勾选都不变。</summary>
        async Task SwitchTwice()
        {
            CheckSide(Side.B);
            chkWithin.Checked = true;
            SetNameMode(2);
            txtFilter.Box.Text = "IMG"; SetFilter();
            tabSkip.Checked = true;
            if (!L.Zh) Expect(!HasChinese(lblStatus.Text), "英文的状态文字：" + lblStatus.Text);
            Status("");         // 切换语言时会清空它
            bool zh = L.Zh;
            string rows = dupRows.Count + "/" + CheckedCount;
            var same = result;
            var texts = new List<string>();
            for (int i = 0; i < 2; i++)
            {
                texts.Add(string.Join("|", AllTexts()));
                ClickAt(btnLang, new Point(btnLang.Width / 2, btnLang.Height / 2));
                await Task.Delay(100);
                Expect(L.Zh == (i == 0 ? !zh : zh) && Text == AppName, "点语言按钮：换成" + (L.Zh ? "中文" : "英文"));
                Expect(result == same && dupRows.Count + "/" + CheckedCount == rows && tabSkip.Checked && tabSkip.Page.Visible && chkWithin.Checked && nameMode == 2
                    && txtFilter.Box.Text == "IMG" && pathA.Box.Text == testA, "切换后，路径、选项、筛选、页面、结果和勾选都还在");
                if (!L.Zh) Expect(!AllTexts().Any(HasChinese), "英文界面里没有漏翻的：" + string.Join("|", AllTexts().Where(HasChinese)));
                if (!L.Zh) Expect(!AllTexts().Any(Glued), "英文标点后面有空格：" + string.Join("|", AllTexts().Where(Glued)));
                Fits(this, "切换语言后");
                Snap(this, "50_switched_" + i);
            }
            Expect(texts[0] != texts[1] && string.Join("|", AllTexts()) == texts[0], "切回来以后，文字和原来一样");
            tabDup.Checked = true;
            chkWithin.Checked = false;
            SetNameMode(0);
            txtFilter.Box.Text = ""; SetFilter();
            ClearChecks();
        }

        static bool Glued(string s) { return System.Text.RegularExpressions.Regex.IsMatch(s, @"[a-z\d][.,:;](?=[A-Z])|[A-Za-z)][,:;](?=\w)|[A-Za-z)]\.(?=\d)|\d[,:;](?=[A-Za-z])"); }
        static bool HasChinese(string s) { return s.Any(c => c >= 0x3000 && c <= 0x9FFF || c >= 0xFF00 && c <= 0xFFEF); }

        /// <summary>界面上所有固定的文字，包括没显示的页面、表头和跳过的原因；不含文件名、路径和语言按钮。</summary>
        List<string> AllTexts()
        {
            var list = new List<string> { Text, overview.AccessibleName, lblChecked.Text };
            list.AddRange(result.Skipped.Select(x => x.Reason).Where(x => !x.Contains("\\")));
            list.AddRange(onlyA.All.Concat(onlyB.All).Select(x => x.Note));
            list.AddRange(emptyAll.Select(EmptyNote));
            var todo = new Stack<Control>(Controls.Cast<Control>());
            while (todo.Count > 0)
            {
                var c = todo.Pop();
                if (c is Field || c == btnLang) continue;
                var g = c as Grid;
                if (g != null)
                {
                    list.Add(g.EmptyText);
                    foreach (DataGridViewColumn col in g.Columns) list.Add(col.HeaderText);
                    if (g.ContextMenuStrip != null) foreach (ToolStripItem it in g.ContextMenuStrip.Items) list.Add(it.Text);
                    continue;
                }
                if (c is Label || c is ButtonBase) list.Add(c.Text);
                foreach (Control x in c.Controls) todo.Push(x);
            }
            foreach (var m in new[] { MakeKeepMenu(), MakeNameMenu() }) foreach (ToolStripItem it in m.Items) list.Add(it.Text);
            return list;
        }

        /// <summary>检查有没有被切掉的：按钮、页签、选项和表头都要整个看得见。</summary>
        void Fits(Form f, string where)
        {
            Application.DoEvents();
            var bad = new List<string>();
            var todo = new Stack<Control>(f.Controls.Cast<Control>());
            while (todo.Count > 0)
            {
                var c = todo.Pop();
                if (!c.Visible) continue;
                foreach (Control x in c.Controls) todo.Push(x);
                var g = c as Grid;
                if (g != null)
                    foreach (DataGridViewColumn col in g.Columns)
                        if (Draw.Measure(col.HeaderText, Theme.Font).Width > col.Width - Theme.S(14)) bad.Add("表头 " + col.HeaderText);
                        else if (col.SortMode == DataGridViewColumnSortMode.Programmatic && Grid.ArrowX(col, new Rectangle(0, 0, col.Width, 1)) < 0) bad.Add("排序箭头 " + col.HeaderText);
                if (!(c is ButtonBase || c is Label) || c.Text.Length == 0) continue;
                if ((c is Btn || c is Tab) && c.Width < c.GetPreferredSize(Size.Empty).Width) bad.Add("太窄 " + c.Text);
                if (c is Label && !((Label)c).AutoSize && Draw.Measure(c.Text, c.Font).Width > c.Width) bad.Add("放不下 " + c.Text);
                var r = c.RectangleToScreen(c.ClientRectangle);
                for (var p = c.Parent; p != null; p = p.Parent)
                    if (!p.RectangleToScreen(p.ClientRectangle).Contains(r)) { bad.Add("超出 " + c.Text); break; }
            }
            Expect(bad.Count == 0, where + "：文字都放得下 " + string.Join("；", bad));
        }

        /// <summary>造一份很大的假结果，量一量各种操作会让界面停顿多久。</summary>
        void Stress(int n)
        {
            var r = new ScanResult { Options = new ScanOptions { RootA = "C:\\A", RootB = "C:\\B" }, TopA = new FolderNode(Side.A, null, "C:\\A", ""), TopB = new FolderNode(Side.B, null, "C:\\B", "") };
            var rnd = new Random(1);
            var dirs = new List<FolderNode>();
            foreach (var top in new[] { r.TopA, r.TopB })
                for (int i = 0; i < 2000; i++) dirs.Add(new FolderNode(top.Side, top, top.Path + "\\照片 " + i, "照片 " + i));
            r.Folders.AddRange(dirs);
            for (int i = 0; i < n / 2; i++)
            {
                var g = new DupGroup { Id = i + 1, Size = rnd.Next(1, 9999999), Hash = "x" };
                for (int s = 0; s < 2; s++)
                {
                    var d = dirs[s * 2000 + rnd.Next(2000)];
                    var f = new FileEntry { Side = d.Side, Folder = d, Name = "IMG_" + rnd.Next(1000000) + ".jpg", Size = g.Size, MTime = 133000000000000000L + rnd.Next(), Group = g };
                    d.AddItem();
                    g.Files.Add(f);
                    (s == 0 ? r.FilesA : r.FilesB).Add(f);
                }
                g.Refresh();
                r.Groups.Add(g);
            }
            result = r;
            dupSortCol = ColGroup;
            Timed("显示结果", () => { RebuildAll(null); overview.ShowResult(r, onlyA.All, onlyB.All); });
            Timed("画出来", () => Snap(this, "40_huge"));
            Timed("保留A勾选B", () => CheckSide(Side.B));
            Timed("勾选一个", UpdateChecked);
            Timed("筛选", () => { txtFilter.Box.Text = "99"; SetFilter(); });
            Timed("取消筛选", () => { txtFilter.Box.Text = ""; SetFilter(); });
            Timed("按文件名排序", () => { dupSortCol = ColName; RebuildDupRows(); });
            Timed("预测空文件夹", () => r.PredictEmptied(r.FilesB));
            Timed("去掉已删的", () => { r.MarkRemoved(r.FilesB.Take(n / 4).ToList()); r.ApplyRemovals(); RebuildAll(null); });
            result = null;
            dupSortCol = ColGroup;
            RebuildAll(null);
        }

        void Timed(string what, Action a)
        {
            var w = System.Diagnostics.Stopwatch.StartNew();
            a();
            Application.DoEvents();
            Note(string.Format("  [{0:N0} 毫秒] {1}", w.ElapsedMilliseconds, what));
        }

        bool TestDialog(Form d)
        {
            d.StartPosition = FormStartPosition.Manual;
            d.Location = Location;
            testInDialog = true;    // 截图时会处理消息，别让自测流程趁机往下走
            var rd = d as RemoveDialog;
            if (rd != null && testForever) rd.Forever = true;
            d.Show(this);
            testDialogs++;
            Snap(d, "dialog_" + testDialogs.ToString("00"));
            Fits(d, "对话框 " + testDialogs);
            Note("[对话框 " + testDialogs + "] " + string.Join(" | ", TextsOf(d)));
            d.Hide();
            testInDialog = false;
            return rd == null || rd.Ready;
        }

        static IEnumerable<string> TextsOf(Control c)
        {
            foreach (Control x in c.Controls)
            {
                if (!x.Visible) continue;
                var list = x as ListBox;
                if (list != null) { yield return "{" + string.Join("; ", list.Items.Cast<object>()) + "}"; continue; }
                var chk = x as CheckBox;
                if (chk != null) { yield return (chk.Checked ? "[x] " : "[ ] ") + chk.Text; continue; }
                if (x is Btn) { yield return "<" + x.Text + (x.Enabled ? "" : " 不可点") + ">"; continue; }
                if (x.Text.Length > 0 && x.Controls.Count == 0) yield return x.Text;
                foreach (var t in TextsOf(x)) yield return t;
            }
        }

        void Snap(Form f, string name)
        {
            Application.DoEvents();
            using (var bmp = new Bitmap(f.Width, f.Height))
            {
                f.DrawToBitmap(bmp, new Rectangle(Point.Empty, f.Size));
                bmp.Save(Path.Combine(testOut, name + ".png"), ImageFormat.Png);
            }
        }
    }
}
