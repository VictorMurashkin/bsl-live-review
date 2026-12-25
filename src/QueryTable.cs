using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

// Structural navigation only. Unknown sources may come from a shared table manager.
internal sealed class QueryTable
{
    internal string Name, Fields, Indexes, Sources;
    internal Span Created, Dropped;
    internal readonly List<Span> Uses = new List<Span>();

    // These spans participate in hit testing only, never in the diagnostics list.
    internal static Diagnostic[] Hints(string source, ModuleAnalysis cache = null)
    {
        if (source.IndexOf("ПОМЕСТИТЬ", StringComparison.OrdinalIgnoreCase) < 0 &&
            source.IndexOf("INTO", StringComparison.OrdinalIgnoreCase) < 0) return new Diagnostic[0];
        var hints = new List<Diagnostic>();
        foreach (var query in (cache ?? new ModuleAnalysis(source)).Queries)
        foreach (var table in query.Tables)
        {
            if (table.Fields.Length == 0) continue;
            string fields = "Поля: " + table.Fields;
            foreach (var location in new[] { table.Created, table.Dropped }.Concat(table.Uses))
                if (location != null) hints.Add(new Diagnostic { HoverOnly = true, code = "QueryTableFields",
                    message = "Временная таблица " + table.Name, explanation = fields, range = location });
        }
        return hints.ToArray();
    }

    static readonly Regex Tokens = new Regex(@"//[^\n]*|""(?:""""|[^""])*""|[\p{L}_][\p{L}\p{M}\p{Nd}_]*|\S");
    sealed class Token
    {
        internal string Text, Key;
        internal int Offset, Depth;
    }

    internal static List<QueryTable> Analyze(string text, string raw, int offset, int[] lines)
    {
        var result = new List<QueryTable>();
        var active = new Dictionary<string, QueryTable>(StringComparer.OrdinalIgnoreCase);
        var part = new List<Token>();
        int depth = 0, i = 0, p = 1;
        // Map decoded characters back to the BSL literal (quotes, LF/CRLF, indentation and |).
        foreach (Match m in Tokens.Matches(text))
        {
            if (m.Value.StartsWith("//", StringComparison.Ordinal)) continue;
            while (i < m.Index)
            {
                char c = text[i++];
                if (c == '\r') continue;
                if (c == '\n') p = raw.IndexOf('|', p) + 1;
                else p += c == '"' ? 2 : 1;
            }
            if (m.Value == ";" && depth == 0)
            {
                Read(part, active, result, lines);
                part.Clear();
                continue;
            }
            if (m.Value == ")") depth--;
            if (depth < 0) break;
            part.Add(new Token { Text = m.Value, Key = m.Value.ToUpperInvariant(), Offset = offset + p, Depth = depth });
            if (m.Value == "(") depth++;
        }
        if (depth == 0) Read(part, active, result, lines);
        return result;
    }

    static Span Location(Token t, int[] lines)
    {
        return new Span { start = ModuleText.PositionAt(lines, t.Offset),
            end = ModuleText.PositionAt(lines, t.Offset + t.Text.Length) };
    }

    static bool Word(Token t) { return char.IsLetter(t.Text[0]) || t.Text[0] == '_'; }

    static void Read(List<Token> a, Dictionary<string, QueryTable> active, List<QueryTable> result, int[] lines)
    {
        if (a.Count < 2) return;
        QueryTable table;
        if (a[0].Key == "УНИЧТОЖИТЬ" || a[0].Key == "DROP")
        {
            if (active.TryGetValue(a[1].Text, out table)) table.Dropped = Location(a[1], lines);
            active.Remove(a[1].Text);
            return;
        }
        var sources = new List<string>();
        var indexes = new List<string>();
        var fields = new List<string>();
        var from = new HashSet<int>();
        Token target = null;
        int field = 1;
        bool indexing = false;
        for (int i = 1; i < a.Count; i++)
        {
            var t = a[i];
            int d = t.Depth;
            string k = t.Key;
            if (k == ")") from.Remove(d + 1);
            if (d == 0 && target == null && !from.Contains(0) && (k == "," || k == "ПОМЕСТИТЬ" || k == "INTO"))
            {
                if (i > field)
                {
                    var last = a[i - 1];
                    fields.Add(Word(last) || last.Key == "*" ? last.Text : "выражение без имени");
                }
                field = i + 1;
                if (k != "," && i + 1 < a.Count && Word(a[i + 1])) target = a[++i];
                continue;
            }
            if (d == 0 && (k == "ИНДЕКСИРОВАТЬ" || k == "INDEX")) { indexing = true; from.Clear(); continue; }
            if (indexing)
            {
                if (Word(t) && k != "ПО" && k != "BY" && k != "НАБОРАМ" && k != "SETS" &&
                    k != "УНИКАЛЬНО" && k != "UNIQUE") indexes.Add(t.Text);
                continue;
            }
            if (k == "ГДЕ" || k == "WHERE" || k == "СГРУППИРОВАТЬ" || k == "GROUP" ||
                k == "ИМЕЮЩИЕ" || k == "HAVING" || k == "ОБЪЕДИНИТЬ" || k == "UNION" ||
                k == "УПОРЯДОЧИТЬ" || k == "ORDER" || k == "ИТОГИ" || k == "TOTALS") from.Remove(d);
            if (k == "ИЗ" || k == "FROM") from.Add(d);
            else if (k != "СОЕДИНЕНИЕ" && k != "JOIN" && !(k == "," && from.Contains(d))) continue;
            if (i + 1 >= a.Count || !Word(a[i + 1])) continue;
            Token source = a[++i];
            string path = source.Text;
            while (i + 2 < a.Count && a[i + 1].Key == "." && Word(a[i + 2]))
            {
                i += 2;
                path += "." + a[i].Text;
            }
            sources.Add(path);
            if (active.TryGetValue(path, out table)) table.Uses.Add(Location(source, lines));
        }
        if (target == null) return;
        table = new QueryTable { Name = target.Text, Created = Location(target, lines),
            Fields = string.Join(", ", fields), Indexes = string.Join(", ", indexes),
            Sources = string.Join(", ", sources.Distinct(StringComparer.OrdinalIgnoreCase)) };
        active[target.Text] = table;
        result.Add(table);
    }
}
