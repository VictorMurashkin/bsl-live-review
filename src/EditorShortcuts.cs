using System;
using System.IO;
using System.Windows.Forms;

enum EditorCommand { Format, Signature, QueryParameters, Compare }

sealed class EditorShortcuts
{
    internal static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BSL Live Review", "shortcuts.txt");
    internal static volatile EditorShortcuts Current = Defaults();
    readonly string[] bindings;
    readonly int[] codes = new int[4];
    internal string this[EditorCommand command] { get { return codes[(int)command] == 0 ? "" : bindings[(int)command]; } }

    internal string SavedBinding(EditorCommand command)
    {
        string value = bindings[(int)command];
        if (value == "") return Defaults()[command];
        return value.StartsWith("-", StringComparison.Ordinal) ? value.Substring(1) : value;
    }

    internal static EditorShortcuts Defaults()
    {
        return new EditorShortcuts(new[] { "Alt+F", "Ctrl+Shift+A", "Ctrl+Shift+Q", "Ctrl+Shift+D" });
    }

    internal EditorShortcuts(string[] values)
    {
        if (values.Length != codes.Length) throw new ArgumentException("Неверное количество команд.");
        bindings = (string[])values.Clone();
        for (int i = 0; i < values.Length; i++)
        {
            string s = values[i];
            if (s == "") continue;
            bool disabled = s.StartsWith("-", StringComparison.Ordinal);
            if (disabled) s = s.Substring(1);
            bool alt = s.StartsWith("Alt+", StringComparison.Ordinal);
            string prefix = alt ? "Alt+" : "Ctrl+Shift+";
            if (s.Length != prefix.Length + 1 || !s.StartsWith(prefix, StringComparison.Ordinal) ||
                "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789".IndexOf(s[prefix.Length]) < 0)
                throw new ArgumentException("Недопустимое сочетание клавиш.");
            if (disabled) continue;
            int code = s[prefix.Length] + (alt ? 256 : 0);
            if (Array.IndexOf(codes, code) >= 0)
                throw new ArgumentException("Сочетание " + s + " назначено двум командам. Выберите другое.");
            codes[i] = code;
        }
    }

    internal EditorCommand? Match(int key, bool alt, bool control, bool shift, bool windows)
    {
        if (windows || key <= 0 || key > 255 || (alt ? control || shift : !control || !shift)) return null;
        int index = Array.IndexOf(codes, key + (alt ? 256 : 0));
        return index < 0 ? (EditorCommand?)null : (EditorCommand)index;
    }

    internal static EditorShortcuts Load(string path)
    {
        try { return new EditorShortcuts(File.ReadAllLines(path)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        return Defaults();
    }

    internal void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllLines(temp, bindings);
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

sealed class ShortcutDialog : ReviewForm
{
    readonly CheckBox[] enabledCommands = new CheckBox[4];
    readonly ComboBox[] modifiers = new ComboBox[4], letters = new ComboBox[4];

    internal ShortcutDialog()
    {
        Text = "Горячие клавиши — BSL Live Review";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = MinimizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        var table = new TableLayoutPanel { AutoSize = true, ColumnCount = 3, Padding = new Padding(12), Dock = DockStyle.Fill };
        Controls.Add(table);
        var hint = new Label { Text = "Сочетания работают только в редакторе модуля Конфигуратора.",
            AutoSize = true, Margin = new Padding(4, 3, 4, 12) };
        table.Controls.Add(hint, 0, 0);
        table.SetColumnSpan(hint, 3);
        string[] names = { "Форматировать выделение", "Показать параметры вызова",
            "Добавить параметры запроса", "Сравнить с исходным состоянием" };
        for (int i = 0; i < names.Length; i++)
        {
            var mod = modifiers[i] = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 };
            mod.Items.AddRange(new[] { "Alt", "Ctrl+Shift" });
            var key = letters[i] = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 58 };
            foreach (char c in "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789") key.Items.Add(c.ToString());
            var check = enabledCommands[i] = new CheckBox {
                Text = names[i], Anchor = AnchorStyles.Left, AutoSize = true, Checked = true
            };
            check.CheckedChanged += (s,e) => mod.Enabled = key.Enabled = check.Checked;
            table.Controls.Add(check, 0, i+1);
            table.Controls.Add(mod, 1, i+1);
            table.Controls.Add(key, 2, i+1);
        }
        var bar = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right, Margin = new Padding(0,12,0,0) };
        var reset = new Button { Text = "По умолчанию", AutoSize = true };
        var save = new Button { Text = "Сохранить", AutoSize = true };
        var cancel = new Button { Text = "Отмена", AutoSize = true, DialogResult = DialogResult.Cancel };
        reset.Click += (s,e) => Fill(EditorShortcuts.Defaults());
        save.Click += (s,e) => Apply();
        bar.Controls.AddRange(new Control[] { reset, save, cancel });
        table.Controls.Add(bar, 0, 5);
        table.SetColumnSpan(bar, 3);
        AcceptButton = save;
        CancelButton = cancel;
        Fill(EditorShortcuts.Current);
    }

    void Fill(EditorShortcuts settings)
    {
        for (int i = 0; i < modifiers.Length; i++)
        {
            var command = (EditorCommand)i;
            string s = settings.SavedBinding(command);
            enabledCommands[i].Checked = settings[command] != "";
            modifiers[i].SelectedIndex = s.StartsWith("Alt+", StringComparison.Ordinal) ? 0 : 1;
            letters[i].SelectedItem = s.Substring(s.Length - 1);
        }
    }

    void Apply()
    {
        var values = new string[modifiers.Length];
        for (int i = 0; i < values.Length; i++)
            values[i] = (enabledCommands[i].Checked ? "" : "-") + modifiers[i].Text + "+" + letters[i].Text;
        try
        {
            var settings = new EditorShortcuts(values);
            settings.Save(EditorShortcuts.SettingsPath);
            EditorShortcuts.Current = settings;
            DialogResult = DialogResult.OK;
        }
        catch (Exception e)
        {
            if (!(e is ArgumentException || e is IOException || e is UnauthorizedAccessException)) throw;
            MessageBox.Show(this, e.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
