using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

sealed class ModuleOutline
{
    internal readonly int Revision;
    internal readonly ModuleSymbol[] Symbols;
    internal ModuleOutline(int revision, ModuleSymbol[] symbols) { Revision = revision; Symbols = symbols; }
}

sealed partial class DiagnosticsWindow : ReviewForm
{
    internal const string PanelName = "Помощник по модулю";
    const string CodePrompt = "Поставьте каретку на символ или выделите код в редакторе 1С.";

    [DllImport("user32.dll")]
    static extern bool GetClientRect(IntPtr window, out Rectangle rect);
    [DllImport("user32.dll")]
    static extern bool ClientToScreen(IntPtr window, ref Point point);

    readonly ListView rows = new ReviewListView
    {
        SeverityColumn = 3,
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        VirtualMode = true,
        MultiSelect = false,
        HideSelection = false
    };
    readonly TextBox explanation = new TextBox
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        AccessibleName = "Описание замечания",
        BorderStyle = BorderStyle.None,
        BackColor = Color.FromArgb(245, 247, 249)
    };
    readonly Button go = new Button { Text = "Перейти к строке", AutoSize = true, Enabled = false };
    readonly Button addWord = new Button { Text = "В словарь…", AutoSize = true, Visible = false };
    readonly Button quickFix = new Button { Text = "Исправления…", AutoSize = true, Enabled = false };
    readonly Label status = new Label { Dock = DockStyle.Top, AutoSize = true, MinimumSize = new Size(0, 28), Text = "Нет актуального отчёта." };
    readonly Button rememberRemarks = new Button { Text = "Запомнить исходное состояние", AutoSize = true, Enabled = false };
    readonly CheckBox onlyNewRemarks = new CheckBox { Text = "Только новые замечания", AutoSize = true, Anchor = AnchorStyles.None, Enabled = false };
    readonly Button compare = new Button { Text = "Сравнить…", AutoSize = true, Enabled = false };
    readonly Button resetRemarks = new Button { Text = "Сбросить исходное состояние", AutoSize = true, Enabled = false };
    readonly Func<Report, Diagnostic, bool> navigate;
    readonly Func<ModuleOutline, ModuleSymbol, bool> navigateSymbol;
    readonly Func<LivePreview> activateEditor;
    readonly TabControl tabs = new TabControl { Dock = DockStyle.Fill };
    readonly TabPage outlineTab = new TabPage("Структура") { Padding = new Padding(6) };
    readonly TreeView fullSymbols = new TreeView { Dock = DockStyle.Fill, HideSelection = false };
    readonly TreeView filteredSymbols = new TreeView { Dock = DockStyle.Fill, HideSelection = false, Visible = false };
    TreeView symbols;
    readonly TextBox symbolFilter = new TextBox { Dock = DockStyle.Top, AccessibleName = "Имя символа" };
    readonly Label outlineStatus = new Label { Dock = DockStyle.Top, AutoSize = true, MinimumSize = new Size(0, 24), Text = "Ожидаем структуру модуля." };
    readonly Button goSymbol = new Button { Text = "К объявлению", AutoSize = true, Enabled = false };
    readonly TabPage toolsTab = new TabPage("Код") { Padding = new Padding(6) };
    readonly TextBox symbolHelp = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
        ScrollBars = ScrollBars.Vertical, AccessibleName = "Сигнатура и описание" };
    readonly Button goDefinition = new Button { Text = "К определению", AutoSize = true, Enabled = false };
    readonly Label commandStatus = new Label { Dock = DockStyle.Top, AutoSize = true, MinimumSize = new Size(0, 36), Text = CodePrompt };
    Report report;
    Diagnostic[] displayedRemarks;
    bool synchronizingRemarks;
    bool hasRemarkBaseline;
    Diagnostic[] remarksByLine = new Diagnostic[0];
    ModuleOutline outline;
    ModuleOutline renderedOutline;
    ModuleOutline fullTreeOutline;
    string renderedFilter = "";
    ModuleSelection inspected;
    Span definition;
    bool commandRunning;
    internal bool CommandRunning { get { return commandRunning; } }
    internal event Action<string> ShortcutFeedback;

    void ReportCommandMessage(Label feedback, string message)
    {
        if (IsDisposed) return;
        feedback.Text = message;
        if (!Visible && ShortcutFeedback != null) ShortcutFeedback(message);
    }
    PreviewFonts fonts;
    readonly Font[] panelFonts = new Font[5];
    ModuleEditPreview openPreview;
    internal bool ShowingConfirmation { get; private set; }
    internal event Action OutlineRequested;
    internal event Action<bool> RemarkFilterChanged;
    internal event Action RemarkBaselineReset;
    internal event Func<Report, string, string> WordRequested;

    readonly Button signature = new Button { AutoSize = true };
    readonly Button format = new Button { AutoSize = true };
    readonly Button parameters = new Button { AutoSize = true };

    internal void RefreshShortcuts()
    {
        SetShortcut(signature, "Параметры вызова", EditorCommand.Signature);
        SetShortcut(format, "Форматировать выделение…", EditorCommand.Format);
        SetShortcut(parameters, "Добавить параметры запроса…", EditorCommand.QueryParameters);
        SetShortcut(compare, "Сравнить…", EditorCommand.Compare);
    }

    static void SetShortcut(Button button, string title, EditorCommand command)
    {
        var keys = EditorShortcuts.Current[command];
        button.Text = keys == "" ? title : title + " (" + keys + ")";
    }

    public DiagnosticsWindow(Func<Report, Diagnostic, bool> navigate, Func<ModuleOutline, ModuleSymbol, bool> navigateSymbol = null,
        Func<LivePreview> activateEditor = null, PreviewFonts fonts = null)
    {
        this.navigate = navigate;
        this.navigateSymbol = navigateSymbol;
        this.activateEditor = activateEditor;
        SuspendLayout();
        Text = PanelName + " — BSL Live Review";
        ClientSize = new Size(780, 400);
        MinimumSize = new Size(420, 250);
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.SizableToolWindow;
        ShowInTaskbar = false;
        TopMost = true;
        MaximizeBox = false;
        MinimizeBox = false;
        Padding = new Padding(12);
        AutoScaleMode = AutoScaleMode.Dpi;
        rows.Columns.Add("Строка", 60);
        var message = rows.Columns.Add("Сообщение", 360);
        rows.Columns.Add("Столбец", 68);
        rows.Columns.Add("Уровень", 120);
        rows.Columns.Add("Правило", 145);
        rows.ClientSizeChanged += (sender, args) =>
        {
            int otherWidths = rows.Columns[0].Width + rows.Columns[2].Width + rows.Columns[3].Width + rows.Columns[4].Width;
            message.Width = Math.Max(215, rows.ClientSize.Width - otherWidths - SystemInformation.VerticalScrollBarWidth);
        };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, MinimumSize = new Size(0, 38), Padding = new Padding(3) };
        actions.Controls.Add(go);
        actions.Controls.Add(quickFix);
        actions.Controls.Add(addWord);
        var remarks = new TabPage("Замечания") { Padding = new Padding(6) };
        var remarksSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal,
            SplitterWidth = 8, Panel1MinSize = 45, Panel2MinSize = 45,
            FixedPanel = FixedPanel.Panel2, AccessibleName = "Высота описания замечания" };
        Load += (sender, args) =>
        {
            int available = remarksSplit.Height - remarksSplit.SplitterWidth;
            int detailsHeight = Math.Max(remarksSplit.Panel2MinSize, available / 3);
            if (available - detailsHeight >= remarksSplit.Panel1MinSize)
                remarksSplit.SplitterDistance = available - detailsHeight;
        };
        remarksSplit.Panel1.Padding = new Padding(2);
        remarksSplit.Panel1.Paint += PaintRemarkFrame;
        remarksSplit.Panel1.Controls.Add(rows);
        remarksSplit.Panel2.Padding = new Padding(7);
        remarksSplit.Panel2.BackColor = explanation.BackColor;
        remarksSplit.Panel2.Paint += PaintRemarkFrame;
        remarksSplit.Panel2.Controls.Add(explanation);
        var reviewActions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(3) };
        reviewActions.Controls.AddRange(new Control[] { rememberRemarks, compare, onlyNewRemarks, resetRemarks });
        foreach (Control control in actions.Controls.Cast<Control>().Concat(reviewActions.Controls.Cast<Control>()))
            control.Margin = new Padding(3, 2, 5, 2);
        remarks.Controls.Add(remarksSplit);
        remarks.Controls.Add(actions);
        remarks.Controls.Add(reviewActions);
        remarks.Controls.Add(status);
        tabs.TabPages.Add(remarks);
        tabs.TabPages.Add(outlineTab);
        var symbolActions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, MinimumSize = new Size(0, 38) };
        symbolActions.Controls.Add(goSymbol);
        SetupMetrics(symbolActions);
        symbols = fullSymbols;
        outlineTab.Controls.Add(fullSymbols);
        outlineTab.Controls.Add(filteredSymbols);
        outlineTab.Controls.Add(symbolActions);
        outlineTab.Controls.Add(outlineStatus);
        outlineTab.Controls.Add(symbolFilter);
        outlineTab.Controls.Add(new Label { Text = "Фильтр по имени", Dock = DockStyle.Top, AutoSize = true, MinimumSize = new Size(0, 20) });
        tabs.TabPages.Add(toolsTab);
        SetupDuplicates();
        SetupQueries();
        SetupTasks();
        SetupHistory();
        var codeActions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, MinimumSize = new Size(0, 67) };
        var inspect = new Button { Text = "Справка о методе", AutoSize = true };
        RefreshShortcuts();
        var formatModule = new Button { Text = "Форматировать модуль…", AutoSize = true };
        codeActions.Controls.AddRange(new Control[] { inspect, goDefinition, signature, format, formatModule, parameters });
        toolsTab.Controls.Add(symbolHelp);
        toolsTab.Controls.Add(codeActions);
        toolsTab.Controls.Add(commandStatus);
        Controls.Add(tabs);
        AcceptButton = go;
        tabs.SelectedIndexChanged += (sender, args) =>
        {
            AcceptButton = ShowingOutline ? goSymbol : tabs.SelectedTab == remarks ? go : null;
            if (BrowsersRequested != null) BrowsersRequested();
            if (!ShowingOutline) return;
            if (FilterChanged || !ReferenceEquals(outline, renderedOutline)) RefreshSymbols();
            if (OutlineRequested != null) OutlineRequested();
        };
        rows.RetrieveVirtualItem += (sender, args) =>
        {
            args.Item = args.ItemIndex < remarksByLine.Length ? DiagnosticRow(remarksByLine[args.ItemIndex]) : new ListViewItem();
        };
        symbolFilter.TextChanged += (sender, args) =>
        {
            if (ShowingOutline && FilterChanged) RefreshSymbols();
        };
        foreach (var tree in new[] { fullSymbols, filteredSymbols })
        {
            tree.AfterSelect += (sender, args) =>
            {
                if (ReferenceEquals(symbols, tree)) UpdateSymbolNavigation();
            };
            tree.NodeMouseDoubleClick += (sender, args) => NavigateSymbol(args.Node);
        }
        goSymbol.Click += (sender, args) => { if (showMetrics.Checked) NavigateMetric(); else NavigateSymbol(symbols.SelectedNode); };
        rows.SelectedIndexChanged += (sender, args) =>
        {
            var item = SelectedDiagnostic;
            go.Enabled = item != null;
            quickFix.Enabled = item != null;
            addWord.Visible = WordRequested != null && item != null && item.code == "Typo" &&
                TypoDisplaySpan.ExtractWord(item.message) != null;
            explanation.Text = item == null ? "" : item.message +
                (string.IsNullOrWhiteSpace(item.explanation) ? "" : Environment.NewLine + Environment.NewLine + item.explanation);
        };
        go.Click += (sender, args) => Navigate();
        rows.DoubleClick += (sender, args) => Navigate();
        addWord.Click += (sender, args) => ConfirmWord();
        quickFix.Click += async (sender, args) => await RunCommand(status, LoadFixes);
        rememberRemarks.Click += async (sender, args) => await RunCommand(status, async editor =>
        {
            await editor.RememberRemarks();
            UpdateReport(editor.CurrentReport, editor.DisplayedRemarks, editor.HasRemarkBaseline, editor.OnlyNewRemarks);
            status.Text = "Исходное состояние запомнено.";
        });
        onlyNewRemarks.CheckedChanged += (sender, args) =>
        {
            if (!synchronizingRemarks && RemarkFilterChanged != null) RemarkFilterChanged(onlyNewRemarks.Checked);
        };
        compare.Click += async (sender, args) => await RunCommand(status, CompareBaseline);
        resetRemarks.Click += (sender, args) => { if (RemarkBaselineReset != null) RemarkBaselineReset(); };
        inspect.Click += async (sender, args) => await RunCommand(commandStatus, Inspect);
        format.Click += async (sender, args) => await FormatSelected();
        parameters.Click += async (sender, args) => await AddQueryParameters();
        formatModule.Click += async (sender, args) => await RunCommand(commandStatus, editor => Format(editor, true));
        signature.Click += async (sender, args) => await ShowSignature();
        goDefinition.Click += async (sender, args) => await RunCommand(commandStatus, editor =>
        {
            if (!editor.NavigateToDefinition(inspected, definition))
                throw new InvalidOperationException("Определение для этой ревизии недоступно.");
            commandStatus.Text = "Открыто определение в текущем модуле.";
            return Task.FromResult(false);
        });
        ApplyFonts(fonts ?? new PreviewFonts());
        Disposed += (sender, args) =>
        {
            foreach (var font in panelFonts) font.Dispose();
        };
        ResumeLayout();
    }

    internal void ApplyFonts(PreviewFonts settings)
    {
        fonts = settings;
        SuspendLayout();
        panelFonts[0] = settings.Apply(FontRole.PanelLabels, panelFonts[0], font => Font = font);
        panelFonts[1] = settings.Apply(FontRole.ModuleStructure, panelFonts[1], font => metricsList.Font = fullSymbols.Font = filteredSymbols.Font = font);
        panelFonts[2] = settings.Apply(FontRole.RemarksTable, panelFonts[2], font => taskRows.Font = rows.Font = font);
        panelFonts[4] = settings.Apply(FontRole.FormattingCode, panelFonts[4], font => duplicateLeft.Font = duplicateRight.Font = queryText.Font = font);
        panelFonts[3] = settings.Apply(FontRole.RemarkDescription, panelFonts[3], font => explanation.Font = font);
        ResumeLayout(true);
        if (queries.SelectedItem != null) RenderQuery();
        RenderDuplicate();
        if (openPreview != null) openPreview.ApplyCodeFont(settings);
    }

    async Task RunCommand(Label feedback, Func<LivePreview, Task> command)
    {
        if (commandRunning || activateEditor == null) return;
        commandRunning = true;
        try
        {
            var editor = activateEditor();
            if (editor == null) throw new InvalidOperationException("Вернитесь в подключённый Конфигуратор.");
            feedback.Text = "Выполняем команду…";
            await command(editor);
        }
        catch (OperationCanceledException) { if (!IsDisposed) feedback.Text = "Команда отменена."; }
        catch (Exception error)
        {
            ReportCommandMessage(feedback, error is InvalidOperationException ? error.Message :
                "Команда недоступна. Проверьте текущий модуль и повторите.");
            LivePreview.Log("module command: " + error.GetType().Name);
        }
        finally { commandRunning = false; }
    }

    async Task Inspect(LivePreview editor)
    {
        ClearSymbolHelp();
        var selection = editor.CaptureSelection();
        var info = await editor.QueryModule(selection.Revision, client => client.GetSymbolInfo(selection.Revision, selection.Range.start));
        if (IsDisposed) return;
        inspected = selection;
        definition = info.Definition;
        goDefinition.Enabled = definition != null;
        symbolHelp.Text = info.Text.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        commandStatus.Text = info.Text.Length == 0 ? "Справка для этой позиции недоступна." : "Справка по позиции каретки.";
    }

    void ConfirmWord()
    {
        var source = report;
        var item = SelectedDiagnostic;
        if (commandRunning || WordRequested == null || item == null || item.code != "Typo") return;
        var word = TypoDisplaySpan.ExtractWord(item.message);
        if (word == null) return;
        ShowingConfirmation = true;
        try
        {
            string prompt = "Добавить «" + word + "» в словарь исключений для всех модулей? Перепроверка начнётся сразу.";
            if (hasRemarkBaseline) prompt += " Сохранённый список для сравнения будет сброшен.";
            if (MessageBox.Show(this, prompt, "BSL Live Review", MessageBoxButtons.YesNo,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes || IsDisposed) return;
        }
        finally { ShowingConfirmation = false; }
        var error = ReferenceEquals(source, report) ? WordRequested(source, word) : "Список замечаний изменился. Выберите слово ещё раз.";
        if (!IsDisposed && error != null) status.Text = error;
    }

    async Task LoadFixes(LivePreview editor)
    {
        var item = SelectedDiagnostic;
        var source = report;
        string text = editor.SourceFor(source);
        if (item == null || item.range == null) return;
        ModuleEditOption[] fixes;
        if (item.code == "MissingQueryParameter")
        {
            var option = QueryParameters.Suggest(new ModuleSelection(source.revision, text, item.range));
            fixes = option == null ? new ModuleEditOption[0] : new[] { option };
        }
        else if (item.source == "BSL Live Review")
        {
            status.Text = "Проверьте вызов вручную. Вычисление значения может иметь побочные эффекты.";
            return;
        }
        else fixes = await editor.QueryModule(source.revision, client => client.GetQuickFixes(source.revision, item));
        await PreviewChanges(editor, source.revision, text, fixes, null, status, "Для замечания нет локальных исправлений.");
    }

    internal Task AddQueryParameters(ModuleSelection shortcut = null)
    {
        return RunCommand(commandStatus, async editor =>
        {
            var selection = shortcut ?? editor.CaptureSelection();
            var option = await Task.Run(() => QueryParameters.Suggest(selection));
            if (IsDisposed) return;
            if (option == null) { ReportCommandMessage(commandStatus, "Нет недостающих параметров запроса."); return; }
            editor.ValidateSelection(selection);
            await PreviewChanges(editor, selection.Revision, selection.Source, new[] { option }, null,
                commandStatus, "Не удалось подготовить параметры запроса.");
        });
    }

    internal Task ShowSignature(Action showPanel = null, ModuleSelection shortcut = null)
    {
        tabs.SelectedTab = toolsTab;
        return RunCommand(commandStatus, async editor =>
        {
            ClearSymbolHelp();
            var selection = shortcut ?? editor.CaptureSelection();
            if (showPanel != null) showPanel();
            var position = selection.Range.start;
            var info = await editor.QueryModule(selection.Revision, client => client.GetSignatureHelp(selection.Revision, position));
            if (IsDisposed) return;
            editor.ValidateSelection(selection);
            if (info == null)
            {
                commandStatus.Text = "Для этой позиции нет подсказки. Поставьте каретку внутри списка аргументов.";
                return;
            }
            inspected = selection;
            symbolHelp.Text = (info.Label + "\n\n" + info.Documentation).TrimEnd().Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
            commandStatus.Text = info.Parameter.Length == 0 ? "Параметры вызова." : "Текущий параметр — " + info.Parameter;
        });
    }

    async Task Format(LivePreview editor, bool entireModule = false, ModuleSelection shortcut = null)
    {
        LivePreview.LogFormatTiming("capture started");
        var selection = shortcut ?? (entireModule ? editor.CaptureModule() : editor.CaptureSelection());
        if (selection.Range.start.line == selection.Range.end.line &&
            selection.Range.start.character == selection.Range.end.character)
            throw new InvalidOperationException(entireModule ? "Модуль пуст." : "Выделите код в редакторе модуля.");
        bool spaces = ModuleText.UsesSpaceIndent(selection.Source, selection.Range);
        LivePreview.LogFormatTiming("query started");
        var edits = await editor.QueryModule(selection.Revision,
            client => entireModule ? client.FormatModule(selection.Revision, spaces) :
                client.FormatSelection(selection.Revision, selection.Range, spaces));
        LivePreview.LogFormatTiming("query completed");
        if (shortcut != null) editor.ValidateSelection(shortcut);
        await PreviewChanges(editor, selection.Revision, selection.Source,
            new[] { new ModuleEditOption(entireModule ? "Форматирование модуля" : "Форматирование выделения", edits) },
            selection.Range, commandStatus, entireModule ? "В модуле нет изменений форматирования." :
                "Форматирование не изменило выделенный код.");
    }

    internal Task FormatSelected(ModuleSelection shortcut = null)
    {
        return RunCommand(commandStatus, editor => Format(editor, false, shortcut));
    }

    async Task PreviewChanges(LivePreview editor, int revision, string text, ModuleEditOption[] options, Span allowed, Label feedback, string noChanges)
    {
        if (IsDisposed) return;
        var available = options.Select(option => new EditPreviewItem(option.Title, ModuleChange.Create(text, option.Edits, allowed)))
            .Where(item => item.Change != null).ToArray();
        if (available.Length == 0)
        {
            ReportCommandMessage(feedback, noChanges);
            return;
        }

        await ConfirmChanges(editor, revision, text, available, feedback, allowed != null);
    }

    internal Task CompareFromEditor() { return RunCommand(status, CompareBaseline); }

    readonly TabPage historyTab = new TabPage("История") { Padding = new Padding(6) };
    readonly ListBox versions = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true };
    readonly Button compareVersion = new Button { Text = "Сравнить с текущим текстом…", AutoSize = true, Enabled = false };
    readonly Label historyStatus = new Label { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0,4,0,6) };
    ModuleHistory.Entry latest;
    bool oversized;

    void SetupHistory()
    {
        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true };
        var remember = new Button { Text = "Запомнить версию", AutoSize = true };
        remember.Click += async (s,e) => await RunCommand(historyStatus, async editor =>
        {
            await editor.WaitForEditor();
            bool added = editor.RememberVersion();
            UpdateHistory(editor);
            if (!editor.History.TooLarge)
                historyStatus.Text = added ? "Версия запомнена." : "Текст уже запомнен.";
        });
        bar.Controls.Add(remember);
        bar.Controls.Add(compareVersion);
        versions.SelectedIndexChanged += (s,e) => compareVersion.Enabled = versions.SelectedIndex >= 0;
        compareVersion.Click += async (s,e) =>
        {
            var entry = versions.SelectedItem as ModuleHistory.Entry;
            if (entry != null) await RunCommand(historyStatus, editor => CompareVersion(editor, entry));
        };
        versions.DoubleClick += (s,e) => compareVersion.PerformClick();
        historyTab.Controls.AddRange(new Control[] { versions, bar, historyStatus });
        tabs.TabPages.Add(historyTab);
    }

    void UpdateHistory(LivePreview editor)
    {
        var history = editor.History;
        var head = history.Entries.FirstOrDefault();
        if (latest == head && oversized == history.TooLarge && historyStatus.Text.Length != 0) return;
        oversized = history.TooLarge;
        latest = head;
        var selection = versions.SelectedItem as ModuleHistory.Entry;
        versions.BeginUpdate();
        try
        {
            versions.Items.Clear();
            foreach (var entry in history.Entries) versions.Items.Add(entry);
            if (versions.Items.Count != 0)
                versions.SelectedIndex = selection == null ? 0 : Math.Max(0, versions.Items.IndexOf(selection));
            compareVersion.Enabled = versions.SelectedIndex >= 0;
        }
        finally { versions.EndUpdate(); }
        historyStatus.Text = oversized ? "Модуль превышает лимит истории (64 МиБ)." :
            head == null ? "Откройте модуль." :
            "Выберите версию для сравнения. При смене редактора история очищается.";
    }

    async Task CompareBaseline(LivePreview editor)
    {
        await CompareVersion(editor, null);
    }

    async Task CompareVersion(LivePreview editor, ModuleHistory.Entry entry)
    {
        var feedback = entry == null ? status : historyStatus;
        var baseline = editor.Baseline;
        var expected = editor.CurrentReport;
        if (entry != null && (!editor.History.Contains(entry) || expected == null))
            throw new InvalidOperationException("Дождитесь проверки и выберите версию ещё раз.");
        if (entry == null && (baseline == null || expected == null)) throw new InvalidOperationException("Перед правкой откройте «Помощник по модулю» → «Замечания» и нажмите «Запомнить исходное состояние».");
        await editor.WaitForEditor();
        var module = editor.CaptureModule();
        var cache = editor.Analysis;
        var result = await Task.Run(() =>
        {
            cache.Token.ThrowIfCancellationRequested();
            var original = entry == null ? baseline : new RemarkBaseline(entry.Text, new Diagnostic[0]);
            return Tuple.Create(original.Reversions(module.Source, cache.Token), new ComparisonPlan(original.Source, module.Source, cache));
        });
        var items = result.Item1;
        if (IsDisposed) return;
        if (editor.IsDisposed || expected != editor.CurrentReport ||
            (entry == null ? baseline != editor.Baseline : !editor.History.Contains(entry)))
            throw new InvalidOperationException("Модуль изменился. Повторите сравнение.");
        if (items.Length == 0) { ReportCommandMessage(feedback, "Текст совпадает с выбранной версией."); return; }
        await ConfirmChanges(editor, module.Revision, module.Source, items, feedback, false, entry == null ? baseline : null, result.Item2, entry);
    }

    async Task ConfirmChanges(LivePreview editor, int revision, string text, EditPreviewItem[] available,
        Label feedback, bool timing, RemarkBaseline baseline = null, ComparisonPlan comparison = null, ModuleHistory.Entry entry = null)
    {
        var shownReport = editor.CurrentReport;
        EditPreviewItem chosen;
        using (Form dialog = comparison == null ? (Form)new ModuleEditPreview(text, available, fonts: fonts) :
            new ModuleComparison(comparison, available, fonts))
        {
            if (entry != null) dialog.Text = "Сравнение с версией " + entry + " — BSL Live Review";
            dialog.Icon = Icon;
            dialog.Shown += (sender, args) =>
            {
                editor.ActivatePreviewDialog(dialog.Handle);
                if (timing) LivePreview.LogFormatTiming("preview shown");
            };
            ShowingConfirmation = true;
            openPreview = dialog as ModuleEditPreview;
            try
            {
                // A hidden owner would position the preview relative to an invisible form.
                if (!Visible && openPreview != null) dialog.StartPosition = FormStartPosition.CenterScreen;
                var result = Visible ? dialog.ShowDialog(this) : dialog.ShowDialog();
                chosen = result != DialogResult.OK ? null : openPreview != null ?
                    openPreview.Selected : ((ModuleComparison)dialog).Selected;
            }
            finally
            {
                ShowingConfirmation = false;
                openPreview = null;
                if (!IsDisposed) queryPalette.SelectedItem = BslPreviewPalette.Load(BslPreviewPalette.SettingsPath);
            }
        }
        if (chosen == null) { feedback.Text = "Текст не изменён."; return; }
        if (!ReferenceEquals(editor, activateEditor())) throw new InvalidOperationException("Подключённый Конфигуратор изменился.");
        await editor.WaitForEditor();
        if (entry != null && !editor.History.Contains(entry))
            throw new InvalidOperationException("Версия недоступна. Откройте историю ещё раз.");
        if (baseline != null && (baseline != editor.Baseline || shownReport != editor.CurrentReport))
        {
            // The modal preview suspended panel refresh. Catch up before displaying the refusal.
            UpdateReport(editor.CurrentReport, editor.DisplayedRemarks, editor.HasRemarkBaseline, editor.OnlyNewRemarks);
            throw new InvalidOperationException("Текст не изменён. Модуль или исходное состояние изменились. Повторите сравнение.");
        }
        string reason = comparison != null ? "Перед восстановлением" :
            timing ? "Перед форматированием" : "Перед исправлением";
        await editor.ApplyChange(revision, text, chosen.Change, reason);
        if (!IsDisposed) feedback.Text = "Изменение применено. Ctrl+Z отменяет правку в Конфигураторе.";
    }

    void ClearSymbolHelp()
    {
        inspected = null;
        definition = null;
        goDefinition.Enabled = false;
        symbolHelp.Clear();
    }

    internal event Action BrowsersRequested;
    readonly TabPage queriesTab = new TabPage("Запросы") { Padding = new Padding(6) };
    readonly ComboBox queries = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
    readonly RichTextBox queryText = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true,
        WordWrap = false, DetectUrls = false, ScrollBars = RichTextBoxScrollBars.Both };
    readonly ComboBox queryPalette = new ComboBox { AccessibleName = "Палитра", Width = 205,
        DropDownStyle = ComboBoxStyle.DropDownList };
    readonly TextBox queryNames = new TextBox { Dock = DockStyle.Bottom, Multiline = true, ReadOnly = true,
        ScrollBars = ScrollBars.Vertical, Height = 62 };
    readonly Label queryStatus = new Label { Dock = DockStyle.Top, AutoSize = true, UseMnemonic = false };
    readonly Button jumpQuery = new Button { Text = "К запросу", AutoSize = true };
    readonly Button copyQuery = new Button { Text = "Копировать текст", AutoSize = true };
    readonly Button pasteQuery = new Button { Text = "Заменить из буфера…", AutoSize = true };
    readonly TreeView tableTree = new TreeView { Dock = DockStyle.Fill, Visible = false,
        HideSelection = false, AccessibleName = "Временные таблицы", ShowNodeToolTips = true };
    readonly CheckBox showTables = new CheckBox { Text = "Временные таблицы", AutoSize = true,
        Appearance = Appearance.Button };
    ModuleSelection queryModule;
    Report queryReport;
    int queryGeneration;

    void SetupQueries()
    {
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true };
        queryPalette.Items.AddRange(BslPreviewPalette.Choices);
        queryPalette.SelectedItem = BslPreviewPalette.Load(BslPreviewPalette.SettingsPath);
        queryPalette.SelectionChangeCommitted += (s,e) =>
            ((BslPreviewPalette)queryPalette.SelectedItem).Save(BslPreviewPalette.SettingsPath);
        queryPalette.SelectedIndexChanged += (s,e) => RenderQuery();
        var paletteGroup = new Panel { Margin = new Padding(3) };
        var paletteLabel = new Label { Text = "Палитра", TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill };
        queryPalette.Dock = DockStyle.Right;
        paletteGroup.Controls.AddRange(new Control[] { paletteLabel, queryPalette });
        Action fitPalette = () => paletteGroup.Size = new Size(
            paletteLabel.PreferredWidth + paletteLabel.Margin.Right + queryPalette.Margin.Left + queryPalette.Width,
            queryPalette.Height);
        queryPalette.SizeChanged += (s,e) => fitPalette();
        paletteLabel.FontChanged += (s,e) => fitPalette();
        fitPalette();
        actions.Controls.AddRange(new Control[] { jumpQuery, showTables, copyQuery, pasteQuery, paletteGroup });
        foreach (Control action in actions.Controls) action.Anchor = AnchorStyles.Left;
        queriesTab.Controls.AddRange(new Control[] { tableTree, queryText, queryNames, actions, queries, queryStatus });
        showTables.CheckedChanged += (s,e) => {
            tableTree.Visible = showTables.Checked;
            queryText.Visible = !showTables.Checked;
            ShowQuery();
        };
        tableTree.NodeMouseDoubleClick += async (s,e) => {
            if (e.Button == MouseButtons.Left && e.Node.Tag is Span) await QueryAction(false, (Span)e.Node.Tag);
        };
        tableTree.KeyDown += async (s,e) => {
            if (e.KeyCode != Keys.Enter || tableTree.SelectedNode == null || !(tableTree.SelectedNode.Tag is Span)) return;
            e.SuppressKeyPress = true;
            await QueryAction(false, (Span)tableTree.SelectedNode.Tag);
        };
        tabs.TabPages.Add(queriesTab);
        queries.SelectedIndexChanged += (s, e) => ShowQuery();
        copyQuery.Click += (s, e) =>
        {
            try { Clipboard.SetText(((QueryParameters.Entry)queries.SelectedItem).Text); queryStatus.Text = "Текст запроса скопирован."; }
            catch (ExternalException) { queryStatus.Text = "Буфер обмена занят. Повторите копирование."; }
        };
        jumpQuery.Click += async (s, e) => await QueryAction(false);
        pasteQuery.Click += async (s, e) => await QueryAction(true);
        ShowQuery();
    }

    void RenderQuery()
    {
        var palette = (BslPreviewPalette)queryPalette.SelectedItem;
        var item = queries.SelectedItem as QueryParameters.Entry;
        queryText.BackColor = palette.Background;
        if (item == null) { queryText.Clear(); return; }
        queryText.Rtf = BslPreviewColoring.ToRtf(item.Text, queryText.Font, palette, query: true);
        queryText.Select(0, 0);
    }

    static TreeNode TableLine(string name, Span span)
    {
        return new TreeNode(name + " · строка " + (span.start.line + 1)) { Tag = span,
            ToolTipText = "Двойной щелчок или Enter для перехода в модуль" };
    }

    void FillTables(QueryParameters.Entry item)
    {
        if (item != null) queryStatus.Text = "Строка " + (item.Range.start.line + 1) +
            " · Только этот пакет. Динамический текст не разбирается.";
        tableTree.BeginUpdate();
        try
        {
            tableTree.Nodes.Clear();
            if (item == null) return;
            if (item.Tables.Count == 0) tableTree.Nodes.Add("В этом тексте нет объявлений временных таблиц.");
            foreach (var table in item.Tables)
            {
                var node = TableLine(table.Name, table.Created);
                node.Nodes.Add(TableLine("Создание", table.Created));
                node.Nodes.Add("Поля: " + (table.Fields.Length == 0 ? "не определены" : table.Fields));
                if (table.Sources.Length != 0) node.Nodes.Add("Источники: " + table.Sources);
                if (table.Indexes.Length != 0) node.Nodes.Add("Индексы: " + table.Indexes);
                foreach (var use in table.Uses) node.Nodes.Add(TableLine("Использование", use));
                if (table.Dropped != null) node.Nodes.Add(TableLine("Удаление", table.Dropped));
                tableTree.Nodes.Add(node);
                node.Expand();
            }
            tableTree.TopNode = tableTree.Nodes[0];
        }
        finally { tableTree.EndUpdate(); }
    }

    void ShowQuery()
    {
        var item = queries.SelectedItem as QueryParameters.Entry;
        showTables.Text = "Временные таблицы" + (item == null ? "" : " (" + item.Tables.Count + ")");
        jumpQuery.Enabled = copyQuery.Enabled = pasteQuery.Enabled = item != null;
        RenderQuery();
        queryNames.Text = item == null ? "" :
            "В тексте: " + (item.Required == null ? "проверьте кавычки и параметры" :
                item.Required.Length == 0 ? "нет" : string.Join(", ", item.Required)) + Environment.NewLine +
            "Установлены явно: " + (item.Supplied.Count == 0 ? "не найдены" : string.Join(", ", item.Supplied));
        if (item != null) queryStatus.Text = "Запрос " + (queries.SelectedIndex + 1) + " из " + queries.Items.Count + " · строка " + (item.Range.start.line + 1);
        if (showTables.Checked) FillTables(item);
    }

    CommentTag[] commentTags = CommentTag.Load(CommentTag.SettingsPath);
    readonly TabPage tasksTab = new TabPage("Пометки") { Padding = new Padding(6) };
    readonly ListView taskRows = new ReviewListView { Dock = DockStyle.Fill, View = View.Details,
        FullRowSelect = true, MultiSelect = false, HideSelection = false, HeaderStyle = ColumnHeaderStyle.Nonclickable,
        ShowItemToolTips = true, AccessibleName = "Пометки в комментариях" };
    readonly Label taskStatus = new Label { Dock = DockStyle.Top, AutoSize = true, MinimumSize = new Size(0, 24) };
    readonly ComboBox taskFilter = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList,
        AccessibleName = "Тип пометки", Width = 140 };
    readonly Button goTask = new Button { Text = "Перейти к строке", AutoSize = true, Enabled = false };
    CommentTask[] tasks = new CommentTask[0];
    ModuleSelection taskModule;
    Report taskReport;
    int taskGeneration;

    void SetupTasks()
    {
        taskRows.Columns.Add("Строка", 76);
        taskRows.Columns.Add("Тип", 85);
        taskRows.Columns.Add("Комментарий", 320);
        taskRows.Resize += (sender, args) => taskRows.Columns[2].Width =
            Math.Max(140, taskRows.ClientSize.Width - taskRows.Columns[0].Width - taskRows.Columns[1].Width - 5);
        RefreshTaskFilter();
        taskFilter.SelectedIndexChanged += (sender, args) => FillTasks();
        taskRows.SelectedIndexChanged += (sender, args) => goTask.Enabled = taskRows.SelectedItems.Count == 1;
        taskRows.ItemActivate += async (sender, args) => await JumpToTask();
        goTask.Click += async (sender, args) => await JumpToTask();
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        var configure = new Button { Text = "Настройка пометок…", AutoSize = true };
        configure.Click += (sender, args) =>
        {
            using (var dialog = new CommentTagsDialog(commentTags, Font) { Icon = Icon })
            {
                ShowingConfirmation = true;
                try
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    commentTags = dialog.Result;
                }
                finally { ShowingConfirmation = false; }
            }
            taskGeneration++;
            taskReport = null;
            taskModule = null;
            tasks = new CommentTask[0];
            taskStatus.Text = "";
            RefreshTaskFilter();
            if (BrowsersRequested != null) BrowsersRequested();
        };
        actions.Controls.AddRange(new Control[] { taskFilter, goTask, configure });
        tasksTab.Controls.AddRange(new Control[] { taskRows, actions, taskStatus });
        tabs.TabPages.Add(tasksTab);
    }

    void RefreshTaskFilter()
    {
        string previous = taskFilter.SelectedIndex > 0 ? taskFilter.Text : "";
        taskFilter.Items.Clear();
        taskFilter.Items.Add("Все пометки");
        int width = 85;
        foreach (var tag in commentTags.Where(t => t.Enabled))
        {
            taskFilter.Items.Add(tag.Name);
            width = Math.Max(width, TextRenderer.MeasureText(tag.Name, taskRows.Font).Width + 20);
        }
        taskFilter.DropDownWidth = Math.Max(taskFilter.Width, Math.Min(420, width + 18));
        taskRows.Columns[1].Width = Math.Min(190, width);
        taskRows.Columns[2].Width = Math.Max(140, taskRows.ClientSize.Width - taskRows.Columns[0].Width - taskRows.Columns[1].Width - 5);
        taskFilter.SelectedIndex = Math.Max(0, taskFilter.Items.IndexOf(previous));
    }

    void FillTasks()
    {
        goTask.Enabled = false;
        taskRows.BeginUpdate();
        try
        {
            taskRows.Items.Clear();
            foreach (var task in tasks)
            {
                if (taskFilter.SelectedIndex > 0 && task.Kind != taskFilter.Text) continue;
                var row = new ListViewItem(new[] { (task.Range.start.line + 1).ToString(),
                    task.Kind, task.Description }) { Tag = task, ToolTipText = task.Description, UseItemStyleForSubItems = false };
                var color = Color.FromArgb(task.Rgb | unchecked((int)0xFF000000));
                row.SubItems[1].BackColor = color;
                row.SubItems[1].ForeColor = CommentTag.Ink(color);
                taskRows.Items.Add(row);
            }
        }
        finally { taskRows.EndUpdate(); }
        if (taskModule == null) return;
        taskStatus.Text = taskFilter.Items.Count == 1 ? "Включите пометки в настройках." :
            tasks.Length == 0 ? "В комментариях модуля нет выбранных пометок." :
            "Показано пометок: " + taskRows.Items.Count + " из " + tasks.Length;
        if (taskRows.Items.Count > 0) taskRows.Items[0].Selected = taskRows.Items[0].Focused = true;
    }

    async Task JumpToTask()
    {
        if (taskRows.SelectedItems.Count != 1) return;
        var marker = (CommentTask)taskRows.SelectedItems[0].Tag;
        var module = taskModule;
        await RunCommand(taskStatus, async editor =>
        {
            if (module == null || taskReport != editor.CurrentReport ||
                !await editor.NavigateToSnapshot(module, marker.Range, "task"))
                throw new InvalidOperationException("Модуль изменился. Дождитесь обновления пометок.");
            taskStatus.Text = marker.Kind + " · строка " + (marker.Range.start.line + 1);
        });
    }

    internal void UpdateBrowsers(LivePreview editor)
    {
        if (tabs.SelectedTab == historyTab || latest != null) UpdateHistory(editor);
        UpdateQueries(editor);
        UpdateTasks(editor);
        UpdateDuplicates(editor);
        metricsEditor = editor;
    }

    async void UpdateTasks(LivePreview editor)
    {
        var next = tabs.SelectedTab == tasksTab ? editor.CurrentReport : null;
        if (next == taskReport && (next != null || taskStatus.Text.Length != 0)) return;
        taskReport = next;
        int generation = ++taskGeneration;
        taskModule = null;
        tasks = new CommentTask[0];
        FillTasks();
        taskStatus.Text = "Ожидаем проверку модуля.";
        if (next == null) return;
        var module = editor.ReportSnapshot();
        taskStatus.Text = "Ищем пометки…";
        try
        {
            var settings = commentTags;
            var cache = editor.Analysis;
            var found = await Task.Run(() => CommentTask.Find(module.Source, settings, cache));
            if (IsDisposed || generation != taskGeneration || next != editor.CurrentReport) return;
            taskModule = module;
            tasks = found;
            FillTasks();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!IsDisposed && generation == taskGeneration) taskStatus.Text = "Не удалось прочитать пометки.";
            LivePreview.Log("comment tasks: " + error.GetType().Name);
        }
    }

    async void UpdateQueries(LivePreview editor)
    {
        var next = tabs.SelectedTab == queriesTab ? editor.CurrentReport : null;
        if (next == queryReport && (next != null || queryStatus.Text.Length != 0)) return;
        queryReport = next;
        int generation = ++queryGeneration;
        int previous = queries.SelectedIndex;
        queries.Items.Clear();
        ShowQuery();
        queryModule = null;
        queryStatus.Text = "Ожидаем проверку модуля.";
        if (next == null) return;
        var module = editor.ReportSnapshot();
        queryStatus.Text = "Ищем запросы…";
        try
        {
            var cache = editor.Analysis;
            var found = await Task.Run(() => cache.Queries);
            if (IsDisposed || generation != queryGeneration || next != editor.CurrentReport) return;
            if (found.Length == 0) { queryStatus.Text = "Готовых запросов нет. Динамический текст не разбирается."; return; }
            queryModule = module;
            queries.Items.AddRange(found);
            queries.SelectedIndex = Math.Max(0, Math.Min(previous, found.Length - 1));
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!IsDisposed && generation == queryGeneration) queryStatus.Text = "Не удалось прочитать запросы.";
            LivePreview.Log("queries: " + error.GetType().Name);
        }
    }

    Task QueryAction(bool replace, Span location = null)
    {
        var module = queryModule;
        var item = queries.SelectedItem as QueryParameters.Entry;
        return RunCommand(queryStatus, async editor =>
        {
            if (module == null || item == null || queryReport != editor.CurrentReport)
                throw new InvalidOperationException("Дождитесь обновления списка запросов.");
            if (!replace)
            {
                if (!await editor.NavigateToSnapshot(module, location ?? item.Range, "query"))
                    throw new InvalidOperationException("Не удалось перейти к запросу. Проверьте открытый модуль.");
                if (location == null) ShowQuery();
                else queryStatus.Text = "Переход выполнен · строка " + (location.start.line + 1);
                return;
            }
            var option = item.Replace(Clipboard.GetText());
            await PreviewChanges(editor, module.Revision, module.Source, new[] { option }, null, queryStatus,
                "Текст запроса не изменился.");
        });
    }

    internal bool ShowingOutline { get { return tabs.SelectedTab == outlineTab; } }
    internal TreeView OutlineTree { get { return symbols; } }

    internal void UpdateOutline(ModuleOutline next)
    {
        if (ReferenceEquals(outline, next)) return;
        outline = next;
        metricRows = null;
        metricsGeneration++;
        if (ShowingOutline || (next == null && renderedOutline != null)) RefreshSymbols();
    }

    bool FilterChanged
    {
        get { return !string.Equals(renderedFilter, symbolFilter.Text.Trim(), StringComparison.OrdinalIgnoreCase); }
    }

    void UpdateSymbolNavigation()
    {
        if (showMetrics.Checked) { goSymbol.Enabled = metricsList.SelectedItems.Count == 1; return; }
        goSymbol.Enabled = outline != null && ReferenceEquals(renderedOutline, outline) &&
            !FilterChanged && symbols.SelectedNode != null;
    }

    void RefreshSymbols()
    {
        string filter = symbolFilter.Text.Trim();
        if (showMetrics.Checked)
        {
            renderedOutline = outline;
            renderedFilter = filter;
            RefreshMetrics();
            return;
        }
        var target = filter.Length == 0 ? fullSymbols : filteredSymbols;
        bool hasSymbols = outline != null && outline.Symbols != null;
        if (hasSymbols) LivePreview.LogOutlineTiming("tree started");
        if (target != fullSymbols || !ReferenceEquals(fullTreeOutline, outline))
        {
            target.BeginUpdate();
            try
            {
                target.Nodes.Clear();
                if (hasSymbols) AddSymbols(target.Nodes, outline.Symbols, filter);
                if (target == fullSymbols) fullTreeOutline = outline;
            }
            finally { target.EndUpdate(); }
        }

        renderedOutline = outline;
        renderedFilter = filter;
        if (symbols != target)
        {
            symbols.Hide();
            symbols = target;
        }
        symbols.Show();
        UpdateSymbolNavigation();
        outlineStatus.Text = outline == null ? "Ожидаем структуру модуля." :
            outline.Symbols == null ? "Структура недоступна для текущего текста." :
            symbols.Nodes.Count == 0 ? "Ничего не найдено." : "Выберите объявление в дереве.";
        if (hasSymbols)
        {
            // Paint the visible tree before the next editor refresh can start a UI Automation frame.
            if (ShowingOutline) symbols.Update();
            LivePreview.LogOutlineTiming("tree ready");
        }
    }

    static void AddSymbols(TreeNodeCollection nodes, IEnumerable<ModuleSymbol> entries, string filter)
    {
        var visible = new List<TreeNode>();
        foreach (var item in entries)
        {
            if (item == null || string.IsNullOrEmpty(item.name)) continue;
            bool matches = item.name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;
            var node = new TreeNode(item.name + item.detail) { Tag = item };
            if (item.children != null) AddSymbols(node.Nodes, item.children, matches ? "" : filter);
            if (!matches && node.Nodes.Count == 0) continue;
            visible.Add(node);
        }
        nodes.AddRange(visible.ToArray());
        if (filter.Length > 0)
            foreach (var node in visible) node.Expand();
    }

    void NavigateSymbol(TreeNode node)
    {
        if (outline == null || !ReferenceEquals(renderedOutline, outline) || FilterChanged ||
            node == null || node.TreeView != symbols || navigateSymbol == null) return;
        if (!navigateSymbol(outline, (ModuleSymbol)node.Tag))
            outlineStatus.Text = "Переход недоступен. Проверьте, открыт ли исходный модуль.";
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    internal static Rectangle OwnerArea(IntPtr owner)
    {
        Rectangle client;
        var origin = Point.Empty;
        // In client coordinates RECT starts at (0, 0), so right and bottom are its size.
        if (!GetClientRect(owner, out client) || !ClientToScreen(owner, ref origin)) return Rectangle.Empty;
        return Rectangle.Intersect(new Rectangle(origin, client.Size), Screen.FromHandle(owner).WorkingArea);
    }

    Diagnostic SelectedDiagnostic
    {
        get
        {
            int selected = rows.SelectedIndices.Count == 0 ? -1 : rows.SelectedIndices[0];
            return selected >= 0 && selected < remarksByLine.Length ? remarksByLine[selected] : null;
        }
    }

    internal void UpdateReport(Report next, Diagnostic[] displayed = null, bool hasBaseline = false, bool onlyNew = false)
    {
        if (displayed == null && next != null) displayed = next.diagnostics;
        if (ReferenceEquals(report, next) && ReferenceEquals(displayedRemarks, displayed) &&
            hasRemarkBaseline == hasBaseline && onlyNewRemarks.Checked == onlyNew) return;
        report = next;
        displayedRemarks = displayed;
        hasRemarkBaseline = hasBaseline;
        rememberRemarks.Enabled = next != null;
        compare.Enabled = resetRemarks.Enabled = onlyNewRemarks.Enabled = hasBaseline;
        synchronizingRemarks = true;
        try { onlyNewRemarks.Checked = onlyNew; }
        finally { synchronizingRemarks = false; }
        if (inspected != null && (next == null || next.revision != inspected.Revision))
        {
            ClearSymbolHelp();
            if (!commandRunning) commandStatus.Text = CodePrompt;
        }
        rows.BeginUpdate();
        try
        {
            rows.SelectedIndices.Clear();
            remarksByLine = displayed == null ? new Diagnostic[0] : displayed
                .Where(item => item.range != null && item.range.start != null)
                .OrderBy(item => item.range.start.line).ThenBy(item => item.range.start.character).ToArray();
            rows.VirtualListSize = remarksByLine.Length;
            rows.Invalidate();
            explanation.Clear();
            go.Enabled = false;
            quickFix.Enabled = false;
            addWord.Visible = false;
            status.Text = next == null ? "Нет актуального отчёта." : onlyNew
                ? "Новых замечаний: " + remarksByLine.Length + " из " + next.diagnostics.Length
                : "Замечаний: " + remarksByLine.Length;
        }
        finally { rows.EndUpdate(); }
    }

    static void PaintRemarkFrame(object sender, PaintEventArgs args)
    {
        var panel = (Control)sender;
        ControlPaint.DrawBorder(args.Graphics, panel.ClientRectangle, Color.FromArgb(191, 197, 207), ButtonBorderStyle.Solid);
    }

    static ListViewItem DiagnosticRow(Diagnostic item)
    {
        return new ListViewItem(new[] {
            (item.range.start.line + 1).ToString(),
            item.message ?? "",
            (item.range.start.character + 1).ToString(),
            Severity(item), item.code ?? ""
        });
    }

    static string Severity(Diagnostic item)
    {
        switch (Convert.ToString(item.severity))
        {
            case "1": case "Error": return "Ошибка";
            case "2": case "Warning": return "Предупреждение";
            case "3": case "Information": return "Информация";
            case "4": case "Hint": return "Подсказка";
            default: return "";
        }
    }

    void Navigate()
    {
        var item = SelectedDiagnostic;
        if (report == null || item == null) return;
        if (!navigate(report, item))
            status.Text = "Переход недоступен. Проверьте, открыт ли исходный модуль.";
    }
}

sealed class EditPreviewItem
{
    internal readonly string Title;
    internal readonly ModuleChange Change;
    internal EditPreviewItem(string title, ModuleChange change) { Title = title; Change = change; }
    public override string ToString() { return Title; }
}

sealed class ModuleEditPreview : ReviewForm
{
    readonly ComboBox choices = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Вариант изменения" };
    internal EditPreviewItem Selected { get { return choices.SelectedItem as EditPreviewItem; } }
    readonly RichTextBox before, after;
    readonly Action renderComparison;
    readonly Button previous = new Button { Text = "Предыдущее", AutoSize = true };
    readonly Button next = new Button { Text = "Следующее", AutoSize = true };
    readonly Label counter = new Label { AutoSize = true, Margin = new Padding(8, 7, 8, 0) };
    PreviewDifferences differences;
    int differenceIndex;
    Font codeFont;

    internal ModuleEditPreview(string source, EditPreviewItem[] items, string palettePath = null, PreviewFonts fonts = null)
    {
        SuspendLayout();
        Text = "Предпросмотр изменения — BSL Live Review";
        Size = new Size(1000, 530);
        MinimumSize = new Size(500, 300);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        Padding = new Padding(10);

        codeFont = (fonts ?? new PreviewFonts()).Create(FontRole.FormattingCode);
        Disposed += (sender, args) => codeFont.Dispose();
        before = CreateCodePane("До изменения", codeFont);
        after = CreateCodePane("После изменения", codeFont);
        var comparison = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
        comparison.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        comparison.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        comparison.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        comparison.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        comparison.Controls.Add(new Label { Text = "До изменения", AutoSize = true }, 0, 0);
        comparison.Controls.Add(new Label { Text = "После изменения", AutoSize = true }, 1, 0);
        comparison.Controls.Add(before, 0, 1);
        comparison.Controls.Add(after, 1, 1);

        var apply = new Button { Text = "Применить", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, AutoSize = true };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 38, FlowDirection = FlowDirection.RightToLeft };
        actions.Controls.Add(cancel);
        actions.Controls.Add(apply);
        Controls.Add(comparison);
        Controls.Add(actions);
        Controls.Add(choices);
        if (items.Length == 1)
        {
            choices.Visible = false;
            Controls.Add(new Label { Text = items[0].Title, Dock = DockStyle.Top, Height = 24, AutoEllipsis = true });
        }
        palettePath = palettePath ?? BslPreviewPalette.SettingsPath;
        var palettePicker = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList,
            AccessibleName = "Палитра", Width = 205 };
        palettePicker.Items.AddRange(BslPreviewPalette.Choices);
        palettePicker.SelectedItem = BslPreviewPalette.Load(palettePath);
        var paletteBar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        paletteBar.Controls.Add(new Label { Text = "Палитра", AutoSize = true, Margin = new Padding(0, 7, 6, 0) });
        paletteBar.Controls.Add(palettePicker);
        Controls.Add(paletteBar);
        var navigation = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        navigation.Controls.Add(previous);
        navigation.Controls.Add(counter);
        navigation.Controls.Add(next);
        Controls.Add(navigation);
        previous.Click += (sender, args) => ShowDifference(differenceIndex - 1);
        next.Click += (sender, args) => ShowDifference(differenceIndex + 1);
        Shown += (sender, args) => ShowDifference(differenceIndex);
        CancelButton = cancel;
        renderComparison = () =>
        {
            var choice = Selected;
            apply.Enabled = choice != null;
            if (choice == null)
            {
                before.Clear();
                after.Clear();
                return;
            }

            var change = choice.Change;
            int lineStart = change.Start == 0 ? 0 : source.LastIndexOf('\n', change.Start - 1) + 1;
            int lineEnd = source.IndexOf('\n', change.End);
            if (lineEnd < 0) lineEnd = source.Length;
            if (lineEnd > change.End && source[lineEnd - 1] == '\r') lineEnd--;
            string prefix = source.Substring(lineStart, change.Start - lineStart);
            string suffix = source.Substring(change.End, lineEnd - change.End);
            var palette = (BslPreviewPalette)palettePicker.SelectedItem;
            before.BackColor = after.BackColor = palette.Background;
            string oldText = (prefix + change.Before + suffix).Replace("\r\n", "\n").Replace('\r', '\n');
            string newText = (prefix + change.After + suffix).Replace("\r\n", "\n").Replace('\r', '\n');
            if (differences == null) differences = new PreviewDifferences(oldText, newText);
            before.Rtf = BslPreviewColoring.ToRtf(oldText, codeFont, palette, differences.Before, false, differences.OldChars);
            after.Rtf = BslPreviewColoring.ToRtf(newText, codeFont, palette, differences.After, true, differences.NewChars);
            ShowDifference(differenceIndex);
        };
        choices.SelectedIndexChanged += (sender, args) =>
        {
            differences = null;
            differenceIndex = 0;
            renderComparison();
        };
        palettePicker.SelectedIndexChanged += (sender, args) =>
        {
            var palette = (BslPreviewPalette)palettePicker.SelectedItem;
            if (palette == null) return;
            palette.Save(palettePath);
            renderComparison();
        };
        choices.Items.AddRange(items);
        choices.SelectedIndex = 0;
        ActiveControl = cancel;
        ResumeLayout();
    }

    void ShowDifference(int index)
    {
        int count = differences == null ? 0 : differences.Starts.Count;
        differenceIndex = Math.Max(0, Math.Min(index, count - 1));
        previous.Enabled = differenceIndex > 0;
        next.Enabled = differenceIndex + 1 < count;
        counter.Text = count == 0 ? "Нет различий" : string.Format("Изменение {0} из {1}", differenceIndex + 1, count);
        if (count == 0) return;
        var offsets = differences.Starts[differenceIndex];
        before.Select(offsets.Item1, 0);
        before.ScrollToCaret();
        after.Select(offsets.Item2, 0);
        after.ScrollToCaret();
    }

    internal void ApplyCodeFont(PreviewFonts fonts)
    {
        var previous = codeFont;
        codeFont = fonts.Apply(FontRole.FormattingCode, previous, font => before.Font = after.Font = font);
        if (!ReferenceEquals(previous, codeFont)) renderComparison();
    }

    static RichTextBox CreateCodePane(string name, Font font)
    {
        return new RichTextBox { Dock = DockStyle.Fill, Multiline = true, WordWrap = true, ReadOnly = true,
            ScrollBars = RichTextBoxScrollBars.Vertical, AccessibleName = name, MaxLength = int.MaxValue,
            Font = font, BackColor = Color.White, DetectUrls = false };
    }
}

static class DiagnosticsPlacement
{
    internal static Rectangle Restore(Rectangle area, Rectangle? preferred, Size minimum)
    {
        var saved = preferred ?? new Rectangle(Math.Max(0, area.Width - 658), Math.Max(0, area.Height - 398), 646, 386);
        int width = Math.Min(Math.Max(saved.Width, minimum.Width), area.Width);
        int height = Math.Min(Math.Max(saved.Height, minimum.Height), area.Height);
        return new Rectangle(area.X + Math.Max(0, Math.Min(saved.X, area.Width - width)),
            area.Y + Math.Max(0, Math.Min(saved.Y, area.Height - height)), width, height);
    }

    internal static Rectangle? Load(string path)
    {
        try
        {
            var fields = File.ReadAllText(path).Split(',');
            var values = new int[4];
            if (fields.Length != values.Length) return null;
            for (int i = 0; i < values.Length; i++)
                if (!int.TryParse(fields[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out values[i])) return null;
            if (values[2] <= 0 || values[3] <= 0) return null;
            return new Rectangle(values[0], values[1], values[2], values[3]);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static void Save(string path, Rectangle bounds)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, string.Format(CultureInfo.InvariantCulture,
                "{0},{1},{2},{3}", bounds.X, bounds.Y, bounds.Width, bounds.Height));
        }
        catch (IOException) { LivePreview.Log("Unable to save diagnostics panel placement"); }
        catch (UnauthorizedAccessException) { LivePreview.Log("Unable to save diagnostics panel placement"); }
    }
}
