using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace FolderDupFinder
{
    /// <summary>对话框的共同样子：上面白底放内容，下面灰底放按钮。</summary>
    class DialogBase : Form
    {
        readonly TableLayoutPanel body;
        readonly FlowLayoutPanel buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
        static readonly int Wide = Theme.S(540);

        protected DialogBase(string head)
        {
            Text = MainForm.AppName;
            Font = Theme.Font;
            BackColor = Theme.Surface;
            ForeColor = Theme.Ink;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = ShowInTaskbar = ShowIcon = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            var all = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 2, Margin = new Padding(0) };
            body = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Margin = new Padding(0), Padding = new Padding(Theme.S(24), Theme.S(18), Theme.S(24), Theme.S(12)) };
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Wide));
            var foot = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill, ColumnCount = 2, Margin = new Padding(0), Padding = new Padding(Theme.S(24), Theme.S(12), Theme.S(24), Theme.S(12)), BackColor = Theme.Back };
            foot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            foot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            foot.Controls.Add(buttons, 1, 0);
            all.Controls.Add(body, 0, 0);
            all.Controls.Add(foot, 0, 1);
            Controls.Add(all);
            Say(head, Theme.Title, Theme.Ink, 10);
        }

        protected T Put<T>(T c, int below) where T : Control
        {
            c.Margin = new Padding(0, 0, 0, Theme.S(below));
            body.Controls.Add(c);
            return c;
        }

        protected Words Say(string text, Font font, Color color, int below)
        {
            return Put(new Words(text, font, color, Wide), below);
        }

        protected CheckBox Ask(string text, bool on, int below)
        {
            return Put(new CheckBox { Text = text, Checked = on, AutoSize = true, MaximumSize = new Size(Wide, 0), UseMnemonic = false }, below);
        }

        protected LineList ListOf(IList<string> lines, int below)
        {
            var list = new LineList { Width = Wide };
            list.Fill(lines);
            return Put(list, below);
        }

        /// <summary>从右往左放按钮：先加的在最右边。</summary>
        protected Btn AddButton(string text, BtnKind kind, DialogResult result, EventHandler click)
        {
            int n = buttons.Controls.Count;
            var b = new Btn(text, kind, click) { DialogResult = result, MinimumSize = new Size(Theme.S(92), Theme.S(32)), Margin = new Padding(Theme.S(8), 0, 0, 0), TabIndex = 9 - n };
            buttons.Controls.Add(b);
            buttons.Controls.SetChildIndex(b, 0);
            return b;
        }
    }

    /// <summary>带细边框的只读列表，高度按行数来，最多显示 7 行。右键可以全部复制。</summary>
    sealed class LineList : Panel
    {
        const int Max = 2000;
        readonly ListBox box = new ListBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawFixed, IntegralHeight = false, HorizontalScrollbar = true };
        IList<string> all = new string[0];

        public LineList()
        {
            BackColor = Theme.Line;
            Padding = new Padding(Theme.S(1));
            box.Font = Theme.Font;
            box.BackColor = Theme.Band;
            box.ItemHeight = Theme.S(22);
            box.DrawItem += delegate(object s, DrawItemEventArgs e)
            {
                if (e.Index < 0) return;
                var r = e.Bounds;
                r.Width = Math.Max(r.Width, box.HorizontalExtent);
                Draw.Fill(e.Graphics, r, (e.State & DrawItemState.Selected) != 0 ? Theme.Selected : Theme.Band);
                r.X += Theme.S(7);
                TextRenderer.DrawText(e.Graphics, box.Items[e.Index].ToString(), Theme.Font, r, Theme.Ink, Draw.OneLine);
            };
            box.ContextMenuStrip = new ContextMenuStrip { Font = Theme.Font };
            box.ContextMenuStrip.Items.Add(L.T("Copy all", "全部复制"), null, delegate
            {
                try { Clipboard.SetText(string.Join(Environment.NewLine, all)); }
                catch (System.Runtime.InteropServices.ExternalException) { }
            });
            Controls.Add(box);
        }

        public void Fill(IList<string> lines)
        {
            all = lines;
            var show = lines.Take(Max).ToList();
            if (lines.Count > Max) show.Add(L.F("…and {0:N0} more (right-click, Copy all for the full list)", "…还有 {0:N0} 个（右键“全部复制”可以拿到完整的）", lines.Count - Max));
            box.BeginUpdate();
            box.Items.Clear();
            box.Items.AddRange(show.Cast<object>().ToArray());
            box.HorizontalExtent = show.Count == 0 ? 0 : show.Max(l => Draw.Measure(l, Theme.Font).Width) + Theme.S(14);
            box.EndUpdate();
            int rows = Math.Max(1, Math.Min(7, show.Count));
            bool wide = box.HorizontalExtent > Width - 2 * Padding.Left - (show.Count > rows ? SystemInformation.VerticalScrollBarWidth : 0);
            Height = box.ItemHeight * rows + 2 * Padding.Top + (wide ? SystemInformation.HorizontalScrollBarHeight : 0);
        }
    }

    /// <summary>一行：A / B 标记，加上这一边会动多少。</summary>
    sealed class SideLine : Control
    {
        readonly Side side;

        public SideLine(Side side, string text)
        {
            this.side = side;
            Text = text;
            Size = new Size(Theme.S(500), Theme.S(26));
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            TabStop = false;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            int d = Theme.S(18);
            Draw.Fill(e.Graphics, ClientRectangle, Parent == null ? Theme.Surface : Parent.BackColor);
            Draw.Badge(e.Graphics, new Rectangle(0, (Height - d) / 2, d, d), side);
            TextRenderer.DrawText(e.Graphics, Text, Theme.Font, new Rectangle(d + Theme.S(8), 0, Width, Height), Theme.Ink, Draw.OneLine);
        }
    }

    /// <summary>删除 / 移动之前的确认：两边各动多少、哪些文件夹会变空、有没有放不进回收站的。</summary>
    sealed class RemoveDialog : DialogBase
    {
        readonly RemovalPlan plan;
        readonly bool move;
        readonly CheckBox chkFolders, chkForever;
        readonly Words lblFolderNote, lblNoFolder;
        readonly LineList lstFolders;
        readonly Btn btnOk;

        public RemoveDialog(ScanResult r, RemovalPlan plan, string moveTo, int hidden)
            : base(HeadOf(plan, moveTo != null))
        {
            this.plan = plan;
            move = moveTo != null;
            int noBin = move ? 0 : plan.NoBin.Count;

            Put(new SideLine(Side.A, SideText(Side.A)), 0);
            if (!r.Options.SingleFolder) Put(new SideLine(Side.B, SideText(Side.B)), 0);
            Say(move ? L.T("At least one file of each group stays where it is.", "每组内容相同的文件，原来的地方都会留下至少一份。")
              : noBin == plan.Files.Count ? L.T("At least one file of each group is kept.", "每组内容相同的文件都会留下至少一份。")
              : L.T("At least one file of each group is kept. You can restore deleted files from the Recycle Bin.", "每组内容相同的文件都会留下至少一份。删错了可以去回收站还原。"), Theme.Font, Theme.Muted, 12).Margin = new Padding(0, Theme.S(6), 0, Theme.S(12));

            if (move)
            {
                Say(L.T("Destination: ", "放到：") + moveTo, Theme.Font, Theme.Ink, 2);
                Say(L.T("A new folder will be created there, with the original folder structure and a log of what was moved.", "会在那里新建一个文件夹，按原来的结构存放，并附一份移动记录。"), Theme.Font, Theme.Muted, 12);
            }
            if (plan.Changed > 0) Say(L.F("{0:N0} checked {0:file has|files have} changed since the comparison, or the copy to keep has. {0:It is|They are} excluded and will not be touched.", "有 {0:N0} 个勾选的文件在对比之后变过（或者要保留的那份变过），已经排除，不会动。", plan.Changed), Theme.Font, Theme.Ink, 10);
            if (hidden > 0) Say(L.F("{0:N0} of these {0:is|are} hidden by the filter and not visible in the table now.", "其中 {0:N0} 个文件被筛选条件藏起来了，现在的表格里看不到。", hidden), Theme.Font, Theme.Ink, 10);
            var full = move ? null : plan.Overflow();
            if (full != null)
                Say(L.F("Together these files exceed the Recycle Bin capacity ({0}), so Windows may later remove the older ones by itself. To be sure you can restore everything, use Move instead, or delete in several rounds.", "这些文件加起来超过了回收站的容量（{0}）。Windows 之后可能会自动清掉其中较早的。想保证都能还原，请改用“移到别处”，或者分几次删。", Util.FormatSize(full.Capacity)), Theme.Font, Theme.Danger, 10);

            if (noBin > 0)
            {
                bool nowhere = plan.NoBin.Any(f => !plan.BinOf(f).Available), big = plan.NoBin.Any(f => plan.BinOf(f).Available);
                string why = nowhere && big ? L.T("there is no Recycle Bin at the location, or the file is larger than the bin.", "所在的位置没有回收站，或者单个文件比回收站还大。")
                           : nowhere ? L.T("there is no Recycle Bin at the location (a USB drive, a network location, or the bin is turned off).", "所在的位置没有回收站（U 盘、网络位置，或者回收站被关掉了）。") : L.T("the file is larger than the bin.", "单个文件比回收站的容量还大。");
                Say(L.F("{0:N0} {0:file|files} ({1}) cannot go to the Recycle Bin: {2}", "有 {0:N0} 个文件（{1}）放不进回收站：{2}", noBin, Util.FormatSize(plan.NoBin.Sum(f => f.Size)), why), Theme.Font, Theme.Danger, 6);
                chkForever = Ask(L.F("Permanently delete {0:this|these} {0:N0} {0:file|files}. This can't be undone. Leave unchecked to keep {0:it|them}", "永久删除这 {0:N0} 个文件，删了不能还原。不勾就不动它们", noBin), false, 12);
                chkForever.CheckedChanged += delegate { Refill(); };
            }

            chkFolders = Ask("", true, 5);
            lstFolders = ListOf(new string[0], 6);
            lblFolderNote = Say(L.T("Folders with only system files such as Thumbs.db or desktop.ini count as empty", "只剩 Thumbs.db、desktop.ini 这类系统小文件的也算空") + (move ? L.T("; those files are moved too.", "，它们会一起移走。") : noBin == plan.Files.Count ? L.T("; those files are deleted too.", "，它们会一起删掉。")
                : L.T(". If you restore a file from the Recycle Bin later, its folder is created again.", "。以后从回收站还原文件时，原来的文件夹会自动重新建好。")), Theme.Font, Theme.Muted, 6);
            lblNoFolder = Say(L.T("No folders will become empty.", "没有文件夹会因此变空。"), Theme.Font, Theme.Muted, 6);

            var cancel = AddButton(L.T("Cancel", "取消"), BtnKind.Normal, DialogResult.Cancel, null);
            btnOk = AddButton(L.T("Move to Recycle Bin", "放进回收站"), move ? BtnKind.Primary : BtnKind.Danger, DialogResult.OK, null);
            CancelButton = cancel;
            ActiveControl = cancel;
            Refill();
        }

        static string HeadOf(RemovalPlan plan, bool move)
        {
            int n = plan.Files.Count, stuck = move ? 0 : plan.NoBin.Count;
            if (move) return L.F("Move {0:N0} {0:file|files}, {1}", "把 {0:N0} 个文件移到别处，共 {1}", n, Util.FormatSize(plan.Bytes));
            if (stuck == n) return L.F("{0:N0} {0:file|files} can't go to the Recycle Bin, {1}", "要删的 {0:N0} 个文件放不进回收站，共 {1}", n, Util.FormatSize(plan.Bytes));
            return L.F("Move {0:N0} {0:file|files} to the Recycle Bin, {1}", "把 {0:N0} 个文件放进回收站，共 {1}", n - stuck, Util.FormatSize(plan.Bytes - plan.NoBin.Sum(f => f.Size)));
        }

        string SideText(Side s)
        {
            int n = plan.CountOf(s);
            return n == 0 ? L.T("Nothing is removed", "一个都不动") : L.F("{0} {1:N0} {1:file|files}, {2}", "{0} {1:N0} 个文件，{2}", move ? L.T("Move", "移走") : L.T("Delete", "删掉"), n, Util.FormatSize(plan.BytesOf(s)));
        }

        public bool Forever { get { return chkForever != null && chkForever.Checked; } set { if (chkForever != null) chkForever.Checked = value; } }

        public bool Ready { get { return btnOk.Enabled; } }

        public RemoveOptions Choice(string moveTo)
        {
            return new RemoveOptions { MoveTo = moveTo, CleanFolders = chkFolders.Checked, ForeverIfNoBin = Forever };
        }

        /// <summary>要不要永久删除会影响哪些文件夹变空，所以勾选变化时重新列一遍。</summary>
        void Refill()
        {
            var tops = move || Forever || plan.NoBin.Count == 0 ? plan.Emptied : plan.EmptiedKeepNoBin;
            int total = tops.Sum(t => t.SelfAndBelow().Count());
            chkFolders.Text = L.F("Also delete the {0:N0} {0:folder|folders} that will become empty", "把因此变空的 {0:N0} 个文件夹也删掉", total);
            lstFolders.Fill(tops.Select(LineOf).ToList());
            chkFolders.Visible = lstFolders.Visible = lblFolderNote.Visible = total > 0;
            lblNoFolder.Visible = total == 0;
            if (move) { btnOk.Text = L.T("Move", "移走"); return; }
            bool all = plan.NoBin.Count == plan.Files.Count;
            btnOk.Text = !Forever ? L.T("Move to Recycle Bin", "放进回收站") : all ? L.T("Delete permanently", "永久删除") : L.T("Recycle, and permanently delete the rest", "放进回收站，并永久删除放不下的");
            btnOk.Enabled = !all || Forever;
        }

        static string LineOf(FolderNode n)
        {
            int below = n.SelfAndBelow().Count() - 1;
            return (n.Side == Side.A ? "A\\" : "B\\") + n.RelDir + (below > 0 ? L.F(" (with {0:N0} {0:subfolder|subfolders})", "（连同里面 {0:N0} 个子文件夹）", below) : "");
        }
    }

    /// <summary>做完之后的汇报。没处理成的逐条列出来，写明原因。</summary>
    sealed class ReportDialog : DialogBase
    {
        public ReportDialog(string head, IEnumerable<string> lines, string problemHead, IList<string> problems, string openText, EventHandler open)
            : base(head)
        {
            foreach (var l in lines) Say(l, Theme.Font, Theme.Ink, 6);
            if (problems.Count > 0)
            {
                Say(problemHead, Theme.Font, Theme.Danger, 4).Margin = new Padding(0, Theme.S(6), 0, Theme.S(4));
                ListOf(problems, 6);
            }
            var close = AddButton(L.T("Close", "关闭"), BtnKind.Primary, DialogResult.OK, null);
            if (openText != null) AddButton(openText, BtnKind.Normal, DialogResult.None, open);
            AcceptButton = CancelButton = close;
            ActiveControl = close;
        }
    }
}
