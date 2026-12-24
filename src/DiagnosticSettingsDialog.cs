using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;

sealed class DiagnosticSettingsDialog : ReviewForm
{
    internal const string MenuText = "Настройка замечаний…";
    static readonly string[] ModeLabels = { "По умолчанию", "Включено", "Выключено" };
    static readonly Dictionary<string, string> TagLabels = new Dictionary<string, string>
    {
        { "STANDARD", "Стандарты 1С" }, { "SQL", "Запросы" }, { "PERFORMANCE", "Производительность" },
        { "ERROR", "Ошибки" }, { "UNUSED", "Неиспользуемый код" }, { "DEPRECATED", "Устаревшие возможности" },
        { "LOCKINOS", "Зависимость от ОС" }, { "BRAINOVERLOAD", "Сложность чтения" },
        { "BADPRACTICE", "Плохие практики" }, { "CLUMSY", "Неоптимальный код" },
        { "DESIGN", "Проектирование" }, { "SUSPICIOUS", "Подозрительный код" },
        { "UNPREDICTABLE", "Непредсказуемое поведение" }, { "LOCALIZE", "Локализация" }
    };

    readonly DiagnosticRuleCatalog catalog;
    readonly DiagnosticSettings settings;
    readonly string runtime = AppDomain.CurrentDomain.BaseDirectory;
    readonly Dictionary<DiagnosticRule, Dictionary<string, string>> inputs = new Dictionary<DiagnosticRule, Dictionary<string, string>>();
    readonly TextBox search = new TextBox { Dock = DockStyle.Fill, AccessibleName = "Название или код правила" };
    readonly ComboBox groups = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Группа правил" };
    readonly ListView rules = new ReviewListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false };
    readonly Label count = new Label { AutoSize = true, Anchor = AnchorStyles.Left };
    readonly Label description = new Label { Dock = DockStyle.Fill, AutoEllipsis = true };
    readonly ComboBox mode = new ComboBox { Width = 180, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Состояние правила" };
    readonly TableLayoutPanel fields = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
    readonly Panel scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
    readonly Button defaults = new Button { Text = "По умолчанию для правила", AutoSize = true };
    readonly string[] groupTags = TagLabels.OrderBy(entry => entry.Value).Select(entry => entry.Key).ToArray();
    DiagnosticRule selected;

    internal DiagnosticSettingsDialog(DiagnosticRuleCatalog catalog, DiagnosticSettings saved)
    {
        this.catalog = catalog;
        settings = saved.Copy(catalog);
        Text = "Настройка замечаний — BSL Live Review";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(960, 565);
        MinimumSize = new Size(825, 480);
        ShowInTaskbar = true;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var filters = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 4, Margin = new Padding(0, 0, 0, 3) };
        filters.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        filters.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        filters.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        filters.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 210));
        filters.Controls.Add(new Label { Text = "Поиск", AutoSize = true, Anchor = AnchorStyles.Left });
        filters.Controls.Add(search);
        filters.Controls.Add(new Label { Text = "Группа", AutoSize = true, Anchor = AnchorStyles.Left });
        filters.Controls.Add(groups);
        layout.Controls.Add(filters);

        var bulk = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(3) };
        bulk.Controls.Add(count);
        bulk.Controls.Add(ButtonFor("Включить все показанные", () => ChangeVisible(DiagnosticRuleMode.Enabled)));
        bulk.Controls.Add(ButtonFor("Выключить все показанные", () => ChangeVisible(DiagnosticRuleMode.Disabled)));
        bulk.Controls.Add(ButtonFor("Сбросить состояние показанных", () => ChangeVisible(DiagnosticRuleMode.Default)));
        layout.Controls.Add(bulk);

        var body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 53));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 47));
        var ruleName = rules.Columns.Add("Правило", 235);
        var ruleMode = rules.Columns.Add("Состояние", 131);
        var ruleCode = rules.Columns.Add("Код", 111);
        rules.ClientSizeChanged += (sender, args) =>
            ruleName.Width = Math.Max(160, rules.ClientSize.Width - ruleMode.Width - ruleCode.Width - SystemInformation.VerticalScrollBarWidth);
        body.Controls.Add(rules);
        var detail = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(9, 6, 6, 6), ColumnCount = 1, RowCount = 4 };
        detail.RowStyles.Add(new RowStyle(SizeType.Absolute, 92));
        detail.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detail.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        detail.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detail.Controls.Add(description);
        detail.Controls.Add(mode);
        scroll.Controls.Add(fields);
        detail.Controls.Add(scroll);
        detail.Controls.Add(defaults);
        body.Controls.Add(detail);
        layout.Controls.Add(body);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, WrapContents = false,
            Padding = new Padding(3) };
        var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, AutoSize = true };
        var save = ButtonFor("Сохранить и перепроверить", SaveSettings);
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(save);
        foreach (Control control in bulk.Controls.Cast<Control>().Concat(buttons.Controls.Cast<Control>()))
            control.Margin = new Padding(3, 2, 5, 2);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        CancelButton = cancel;
        AcceptButton = save;

        groups.Items.Add("Все правила");
        foreach (var tag in groupTags) groups.Items.Add(TagLabels[tag]);
        groups.SelectedIndex = 0;
        mode.Items.AddRange(ModeLabels);
        mode.SelectedIndexChanged += (sender, args) =>
        {
            if (selected == null || mode.SelectedIndex < 0) return;
            settings.SetMode(selected, (DiagnosticRuleMode)mode.SelectedIndex);
            rules.SelectedItems[0].SubItems[1].Text = DisplayMode(selected);
        };
        defaults.Click += (sender, args) =>
        {
            if (selected == null) return;
            var rule = selected;
            inputs.Remove(rule);
            settings.SetMode(rule, DiagnosticRuleMode.Default);
            foreach (var parameter in rule.Parameters)
                settings.SetParameter(rule, parameter.Key, parameter.Value.Default);
            Populate(rule);
        };
        rules.SelectedIndexChanged += (sender, args) => ShowRule(rules.SelectedItems.Count == 0 ? null : (DiagnosticRule)rules.SelectedItems[0].Tag);
        search.TextChanged += (sender, args) => Populate(selected);
        groups.SelectedIndexChanged += (sender, args) => Populate(selected);
        Populate(null);
    }

    static Button ButtonFor(string caption, Action action)
    {
        var button = new Button { Text = caption, AutoSize = true };
        button.Click += (sender, args) => action();
        return button;
    }

    string DisplayMode(DiagnosticRule rule)
    {
        var current = settings.Mode(rule);
        if (current != DiagnosticRuleMode.Default) return ModeLabels[(int)current];
        return settings.IsEnabled(rule) ? "По умолчанию (вкл.)" : "По умолчанию (выкл.)";
    }

    void Populate(DiagnosticRule select)
    {
        var query = search.Text.Trim();
        string group = groups.SelectedIndex > 0 ? groupTags[groups.SelectedIndex - 1] : null;
        rules.BeginUpdate();
        try
        {
            rules.Items.Clear();
            ListViewItem match = null;
            foreach (var rule in catalog.Rules.Values.OrderBy(item => item.Name))
            {
                if (group != null && !rule.Tags.Contains(group)) continue;
                if (rule.Code.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0
                    && rule.Name.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
                var row = new ListViewItem(new[] { rule.Name, DisplayMode(rule), rule.Code }) { Tag = rule };
                rules.Items.Add(row);
                if (rule == select) match = row;
            }
            count.Text = "Правил: " + rules.Items.Count;
            if (match == null && rules.Items.Count != 0) match = rules.Items[0];
            if (match != null) { match.Selected = true; match.EnsureVisible(); }
            ShowRule(match == null ? null : (DiagnosticRule)match.Tag);
        }
        finally { rules.EndUpdate(); }
    }

    void ChangeVisible(DiagnosticRuleMode next)
    {
        foreach (ListViewItem item in rules.Items)
        {
            var rule = (DiagnosticRule)item.Tag;
            settings.SetMode(rule, next);
            item.SubItems[1].Text = DisplayMode(rule);
        }
        if (selected != null) mode.SelectedIndex = (int)settings.Mode(selected);
    }

    void ShowRule(DiagnosticRule rule)
    {
        selected = null;
        defaults.Enabled = mode.Enabled = rule != null;
        foreach (Control control in fields.Controls.Cast<Control>().ToArray()) control.Dispose();
        fields.RowStyles.Clear();
        fields.RowCount = 0;
        if (rule == null) { description.Text = ""; return; }
        string explanation = "";
        try { explanation = rule.LocalExplanation ?? BslLanguageClient.ReadExplanation(runtime, rule.Code); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        description.Text = rule.Code + Environment.NewLine + explanation;
        mode.SelectedIndex = (int)settings.Mode(rule);
        selected = rule;
        fields.ColumnStyles.Clear();
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
        foreach (var parameter in rule.Parameters)
        {
            string name = parameter.Key;
            var definition = parameter.Value;
            Dictionary<string, string> stored;
            string value;
            if (!inputs.TryGetValue(rule, out stored) || !stored.TryGetValue(name, out value))
                value = Convert.ToString(settings.Parameter(rule, name), CultureInfo.InvariantCulture);
            var label = new Label { Text = definition.Label, Dock = DockStyle.Fill, AutoSize = true, TextAlign = ContentAlignment.MiddleLeft };
            int index = fields.RowCount++;
            fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            fields.Controls.Add(label, 0, index);
            if (definition.Kind == "boolean")
            {
                var check = new CheckBox { Checked = bool.Parse(value), AutoSize = true, Anchor = AnchorStyles.Left, AccessibleName = definition.Label };
                check.CheckedChanged += (sender, args) => SetInput(rule, name, check.Checked.ToString());
                ReviewTheme.Current.Apply(check);
                fields.Controls.Add(check, 1, index);
            }
            else
            {
                var input = new TextBox { Text = value, Dock = DockStyle.Fill, AccessibleName = definition.Label };
                input.TextChanged += (sender, args) => SetInput(rule, name, input.Text);
                fields.Controls.Add(input, 1, index);
            }
        }
    }

    void SetInput(DiagnosticRule rule, string name, string text)
    {
        Dictionary<string, string> stored;
        if (!inputs.TryGetValue(rule, out stored))
        {
            stored = new Dictionary<string, string>();
            inputs.Add(rule, stored);
        }
        stored[name] = text;
    }

    void SaveSettings()
    {
        foreach (var rule in inputs)
        foreach (var parameter in rule.Value)
        {
            object value;
            if (!rule.Key.TryParse(parameter.Key, parameter.Value, out value))
            {
                MessageBox.Show(this, "Проверьте значение параметра «" + rule.Key.Parameters[parameter.Key].Label +
                    "» (" + rule.Key.Code + "). Для дробных значений используйте точку.",
                    "Настройка замечаний", MessageBoxButtons.OK, MessageBoxIcon.Information);
                groups.SelectedIndex = 0;
                search.Text = rule.Key.Code;
                Populate(rule.Key);
                return;
            }
            settings.SetParameter(rule.Key, parameter.Key, value);
        }
        try { settings.Save(DiagnosticSettings.SettingsPath); }
        catch (IOException) { ShowSaveError(); return; }
        catch (UnauthorizedAccessException) { ShowSaveError(); return; }
        DialogResult = DialogResult.OK;
    }

    internal DiagnosticSettings SavedSettings { get { return settings; } }

    void ShowSaveError()
    {
        MessageBox.Show(this, "Не удалось сохранить настройки замечаний.", "Настройка замечаний",
            MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
