using System;
using System.Collections.Generic;
using System.Globalization;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

static class BslPreviewColoring
{
    const int Plain = 1, Keyword = 2, Number = 3, String = 4, Date = 5;
    const int Identifier = 6, Operator = 7, Comment = 8, Directive = 9;

    static readonly Regex Tokens = new Regex(
        @"(?<comment>//[^\r\n]*)|(?<directive>#[^/\r\n]*(?:/(?!/)[^/\r\n]*)*|&[ \t]*[\p{L}\p{Nd}_]+)|" +
        @"(?<string>(?:""|(?m:^[ \t]*\|))(?:""""|[^""\r\n])*""?)|(?<date>'[^'\r\n]*'?)|" +
        @"(?<number>[0-9]+(?:\.[0-9]*)?)|" +
        @"(?<word>[\p{L}_][\p{L}\p{Nd}\p{Mn}_]*)|(?<op>[\[\]().:;,+*/%?=<>-])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    static readonly HashSet<string> Keywords = new HashSet<string>((
        "Процедура Функция КонецПроцедуры КонецФункции Экспорт Знач Если Тогда ИначеЕсли Иначе КонецЕсли " +
        "Пока Цикл КонецЦикла Для Каждого Из По Попытка Исключение КонецПопытки Возврат Продолжить " +
        "ВызватьИсключение Перем Не Или И Новый Перейти Прервать Выполнить ДобавитьОбработчик " +
        "УдалитьОбработчик Асинх Ждать Истина Ложь Неопределено " +
        "Procedure Function EndProcedure EndFunction Export Val If Then ElsIf Else EndIf While Do EndDo " +
        "For Each In To Try Except EndTry Return Continue Raise Var Not Or And New Goto Break Execute " +
        "AddHandler RemoveHandler Async Await True False Undefined Null").Split(' '), StringComparer.OrdinalIgnoreCase);

    static readonly HashSet<string> QueryKeywords = new HashSet<string>((
        "ВЫБРАТЬ РАЗРЕШЕННЫЕ РАЗЛИЧНЫЕ ПЕРВЫЕ КАК ПОМЕСТИТЬ ИЗ ГДЕ И ИЛИ НЕ В МЕЖДУ ПОДОБНО ЕСТЬ " +
        "ЛЕВОЕ ПРАВОЕ ВНУТРЕННЕЕ ПОЛНОЕ ВНЕШНЕЕ СОЕДИНЕНИЕ ПО СГРУППИРОВАТЬ ИМЕЮЩИЕ ОБЪЕДИНИТЬ ВСЕ " +
        "УПОРЯДОЧИТЬ ВОЗР УБЫВ АВТОУПОРЯДОЧИВАНИЕ ИТОГИ ОБЩИЕ ИЕРАРХИЯ ИЕРАРХИИ ИНДЕКСИРОВАТЬ УНИЧТОЖИТЬ " +
        "ВЫБОР КОГДА ТОГДА ИНАЧЕ КОНЕЦ ССЫЛКА ДЛЯ ИЗМЕНЕНИЯ СУММА МАКСИМУМ МИНИМУМ СРЕДНЕЕ КОЛИЧЕСТВО " +
        "ЕСТЬNULL ВЫРАЗИТЬ ЗНАЧЕНИЕ ТИП ТИПЗНАЧЕНИЯ ДАТАВРЕМЯ НЕОПРЕДЕЛЕНО " +
        "SELECT ALLOWED DISTINCT TOP AS INTO FROM WHERE AND OR NOT IN BETWEEN LIKE IS LEFT RIGHT INNER FULL OUTER " +
        "JOIN ON GROUP BY HAVING UNION ALL ORDER ASC DESC AUTOORDER TOTALS OVERALL HIERARCHY INDEX DROP CASE WHEN " +
        "THEN ELSE END REFS FOR UPDATE SUM MAX MIN AVG COUNT ISNULL CAST VALUE TYPE VALUETYPE DATETIME UNDEFINED")
        .Split(' '), StringComparer.OrdinalIgnoreCase);

    internal static string ToRtf(string code, Font font, BslPreviewPalette palette, bool[] changes = null, bool after = false, bool[] chars = null, bool[] opposite = null, bool query = false)
    {
        code = code.Replace("\r\n", "\n").Replace('\r', '\n');
        var rtf = new StringBuilder(code.Length + 160);
        rtf.Append(@"{\rtf1\ansi\uc1\deff0{\fonttbl{\f0\fmodern ");
        AppendText(rtf, font.Name, 0, font.Name.Length);
        rtf.Append(@";}}").Append(palette.ColorTable).Append(@"\pard\f0\fs").Append((int)Math.Round(font.SizeInPoints * 2));
        if (font.Bold) rtf.Append(@"\b");
        if (font.Italic) rtf.Append(@"\i");
        if (font.Underline) rtf.Append(@"\ul");
        if (font.Strikeout) rtf.Append(@"\strike");
        rtf.Append(@"\cf1 ");

        int cursor = 0, currentColor = Plain, line = 0;
        int highlight = after ? 11 : 10;
        bool member = false;
        foreach (Match token in Tokens.Matches(code))
        {
            if (token.Index > cursor)
                AppendRun(rtf, code, cursor, token.Index - cursor, Plain, ref currentColor, changes, highlight, chars, opposite, ref line);

            int color = Plain;
            if (token.Groups["comment"].Success) color = Comment;
            else if (token.Groups["directive"].Success) color = code[token.Index] == '#' ? 15 : Directive;
            else if (token.Groups["number"].Success) color = Number;
            else if (token.Groups["string"].Success) color = String;
            else if (token.Groups["date"].Success) color = Date;
            else if (token.Groups["op"].Success) color = Operator;
            else if (token.Groups["word"].Success)
            {
                string word = token.Value;
                if (member) color = Identifier;
                else if (word.Equals("Null", StringComparison.OrdinalIgnoreCase)) color = 17;
                else if (word.Equals("Истина", StringComparison.OrdinalIgnoreCase) || word.Equals("Ложь", StringComparison.OrdinalIgnoreCase) ||
                    word.Equals("True", StringComparison.OrdinalIgnoreCase) || word.Equals("False", StringComparison.OrdinalIgnoreCase)) color = 16;
                else color = (query ? QueryKeywords : Keywords).Contains(word) ? Keyword : Identifier;
            }

            AppendRun(rtf, code, token.Index, token.Length, color, ref currentColor, changes, highlight, chars, opposite, ref line);
            cursor = token.Index + token.Length;
            if (color != Comment) member = color == Operator && code[token.Index] == '.';
        }

        AppendRun(rtf, code, cursor, code.Length - cursor, Plain, ref currentColor, changes, highlight, chars, opposite, ref line);
        return rtf.Append('}').ToString();
    }

    static void AppendRun(StringBuilder rtf, string code, int start, int length, int color, ref int currentColor,
        bool[] changes, int highlight, bool[] chars, bool[] opposite, ref int line)
    {
        if (length == 0) return;
        if (color != currentColor)
        {
            rtf.Append(@"\cf").Append(color).Append(' ');
            currentColor = color;
        }
        int end = start + length;
        while (start < end)
        {
            int background = opposite != null && opposite[line] ? 14 : highlight;
            if (changes != null && (start == 0 || code[start - 1] == '\n'))
                rtf.Append(@"\highlight").Append(changes[line] ? background : 0).Append(' ');
            int newline = code.IndexOf('\n', start, end - start);
            int stop = newline < 0 ? end : newline + 1;
            if (chars == null || !changes[line]) AppendText(rtf, code, start, stop - start);
            else
            {
                int pos = start;
                while (pos < stop)
                {
                    int limit = pos + 1;
                    while (limit < stop && chars[limit] == chars[pos]) limit++;
                    if (chars[pos]) rtf.Append(@"\highlight").Append(highlight + 2).Append(' ');
                    AppendText(rtf, code, pos, limit - pos);
                    if (chars[pos]) rtf.Append(@"\highlight").Append(background).Append(' ');
                    pos = limit;
                }
            }
            if (newline >= 0) line++;
            start = stop;
        }
    }

    static void AppendText(StringBuilder rtf, string text, int start, int length)
    {
        int end = start + length;
        for (int i = start; i < end; i++)
        {
            char ch = text[i];
            switch (ch)
            {
                case '{': case '}': case '\\': rtf.Append('\\').Append(ch); break;
                case '\n': rtf.Append(@"\par "); break;
                case '\t': rtf.Append(@"\tab "); break;
                default:
                    if (ch >= 32 && ch < 127) rtf.Append(ch);
                    else rtf.Append(@"\u").Append(((short)ch).ToString(CultureInfo.InvariantCulture)).Append('?');
                    break;
            }
        }
    }
}


sealed class BslPreviewPalette
{
    internal static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BSL Live Review", "preview-palette.txt");

    // The article lists the same foreground colors for its light and dark themes.
    static readonly int[] solarized = { 0x899A33, 0xD24C15, 0xB68900, 0x4CA49C, 0x859900,
        0x258BD3, 0xD42F33, 0x93A1A1, 0xD53584 };

    internal static readonly BslPreviewPalette[] Choices = {
        new BslPreviewPalette("classic", "Конфигуратор", 0xFFFFFF,
            new[] { 0x000000, 0xFF0000, 0x000000, 0x000000, 0x000000, 0x0000FF, 0xFF0000, 0x008000, 0x963200 }),
        new BslPreviewPalette("infostart-light", "светлая", 0xFFFBF0, solarized),
        new BslPreviewPalette("infostart-dark", "темная", 0x002B36, solarized),
        // Unica Designer: foreground, keywords, numbers, strings, dates, identifiers,
        // operators, comments, directives, preprocessor, booleans, null.
        new BslPreviewPalette("configurator-dark", "Конфигуратор — тёмная", 0x1E1F22,
            new[] { 0xE3E5E8, 0xFF6B6B, 0xE3E5E8, 0xE3E5E8, 0xE3E5E8, 0x8AB4FF, 0xFF6B6B, 0x6CC070, 0xD9A066, 0xD9A066, 0xFF6B6B, 0xFF6B6B }),
        new BslPreviewPalette("vscode-light", "VS Code Light Modern", 0xFFFFFF,
            new[] { 0x3B3B3B, 0x0000FF, 0x098658, 0xA31515, 0x811F3F, 0x0451A5, 0x3B3B3B, 0x008000, 0x267F99, 0x267F99, 0x0000FF, 0x0000FF }),
        new BslPreviewPalette("vscode-dark", "VS Code Dark Modern", 0x1F1F1F,
            new[] { 0xCCCCCC, 0x569CD6, 0xB5CEA8, 0xCE9178, 0xD16969, 0x9CDCFE, 0xCCCCCC, 0x6A9955, 0x4EC9B0, 0x4EC9B0, 0x569CD6, 0x569CD6 }),
        new BslPreviewPalette("intellij-light", "IntelliJ Light", 0xFFFFFF,
            new[] { 0x080808, 0x0033B3, 0x1750EB, 0x067D17, 0x9E880D, 0x871094, 0x080808, 0x8C8C8C, 0x0033B3, 0x9E880D, 0x0033B3, 0x0033B3 }),
        new BslPreviewPalette("intellij-dark", "IntelliJ Darcula", 0x2B2B2B,
            new[] { 0xA9B7C6, 0xCC7832, 0x6897BB, 0x6A8759, 0xBBB529, 0x9876AA, 0xA9B7C6, 0x808080, 0xCC7832, 0xBBB529, 0xCC7832, 0xCC7832 }),
        new BslPreviewPalette("github-light", "GitHub Light", 0xFFFFFF,
            new[] { 0x1F2328, 0xCF222E, 0x0550AE, 0x0A3069, 0x116329, 0x0550AE, 0xCF222E, 0x6E7781, 0x0550AE, 0x953800, 0x0550AE, 0x0550AE }),
        new BslPreviewPalette("github-dark", "GitHub Dark", 0x0D1117,
            new[] { 0xE6EDF3, 0xFF7B72, 0x79C0FF, 0xA5D6FF, 0x7EE787, 0x79C0FF, 0xFF7B72, 0x8B949E, 0x79C0FF, 0xFFA657, 0x79C0FF, 0x79C0FF }),
        new BslPreviewPalette("solarized-light", "Solarized Light", 0xFDF6E3,
            new[] { 0x586E75, 0x829600, 0xD33682, 0x299D94, 0x6C71C4, 0x268BD2, 0x586E75, 0x93A1A1, 0xB28700, 0xB28700, 0xCB4B16, 0xCB4B16 }),
        new BslPreviewPalette("solarized-dark", "Solarized Dark", 0x002B36,
            new[] { 0x93A1A1, 0x859900, 0xD33682, 0x2AA198, 0x6C71C4, 0x268BD2, 0x93A1A1, 0x657B83, 0xB58900, 0xB58900, 0xCB4B16, 0xCB4B16 }),
        new BslPreviewPalette("gruvbox-light", "Gruvbox Light", 0xFBF1C7,
            new[] { 0x3C3836, 0x9D0006, 0x8F3F71, 0x79740E, 0xAF3A03, 0x076678, 0x3C3836, 0x928374, 0xB57614, 0xB57614, 0x8F3F71, 0x8F3F71 }),
        new BslPreviewPalette("gruvbox-dark", "Gruvbox Dark", 0x282828,
            new[] { 0xEBDBB2, 0xFB4934, 0xD3869B, 0xB8BB26, 0xFE8019, 0x83A598, 0xEBDBB2, 0x928374, 0xFABD2F, 0xFABD2F, 0xD3869B, 0xD3869B }),
        new BslPreviewPalette("one-light", "One Light", 0xFAFAFA,
            new[] { 0x383A42, 0xA626A4, 0x986801, 0x50A14F, 0x0184BC, 0xE45649, 0x383A42, 0xA0A1A7, 0xC18401, 0xC18401, 0x986801, 0x986801 }),
        new BslPreviewPalette("one-dark", "One Dark", 0x282C34,
            new[] { 0xABB2BF, 0xC678DD, 0xD19A66, 0x98C379, 0x56B6C2, 0xE06C75, 0xABB2BF, 0x7F848E, 0xE5C07B, 0xE5C07B, 0xD19A66, 0xD19A66 })
    };

    readonly string id;
    readonly string name;
    internal readonly Color Background;
    internal readonly string ColorTable;

    BslPreviewPalette(string id, string name, int background, int[] colors)
    {
        this.id = id;
        this.name = name;
        Background = Color.FromArgb(unchecked((int)0xFF000000) | background);
        var table = new StringBuilder(@"{\colortbl ;");
        bool dark = Background.GetBrightness() < 0.5f;
        foreach (int rgb in colors.Take(9).Concat(new[] { dark ? 0x503941 : 0xFFE5E2, dark ? 0x184838 : 0xDBF3DE, dark ? 0x793F53 : 0xFFBEB9, dark ? 0x206553 : 0x9EE4AD, dark ? 0x183E58 : 0xE1EFFF }).Concat(colors.Length == 9 ? new[] { colors[8], colors[1], colors[1] } : colors.Skip(9)))
            table.Append(@"\red").Append((rgb >> 16) & 255)
                .Append(@"\green").Append((rgb >> 8) & 255)
                .Append(@"\blue").Append(rgb & 255).Append(';');
        ColorTable = table.Append('}').ToString();
    }

    public override string ToString() { return name; }

    internal static BslPreviewPalette Load(string path)
    {
        try
        {
            string id = File.ReadAllText(path).Trim();
            return Choices.FirstOrDefault(palette => palette.id == id) ?? Choices[0];
        }
        catch (IOException) { return Choices[0]; }
        catch (UnauthorizedAccessException) { return Choices[0]; }
    }

    internal void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, id);
        }
        catch (IOException) { LivePreview.Log("Unable to save preview palette"); }
        catch (UnauthorizedAccessException) { LivePreview.Log("Unable to save preview palette"); }
    }
}
