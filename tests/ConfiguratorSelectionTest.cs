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

    [STAThread]
    static void Main()
    {
        VerifyQueryParameters();
        VerifyParameterDiagnostics();
        var first = new ConfiguratorWindow(11, new IntPtr(101), @"C:\1cv8\8.3.27\bin", "8.3.27");
        var second = new ConfiguratorWindow(22, new IntPtr(102), @"C:\1cv8\8.5.1\bin", "8.5.1");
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
                Expect(picker.Items.Count == 3 && picker.SelectedIndex == 0, "The default palette is the classic Configurator");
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

    static void TestNewRemarks()
    {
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
