using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// BSL literals and the query inside them have independent quoting and comments.
static class QueryParameters
{
    static bool Is(string value, params string[] choices)
    {
        return choices.Contains(value, StringComparer.OrdinalIgnoreCase);
    }

    static readonly Regex Identifier = new Regex(@"^[\p{L}_][\p{L}\p{M}\p{Nd}_]*$");

    static IEnumerable<Tuple<string, int>> Parameters(string literal)
    {
        // Preserve offsets in the original literal for underlining &Name.
        string query = literal.Substring(1, literal.Length - 2);
        bool quoted = false;
        for (int i = 0; i < query.Length; i++)
        {
            if (query[i] == '"')
            {
                if (i + 1 >= query.Length || query[++i] != '"') throw new InvalidOperationException("Проверьте кавычки в запросе.");
                quoted = !quoted;
                continue;
            }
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
            yield return Tuple.Create(name, start);
            i--;
        }
        if (quoted) throw new InvalidOperationException("В тексте запроса не закрыта строка.");
    }

    static readonly HashSet<string> MethodBoundaries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "Процедура", "КонецПроцедуры", "Функция", "КонецФункции",
        "Procedure", "EndProcedure", "Function", "EndFunction" };

    static bool Boundary(string token) { return MethodBoundaries.Contains(token); }

    static bool Execution(Match[] tokens, int i)
    {
        return i + 4 < tokens.Length && tokens[i + 1].Value == "." &&
            Is(tokens[i + 2].Value, "Выполнить", "Execute", "ВыполнитьПакет", "ExecuteBatch") &&
            tokens[i + 3].Value == "(" && tokens[i + 4].Value == ")";
    }

    static bool NewQuery(Match[] tokens, int i)
    {
        return i + 3 < tokens.Length && tokens[i + 1].Value == "=" &&
            Is(tokens[i + 2].Value, "Новый", "New") && Is(tokens[i + 3].Value, "Запрос", "Query");
    }

    sealed class Query
    {
        internal Dictionary<string, int> Required;
        internal readonly List<Match> Calls = new List<Match>();
    }

    static readonly HashSet<string> ControlFlow = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "Если", "Тогда", "Иначе", "ИначеЕсли", "КонецЕсли", "Для", "Пока", "Цикл", "КонецЦикла",
        "Попытка", "Исключение", "КонецПопытки", "Перейти", "Возврат", "Выполнить", "Прервать", "Продолжить",
        "If", "Then", "Else", "ElsIf", "EndIf", "For", "While", "Do", "EndDo", "Try", "Except", "EndTry",
        "Goto", "Return", "Execute", "Break", "Continue", "#", "~" };

    static Diagnostic Remark(string code, string name, int[] lines, int at, int length)
    {
        var rule = DiagnosticRuleCatalog.LocalQueries[code];
        return new Diagnostic { code = code, source = "BSL Live Review", severity = 2,
            message = rule[0] + " «" + name + "».", explanation = rule[1],
            range = new Span { start = ModuleText.PositionAt(lines, at), end = ModuleText.PositionAt(lines, at + length) } };
    }

    static void Finish(Query query, int[] lines, List<Diagnostic> result)
    {
        if (query.Required == null) return;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in query.Calls)
        {
            string name = item.Value.Trim('"');
            if (!seen.Add(name)) result.Add(Remark("RepeatedQueryParameter", name, lines, item.Index + 1, name.Length));
            else if (!query.Required.ContainsKey(name)) result.Add(Remark("ExtraQueryParameter", name, lines, item.Index + 1, name.Length));
        }
        foreach (var pair in query.Required)
            if (!seen.Contains(pair.Key)) result.Add(Remark("MissingQueryParameter", pair.Key, lines, pair.Value, pair.Key.Length + 1));
    }

    static bool CompleteCall(Match[] tokens, int argument)
    {
        int depth = 1;
        for (int j = argument; j < tokens.Length && tokens[j].Value != ";"; j++)
        {
            if (tokens[j].Value == "(") depth++;
            if (depth == 1 && tokens[j].Value == ",") return false;
            if (tokens[j].Value == ")" && --depth == 0)
                return j > argument && j + 1 < tokens.Length && tokens[j + 1].Value == ";";
        }
        return false;
    }

    // Track only explicit constructors and straight-line uses. An unknown use can
    // mutate the query through an alias, so discard that instance instead of guessing.
    internal static List<Diagnostic> Check(string source, ModuleAnalysis cache = null)
    {
        var result = new List<Diagnostic>();
        if (source.IndexOf("Запрос", StringComparison.OrdinalIgnoreCase) < 0 &&
            source.IndexOf("Query", StringComparison.OrdinalIgnoreCase) < 0) return result;
        cache = cache ?? new ModuleAnalysis(source);
        var tokens = cache.Code;
        var active = new Dictionary<string, Query>(StringComparer.OrdinalIgnoreCase);
        var lines = cache.Lines;
        for (int i = 0; i < tokens.Length; i++)
        {
            if ((i & 255) == 0) cache.Token.ThrowIfCancellationRequested();
            string variable = tokens[i].Value;
            if (i > 0 && tokens[i - 1].Value == ".") continue;
            if (Boundary(variable))
            {
                foreach (var q in active.Values) Finish(q, lines, result);
                active.Clear();
                continue;
            }
            if (ControlFlow.Contains(variable))
            {
                if (Is(variable, "Возврат", "Return") && Execution(tokens, i + 1))
                {
                    Query returned;
                    if (active.TryGetValue(tokens[i + 1].Value, out returned)) Finish(returned, lines, result);
                }
                active.Clear();
                continue;
            }
            Query query;
            active.TryGetValue(variable, out query);
            if (i + 4 < tokens.Length && NewQuery(tokens, i) &&
                Identifier.IsMatch(variable) && (tokens[i + 4].Value == ";" ||
                (i + 6 < tokens.Length && tokens[i + 4].Value == "(" && tokens[i + 5].Value == ")" && tokens[i + 6].Value == ";")))
            {
                if (query != null) Finish(query, lines, result);
                active[variable] = new Query();
                i += 3;
                continue;
            }
            if (query == null) continue;
            string member = i + 3 < tokens.Length && tokens[i + 1].Value == "." ? tokens[i + 2].Value : "";
            if (Is(member, "Текст", "Text") && query.Required == null && i + 5 < tokens.Length &&
                tokens[i + 3].Value == "=" && tokens[i + 5].Value == ";")
            {
                var literal = tokens[i + 4];
                if (literal.Value.Length >= 2 && literal.Value[0] == '"' && literal.Value.Last() == '"')
                {
                    query.Required = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        foreach (var pair in Parameters(literal.Value))
                            if (!query.Required.ContainsKey(pair.Item1)) query.Required.Add(pair.Item1, literal.Index + pair.Item2);
                    }
                    catch (InvalidOperationException) { active.Remove(variable); }
                    i += 5;
                    continue;
                }
            }
            if (Is(member, "УстановитьПараметр", "SetParameter") && i + 6 < tokens.Length &&
                tokens[i + 3].Value == "(" && tokens[i + 5].Value == "," &&
                Regex.IsMatch(tokens[i + 4].Value, "^\"[\\p{L}_][\\p{L}\\p{M}\\p{Nd}_]*\"$") && CompleteCall(tokens, i + 6))
            {
                query.Calls.Add(tokens[i + 4]);
                continue;
            }
            if (Execution(tokens, i))
                Finish(query, lines, result);
            active.Remove(variable);
        }
        foreach (var q in active.Values) Finish(q, lines, result);
        return result;
    }

    internal sealed class Entry
    {
        internal string Variable, Text, Indent, Original;
        internal Span Range;
        internal List<QueryTable> Tables;
        internal string[] Required;
        internal readonly List<string> Supplied = new List<string>();

        public override string ToString()
        {
            return (Range.start.line + 1) + "   " + Variable + "   " + Text.TrimStart().Split('\r', '\n')[0];
        }

        internal ModuleEditOption Replace(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.IndexOf('\0') >= 0)
                throw new InvalidOperationException("Скопируйте текст запроса в буфер обмена.");
            string clean = value.Replace("\r\n", "\n").Replace('\r', '\n');
            string encoded = "\"" + clean.Replace("\"", "\"\"").Replace("\n", "\n" + Indent + "|") + "\"";
            // Enumerate to validate quoting, including strings containing ampersands.
            Parameters(encoded).ToArray();
            if (clean == Text.Replace("\r\n", "\n")) encoded = Original;
            return new ModuleEditOption("Заменить текст запроса " + Variable,
                new[] { new ModuleTextEdit { range = Range, newText = encoded } });
        }
    }

    internal static Entry[] Browse(string source, ModuleAnalysis cache = null)
    {
        var items = new List<Entry>();
        cache = cache ?? new ModuleAnalysis(source);
        var tokens = cache.Code;
        var lines = cache.Lines;
        var active = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            if ((i & 255) == 0) cache.Token.ThrowIfCancellationRequested();
            string name = tokens[i].Value;
            if (i > 0 && tokens[i - 1].Value == ".") continue;
            if (Boundary(name) || ControlFlow.Contains(name)) { active.Clear(); continue; }
            if (!Identifier.IsMatch(name)) continue;
            bool constructor = NewQuery(tokens, i);
            if (constructor || tokens[i + 1].Value == "=") active.Remove(name);
            string member = i + 3 < tokens.Length && tokens[i + 1].Value == "." ? tokens[i + 2].Value : "";
            if (Is(member, "УстановитьПараметр", "SetParameter"))
            {
                Entry item;
                if (active.TryGetValue(name, out item) && i + 6 < tokens.Length && tokens[i + 3].Value == "(" &&
                    tokens[i + 5].Value == "," && tokens[i + 4].Value.StartsWith("\"") &&
                    Identifier.IsMatch(tokens[i + 4].Value.Trim('"')) && CompleteCall(tokens, i + 6))
                    item.Supplied.Add(tokens[i + 4].Value.Trim('"'));
                continue;
            }
            if (!constructor && !(Is(member, "Текст", "Text") && tokens[i + 3].Value == "="))
            {
                if (Execution(tokens, i)) active.Remove(name);
                continue;
            }
            active.Remove(name);
            int j = i + (constructor ? 5 : 4);
            if (j + 1 >= tokens.Length || (constructor && (tokens[j - 1].Value != "(" || tokens[j + 1].Value != ")")) ||
                (!constructor && tokens[j + 1].Value != ";")) continue;
            Match literal = tokens[j];
            string raw = literal.Value;
            if (raw.Length < 2 || raw[0] != '"' || raw.Last() != '"') continue;
            string body = raw.Substring(1, raw.Length - 2);
            if (Regex.IsMatch(body, @"\n(?![ \t]*\|)")) continue;
            string text = Regex.Replace(body, @"\r?\n[ \t]*\|", "\r\n").Replace("\"\"", "\"");
            if (!constructor && !Regex.IsMatch(text, @"^\s*(?://[^\n]*\s*)*(ВЫБРАТЬ|SELECT|УНИЧТОЖИТЬ|DROP)\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) continue;
            var start = ModuleText.PositionAt(lines, literal.Index);
            string[] required;
            try { required = Parameters(raw).Select(p => p.Item1).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(); }
            catch (InvalidOperationException) { required = null; }
            var indent = Regex.Match(body, @"\n([ \t]*)\|");
            var entry = new Entry { Tables = QueryTable.Analyze(text, raw, literal.Index, lines), Variable = name, Original = raw, Text = text, Required = required,
                Indent = indent.Success ? indent.Groups[1].Value :
                    Regex.Match(source.Substring(lines[start.line], start.character), @"^[ \t]*").Value,
                Range = new Span { start = start, end = ModuleText.PositionAt(lines, literal.Index + raw.Length) } };
            items.Add(entry);
            active[name] = entry;
        }
        return items.ToArray();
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
            foreach (string name in Parameters(literal.Value).Select(pair => pair.Item1))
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
