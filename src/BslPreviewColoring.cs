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

    internal static string ToRtf(string code, Font font, BslPreviewPalette palette, bool[] changes = null, bool after = false, bool[] chars = null, bool[] opposite = null)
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
            else if (token.Groups["directive"].Success) color = Directive;
            else if (token.Groups["number"].Success) color = Number;
            else if (token.Groups["string"].Success) color = String;
            else if (token.Groups["date"].Success) color = Date;
            else if (token.Groups["op"].Success) color = Operator;
            else if (token.Groups["word"].Success)
                color = !member && Keywords.Contains(token.Value) ? Keyword : Identifier;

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
        new BslPreviewPalette("infostart-dark", "темная", 0x002B36, solarized)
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
        foreach (int rgb in colors.Concat(new[] { dark ? 0x503941 : 0xFFE5E2, dark ? 0x184838 : 0xDBF3DE, dark ? 0x793F53 : 0xFFBEB9, dark ? 0x206553 : 0x9EE4AD, dark ? 0x183E58 : 0xE1EFFF }))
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
