using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// Work only on a literal assignment under the caret. The two string layers
// (BSL and query language) have independent quoting and comments.
static class QueryParameters
{
    static bool Is(string value, params string[] choices)
    {
        return choices.Contains(value, StringComparer.OrdinalIgnoreCase);
    }

    static readonly Regex Identifier = new Regex(@"^[\p{L}_][\p{L}\p{M}\p{Nd}_]*$");

    static IEnumerable<string> Names(string literal)
    {
        string query = literal.Substring(1, literal.Length - 2).Replace("\"\"", "\"");
        query = Regex.Replace(query, @"\r?\n[ \t]*\|", "\n");
        bool quoted = false;
        for (int i = 0; i < query.Length; i++)
        {
            if (query[i] == '"') { quoted = !quoted; continue; }
            if (quoted) continue;
            if (query[i] == '/' && i + 1 < query.Length && query[i + 1] == '/')
            {
                i = query.IndexOf('\n', i);
                if (i < 0) yield break;
                continue;
            }
            if (query[i] != '&') continue;
            int start = ++i;
            while (i < query.Length && (char.IsLetterOrDigit(query[i]) || query[i] == '_')) i++;
            string name = query.Substring(start, i - start);
            if (!Identifier.IsMatch(name)) throw new InvalidOperationException("Проверьте имя параметра после &.");
            yield return name;
            i--;
        }
        if (quoted) throw new InvalidOperationException("В тексте запроса не закрыта строка.");
    }

    static bool Boundary(string token)
    {
        return Is(token, "Процедура", "КонецПроцедуры", "Функция", "КонецФункции",
            "Procedure", "EndProcedure", "Function", "EndFunction");
    }

    static bool NewQuery(Match[] tokens, int i)
    {
        return i + 3 < tokens.Length && tokens[i + 1].Value == "=" &&
            Is(tokens[i + 2].Value, "Новый", "New") && Is(tokens[i + 3].Value, "Запрос", "Query");
    }

    internal static ModuleEditOption Suggest(ModuleSelection selection)
    {
        var source = selection.Source;
        var lines = ModuleText.LineOffsets(source);
        int caret = ModuleText.Offset(lines, source, selection.Range.start);
        var tokens = ModuleText.FormattingTokens.Matches(source).Cast<Match>()
            .Where(m => !m.Value.StartsWith("//", StringComparison.Ordinal)).ToArray();
        for (int i = 0; i + 5 < tokens.Length && tokens[i].Index <= caret; i++)
        {
            var literal = tokens[i + 4];
            if (tokens[i + 1].Value != "." || !Is(tokens[i + 2].Value, "Текст", "Text") ||
                tokens[i + 3].Value != "=" || literal.Value[0] != '"' || literal.Value.Length < 2 ||
                !literal.Value.EndsWith("\"", StringComparison.Ordinal) || tokens[i + 5].Value != ";" ||
                tokens[i + 5].Index + 1 < caret) continue;

            string variable = tokens[i].Value;
            int start = source.LastIndexOf('\n', tokens[i].Index) + 1;
            string indent = source.Substring(start, tokens[i].Index - start);
            if (!Identifier.IsMatch(variable) || indent.Trim().Length != 0) break;
            int end = source.IndexOf('\n', tokens[i + 5].Index);
            if (end < 0) end = source.Length;
            if (end > 0 && source[end - 1] == '\r') end--;
            string tail = source.Substring(tokens[i + 5].Index + 1, end - tokens[i + 5].Index - 1).Trim();
            if (tail.Length != 0 && !tail.StartsWith("//", StringComparison.Ordinal)) break;

            int first = i;
            while (first > 0 && !Boundary(tokens[first - 1].Value))
            {
                first--;
                if (Is(tokens[first].Value, variable) && NewQuery(tokens, first)) { first++; break; }
            }
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int j = first; j < tokens.Length; j++)
            {
                if (Boundary(tokens[j].Value)) break;
                if (j == i || !Is(tokens[j].Value, variable)) continue;
                if (j > i && NewQuery(tokens, j)) break;
                if (j > 0 && tokens[j - 1].Value == ".") continue;
                if (j + 2 >= tokens.Length || tokens[j + 1].Value != ".") continue;
                string member = tokens[j + 2].Value;
                if (Is(member, "Текст", "Text") && j + 3 < tokens.Length && tokens[j + 3].Value == "=")
                    throw new InvalidOperationException("У запроса несколько присваиваний текста. Проверьте параметры вручную.");
                if (!Is(member, "УстановитьПараметр", "SetParameter")) continue;
                if (j + 5 >= tokens.Length || tokens[j + 3].Value != "(" || tokens[j + 5].Value != "," ||
                    !Regex.IsMatch(tokens[j + 4].Value, "^\"[\\p{L}_][\\p{L}\\p{M}\\p{Nd}_]*\"$"))
                    throw new InvalidOperationException("Имя параметра вычисляется или вызов не завершён. Проверьте параметры вручную.");
                existing.Add(tokens[j + 4].Value.Trim('"'));
            }

            var calls = new StringBuilder();
            string method = Is(tokens[i + 2].Value, "Text") ? "SetParameter" : "УстановитьПараметр";
            foreach (string name in Names(literal.Value))
                if (existing.Add(name))
                    calls.Append('\n').Append(indent).Append(variable).Append('.').Append(method)
                        .Append("(\"").Append(name).Append("\", ").Append(name).Append(");");
            if (calls.Length == 0) return null;
            var point = ModuleText.PositionAt(lines, end);
            return new ModuleEditOption("Параметры запроса — проверьте значения во втором аргументе",
                new[] { new ModuleTextEdit { range = new Span { start = point, end = point }, newText = calls.ToString() } });
        }
        throw new InvalidOperationException("Поставьте каретку внутри Запрос.Текст = \"…\"; без склейки строк.");
    }
}
