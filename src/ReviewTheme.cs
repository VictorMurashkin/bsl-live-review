using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

// Chrome only. Rich text, diagnostic markers and user fonts have their own settings.
sealed class ReviewTheme
{
    internal static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BSL Live Review", "appearance.txt");

    internal static readonly ReviewTheme[] All = {
        new ReviewTheme("designer", "Конфигуратор", 0xF6F5EC, 0xB7B7A9, 0xD8EAFA, 0x17659B, 0xEFEEE4, 0xFAFAF5, 7),
        new ReviewTheme("enterprise", "Предприятие 8.5", 0xFAF9F6, 0xC9C7BC, 0xFFF0B5, 0xF4BC00, 0xF4F3EF, 0xFFDF60, 10),
        new ReviewTheme("vs", "Visual Studio", 0xF5F5F5, 0xAAAABA, 0xD7E8FC, 0x7160B8, 0xE8E7EE, 0xEEEEF5, 6),
        new ReviewTheme("rider", "Rider", 0xF2F3F5, 0xCDD0D6, 0xDAE7FD, 0x3566C9, 0xF2F3F5, 0x3566C9, 9),
        new ReviewTheme("modern", "Современный", 0xF6F6F3, 0xC4C6C5, 0xDCEBF9, 0x1268A7, 0xF7F7F8, 0xE6F2FF, 8)
    };
    internal readonly string Name;
    readonly string id;
    internal readonly Color Surface, Border, Selection, Accent, Header, Action;
    readonly int spacing;
    static Color Rgb(int value) { return Color.FromArgb(value | unchecked((int)0xff000000)); }

    ReviewTheme(string key, string name, int surface, int border, int selection, int accent,
        int header, int action, int gap)
    {
        id = key; Name = name; Surface = Rgb(surface); Border = Rgb(border); Selection = Rgb(selection);
        Accent = Rgb(accent); Header = Rgb(header); Action = Rgb(action); spacing = gap;
    }

    internal static ReviewTheme Load(string path)
    {
        try
        {
            string key = File.ReadAllText(path).Trim();
            foreach (var theme in All) if (theme.id == key) return theme;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return All[0];
    }

    internal static volatile ReviewTheme Current = Load(SettingsPath);
    internal static event Action Changed;

    internal static void Select(ReviewTheme choice)
    {
        Current = choice;
        var refresh = Changed;
        if (refresh != null) refresh();
    }

    internal static ToolStripMenuItem Menu(string path)
    {
        var menu = new ToolStripMenuItem("Оформление");
        foreach (var theme in All)
        {
            var item = new ToolStripMenuItem(theme.Name) { Checked = Current == theme };
            item.Click += (s,e) =>
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, theme.id);
                }
                catch (Exception error)
                {
                    if (!(error is IOException || error is UnauthorizedAccessException)) throw;
                    MessageBox.Show("Не удалось сохранить оформление. " + error.Message, "BSL Live Review",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                foreach (ToolStripMenuItem option in menu.DropDownItems) option.Checked = option == item;
                Select(theme);
            };
            menu.DropDownItems.Add(item);
        }
        return menu;
    }

    internal void Apply(Control c)
    {
        if (c is RichTextBox || c.IsDisposed) return;
        var button = c as Button;
        var tabs = c as TabControl;
        var grid = c as DataGridView;
        if (button != null)
        {
            bool primary = button == button.FindForm().AcceptButton || button.DialogResult == DialogResult.OK;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderColor = Border;
            button.FlatAppearance.MouseOverBackColor = Selection;
            button.FlatAppearance.MouseDownBackColor = Header;
            button.BackColor = primary ? Action : Color.White;
            button.ForeColor = primary && id == "rider" ? Color.White : Color.FromArgb(35, 40, 46);
            if (primary && id == "rider")
            {
                button.FlatAppearance.MouseOverBackColor = Color.FromArgb(42,83,170);
                button.FlatAppearance.MouseDownBackColor = Color.FromArgb(32,66,145);
            }
        }
        else if (tabs != null)
        {
            tabs.DrawItem -= DrawTab;
            tabs.DrawItem += DrawTab;
            tabs.DrawMode = TabDrawMode.OwnerDrawFixed;
            // Changing TabControl.Padding recreates the native handle and drops virtual list selection.
            if (tabs.Padding != new Point(10, 5)) tabs.Padding = new Point(10, 5);
            foreach (TabPage page in tabs.TabPages) page.Padding = new Padding(spacing);
        }
        else if (grid != null)
        {
            grid.EnableHeadersVisualStyles = false;
            grid.ColumnHeadersDefaultCellStyle.BackColor = Header;
            grid.DefaultCellStyle.SelectionBackColor = Selection;
            grid.DefaultCellStyle.SelectionForeColor = Color.Black;
            grid.BackgroundColor = Color.White;
            grid.GridColor = Border;
            grid.CellBorderStyle = id == "designer" ? DataGridViewCellBorderStyle.Single : DataGridViewCellBorderStyle.SingleHorizontal;
            return;
        }
        else if (c is TextBox) c.BackColor = ((TextBox)c).ReadOnly ? Header : Color.White;
        else if (c is ComboBox) ((ComboBox)c).FlatStyle = id == "designer" ? FlatStyle.Standard : FlatStyle.Flat;
        else if (c is CheckBox) ((CheckBox)c).FlatStyle = id == "designer" ? FlatStyle.Standard : FlatStyle.Popup;
        else if (c is LinkLabel) ((LinkLabel)c).LinkColor = id == "enterprise" ? Color.FromArgb(126,85,0) : Accent;
        else if (c is Form || c is Panel || c is GroupBox) c.BackColor = Surface;
        foreach (Control child in c.Controls) Apply(child);
    }

    static void DrawTab(object sender, DrawItemEventArgs e)
    {
        var tabs = (TabControl)sender;
        if (e.Index < 0 || e.Index >= tabs.TabCount) return;
        var theme = Current;
        var rect = e.Bounds;
        bool active = tabs.SelectedIndex == e.Index;
        bool badge = theme.id == "rider";
        using (var fill = new SolidBrush(active ? (badge ? theme.Selection : Color.White) : theme.Header))
            e.Graphics.FillRectangle(fill, rect);
        if (active && !badge)
        {
            using (var bar = new SolidBrush(theme.Accent))
                e.Graphics.FillRectangle(bar, rect.Left, theme.id == "vs" ? rect.Top : rect.Bottom - 3, rect.Width, 3);
        }
        TextRenderer.DrawText(e.Graphics, tabs.TabPages[e.Index].Text, tabs.Font, rect,
            active && (badge || theme.id == "modern") ? theme.Accent : SystemColors.ControlText,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        if ((e.State & DrawItemState.Focus) != 0) ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(rect,-2,-2));
    }
}

class ReviewForm : Form
{
    protected override void OnLoad(EventArgs e)
    {
        ReviewTheme.Changed -= RefreshTheme;
        ReviewTheme.Changed += RefreshTheme;
        RefreshTheme();
        base.OnLoad(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) ReviewTheme.Changed -= RefreshTheme;
        base.Dispose(disposing);
    }

    // The tray owns a different STA. Never wait for a modal window to finish.
    void RefreshTheme()
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke((Action)RefreshTheme); }
            catch (InvalidOperationException) { /* Window closed while dispatching. */ }
            return;
        }
        SuspendLayout();
        try { ReviewTheme.Current.Apply(this); }
        finally { ResumeLayout(true); }
        Invalidate(true);
    }
}

sealed class ReviewListView : ListView
{
    internal int SeverityColumn = -1;

    internal ReviewListView()
    {
        DoubleBuffered = true;
        OwnerDraw = true;
    }

    protected override void OnDrawColumnHeader(DrawListViewColumnHeaderEventArgs e)
    {
        var theme = ReviewTheme.Current;
        using (var brush = new SolidBrush(theme.Header)) e.Graphics.FillRectangle(brush, e.Bounds);
        using (var pen = new Pen(theme.Border)) e.Graphics.DrawRectangle(pen, e.Bounds);
        var r = e.Bounds;
        if (r.Width <= 8) return;
        r.Inflate(-4,0);
        TextRenderer.DrawText(e.Graphics, e.Header.Text, Font, r, ForeColor, TextFormatFlags.NoPadding |
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }

    protected override void OnDrawSubItem(DrawListViewSubItemEventArgs e)
    {
        var theme = ReviewTheme.Current;
        var r = e.Bounds;
        bool selected = e.Item.Selected && (Focused || !HideSelection);
        bool custom = !e.Item.UseItemStyleForSubItems && e.SubItem.BackColor != BackColor;
        Color paper = selected && !custom ? theme.Selection : e.SubItem.BackColor;
        using (var brush = new SolidBrush(paper)) e.Graphics.FillRectangle(brush, r);
        if (selected && e.ColumnIndex == 0)
            using (var bar = new SolidBrush(theme.Accent)) e.Graphics.FillRectangle(bar, r.X, r.Y, 3, r.Height);
        if (theme == ReviewTheme.All[0] || theme == ReviewTheme.All[1])
            using (var pen = new Pen(theme.Header)) e.Graphics.DrawLine(pen, r.Left, r.Bottom-1, r.Right, r.Bottom-1);
        if (r.Width <= 8) return;
        r.Inflate(-4,0);
        if (e.ColumnIndex == SeverityColumn && e.SubItem.Text.Length > 0)
        {
            var ink = e.SubItem.Text == "Ошибка" ? Color.Firebrick :
                e.SubItem.Text == "Предупреждение" ? Color.DarkOrange : Color.SteelBlue;
            int d = Math.Max(6, Font.Height / 2);
            using (var marker = new SolidBrush(ink))
            {
                var box = new Rectangle(r.Left, r.Top + (r.Height - d) / 2, d, d);
                if (theme == ReviewTheme.All[2]) e.Graphics.FillRectangle(marker, box);
                else e.Graphics.FillEllipse(marker, box);
            }
            r.X += d + 4;
            r.Width -= d + 4;
        }
        if (r.Width <= 0) return;
        TextRenderer.DrawText(e.Graphics, e.SubItem.Text, e.SubItem.Font, r, e.SubItem.ForeColor,
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}
