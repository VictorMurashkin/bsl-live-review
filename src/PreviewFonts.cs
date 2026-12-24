using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using System.Windows.Forms;

enum FontRole
{
    TooltipTitle,
    TooltipText,
    PanelLabels,
    FormattingCode,
    ModuleStructure,
    RemarksTable,
    RemarkDescription
}

sealed class PreviewFont
{
    public string Family { get; set; }
    public float Size { get; set; }
    public FontStyle? Style { get; set; }
}

sealed class PreviewFonts
{
    internal const int MinSize = 6, MaxSize = 48;
    internal static readonly FontStyle[] Styles = { FontStyle.Regular, FontStyle.Bold, FontStyle.Italic,
        FontStyle.Bold | FontStyle.Italic, FontStyle.Underline, FontStyle.Strikeout };
    internal static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BSL Live Review", "preview-fonts.json");

    static readonly FontRole[] roles = (FontRole[])Enum.GetValues(typeof(FontRole));
    readonly Dictionary<string, PreviewFont> fonts = new Dictionary<string, PreviewFont>(StringComparer.Ordinal);

    internal PreviewFonts()
    {
        var standard = Control.DefaultFont;
        foreach (var role in roles) Set(role, standard.Name, standard.SizeInPoints);
        Set(FontRole.TooltipTitle, "Segoe UI", 10, FontStyle.Bold);
        Set(FontRole.TooltipText, "Segoe UI", 9);
        using (var monospace = FontFamily.GenericMonospace)
            Set(FontRole.FormattingCode, monospace.Name, 10);
    }

    internal PreviewFont this[FontRole role] { get { return fonts[role.ToString()]; } }

    internal void Set(FontRole role, string family, float size, FontStyle style = FontStyle.Regular)
    {
        if (string.IsNullOrWhiteSpace(family) || !(size >= MinSize && size <= MaxSize)) return;
        if (Array.IndexOf(Styles, style) < 0) return;
        fonts[role.ToString()] = new PreviewFont { Family = family, Size = size, Style = style };
    }

    internal Font Create(FontRole role)
    {
        var choice = this[role];
        var style = choice.Style.GetValueOrDefault();
        try { return new Font(choice.Family, choice.Size, style, GraphicsUnit.Point); }
        catch (ArgumentException)
        {
            return new Font(Control.DefaultFont.FontFamily, choice.Size, style, GraphicsUnit.Point);
        }
    }

    internal Font Apply(FontRole role, Font current, Action<Font> assign)
    {
        var next = Create(role);
        // WinForms can keep the existing Font instance when its value is unchanged.
        if (next.Equals(current))
        {
            next.Dispose();
            return current;
        }
        assign(next);
        if (current != null) current.Dispose();
        return next;
    }

    internal static PreviewFonts Load(string path)
    {
        var result = new PreviewFonts();
        try
        {
            var saved = new JavaScriptSerializer().Deserialize<Dictionary<string, PreviewFont>>(File.ReadAllText(path));
            if (saved != null)
            {
                foreach (var role in roles)
                {
                    PreviewFont choice;
                    if (saved.TryGetValue(role.ToString(), out choice) && choice != null)
                    {
                        var style = choice.Style.GetValueOrDefault(result[role].Style.GetValueOrDefault());
                        result.Set(role, choice.Family, choice.Size, Array.IndexOf(Styles, style) >= 0
                            ? style : result[role].Style.GetValueOrDefault());
                    }
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        return result;
    }

    internal void Save(string path)
    {
        string directory = Path.GetDirectoryName(path);
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(fonts));
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }
}

sealed class FontSettingsDialog : ReviewForm
{
    static readonly string[] styleLabels = { "Обычный", "Полужирный", "Курсив", "Полужирный курсив", "Подчёркнутый", "Зачёркнутый" };
    readonly ComboBox[] families;
    readonly ComboBox[] variants;
    readonly NumericUpDown[] sizes;

    internal FontSettingsDialog(PreviewFonts fonts)
    {
        Text = "Настройка шрифтов — BSL Live Review";
        ClientSize = new Size(805, 345);
        MinimumSize = new Size(735, 375);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        Padding = new Padding(12);

        var labels = new[] {
            "Заголовок подсказки диагностики",
            "Текст подсказки диагностики",
            "Служебные надписи в помощнике",
            "Код в предпросмотре форматирования",
            "Структура модуля",
            "Таблица замечаний",
            "Описание замечания"
        };
        var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = labels.Length + 2,
            Padding = new Padding(3, 3, 3, 0) };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 158));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 75));
        for (int row = 0; row <= labels.Length; row++)
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        table.Controls.Add(new Label { Text = "Элемент", AutoSize = true }, 0, 0);
        table.Controls.Add(new Label { Text = "Шрифт", AutoSize = true }, 1, 0);
        table.Controls.Add(new Label { Text = "Начертание", AutoSize = true }, 2, 0);
        table.Controls.Add(new Label { Text = "Размер, пт", AutoSize = true }, 3, 0);
        string[] names;
        using (var installed = new InstalledFontCollection())
        {
            var available = installed.Families;
            try { names = available.Select(family => family.Name).OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToArray(); }
            finally { foreach (var family in available) family.Dispose(); }
        }

        families = new ComboBox[labels.Length];
        variants = new ComboBox[labels.Length];
        sizes = new NumericUpDown[labels.Length];
        for (int i = 0; i < labels.Length; i++)
        {
            table.Controls.Add(new Label { Text = labels[i], AutoSize = true, Anchor = AnchorStyles.Left }, 0, i + 1);
            var family = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top,
                AccessibleName = labels[i] + " — шрифт" };
            family.Items.AddRange(names);
            families[i] = family;
            table.Controls.Add(family, 1, i + 1);
            var variant = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top,
                AccessibleName = labels[i] + " — начертание" };
            variant.Items.AddRange(styleLabels);
            variants[i] = variant;
            table.Controls.Add(variant, 2, i + 1);
            var size = new NumericUpDown { Minimum = PreviewFonts.MinSize, Maximum = PreviewFonts.MaxSize,
                DecimalPlaces = 2, Increment = 0.5m, Dock = DockStyle.Top,
                AccessibleName = labels[i] + " — размер в пунктах" };
            sizes[i] = size;
            table.Controls.Add(size, 3, i + 1);
        }
        ShowFonts(fonts);
        var save = new Button { Text = "Сохранить", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, AutoSize = true };
        var reset = new Button { Text = "По умолчанию", AutoSize = true };
        reset.Click += (sender, args) => ShowFonts(new PreviewFonts());
        foreach (Control control in table.Controls)
            control.Margin = new Padding(5, 3, 5, 3);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(3) };
        actions.Controls.Add(cancel);
        actions.Controls.Add(save);
        actions.Controls.Add(reset);
        foreach (Control control in actions.Controls)
            control.Margin = new Padding(3, 2, 5, 2);
        Controls.Add(table);
        Controls.Add(actions);
        AcceptButton = save;
        CancelButton = cancel;
    }

    void ShowFonts(PreviewFonts fonts)
    {
        for (int i = 0; i < families.Length; i++)
        {
            var choice = fonts[(FontRole)i];
            var family = families[i];
            int selected = family.FindStringExact(choice.Family);
            family.SelectedIndex = selected < 0 ? family.Items.Add(choice.Family) : selected;
            variants[i].SelectedIndex = Array.IndexOf(PreviewFonts.Styles, choice.Style.GetValueOrDefault());
            sizes[i].Value = (decimal)choice.Size;
        }
    }

    internal PreviewFonts SelectedFonts()
    {
        var result = new PreviewFonts();
        for (int i = 0; i < families.Length; i++)
            result.Set((FontRole)i, (string)families[i].SelectedItem, (float)sizes[i].Value, PreviewFonts.Styles[variants[i].SelectedIndex]);
        return result;
    }
}
