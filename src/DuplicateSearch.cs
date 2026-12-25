using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

sealed class DuplicateSearch
{
    internal sealed class Pair
    {
        internal Span Left, Right;
        internal int Count;
        internal static string Lines(Span range)
        {
            return (range.start.line + 1) + "–" + (range.end.line + 1);
        }
        public override string ToString()
        {
            return "Строки " + Lines(Left) + " и " + Lines(Right) + " · строк кода: " + Count;
        }
    }

    sealed class Row
    {
        internal int Id, First, Last;
    }

    static readonly HashSet<string> Boundaries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "Процедура", "КонецПроцедуры", "Функция", "КонецФункции",
        "Procedure", "EndProcedure", "Function", "EndFunction"
    };
    internal readonly List<Pair> Pairs = new List<Pair>();
    internal bool Limited;

    static List<Row> Rows(ModuleAnalysis cache, int[] lines)
    {
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var rows = new List<Row>();
        var key = new StringBuilder();
        int first = -1, last = -1;
        bool boundary = false;
        Action flush = () => {
            if (first < 0) return;
            string value = key.ToString();
            int id;
            if (boundary) id = 0;
            else if (!ids.TryGetValue(value, out id)) ids.Add(value, id = ids.Count + 1);
            rows.Add(new Row { Id = id, First = first, Last = last });
            key.Clear();
            boundary = false;
        };
        foreach (Match token in cache.All)
        {
            cache.Token.ThrowIfCancellationRequested();
            string value = token.Value;
            if (value.StartsWith("//", StringComparison.Ordinal)) continue;
            int line = ModuleText.PositionAt(lines, token.Index).line;
            if (line != last) { flush(); first = line; }
            last = ModuleText.PositionAt(lines, token.Index + token.Length - 1).line;
            if (Boundaries.Contains(value)) boundary = true;
            if (value[0] != '"' && value[0] != '\'') value = value.ToUpperInvariant();
            // Length prefixes preserve token boundaries, e.g. "A B" versus "AB".
            key.Append(value.Length).Append(':').Append(value);
        }
        flush();
        return rows;
    }

    static Span Range(List<Row> rows, int start, int count, int[] lines, string source)
    {
        int last = rows[start + count - 1].Last;
        int end = last + 1 < lines.Length ? lines[last + 1] - 1 : source.Length;
        if (end > 0 && source[end - 1] == '\r') end--;
        return new Span { start = new Position { line = rows[start].First }, end = ModuleText.PositionAt(lines, end) };
    }

    internal static DuplicateSearch Find(string source, int minimum, ModuleAnalysis cache = null)
    {
        if (minimum < 2 || minimum > 100) throw new ArgumentOutOfRangeException("minimum");
        var result = new DuplicateSearch();
        cache = cache ?? new ModuleAnalysis(source);
        var lines = cache.Lines;
        var rows = Rows(cache, lines);
        var starts = new Dictionary<string, List<int>>();
        // Bound candidate work for generated modules containing thousands of identical lines.
        int budget = 2000000;
        var key = new StringBuilder();
        for (int j = 0; j + minimum <= rows.Count; j++)
        {
            cache.Token.ThrowIfCancellationRequested();
            key.Clear();
            for (int k = 0; k < minimum; k++)
            {
                int id = rows[j + k].Id;
                if (id == 0) { key.Clear(); j += k; break; }
                key.Append(id).Append(',');
            }
            if (key.Length == 0) continue;
            string seed = key.ToString();
            List<int> previous;
            if (!starts.TryGetValue(seed, out previous)) starts.Add(seed, previous = new List<int>());
            foreach (int i in previous)
            {
                if (--budget <= 0) { result.Limited = true; return result; }
                if (j - i < minimum) break;
                if (i > 0 && rows[i - 1].Id != 0 && rows[i - 1].Id == rows[j - 1].Id) continue;
                int count = minimum;
                while (i + count < j && j + count < rows.Count && rows[i + count].Id != 0 &&
                    rows[i + count].Id == rows[j + count].Id)
                {
                    if (--budget <= 0) { result.Limited = true; return result; }
                    count++;
                }
                if (result.Pairs.Count == 300) { result.Limited = true; return result; }
                result.Pairs.Add(new Pair { Count = count, Left = Range(rows, i, count, lines, source),
                    Right = Range(rows, j, count, lines, source) });
            }
            previous.Add(j);
        }
        return result;
    }
}

sealed partial class DiagnosticsWindow
{
    readonly TabPage duplicatesTab = new TabPage("Дубли") { Padding = new Padding(6) };
    readonly NumericUpDown duplicateMinimum = new NumericUpDown { Minimum = 2, Maximum = 100, Value = 5,
        Width = 62, AccessibleName = "Минимум строк кода" };
    readonly Button duplicateFind = new Button { Text = "Найти дубли", AutoSize = true, Enabled = false };
    readonly ComboBox duplicatePairs = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList,
        AccessibleName = "Пары повторяющихся фрагментов" };
    readonly Label duplicateStatus = new Label { Dock = DockStyle.Bottom, AutoSize = true };
    readonly Button duplicateGoLeft = new Button { Dock = DockStyle.Top, AutoSize = true };
    readonly Button duplicateGoRight = new Button { Dock = DockStyle.Top, AutoSize = true };
    readonly RichTextBox duplicateLeft = DuplicateBox("Первый фрагмент"), duplicateRight = DuplicateBox("Второй фрагмент");
    Report duplicateReport;
    ModuleAnalysis duplicateCache;
    ModuleSelection duplicateModule;
    int duplicateGeneration;

    static RichTextBox DuplicateBox(string name)
    {
        return new RichTextBox { AccessibleName = name, Dock = DockStyle.Fill, ReadOnly = true,
            WordWrap = false, DetectUrls = false, ScrollBars = RichTextBoxScrollBars.Both };
    }

    void SetupDuplicates()
    {
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top };
        actions.Controls.AddRange(new Control[] { new Label { Text = "Минимум строк кода", AutoSize = true,
            Anchor = AnchorStyles.Left }, duplicateMinimum, duplicateFind });
        var panes = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        foreach (bool left in new[] { true, false })
        {
            panes.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            var pane = new Panel { Dock = DockStyle.Fill };
            pane.Controls.Add(left ? duplicateLeft : duplicateRight);
            pane.Controls.Add(left ? duplicateGoLeft : duplicateGoRight);
            panes.Controls.Add(pane, 0, left ? 0 : 1);
        }
        duplicatesTab.Controls.AddRange(new Control[] { panes, duplicateStatus, duplicatePairs, actions });
        tabs.TabPages.Add(duplicatesTab);
        duplicatePairs.SelectedIndexChanged += (s,e) => RenderDuplicate();
        duplicateMinimum.ValueChanged += (s,e) => ResetDuplicates();
        duplicateFind.Click += async (s,e) => await FindDuplicates();
        duplicateGoLeft.Click += async (s,e) => await JumpDuplicate(true);
        duplicateGoRight.Click += async (s,e) => await JumpDuplicate(false);
        ResetDuplicates();
    }

    void UpdateDuplicates(LivePreview editor)
    {
        var next = tabs.SelectedTab == duplicatesTab ? editor.CurrentReport : null;
        if (duplicateReport == next) return;
        duplicateReport = next;
        duplicateCache = next == null ? null : editor.Analysis;
        duplicateModule = next == null ? null : editor.ReportSnapshot();
        ResetDuplicates();
    }

    void ResetDuplicates()
    {
        duplicateGeneration++;
        duplicatePairs.Items.Clear();
        RenderDuplicate();
        duplicateFind.Enabled = duplicateModule != null;
        duplicateStatus.Text = duplicateModule == null ? "Ожидаем проверку модуля." :
            "Пробелы и комментарии вне строк не учитываются.";
    }

    async Task FindDuplicates()
    {
        var module = duplicateModule;
        if (module == null) return;
        int generation = ++duplicateGeneration;
        int minimum = (int)duplicateMinimum.Value;
        duplicateFind.Enabled = false;
        duplicateStatus.Text = "Ищем повторяющиеся фрагменты…";
        try
        {
            var cache = duplicateCache;
            var found = await Task.Run(() => DuplicateSearch.Find(module.Source, minimum, cache));
            if (IsDisposed || generation != duplicateGeneration) return;
            duplicatePairs.Items.Clear();
            duplicatePairs.Items.AddRange(found.Pairs.OrderByDescending(p => p.Count).ToArray());
            if (duplicatePairs.Items.Count > 0) duplicatePairs.SelectedIndex = 0;
            duplicateStatus.Text = found.Limited ? "Показана часть пар (" + found.Pairs.Count + "). Увеличьте минимум строк." :
                found.Pairs.Count == 0 ? "Дублей такой длины нет." : "Найдено пар: " + found.Pairs.Count;
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!IsDisposed && generation == duplicateGeneration) duplicateStatus.Text = "Не удалось сравнить фрагменты.";
            LivePreview.Log("duplicate search: " + error.GetType().Name);
        }
        finally { if (!IsDisposed && generation == duplicateGeneration) duplicateFind.Enabled = true; }
    }

    void RenderDuplicate()
    {
        var pair = duplicatePairs.SelectedItem as DuplicateSearch.Pair;
        duplicateGoLeft.Enabled = duplicateGoRight.Enabled = pair != null;
        duplicateGoLeft.Text = pair == null ? "Первый фрагмент" : "К строкам " + DuplicateSearch.Pair.Lines(pair.Left);
        duplicateGoRight.Text = pair == null ? "Второй фрагмент" : "К строкам " + DuplicateSearch.Pair.Lines(pair.Right);
        if (pair == null) { duplicateLeft.Clear(); duplicateRight.Clear(); return; }
        var palette = BslPreviewPalette.Load(BslPreviewPalette.SettingsPath);
        string source = duplicateModule.Source;
        var lines = ModuleText.LineOffsets(source);
        Action<RichTextBox, Span> render = (box, span) => {
            int start = lines[span.start.line];
            int end = ModuleText.Offset(lines, source, span.end);
            box.BackColor = palette.Background;
            box.Rtf = BslPreviewColoring.ToRtf(source.Substring(start, end - start), box.Font, palette);
            box.Select(0, 0);
            box.ScrollToCaret();
        };
        render(duplicateLeft, pair.Left);
        render(duplicateRight, pair.Right);
    }

    async Task JumpDuplicate(bool left)
    {
        var pair = duplicatePairs.SelectedItem as DuplicateSearch.Pair;
        var module = duplicateModule;
        if (pair == null || module == null) return;
        var range = left ? pair.Left : pair.Right;
        await RunCommand(duplicateStatus, async editor => {
            if (duplicateReport != editor.CurrentReport || !await editor.NavigateToSnapshot(module, range, "duplicate"))
                throw new InvalidOperationException("Модуль изменился. Повторите поиск.");
            duplicateStatus.Text = "Переход к строкам " + DuplicateSearch.Pair.Lines(range);
        });
    }
}
