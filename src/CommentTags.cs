using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using System.Windows.Forms;

sealed class CommentTag
{
    internal static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BSL Live Review", "comment-tags.json");
    public string Name { get; set; }
    public int Rgb { get; set; }
    public bool Enabled { get; set; }

    public CommentTag() { }
    internal CommentTag(string name, int rgb, bool enabled = true)
    {
        Name = name;
        Rgb = rgb;
        Enabled = enabled;
    }

    internal static CommentTag[] Defaults()
    {
        return new[] {
            new CommentTag("TODO", 0x1967AC), new CommentTag("FIXME", 0xBB3030),
            new CommentTag("BUG", 0xBB3030, false), new CommentTag("HACK", 0x934D0C, false),
            new CommentTag("XXX", 0x76409A, false), new CommentTag("ВАЖНО", 0xA73B15, false),
            new CommentTag("ВНИМАНИЕ", 0x934D0C, false), new CommentTag("ДОРАБОТАТЬ", 0x1967AC, false),
            new CommentTag("ИСПРАВИТЬ", 0xBB3030, false), new CommentTag("ВРЕМЕННО", 0x76409A, false),
            new CommentTag("ПРОВЕРИТЬ", 0x08715B, false)
        };
    }

    static void Validate(CommentTag[] tags)
    {
        if (tags == null) throw new ArgumentException("Не удалось прочитать список пометок.");
        var names = new HashSet<string>(StringComparer.InvariantCultureIgnoreCase);
        foreach (var tag in tags)
        {
            if (tag == null || string.IsNullOrWhiteSpace(tag.Name) || tag.Name.Any(char.IsControl) ||
                tag.Name.StartsWith("//") || tag.Rgb < 0 || tag.Rgb > 0xFFFFFF)
                throw new ArgumentException("Укажите название пометки без начальных //, например TODO.");
            if (!names.Add(tag.Name)) throw new ArgumentException("Пометка «" + tag.Name + "» уже есть в списке.");
        }
    }

    internal static CommentTag[] Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return Defaults();
            var tags = new JavaScriptSerializer().Deserialize<CommentTag[]>(File.ReadAllText(path));
            Validate(tags);
            return tags;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        return Defaults();
    }

    internal static void Save(string path, CommentTag[] tags)
    {
        Validate(tags);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(tags));
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }

    internal static Color Ink(Color background)
    {
        return 299 * background.R + 587 * background.G + 114 * background.B > 145000 ? Color.Black : Color.White;
    }
}

sealed class CommentTagsDialog : ReviewForm
{
    readonly DataGridView grid = new DataGridView {
        Dock = DockStyle.Fill, AutoGenerateColumns = false, RowHeadersVisible = false,
        AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
        BackgroundColor = SystemColors.Window, MultiSelect = false, BorderStyle = BorderStyle.FixedSingle,
        EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2
    };
    internal CommentTag[] Result;

    internal CommentTagsDialog(CommentTag[] tags, Font font, string path = null)
    {
        Text = "Настройка пометок — BSL Live Review";
        Font = font;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Padding = new Padding(10);
        MinimumSize = new Size(540, 360);
        Size = new Size(630, 510);
        grid.RowTemplate.Height = Math.Max(26, font.Height + 10);
        grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Вкл.", Width = 65 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Пометка", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        grid.Columns.Add(new DataGridViewButtonColumn { HeaderText = "Цвет", Width = 128, FlatStyle = FlatStyle.Flat });
        foreach (DataGridViewColumn column in grid.Columns) column.SortMode = DataGridViewColumnSortMode.NotSortable;
        grid.CellContentClick += (s,e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex != 2) return;
            var cell = grid.Rows[e.RowIndex].Cells[2];
            using (var picker = new ColorDialog { Color = cell.Style.BackColor, FullOpen = true })
                if (picker.ShowDialog(this) == DialogResult.OK) SetColor(cell, picker.Color);
        };
        var add = new Button { Text = "Добавить", AutoSize = true };
        var remove = new Button { Text = "Удалить", AutoSize = true };
        var reset = new Button { Text = "По умолчанию", AutoSize = true };
        var save = new Button { Text = "Сохранить", AutoSize = true };
        var cancel = new Button { Text = "Отмена", AutoSize = true, DialogResult = DialogResult.Cancel };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
        actions.Controls.AddRange(new Control[] { add, remove, reset, save, cancel });
        Controls.Add(grid);
        Controls.Add(actions);
        Controls.Add(new Label { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, 8),
            Text = "Введите название без //. Подходят и //TODO, и // TODO.\r\nДля выбора цвета нажмите на цветную ячейку." });
        CancelButton = cancel;
        add.Click += (s,e) =>
        {
            int row = AddTag(new CommentTag("", 0x1967AC));
            grid.CurrentCell = grid.Rows[row].Cells[1];
            grid.BeginEdit(true);
        };
        remove.Click += (s,e) => { if (grid.CurrentRow != null) grid.Rows.RemoveAt(grid.CurrentRow.Index); };
        reset.Click += (s,e) => { grid.Rows.Clear(); foreach (var tag in CommentTag.Defaults()) AddTag(tag); };
        save.Click += (s,e) =>
        {
            grid.EndEdit();
            var values = grid.Rows.Cast<DataGridViewRow>().Select(r => new CommentTag(
                Convert.ToString(r.Cells[1].Value).Trim(), r.Cells[2].Style.BackColor.ToArgb() & 0xFFFFFF,
                Convert.ToBoolean(r.Cells[0].Value))).ToArray();
            try { CommentTag.Save(path ?? CommentTag.SettingsPath, values); }
            catch (ArgumentException error) { MessageBox.Show(this, error.Message, Text); return; }
            catch (IOException) { SaveFailed(); return; }
            catch (UnauthorizedAccessException) { SaveFailed(); return; }
            Result = values;
            DialogResult = DialogResult.OK;
        };
        foreach (var tag in tags) AddTag(tag);
    }

    void SaveFailed()
    {
        MessageBox.Show(this, "Не удалось сохранить пометки. Проверьте доступ к папке настроек.", Text);
    }

    int AddTag(CommentTag tag)
    {
        int index = grid.Rows.Add(tag.Enabled, tag.Name, "");
        SetColor(grid.Rows[index].Cells[2], Color.FromArgb(tag.Rgb | unchecked((int)0xFF000000)));
        return index;
    }

    static void SetColor(DataGridViewCell cell, Color color)
    {
        cell.Style.BackColor = cell.Style.SelectionBackColor = color;
        cell.Style.ForeColor = cell.Style.SelectionForeColor = CommentTag.Ink(color);
        cell.Value = "#" + (color.ToArgb() & 0xFFFFFF).ToString("X6");
    }
}
