using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace FolderDupFinder
{
    /// <summary>
    /// 界面的颜色、字体和尺寸。
    /// 颜色只用来表达意思：蓝 = 文件夹 A，橙 = 文件夹 B，红 = 会被拿走的文件；其余都是黑白灰。
    /// </summary>
    static class Theme
    {
        public static readonly Color Back = Color.FromArgb(243, 244, 246);
        public static readonly Color Surface = Color.White;
        public static readonly Color Band = Color.FromArgb(247, 248, 250);
        public static readonly Color Line = Color.FromArgb(204, 210, 217);
        public static readonly Color LineSoft = Color.FromArgb(226, 230, 234);
        public static readonly Color Ink = Color.FromArgb(30, 41, 54);
        public static readonly Color InkHover = Color.FromArgb(54, 69, 86);
        public static readonly Color InkDown = Color.FromArgb(14, 21, 30);
        public static readonly Color Muted = Color.FromArgb(88, 98, 109);
        public static readonly Color Faint = Color.FromArgb(158, 166, 175);
        public static readonly Color Selected = Color.FromArgb(222, 227, 233);

        public static readonly Color A = Color.FromArgb(21, 101, 176);
        public static readonly Color ASoft = Color.FromArgb(178, 206, 231);
        public static readonly Color B = Color.FromArgb(184, 90, 11);
        public static readonly Color BSoft = Color.FromArgb(238, 205, 176);

        public static readonly Color Danger = Color.FromArgb(179, 38, 30);
        public static readonly Color DangerHover = Color.FromArgb(200, 57, 48);
        public static readonly Color DangerDown = Color.FromArgb(143, 28, 22);
        public static readonly Color DangerSoft = Color.FromArgb(252, 234, 232);
        public static readonly Color DangerSelected = Color.FromArgb(243, 206, 203);

        public static float Scale = 1f;
        public static Font Font, Bold, Strike, Title, Big;

        /// <param name="zoom">在屏幕缩放之外再放大多少。平时是 1，自测时用来模拟别的缩放比例</param>
        public static void Init(float zoom)
        {
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) Scale = g.DpiX / 96f * zoom;
            Font = new Font("Microsoft YaHei UI", 9f * zoom);
            Bold = new Font(Font, FontStyle.Bold);
            Strike = new Font(Font, FontStyle.Strikeout);
            Title = new Font("Microsoft YaHei UI", 13f * zoom, FontStyle.Bold);
            Big = new Font("Microsoft YaHei UI", 11.5f * zoom, FontStyle.Bold);
        }

        /// <summary>把 100% 缩放下的尺寸换算成当前屏幕的像素。</summary>
        public static int S(int v) { return (int)Math.Round(v * Scale); }

        public static Color Of(Side s) { return s == Side.A ? A : B; }
    }

    static class Draw
    {
        // 文件名、路径里可能有 & 符号，所以一律不当成快捷键标记
        public const TextFormatFlags OneLine = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;

        static GraphicsPath Round(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d < 1) { p.AddRectangle(r); return p; }
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        /// <summary>圆角方块；width = 0 时不画边线。</summary>
        public static void Box(Graphics g, Rectangle r, int radius, Color fill, Color border, int width)
        {
            if (r.Width <= width || r.Height <= width) return;
            var smooth = g.SmoothingMode;
            var offset = g.PixelOffsetMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            float h = width / 2f;
            using (var p = Round(new RectangleF(r.X + h, r.Y + h, r.Width - width, r.Height - width), radius))
            {
                using (var b = new SolidBrush(fill)) g.FillPath(b, p);
                if (width > 0) using (var pen = new Pen(border, width)) g.DrawPath(pen, p);
            }
            g.SmoothingMode = smooth;
            g.PixelOffsetMode = offset;
        }

        public static void Fill(Graphics g, Rectangle r, Color c)
        {
            using (var b = new SolidBrush(c)) g.FillRectangle(b, r);
        }

        /// <summary>A / B 小方块标记。</summary>
        public static void Badge(Graphics g, Rectangle r, Side side)
        {
            Box(g, r, Theme.S(4), Theme.Of(side), Color.Empty, 0);
            TextRenderer.DrawText(g, side == Side.A ? "A" : "B", Theme.Bold, r, Color.White, OneLine | TextFormatFlags.HorizontalCenter);
        }

        /// <summary>小三角。up = 朝上。</summary>
        public static void Arrow(Graphics g, int cx, int cy, bool up, Color c)
        {
            int w = Theme.S(4), h = Math.Max(2, Theme.S(2));
            var pts = up ? new[] { new Point(cx - w, cy + h), new Point(cx + w, cy + h), new Point(cx, cy - h) }
                         : new[] { new Point(cx - w, cy - h), new Point(cx + w, cy - h), new Point(cx, cy + h) };
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(c)) g.FillPolygon(b, pts);
            g.SmoothingMode = old;
        }

        public static Size Measure(string s, Font f) { return TextRenderer.MeasureText(s, f, Size.Empty, OneLine); }
    }

    /// <summary>
    /// 一段文字，太长会换行，没有空格的长路径也能断开。
    /// 系统的 Label 会在左边多留几个像素，和方框、列表对不齐，所以自己画。
    /// </summary>
    sealed class Words : Label
    {
        const TextFormatFlags Flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl;

        public Words(string text, Font font, Color color, int maxWidth)
        {
            Font = font;
            ForeColor = color;
            MaximumSize = new Size(maxWidth, 0);
            UseMnemonic = false;
            AutoSize = true;
            Text = text;
        }

        public override Size GetPreferredSize(Size proposed)
        {
            int max = MaximumSize.Width;
            var s = TextRenderer.MeasureText(Text, Font, new Size(max, int.MaxValue), Flags);
            return new Size(s.Height > Font.Height * 3 / 2 ? max : Math.Min(max, s.Width + Theme.S(1)), s.Height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor, Flags);
        }
    }

    enum BtnKind { Normal, Primary, Danger }

    /// <summary>按钮。</summary>
    sealed class Btn : Button
    {
        readonly BtnKind kind;
        readonly bool menu;         // 右边带小三角，点开是菜单
        bool hover, down;

        public Btn(string text, BtnKind kind, EventHandler click, bool menu = false)
        {
            this.kind = kind;
            this.menu = menu;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Font = kind == BtnKind.Normal ? Theme.Font : Theme.Bold;
            UseMnemonic = false;
            Text = text;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Margin = new Padding(Theme.S(3));
            if (click != null) Click += click;
        }

        public override Size GetPreferredSize(Size proposed)
        {
            int w = Draw.Measure(Text, Font).Width + Theme.S(14) * 2 + (menu ? Theme.S(14) : 0);
            return new Size(Math.Max(w, Math.Max(Theme.S(72), MinimumSize.Width)), Math.Max(Theme.S(32), MinimumSize.Height));
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { down = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { hover = down = false; Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Draw.Fill(g, ClientRectangle, Parent == null ? Theme.Back : Parent.BackColor);
            Color fill, border, text;
            if (!Enabled) { fill = kind == BtnKind.Normal ? Theme.Back : Theme.LineSoft; border = Theme.LineSoft; text = Theme.Faint; }
            else if (kind == BtnKind.Normal) { fill = down ? Theme.Selected : hover ? Theme.Back : Theme.Surface; border = hover ? Theme.Faint : Theme.Line; text = Theme.Ink; }
            else if (kind == BtnKind.Primary) { fill = border = down ? Theme.InkDown : hover ? Theme.InkHover : Theme.Ink; text = Color.White; }
            else { fill = border = down ? Theme.DangerDown : hover ? Theme.DangerHover : Theme.Danger; text = Color.White; }

            Draw.Box(g, ClientRectangle, Theme.S(5), fill, border, Theme.S(1));
            if (Focused && ShowFocusCues && Enabled)
            {
                var r = ClientRectangle;
                if (kind == BtnKind.Normal) Draw.Box(g, r, Theme.S(5), fill, Theme.Ink, Theme.S(2));
                else { r.Inflate(-Theme.S(3), -Theme.S(3)); Draw.Box(g, r, Theme.S(3), fill, Color.White, Theme.S(1)); }
            }
            var box = ClientRectangle;
            if (menu)
            {
                box.Width -= Theme.S(16);
                Draw.Arrow(g, Width - Theme.S(16), Height / 2, false, text);
            }
            TextRenderer.DrawText(g, Text, Font, box, text, Draw.OneLine | TextFormatFlags.HorizontalCenter);
        }
    }

    /// <summary>带边框的输入框，左边可以带 A / B 标记。</summary>
    sealed class Field : Panel
    {
        public readonly TextBox Box;
        readonly bool marked;
        readonly Side side;

        public Field(string cue) : this(cue, false, Side.A) { }
        public Field(string cue, Side side) : this(cue, true, side) { }

        Field(string cue, bool marked, Side side)
        {
            this.marked = marked;
            this.side = side;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.IBeam;
            AllowDrop = marked;
            Box = new TextBox { BorderStyle = BorderStyle.None, BackColor = Theme.Surface, ForeColor = Theme.Ink, AllowDrop = marked };
            Box.HandleCreated += delegate { NativeMethods.SendMessage(Box.Handle, NativeMethods.EM_SETCUEBANNER, (IntPtr)1, cue); };
            Box.Enter += delegate { Invalidate(); };
            Box.Leave += delegate { Invalidate(); };
            Controls.Add(Box);
            Height = Theme.S(34);
        }

        protected override void OnClick(EventArgs e) { Box.Focus(); base.OnClick(e); }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (Box == null) return;
            int left = marked ? Height + Theme.S(4) : Theme.S(10), h = Box.PreferredHeight;
            Box.SetBounds(left, (Height - h) / 2, Math.Max(10, Width - left - Theme.S(8)), h);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Draw.Fill(g, ClientRectangle, Parent == null ? Theme.Back : Parent.BackColor);
            Draw.Box(g, ClientRectangle, Theme.S(5), Theme.Surface, Box.Focused ? Theme.Ink : Theme.Line, Theme.S(1));
            if (!marked) return;
            int m = Theme.S(6);
            Draw.Badge(g, new Rectangle(m, m, Height - 2 * m, Height - 2 * m), side);
        }
    }

    /// <summary>结果分页的页签。用单选按钮做，所以键盘左右键也能切换。</summary>
    sealed class Tab : RadioButton
    {
        public readonly Control Page;
        string count = "";
        bool hover;

        public Tab(string text, Control page)
        {
            Page = page;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Text = text;
            UseMnemonic = false;
            AutoSize = true;
            Margin = new Padding(0);
            Cursor = Cursors.Hand;
        }

        public string Count
        {
            get { return count; }
            set
            {
                if (count == value) return;
                count = value;
                AccessibleName = Text + " " + value;
                if (Parent != null) Parent.PerformLayout();
                Invalidate();
            }
        }

        public override Size GetPreferredSize(Size proposed)
        {
            int w = Draw.Measure(Text, Theme.Bold).Width + Theme.S(12) * 2;
            if (count.Length > 0) w += Theme.S(6) + Draw.Measure(count, Theme.Font).Width;
            return new Size(w, Theme.S(40));
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Draw.Fill(g, ClientRectangle, Parent == null ? Theme.Back : Parent.BackColor);
            var font = Checked ? Theme.Bold : Theme.Font;
            int x = Theme.S(12), full = Draw.Measure(Text, Theme.Bold).Width;
            var r = new Rectangle(x, 0, full, Height);
            TextRenderer.DrawText(g, Text, font, r, Checked || hover ? Theme.Ink : Theme.Muted, Draw.OneLine | TextFormatFlags.HorizontalCenter);
            if (count.Length > 0)
                TextRenderer.DrawText(g, count, Theme.Font, new Rectangle(x + full + Theme.S(6), 0, Width, Height), Theme.Muted, Draw.OneLine);
            if (Checked) Draw.Fill(g, new Rectangle(x, Height - Theme.S(3), Width - 2 * x, Theme.S(3)), Theme.Ink);
            if (Focused && ShowFocusCues)
            {
                var f = ClientRectangle;
                f.Inflate(-Theme.S(3), -Theme.S(5));
                ControlPaint.DrawFocusRectangle(g, f);
            }
        }
    }

    /// <summary>
    /// 总览：还没开始时是说明，进行中是进度，完成后是两条错开的横条——
    /// 上面一条是 A，下面一条是 B，重叠的那一段就是两边都有的内容，长短按大小比例画。
    /// </summary>
    sealed class Overview : Control
    {
        enum Mode { Intro, Progress, Result }

        Mode mode;
        string title = "", right = "", line1 = "", line2 = "";
        double fraction;
        bool single;
        long[] sizes = new long[3];
        string[] names = new string[3], values = new string[3];
        readonly Rectangle[] hot = new Rectangle[6];    // 能点的地方：前三个是横条上的三段，后三个是下面的文字
        int hover = -1;

        /// <summary>点了某一段：0 = 仅 A 有，1 = 相同的，2 = 仅 B 有。</summary>
        public event Action<int> Picked;

        public Overview()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Surface;
            Height = Theme.S(106);
            TabStop = false;
        }

        public void ShowIntro(string head, string text)
        {
            mode = Mode.Intro; title = head; line1 = text; right = "";
            Changed(head + L.T(". ", "。") + text);
        }

        /// <param name="part">0..1；小于 0 表示还不知道总量</param>
        public void ShowProgress(string head, double part, string detail, string current)
        {
            mode = Mode.Progress; title = head; fraction = part; line1 = detail; line2 = current;
            right = part < 0 ? "" : (int)Math.Floor(Math.Min(1, part) * 100) + "%";
            Changed(head + " " + right);
        }

        public void ShowResult(ScanResult r, List<FileEntry> onlyA, List<FileEntry> onlyB)
        {
            mode = Mode.Result;
            single = r.Options.SingleFolder;
            long wasted = r.Groups.Sum(x => x.Wasted);
            title = r.Groups.Count == 0 ? (r.Handled ? L.T("All duplicates have been handled", "内容相同的文件都处理完了") : L.T("No files with identical content were found", "没有找到内容相同的文件"))
                  : L.F("{0:N0} {0:group|groups} of identical files. Keeping one of each frees {1}", "有 {0:N0} 组内容相同的文件，每组只留一份能腾出 {1}", r.Groups.Count, Util.FormatSize(wasted));
            string took = r.Elapsed.TotalSeconds < 1 ? L.T("took less than 1 second", "用时不到 1 秒") : L.T("took ", "用时 ") + Util.FormatDuration(r.Elapsed);
            if (single)
            {
                right = L.F("{0:N0} {0:file|files}, {1}", "{0:N0} 个文件，{1}", r.FilesA.Count, took);
                long all = r.FilesA.Sum(f => f.Size);
                int extra = r.Groups.Sum(x => x.Files.Count - 1);
                sizes = new[] { all - wasted, wasted, 0 };
                names = new[] { L.T("One of each", "每样只算一份"), L.T("Extra copies", "多出来的副本"), "" };
                values = new[] { Util.FormatSize(all - wasted), L.F("{0:N0}, {1}", "{0:N0} 个，{1}", extra, Util.FormatSize(wasted)), "" };
            }
            else
            {
                right = L.F("A: {0:N0} {0:file|files}, B: {1:N0} {1:file|files}, {2}", "A 有 {0:N0} 个文件，B 有 {1:N0} 个，{2}", r.FilesA.Count, r.FilesB.Count, took);
                var both = r.Groups.Where(x => x.HasA && x.HasB).ToList();
                sizes = new[] { onlyA.Sum(f => f.Size), both.Sum(x => x.Size), onlyB.Sum(f => f.Size) };
                names = new[] { L.T("Only in A", "仅 A 有"), L.T("In both", "两边都有"), L.T("Only in B", "仅 B 有") };
                values = new[]
                {
                    Count(L.F("{0:N0} {0:file|files}", "{0:N0} 个", onlyA.Count), sizes[0]), Count(L.F("{0:N0} {0:group|groups}", "{0:N0} 组", both.Count), sizes[1]), Count(L.F("{0:N0} {0:file|files}", "{0:N0} 个", onlyB.Count), sizes[2])
                };
            }
            Changed(title + L.T(". ", "。") + string.Join(L.T(", ", "，"), Enumerable.Range(0, single ? 2 : 3).Select(i => names[i] + " " + values[i])));
        }

        static string Count(string count, long bytes)
        {
            return bytes == 0 ? count : count + L.T(", ", "，") + Util.FormatSize(bytes);
        }

        void Changed(string spoken)
        {
            AccessibleName = spoken;
            for (int i = 0; i < hot.Length; i++) hot[i] = Rectangle.Empty;
            Invalidate();
        }

        /// <summary>按比例分宽度。再小的一段也留出看得见的一点。</summary>
        static int[] Split(long[] v, int width, int min)
        {
            var w = new int[v.Length];
            double sum = v.Sum(x => (double)x);
            if (sum <= 0) return w;
            int used = 0, big = 0;
            for (int i = 0; i < v.Length; i++)
            {
                w[i] = v[i] <= 0 ? 0 : Math.Max(min, (int)(v[i] / sum * width));
                used += w[i];
                if (w[i] > w[big]) big = i;
            }
            w[big] += width - used;
            return w;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Draw.Fill(g, ClientRectangle, BackColor);
            Draw.Fill(g, new Rectangle(0, 0, Width, Theme.S(1)), Theme.LineSoft);
            Draw.Fill(g, new Rectangle(0, Height - Theme.S(1), Width, Theme.S(1)), Theme.LineSoft);

            int pad = Theme.S(18), top = Theme.S(12), inner = Width - 2 * pad, th = Theme.S(26);
            int rw = right.Length == 0 ? 0 : Draw.Measure(right, mode == Mode.Progress ? Theme.Title : Theme.Font).Width;
            int tw = Math.Min(Draw.Measure(title, Theme.Title).Width, inner);
            TextRenderer.DrawText(g, title, Theme.Title, new Rectangle(pad, top, inner, th), Theme.Ink, Draw.OneLine | TextFormatFlags.EndEllipsis);
            if (tw + rw + Theme.S(20) <= inner)
                TextRenderer.DrawText(g, right, mode == Mode.Progress ? Theme.Title : Theme.Font, new Rectangle(pad, top, inner, th),
                    mode == Mode.Progress ? Theme.Ink : Theme.Muted, Draw.OneLine | TextFormatFlags.Right);

            int y = top + th + Theme.S(9);
            if (mode == Mode.Intro)
                TextRenderer.DrawText(g, line1, Theme.Font, new Rectangle(pad, y - Theme.S(3), inner, Height - y), Theme.Muted,
                    TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
            else if (mode == Mode.Progress) PaintProgress(g, pad, y, inner);
            else PaintBars(g, pad, y, inner);
        }

        void PaintProgress(Graphics g, int x, int y, int w)
        {
            int h = Theme.S(8);
            Draw.Box(g, new Rectangle(x, y, w, h), h / 2, Theme.LineSoft, Color.Empty, 0);
            if (fraction >= 0)
            {
                int fw = (int)(Math.Min(1, fraction) * w);
                if (fw > 0) Draw.Box(g, new Rectangle(x, y, Math.Max(h, fw), h), h / 2, Theme.Ink, Color.Empty, 0);
            }
            else
            {
                // 还不知道总量：一小段来回移动，表示正在进行
                int seg = w / 6;
                double t = Environment.TickCount % 2400 / 1200.0;
                int off = (int)((w - seg) * (t < 1 ? t : 2 - t));
                Draw.Box(g, new Rectangle(x + off, y, seg, h), h / 2, Theme.Ink, Color.Empty, 0);
            }
            y += h + Theme.S(6);
            TextRenderer.DrawText(g, line1, Theme.Font, new Rectangle(x, y, w, Theme.S(18)), Theme.Ink, Draw.OneLine | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(g, line2, Theme.Font, new Rectangle(x, y + Theme.S(18), w, Theme.S(18)), Theme.Muted, Draw.OneLine | TextFormatFlags.PathEllipsis);
        }

        void PaintBars(Graphics g, int x, int y, int w)
        {
            int bar = Theme.S(11), gap = Theme.S(2), letter = Theme.S(16);
            int bx = x + letter, bw = w - letter;
            var seg = Split(sizes, bw, Theme.S(8));
            int rows = single ? 1 : 2;
            for (int i = 0; i < rows; i++)
            {
                int by = y + i * (bar + gap);
                TextRenderer.DrawText(g, i == 0 ? "A" : "B", Theme.Bold, new Rectangle(x, by, letter, bar), i == 0 ? Theme.A : Theme.B, Draw.OneLine);
                Draw.Fill(g, new Rectangle(bx, by, bw, bar), Theme.Back);
            }
            // 上面一条是 A：只有 A 有的部分浅色，两边都有的部分深色；下面一条是 B，同理
            Draw.Fill(g, new Rectangle(bx, y, seg[0], bar), hover == 0 ? Mix(Theme.ASoft, Theme.A) : Theme.ASoft);
            Draw.Fill(g, new Rectangle(bx + seg[0], y, seg[1], bar), Theme.A);
            if (!single)
            {
                Draw.Fill(g, new Rectangle(bx + seg[0], y + bar + gap, seg[1], bar), Theme.B);
                Draw.Fill(g, new Rectangle(bx + seg[0] + seg[1], y + bar + gap, seg[2], bar), hover == 2 ? Mix(Theme.BSoft, Theme.B) : Theme.BSoft);
            }

            // 文字：左、中、右三段，中间那段尽量对准重叠的部分
            int ty = y + rows * (bar + gap) + Theme.S(4), lh = Theme.S(18), space = Theme.S(16);
            int n = single ? 2 : 3;
            var tw = new int[3];
            for (int i = 0; i < n; i++) tw[i] = Draw.Measure(names[i] + "  " + values[i], Theme.Font).Width + Theme.S(2);
            int first = bx, last = bx + bw - (single ? 0 : tw[2]);
            int mid = bx + seg[0] + seg[1] / 2 - tw[1] / 2;
            mid = Math.Max(first + tw[0] + space, Math.Min(mid, last - (single ? tw[1] : tw[1] + space)));
            var at = new[] { first, mid, last };
            int tall = rows * (bar + gap), sx = bx;
            for (int i = 0; i < n; i++)
            {
                hot[i] = new Rectangle(sx, y, seg[i], tall);
                hot[i + 3] = new Rectangle(at[i], y + tall, tw[i], ty + lh - y - tall);
                sx += seg[i];
                int nw = Draw.Measure(names[i] + "  ", Theme.Font).Width;
                TextRenderer.DrawText(g, names[i], hover == i && !single ? Theme.Bold : Theme.Font, new Rectangle(at[i], ty, nw + Theme.S(8), lh), Theme.Muted, Draw.OneLine);
                TextRenderer.DrawText(g, values[i], Theme.Font, new Rectangle(at[i] + nw, ty, tw[i], lh), Theme.Ink, Draw.OneLine);
            }
        }

        static Color Mix(Color a, Color b)
        {
            return Color.FromArgb((a.R * 3 + b.R) / 4, (a.G * 3 + b.G) / 4, (a.B * 3 + b.B) / 4);
        }

        int HitTest(Point p)
        {
            if (mode != Mode.Result || single) return -1;
            for (int i = 0; i < hot.Length; i++) if (hot[i].Contains(p)) return i % 3;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = HitTest(e.Location);
            if (h != hover) { hover = h; Cursor = h >= 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (hover >= 0) { hover = -1; Cursor = Cursors.Default; Invalidate(); }
            base.OnMouseLeave(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            int h = HitTest(e.Location);
            if (h >= 0 && Picked != null) Picked(h);
            base.OnMouseClick(e);
        }
    }

    /// <summary>文件表格。数据都由外面按需提供，几十万行也不卡。</summary>
    sealed class Grid : DataGridView
    {
        public string EmptyText = "";
        public int SideColumn = -1;             // 这一列显示 A / B 标记
        public int IconColumn = -1;             // 这一列文字前面带文件图标
        public int PathColumn = -1;             // 这一列太长时省略中间，保留最后一级文件夹名
        public Func<int, Image> IconOf;

        public Grid(string emptyText)
        {
            EmptyText = emptyText;
            DoubleBuffered = true;
            Dock = DockStyle.Fill;
            Margin = new Padding(0);
            VirtualMode = true;
            ReadOnly = true;
            AllowUserToAddRows = false;
            AllowUserToDeleteRows = false;
            AllowUserToResizeRows = false;
            RowHeadersVisible = false;
            SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            MultiSelect = true;
            BackgroundColor = Theme.Surface;
            BorderStyle = BorderStyle.None;
            CellBorderStyle = DataGridViewCellBorderStyle.None;
            EnableHeadersVisualStyles = false;
            ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            ColumnHeadersHeight = Theme.S(32);
            RowTemplate.Height = Theme.S(27);
            DefaultCellStyle.ForeColor = Theme.Ink;
            DefaultCellStyle.BackColor = Theme.Surface;
            DefaultCellStyle.SelectionBackColor = Theme.Selected;
            DefaultCellStyle.SelectionForeColor = Theme.Ink;
            ShowCellToolTips = true;
            StandardTab = true;
        }

        public DataGridViewColumn AddColumn(string header, int width, DataGridViewContentAlignment align, bool fill)
        {
            var c = new DataGridViewTextBoxColumn { HeaderText = header, Width = Theme.S(width), SortMode = DataGridViewColumnSortMode.Programmatic };
            c.DefaultCellStyle.Alignment = align;
            if (fill)
            {
                c.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;   // 几个这样的列按 width 的比例分掉剩下的宽度
                c.FillWeight = width;
                c.MinimumWidth = Theme.S(Math.Min(width, 140));
            }
            Columns.Add(c);
            return c;
        }

        /// <summary>换了一批数据：重设行数，回到顶部，不选中任何行。</summary>
        public void Reset(int rows)
        {
            RowCount = 0;
            RowCount = rows;
            ClearSelection();
            CurrentCell = null;
            Invalidate();
        }

        public void ShowSort(int col, bool desc)
        {
            foreach (DataGridViewColumn c in Columns)
                if (c.SortMode == DataGridViewColumnSortMode.Programmatic)
                    c.HeaderCell.SortGlyphDirection = c.Index != col ? SortOrder.None : desc ? SortOrder.Descending : SortOrder.Ascending;
        }

        public List<int> SelectedIndices()
        {
            var list = new List<int>();
            for (int i = Rows.GetFirstRow(DataGridViewElementStates.Selected); i >= 0; i = Rows.GetNextRow(i, DataGridViewElementStates.Selected)) list.Add(i);
            return list;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (RowCount > 0 || string.IsNullOrEmpty(EmptyText)) return;
            var r = new Rectangle(Theme.S(20), ColumnHeadersHeight, Math.Max(10, Width - Theme.S(40)), Math.Max(10, Height - ColumnHeadersHeight));
            TextRenderer.DrawText(e.Graphics, EmptyText, Theme.Font, r, Theme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        }

        static TextFormatFlags AlignOf(DataGridViewContentAlignment a)
        {
            return a == DataGridViewContentAlignment.MiddleRight ? TextFormatFlags.Right
                 : a == DataGridViewContentAlignment.MiddleCenter ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left;
        }

        protected override void OnCellPainting(DataGridViewCellPaintingEventArgs e)
        {
            base.OnCellPainting(e);
            if (e.Handled || e.ColumnIndex < 0) return;
            if (e.RowIndex < 0) { PaintHeader(e); e.Handled = true; return; }
            var col = Columns[e.ColumnIndex];
            if (col is DataGridViewCheckBoxColumn) return;

            bool sel = (e.State & DataGridViewElementStates.Selected) != 0;
            Draw.Fill(e.Graphics, e.CellBounds, sel ? e.CellStyle.SelectionBackColor : e.CellStyle.BackColor);
            string text = Convert.ToString(e.FormattedValue);
            var r = Rectangle.Inflate(e.CellBounds, -Theme.S(7), 0);
            if (e.ColumnIndex == SideColumn)
            {
                int d = Theme.S(17);
                if (text == "A" || text == "B")
                    Draw.Badge(e.Graphics, new Rectangle(r.X + (r.Width - d) / 2, r.Y + (r.Height - d) / 2, d, d), text == "A" ? Side.A : Side.B);
                e.Handled = true;
                return;
            }
            if (e.ColumnIndex == IconColumn && IconOf != null)
            {
                var img = IconOf(e.RowIndex);
                int d = Theme.S(16);
                if (img != null) e.Graphics.DrawImage(img, new Rectangle(r.X, r.Y + (r.Height - d) / 2, d, d));
                r.X += d + Theme.S(6);
                r.Width -= d + Theme.S(6);
            }
            TextRenderer.DrawText(e.Graphics, text, e.CellStyle.Font, r, sel ? e.CellStyle.SelectionForeColor : e.CellStyle.ForeColor,
                Draw.OneLine | AlignOf(col.DefaultCellStyle.Alignment) | (e.ColumnIndex == PathColumn ? TextFormatFlags.PathEllipsis : TextFormatFlags.EndEllipsis));
            e.Handled = true;
        }

        void PaintHeader(DataGridViewCellPaintingEventArgs e)
        {
            var g = e.Graphics;
            var col = Columns[e.ColumnIndex];
            Draw.Fill(g, e.CellBounds, Theme.Back);
            Draw.Fill(g, new Rectangle(e.CellBounds.X, e.CellBounds.Bottom - Theme.S(1), e.CellBounds.Width, Theme.S(1)), Theme.Line);
            var r = Rectangle.Inflate(e.CellBounds, -Theme.S(7), 0);
            TextRenderer.DrawText(g, col.HeaderText, Theme.Font, r, Theme.Muted, Draw.OneLine | HeaderAlign(col) | TextFormatFlags.EndEllipsis);
            var dir = col.HeaderCell.SortGlyphDirection;
            int x = dir == SortOrder.None ? -1 : ArrowX(col, e.CellBounds);
            if (x >= 0) Draw.Arrow(g, x, r.Y + r.Height / 2, dir == SortOrder.Ascending, Theme.Ink);
        }

        static TextFormatFlags HeaderAlign(DataGridViewColumn col)
        {
            return col is DataGridViewCheckBoxColumn ? TextFormatFlags.HorizontalCenter : AlignOf(col.DefaultCellStyle.Alignment);
        }

        /// <summary>排序箭头的中心画在哪。这一列太窄、放不下时返回 -1。</summary>
        public static int ArrowX(DataGridViewColumn col, Rectangle cell)
        {
            var align = HeaderAlign(col);
            var r = Rectangle.Inflate(cell, -Theme.S(7), 0);
            int w = Draw.Measure(col.HeaderText, Theme.Font).Width, d = Theme.S(9);
            int x = align == TextFormatFlags.Right ? r.Right - w - d : align == TextFormatFlags.HorizontalCenter ? r.X + (r.Width + w) / 2 + d : r.X + w + d;
            return x > cell.X + Theme.S(4) && x < cell.Right - Theme.S(2) ? x : -1;
        }
    }

    /// <summary>
    /// 按扩展名缓存的系统文件图标，已经缩放到正好要画的大小。
    /// 取图标要等系统回应，它忙的时候会等很久，所以在单独的线程里取，取到以后再重画。
    /// </summary>
    static class FileIcons
    {
        const string FolderKey = "\\";      // 扩展名里不会有反斜杠
        static readonly Dictionary<string, Image> map = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);
        static readonly Queue<string> wanted = new Queue<string>();
        static Thread worker;

        /// <summary>取到了一个新图标。在取图标的线程里发生。</summary>
        public static event Action Loaded;

        public static Image For(string name)
        {
            int dot = name.LastIndexOf('.');
            return Get(dot > 0 && name.Length - dot <= 12 ? name.Substring(dot) : "");
        }

        public static Image Folder { get { return Get(FolderKey); } }

        /// <summary>还没有取到时先返回 null。</summary>
        static Image Get(string key)
        {
            lock (map)
            {
                Image img;
                if (map.TryGetValue(key, out img)) return img;
                map[key] = null;
                wanted.Enqueue(key);
                Monitor.Pulse(map);
                if (worker == null)
                {
                    worker = new Thread(Run) { IsBackground = true };
                    worker.SetApartmentState(ApartmentState.STA);
                    worker.Start();
                }
                return null;
            }
        }

        static void Run()
        {
            while (true)
            {
                string key;
                lock (map)
                {
                    while (wanted.Count == 0) Monitor.Wait(map);
                    key = wanted.Dequeue();
                }
                Image img = null;
                try { img = key == FolderKey ? Load("", true) : Load(key, false); }
                catch (Exception) { }       // 没有图标不影响使用
                if (img == null) continue;
                lock (map) map[key] = img;
                var loaded = Loaded;
                if (loaded != null) loaded();
            }
        }

        static Image Load(string ext, bool isFolder)
        {
            // 屏幕缩放较高时，系统给的图标有时是一张小图贴在大画布的左上角，照画布大小画就只剩一点点。
            // 所以先看图案真正有多大：小图标不够大就换大图标，再缩放到正好
            int d = Theme.S(16), real = 0;
            Bitmap img = null;
            foreach (bool large in new[] { false, true })
            {
                var b = NativeMethods.TypeIcon(ext, isFolder, large);
                if (b == null) continue;
                if (img != null) img.Dispose();
                img = b;
                real = RealSize(b);
                if (real >= d) break;
            }
            if (img == null || (img.Width == d && real == d)) return img;
            var fit = new Bitmap(d, d, PixelFormat.Format32bppPArgb);
            using (img)
            using (var g = Graphics.FromImage(fit))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(img, new Rectangle(0, 0, d, d), new Rectangle(0, 0, real, real), GraphicsUnit.Pixel);
            }
            return fit;
        }

        /// <summary>图案真正的边长：铺满画布的就是画布大小，否则是装得下它的那个标准图标尺寸。</summary>
        static int RealSize(Bitmap b)
        {
            int edge = 0;
            for (int y = 0; y < b.Height; y++)
                for (int x = 0; x < b.Width; x++)
                    if (b.GetPixel(x, y).A > 8) edge = Math.Max(edge, Math.Max(x, y) + 1);
            if (edge == 0 || edge >= b.Width * 0.88) return b.Width;
            return Math.Min(b.Width, new[] { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 }.First(n => n >= edge));
        }
    }
}
