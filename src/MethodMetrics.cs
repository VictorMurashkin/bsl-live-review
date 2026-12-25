using System;
using System.Linq;
using System.Windows.Forms;

sealed partial class DiagnosticsWindow
{
    readonly CheckBox showMetrics = new CheckBox { Text = "Метрики", AutoSize = true, Anchor = AnchorStyles.Left };
    readonly ListView metricsList = new ReviewListView { Dock = DockStyle.Fill, View = View.Details,
        FullRowSelect = true, MultiSelect = false, HideSelection = false, Visible = false,
        AccessibleName = "Метрики методов", ShowItemToolTips = true };
    LivePreview metricsEditor;
    MethodMetric[] metricRows;
    int metricsGeneration, loadingGeneration = -1, sortMetric = 2;
    bool descendingMetric = true;
    static readonly string[] MetricNames = { "Метод", "Строк", "Когнитивная", "Цикломатическая", "Замечаний" };

    void SetupMetrics(FlowLayoutPanel actions)
    {
        int[] widths = { 230, 80, 125, 155, 110 };
        for (int i = 0; i < widths.Length; i++)
            metricsList.Columns.Add(MetricNames[i], widths[i], i == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right);
        outlineTab.Controls.Add(metricsList);
        actions.Controls.Add(showMetrics);
        showMetrics.CheckedChanged += (s,e) => {
            symbols.Visible = !showMetrics.Checked;
            metricsList.Visible = showMetrics.Checked;
            RefreshSymbols();
        };
        metricsList.ColumnClick += (s,e) => {
            descendingMetric = sortMetric == e.Column ? !descendingMetric : e.Column != 0;
            sortMetric = e.Column;
            FillMetrics();
        };
        metricsList.SelectedIndexChanged += (s,e) => UpdateSymbolNavigation();
        metricsList.ItemActivate += (s,e) => NavigateMetric();
    }

    async void RefreshMetrics()
    {
        if (metricRows != null) { FillMetrics(); return; }
        metricsList.Items.Clear();
        goSymbol.Enabled = false;
        var editor = metricsEditor;
        var current = outline;
        if (current == null || current.Symbols == null || editor == null || current != editor.CurrentOutline)
        {
            outlineStatus.Text = current == null ? "Ожидаем структуру модуля." : "Метрики недоступны.";
            return;
        }
        outlineStatus.Text = "Получаем метрики методов…";
        int generation = metricsGeneration;
        if (loadingGeneration == generation) return;
        loadingGeneration = generation;
        var diagnostics = editor.CurrentReport.diagnostics;
        var token = editor.Analysis.Token;
        var updates = new Progress<MethodMetric[]>(partial => {
            if (IsDisposed || loadingGeneration != generation || generation != metricsGeneration ||
                token.IsCancellationRequested || editor != metricsEditor || current != editor.CurrentOutline) return;
            metricRows = partial;
            if (!showMetrics.Checked) return;
            if (metricsList.Items.Count == 0) FillMetrics();
            else
            {
                var bySymbol = partial.ToDictionary(row => row.Symbol);
                metricsList.BeginUpdate();
                try
                {
                    foreach (ListViewItem item in metricsList.Items)
                    {
                        var row = bySymbol[(ModuleSymbol)item.Tag];
                        item.SubItems[2].Text = MetricText(row.Cognitive);
                        item.SubItems[3].Text = MetricText(row.Cyclomatic);
                    }
                }
                finally { metricsList.EndUpdate(); }
            }
            outlineStatus.Text = "Получаем метрики методов…";
        });
        MethodMetric[] result;
        try
        {
            result = await editor.LoadMetrics(current, diagnostics, ((IProgress<MethodMetric[]>)updates).Report);
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed && generation == metricsGeneration && !token.IsCancellationRequested)
            {
                metricRows = null;
                if (showMetrics.Checked) outlineStatus.Text = "Расчёт прерван. Включите метрики повторно.";
            }
            return;
        }
        catch (Exception error)
        {
            LivePreview.Log("method metrics: " + error.GetType().Name);
            result = MethodMetric.Collect(current.Symbols, diagnostics);
        }
        finally { if (loadingGeneration == generation) loadingGeneration = -1; }
        if (IsDisposed || generation != metricsGeneration || editor != metricsEditor || current != editor.CurrentOutline) return;
        metricRows = result;
        if (showMetrics.Checked) FillMetrics();
    }

    static string MetricText(int? value) { return value.HasValue ? value.Value.ToString() : "—"; }

    void FillMetrics()
    {
        if (metricRows == null) return;
        string filter = symbolFilter.Text.Trim();
        var rows = metricRows.Where(m => m.Symbol.name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);
        Func<MethodMetric, int?> number = m => sortMetric == 1 ? m.Lines : sortMetric == 2 ? m.Cognitive :
            sortMetric == 3 ? m.Cyclomatic : m.Remarks;
        if (sortMetric == 0)
            rows = descendingMetric ? rows.OrderByDescending(m => m.Symbol.name) : rows.OrderBy(m => m.Symbol.name);
        else
            rows = rows.OrderBy(m => !number(m).HasValue)
                .ThenBy(m => descendingMetric ? -number(m) : number(m)).ThenBy(m => m.Symbol.name);
        var selected = metricsList.SelectedItems.Count == 1 ? metricsList.SelectedItems[0].Tag : null;
        metricsList.BeginUpdate();
        try
        {
            metricsList.Items.Clear();
            for (int i = 0; i < MetricNames.Length; i++)
                metricsList.Columns[i].Text = MetricNames[i] + (i != sortMetric ? "" : descendingMetric ? " ▼" : " ▲");
            foreach (var m in rows)
                metricsList.Items.Add(new ListViewItem(new[] { m.Symbol.name, m.Lines.ToString(),
                    MetricText(m.Cognitive), MetricText(m.Cyclomatic), m.Remarks.ToString() }) {
                    Tag = m.Symbol, ToolTipText = m.Symbol.name + m.Symbol.detail +
                        " · строка " + (m.Symbol.selectionRange.start.line + 1) });
        }
        finally { metricsList.EndUpdate(); }
        if (selected != null)
            foreach (ListViewItem item in metricsList.Items)
                if (ReferenceEquals(item.Tag, selected)) { item.Selected = true; item.EnsureVisible(); break; }
        UpdateSymbolNavigation();
        outlineStatus.Text = metricsList.Items.Count == 0 ? "Методы не найдены." :
            "Методов: " + metricsList.Items.Count + " · Все замечания модуля" +
            (metricRows.Any(m => !m.Cognitive.HasValue || !m.Cyclomatic.HasValue) ? " · — нет данных" : "");
    }

    void NavigateMetric()
    {
        if (metricsList.SelectedItems.Count != 1 || navigateSymbol == null || outline == null ||
            !ReferenceEquals(renderedOutline, outline) || FilterChanged) return;
        if (!navigateSymbol(outline, (ModuleSymbol)metricsList.SelectedItems[0].Tag))
            outlineStatus.Text = "Переход недоступен. Проверьте открытый модуль.";
    }
}
