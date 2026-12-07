using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

sealed class NewRemarks
{
    internal static readonly NewRemarks Empty = new NewRemarks(new Diagnostic[0], null);
    internal readonly Diagnostic[] Items;
    readonly Dictionary<Diagnostic, HashSet<TypoDisplaySpan.Span>> typoSpans;

    internal NewRemarks(Diagnostic[] items, Dictionary<Diagnostic, HashSet<TypoDisplaySpan.Span>> typoSpans)
    {
        Items = items;
        this.typoSpans = typoSpans;
    }

    internal bool IncludesSpan(Diagnostic item, TypoDisplaySpan.Span span)
    {
        HashSet<TypoDisplaySpan.Span> selected;
        return typoSpans == null || !typoSpans.TryGetValue(item, out selected) || selected.Contains(span);
    }
}

sealed class RemarkBaseline
{
    readonly string source;
    readonly string[] lines;
    readonly int[] offsets;
    readonly Dictionary<Tuple<int, int, string, string, string, string>, int> original;

    internal RemarkBaseline(string source, Diagnostic[] diagnostics)
    {
        this.source = source;
        lines = source.Split('\n');
        offsets = ModuleText.LineOffsets(source);
        original = new Dictionary<Tuple<int, int, string, string, string, string>, int>();
        var expandedTypos = new HashSet<Tuple<int, int, string, string, string, string>>();
        foreach (var item in diagnostics)
        {
            int start, end;
            GetOffsets(source, offsets, item, out start, out end);
            if (start < 0 || end < start) continue;
            foreach (var span in TypoDisplaySpan.Resolve(source, start, end, item.code, item.message))
            {
                var key = Key(item, span.Start, span.End);
                if ((span.Start != start || span.End != end) && !expandedTypos.Add(key)) continue;
                int count;
                original.TryGetValue(key, out count);
                original[key] = count + 1;
            }
        }
    }

    internal NewRemarks FindNew(string text, Diagnostic[] diagnostics)
    {
        if (diagnostics.Length == 0) return NewRemarks.Empty;
        bool unchanged = string.Equals(source, text, StringComparison.Ordinal);
        var current = unchanged ? lines : text.Split('\n');
        var currentOffsets = unchanged ? offsets : ModuleText.LineOffsets(text);
        var map = unchanged ? null : Align(lines, current);
        var available = new Dictionary<Tuple<int, int, string, string, string, string>, int>(original);
        var expandedTypos = new HashSet<Tuple<int, int, string, string, string, string>>();
        var added = new List<Diagnostic>();
        var selected = new Dictionary<Diagnostic, HashSet<TypoDisplaySpan.Span>>();
        foreach (var item in diagnostics)
        {
            int start, end;
            GetOffsets(text, currentOffsets, item, out start, out end);
            if (start < 0 || end < start) { added.Add(item); continue; }
            bool isNew = false;
            foreach (var span in TypoDisplaySpan.Resolve(text, start, end, item.code, item.message))
            {
                bool narrowed = span.Start != start || span.End != end;
                if (narrowed && !expandedTypos.Add(Key(item, span.Start, span.End))) continue;
                int oldStart = span.Start, oldEnd = span.End;
                if (map != null)
                    MapRange(narrowed ? new Span { start = ModuleText.PositionAt(currentOffsets, span.Start),
                        end = ModuleText.PositionAt(currentOffsets, span.End) } : item.range, current, map, out oldStart, out oldEnd);
                var key = Key(item, oldStart, oldEnd);
                int count;
                if (key != null && available.TryGetValue(key, out count) && count > 0)
                {
                    available[key] = count - 1;
                    continue;
                }
                isNew = true;
                if (narrowed)
                {
                    HashSet<TypoDisplaySpan.Span> spans;
                    if (!selected.TryGetValue(item, out spans)) selected[item] = spans = new HashSet<TypoDisplaySpan.Span>();
                    spans.Add(span);
                }
            }
            if (isNew) added.Add(item);
        }
        return new NewRemarks(added.ToArray(), selected);
    }

    static void GetOffsets(string text, int[] lineOffsets, Diagnostic item, out int start, out int end)
    {
        start = ModuleText.Offset(lineOffsets, text, item.range == null ? null : item.range.start);
        end = ModuleText.Offset(lineOffsets, text, item.range == null ? null : item.range.end);
    }

    static Tuple<int, int, string, string, string, string> Key(Diagnostic item, int start, int end)
    {
        if (start < 0 || end < start) return null;
        return Tuple.Create(start, end, item.source, item.code, item.message,
            Convert.ToString(item.severity, CultureInfo.InvariantCulture));
    }

    void MapRange(Span range, string[] current, int[] map, out int start, out int end)
    {
        start = end = -1;
        int first = range.start.line, last = range.end.line;
        int oldLine = map[first];
        if (oldLine < 0) return;
        int left = range.start.character, right = range.end.character;
        if (first == last)
        {
            var before = lines[oldLine];
            var after = current[first];
            int prefix = CommonPrefix(before, after);
            if (right > prefix)
            {
                int suffix = CommonSuffix(before, after, prefix);
                int suffixStart = after.Length - suffix;
                int shift = before.Length - after.Length;
                if (right < suffixStart) return;
                if (left >= suffixStart) left += shift;
                else if (left > prefix || (left == prefix && right == suffixStart)) return;
                right += shift;
            }
        }
        else
        {
            for (int index = first; index <= last; index++)
                if (map[index] != oldLine + index - first || current[index] != lines[map[index]]) return;
        }
        start = offsets[oldLine] + left;
        end = offsets[map[last]] + right;
    }

    static int CommonPrefix(string first, string second)
    {
        int count = 0;
        while (count < first.Length && count < second.Length && first[count] == second[count]) count++;
        return count;
    }

    static int CommonSuffix(string first, string second, int prefix)
    {
        int count = 0;
        while (count < first.Length - prefix && count < second.Length - prefix &&
            first[first.Length - 1 - count] == second[second.Length - 1 - count]) count++;
        return count;
    }

    internal static int[] Align(string[] before, string[] after)
    {
        var map = Enumerable.Repeat(-1, after.Length).ToArray();
        int head = 0, oldEnd = before.Length, newEnd = after.Length;
        while (head < oldEnd && head < newEnd && before[head] == after[head])
        {
            map[head] = head;
            head++;
        }
        while (oldEnd > head && newEnd > head && before[oldEnd - 1] == after[newEnd - 1])
            map[--newEnd] = --oldEnd;

        int oldCount = oldEnd - head, newCount = newEnd - head;
        // Bound the work for large rewrites. Use unique unchanged lines as anchors in larger gaps.
        if (oldCount > 0 && newCount > 0 && (long)oldCount * newCount <= 1000000)
        {
            var length = new int[oldCount + 1, newCount + 1];
            for (int i = oldCount - 1; i >= 0; i--)
                for (int j = newCount - 1; j >= 0; j--)
                    length[i, j] = before[head + i] == after[head + j]
                        ? length[i + 1, j + 1] + 1 : Math.Max(length[i + 1, j], length[i, j + 1]);
            int old = 0, next = 0;
            while (old < oldCount && next < newCount)
            {
                if (before[head + old] == after[head + next]) map[head + next++] = head + old++;
                else if (length[old + 1, next] > length[old, next + 1]) old++;
                else next++;
            }
        }
        else if (oldCount > 0 && newCount > 0)
        {
            var oldUnique = UniqueLines(before, head, oldEnd);
            var newUnique = UniqueLines(after, head, newEnd);
            int previous = head - 1;
            for (int index = head; index < newEnd; index++)
            {
                int match;
                if (newUnique[after[index]] < 0 || !oldUnique.TryGetValue(after[index], out match) || match <= previous) continue;
                map[index] = previous = match;
            }
        }

        int lastOld = head - 1, lastNew = head - 1;
        for (int i = head; i <= newEnd; i++)
        {
            int matched = i == newEnd ? oldEnd : map[i];
            if (matched < 0) continue;
            PairEditedLines(before, after, map, lastOld + 1, matched, lastNew + 1, i);
            lastOld = matched;
            lastNew = i;
        }
        return map;
    }

    static void PairEditedLines(string[] before, string[] after, int[] map,
        int oldStart, int oldEnd, int newStart, int newEnd)
    {
        int oldCount = oldEnd - oldStart, newCount = newEnd - newStart;
        if (oldCount == newCount)
        {
            for (int i = 0; i < newCount; i++) map[newStart + i] = oldStart + i;
            return;
        }
        if (oldCount != 1 && newCount != 1) return;

        // Inserting a nearby line can leave one edited line without an exact anchor.
        int matchedOld = -1, matchedNew = -1;
        for (int old = oldStart; old < oldEnd; old++)
        {
            for (int next = newStart; next < newEnd; next++)
            {
                var first = before[old];
                var second = after[next];
                int prefix = CommonPrefix(first, second);
                int common = prefix + CommonSuffix(first, second, prefix);
                if (common < Math.Max(5, Math.Min(first.Length, second.Length) / 2) ||
                    string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)) continue;
                if (matchedNew >= 0) return;
                matchedOld = old;
                matchedNew = next;
            }
        }
        if (matchedNew >= 0) map[matchedNew] = matchedOld;
    }

    static Dictionary<string, int> UniqueLines(string[] text, int start, int end)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = start; i < end; i++) result[text[i]] = result.ContainsKey(text[i]) ? -1 : i;
        return result;
    }
}
