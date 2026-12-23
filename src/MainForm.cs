using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace FolderDupFinder
{
    /// <summary>重复文件表里的一行。</summary>
    sealed class DupRow
    {
        public DupGroup Group;
        public FileEntry File;
        public bool First;      // 这一组的第一行
        public bool Odd;        // 隔组换底色
    }

    /// <summary>“仅 A 有”“仅 B 有”两页各一份。</summary>
    sealed class OnlyList
    {
        public Grid Grid;
        public List<FileEntry> All = new List<FileEntry>();
        public List<FileEntry> Shown = new List<FileEntry>();
        public int SortCol = -1;
        public bool Desc;
    }

    sealed partial class MainForm : Form
    {
        public static string AppName { get { return L.T("FolderDupFinder", "文件夹查重对比工具"); } }

        const int ColCheck = 0, ColGroup = 1, ColSide = 2, ColName = 3, ColDir = 4, ColSize = 5, ColTime = 6, ColNames = 7;
        const int OnlyName = 0, OnlyDir = 1, OnlySize = 2, OnlyTime = 3, OnlyNote = 4;
        const DataGridViewContentAlignment AtLeft = DataGridViewContentAlignment.MiddleLeft, AtRight = DataGridViewContentAlignment.MiddleRight, AtCenter = DataGridViewContentAlignment.MiddleCenter;

        Field pathA, pathB, txtFilter;
        Btn btnBrowseA, btnBrowseB, btnStart, btnStop, btnExport, btnLang;
        Btn btnNames, btnKeepA, btnKeepB, btnKeepOne, btnClear, btnDelete, btnMove, btnCleanSelected, btnCleanAll;
        CheckBox chkRecursive, chkWithin, chkIgnoreEmpty, chkSkipHidden;
        Overview overview;
        Tab tabDup, tabA, tabB, tabEmpty, tabSkip;
        Grid gridDup, gridEmpty, gridSkip;
        readonly OnlyList onlyA = new OnlyList(), onlyB = new OnlyList();
        Label lblChecked, lblStatus;
        readonly Timer timer = new Timer { Interval = 120 };
        readonly Timer filterTimer = new Timer { Interval = 250 };

        readonly HashCache cache = new HashCache();     // 这次运行期间算过的指纹
        ScanResult result;
        ScanProgress scanProg;
        RemoveProgress removeProg;
        CancellationTokenSource cts;
        bool busy, closeAfterBusy;

        static string[] NameModes { get { return new[] { L.T("Show all", "全部显示"), L.T("Same names only", "只看文件名相同的"), L.T("Different names only", "只看文件名不同的") }; } }
        int nameMode;
        string filter = "";
        string lastStatus = "";
        readonly List<DupRow> dupRows = new List<DupRow>();
        List<FolderNode> emptyAll = new List<FolderNode>(), emptyShown = new List<FolderNode>();
        List<SkipEntry> skipShown = new List<SkipEntry>();
        int dupSortCol = ColGroup;
        bool dupSortDesc;
        Grid menuGrid;
        int menuRow = -1;

        public MainForm()
        {
            Font = Theme.Font;
            Text = AppName;
            BackColor = Theme.Back;
            ForeColor = Theme.Ink;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterScreen;
            var area = Screen.PrimaryScreen.WorkingArea;
            Size = new Size(Math.Min(Theme.S(1260), area.Width), Math.Min(Theme.S(860), area.Height));
            MinimumSize = new Size(Math.Min(Theme.S(1000), area.Width), Math.Min(Theme.S(600), area.Height));
            using (var s = typeof(MainForm).Assembly.GetManifestResourceStream("app.ico"))
                if (s != null) Icon = new Icon(s, SystemInformation.IconSize);
            BuildUi();
            FileIcons.Loaded += delegate
            {
                try { BeginInvoke(new Action(() => Invalidate(true))); }
                catch (InvalidOperationException) { }       // 窗口正在关闭
            };
            timer.Tick += delegate { ShowProgress(); };
            filterTimer.Tick += delegate { filterTimer.Stop(); SetFilter(); };
            AllowDrop = true;
            DragEnter += AnyDragEnter;
            DragDrop += delegate(object s, DragEventArgs e) { DropFolders(e, null); };
            RebuildAll(null);
            ShowIntro();
        }

        // =====================================================================
        // 界面搭建
        // =====================================================================

        void BuildUi()
        {
            SuspendLayout();
            int side = Theme.S(16), gap = Theme.S(8), field = Theme.S(34);

            // ---- 选文件夹、选项、开始 ----
            var top = Table(3, DockStyle.Top);
            top.Padding = new Padding(side, Theme.S(14), side, Theme.S(8));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.S(150)));
            top.RowStyles.Add(new RowStyle(SizeType.Absolute, field + gap));
            top.RowStyles.Add(new RowStyle(SizeType.Absolute, field + gap));
            top.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            pathA = MakePath(L.T("Paste a path, drag a folder here, or click Browse", "粘贴路径、把文件夹拖进来，或点右边的“选择…”"), Side.A);
            pathB = MakePath(L.T("Optional: leave empty to find duplicates inside folder A only", "可以留空：只在文件夹 A 内部查重"), Side.B);
            btnBrowseA = new Btn(L.T("Browse…", "选择…"), BtnKind.Normal, delegate { Browse(pathA, pathB, L.T("Choose folder A", "选择文件夹 A")); }) { Margin = new Padding(gap, 0, 0, gap), MinimumSize = new Size(Theme.S(84), field) };
            btnBrowseB = new Btn(L.T("Browse…", "选择…"), BtnKind.Normal, delegate { Browse(pathB, pathA, L.T("Choose folder B", "选择文件夹 B")); }) { Margin = new Padding(gap, 0, 0, gap), MinimumSize = new Size(Theme.S(84), field) };
            btnStart = new Btn(L.T("Compare", "开始对比"), BtnKind.Primary, delegate { Start(); }) { AutoSize = false, Dock = DockStyle.Fill, Font = Theme.Big };
            btnStop = new Btn(L.T("Stop", "停止"), BtnKind.Normal, delegate { StopWork(); }) { AutoSize = false, Dock = DockStyle.Fill, Font = Theme.Big, Visible = false };
            var startHost = new Panel { Dock = DockStyle.Fill, Margin = new Padding(Theme.S(12), 0, 0, gap) };
            startHost.Controls.Add(btnStart);
            startHost.Controls.Add(btnStop);

            var opts = Flow(DockStyle.None);
            opts.Anchor = AnchorStyles.Left;     // 和右边的语言按钮上下居中对齐
            chkRecursive = MakeCheck(L.T("Include subfolders", "包含子文件夹"), true);
            chkWithin = MakeCheck(L.T("Also match within each folder", "也找出同一个文件夹内部的重复"), false);
            chkIgnoreEmpty = MakeCheck(L.T("Ignore empty files", "忽略空文件（0 字节）"), true);
            chkSkipHidden = MakeCheck(L.T("Skip hidden and system files", "跳过隐藏和系统文件"), true);
            opts.Controls.AddRange(new Control[] { chkRecursive, chkWithin, chkIgnoreEmpty, chkSkipHidden });

            top.Controls.Add(pathA, 0, 0);
            top.Controls.Add(btnBrowseA, 1, 0);
            top.Controls.Add(startHost, 2, 0);
            top.SetRowSpan(startHost, 2);
            top.Controls.Add(pathB, 0, 1);
            top.Controls.Add(btnBrowseB, 1, 1);
            top.Controls.Add(opts, 0, 2);
            top.SetColumnSpan(opts, 2);
            // 按钮上写的是另一种语言的名字，看不懂现在这种语言的人也认得出来
            btnLang = new Btn(L.Zh ? "English" : "中文", BtnKind.Normal, delegate { BeginInvoke(new Action(SwitchLanguage)); }) { Anchor = AnchorStyles.Right, Margin = new Padding(0) };
            top.Controls.Add(btnLang, 2, 2);

            // ---- 总览 ----
            overview = new Overview { Dock = DockStyle.Top };
            overview.Picked += delegate(int i) { (i == 0 ? tabA : i == 1 ? tabDup : tabB).Checked = true; };

            // ---- 各个分页 ----
            var host = new Panel { Dock = DockStyle.Fill, Padding = new Padding(side, 0, side, 0) };
            tabDup = MakeTab(L.T("Duplicates", "内容相同的文件"), BuildDupPage(), host);
            tabA = MakeTab(L.T("Only in A", "仅 A 有"), BuildOnlyPage(onlyA, L.T("These files are only in A: nothing in B has the same content under any name. ", "这些文件只有 A 里有：在 B 里找不到内容相同的，不管叫什么名字。")), host);
            tabB = MakeTab(L.T("Only in B", "仅 B 有"), BuildOnlyPage(onlyB, L.T("These files are only in B: nothing in A has the same content under any name. ", "这些文件只有 B 里有：在 A 里找不到内容相同的，不管叫什么名字。")), host);
            tabEmpty = MakeTab(L.T("Empty folders", "空文件夹"), BuildEmptyPage(), host);
            tabSkip = MakeTab(L.T("Skipped", "跳过 / 出错"), BuildSkipPage(), host);

            var strip = Table(4, DockStyle.Top);
            strip.Padding = new Padding(Theme.S(4), Theme.S(4), side, Theme.S(4));
            strip.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            strip.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            strip.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.S(200)));
            strip.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var tabs = Flow(DockStyle.None);
            tabs.Controls.AddRange(new Control[] { tabDup, tabA, tabB, tabEmpty, tabSkip });
            txtFilter = new Field(L.T("Filter by file or folder name", "筛选文件名或文件夹")) { Dock = DockStyle.Fill, Margin = new Padding(0, Theme.S(4), gap, Theme.S(4)) };
            txtFilter.Box.TextChanged += delegate { filterTimer.Stop(); filterTimer.Start(); };
            txtFilter.Box.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) txtFilter.Box.Clear();
                if (e.KeyCode != Keys.Escape && e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;
                filterTimer.Stop();
                SetFilter();
            };
            btnExport = new Btn(L.T("Export report…", "导出报告…"), BtnKind.Normal, delegate { Export(); }) { Margin = new Padding(0, Theme.S(4), 0, Theme.S(4)), MinimumSize = new Size(0, field) };
            strip.Controls.Add(tabs, 0, 0);
            strip.Controls.Add(txtFilter, 2, 0);
            strip.Controls.Add(btnExport, 3, 0);

            // ---- 最下面一行：刚才做了什么 ----
            lblStatus = new Label { Dock = DockStyle.Bottom, Height = Theme.S(30), Padding = new Padding(side + Theme.S(2), 0, side, 0), TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, UseMnemonic = false, ForeColor = Theme.Muted };

            // 停靠顺序：后加的先停靠
            Controls.Add(host);
            Controls.Add(strip);
            Controls.Add(overview);
            Controls.Add(top);
            Controls.Add(lblStatus);
            tabDup.Checked = true;
            ResumeLayout(true);
        }

        /// <summary>换一种语言，把界面重新搭一遍。填好的路径、选项、对比结果和勾选都留着。</summary>
        void SwitchLanguage()
        {
            if (busy) return;
            L.Zh = !L.Zh;
#if SELFTEST
            if (!testing)
#endif
            L.Save();

            string a = pathA.Box.Text, b = pathB.Box.Text, find = txtFilter.Box.Text;
            var boxes = new Func<CheckBox[]>(() => new[] { chkRecursive, chkWithin, chkIgnoreEmpty, chkSkipHidden });
            var tabs = new Func<Tab[]>(() => new[] { tabDup, tabA, tabB, tabEmpty, tabSkip });
            var on = boxes().Select(c => c.Checked).ToArray();
            int page = Array.FindIndex(tabs(), t => t.Checked);

            SuspendLayout();
            var old = Controls.Cast<Control>().ToList();
            Controls.Clear();
            foreach (var c in old) c.Dispose();
            onlyA.SortCol = onlyB.SortCol = -1;
            Text = AppName;
            BuildUi();
            pathA.Box.Text = a; pathB.Box.Text = b; txtFilter.Box.Text = find;
            for (int i = 0; i < on.Length; i++) boxes()[i].Checked = on[i];
            btnNames.Text = NameModes[nameMode];
            filterTimer.Stop();
            filter = find.Trim();
            RebuildAll(null);
            if (result == null) ShowIntro(); else overview.ShowResult(result, onlyA.All, onlyB.All);
            tabs()[page].Checked = true;
            Status("");
            ResumeLayout(true);
            btnLang.Focus();
        }

        Control BuildDupPage()
        {
            var page = Page(3);
            var tool = Flow(DockStyle.Fill);
            tool.WrapContents = true;
            tool.Margin = new Padding(0, 0, 0, Theme.S(6));
            btnNames = new Btn(NameModes[0], BtnKind.Normal, delegate { MakeNameMenu().Show(btnNames, 0, btnNames.Height); }, true) { MinimumSize = new Size(Theme.S(160), 0), Margin = new Padding(0, Theme.S(3), Theme.S(20), Theme.S(3)) };
            tool.Controls.Add(btnNames);
            tool.Controls.Add(new Label { Text = L.T("Auto-check", "一键勾选"), AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = Theme.Muted, Margin = new Padding(0, 0, Theme.S(4), 0) });
            btnKeepA = new Btn(L.T("Keep A, check B", "保留 A，勾选 B 里的"), BtnKind.Normal, delegate { CheckSide(Side.B); });
            btnKeepB = new Btn(L.T("Keep B, check A", "保留 B，勾选 A 里的"), BtnKind.Normal, delegate { CheckSide(Side.A); });
            btnKeepOne = new Btn(L.T("Keep one per group", "每组只留一个"), BtnKind.Normal, delegate { MakeKeepMenu().Show(btnKeepOne, 0, btnKeepOne.Height); }, true);
            btnClear = new Btn(L.T("Uncheck all", "全部取消"), BtnKind.Normal, delegate { ClearChecks(); });
            tool.Controls.AddRange(new Control[] { btnKeepA, btnKeepB, btnKeepOne, btnClear });

            var g = gridDup = new Grid("");
            g.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = L.T("Check", "勾选"), Width = Theme.S(60), SortMode = DataGridViewColumnSortMode.NotSortable });
            g.AddColumn(L.T("Group", "组"), 74, AtRight, false);
            g.AddColumn(L.T("Side", "位置"), 60, AtCenter, false);
            g.AddColumn(L.T("Name", "文件名"), 330, AtLeft, true);
            g.AddColumn(L.T("Subfolder", "所在子文件夹"), 220, AtLeft, true);
            g.AddColumn(L.T("Size", "大小"), 92, AtRight, false);
            g.AddColumn(L.T("Modified", "修改时间"), 140, AtLeft, false);
            g.AddColumn(L.T("File names", "文件名对比"), 98, AtCenter, false);
            g.SideColumn = ColSide;
            g.IconColumn = ColName;
            g.PathColumn = ColDir;
            g.IconOf = i => i < dupRows.Count ? FileIcons.For(dupRows[i].File.Name) : null;
            g.CellValueNeeded += Dup_Value;
            g.CellFormatting += Dup_Format;
            g.RowPostPaint += Dup_RowLine;
            g.CellMouseClick += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                if (busy || e.Button != MouseButtons.Left || e.ColumnIndex != ColCheck || e.RowIndex < 0 || e.RowIndex >= dupRows.Count) return;
                var f = dupRows[e.RowIndex].File;
                f.Checked = !f.Checked;
                gridDup.InvalidateRow(e.RowIndex);
                UpdateChecked();
            };
            g.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode != Keys.Space) return;
                CheckSelected(null);
                e.Handled = e.SuppressKeyPress = true;
            };
            g.ColumnHeaderMouseClick += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                int col = e.ColumnIndex;
                if (col <= ColCheck) return;
                if (dupSortCol == col) dupSortDesc = !dupSortDesc;
                else { dupSortCol = col; dupSortDesc = col == ColSize || col == ColTime; }
                RebuildDupRows();
            };
            Common(g, true);

            var bottom = BottomBar();
            lblChecked = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, UseMnemonic = false, Margin = new Padding(Theme.S(2), 0, 0, 0) };
            var acts = Flow(DockStyle.None);
            btnMove = new Btn(L.T("Move…", "移到别处…"), BtnKind.Normal, delegate { RemoveChecked(true); }) { MinimumSize = new Size(0, Theme.S(36)) };
            btnDelete = new Btn(L.T("Delete checked files…", "删除勾选的文件…"), BtnKind.Danger, delegate { RemoveChecked(false); }) { MinimumSize = new Size(0, Theme.S(36)), Margin = new Padding(Theme.S(3), Theme.S(3), 0, Theme.S(3)) };
            acts.Controls.AddRange(new Control[] { btnMove, btnDelete });
            bottom.Controls.Add(lblChecked, 0, 0);
            bottom.Controls.Add(acts, 1, 0);

            page.Controls.Add(tool, 0, 0);
            page.Controls.Add(Framed(g), 0, 1);
            page.Controls.Add(bottom, 0, 2);
            return page;
        }

        Control BuildOnlyPage(OnlyList list, string hint)
        {
            var page = Page(2);
            var g = list.Grid = new Grid("");
            g.AddColumn(L.T("Name", "文件名"), 330, AtLeft, true);
            g.AddColumn(L.T("Subfolder", "所在子文件夹"), 220, AtLeft, true);
            g.AddColumn(L.T("Size", "大小"), 92, AtRight, false);
            g.AddColumn(L.T("Modified", "修改时间"), 140, AtLeft, false);
            g.AddColumn(L.T("Note", "说明"), 280, AtLeft, false);
            g.IconColumn = OnlyName;
            g.PathColumn = OnlyDir;
            g.IconOf = i => i < list.Shown.Count ? FileIcons.For(list.Shown[i].Name) : null;
            g.CellValueNeeded += delegate(object s, DataGridViewCellValueEventArgs e)
            {
                if (e.RowIndex < 0 || e.RowIndex >= list.Shown.Count) return;
                var f = list.Shown[e.RowIndex];
                e.Value = e.ColumnIndex == OnlyName ? f.Name : e.ColumnIndex == OnlyDir ? DirText(f.RelDir)
                        : e.ColumnIndex == OnlySize ? Util.FormatSize(f.Size) : e.ColumnIndex == OnlyTime ? TimeText(f) : f.Note;
            };
            g.CellFormatting += delegate(object s, DataGridViewCellFormattingEventArgs e)
            {
                if (e.RowIndex % 2 == 1) e.CellStyle.BackColor = Theme.Band;
                if (e.ColumnIndex == OnlyNote || e.ColumnIndex == OnlyDir) e.CellStyle.ForeColor = Theme.Muted;
            };
            g.ColumnHeaderMouseClick += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                int col = e.ColumnIndex;
                if (col < 0) return;
                if (list.SortCol == col) list.Desc = !list.Desc;
                else { list.SortCol = col; list.Desc = col == OnlySize || col == OnlyTime; }
                RebuildOnly(list);
            };
            Common(g, false);
            page.Controls.Add(Hint(hint + L.T("Click a column header to sort.", "点列标题可以排序。")), 0, 0);
            page.Controls.Add(Framed(g), 0, 1);
            page.Padding = new Padding(0, 0, 0, Theme.S(8));
            return page;
        }

        Control BuildEmptyPage()
        {
            var page = Page(3);
            var g = gridEmpty = new Grid("");
            g.AddColumn(L.T("Side", "位置"), 60, AtCenter, false);
            g.AddColumn(L.T("Folder", "文件夹"), 400, AtLeft, true);
            g.AddColumn(L.T("Contents", "里面有什么"), 360, AtLeft, false);
            g.SideColumn = 0;
            g.IconColumn = g.PathColumn = 1;
            g.IconOf = i => FileIcons.Folder;
            g.CellValueNeeded += delegate(object s, DataGridViewCellValueEventArgs e)
            {
                if (e.RowIndex < 0 || e.RowIndex >= emptyShown.Count) return;
                var n = emptyShown[e.RowIndex];
                e.Value = e.ColumnIndex == 0 ? (n.Side == Side.A ? "A" : "B") : e.ColumnIndex == 1 ? n.RelDir : EmptyNote(n);
            };
            g.CellFormatting += delegate(object s, DataGridViewCellFormattingEventArgs e)
            {
                if (e.RowIndex % 2 == 1) e.CellStyle.BackColor = Theme.Band;
                if (e.ColumnIndex == 2) e.CellStyle.ForeColor = Theme.Muted;
            };
            g.SelectionChanged += delegate { UpdateButtons(); };
            foreach (DataGridViewColumn c in g.Columns) c.SortMode = DataGridViewColumnSortMode.NotSortable;
            Common(g, false);

            var bottom = BottomBar();
            var acts = Flow(DockStyle.None);
            btnCleanSelected = new Btn(L.T("Delete selected", "删除选中的"), BtnKind.Normal, delegate { CleanEmpty(gridEmpty.SelectedIndices().Where(i => i < emptyShown.Count).Select(i => emptyShown[i]).ToList()); }) { MinimumSize = new Size(0, Theme.S(36)) };
            btnCleanAll = new Btn(L.T("Delete all listed empty folders", "删除列出的全部空文件夹"), BtnKind.Danger, delegate { CleanEmpty(emptyShown.ToList()); }) { MinimumSize = new Size(0, Theme.S(36)), Margin = new Padding(Theme.S(3), Theme.S(3), 0, Theme.S(3)) };
            acts.Controls.AddRange(new Control[] { btnCleanSelected, btnCleanAll });
            bottom.Controls.Add(acts, 1, 0);

            page.Controls.Add(Hint(L.T("These folders contain no files. A folder with only system files such as Thumbs.db or desktop.ini counts as empty; one with other hidden files does not.", "这些文件夹里一个文件都没有。只剩 Thumbs.db、desktop.ini 这类系统小文件的也算空；里面还有隐藏文件的不算。")), 0, 0);
            page.Controls.Add(Framed(g), 0, 1);
            page.Controls.Add(bottom, 0, 2);
            return page;
        }

        Control BuildSkipPage()
        {
            var page = Page(2);
            var g = gridSkip = new Grid("");
            g.AddColumn(L.T("Side", "位置"), 60, AtCenter, false);
            g.AddColumn(L.T("Path", "路径"), 380, AtLeft, true);
            g.AddColumn(L.T("Reason", "原因"), 440, AtLeft, false);
            g.SideColumn = 0;
            g.PathColumn = 1;
            g.CellValueNeeded += delegate(object s, DataGridViewCellValueEventArgs e)
            {
                if (e.RowIndex < 0 || e.RowIndex >= skipShown.Count) return;
                var x = skipShown[e.RowIndex];
                e.Value = e.ColumnIndex == 0 ? x.Side : e.ColumnIndex == 1 ? x.Path : x.Reason;
            };
            g.CellFormatting += delegate(object s, DataGridViewCellFormattingEventArgs e) { if (e.RowIndex % 2 == 1) e.CellStyle.BackColor = Theme.Band; };
            foreach (DataGridViewColumn c in g.Columns) c.SortMode = DataGridViewColumnSortMode.NotSortable;
            Common(g, false);
            page.Controls.Add(Hint(L.T("These were not compared: unreadable items, links to other places, and files that exist only in the cloud.", "这些没有参与对比：读不了的、指向别处的链接、只在云端还没下载的。")), 0, 0);
            page.Controls.Add(Framed(g), 0, 1);
            page.Padding = new Padding(0, 0, 0, Theme.S(8));
            return page;
        }

        // ---- 小零件 ----

        static TableLayoutPanel Table(int cols, DockStyle dock)
        {
            return new TableLayoutPanel { Dock = dock, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = cols, Margin = new Padding(0) };
        }

        static FlowLayoutPanel Flow(DockStyle dock)
        {
            return new FlowLayoutPanel { Dock = dock, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
        }

        static TableLayoutPanel Page(int rows)
        {
            var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = rows, Margin = new Padding(0), Visible = false };
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            t.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            if (rows > 2) t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            return t;
        }

        static TableLayoutPanel BottomBar()
        {
            var t = Table(2, DockStyle.Fill);
            t.Margin = new Padding(0, Theme.S(6), 0, 0);
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            return t;
        }

        static Label Hint(string text)
        {
            return new Label { Text = text, AutoSize = true, ForeColor = Theme.Muted, UseMnemonic = false, Margin = new Padding(Theme.S(2), Theme.S(4), 0, Theme.S(8)) };
        }

        static Control Framed(Control c)
        {
            var p = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Line, Padding = new Padding(Theme.S(1)), Margin = new Padding(0) };
            p.Controls.Add(c);
            return p;
        }

        CheckBox MakeCheck(string text, bool on)
        {
            return new CheckBox { Text = text, Checked = on, AutoSize = true, UseMnemonic = false, Margin = new Padding(Theme.S(2), Theme.S(4), Theme.S(18), Theme.S(4)) };
        }

        Tab MakeTab(string text, Control page, Control host)
        {
            host.Controls.Add(page);
            var t = new Tab(text, page);
            t.CheckedChanged += delegate { page.Visible = t.Checked; };
            return t;
        }

        Field MakePath(string cue, Side side)
        {
            var f = new Field(cue, side) { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, Theme.S(8)) };
            foreach (Control c in new Control[] { f, f.Box })
            {
                c.DragEnter += AnyDragEnter;
                c.DragDrop += delegate(object s, DragEventArgs e) { DropFolders(e, f); };
            }
            f.Box.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;
                Start();
            };
            return f;
        }

        void Common(Grid g, bool withCheck)
        {
            g.CellToolTipTextNeeded += delegate(object s, DataGridViewCellToolTipTextNeededEventArgs e)
            {
                string p = e.RowIndex < 0 ? null : PathAt(g, e.RowIndex);
                if (p != null) e.ToolTipText = p;
            };
            g.CellDoubleClick += delegate(object s, DataGridViewCellEventArgs e)
            {
                if (e.RowIndex >= 0 && !(g == gridDup && e.ColumnIndex == ColCheck)) ShowInExplorer(PathAt(g, e.RowIndex));
            };
            g.CellMouseDown += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                if (e.Button != MouseButtons.Right || e.RowIndex < 0) return;
                menuGrid = g;
                menuRow = e.RowIndex;
                if ((g.Rows.GetRowState(e.RowIndex) & DataGridViewElementStates.Selected) != 0) return;
                g.ClearSelection();
                g.CurrentCell = g.Rows[e.RowIndex].Cells[Math.Max(0, e.ColumnIndex)];
            };

            var m = new ContextMenuStrip { Font = Theme.Font };
            ToolStripItem pick = null, keep = null;
            if (withCheck)
            {
                m.Items.Add(L.T("Check selected rows (Space)", "勾选选中的行（空格键）"), null, delegate { CheckSelected(true); });
                m.Items.Add(L.T("Uncheck selected rows", "取消勾选选中的行"), null, delegate { CheckSelected(false); });
                m.Items.Add(new ToolStripSeparator());
                pick = m.Items.Add("", null, delegate { CheckFolder(MenuFolder(), false); });
                keep = m.Items.Add("", null, delegate { CheckFolder(MenuFolder(), true); });
                m.Items.Add(new ToolStripSeparator());
            }
            m.Items.Add(L.T("Show in File Explorer", "在资源管理器中显示"), null, delegate { ShowInExplorer(MenuPath(g)); });
            m.Items.Add(L.T("Open", "打开"), null, delegate { OpenPath(MenuPath(g)); });
            m.Items.Add(L.T("Copy full path", "复制完整路径"), null, delegate { CopyPaths(g); });
            m.Opening += delegate(object s, System.ComponentModel.CancelEventArgs e)
            {
                if (RowOf(g) < 0) { e.Cancel = true; return; }
                if (!withCheck) return;
                var dir = MenuFolder();
                string name = dir == null ? "" : ((dir.Side == Side.A ? "A" : "B") + (dir.IsRoot ? "" : "\\" + dir.RelDir)).Replace("&", "&&");
                pick.Text = L.F("Check all copies in \"{0}\"", "勾选“{0}”里的全部副本", Util.Shorten(name, 40));
                keep.Text = L.F("Keep those in \"{0}\", check copies elsewhere", "保留“{0}”里的，勾选别处的副本", Util.Shorten(name, 40));
                foreach (ToolStripItem it in m.Items) if (m.Items.IndexOf(it) < 5) it.Enabled = !busy;
            };
            m.Closed += delegate { BeginInvoke(new Action(delegate { menuRow = -1; })); };
            g.ContextMenuStrip = m;
        }

        // =====================================================================
        // 选文件夹
        // =====================================================================

        void Browse(Field field, Field other, string title)
        {
            string init = CleanPath(field.Box.Text);
            if (init.Length == 0) init = FileIo.ParentOf(CleanPath(other.Box.Text).TrimEnd('\\'));
            string p = FolderPicker.Pick(this, title, init);
            if (p != null) field.Box.Text = p;
        }

        static string CleanPath(string s)
        {
            s = (s ?? "").Trim().Trim('"').Trim();
            return s.Length == 2 && s[1] == ':' ? s + "\\" : s;     // “D:” 指的是 D 盘根目录
        }

        void AnyDragEnter(object sender, DragEventArgs e)
        {
            e.Effect = !busy && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        }

        /// <summary>拖进来一个文件夹就填一个框，拖进来两个就把 A、B 都填上。</summary>
        void DropFolders(DragEventArgs e, Field target)
        {
            var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (busy || paths == null) return;
            var dirs = paths.Select(p => FileIo.DirExists(p) ? p : CleanPath(FileIo.ParentOf(p))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (dirs.Count >= 2) { pathA.Box.Text = dirs[0]; pathB.Box.Text = dirs[1]; return; }
            if (dirs.Count == 1) (target ?? (pathA.Box.TextLength == 0 ? pathA : pathB)).Box.Text = dirs[0];
        }

        // =====================================================================
        // 对比
        // =====================================================================

        async void Start()
        {
            if (busy) return;
            string a = CleanPath(pathA.Box.Text), b = CleanPath(pathB.Box.Text);
            if (a.Length == 0) { Warn(L.T("Please choose folder A first.", "请先选择文件夹 A。")); pathA.Box.Focus(); return; }
            try
            {
                a = Path.GetFullPath(a);
                if (b.Length > 0) b = Path.GetFullPath(b);
            }
            catch (Exception ex) { Warn(L.T("Invalid path: ", "路径写得不对：") + ex.Message); return; }
            if (!FileIo.DirExists(a)) { Warn(L.T("Folder A was not found:\n", "找不到文件夹 A：\n") + a); return; }
            if (b.Length > 0 && !FileIo.DirExists(b)) { Warn(L.T("Folder B was not found:\n", "找不到文件夹 B：\n") + b); return; }
            if (b.Length > 0 && DupScanner.Overlaps(a, b))
            {
                Warn(L.T("Folders A and B can't be the same folder, and one can't contain the other.\n\nTo find duplicates inside a single folder, leave folder B empty.", "文件夹 A 和 B 不能是同一个文件夹，也不能一个包含另一个。\n\n如果只想在一个文件夹内部查重，把文件夹 B 留空就行。"));
                return;
            }

            var opt = new ScanOptions
            {
                RootA = a,
                RootB = b.Length > 0 ? b : null,
                Recursive = chkRecursive.Checked,
                IncludeWithin = chkWithin.Checked,
                IgnoreEmpty = chkIgnoreEmpty.Checked,
                SkipHidden = chkSkipHidden.Checked
            };
            result = null;
            RebuildAll(L.T("Comparing…", "正在对比…"));
            var p = scanProg = new ScanProgress();
            cts = new CancellationTokenSource();
            var token = cts.Token;
            Status("");
            SetBusy(true);

            ScanResult r = null;
            string error = null;
            try { r = await Task.Factory.StartNew(() => new DupScanner(opt, p, token, cache).Run(), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { error = ex.Message; }

            scanProg = null;
            cts = null;
            SetBusy(false);
            if (closeAfterBusy) { Close(); return; }
            result = r;
            RebuildAll(null);
            if (r == null)
            {
                ShowIntro();
                Status(error == null ? L.T("Stopped.", "已停止。") : L.T("The comparison failed and did not finish.", "对比时出错，没有完成。"));
                if (error != null) Error(L.T("The comparison failed: ", "对比时出错：") + error);
                return;
            }
            overview.ShowResult(r, onlyA.All, onlyB.All);
            tabDup.Checked = true;
            var notes = new List<string> { L.T("Comparison finished", "对比完成") };
            if (r.Skipped.Count > 0) notes.Add(L.F("{0:N0} {0:item was|items were} not compared, see the Skipped tab", "有 {0:N0} 项没能参与对比，见“跳过 / 出错”", r.Skipped.Count));
            if (r.HiddenCount > 0) notes.Add(L.F("{0:N0} hidden or system {0:item|items} skipped", "按设置跳过了 {0:N0} 个隐藏或系统项目", r.HiddenCount));
            if (r.Reused > 0) notes.Add(L.F("{0:N0} unchanged {0:file was|files were} not read again", "{0:N0} 个文件没有变过，沿用了刚才算好的指纹", r.Reused));
            Status(string.Join(L.T(". ", "。"), notes) + L.T(".", "。"));
            Finished();
        }

        void StopWork()
        {
            if (cts == null) return;
            cts.Cancel();
            btnStop.Enabled = false;
            Status(L.T("Stopping…", "正在停止…"));
        }

        void SetBusy(bool on)
        {
            busy = on;
            foreach (var c in new Control[] { pathA, pathB, btnBrowseA, btnBrowseB, chkRecursive, chkWithin, chkIgnoreEmpty, chkSkipHidden, btnNames, txtFilter, btnLang }) c.Enabled = !on;
            btnStop.Enabled = on && cts != null;
            btnStop.Visible = on;
            btnStart.Visible = !on;
            if (on) { ShowProgress(); timer.Start(); }
            else { timer.Stop(); TaskbarProgress.Clear(Handle); }
            UpdateButtons();
        }

        /// <summary>做完了：如果用户正在看别的窗口，让任务栏图标闪一下。</summary>
        void Finished()
        {
#if SELFTEST
            if (testing) return;
#endif
            if (ActiveForm == null) NativeMethods.Flash(Handle);
        }

        void ShowProgress()
        {
            var s = scanProg;
            var r = removeProg;
            double part = -1;
            if (s != null)
            {
                int stage = s.Stage;
                long files = Interlocked.Read(ref s.FilesTotal), filesDone = Interlocked.Read(ref s.FilesDone);
                if (stage <= 1) overview.ShowProgress(L.T("Step 1 of 3: listing files", "第 1 步，共 3 步：列出文件"), -1, L.F("{0:N0} {0:file|files} found", "已找到 {0:N0} 个文件", Interlocked.Read(ref s.Found)), s.Current);
                else
                {
                    long work = Interlocked.Read(ref s.WorkTotal), workDone = Interlocked.Read(ref s.WorkDone);
                    long total = Interlocked.Read(ref s.Total), done = Interlocked.Read(ref s.Done);
                    double secs = s.StageSeconds;
                    part = work > 0 ? Math.Min(1.0, (double)workDone / work) : 0;
                    string text = L.F("{0:N0} / {1:N0} {1:file|files}", "{0:N0} / {1:N0} 个文件", filesDone, files);
                    if (stage == 3)
                    {
                        text += L.T(", ", "，") + Util.FormatSize(Math.Min(done, total)) + " / " + Util.FormatSize(total);
                        if (secs > 1 && done > 0) text += L.F(", {0} per second", "，每秒 {0}", Util.FormatSize((long)(done / secs)));
                    }
                    overview.ShowProgress(stage == 2 ? L.T("Step 2 of 3: comparing samples of files of the same size", "第 2 步，共 3 步：抽样比较，排除只是碰巧一样大的") : L.T("Step 3 of 3: comparing full content", "第 3 步，共 3 步：核对完整内容"), part, text + Eta(part, secs), s.Current);
                }
            }
            else if (r != null)
            {
                long bytes = Interlocked.Read(ref r.BytesTotal), bytesDone = Interlocked.Read(ref r.BytesDone);
                bool byBytes = bytesDone > 0 && bytes > 0;
                if (r.Total > 0) part = Math.Min(1.0, byBytes ? (double)bytesDone / bytes : (double)r.Done / r.Total);
                overview.ShowProgress(r.Text.Length > 0 ? r.Text : L.T("Preparing…", "正在准备…"), part, r.Total == 0 ? "" : L.F("{0:N0} / {1:N0} {1:file|files}", "{0:N0} / {1:N0} 个文件", Math.Min(r.Done, r.Total), r.Total)
                    + (byBytes ? L.T(", ", "，") + Util.FormatSize(bytesDone) + " / " + Util.FormatSize(bytes) : ""), "");
            }
            else return;
            TaskbarProgress.Set(Handle, part < 0 ? -1 : (int)(part * 1000));
        }

        static string Eta(double part, double secs)
        {
            if (secs < 2 || part <= 0.005 || part >= 1) return "";
            return L.F(", about {0} left", "，大约还要 {0}", Util.FormatDuration(TimeSpan.FromSeconds(secs / part * (1 - part))));
        }

        void ShowIntro()
        {
            overview.ShowIntro(L.T("Choose two folders to find files with identical content", "选两个文件夹，找出里面内容相同的文件"),
                L.T("Only content matters, not names: renamed files and files in different subfolders are found too. Works for videos, photos, documents and anything else.\nYou can drag both folders into this window together. Leave folder B empty to search inside A only.", "只看内容，不看文件名：改过名的、放在不同子文件夹里的都能找出来，视频、照片、文档都行。\n可以把两个文件夹一起拖进窗口。文件夹 B 留空时，只在 A 内部查重。"));
        }

        // =====================================================================
        // 显示结果
        // =====================================================================

        /// <param name="waiting">正在忙时表格里显示的话；null 表示按结果来</param>
        void RebuildAll(string waiting)
        {
            var r = result;
            bool two = r == null || !r.Options.SingleFolder;
            onlyA.All = r == null ? new List<FileEntry>() : r.GetOnly(Side.A);
            onlyB.All = r == null ? new List<FileEntry>() : r.GetOnly(Side.B);
            emptyAll = r == null ? new List<FolderNode>() : r.GetEmptyFolders();
            tabA.Visible = tabB.Visible = btnKeepA.Visible = btnKeepB.Visible = two;
            if (!two && (tabA.Checked || tabB.Checked)) tabDup.Checked = true;

            string none = waiting ?? L.T("No results yet.", "还没有结果。");
            gridDup.EmptyText = r == null ? waiting ?? L.T("Choose the folders, then click Compare.", "选好文件夹后，点“开始对比”。") : r.Groups.Count > 0 ? L.T("No files match the filter.", "没有符合筛选条件的文件。") : r.Handled ? L.T("All done, nothing left.", "都处理完了，没有剩下的。") : L.T("No files with identical content were found.", "没有找到内容完全相同的文件。");
            onlyA.Grid.EmptyText = r == null ? none : onlyA.All.Count > 0 ? L.T("No files match the filter.", "没有符合筛选条件的文件。") : r.FilesA.Count == 0 ? L.T("There are no files in folder A.", "文件夹 A 里没有文件。") : L.T("Every file in A has an identical file in B.", "A 里的每个文件，在 B 里都有内容相同的。");
            onlyB.Grid.EmptyText = r == null ? none : onlyB.All.Count > 0 ? L.T("No files match the filter.", "没有符合筛选条件的文件。") : r.FilesB.Count == 0 ? L.T("There are no files in folder B.", "文件夹 B 里没有文件。") : L.T("Every file in B has an identical file in A.", "B 里的每个文件，在 A 里都有内容相同的。");
            gridEmpty.EmptyText = r == null ? none : !r.Options.Recursive ? L.T("Not checked, because subfolders were not included.", "这次没有包含子文件夹，所以没有检查。") : emptyAll.Count > 0 ? L.T("No folders match the filter.", "没有符合筛选条件的文件夹。") : L.T("There are no empty folders.", "没有空文件夹。");
            gridSkip.EmptyText = r == null ? none : r.Skipped.Count > 0 ? L.T("No items match the filter.", "没有符合筛选条件的项目。") : L.T("Nothing was skipped.", "没有跳过任何东西。");
            ApplyFilter();
        }

        void SetFilter()
        {
            filter = txtFilter.Box.Text.Trim();
            ApplyFilter();
            lblStatus.Text = lastStatus;
        }

        ContextMenuStrip MakeNameMenu()
        {
            var m = new ContextMenuStrip { Font = Theme.Font };
            for (int i = 0; i < NameModes.Length; i++)
            {
                int mode = i;
                var it = new ToolStripMenuItem(NameModes[i], null, delegate { SetNameMode(mode); }) { Checked = i == nameMode };
                m.Items.Add(it);
            }
            return m;
        }

        void SetNameMode(int mode)
        {
            nameMode = mode;
            btnNames.Text = NameModes[mode];
            SetFilter();
        }

        bool Match(string text) { return text.IndexOf(filter, StringComparison.CurrentCultureIgnoreCase) >= 0; }
        bool Match(FileEntry f) { return filter.Length == 0 || Match(f.Name) || Match(f.RelDir); }

        void ApplyFilter()
        {
            RebuildDupRows();
            RebuildOnly(onlyA);
            RebuildOnly(onlyB);
            emptyShown = emptyAll.Where(n => filter.Length == 0 || Match(n.RelDir)).ToList();
            gridEmpty.Reset(emptyShown.Count);
            skipShown = result == null ? new List<SkipEntry>() : result.Skipped.Where(x => filter.Length == 0 || Match(x.Path) || Match(x.Reason)).ToList();
            gridSkip.Reset(skipShown.Count);

            bool has = result != null;
            tabDup.Count = !has ? "" : CountText(dupRows.Count(x => x.First), result.Groups.Count) + L.F(" {0:group|groups}", " 组", result.Groups.Count);
            tabA.Count = !has ? "" : CountText(onlyA.Shown.Count, onlyA.All.Count);
            tabB.Count = !has ? "" : CountText(onlyB.Shown.Count, onlyB.All.Count);
            tabEmpty.Count = !has ? "" : CountText(emptyShown.Count, emptyAll.Count);
            tabSkip.Count = !has ? "" : CountText(skipShown.Count, result.Skipped.Count);
            UpdateButtons();
        }

        static string CountText(int shown, int all)
        {
            return shown == all ? all.ToString("N0") : shown.ToString("N0") + " / " + all.ToString("N0");
        }

        void UpdateButtons()
        {
            bool free = !busy, groups = result != null && result.Groups.Count > 0;
            btnExport.Enabled = free && result != null;
            foreach (var b in new[] { btnKeepA, btnKeepB, btnKeepOne, btnClear }) b.Enabled = free && groups;
            btnCleanAll.Enabled = free && emptyShown.Count > 0;
            btnCleanSelected.Enabled = free && gridEmpty.Rows.GetFirstRow(DataGridViewElementStates.Selected) >= 0;
            UpdateChecked();
        }

        /// <summary>左下角：勾了多少，有没有整组都被勾掉的。</summary>
        void UpdateChecked()
        {
            int n = 0, full = 0, sample = 0;
            long bytes = 0;
            if (result != null)
                foreach (var g in result.Groups)
                {
                    int c = 0;
                    foreach (var f in g.Files) if (f.Checked) c++;
                    n += c;
                    bytes += g.Size * c;
                    if (c == g.Files.Count) { full++; if (sample == 0) sample = g.Id; }
                }
            bool groups = result != null && result.Groups.Count > 0;
            lblChecked.Font = n > 0 ? Theme.Bold : Theme.Font;
            lblChecked.ForeColor = full > 0 ? Theme.Danger : n > 0 ? Theme.Ink : Theme.Muted;
            lblChecked.Text = !groups ? "" : n == 0 ? L.T("Check the files to remove: use the buttons above, or the box at the left of each row.", "勾选要处理的文件：用上面的一键勾选，或者点每行左边的方框。")
                : full > 0 ? L.F("Every file is checked in {0:N0} {0:group|groups} (such as group {1:N0}). Keep at least one per group.", "有 {0:N0} 组全被勾选了（比如第 {1:N0} 组），每组至少要留一个。", full, sample)
                : L.F("{0:N0} {0:file|files} checked, {1}", "已勾选 {0:N0} 个文件，{1}", n, Util.FormatSize(bytes));
            btnDelete.Enabled = btnMove.Enabled = n > 0 && !busy;
        }

        /// <summary>最下面一行：最近一次对比、删除的结果。</summary>
        void Status(string text) { lastStatus = lblStatus.Text = text; }

        /// <summary>临时提一句，下次勾选或筛选时就换回来。</summary>
        void Mention(string text) { lblStatus.Text = text; }

        // ---- 重复文件表 ----

        /// <summary>现在表格里显示的那些组。一组里有一个文件符合筛选条件，整组都显示。</summary>
        List<DupGroup> ShownGroups()
        {
            if (result == null) return new List<DupGroup>();
            return result.Groups.Where(g => (nameMode == 0 || g.AllSameName == (nameMode == 1)) && (filter.Length == 0 || g.Files.Any(Match))).ToList();
        }

        void RebuildDupRows()
        {
            var groups = ShownGroups();
            int col = dupSortCol, sign = dupSortDesc ? -1 : 1;
            groups.Sort(delegate(DupGroup x, DupGroup y)
            {
                FileEntry a = x.Files[0], b = y.Files[0];
                int c = col == ColName ? Compare(a.Name, b.Name) : col == ColDir ? Compare(a.RelDir, b.RelDir)
                      : col == ColSize ? x.Size.CompareTo(y.Size) : col == ColTime ? a.MTime.CompareTo(b.MTime)
                      : col == ColNames ? x.AllSameName.CompareTo(y.AllSameName) : col == ColSide ? y.HasA.CompareTo(x.HasA) : 0;
                return c != 0 ? sign * c : (col == ColGroup ? sign : 1) * x.Id.CompareTo(y.Id);
            });
            dupRows.Clear();
            for (int k = 0; k < groups.Count; k++)
                for (int i = 0; i < groups[k].Files.Count; i++)
                    dupRows.Add(new DupRow { Group = groups[k], File = groups[k].Files[i], First = i == 0, Odd = k % 2 == 1 });
            gridDup.Reset(dupRows.Count);
            gridDup.ShowSort(dupSortCol, dupSortDesc);
        }

        static int Compare(string x, string y) { return string.Compare(x, y, StringComparison.CurrentCultureIgnoreCase); }

        void Dup_Value(object sender, DataGridViewCellValueEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= dupRows.Count) return;
            var r = dupRows[e.RowIndex];
            var f = r.File;
            switch (e.ColumnIndex)
            {
                case ColCheck: e.Value = f.Checked; break;
                case ColGroup: e.Value = r.Group.Id.ToString("N0"); break;
                case ColSide: e.Value = f.SideText; break;
                case ColName: e.Value = f.Name; break;
                case ColDir: e.Value = DirText(f.RelDir); break;
                case ColSize: e.Value = Util.FormatSize(f.Size); break;
                case ColTime: e.Value = TimeText(f); break;
                case ColNames: e.Value = r.Group.AllSameName ? L.T("Same", "同名") : L.T("Different", "不同名"); break;
            }
        }

        void Dup_Format(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= dupRows.Count) return;
            var r = dupRows[e.RowIndex];
            bool on = r.File.Checked;
            e.CellStyle.BackColor = on ? Theme.DangerSoft : r.Odd ? Theme.Band : Theme.Surface;
            e.CellStyle.SelectionBackColor = on ? Theme.DangerSelected : Theme.Selected;
            // 同一组里组号、大小都一样，只在第一行写清楚，其余的淡一些
            bool repeat = !r.First && (e.ColumnIndex == ColGroup || e.ColumnIndex == ColSize || e.ColumnIndex == ColNames);
            if (repeat) e.CellStyle.ForeColor = e.CellStyle.SelectionForeColor = Theme.Faint;
            else if (e.ColumnIndex == ColDir || (e.ColumnIndex == ColNames && r.Group.AllSameName)) e.CellStyle.ForeColor = Theme.Muted;
            if (on && e.ColumnIndex == ColName) { e.CellStyle.Font = Theme.Strike; e.CellStyle.ForeColor = e.CellStyle.SelectionForeColor = Theme.Danger; }
        }

        void Dup_RowLine(object sender, DataGridViewRowPostPaintEventArgs e)
        {
            if (e.RowIndex <= 0 || e.RowIndex >= dupRows.Count || !dupRows[e.RowIndex].First) return;
            Draw.Fill(e.Graphics, new Rectangle(e.RowBounds.Left, e.RowBounds.Top, e.RowBounds.Width, Theme.S(1)), Theme.Line);
        }

        // ---- 勾选 ----

        void AfterChecking()
        {
            gridDup.Invalidate();
            UpdateChecked();
            lblStatus.Text = lastStatus;
        }

        /// <param name="value">null = 都勾着就取消，否则全勾上</param>
        void CheckSelected(bool? value)
        {
            if (busy) return;
            var rows = gridDup.SelectedIndices().Where(i => i < dupRows.Count).ToList();
            if (rows.Count == 0) return;
            bool v = value ?? !rows.All(i => dupRows[i].File.Checked);
            foreach (int i in rows) dupRows[i].File.Checked = v;
            AfterChecking();
        }

        void ClearChecks()
        {
            if (busy || result == null) return;
            foreach (var g in result.Groups) foreach (var f in g.Files) f.Checked = false;
            AfterChecking();
        }

        /// <summary>勾选某一边的副本。如果一组全在这一边，就留下第一个。</summary>
        void CheckSide(Side del)
        {
            foreach (var g in ShownGroups())
            {
                bool safe = g.Files.Any(f => f.Side != del);
                foreach (var f in g.Files)
                {
                    f.Checked = f.Side == del && safe;
                    if (f.Side == del) safe = true;
                }
            }
            AfterChecking();
        }

        /// <summary>每组只留最合适的一个。</summary>
        void KeepBest(Comparison<FileEntry> better)
        {
            foreach (var g in ShownGroups())
            {
                var best = g.Files[0];
                foreach (var f in g.Files) if (better(f, best) < 0) best = f;
                foreach (var f in g.Files) f.Checked = f != best;
            }
            AfterChecking();
        }

        ContextMenuStrip MakeKeepMenu()
        {
            var m = new ContextMenuStrip { Font = Theme.Font };
            m.Items.Add(L.T("Keep the shortest name (usually the one without \"(1)\" or \"Copy\")", "留文件名最短的（一般是没有“(1)”“副本”的那个）"), null, delegate { KeepBest((x, y) => x.Name.Length.CompareTo(y.Name.Length)); });
            m.Items.Add(L.T("Keep the oldest", "留修改时间最早的"), null, delegate { KeepBest((x, y) => x.MTime.CompareTo(y.MTime)); });
            m.Items.Add(L.T("Keep the newest", "留修改时间最新的"), null, delegate { KeepBest((x, y) => y.MTime.CompareTo(x.MTime)); });
            m.Items.Add(L.T("Keep the first row", "留每组的第一行"), null, delegate { KeepBest((x, y) => 0); });
            return m;
        }

        FolderNode MenuFolder()
        {
            int i = RowOf(gridDup);
            return i >= 0 && i < dupRows.Count ? dupRows[i].File.Folder : null;
        }

        static bool IsUnder(FileEntry f, FolderNode dir)
        {
            for (var n = f.Folder; n != null; n = n.Parent) if (n == dir) return true;
            return false;
        }

        /// <summary>按文件夹勾选（连同它的子文件夹）。一组全都在这个文件夹里时不动它，免得一个都不剩。</summary>
        void CheckFolder(FolderNode dir, bool keep)
        {
            if (busy || dir == null) return;
            int groups = 0;
            foreach (var g in ShownGroups())
            {
                int inside = g.Files.Count(f => IsUnder(f, dir));
                if (inside == 0 || inside == g.Files.Count) continue;
                foreach (var f in g.Files) f.Checked = IsUnder(f, dir) != keep;
                groups++;
            }
            AfterChecking();
            Mention(groups == 0 ? L.T("Files in this folder have no duplicates elsewhere.", "这个文件夹里的文件，在别处没有相同的。") : L.F("{0:N0} {0:group|groups} updated for this folder.", "按这个文件夹处理了 {0:N0} 组。", groups));
        }

        // ---- 其他表 ----

        void RebuildOnly(OnlyList list)
        {
            list.Shown = list.All.Where(Match).ToList();
            int col = list.SortCol, sign = list.Desc ? -1 : 1;
            if (col >= 0)
                list.Shown.Sort(delegate(FileEntry x, FileEntry y)
                {
                    int c = col == OnlyName ? Compare(x.Name, y.Name) : col == OnlyDir ? Compare(x.RelDir, y.RelDir) : col == OnlySize ? x.Size.CompareTo(y.Size)
                          : col == OnlyTime ? x.MTime.CompareTo(y.MTime) : Compare(x.Note, y.Note);
                    return c != 0 ? sign * c : DupScanner.GroupOrder(x, y);
                });
            list.Grid.Reset(list.Shown.Count);
            list.Grid.ShowSort(col, list.Desc);
        }

        static string EmptyNote(FolderNode n)
        {
            int below = n.SelfAndBelow().Count() - 1, junk = n.SelfAndBelow().Sum(x => x.Junk);
            string s = below > 0 ? L.F("{0:N0} empty {0:subfolder|subfolders}", "{0:N0} 个空的子文件夹", below) : "";
            if (junk > 0) s += (s.Length > 0 ? L.T(", ", "，") : "") + L.F("{0:N0} system {0:file|files}", "{0:N0} 个系统小文件", junk);
            return s.Length > 0 ? s : L.T("Nothing", "什么都没有");
        }

        // ---- 表格公用 ----

        string PathAt(Grid g, int i)
        {
            if (i < 0) return null;
            if (g == gridDup) return i < dupRows.Count ? dupRows[i].File.FullPath : null;
            if (g == gridEmpty) return i < emptyShown.Count ? emptyShown[i].Path : null;
            if (g == gridSkip) return i < skipShown.Count ? skipShown[i].Path : null;
            var list = g == onlyA.Grid ? onlyA.Shown : onlyB.Shown;
            return i < list.Count ? list[i].FullPath : null;
        }

        int RowOf(Grid g) { return menuGrid == g && menuRow >= 0 ? menuRow : g.CurrentCell != null ? g.CurrentCell.RowIndex : -1; }
        string MenuPath(Grid g) { return PathAt(g, RowOf(g)); }

        void CopyPaths(Grid g)
        {
            var paths = g.SelectedIndices().Select(i => PathAt(g, i)).Where(p => p != null).ToList();
            if (paths.Count == 0) return;
            try { Clipboard.SetText(string.Join(Environment.NewLine, paths)); Mention(L.F("{0:N0} {0:path|paths} copied.", "已复制 {0:N0} 个路径。", paths.Count)); }
            catch (Exception ex) { Error(L.T("Could not copy: ", "复制失败：") + ex.Message); }
        }

        void ShowInExplorer(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            bool there = FileIo.AnyExists(path);
            try
            {
                if (there && path.Length < 250) { Process.Start("explorer.exe", "/select,\"" + path + "\""); return; }
                // 资源管理器打不开太长的路径；文件已经不在时也没法选中它。退到最近的、能打开的上层文件夹
                string p = path;
                while (p.Length >= 240 || !FileIo.DirExists(p))
                {
                    string up = CleanPath(FileIo.ParentOf(p));
                    if (up == p || up.Length < 3) { Warn(L.T("This location was not found:\n", "找不到这个位置：\n") + path); return; }
                    p = up;
                }
                Process.Start("explorer.exe", "\"" + p + "\"");
                Mention(there ? L.T("The path is too long for File Explorer, so a parent folder was opened.", "路径太长，资源管理器打不开，已经打开它上层的文件夹。") : L.T("It no longer exists, so the folder it was in was opened.", "它已经不在了，已经打开原来所在的文件夹。"));
            }
            catch (Exception ex) { Error(L.T("Could not open File Explorer: ", "打不开资源管理器：") + ex.Message); }
        }

        void OpenPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (Exception ex) { Error(L.T("Could not open: ", "打不开：") + ex.Message); }
        }

        static string DirText(string rel) { return rel.Length == 0 ? L.T("(top level)", "（最外层）") : rel; }
        static string TimeText(FileEntry f) { return f.Modified.ToString("yyyy-MM-dd HH:mm"); }

        // =====================================================================
        // 删除 / 移动
        // =====================================================================

        async void RemoveChecked(bool move)
        {
            if (busy || result == null) return;
            var r = result;
            busy = true;
            RemovalPlan plan = null;
            string error = null;
            try
            {
                // 逐个确认文件还是对比时的样子。文件多或者在网络上时会花点时间，放到后台做
                var build = Task.Run(() => RemovalPlan.Build(r));
                if (await Task.WhenAny(build, Task.Delay(300)) != build) { removeProg = new RemoveProgress { Text = L.T("Checking the selected files…", "正在检查勾选的文件…") }; SetBusy(true); }
                plan = await build;
            }
            catch (Exception ex) { error = ex.Message; }
            if (removeProg != null) { removeProg = null; overview.ShowResult(r, onlyA.All, onlyB.All); }
            SetBusy(false);
            if (closeAfterBusy) { Close(); return; }
            if (error != null) { Error(L.T("Could not check the files: ", "检查文件时出错：") + error); return; }

            if (plan.AllChecked.Count > 0)
            {
                int row = dupRows.FindIndex(x => plan.AllChecked.Contains(x.Group.Id));
                if (row >= 0) gridDup.FirstDisplayedScrollingRowIndex = row;
                Warn(L.F("Every file is checked in {0:N0} {0:group|groups} (such as {1}).\n\nTo prevent accidental loss, leave at least one file unchecked in each group.", "有 {0:N0} 组的文件全部被勾选了（比如第 {1} 组）。\n\n为了防止误删，每组内容相同的文件至少要留一个不勾选。", plan.AllChecked.Count, string.Join(L.T(", ", "、"), plan.AllChecked.Take(5))));
                return;
            }
            if (plan.Files.Count == 0)
            {
                Warn(plan.Changed > 0 ? L.T("The checked files were changed, moved or deleted after the comparison. Please click Compare again.", "勾选的文件在对比之后被改动、移走或删除过，请重新点“开始对比”。") : L.T("Please check some files first.", "请先勾选要处理的文件。"));
                return;
            }

            string dest = null;
            if (move && !PickDest(r, plan, out dest)) return;
            RemoveOptions opt;
            var shown = new HashSet<DupGroup>(ShownGroups());
            using (var d = new RemoveDialog(r, plan, dest, plan.Files.Count(f => !shown.Contains(f.Group))))
            {
                if (!Approve(d)) return;
                opt = d.Choice(dest);
            }

            cts = new CancellationTokenSource();
            var token = cts.Token;
            var rep = await Work((p, hwnd) => Remover.Run(r, plan, opt, p, token, hwnd));
            if (rep != null) Report(rep, move);
            if (closeAfterBusy) Close();
        }

        /// <summary>选一个存放位置，并确认放得下、不在 A 或 B 里面。</summary>
        bool PickDest(ScanResult r, RemovalPlan plan, out string dest)
        {
            dest = PickFolder(L.T("Choose a folder to hold the moved duplicates", "选一个文件夹，用来存放移出来的重复文件"));
            if (dest == null) return false;
            string d = dest;
            string vol = DiskInfo.VolumeOf(FileIo.RealPath(d));
            long need = 0;
            foreach (var root in new[] { r.TopA, r.TopB })
            {
                if (root == null) continue;
                if (DupScanner.IsInsideReal(d, root.Path)) { Warn(L.T("The destination can't be inside folder A or B. Please choose another.", "存放的位置不能在文件夹 A 或 B 里面，请换一个。")); return false; }
                if (vol == null || vol != DiskInfo.VolumeOf(FileIo.RealPath(root.Path))) need += plan.BytesOf(root.Side);
            }
            long free, total;
            if (need > 0 && FileIo.TryGetSpace(d, out free, out total) && free < need)
            {
                Warn(L.F("Not enough space there: {0} needed, {1} free. Please choose another place.", "那里放不下：需要 {0}，只剩 {1}。请换一个位置。", Util.FormatSize(need), Util.FormatSize(free)));
                return false;
            }
            return true;
        }

        /// <summary>在单独的 STA 线程里删除 / 移动，界面照常响应。做完后刷新结果。</summary>
        async Task<RemoveReport> Work(Func<RemoveProgress, IntPtr, RemoveReport> job)
        {
            var r = result;
            var p = removeProg = new RemoveProgress();
            IntPtr hwnd = Handle;
            Status("");
            SetBusy(true);
            RemoveReport rep = null;
            string error = null;
            try { rep = await RunSta(() => job(p, hwnd)); }
            catch (Exception ex) { error = ex.Message; }
            removeProg = null;
            cts = null;
            SetBusy(false);
            r.ApplyRemovals();
            RebuildAll(null);
            overview.ShowResult(r, onlyA.All, onlyB.All);
            if (error != null) { Status(L.T("Something went wrong and the work did not finish.", "出错了，没有完成。")); Error(L.T("Something went wrong: ", "处理时出错：") + error + L.T("\n\nPlease click Compare again to see what is left.", "\n\n请重新点“开始对比”，再看看还剩哪些。")); }
            else Finished();
            return rep;
        }

        static Task<T> RunSta<T>(Func<T> f)
        {
            var done = new TaskCompletionSource<T>();
            var t = new Thread(() =>
            {
                try { done.SetResult(f()); }
                catch (Exception ex) { done.SetException(ex); }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = false;     // 关闭窗口时也要让正在处理的这一个做完，不留半截
            t.Start();
            return done.Task;
        }

        void Report(RemoveReport rep, bool move)
        {
            string size = Util.FormatSize(rep.Bytes);
            string head = rep.Ok == 0 ? (move ? L.T("No files were moved", "没有移走任何文件") : L.T("No files were deleted", "没有删除任何文件"))
                : move ? L.F("{0:N0} {0:file|files} moved, {1}", "已移走 {0:N0} 个文件，共 {1}", rep.Moved, size)
                : rep.Recycled == 0 ? L.F("{0:N0} {0:file|files} permanently deleted, {1}", "已永久删除 {0:N0} 个文件，共 {1}", rep.Deleted, size)
                : L.F("{0:N0} {0:file|files} sent to the Recycle Bin", "已把 {0:N0} 个文件放进回收站", rep.Recycled);
            var lines = new List<string>();
            if (move && rep.Moved > 0) lines.Add(L.T("Moved to: ", "放在：") + rep.DestDir + (rep.LogPath != null ? L.T(" (with a log of what was moved)", "（里面有一份移动记录）") : ""));
            if (rep.Recycled > 0) lines.Add(L.F("{0} in total. The disk space is freed once you empty the Recycle Bin.", "共 {0}。清空回收站以后，硬盘空间才会真正腾出来。", Util.FormatSize(rep.BinBytes)));
            if (rep.Recycled > 0 && rep.Deleted > 0) lines.Add(L.F("Another {0:N0} {0:file was|files were} permanently deleted ({1}) and {0:is|are} not in the Recycle Bin.", "另外 {0:N0} 个文件（{1}）是永久删除的，不在回收站里。", rep.Deleted, Util.FormatSize(rep.Bytes - rep.BinBytes)));
            if (rep.FoldersRemoved > 0) lines.Add(L.F("{0:N0} emptied {0:folder|folders} removed.", "删掉了 {0:N0} 个变空的文件夹。", rep.FoldersRemoved));
            if (rep.KeptNoBin > 0) lines.Add(L.F("{0:N0} {0:file does|files do} not fit in the Recycle Bin and {0:was|were} left alone.", "有 {0:N0} 个文件放不进回收站，没有动。", rep.KeptNoBin));
            if (rep.Canceled) lines.Add(L.T("Stopped early. The rest were left alone.", "中途停止了，剩下的没有动。"));
            if (rep.Broken != null) lines.Add(L.T("Stopped by an unexpected problem. The rest were left alone: ", "中途出了意外，剩下的没有动：") + rep.Broken);
            Status(head + L.T(".", "。") + (rep.FoldersRemoved > 0 ? L.F(" {0:N0} emptied {0:folder|folders} removed.", "删掉了 {0:N0} 个变空的文件夹。", rep.FoldersRemoved) : ""));

            var problems = rep.Errors.Concat(rep.FolderProblems).ToList();
            string problemHead = (rep.Failed > 0 ? L.F("{0:N0} {0:file|files} could not be processed", "{0:N0} 个文件没有处理成", rep.Failed) : "")
                + (rep.Failed > 0 && rep.FolderProblems.Count > 0 ? L.T(", ", "，") : "")
                + (rep.FolderProblems.Count > 0 ? L.F("{0:N0} {0:folder was|folders were} not removed", "{0:N0} 个文件夹没有删除", rep.FolderProblems.Count) : "") + L.T(":", "：");
            string open = move && rep.Moved > 0 ? L.T("Open destination", "打开存放位置") : rep.Recycled > 0 ? L.T("Open Recycle Bin", "打开回收站") : null;
            string target = move ? "\"" + rep.DestDir + "\"" : "shell:RecycleBinFolder";
            using (var d = new ReportDialog(head, lines, problemHead, problems, open, delegate { try { Process.Start("explorer.exe", target); } catch (Exception ex) { Error(ex.Message); } }))
                Tell(d);
        }

        async void CleanEmpty(List<FolderNode> tops)
        {
            if (busy || result == null || tops.Count == 0) return;
            var r = result;
            int total = tops.Sum(t => t.SelfAndBelow().Count()), junk = tops.Sum(t => t.SelfAndBelow().Sum(x => x.Junk));
            string ask = L.F("Delete {0:this|these} {0:N0} empty {0:folder|folders}?", "确定删除这 {0:N0} 个空文件夹吗？", tops.Count);
            if (total > tops.Count) ask += L.F("\n{0:N0} in total, counting the empty subfolders inside.", "\n连同里面的空子文件夹，一共 {0:N0} 个。", total);
            if (junk > 0) ask += L.F("\n{0:N0} system {0:file|files} inside (such as Thumbs.db) will go to the Recycle Bin, or be deleted where there is none.", "\n里面有 {0:N0} 个系统小文件（Thumbs.db 之类）会放进回收站；没有回收站的位置就直接删掉。", junk);
            if (!Confirm(ask + L.T("\n\nEach folder is checked again first, and is kept if it holds any other file.", "\n\n删之前会再检查一遍，里面只要有别的文件就不会删。"))) return;
            var rep = await Work((p, hwnd) => Remover.CleanOnly(r, tops, p, hwnd));
            if (rep != null)
            {
                string head = rep.FoldersRemoved == 0 ? L.T("No folders were deleted", "没有删除任何文件夹") : L.F("{0:N0} empty {0:folder|folders} deleted", "已删除 {0:N0} 个空文件夹", rep.FoldersRemoved);
                Status(head + L.T(".", "。"));
                if (rep.FolderProblems.Count > 0)
                    using (var d = new ReportDialog(head, new string[0], L.F("{0:N0} {0:folder was|folders were} not deleted:", "{0:N0} 个文件夹没有删除：", rep.FolderProblems.Count), rep.FolderProblems, null, null)) Tell(d);
            }
            if (closeAfterBusy) Close();
        }

        // =====================================================================
        // 导出
        // =====================================================================

        void Export()
        {
            if (result == null) return;
            string path;
            using (var d = new SaveFileDialog
            {
                Title = L.T("Export report", "导出报告"),
                Filter = L.T("CSV file (opens in Excel)|*.csv", "CSV 表格（可以用 Excel 打开）|*.csv"),
                FileName = L.T("Duplicate report_", "查重报告_") + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv",
                RestoreDirectory = true
            })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                path = d.FileName;
            }
            try { WriteCsv(path); }
            catch (Exception ex) { Error(L.T("Export failed: ", "导出失败：") + ex.Message); return; }
            Status(L.T("Report exported: ", "报告已导出：") + path);
            if (Confirm(L.T("Report exported:\n", "报告已导出：\n") + path + L.T("\n\nOpen it now?", "\n\n现在打开吗？"))) OpenPath(path);
        }

        void WriteCsv(string path)
        {
            var r = result;
            using (var w = new StreamWriter(path, false, new UTF8Encoding(true)))
            {
                w.WriteLine(L.T("Category,Group,Side,Name,Subfolder,Full path,Size (bytes),Size,Modified,File names,Checked,SHA-256,Note", "类别,组号,位置,文件名,所在子文件夹,完整路径,大小(字节),大小,修改时间,文件名对比,已勾选,SHA-256,说明"));
                foreach (var g in r.Groups.OrderBy(x => x.Id))
                    foreach (var f in g.Files) WriteFile(w, L.T("Duplicate", "内容相同"), g.Id.ToString(), f, g.AllSameName ? L.T("Same", "同名") : L.T("Different", "不同名"), f.Checked ? L.T("Yes", "是") : "", g.Hash, "");
                foreach (var f in onlyA.All) WriteFile(w, L.T("Only in A", "仅A有"), "", f, "", "", "", f.Note);
                foreach (var f in onlyB.All) WriteFile(w, L.T("Only in B", "仅B有"), "", f, "", "", "", f.Note);
                foreach (var n in emptyAll) WriteOther(w, L.T("Empty folders", "空文件夹"), n.Side == Side.A ? "A" : "B", n.Path, EmptyNote(n));
                foreach (var s in r.Skipped) WriteOther(w, L.T("Skipped", "跳过/出错"), s.Side, s.Path, s.Reason);
            }
        }

        static void WriteFile(TextWriter w, string kind, string group, FileEntry f, string names, string on, string hash, string note)
        {
            w.WriteLine(string.Join(",", new[] { kind, group, f.SideText, Util.Csv(f.Name), Util.Csv(f.RelDir), Util.Csv(f.FullPath), f.Size.ToString(), Util.Csv(Util.FormatSize(f.Size)), TimeText(f), names, on, hash, Util.Csv(note) }));
        }

        static void WriteOther(TextWriter w, string kind, string side, string path, string note)
        {
            w.WriteLine(string.Join(",", new[] { kind, "", side, Util.Csv(FileIo.NameOf(path)), "", Util.Csv(path), "", "", "", "", "", "", Util.Csv(note) }));
        }

        // =====================================================================
        // 窗口和对话框
        // =====================================================================

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (busy)
            {
                if (cts != null) cts.Cancel();
                // 关机、注销时不拦着；平时等手上这一个做完再关
                if (e.CloseReason != CloseReason.WindowsShutDown && e.CloseReason != CloseReason.TaskManagerClosing)
                {
                    closeAfterBusy = true;
                    e.Cancel = true;
                    btnStop.Enabled = false;
                    Status(L.T("Stopping, then closing…", "正在停止，马上关闭…"));
                }
            }
            base.OnFormClosing(e);
        }

        bool Approve(RemoveDialog d)
        {
#if SELFTEST
            if (testing) return TestDialog(d);
#endif
            return d.ShowDialog(this) == DialogResult.OK;
        }

        void Tell(ReportDialog d)
        {
#if SELFTEST
            if (testing) { TestDialog(d); return; }
#endif
            d.ShowDialog(this);
        }

        bool Confirm(string text) { return Box(text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes; }
        void Warn(string text) { Box(text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        void Error(string text) { Box(text, MessageBoxButtons.OK, MessageBoxIcon.Error); }

        DialogResult Box(string text, MessageBoxButtons buttons, MessageBoxIcon icon)
        {
#if SELFTEST
            if (testing) { Note("[消息框] " + text); return buttons == MessageBoxButtons.YesNo ? DialogResult.Yes : DialogResult.OK; }
#endif
            return MessageBox.Show(this, text, AppName, buttons, icon);
        }

        string PickFolder(string title)
        {
#if SELFTEST
            if (testing) return testDest;
#endif
            return FolderPicker.Pick(this, title, null);
        }
    }
}
