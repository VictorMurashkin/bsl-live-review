using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;

sealed class ComparisonPlan
{
    internal sealed class Scope
    {
        internal string Name, Kind;
        internal int Start, End;
        internal ModuleChange Change;
        internal string Key { get { return Kind + ":" + Name; } }
    }

    internal readonly List<Scope> Scopes = new List<Scope>();
    internal readonly ModuleChange Whole;
    internal bool Incomplete;

    static readonly Regex Header = new Regex(
        @"^[ \t]*(?:(?:Асинх|Async)[ \t]+)?(?:(Процедура|Procedure|Функция|Function)\s+([\p{L}_][\w]*)\s*\(|(КонецПроцедуры|EndProcedure|КонецФункции|EndFunction)\b|#\s*(?:(Область|Region)\s+(\w+)|(КонецОбласти|EndRegion)\b))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static string Kind(string keyword)
    {
        return Regex.IsMatch(keyword, "Функци|Function", RegexOptions.IgnoreCase) ? "Функция" : "Процедура";
    }

    static List<Scope> Parse(string text, ModuleAnalysis cache, bool current)
    {
        var result = new List<Scope>();
        var regions = new Stack<Scope>();
        var lines = ModuleText.LineOffsets(text);
        Scope method = null;
        int directive = -1, last = -1;
        foreach (Match token in current ? (IEnumerable<Match>)cache.All : ModuleText.FormattingTokens.Matches(text).Cast<Match>())
        {
            cache.Token.ThrowIfCancellationRequested();
            if (token.Index < last) continue;
            int line = ModuleText.PositionAt(lines, token.Index).line;
            last = line + 1 < lines.Length ? lines[line + 1] : text.Length;
            string row = text.Substring(lines[line], last - lines[line]).TrimEnd('\r', '\n');
            if (row.TrimStart().StartsWith("&") && method == null)
            {
                if (directive < 0) directive = lines[line];
                continue;
            }
            int start = directive >= 0 ? directive : lines[line];
            directive = -1;
            var h = Header.Match(row);
            if (!h.Success) continue;
            if (h.Groups[1].Success)
            {
                if (method != null) return null;
                method = new Scope { Name = h.Groups[2].Value, Kind = Kind(h.Groups[1].Value), Start = start };
            }
            else if (h.Groups[3].Success)
            {
                if (method == null || method.Kind != Kind(h.Groups[3].Value)) return null;
                // A range ending at the line break must never absorb another statement.
                string tail = row.Substring(h.Length).TrimStart();
                if (tail.Length != 0 && !tail.StartsWith("//", StringComparison.Ordinal)) return null;
                method.End = lines[line] + row.Length;
                result.Add(method);
                method = null;
            }
            else if (h.Groups[4].Success)
                regions.Push(new Scope { Name = h.Groups[5].Value, Kind = "Область", Start = lines[line] });
            else
            {
                if (regions.Count == 0) return null;
                var region = regions.Pop();
                region.End = lines[line] + row.Length;
                result.Add(region);
            }
        }
        return method == null && regions.Count == 0 ? result : null;
    }

    internal ComparisonPlan(string original, string current, ModuleAnalysis cache = null)
    {
        Whole = new ModuleChange(0, current.Length, current, original);
        cache = cache ?? new ModuleAnalysis(current);
        var old = Parse(original, cache, false);
        var now = Parse(current, cache, true);
        if (old == null || now == null) { Incomplete = true; return; }
        var comparer = StringComparer.OrdinalIgnoreCase;
        var left = old.ToLookup(s => s.Key, comparer);
        var right = now.ToLookup(s => s.Key, comparer);
        string newline = current.Contains("\r\n") || (!current.Contains("\n") && original.Contains("\r\n")) ? "\r\n" : "\n";
        var rows = current.Split('\n');
        var oldRows = original.Split('\n');
        var starts = ModuleText.LineOffsets(current);
        var oldStarts = ModuleText.LineOffsets(original);
        var map = RemarkBaseline.Align(rows, oldRows);
        foreach (string key in left.Select(g => g.Key).Union(right.Select(g => g.Key), comparer))
        {
            cache.Token.ThrowIfCancellationRequested();
            if (left[key].Count() > 1 || right[key].Count() > 1) { Incomplete = true; continue; }
            var a = left[key].FirstOrDefault();
            var b = right[key].FirstOrDefault();
            var item = b ?? a;
            // Adding/removing region directives need not add/remove their contents.
            // A one-sided region has no reliable replacement range.
            if (item.Kind == "Область" && (a == null || b == null))
            { Incomplete = true; continue; }
            if (a != null && b == null && now.Any(m => m.Kind != "Область" && comparer.Equals(m.Name, a.Name)))
            { Incomplete = true; continue; }
            string value = a == null ? "" : original.Substring(a.Start, a.End - a.Start);
            int start, end;
            if (b == null)
            {
                int first = ModuleText.PositionAt(oldStarts, a.Start).line;
                int last = ModuleText.PositionAt(oldStarts, a.End).line;
                // Only insert beside a known boundary, never in the middle of another method.
                if (current.Length == 0) start = 0;
                else if (first == 0) { start = 0; value += newline; }
                else if (a.End == original.Length) { start = current.Length; value = newline + value; }
                else if (last + 1 < map.Length && map[last + 1] >= 0 && rows[map[last + 1]] == oldRows[last + 1])
                {
                    start = starts[map[last + 1]];
                    value += newline;
                }
                else if (map[first - 1] >= 0 && rows[map[first - 1]] == oldRows[first - 1])
                {
                    int prev = map[first - 1];
                    start = starts[prev] + rows[prev].TrimEnd('\r').Length;
                    value = newline + value;
                }
                else { Incomplete = true; continue; }
                if (now.Any(m => m.Kind != "Область" && m.Start < start && start < m.End))
                { Incomplete = true; continue; }
                end = start;
                item.Start = item.End = start;
            }
            else
            {
                start = b.Start;
                end = b.End;
                if (a == null)
                {
                    if (end < current.Length) end = current.IndexOf('\n', end) + 1;
                    else if (start > 0) start -= start > 1 && current[start - 2] == '\r' ? 2 : 1;
                }
            }
            string before = current.Substring(start, end - start);
            if (before != value) item.Change = new ModuleChange(start, end, before, value);
            Scopes.Add(item);
        }
        Scopes.Sort((a, b) => a.Start.CompareTo(b.Start));
    }
}

sealed class ModuleComparison : ReviewForm
{
    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr unused, ref Point point);
    readonly SplitContainer outer = new SplitContainer { Dock = DockStyle.Fill };
    readonly SplitContainer panes = new SplitContainer { Dock = DockStyle.Fill };
    readonly ListBox list = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true };
    readonly CheckBox changed = new CheckBox { Text = "Только изменённые", Dock = DockStyle.Top, AutoSize = true };
    readonly RichTextBox original = Pane("Исходный текст"), current = Pane("Текущий текст");
    readonly ComboBox lines = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    readonly ComboBox themes = new ComboBox { AccessibleName = "Палитра", Width = 205, DropDownStyle = ComboBoxStyle.DropDownList };
    readonly Button restore = new Button { AutoSize = true };
    readonly Button single = new Button { Text = "Вернуть строку", AutoSize = true };
    readonly Button previous = new Button { Text = "Назад", AutoSize = true };
    readonly Button next = new Button { Text = "Далее", AutoSize = true };
    readonly Label counter = new Label { AutoSize = true, Margin = new Padding(6, 8, 6, 0) };
    readonly ComparisonPlan plan;
    readonly EditPreviewItem[] edits;
    readonly Font codeFont;
    readonly string settings;
    bool syncing;
    internal EditPreviewItem Selected;

    static RichTextBox Pane(string title)
    {
        return new RichTextBox { Dock = DockStyle.Fill, AccessibleName = title, WordWrap = false,
            ReadOnly = true, DetectUrls = false, HideSelection = false, ScrollBars = RichTextBoxScrollBars.Both };
    }

    static void AddPane(Control panel, RichTextBox pane)
    {
        panel.Controls.Add(pane);
        panel.Controls.Add(new Label { Text = pane.AccessibleName, Dock = DockStyle.Top, Height = 25 });
    }

    internal ModuleComparison(ComparisonPlan plan, EditPreviewItem[] edits, PreviewFonts fonts, string settingsPath = null)
    {
        settings = settingsPath ?? Path.Combine(Path.GetDirectoryName(BslPreviewPalette.SettingsPath), "comparison.txt");
        this.plan = plan;
        this.edits = edits;
        Text = "Сравнение с исходным состоянием — BSL Live Review";
        StartPosition = FormStartPosition.Manual;
        MinimumSize = new Size(840, 430);
        Size = new Size(1220, 730);
        Padding = new Padding(10);
        ShowInTaskbar = false;
        codeFont = fonts.Create(FontRole.FormattingCode);
        original.Font = current.Font = codeFont;
        Disposed += (s,e) => codeFont.Dispose();
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        themes.Items.AddRange(BslPreviewPalette.Choices);
        themes.SelectedItem = BslPreviewPalette.Load(BslPreviewPalette.SettingsPath);
        top.Controls.AddRange(new Control[] { previous, counter, next, themes });
        if (plan.Incomplete) top.Controls.Add(new Label { Text = "Часть методов или областей не удалось сопоставить.",
            AutoSize = true, Margin = new Padding(6, 8, 0, 0) });
        var close = new Button { Text = "Закрыть", DialogResult = DialogResult.Cancel, AutoSize = true };
        CancelButton = close;
        var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 4, RowCount = 1 };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.Controls.AddRange(new Control[] { lines, single, restore, close });
        outer.Panel1.Controls.Add(list);
        outer.Panel1.Controls.Add(changed);
        outer.Panel2.Controls.Add(panes);
        AddPane(panes.Panel1, original);
        AddPane(panes.Panel2, current);
        Controls.Add(outer);
        Controls.Add(top);
        Controls.Add(bottom);
        Load += (s,e) => { RestoreLayout(); Populate(); };
        FormClosed += (s,e) => SaveLayout();
        changed.CheckedChanged += (s,e) => Populate();
        list.DrawMode = DrawMode.OwnerDrawFixed;
        list.ItemHeight = Math.Max(22, Font.Height + 6);
        list.DrawItem += (s,e) =>
        {
            if (e.Index < 0) return;
            e.DrawBackground();
            var item = e.Index == 0 ? null : visible[e.Index-1].Change;
            if (item != null)
            {
                var brush = item.Before.Length == 0 ? Brushes.IndianRed :
                    item.After.Length == 0 ? Brushes.MediumSeaGreen : Brushes.DodgerBlue;
                e.Graphics.FillRectangle(brush, e.Bounds.Left, e.Bounds.Top + 2, 4, e.Bounds.Height - 4);
            }
            var rect = e.Bounds;
            rect.X += 8;
            TextRenderer.DrawText(e.Graphics, list.Items[e.Index].ToString(), list.Font, rect, e.ForeColor,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            e.DrawFocusRectangle();
        };
        list.SelectedIndexChanged += (s,e) => Render();
        themes.SelectedIndexChanged += (s,e) =>
        {
            ((BslPreviewPalette)themes.SelectedItem).Save(BslPreviewPalette.SettingsPath);
            Render();
        };
        lines.SelectedIndexChanged += (s,e) => Locate();
        previous.Click += (s,e) => lines.SelectedIndex--;
        next.Click += (s,e) => lines.SelectedIndex++;
        single.Click += (s,e) => Choose(lines.SelectedItem as EditPreviewItem);
        restore.Click += (s,e) =>
        {
            var scope = Scope;
            if (scope == null && MessageBox.Show(this,
                "Вернуть весь модуль к запомненному состоянию? Все последующие правки будут заменены.",
                "Возврат модуля", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            if (scope != null && scope.Change != null && scope.Change.After.Length == 0 &&
                MessageBox.Show(this, "Удалить из модуля «" + scope.Name + "» вместе со всем содержимым?",
                    "Отмена добавления", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            Choose(new EditPreviewItem(restore.Text, scope == null ? plan.Whole : scope.Change));
        };
        foreach (var pane in new[] { original, current })
        {
            pane.VScroll += (s,e) => Sync(pane);
            pane.HScroll += (s,e) => Sync(pane);
        }
    }

    void Choose(EditPreviewItem item)
    {
        if (item == null || item.Change == null) return;
        Selected = item;
        DialogResult = DialogResult.OK;
    }

    void Sync(RichTextBox pane)
    {
        if (syncing) return;
        syncing = true;
        try
        {
            Point position = Point.Empty;
            SendMessage(pane.Handle, 0x04DD, IntPtr.Zero, ref position); // EM_GETSCROLLPOS
            SendMessage((pane == original ? current : original).Handle, 0x04DE, IntPtr.Zero, ref position);
        }
        finally { syncing = false; }
    }

    readonly List<ComparisonPlan.Scope> visible = new List<ComparisonPlan.Scope>();
    ComparisonPlan.Scope Scope { get { return list.SelectedIndex <= 0 ? null : visible[list.SelectedIndex - 1]; } }

    void Populate()
    {
        var selected = Scope;
        list.BeginUpdate();
        list.Items.Clear();
        visible.Clear();
        list.Items.Add("Весь модуль");
        foreach (var scope in plan.Scopes)
        {
            if (changed.Checked && scope.Change == null) continue;
            visible.Add(scope);
            var edit = scope.Change;
            list.Items.Add((edit == null ? "    " : edit.Before.Length == 0 ? "−  " :
                edit.After.Length == 0 ? "+  " : "~  ") + scope.Kind + " " + scope.Name);
        }
        list.HorizontalExtent = list.Items.Cast<string>().Max(label => TextRenderer.MeasureText(label, list.Font).Width) + 12;
        list.EndUpdate();
        list.SelectedIndex = visible.IndexOf(selected) + 1;
    }

    // Padding belongs only to the preview. Rollback offsets always refer to the unpadded document.
    internal static int[] AlignRows(ref string before, ref string after)
    {
        var a = before.Split('\n');
        var b = after.Split('\n');
        var map = RemarkBaseline.Align(a, b);
        var left = new List<string>();
        var right = new List<string>();
        int old = 0, row = 0;
        var display = new int[b.Length];
        for (int i = 0; i <= b.Length; i++)
        {
            int anchor = i == b.Length ? a.Length : map[i];
            if (anchor < 0) continue;
            while (old < anchor || row < i)
            {
                left.Add(old < anchor ? a[old++] : "");
                if (row < i) display[row] = right.Count;
                right.Add(row < i ? b[row++] : "");
            }
            if (i == b.Length) break;
            display[row] = right.Count;
            left.Add(a[old++]);
            right.Add(b[row++]);
        }
        before = string.Join("\n", left);
        after = string.Join("\n", right);
        return display;
    }

    int start;
    int[] displayRows, offsets;
    void Render()
    {
        if (list.SelectedIndex < 0) return;
        var scope = Scope;
        var change = scope == null ? plan.Whole : scope.Change;
        string unit = scope != null && scope.Kind == "Область" ? "область" : "метод";
        restore.Text = scope == null ? "Вернуть весь модуль…" :
            change != null && change.After.Length == 0 ? "Удалить " + unit + "…" :
            change != null && change.Before.Length == 0 ? "Восстановить " + unit : "Вернуть " + unit;
        restore.Enabled = change != null;
        start = change == null ? scope.Start : change.Start;
        string right = change == null ? plan.Whole.Before.Substring(scope.Start, scope.End - scope.Start) : change.Before;
        string left = change == null ? right : change.After;
        var palette = (BslPreviewPalette)themes.SelectedItem;
        original.BackColor = current.BackColor = palette.Background;
        string a = left.Replace("\r\n", "\n"), b = right.Replace("\r\n", "\n");
        offsets = ModuleText.LineOffsets(right);
        displayRows = AlignRows(ref a, ref b);
        var diff = new PreviewDifferences(a, b, true);
        original.Rtf = BslPreviewColoring.ToRtf(a, codeFont, palette, diff.Before, false, diff.OldChars, diff.After);
        current.Rtf = BslPreviewColoring.ToRtf(b, codeFont, palette, diff.After, true, diff.NewChars, diff.Before);
        lines.BeginUpdate();
        lines.Items.Clear();
        if (scope == null) lines.Items.AddRange(edits);
        else if (change != null && left.Length != 0 && right.Length != 0)
            lines.Items.AddRange(edits.Where(x => x.Change.Start >= start && x.Change.End <= change.End &&
                (x.Change.Start < change.End || change.End == plan.Whole.Before.Length)).ToArray());
        lines.EndUpdate();
        lines.Enabled = lines.Items.Count != 0;
        if (lines.Enabled) lines.SelectedIndex = 0;
        else Locate();
    }

    void Locate()
    {
        int index = lines.SelectedIndex;
        single.Enabled = index >= 0;
        previous.Enabled = index > 0;
        next.Enabled = index >= 0 && index + 1 < lines.Items.Count;
        counter.Text = index < 0 ? " " : string.Format("Правка {0} из {1}", index + 1, lines.Items.Count);
        if (index < 0) return;
        var edit = ((EditPreviewItem)lines.SelectedItem).Change;
        int offset = edit.Start - start;
        string text = plan.Whole.Before;
        if (offset < 0 || start + offset > text.Length) return;
        int row = ModuleText.PositionAt(offsets, offset).line;
        bool startsWithBreak = edit.Before.StartsWith("\n") || edit.Before.StartsWith("\r\n");
        if (startsWithBreak && row + 1 < displayRows.Length) row++;
        int displayRow = displayRows[row];
        if (edit.Before.Length == 0 && edit.After.EndsWith("\n") && displayRow > 0) displayRow--;
        int at = current.GetFirstCharIndexFromLine(displayRow);
        current.Select(at < 0 ? current.TextLength : at, 0);
        current.ScrollToCaret();
        Sync(current);
    }

    void RestoreLayout()
    {
        int tree = 235, split = -1;
        var area = (Owner == null ? Screen.FromPoint(Cursor.Position) : Screen.FromControl(Owner)).WorkingArea;
        Point? position = null;
        bool maximize = false;
        try
        {
            var values = File.ReadAllLines(settings).Select(int.Parse).ToArray();
            if ((values.Length == 4 || values.Length == 7) && values.Take(4).All(v => v > 0))
            {
                if (values.Length == 7)
                {
                    var point = new Point(values[4], values[5]);
                    var screen = Screen.AllScreens.FirstOrDefault(s => s.Bounds.Contains(point));
                    if (screen != null)
                    {
                        area = screen.WorkingArea;
                        position = point;
                    }
                    maximize = values[6] == 1;
                }
                Size = new Size(Math.Min(area.Width, values[0]), Math.Min(area.Height, values[1]));
                tree = values[2]; split = values[3];
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (FormatException) { }
        catch (OverflowException) { }
        Size = new Size(Math.Min(area.Width, Width), Math.Min(area.Height, Height));
        var origin = position ?? new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
        Location = new Point(Math.Max(area.Left, Math.Min(origin.X, area.Right - Width)),
            Math.Max(area.Top, Math.Min(origin.Y, area.Bottom - Height)));
        if (maximize) WindowState = FormWindowState.Maximized;
        outer.SplitterDistance = Math.Max(120, Math.Min(outer.Width - 350, tree));
        panes.SplitterDistance = Math.Max(130, Math.Min(panes.Width - 130, split < 0 ? panes.Width / 2 : split));
    }

    void SaveLayout()
    {
        var normal = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        if (normal.Width <= 0 || normal.Height <= 0) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settings));
            File.WriteAllLines(settings, new[] { normal.Width, normal.Height, outer.SplitterDistance,
                panes.SplitterDistance, normal.X, normal.Y, WindowState == FormWindowState.Maximized ? 1 : 0 }
                .Select(v => v.ToString()));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
