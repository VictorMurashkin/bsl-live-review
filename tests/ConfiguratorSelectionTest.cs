using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;

static class ConfiguratorSelectionTest
{
    [DllImport("user32.dll")]
    static extern IntPtr GetWindow(IntPtr window, uint relationship);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    static extern int GetWindowStyle(IntPtr window, int index);

    static void CheckComparisonLayout()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".txt");
        const string before = "А = 1;", after = "А = 2;";
        var edits = new RemarkBaseline(before, new Diagnostic[0]).Reversions(after);
        Func<ModuleComparison> create = () =>
            new ModuleComparison(new ComparisonPlan(before, after), edits, new PreviewFonts(), path);
        try
        {
            using (var owner = new Form())
            {
                owner.Show();
                var screen = Screen.AllScreens.FirstOrDefault(x => x.WorkingArea.Left < 0) ?? Screen.PrimaryScreen;
                var area = screen.WorkingArea;
                var target = new Rectangle(area.Left + 24, area.Top + 37, 960, 510);
                if (!area.Contains(target)) return;
                using (var first = create())
                {
                    first.Shown += (s,e) => { first.Bounds = target; first.Close(); };
                    first.ShowDialog(owner);
                }
                Rectangle actual = Rectangle.Empty;
                using (var second = create())
                {
                    second.Shown += (s,e) => { actual = second.Bounds; second.WindowState = FormWindowState.Maximized; second.Close(); };
                    second.ShowDialog();
                }
                Expect(actual == target, "Comparison restores size and position without owner: " + actual);
                bool maximized = false;
                using (var third = create())
                {
                    third.Shown += (s,e) => {
                        maximized = third.WindowState == FormWindowState.Maximized;
                        third.WindowState = FormWindowState.Normal;
                        actual = third.Bounds;
                        third.Close();
                    };
                    third.ShowDialog(owner);
                }
                Expect(maximized && actual == target, "Maximized comparison keeps normal bounds: " + actual);
                File.WriteAllLines(path, new[] { "960", "510", "235", "320", "99000", "-98000", "0" });
                using (var last = create())
                {
                    last.Shown += (s,e) => { actual = last.Bounds; last.Close(); };
                    last.ShowDialog(owner);
                }
                Expect(Screen.FromControl(owner).WorkingArea.Contains(actual), "Disconnected monitor fallback");
            }
        }
        finally { File.Delete(path); }
    }

    static void CheckAppearance()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".txt");
        var old = ReviewTheme.Current;
        try
        {
            Expect(ReviewTheme.Load(path) == ReviewTheme.All[0], "Default theme");
            File.WriteAllText(path, "unknown");
            Expect(ReviewTheme.Load(path) == ReviewTheme.All[0], "Invalid theme");
            using (var menu = ReviewTheme.Menu(path))
            using (var form = new ReviewForm())
            using (var second = new ReviewForm())
            {
                var code = new RichTextBox { BackColor = Color.Navy, Text = "Запрос" };
                var action = new Button { Text = "Применить" };
                form.Controls.Add(code);
                second.Controls.Add(action);
                form.Show();
                second.Show();
                var size = form.Size;
                var font = code.Font;
                Expect(menu.DropDownItems.Count == 5, "Five themes");
                foreach (ToolStripMenuItem item in menu.DropDownItems)
                {
                    item.PerformClick();
                    var theme = ReviewTheme.Load(path);
                    Expect(theme.Name == item.Text && item.Checked &&
                        menu.DropDownItems.Cast<ToolStripMenuItem>().Count(i => i.Checked) == 1, "Menu selection saved");
                    Expect(form.BackColor == theme.Surface && second.BackColor == theme.Surface &&
                        action.FlatAppearance.BorderColor == theme.Border, "Both open windows updated");
                    Expect(code.BackColor == Color.Navy && code.Text == "Запрос" && code.Font.Equals(font)
                        && form.Size == size, "Code and dimensions unchanged");
                }
            }
        }
        finally { ReviewTheme.Select(old); File.Delete(path); }
    }

    [STAThread]
    static void Main()
    {
        CheckAppearance();
        CheckComparisonLayout();
        Expect(ModuleHistory.FirstChangedLine("А\r\nБ", "А\r\nВ") == 2 &&
            ModuleHistory.FirstChangedLine("А\nБ", "А\n") == 2 &&
            ModuleHistory.FirstChangedLine("А\n", "А\nБ") == 2 &&
            ModuleHistory.FirstChangedLine("А", "А") == 0, "First changed line for edit, delete and append");
        var timed = new ModuleHistory();
        timed.Observe("Старт", 0);
        timed.Observe("А", 100);
        timed.Observe("Б", 1000);
        timed.Tick("Б", 30999);
        Expect(timed.Entries.Count == 1, "Edits are grouped until idle");
        timed.Tick("Б", 31000);
        Expect(timed.Entries.Count == 2 && timed.Entries[0].Text == "Б", "Thirty seconds after last edit");
        for (int i = 0; i <= 30; i++)
        {
            timed.Observe(i.ToString(), 40000 + i * 10000);
            timed.Tick(i.ToString(), 40000 + i * 10000);
            Expect(timed.Entries.Count == (i == 30 ? 3 : 2), "Continuous edits use five-minute checkpoints");
        }
        timed.Observe("А", 350000);
        timed.Record("А", "Ctrl+S");
        timed.Tick("А", 390000);
        Expect(timed.Entries.Count == 4 && timed.Entries[0].Reason == "Ctrl+S", "Immediate save cancels idle timer");
        timed.Observe("В", 391000);
        timed.Observe("А", 392000);
        timed.Tick("А", 423000);
        Expect(timed.Entries.Count == 4, "Undo to last snapshot does not add a duplicate");
        var history = new ModuleHistory(3, 20);
        history.Observe("Я", 0);
        var firstVersion = history.Entries.Single();
        history.Record("А", "test");
        history.Record("Б", "test");
        history.Record("В", "test");
        Expect(history.Entries.Select(v => v.Text).SequenceEqual(new[] { "В", "Б", "Я" }), "Keep opening version");
        history.Record("1234567890", "test");
        Expect(!history.Contains(firstVersion) && history.Entries.Count == 1, "Budget overrides pinning");
        history.Observe("12345678901", 500);
        Expect(history.Entries.Count == 0 && history.TooLarge, "Oversized source cannot leave stale versions");
        history.Observe("Код", 600);
        var saved = history.Entries.Single();
        history.Clear();
        history.Observe("Код", 700);
        Expect(!history.Contains(saved) && !history.TooLarge, "Different editor");
        string opened = null;
        using (var about = PreviewTray.CreateAbout(SystemIcons.Application, url => opened = url))
        {
            var link = about.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<LinkLabel>().Single();
            Expect(about.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>()
                .Any(b => b.Text == "Скопировать информацию для обращения"), "Support report button");
            string supportInfo = PreviewTray.SupportInfo("8.5.4.2072", "25.0.5", 144);
            Expect(supportInfo.Contains("8.5.4.2072") && supportInfo.Contains("150%") && supportInfo.Contains("25.0.5")
                && !supportInfo.Contains(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), "Safe support supportInfo");
            Expect(opened == null && link.TabStop, "About waits for a user action");
            ((IButtonControl)link).PerformClick();
            Expect(opened == "https://github.com/VictorMurashkin/bsl-live-review" && link.Text == opened,
                "The About link opens the displayed repository");
        }
        using (var bitmap = new Bitmap(40, 24))
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var bar = LivePreview.LineMarkBox(2, 2, 19, 96);
            Expect(bar.Width == 16 && bar.Left == 2 && LivePreview.LineMarkBox(2, 2, 28, 144).Width == 24,
                "Change bars fill the 16-pixel gutter and scale with DPI");
            LivePreview.PaintLineMark(graphics, bar, LineChange.Added);
            Expect(bitmap.GetPixel(2, 8).ToArgb() == Color.LightGreen.ToArgb() &&
                bitmap.GetPixel(17, 8).ToArgb() == Color.LightGreen.ToArgb() && bitmap.GetPixel(18, 8).A == 0,
                "Light green covers the gutter only");
            LivePreview.PaintLineMark(graphics, bar, LineChange.Modified | LineChange.DeletedAfter);
            Expect(bitmap.GetPixel(17, 8).ToArgb() == Color.DodgerBlue.ToArgb() &&
                bitmap.GetPixel(17, 20).ToArgb() == Color.Crimson.ToArgb() && bitmap.GetPixel(18, 20).A == 0,
                "Deletion stays thin and within the gutter");
        }
        VerifyQueryParameters();
        VerifyQueryBrowser();
        VerifyTempTables();
        VerifyDuplicates();
        VerifyMetrics();
        VerifyOptimization();
        VerifyParameterDiagnostics();
        var first = new ConfiguratorWindow(11, new IntPtr(101), @"C:\1cv8\8.3.27\bin", "8.3.27");
        var second = new ConfiguratorWindow(22, new IntPtr(102), @"C:\1cv8\8.5.1\bin", "8.5.1");
        long now = 0;
        var retry = new DesignerConnection(() => now);
        int calls = 0;
        Func<object> unavailable = () => {
            calls++;
            throw new System.Runtime.InteropServices.COMException("Failed to open the process handle", unchecked((int)0x80131505));
        };
        Expect(retry.Open(first, unavailable) == null && retry.Pending == first, "UIA timeout is recoverable");
        now = 999;
        Expect(retry.Open(first, unavailable) == null && calls == 1, "No immediate retry");
        now = 1000;
        retry.Open(first, unavailable);
        now = 2999;
        retry.Open(first, unavailable);
        Expect(calls == 2, "Retry delay increases");
        var connected = new object();
        Expect(retry.Open(second, () => connected) == connected && retry.Pending == null, "Other window connects immediately");
        retry.Open(first, unavailable);
        now += 1000;
        Expect(retry.Open(first, () => connected) == connected && retry.Pending == null, "Reconnect after timeout");
        Expect(!PreviewLaunch.SupportedFramework(460797) && PreviewLaunch.SupportedFramework(460798)
            && PreviewLaunch.SupportedFramework(460805) && PreviewLaunch.SupportedFramework(461308)
            && PreviewLaunch.SupportedFramework(461808) && PreviewLaunch.SupportedFramework(461814)
            && PreviewLaunch.SupportedFramework(528040)
            && PreviewLaunch.SupportedFramework(533320), "Framework 4.7 minimum");
        Expect(!ConfiguratorWindow.ShouldAttach(null, null), "Wait for an active Configurator");
        Expect(ConfiguratorWindow.ShouldAttach(null, first), "Automatically attach to the active Configurator");
        Expect(!ConfiguratorWindow.ShouldAttach(first, null), "Keep the session when a foreign window receives focus");
        Expect(!ConfiguratorWindow.ShouldAttach(first, first), "Avoid restarting the current analyzer");
        Expect(ConfiguratorWindow.ShouldAttach(first, second), "Follow focus to another Configurator");
        Expect(ConfiguratorWindow.IsDesignerTitle("Конфигуратор") &&
            ConfiguratorWindow.IsDesignerTitle("Конфигуратор - Тестовая база"), "Designer with no active module");
        Expect(ConfiguratorWindow.IsDesignerTitle("Общий модуль Проверка: Модуль - Конфигуратор - Тестовая база") &&
            ConfiguratorWindow.IsDesignerTitle("Common module Test: Module - Designer - Test base"),
            "A maximized module can prefix the Designer title");
        Expect(!ConfiguratorWindow.IsDesignerTitle("1С:Предприятие - Мой конфигуратор") &&
            !ConfiguratorWindow.IsDesignerTitle("1С:Предприятие - Конфигуратор - Тестовая база") &&
            !ConfiguratorWindow.IsDesignerTitle("Designer notes - Test base"),
            "A client title or a word in a database name does not identify Designer");
        var editor = new Rect(160, 100, 600, 400);
        var formViewport = new Rect(161, 101, 598, 375);
        var caption = new Rect(156, 77, 608, 427);
        var document85 = new Rect(30, 147, 2212, 892);
        var backing85 = new Rect(2, 100, 2556, 1255);
        Expect(LivePreview.CanBeBackingPane(4, backing85, document85), "Floating MDI module");
        Expect(LivePreview.CanBeBackingPane(4, backing85, backing85), "Maximized MDI module");
        Expect(!LivePreview.CanBeBackingPane(4, new Rect(35, 100, 2556, 1255), document85), "Partial overlap");
        Expect(!LivePreview.CanBeBackingPane(2, backing85, document85), "Inner editor pane");
        Expect(LivePreview.HasModuleLayout(editor, editor, editor, editor), "Application module");
        Expect(LivePreview.HasModuleLayout(formViewport, editor, editor, editor), "Managed form module");
        Expect(!LivePreview.HasModuleLayout(editor, editor, editor, caption), "Plain text document");
        Expect(!LivePreview.HasModuleLayout(editor, editor, caption, caption), "Service messages");
        Expect(!LivePreview.HasModuleLayout(Rect.Empty, editor, editor, editor), "Hidden document");
        using (var owner = new Form())
        {
            var target = new ConfiguratorWindow(0, owner.Handle, first.BinPath, first.Version);
            using (var overlay = new LivePreview(target, "java.exe", null, Task.FromResult(true)))
            {
                Expect(GetWindow(overlay.Handle, 4) != owner.Handle, "The overlay must not attach to the Configurator input queue");
                Expect((GetWindowStyle(overlay.Handle, -20) & 0x00000008) == 0, "The overlay cannot cover a foreground application");
            }
        }
        TestNewRemarks();
        TestRollback();
        TestScopes();
        TestCommentTasks();
        var report = new Report { revision = 7, diagnostics = new[] {
            new Diagnostic { code = "Typo", message = "Later",
                range = new Span { start = new Position { line = 80, character = 2 } } },
            new Diagnostic { code = "Earlier", message = "First",
                range = new Span { start = new Position { line = 2, character = 4 } } }
        }};
        using (var panel = new DiagnosticsWindow((source, item) => true))
        {
            Expect(!panel.ShowInTaskbar && panel.FormBorderStyle == FormBorderStyle.SizableToolWindow,
                "The panel is resizable and has no separate taskbar button");
            panel.UpdateReport(report);
            var tabs = panel.Controls.OfType<TabControl>().Single();
            var split = tabs.TabPages[0].Controls.OfType<SplitContainer>().Single();
            var list = split.Panel1.Controls.OfType<ListView>().Single();
            var rows = list.Items;
            Expect(rows.Count == 2, "List includes the whole report, not just the viewport");
            Expect(rows[0].SubItems[0].Text == "3" && rows[1].SubItems[0].Text == "81",
                "List sorts by position and shows one-based line numbers");
            Expect(list.Handle != IntPtr.Zero, "A native diagnostics list is available");
            list.SelectedIndices.Add(0);
            var explanation = split.Panel2.Controls.OfType<TextBox>().Single();
            Expect(explanation.Text == "First", "Selecting a virtual row resolves its current diagnostic");
            panel.Show();
            list.SelectedIndices.Add(0);
            var savedTheme = ReviewTheme.Current;
            try
            {
                foreach (var choice in ReviewTheme.All)
                {
                    var thread = new System.Threading.Thread(() => ReviewTheme.Select(choice));
                    thread.Start();
                    thread.Join();
                    System.Windows.Forms.Application.DoEvents();
                    Expect(panel.BackColor == choice.Surface && list.SelectedIndices.Count == 1 &&
                        list.SelectedIndices[0] == 0 && explanation.Text == "First", "Tray thread retains selected remark");
                }
            }
            finally { ReviewTheme.Select(savedTheme); }
            panel.UpdateReport(report, new[] { report.diagnostics[0] }, true, true);
            Expect(rows.Count == 1 && rows[0].SubItems[0].Text == "81", "The panel filters the original report without replacing the revision");
            panel.UpdateReport(report);
            Expect(rows.Count == 2, "Disabling the filter restores all diagnostic rows");
            panel.UpdateReport(null);
            Expect(rows.Count == 0 && list.SelectedIndices.Count == 0 && explanation.Text.Length == 0,
                "Invalidating the current report clears the list, selection and explanation");
            var symbolsTab = tabs.TabPages[1];
            tabs.SelectedTab = symbolsTab;
            var filter = symbolsTab.Controls.OfType<TextBox>().Single();
            panel.UpdateOutline(new ModuleOutline(7, new[] {
                new ModuleSymbol { name = "Группа", children = new[] {
                    new ModuleSymbol { name = "Рассчитать" }, new ModuleSymbol { name = "Записать" } } } }));
            var originalNode = panel.OutlineTree.Nodes[0];
            filter.Text = "РАССЧ";
            var tree = panel.OutlineTree;
            Expect(tree.Nodes.Count == 1 && tree.Nodes[0].Nodes.Count == 1 &&
                tree.Nodes[0].Nodes[0].Text == "Рассчитать", "Filter preserves ancestors and matches by name");
            var goSymbol = symbolsTab.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>().Single();
            Expect(tree.Handle != IntPtr.Zero, "A native structure tree is available");
            tree.SelectedNode = tree.Nodes[0].Nodes[0];
            Expect(goSymbol.Enabled, "A filtered symbol can be navigated");
            filter.Text = "Записать";
            Expect(!goSymbol.Enabled && panel.OutlineTree.Nodes[0].Nodes[0].Text == "Записать",
                "Changing the filter immediately replaces the selection and disables stale navigation");
            filter.Clear();
            Expect(ReferenceEquals(panel.OutlineTree.Nodes[0], originalNode) &&
                panel.OutlineTree.Nodes[0].Nodes.Count == 2, "Clearing the filter restores the existing full tree");
            filter.Text = "РАССЧ";
            panel.UpdateOutline(new ModuleOutline(8, new[] { new ModuleSymbol { name = "РассчитатьСнова" } }));
            filter.Clear();
            Expect(panel.OutlineTree.Nodes.Count == 1 && panel.OutlineTree.Nodes[0].Text == "РассчитатьСнова",
                "Clearing a filter never restores a tree from an older revision");
            panel.UpdateOutline(null);
            Expect(panel.OutlineTree.Nodes.Count == 0, "An invalidated outline cannot be navigated");
        }
        var code = "#Область Проверка\n&НаСервере\nЕсли Сумма=1 Тогда // Пример\n" +
            "\tСообщить(\"текст {\\} // \"\"кавычки\"\"\n" +
            "\t|Если 🌿\"); ДатаЗначение='20261129';\nEndIf;\n#КонецОбласти";
        var formatted = code.Replace("Сумма=1", "Сумма = 1");
        var previewEdit = new ModuleTextEdit { range = new Span { start = new Position(),
            end = ModuleText.PositionAt(ModuleText.LineOffsets(code), code.Length) }, newText = formatted };
        var change = ModuleChange.Create(code, new[] { previewEdit });
        string palettePath = Path.Combine(Path.GetTempPath(), "bsl-preview-palette-" + Guid.NewGuid().ToString("N") + ".txt");
        var previewItems = new[] { new EditPreviewItem("Форматирование", change) };
        try
        {
            VerifyDifferences(palettePath);
            using (var preview = new ModuleEditPreview(code, previewItems, palettePath))
            {
                var panes = preview.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<RichTextBox>().ToArray();
                Expect(panes.Length == 2, "Before and after code panes support syntax colors");
                for (int i = 0; i < panes.Length; i++)
                {
                    var pane = panes[i];
                    Expect(pane.ReadOnly && pane.WordWrap && pane.Text == (i == 0 ? code : formatted),
                        "Coloring preserves Unicode, RTF characters, tabs, newlines and the exact preview text");
                    ExpectColor(pane, "#Область", Color.FromArgb(150, 50, 0));
                    ExpectColor(pane, "&НаСервере", Color.FromArgb(150, 50, 0));
                    ExpectColor(pane, "Если Сумма", Color.Red);
                    ExpectColor(pane, "Сумма", Color.Blue);
                    ExpectColor(pane, "=", Color.Red);
                    ExpectColor(pane, "1 Тогда", Color.Black);
                    ExpectColor(pane, "// Пример", Color.Green);
                    ExpectColor(pane, "\"текст", Color.Black);
                    ExpectColor(pane, "Если 🌿", Color.Black);
                    ExpectColor(pane, "'20261129'", Color.Black);
                    ExpectColor(pane, "EndIf", Color.Red);
                }
                var picker = PalettePicker(preview);
                Expect(picker.Items.Count == 16 && picker.SelectedIndex == 0, "The default palette is the classic Configurator");
                picker.SelectedIndex = 1;
                Expect(panes.All(pane => pane.BackColor.ToArgb() == Color.FromArgb(255, 251, 240).ToArgb()),
                    "Infostart light sets the background in both panes");
                ExpectColor(panes[0], "1 Тогда", Color.FromArgb(182, 137, 0));
                ExpectColor(panes[1], "\"текст", Color.FromArgb(76, 164, 156));
                picker.SelectedIndex = 2;
                Expect(panes.All(pane => pane.BackColor.ToArgb() == Color.FromArgb(0, 43, 54).ToArgb()),
                    "Infostart dark sets the background in both panes");
                Expect(preview.Selected.Change == change && panes[1].Text == formatted,
                    "Changing the palette preserves the selected edit and its displayed content");
            }
            using (var reopened = new ModuleEditPreview(code, previewItems, palettePath))
                Expect(PalettePicker(reopened).SelectedIndex == 2, "The selected palette restores from disk");
            var sample = "ВЫБРАТЬ &Дата КАК Дата, Т.Из, 1, \"строка\" // текст\nИЗ Т";
            foreach (var theme in BslPreviewPalette.Choices)
            {
                theme.Save(palettePath);
                Expect(BslPreviewPalette.Load(palettePath) == theme, "Unique saved palette " + theme);
                using (var query = new RichTextBox())
                {
                    query.Rtf = BslPreviewColoring.ToRtf(sample, query.Font, theme, query: true);
                    Expect(query.Text == sample, "Query content unchanged in " + theme);
                    if (theme.ToString() == "GitHub Dark")
                    {
                        ExpectColor(query, "ВЫБРАТЬ", Color.FromArgb(255, 123, 114));
                        ExpectColor(query, "&Дата", Color.FromArgb(121, 192, 255));
                        ExpectColor(query, "Из,", Color.FromArgb(121, 192, 255));
                        ExpectColor(query, "// текст", Color.FromArgb(139, 148, 158));
                    }
                }
            }
            File.WriteAllText(palettePath, "unknown");
            using (var reopened = new ModuleEditPreview(code, previewItems, palettePath))
                Expect(PalettePicker(reopened).SelectedIndex == 0, "An unknown palette falls back to the Configurator");
        }
        finally { File.Delete(palettePath); }
        var area = new Rectangle(120, 80, 1000, 720);
        var preferred = new Rectangle(320, 150, 550, 410);
        var minimum = new System.Drawing.Size(420, 250);
        Expect(DiagnosticsPlacement.Restore(area, preferred, minimum) == new Rectangle(440, 230, 550, 410),
            "The panel restores its saved position relative to the Configurator");
        var smaller = new Rectangle(-800, 80, 500, 330);
        Expect(DiagnosticsPlacement.Restore(smaller, preferred, minimum) == smaller,
            "The panel fits inside a smaller Configurator on another monitor");
        string placementFile = Path.Combine(Path.GetTempPath(), "bsl-panel-" + Guid.NewGuid().ToString("N"));
        try
        {
            Expect(DiagnosticsPlacement.Load(placementFile) == null, "Missing placement uses defaults");
            DiagnosticsPlacement.Save(placementFile, preferred);
            Expect(DiagnosticsPlacement.Load(placementFile) == preferred, "Window geometry survives a restart");
            File.WriteAllText(placementFile, "10,20,-3,0");
            Expect(DiagnosticsPlacement.Load(placementFile) == null, "Invalid placement uses defaults");
        }
        finally { File.Delete(placementFile); }
        const string packed = "\tЗапрос = Новый Запрос; Запрос.Текст = \"ВЫБРАТЬ &Дата; &Склад\"; Запрос.Выполнить(); // а; б";
        var packedRange = new Span { start = new Position(), end = new Position { character = packed.Length } };
        var packedEdit = new ModuleTextEdit { range = packedRange, newText = packed };
        var packedChange = ModuleChange.Create(packed, new[] { packedEdit }, packedRange);
        Expect(packedChange != null && packedChange.After == "\tЗапрос = Новый Запрос;\n\tЗапрос.Текст = \"ВЫБРАТЬ &Дата; &Склад\";\n\tЗапрос.Выполнить(); // а; б",
            "Split adjacent statements even when the formatter returns identical text");
        const string nestedCode = "Если Флаг Тогда\r\n\t\tА(); Б();\r\nКонецЕсли;";
        var nestedRange = new Span { start = new Position { line = 1, character = 2 },
            end = new Position { line = 1, character = 11 } };
        var local = ModuleChange.Create(nestedCode, new ModuleTextEdit[0], nestedRange);
        Expect(local != null && local.After == "А();\r\n\t\tБ();" && local.Before == "А(); Б();",
            "Keep indentation outside the selection and preserve CRLF with no server edits");
        const string literalCode = "А = \"Текст \"\"цитата; слово\"\"\n    |строка; текст\"; // а; б\n#Область Описание; Текст";
        Expect(ModuleText.SeparateStatements(literalCode, 0, literalCode.Length, "\n") == literalCode &&
            ModuleText.SeparateStatements(literalCode, 5, literalCode.Length, "\n") == literalCode,
            "Protect multiline strings, escaped quotes, comments and directives");
        Expect(ModuleText.SeparateStatements("А(); Б(); В();", 5, 14, "\n") == "А(); Б();\nВ();",
            "Never split before the selected statement");
        const string originalText = "Первая\r\nВторая\r\nТретья";
        var middle = new Span { start = new Position { line = 1 }, end = new Position { line = 2 } };
        var middleEdit = new ModuleTextEdit { range = middle, newText = "  Вторая\n" };
        var edit = ModuleChange.Create(originalText, new[] { middleEdit }, middle);
        Expect(edit != null && edit.Start == 8 && edit.Before == "Вторая\r\n" && edit.After == "  Вторая\r\n",
            "A formatter replacement keeps the surrounding text and CRLF");
        Expect(ModuleChange.Create(originalText, new[] { middleEdit, middleEdit }) == null,
            "Overlapping edits are rejected before preview");
        var firstLine = new Span { start = new Position { line = 0 }, end = new Position { line = 1 } };
        Expect(ModuleChange.Create(originalText, new[] { middleEdit }, firstLine) == null,
            "Range formatting cannot change unselected lines");
        var duplicate = new ModuleTextEdit { range = middle, newText = "ВтораяВторая\n" };
        Expect(ModuleChange.Create(originalText, new[] { duplicate }, middle) == null,
            "Range formatting cannot duplicate incomplete tokens from either boundary");
        Expect(ModuleText.UsesSpaceIndent("  Вторая\r\n\tТретья", firstLine) &&
            !ModuleText.SameFormattingTokens("Сообщить(\"А Б\");", "Сообщить(\"АБ\");") &&
            !ModuleText.SameFormattingTokens("Возврат Метод();", "ВозвратМетод();"),
            "Formatting keeps the selected indentation style and the contents of a string literal");

        const string region = "#Область Тест\nВызов();\n#КонецОбласти";
        Expect(!ModuleText.SameFormattingTokens(region, region.Replace("Тест\n", "Тест ")),
            "Formatting must preserve the end of a preprocessor directive");
        const string literal = "Текст = \"Один\r\n|Два\";";
        Expect(ModuleText.SameFormattingTokens(literal, literal.Replace("\n|", "\n    |")) &&
            !ModuleText.SameFormattingTokens(literal, literal.Replace("|Два", "| Два")),
            "Only indentation before a continuation marker is formatting");
        const string previewSource = "Вызов(Первый, Второй);\n\tКлюч=Значение;\nТретья";
        var formatting = ModuleChange.Create(previewSource, new[] {
            new ModuleTextEdit { range = new Span { start = new Position { line = 0, character = 13 },
                end = new Position { line = 0, character = 13 } }, newText = " " },
            new ModuleTextEdit { range = new Span { start = new Position { line = 1, character = 5 },
                end = new Position { line = 1, character = 5 } }, newText = " " }
        });
        using (var dialog = new ModuleEditPreview(previewSource, new[] { new EditPreviewItem("Форматирование выделения", formatting) }, palettePath))
        {
            var panes = dialog.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<RichTextBox>().ToArray();
            var before = panes.Single(pane => pane.AccessibleName == "До изменения");
            var after = panes.Single(pane => pane.AccessibleName == "После изменения");
            Expect(before.Text == "Вызов(Первый, Второй);\n\tКлюч=Значение;" &&
                after.Text == "Вызов(Первый,  Второй);\n\tКлюч =Значение;",
                "The preview keeps both complete source lines");
            Expect(panes.All(pane => pane.WordWrap && pane.ReadOnly), "Long preview lines wrap in read-only panes");
            Expect(dialog.Selected.Change == formatting, "Display context does not expand the edit applied to the module");
        }
        var fontPath = Path.Combine(Path.GetTempPath(), "bsl-fonts-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var originalFonts = PreviewFonts.Load(fontPath);
            var fontRoles = (FontRole[])Enum.GetValues(typeof(FontRole));
            Expect(fontRoles.Length == 7, "Seven independent font roles");
            for (int i = 0; i < fontRoles.Length; i++)
                originalFonts.Set(fontRoles[i], "Segoe UI", 11 + i, FontStyle.Bold | FontStyle.Italic);
            originalFonts.Save(fontPath);
            var loaded = PreviewFonts.Load(fontPath);
            for (int i = 0; i < fontRoles.Length; i++)
                Expect(loaded[fontRoles[i]].Size == 11 + i && loaded[fontRoles[i]].Style == (FontStyle.Bold | FontStyle.Italic),
                    "Font size and style restored independently for " + fontRoles[i]);

            using (var settings = new FontSettingsDialog(loaded))
            {
                settings.Show();
                settings.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>()
                    .Single(button => button.Text == "По умолчанию").PerformClick();
                var reset = settings.SelectedFonts();
                var defaults = new PreviewFonts();
                Expect(fontRoles.All(role => reset[role].Family == defaults[role].Family && reset[role].Size == defaults[role].Size &&
                    reset[role].Style == defaults[role].Style), "Reset restores all roles before confirmation");
                Expect(PreviewFonts.Load(fontPath)[FontRole.TooltipTitle].Size == 11, "Reset alone does not save changes");
            }

            using (var panel = new DiagnosticsWindow((current, item) => true))
            {
                panel.ApplyFonts(loaded);
                panel.Show();
                var tabs = panel.Controls.OfType<TabControl>().Single();
                Expect(tabs.Font.SizeInPoints == loaded[FontRole.PanelLabels].Size, "Panel labels use their saved font");
                Expect(panel.OutlineTree.Font.SizeInPoints == loaded[FontRole.ModuleStructure].Size, "Structure uses its saved font");
                var split = tabs.TabPages[0].Controls.OfType<SplitContainer>().Single();
                var explanation = split.Panel2.Controls.OfType<TextBox>().Single();
                Expect(split.Panel1.Controls.OfType<ListView>().Single().Font.SizeInPoints == loaded[FontRole.RemarksTable].Size,
                    "Remarks table uses its saved font");
                Expect(explanation.Font.SizeInPoints == loaded[FontRole.RemarkDescription].Size && explanation.ScrollBars == ScrollBars.Vertical,
                    "Remark description uses its saved font");
                int oldHeight = explanation.Height;
                split.SplitterDistance -= 36;
                Expect(explanation.Height == oldHeight + 36, "Moving the horizontal divider grows the remark description");
                panel.Hide();
                var changed = PreviewFonts.Load(fontPath);
                changed.Set(FontRole.RemarkDescription, "Segoe UI", 22);
                panel.ApplyFonts(changed);
                ExpectMeasurableFont(tabs.TabPages[0].Controls.OfType<Label>().Single());
                ExpectMeasurableFont(panel.OutlineTree);
                ExpectMeasurableFont(split.Panel1.Controls.OfType<ListView>().Single());
                panel.Show();
                Expect(explanation.Font.SizeInPoints == 22, "Changing only the description font preserves the other panel fonts");
                panel.ApplyFonts(changed);
                ExpectMeasurableFont(explanation);
            }
            using (var dialog = new ModuleEditPreview(previewSource, new[] { new EditPreviewItem("Форматирование", formatting) }, palettePath))
            {
                dialog.ApplyCodeFont(loaded);
                dialog.ApplyCodeFont(PreviewFonts.Load(fontPath));
                var panes = dialog.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<RichTextBox>();
                foreach (var pane in panes)
                {
                    ExpectMeasurableFont(pane);
                    pane.Select(0, 1);
                    Expect(pane.SelectionFont.Name == "Segoe UI" &&
                        pane.SelectionFont.SizeInPoints == loaded[FontRole.FormattingCode].Size &&
                        pane.SelectionFont.Bold && pane.SelectionFont.Italic,
                        "The saved code font is applied to actual rich text in both panes");
                }
            }
            File.WriteAllText(fontPath, "{\"TooltipTitle\":{\"Family\":\"Segoe UI\",\"Size\":17}}");
            Expect(PreviewFonts.Load(fontPath)[FontRole.TooltipTitle].Style == FontStyle.Bold,
                "Existing profiles retain the original bold tooltip title");
            File.WriteAllText(fontPath, "{invalid");
            Expect(PreviewFonts.Load(fontPath)[FontRole.FormattingCode].Size == 10,
                "Invalid settings restore the built-in font defaults");
        }
        finally { File.Delete(fontPath); }
        Console.WriteLine("Configurator window and module selection checks passed.");
    }

    static ModuleEditOption Suggest(string text, string needle)
    {
        var point = ModuleText.PositionAt(ModuleText.LineOffsets(text), text.IndexOf(needle, StringComparison.Ordinal));
        return QueryParameters.Suggest(new ModuleSelection(1, text, new Span { start = point, end = point }));
    }

    static void VerifyParameterDiagnostics()
    {
        const string head = "Запрос = Новый Запрос;\r\nЗапрос.Текст = \"ВЫБРАТЬ &Дата, &Склад, &склад, \"\"&Текст\"\" // &Нет\r\n|\";\r\n";
        const string set = "Запрос.УстановитьПараметр(\"Дата\", Дата);\r\n";
        string source = head + set + set.Replace("Дата", "дата") + set.Replace("Дата", "Фирма");
        var items = QueryParameters.Check(source).ToArray();
        Expect(items.Length == 3 && items.Any(x => x.code == "MissingQueryParameter" && x.message.Contains("Склад")
            && x.range.start.line == 1 && x.range.start.character == 31) &&
            items.Any(x => x.code == "RepeatedQueryParameter" && x.range.start.line == 4) &&
            items.Any(x => x.code == "ExtraQueryParameter" && x.range.start.line == 5), "missing, repeated and extra parameters");
        foreach (var unsafeCode in new[] { head + "Если Флаг Тогда\n" + set + "КонецЕсли;",
            head + set.Replace("\"Дата\"", "Имя"), head + "Передать(Запрос);", head + "Запрос.Текст = Строка;",
            head.Replace("|\";", "|\" + Условие;"), head + "Запрос.УстановитьПараметр(\"Дата\", ",
            head + "Запрос.Параметры.Вставить(\"Склад\", Склад);", head + "Запрос.Текст = Запрос.Текст + Хвост;" })
            Expect(!QueryParameters.Check(unsafeCode).Any(), "ambiguous query must not produce diagnostics");
        Expect(!QueryParameters.Check(head + set + set.Replace("Дата", "Склад")).Any(), "all parameters supplied");
        Expect(QueryParameters.Check(head + set + "Р = Запрос.Выполнить();\n" + set).Count() == 1,
            "execution ends a query check");
        Expect(QueryParameters.Check("Q = New Query; Q.Text = \"SELECT &Item\"; Q.SetParameter(\"Other\", F(1, 2));").Count() == 2,
            "English syntax and nested arguments");
        Expect(QueryParameters.Check(head + set + "Возврат Запрос.Выполнить();").Single().message.Contains("Склад"),
            "returning an execution result checks the query");
        var missing = items.Single(x => x.code == "MissingQueryParameter");
        var suggestion = QueryParameters.Suggest(new ModuleSelection(1, source, missing.range));
        var applied = ModuleChange.Create(source, suggestion.Edits);
        Expect(applied != null && QueryParameters.Check(source.Insert(applied.Start, applied.After)).Count == 2,
            "the quick fix adds only the missing parameter");
        Expect(QueryParameters.Check(head + set + head + set).Count() == 2, "independent query lifetimes");
    }

    static void VerifyOptimization()
    {
        const string code = "Q = New Query(\"SELECT &N AS N INTO Tmp; SELECT * FROM Tmp\");\n// TODO check\n";
        var cache = new ModuleAnalysis(code);
        Expect(cache.Queries.Length == 1 && QueryTable.Hints(code, cache).Length == 2 &&
            object.ReferenceEquals(cache.Queries, cache.Queries), "one query snapshot");
        Expect(QueryParameters.Check(code, cache).Count == QueryParameters.Check(code).Count &&
            CommentTask.Find(code, null, cache).Length == 1, "comments and query checks retain semantics");
        cache.Cancel();
        bool stopped = false;
        try { DuplicateSearch.Find(code, 2, cache); } catch (OperationCanceledException) { stopped = true; }
        Expect(stopped, "cancel old snapshot");
        string path = System.IO.Path.GetTempFileName();
        try
        {
            foreach (var value in new[] { "aa", "bb", "cc", "dd" }) ReviewLog.Append(path, value, 2);
            Expect(System.IO.File.ReadAllText(path) == "dd" && System.IO.File.ReadAllText(path + ".1") == "cc" &&
                System.IO.File.ReadAllText(path + ".2") == "bb", "bounded log archives");
        }
        finally
        {
            foreach (var suffix in new[] { "", ".1", ".2" }) System.IO.File.Delete(path + suffix);
        }
        Expect(LivePreview.PollDelay(true, true, 60000) == 180 &&
            LivePreview.PollDelay(false, true, 60000) == 2000 &&
            LivePreview.PollDelay(false, false, 60000) == 5000, "idle fallback only in background");
        Expect(ReviewLog.Summary(1, 2, 42, new[] { new Diagnostic { code = "NoisyRule" } }, false)
            .IndexOf("NoisyRule", StringComparison.Ordinal) < 0, "compact report by default");
    }

    static void VerifyMetrics()
    {
        var method = new ModuleSymbol { name = "Тест", kind = 6,
            selectionRange = new Span { start = new Position { line = 3, character = 10 } },
            range = new Span { start = new Position { line = 3 }, end = new Position { line = 7, character = 14 } } };
        var entries = new[] { new ModuleSymbol { kind = 3, children = new[] { method, new ModuleSymbol { kind = 13 } } } };
        var row = MethodMetric.Collect(entries, new[] {
            new Diagnostic { range = method.selectionRange },
            new Diagnostic { range = new Span { start = new Position { line = 8 } } } }).Single();
        Expect(row.Symbol == method && row.Lines == 5 && row.Remarks == 1, "nested method extent");
        Expect(row.Cognitive == null && row.Cyclomatic == null, "unknown complexity is not zero");
        row.Set("cognitiveComplexity", "Когнитивная сложность: 0");
        row.Set("cyclomaticComplexity", "Cyclomatic complexity: 12");
        Expect(row.Cognitive == 0 && row.Cyclomatic == 12, "localized complexity response");
    }

    static void VerifyDuplicates()
    {
        string left = "А = 1; // слева\r\n// текст\r\nБ = \"Ab // C\";\r\nВ = Б;";
        string right = "а=1;\nб=\"Ab // C\"; // справа\nв=б;";
        string source = left + "\r\nИное();\n" + right;
        var match = DuplicateSearch.Find(source, 3).Pairs.Single();
        Expect(match.Count == 3 && match.Left.start.line == 0 && match.Left.end.line == 3 &&
            match.Right.start.line == 5 && match.Right.end.line == 7, "duplicate original positions");
        Expect(!DuplicateSearch.Find(source, 4).Pairs.Any(), "minimum executable lines");
        Expect(!DuplicateSearch.Find(source.Replace("б=\"Ab", "б=\"ab"), 3).Pairs.Any(), "literal case");
        Expect(!DuplicateSearch.Find(source.Replace("б=\"Ab ", "б=\"Ab  "), 3).Pairs.Any(), "literal whitespace");
        Expect(!DuplicateSearch.Find("A();\nB();\nA();\nB();\nA();", 3).Pairs.Any(), "no overlapping pair");
        Expect(!DuplicateSearch.Find("A();\nКонецПроцедуры\nB();\nA();\nКонецПроцедуры\nB();", 2).Pairs.Any(), "method boundary");
        Expect(DuplicateSearch.Find("A();\nB();\nA();\nB();\nA();\nB();", 2).Pairs.Count >= 2, "three occurrences");
    }

    static void VerifyTempTables()
    {
        string source = "\nQ.Текст = \"ВЫБРАТЬ Т.Код, СУММА(Т.Сумма) КАК Итог\r\n" +
            "\t|ПОМЕСТИТЬ ВТ ИЗ Документ.Заказ КАК Т ИНДЕКСИРОВАТЬ ПО Код, Итог;\r\n" +
            "  |ВЫБРАТЬ \"\"ИЗ ВТ;\"\" КАК С, Код ПОМЕСТИТЬ ВТ2 ИЗ вт; // ИЗ ВТ\r\n" +
            "  |УНИЧТОЖИТЬ ВТ; ВЫБРАТЬ 1 КАК Н ПОМЕСТИТЬ ВТ; ВЫБРАТЬ * ИЗ ВТ\";";
        var tables = QueryParameters.Browse(source).Single().Tables;
        var hints = QueryTable.Hints(source);
        Expect(hints.Length == 6 && hints.All(h => h.HoverOnly) &&
            hints.Single(h => h.range.start.line == 2).explanation == "Поля: Код, Итог" &&
            hints.Single(h => h.range.start.line == 3 && h.range.start.character ==
                source.Split('\n')[3].IndexOf("вт;")).explanation == "Поля: Код, Итог" &&
            hints.Last().explanation == "Поля: Н", "hover uses the right table lifetime");
        Expect(QueryTable.Hints("Q.Text = \"SELECT 1 INTO T\" + Extra;").Length == 0, "skip computed query hints");
        Expect(tables.Count == 3 && tables[0].Fields == "Код, Итог" &&
            tables[0].Indexes == "Код, Итог" && tables[0].Sources == "Документ.Заказ", "table schema");
        Expect(tables[0].Created.start.line == 2 && tables[0].Created.start.character == 12 &&
            tables[0].Uses.Count == 1 && tables[0].Uses[0].start.line == 3 &&
            tables[0].Uses[0].start.character == source.Split('\n')[3].IndexOf("вт;") &&
            tables[0].Dropped != null && tables[2].Uses.Count == 1, "table lifetime and literal offsets");
        var nested = QueryParameters.Browse("Q.Text = \"SELECT 1 AS N INTO Tmp; SELECT * FROM (SELECT * FROM Tmp) AS X; DROP Tmp; SELECT * FROM Tmp;\";").Single();
        Expect(nested.Tables.Single().Uses.Count == 1, "nested use and expired table");
        var english = QueryParameters.Browse("Q = New Query(\"SELECT 1 AS N INTO Tmp; SELECT * FROM A JOIN Tmp ON TRUE, Tmp AS B; DROP Tmp\");").Single();
        Expect(english.Tables.Single().Uses.Count == 2, "English join and comma");
        Expect(QueryParameters.Browse("Q.Text = \"SELECT 1 INTO T\" + Extra;").Length == 0, "dynamic text");
    }

    static void VerifyQueryBrowser()
    {
        const string code = "// Q.Text = \"SELECT 1\";\r\nQ = New Query;\r\n\tQ.Text = \"SELECT &A, \"\"&hidden\"\"\r\n\t|FROM T\";\r\n" +
            "Q.SetParameter(\"A\", 1);\r\nQ.Execute();\r\nQ = Новый Запрос(\"ВЫБРАТЬ &Дата\");\r\n" +
            "Q.УстановитьПараметр(\"Дата\", Дата);\r\nQ.Текст = \"ВЫБРАТЬ \" + Поля;\r\n";
        var queries = QueryParameters.Browse(code);
        Expect(queries.Length == 2 && queries[0].Text == "SELECT &A, \"&hidden\"\r\nFROM T", "decode static queries");
        Expect(queries[0].Required.SequenceEqual(new[] { "A" }) && queries[0].Supplied.SequenceEqual(new[] { "A" }) &&
            queries[1].Supplied.SequenceEqual(new[] { "Дата" }), "separate parameters by execution");
        Expect(ModuleChange.Create(code, queries[0].Replace(queries[0].Text).Edits) == null, "unchanged query");
        var change = ModuleChange.Create(code, queries[0].Replace("SELECT \"test\"\n|x\n").Edits);
        Expect(change.After == "\"SELECT \"\"test\"\"\r\n\t||x\r\n\t|\"" && change.Before.StartsWith("\"SELECT"), "quote and indent");
        bool rejected = false;
        try { queries[0].Replace("SELECT \"bad"); } catch (InvalidOperationException) { rejected = true; }
        Expect(rejected, "unbalanced query quotes");
        Expect(QueryParameters.Browse("Запрос.Текст = \"ВЫБРАТЬ 1\"; Если Ф Тогда Запрос.УстановитьПараметр(\"А\",1); КонецЕсли;")[0].Supplied.Count == 0,
            "conditional parameters are not guaranteed");
    }

    static void VerifyQueryParameters()
    {
        const string source = "// Тест 😀\r\n\tВыборка = Новый Запрос;\r\n" +
            "\tВыборка.Текст = \"ВЫБРАТЬ &Дата, &дата, \"\"&Строка\"\", // &Комментарий\r\n" +
            "\t| &Склад, &Регион_2\"; // хвост\r\n" +
            "\tВыборка.УстановитьПараметр(\"СКЛАД\", Склад);\r\n" +
            "\tДругой.УстановитьПараметр(\"Дата\", Сегодня);";
        var option = Suggest(source, "&Склад");
        var change = ModuleChange.Create(source, option.Edits);
        Expect(change.Start == change.End && change.Start == source.IndexOf("\r\n\tВыборка.Установить", StringComparison.Ordinal),
            "insert after trailing comment");
        Expect(change.After == "\r\n\tВыборка.УстановитьПараметр(\"Дата\", Дата);" +
            "\r\n\tВыборка.УстановитьПараметр(\"Регион_2\", Регион_2);", "only missing parameters in query order");
        Expect(Suggest(source.Insert(change.Start, change.After), "&Склад") == null, "repeat adds nothing");
        const string english = "Q.Text = \"SELECT &Start\";\nQ = New Query;\nQ.Text = \"SELECT &Finish\";";
        Expect(Suggest(english, "&Finish").Edits[0].newText == "\nQ.SetParameter(\"Finish\", Finish);", "second English query");
        Expect(Suggest("Q.SetParameter(\"X\", 1);\nQ.Text = \"SELECT &x\";", "SELECT") == null, "preceding setter");
        foreach (string code in new[] { "Q.Text = \"SELECT &x\" + Extra;", "// Q.Text = \"SELECT &x\";",
            "Q.Text = \"SELECT &x\";\nQ.SetParameter(Name, 1);", "Q.Text = \"SELECT &x\";\nQ.Text = Extra;" })
        {
            bool rejected = false;
            try { Suggest(code, "SELECT"); }
            catch (InvalidOperationException) { rejected = true; }
            Expect(rejected, "ambiguous query must not change code");
        }
    }

    static void Expect(bool condition, string scenario)
    {
        if (!condition) throw new Exception(scenario);
    }

    static void VerifyRollback(string original, string current, params string[] expected)
    {
        var items = new RemarkBaseline(original, new Diagnostic[0]).Reversions(current);
        Expect(items.Length == expected.Length, "Rollback count for " + current);
        for (int i = 0; i < items.Length; i++)
        {
            var edit = items[i].Change;
            Expect(current.Substring(edit.Start, edit.End - edit.Start) == edit.Before, "Preview matches selection");
            Expect(current.Remove(edit.Start, edit.End - edit.Start).Insert(edit.Start, edit.After) == expected[i],
                "Rollback only selected line " + i + " in " + current);
        }
    }

    static void TestCommentTasks()
    {
        const string code = "Текст = \"// TODO: строка\"; // todo: проверить расчёт\r\n" +
            "Запрос.Текст = \"ВЫБРАТЬ \"\"текст\"\"\n|// FIXME запрос\";\n" +
            "// TODO_1 NotTODO FIXME2 TODOЯ\n" +
            "   // FIXME (Иван): исправить; TODO: покрыть тестом\n//tOdO";
        Expect(CommentTask.Find("//TODO: раз\nХ = 0; //FIXME: два").Length == 2, "No space after //");
        var tags = new[] { new CommentTag("Проверить", 0x117733), new CommentTag("BUG", 123, false),
            new CommentTag("BUG+", 0xAB0011), new CommentTag("Я", 9) };
        var custom = CommentTask.Find("//проверить: сумму BUG: отключена\n//BUG+: исправить\n//Я\n//TODO: удалена", tags);
        Expect(custom.Length == 3 && custom[0].Kind == "Проверить" && custom[0].Rgb == 0x117733 &&
            custom[1].Kind == "BUG+" && custom[2].Kind == "Я", "Custom literal markers, case, colors and disabled rules");
        Expect(CommentTask.Find("//TODO", new CommentTag[0]).Length == 0, "Empty marker list");
        Expect(CommentTask.Find("//BUG+ текст", new[] { new CommentTag("BUG", 1), tags[2] }).Single().Kind == "BUG+",
            "Longer marker wins");
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            using (var dialog = new CommentTagsDialog(CommentTag.Defaults(), SystemFonts.MessageBoxFont, path))
            {
                dialog.Show();
                var grid = dialog.Controls.OfType<DataGridView>().Single();
                var buttons = dialog.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>().ToArray();
                int originalCount = grid.Rows.Count;
                buttons.Single(b => b.Text == "Удалить").PerformClick();
                Expect(grid.Rows.Count == originalCount - 1, "Remove marker");
                buttons.Single(b => b.Text == "По умолчанию").PerformClick();
                Expect(grid.Rows.Count == originalCount, "Reset markers");
                grid.Rows[0].Cells[0].Value = false;
                buttons.Single(b => b.Text == "Добавить").PerformClick();
                ((TextBox)grid.EditingControl).Text = "СРОЧНО";
                buttons.Single(b => b.Text == "Сохранить").PerformClick();
                var restored = CommentTask.Find("//TODO: нет\n//СРОЧНО: да", CommentTag.Load(path));
                Expect(restored.Length == 1 && restored[0].Kind == "СРОЧНО", "Dialog save and reload");
            }
            CommentTag.Save(path, tags);
            var loaded = CommentTag.Load(path);
            Expect(loaded.Length == tags.Length && !loaded[1].Enabled && loaded[0].Rgb == tags[0].Rgb &&
                loaded[0].Name == tags[0].Name, "Persist marker settings");
            bool rejected = false;
            try { CommentTag.Save(path, new[] { tags[0], new CommentTag("ПРОВЕРИТЬ", 3) }); }
            catch (ArgumentException) { rejected = true; }
            Expect(rejected && CommentTag.Load(path).Length == tags.Length, "Reject duplicate and keep saved settings");
        }
        finally { File.Delete(path); }
        var tasks = CommentTask.Find(code);
        Expect(tasks.Length == 4, "Only whole markers in BSL comments");
        Expect(tasks[0].Kind == "TODO" && tasks[0].Description == "проверить расчёт" &&
            tasks[0].Range.start.line == 0, "Inline comment");
        Expect(tasks[1].Kind == "FIXME" && tasks[1].Range.start.line == 4 &&
            tasks[1].Description == "(Иван): исправить;" && tasks[2].Description == "покрыть тестом",
            "Two markers on one line");
        Expect(tasks[3].Description == "" && tasks[3].Range.start.line == 5, "Bare marker at EOF");
        var lines = ModuleText.LineOffsets(code);
        foreach (var task in tasks)
        {
            int start = ModuleText.Offset(lines, code, task.Range.start);
            int end = ModuleText.Offset(lines, code, task.Range.end);
            Expect(code.Substring(start, end - start).ToUpperInvariant() == task.Kind, "Precise navigation");
        }
        Expect(CommentTask.Find("Сообщить(\"FIXME\");").Length == 0, "No tasks in text");
    }

    static void TestScopes()
    {
        const string one = "&НаСервере\r\nПроцедура А()\r\n Х = 1;\r\nКонецПроцедуры";
        const string two = "Function B()\r\n Return 7;\r\nEndFunction";
        string old = "#Область Тест\r\n" + one + "\r\n#КонецОбласти\r\n" + two;
        string now = old.Replace("1;", "2;").Replace("7;", "8;");
        var plan = new ComparisonPlan(old, now);
        var method = plan.Scopes.Single(x => x.Name == "А");
        Expect(method.Change.After == one && method.Change.Before == one.Replace("1;", "2;"), "method plus directive");
        Expect(plan.Scopes.Single(x => x.Name == "Тест").Change.After.Contains("Х = 1;"), "region scope");
        Expect(plan.Scopes.Single(x => x.Name == "B").Change.After == two, "English function");
        Expect(plan.Whole.After == old && plan.Whole.Before == now, "whole module");
        foreach (var pair in new[] { new[] { one, one + "\r\n" + two }, new[] { one + "\r\n" + two, one },
            new[] { two, one + "\r\n" + two }, new[] { one + "\r\n" + two, two } })
        {
            var edit = new ComparisonPlan(pair[0], pair[1]).Scopes.Single(x => x.Change != null).Change;
            Expect(pair[1].Remove(edit.Start, edit.End - edit.Start).Insert(edit.Start, edit.After) == pair[0], "method boundaries");
        }
        Expect(!new ComparisonPlan(one, one + "\n" + one).Scopes.Any(x => x.Name == "А"), "ambiguous names");
        Expect(!new ComparisonPlan(one, "Процедура А()").Scopes.Any(), "unfinished method");
        var tail = new ComparisonPlan("", one + " Сумма = 1;");
        Expect(tail.Incomplete && tail.Scopes.Count == 0, "Do not roll back unrelated code after method end");
        var wrapped = new ComparisonPlan(one, "#Область Тест\r\n" + one + "\r\n#КонецОбласти");
        Expect(!wrapped.Scopes.Any(s => s.Name == "Тест"), "Removing a region must not delete existing methods");
        var unwrapped = new ComparisonPlan("#Область Тест\r\n" + one + "\r\n#КонецОбласти", one);
        Expect(!unwrapped.Scopes.Any(s => s.Name == "Тест"), "Restoring a region must not duplicate existing methods");
        var diff = new PreviewDifferences("X = 12 + 34;", "X = 15 + 36;");
        string a = "А\nБ\nВ", b = "А\nВ";
        var display = ModuleComparison.AlignRows(ref a, ref b);
        Expect(b == "А\n\nВ" && display[1] == 2, "align deleted line");
        foreach (var palette in BslPreviewPalette.Choices)
        using (var pane = new RichTextBox())
        {
            pane.Rtf = BslPreviewColoring.ToRtf("X = 15 + 36;", pane.Font, palette, diff.After, true, diff.NewChars);
            pane.Select(5, 1);
            var marked = pane.SelectionBackColor;
            pane.Select(7, 1);
            Expect(marked != pane.SelectionBackColor && pane.Text == "X = 15 + 36;", "inline highlight in " + palette);
        }
        Expect(diff.OldChars[5] && diff.NewChars[10] && !diff.NewChars[7], "two character edits");
    }

    static void TestRollback()
    {
        VerifyRollback("А\nБ", "А\nБ");
        VerifyRollback("А\r\nБ\r\nВ", "Я\r\nЮ\r\nВ", "А\r\nЮ\r\nВ", "Я\r\nБ\r\nВ");
        VerifyRollback("А\nБ\nВ", "А\nВ", "А\nБ\nВ");
        VerifyRollback("А\nБ", "А\n\nБ", "А\nБ");
        VerifyRollback("А\nБ", "Б", "А\nБ");
        VerifyRollback("А\nБ", "А", "А\nБ");
        VerifyRollback("А", "А\r\nБ", "А");
        VerifyRollback("А\r\n", "А", "А\r\n");
        VerifyRollback("А", "А\n", "А");
        VerifyRollback("", "Новая", "");
        VerifyRollback("Удалена", "", "Удалена");
        VerifyRollback("А\nБ\nВ", "А\nГ\nБ\nВ!", "А\nБ\nВ!", "А\nГ\nБ\nВ");
    }

    static void TestNewRemarks()
    {
        var clean = new Diagnostic[0];
        const string initial = "А\r\nБ\r\nВ";
        var originalLines = new RemarkBaseline(initial, clean);
        var changes = originalLines.FindNew("А\r\nВставка\r\nБ\r\nВ!", clean).Lines;
        Expect(changes.Count == 2 && changes[1] == LineChange.Added && changes[3] == LineChange.Modified,
            "Insertion leaves shifted lines unchanged, even without diagnostics");
        Expect(originalLines.FindNew("А\r\nВ", clean).Lines[1] == LineChange.DeletedBefore,
            "Deletion anchors above the following line");
        Expect(originalLines.FindNew("А\r\nБ", clean).Lines[1] == LineChange.DeletedAfter,
            "Deleting the last line leaves a bottom marker without marking the previous line as edited");
        Expect(originalLines.FindNew("Б", clean).Lines[0] == (LineChange.DeletedBefore | LineChange.DeletedAfter),
            "Keep deletions on both sides of the only surviving line");
        Expect(originalLines.FindNew(initial, clean).Lines.Count == 0, "Undo restores a clean module");
        Expect(originalLines.FindNew("А\r\nБ\r\nВ\r\nГ", clean).Lines.Single().Key == 3, "Appending to CRLF");
        Expect(originalLines.FindNew("А\r\n\r\nБ\r\nВ", clean).Lines[1] == LineChange.Added, "Blank line insertion");
        Expect(originalLines.FindNew("", clean).Lines.Single().Value == LineChange.DeletedBefore, "Empty module");
        Expect(new RemarkBaseline("", clean).FindNew("Код", clean).Lines[0] == LineChange.Added, "First line");
        var existing = Remark(1, 3, 9, "Расчот");
        var baselineText = "Начало\r\n// Расчот\r\nКонец";
        var baseline = new RemarkBaseline(baselineText, new[] { existing });
        Expect(baseline.FindNew(baselineText, new[] { existing }).Items.Length == 0, "The saved report starts with no new remarks");
        var shifted = Remark(2, 3, 9, "Расчот");
        var inserted = Remark(0, 3, 9, "Расчот");
        Expect(baseline.FindNew("// Расчот\r\n" + baselineText, new[] { inserted, shifted }).Items.SequenceEqual(new[] { inserted }),
            "An inserted duplicate is new and the shifted original stays old");
        var sameWordAfterEdit = Remark(1, 6, 12, "Расчот");
        Expect(baseline.FindNew("Начало\r\n// 📝 Расчот\r\nКонец", new[] { sameWordAfterEdit }).Items.Length == 0,
            "An unchanged diagnostic range keeps its identity after a same-line UTF-16 offset shift");
        var changedMessage = Remark(1, 3, 9, "Резулт");
        Expect(baseline.FindNew("Начало\r\n// Резулт\r\nКонец", new[] { changedMessage }).Items.SequenceEqual(new[] { changedMessage }),
            "A new diagnostic on the same line is shown");
        var duplicate = Remark(1, 3, 9, "Расчот");
        Expect(baseline.FindNew(baselineText, new[] { existing, duplicate }).Items.SequenceEqual(new[] { duplicate }),
            "A baseline occurrence can match only once");
        const string typo = "Возможная опечатка в \"расчот\"";
        var enclosing = Remark(0, 0, 8, "Прежнее замечание на весь диапазон");
        enclosing.code = "DeprecatedMessage";
        var typoBaseline = new RemarkBaseline("\"расчот\"", new[] { Remark(0, 0, 8, typo), enclosing });
        var repeatedTypo = Remark(0, 0, 15, typo);
        var enclosingAfter = Remark(0, 0, 15, enclosing.message);
        enclosingAfter.code = enclosing.code;
        var repeated = typoBaseline.FindNew("\"расчот расчот\"", new[] { repeatedTypo, enclosingAfter });
        Expect(repeated.Items.SequenceEqual(new[] { repeatedTypo }) &&
            !repeated.IncludesSpan(repeatedTypo, new TypoDisplaySpan.Span(1, 7)) &&
            repeated.IncludesSpan(repeatedTypo, new TypoDisplaySpan.Span(8, 14)),
            "Only the added typo is shown when the language server gives both words one literal range");
        var movedTypo = Remark(1, 0, 15, typo);
        var movedEnclosing = Remark(1, 0, 15, enclosing.message);
        movedEnclosing.code = enclosing.code;
        var moved = typoBaseline.FindNew("\r\n\"расчот расчот\"", new[] { movedTypo, movedEnclosing });
        Expect(moved.Items.SequenceEqual(new[] { movedTypo }) && !moved.IncludesSpan(movedTypo, new TypoDisplaySpan.Span(3, 9)),
            "An edited line can be recognized alongside a newly inserted line");
    }

    static Diagnostic Remark(int line, int start, int end, string message)
    {
        return new Diagnostic { source = "bsl", code = "Typo", message = message, severity = 2,
            range = new Span { start = new Position { line = line, character = start },
                end = new Position { line = line, character = end } } };
    }

    static void ExpectMeasurableFont(Control control)
    {
        using (var bitmap = new System.Drawing.Bitmap(1, 1))
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
            Expect(graphics.MeasureString("Текст диагностики", control.Font).Width > 0,
                "The control keeps a usable font after reapplying settings");
    }
    static void VerifyDifferences(string palettePath)
    {
        var blocks = new PreviewDifferences("A\n🌿\nX\nB\nC\nD", "A\n🌿\nB\nC\nY\nD");
        Expect(blocks.Starts.Count == 2 && blocks.Starts[0].Equals(Tuple.Create(5, 5)) &&
            blocks.Starts[1].Equals(Tuple.Create(11, 9)), "Insertion and deletion have independent UTF-16 anchors");
        Expect(blocks.Before.Count(value => value) == 1 && blocks.Before[2] &&
            blocks.After.Count(value => value) == 1 && blocks.After[4], "Mark only the changed side");
        Expect(new PreviewDifferences("A\nB", "A\nB\n").Starts.Single().Equals(Tuple.Create(3, 4)),
            "A trailing empty line anchors to the end of each pane");
        const string original = "Начало\r\nА=1;\r\nСередина\r\nБ=2;";
        string formatted = original.Replace("=", " = ");
        var edit = new ModuleTextEdit { range = new Span { start = new Position(),
            end = ModuleText.PositionAt(ModuleText.LineOffsets(original), original.Length) }, newText = formatted };
        using (var dialog = new ModuleEditPreview(original, new[] { new EditPreviewItem("Форматирование",
            ModuleChange.Create(original, new[] { edit })) }, palettePath))
        {
            dialog.Show();
            var controls = dialog.Controls.OfType<FlowLayoutPanel>().SelectMany(panel => panel.Controls.Cast<Control>()).ToArray();
            var previous = controls.OfType<Button>().Single(button => button.Text == "Предыдущее");
            var next = controls.OfType<Button>().Single(button => button.Text == "Следующее");
            var counter = controls.OfType<Label>().Single(label => label.Text.StartsWith("Изменение "));
            var panes = dialog.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<RichTextBox>().ToArray();
            Expect(!previous.Enabled && next.Enabled && counter.Text == "Изменение 1 из 2" &&
                panes.All(pane => pane.SelectionStart == pane.Text.IndexOf("А")), "Open at the first change");
            foreach (var pane in panes)
            {
                pane.Select(pane.SelectionStart, 1);
                Expect(pane.SelectionBackColor.ToArgb() != pane.BackColor.ToArgb(), "Changed lines have a background");
            }
            next.PerformClick();
            Expect(previous.Enabled && !next.Enabled && counter.Text == "Изменение 2 из 2" &&
                panes.All(pane => pane.SelectionStart == pane.Text.IndexOf("Б")), "Navigate both panes across a CRLF document");
            PalettePicker(dialog).SelectedIndex = 2;
            Expect(panes.All(pane => pane.SelectionStart == pane.Text.IndexOf("Б")), "Palette changes retain the active difference");
            previous.PerformClick();
            Expect(counter.Text == "Изменение 1 из 2", "Previous returns to the first group");
            PalettePicker(dialog).SelectedIndex = 0;
        }
    }

    static ComboBox PalettePicker(ModuleEditPreview preview)
    {
        return preview.Controls.OfType<FlowLayoutPanel>()
            .SelectMany(panel => panel.Controls.OfType<ComboBox>())
            .Single(picker => picker.AccessibleName == "Палитра");
    }

    static void ExpectColor(RichTextBox pane, string text, Color color)
    {
        int offset = pane.Text.IndexOf(text, StringComparison.Ordinal);
        Expect(offset >= 0, "Preview snippet exists: " + text);
        pane.Select(offset, 1);
        Expect(pane.SelectionColor.ToArgb() == color.ToArgb(), "Preview color for: " + text);
    }
}
