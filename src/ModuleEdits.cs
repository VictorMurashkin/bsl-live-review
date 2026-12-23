using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

sealed class ModuleSelection
{
    internal readonly int Revision;
    internal readonly string Source;
    internal readonly Span Range;

    internal ModuleSelection(int revision, string source, Span range)
    {
        Revision = revision;
        Source = source;
        Range = range;
    }
}

sealed class ModuleChange
{
    internal readonly int Start;
    internal readonly int End;
    internal readonly string Before;
    internal readonly string After;

    internal ModuleChange(int start, int end, string before, string after)
    {
        Start = start;
        End = end;
        Before = before;
        After = after;
    }

    internal static ModuleChange Create(string source, ModuleTextEdit[] edits, Span allowed = null)
    {
        if (edits == null || (allowed == null && edits.Length == 0) || edits.Any(edit => edit == null || edit.range == null ||
            edit.newText == null || edit.newText.IndexOf('\0') >= 0)) return null;
        var lines = ModuleText.LineOffsets(source);
        int lower = allowed == null ? 0 : ModuleText.Offset(lines, source, allowed.start);
        int upper = allowed == null ? source.Length : ModuleText.Offset(lines, source, allowed.end);
        if (lower < 0 || upper < lower) return null;

        var changes = edits.Select(edit => new {
            Start = ModuleText.Offset(lines, source, edit.range.start),
            End = ModuleText.Offset(lines, source, edit.range.end),
            Text = edit.newText
        }).OrderBy(edit => edit.Start).ToArray();
        int start = changes.Length == 0 ? lower : changes[0].Start;
        int end = start;
        var replacement = new StringBuilder();
        string newline = source.Contains("\r\n") ? "\r\n" : "\n";
        foreach (var edit in changes)
        {
            if (edit.Start < lower || edit.End > upper || edit.End < edit.Start || edit.Start < end ||
                SplitsSurrogate(source, edit.Start) || SplitsSurrogate(source, edit.End)) return null;
            replacement.Append(source, end, edit.Start - end);
            replacement.Append(edit.Text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", newline));
            end = edit.End;
        }
        string before = source.Substring(start, end - start);
        string after = replacement.ToString();
        if (allowed != null)
        {
            string formatted = source.Substring(0, start) + after + source.Substring(end);
            int suffixLength = source.Length - upper;
            int limit = formatted.Length - suffixLength;
            string separated = ModuleText.SeparateStatements(formatted, lower, limit, newline);
            if (!ModuleText.SameFormattingTokens(source, separated)) return null;
            if (separated != formatted)
                return new ModuleChange(lower, upper, source.Substring(lower, upper - lower),
                    separated.Substring(lower, separated.Length - suffixLength - lower));
        }
        return before == after ? null : new ModuleChange(start, end, before, after);
    }

    static bool SplitsSurrogate(string source, int offset)
    {
        return offset > 0 && offset < source.Length && char.IsSurrogatePair(source, offset - 1);
    }
}

// Logical line indices stay independent of RichEdit word wrapping.
sealed class PreviewDifferences
{
    internal readonly bool[] Before, After;
    internal readonly List<Tuple<int, int>> Starts = new List<Tuple<int, int>>();

    internal readonly bool[] OldChars, NewChars;

    static void MarkCharacters(string a, string b, bool[] left, bool[] right, int x, int y)
    {
        int start = 0, m = a.Length, n = b.Length;
        while (start < m && start < n && a[start] == b[start]) start++;
        while (m > start && n > start && a[m-1] == b[n-1]) { m--; n--; }
        for (int i = start; i < m; i++) left[x+i] = true;
        for (int j = start; j < n; j++) right[y+j] = true;
        // Bound memory for very long query strings and generated code.
        if (m > start && n > start && (long)(m-start)*(n-start) <= 16384)
        {
            var lengths = new int[m-start+1,n-start+1];
            for (int i = m-1; i >= start; i--)
                for (int j = n-1; j >= start; j--)
                    lengths[i-start,j-start] = a[i] == b[j] ? lengths[i-start+1,j-start+1]+1 :
                        Math.Max(lengths[i-start+1,j-start], lengths[i-start,j-start+1]);
            for (int i = start, j = start; i < m && j < n;)
                if (a[i] == b[j]) { left[x+i++] = false; right[y+j++] = false; }
                else if (lengths[i-start+1,j-start] > lengths[i-start,j-start+1]) i++;
                else j++;
        }
        foreach (var side in new[] { Tuple.Create(a, left, x), Tuple.Create(b, right, y) })
            for (int k = 1; k < side.Item1.Length; k++)
                if (char.IsSurrogatePair(side.Item1, k-1))
                {
                    int at = side.Item3+k;
                    side.Item2[at] = side.Item2[at-1] = side.Item2[at] || side.Item2[at-1];
                }
    }

    internal PreviewDifferences(string before, string after, bool aligned = false)
    {
        var oldLines = before.Split('\n');
        var newLines = after.Split('\n');
        OldChars = new bool[before.Length];
        NewChars = new bool[after.Length];
        var oldStarts = ModuleText.LineOffsets(before);
        var newStarts = ModuleText.LineOffsets(after);
        Before = new bool[oldLines.Length];
        After = new bool[newLines.Length];
        if (aligned)
        {
            for (int i = 0; i < newLines.Length; i++)
            {
                if (oldLines[i] == newLines[i]) continue;
                Before[i] = oldLines[i].Length != 0;
                After[i] = newLines[i].Length != 0;
                if (Before[i] && After[i])
                    MarkCharacters(oldLines[i], newLines[i], OldChars, NewChars, oldStarts[i], newStarts[i]);
            }
            return;
        }
        var map = RemarkBaseline.Align(oldLines, newLines);
        int oldStart = 0, newStart = 0, oldOffset = 0, newOffset = 0;
        for (int next = 0; next <= newLines.Length; next++)
        {
            int old = next == newLines.Length ? oldLines.Length : map[next];
            if (next < newLines.Length && (old < 0 || oldLines[old] != newLines[next])) continue;
            if (oldStart < old || newStart < next)
                Starts.Add(Tuple.Create(Math.Min(oldOffset, before.Length), Math.Min(newOffset, after.Length)));
            for (int k = 0; k < Math.Min(old - oldStart, next - newStart); k++)
                MarkCharacters(oldLines[oldStart+k], newLines[newStart+k], OldChars, NewChars,
                    oldStarts[oldStart+k], newStarts[newStart+k]);
            while (oldStart < old)
            {
                Before[oldStart] = true;
                oldOffset += oldLines[oldStart++].Length + 1;
            }
            while (newStart < next)
            {
                After[newStart] = true;
                newOffset += newLines[newStart++].Length + 1;
            }
            if (next == newLines.Length) break;
            oldOffset += oldLines[oldStart++].Length + 1;
            newOffset += newLines[newStart++].Length + 1;
        }
    }
}

sealed class CommentTask
{
    internal int Rgb;
    internal string Kind, Description;
    internal Span Range;

    internal static CommentTask[] Find(string source, CommentTag[] settings = null)
    {
        var tags = (settings ?? CommentTag.Defaults()).Where(t => t.Enabled)
            .ToDictionary(t => t.Name, StringComparer.InvariantCultureIgnoreCase);
        if (tags.Count == 0) return new CommentTask[0];
        string pattern = string.Join("|", tags.Keys.OrderByDescending(k => k.Length).Select(Regex.Escape));
        var marker = new Regex(@"(?<!\w)(?:" + pattern + @")(?!\w)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var result = new List<CommentTask>();
        var lines = ModuleText.LineOffsets(source);
        // Tokenize from the start: // inside a multiline BSL string belongs to the string.
        foreach (Match token in ModuleText.FormattingTokens.Matches(source))
        {
            if (token.Length < 3 || source[token.Index] != '/' || source[token.Index + 1] != '/') continue;
            string comment = token.Value;
            for (var mark = marker.Match(comment, 2); mark.Success;)
            {
                var next = mark.NextMatch();
                int start = token.Index + mark.Index;
                int end = mark.Index + mark.Length;
                string text = comment.Substring(end, (next.Success ? next.Index : comment.Length) - end);
                result.Add(new CommentTask {
                    Kind = tags[mark.Value].Name, Rgb = tags[mark.Value].Rgb,
                    Description = text.Trim().TrimStart(':').TrimStart(),
                    Range = new Span { start = ModuleText.PositionAt(lines, start),
                        end = ModuleText.PositionAt(lines, start + mark.Length) }
                });
                mark = next;
            }
        }
        return result.ToArray();
    }
}

static class ModuleText
{
    internal static bool UsesSpaceIndent(string source, Span range)
    {
        var lines = LineOffsets(source);
        int last = range.end.character == 0 && range.end.line > range.start.line ? range.end.line - 1 : range.end.line;
        for (int line = range.start.line; line <= last; line++)
        {
            int start = lines[line];
            if (start == source.Length || (source[start] != ' ' && source[start] != '\t')) continue;
            int end = line + 1 < lines.Length ? lines[line + 1] : source.Length;
            int token = start;
            while (token < end && char.IsWhiteSpace(source[token])) token++;
            if (token < end) return source[start] == ' ';
        }
        return false;
    }

    // Match every non-whitespace character, including unknown syntax. Compare the
    // whole document so that edits starting inside a token retain lexical context.
    internal static readonly Regex FormattingTokens = new Regex(
        @"//[^\r\n]*|""(?:""""|[^""])*(?:""|\z)|'(?:[^'])*(?:'|\z)|" +
        @"[\p{L}_][\p{L}\p{M}\p{Nd}_]*|\d+(?:\.\d+)?|<>|<=|>=|\S",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Scan from the beginning so a selection inside a multiline literal stays protected.
    internal static string SeparateStatements(string source, int lower, int upper, string newline)
    {
        var result = new StringBuilder();
        int copied = 0, previousEnd = 0, lineStart = 0;
        bool separator = false, directive = false;
        string indent = "";
        foreach (Match match in FormattingTokens.Matches(source))
        {
            int at = match.Index;
            if (at >= upper) break;
            string token = match.Value;
            if (at > previousEnd && source.IndexOf('\n', previousEnd, at - previousEnd) >= 0)
            {
                lineStart = source.LastIndexOf('\n', at - 1) + 1;
                directive = separator = false;
            }
            bool comment = token.StartsWith("//", StringComparison.Ordinal);
            if (token == "#" || token == "&") directive = true;
            if (separator && !directive && !comment && token != ";" && previousEnd - 1 >= lower &&
                at + match.Length <= upper)
            {
                result.Append(source, copied, previousEnd - copied).Append(newline).Append(indent);
                copied = at;
            }
            if (lineStart >= 0 && !comment)
            {
                indent = source.Substring(lineStart, at - lineStart);
                lineStart = -1;
            }
            separator = token == ";" && !directive;
            previousEnd = at + match.Length;
        }
        return copied == 0 ? source : result.Append(source, copied, source.Length - copied).ToString();
    }

    internal static bool SameFormattingTokens(string before, string after)
    {
        return ComparableTokens(before).SequenceEqual(ComparableTokens(after), StringComparer.Ordinal);
    }

    static readonly Regex ContinuationIndent = new Regex(@"(\r?\n)[ \t]+(?=\|)", RegexOptions.Compiled);

    static IEnumerable<string> ComparableTokens(string source)
    {
        bool directive = false;
        int previousEnd = 0;
        foreach (Match match in FormattingTokens.Matches(source))
        {
            bool newLine = source.IndexOf('\n', previousEnd, match.Index - previousEnd) >= 0;
            if (directive && newLine) yield return "\n";
            if (newLine) directive = false;
            string token = match.Value;
            if (token == "#" || token == "&")
            {
                if (newLine || previousEnd == 0) yield return "\n";
                directive = true;
            }
            if (char.IsLetter(token[0]) || token[0] == '_') token = token.ToUpperInvariant();
            else if (token[0] == '"') token = ContinuationIndent.Replace(token, "$1");
            else if (token.StartsWith("//", StringComparison.Ordinal)) token = token.TrimEnd();
            yield return token;
            previousEnd = match.Index + match.Length;
        }
    }

    internal static int Offset(int[] lines, string source, Position point)
    {
        if (point == null || point.line < 0 || point.line >= lines.Length || point.character < 0) return -1;
        int start = lines[point.line];
        int limit = point.line + 1 < lines.Length ? lines[point.line + 1] - 1 : source.Length;
        if (limit > start && source[limit - 1] == '\r') limit--;
        return point.character <= limit - start ? start + point.character : -1;
    }

    internal static int[] LineOffsets(string source)
    {
        var lines = new List<int> { 0 };
        for (int index = source.IndexOf('\n'); index >= 0; index = source.IndexOf('\n', index + 1))
            lines.Add(index + 1);
        return lines.ToArray();
    }

    internal static Position PositionAt(int[] lines, int offset)
    {
        int line = Array.BinarySearch(lines, offset);
        if (line < 0) line = ~line - 1;
        return new Position { line = line, character = offset - lines[line] };
    }
}

static class NativeModuleInput
{
    // The product is x64. INPUT contains an 8-byte-aligned union with an x64 MOUSEINPUT.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct Input
    {
        [FieldOffset(0)] public uint Kind;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(12)] public uint Flags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int key);

    static Input Key(ushort key, bool released = false)
    {
        return new Input { Kind = 1, Key = key, Flags = released ? 2u : 0u };
    }

    internal static void DismissMenu() { Send(new[] { Key(0x1B), Key(0x1B, true) }); }

    internal static void CheckEditModifiers()
    {
        if (GetAsyncKeyState(0x10) < 0 || GetAsyncKeyState(0x11) < 0 || GetAsyncKeyState(0x12) < 0 ||
            GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0)
            throw new InvalidOperationException("Отпустите клавиши-модификаторы и повторите команду.");

    }

    internal static void ReplaceSelection(bool paste)
    {
        var events = paste ? new[] { Key(0x11), Key('V'), Key('V', true), Key(0x11, true) } :
            new[] { Key(0x2E), Key(0x2E, true) };
        Send(events);
    }

    static void Send(Input[] events)
    {
        if (SendInput((uint)events.Length, events, Marshal.SizeOf(typeof(Input))) != events.Length)
            throw new InvalidOperationException("Windows не передала команду в Конфигуратор.");
    }
}
