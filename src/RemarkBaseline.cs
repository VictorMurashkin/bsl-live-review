using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

[Flags]
enum LineChange { Added = 1, Modified = 2, DeletedBefore = 4, DeletedAfter = 8 }

sealed class NewRemarks
{
    internal static readonly NewRemarks Empty = new NewRemarks(new Diagnostic[0], null);
    internal readonly Diagnostic[] Items;
    internal readonly Dictionary<int, LineChange> Lines;
    readonly Dictionary<Diagnostic, HashSet<TypoDisplaySpan.Span>> typoSpans;

    internal NewRemarks(Diagnostic[] items, Dictionary<Diagnostic, HashSet<TypoDisplaySpan.Span>> typoSpans,
        Dictionary<int, LineChange> lines = null)
    {
        Lines = lines ?? new Dictionary<int, LineChange>();
        Items = items;
        this.typoSpans = typoSpans;
    }

    internal bool IncludesSpan(Diagnostic item, TypoDisplaySpan.Span span)
    {
        HashSet<TypoDisplaySpan.Span> selected;
        return typoSpans == null || !typoSpans.TryGetValue(item, out selected) || selected.Contains(span);
    }
}

// Only immutable source strings are retained. A version is valid by identity, never by text.
sealed class ModuleHistory
{
    internal sealed class Entry
    {
        internal readonly string Text;
        internal readonly DateTimeOffset Time = DateTimeOffset.Now;
        internal readonly int Number;
        internal readonly int FirstChange;
        internal readonly string Reason;
        internal Entry(string text, int number, int firstChange, string reason)
        {
            Text = text;
            Number = number;
            FirstChange = firstChange;
            Reason = reason;
        }
        public override string ToString() { return "№ " + Number + "   ·   " + Time.ToString("dd.MM HH:mm:ss") +
            "   ·   " + Text.Length.ToString("N0") + " симв." +
            "   ·   " + Reason + (FirstChange == 0 ? "" : "   ·   со стр. " + FirstChange); }
    }

    readonly List<Entry> entries = new List<Entry>();
    readonly int limit, byteLimit;
    int bytes, number;
    long firstEdit = -1, lastEdit;
    internal readonly System.Collections.ObjectModel.ReadOnlyCollection<Entry> Entries;
    internal bool TooLarge { get; private set; }
    internal ModuleHistory(int limit = 100, int byteLimit = 64 * 1024 * 1024)
    {
        if (limit < 1 || byteLimit < 1) throw new ArgumentOutOfRangeException();
        this.limit = limit;
        this.byteLimit = byteLimit;
        Entries = entries.AsReadOnly();
    }

    internal bool Contains(Entry entry) { return entries.Contains(entry); }

    internal void Clear()
    {
        entries.Clear();
        bytes = number = 0;
        firstEdit = -1;
        TooLarge = false;
    }

    internal static int FirstChangedLine(string before, string after)
    {
        if (before == null || ReferenceEquals(before, after)) return 0;
        int line = 1;
        for (int i = 0; i < Math.Min(before.Length, after.Length); i++)
        {
            if (before[i] != after[i]) return line;
            if (before[i] == '\n') line++;
        }
        return before.Length == after.Length ? 0 : line;
    }

    // Called only when the editor text changes. Scrolling and analysis never reset these clocks.
    internal void Observe(string text, long now)
    {
        if (entries.Count == 0 || text.Length > byteLimit / 2)
        {
            Record(text, "Открытие модуля");
            return;
        }
        if (entries[0].Text == text) { firstEdit = -1; return; }
        if (firstEdit < 0) firstEdit = now;
        lastEdit = now;
    }

    internal void Tick(string text, long now)
    {
        if (firstEdit < 0) return;
        if (now - lastEdit >= 30000) Record(text, "Пауза 30 секунд");
        else if (now - firstEdit >= 300000) Record(text, "Автосохранение через 5 минут");
    }

    internal bool Record(string text, string reason)
    {
        firstEdit = -1;
        if (text.Length > byteLimit / 2) { Clear(); TooLarge = true; return false; }
        if (entries.Count != 0 && entries[0].Text == text) return false;
        int firstChange = entries.Count == 0 ? 0 : FirstChangedLine(entries[0].Text, text);
        TooLarge = false;
        int size = text.Length * 2;
        while (entries.Count >= limit || bytes > byteLimit - size)
        {
            int last = entries.Count - 1;
            if (last > 0 && entries[last].Number == 1 && entries[last].Text.Length * 2 <= byteLimit - size)
                last--;
            bytes -= entries[last].Text.Length * 2;
            entries.RemoveAt(last);
        }
        entries.Insert(0, new Entry(text, ++number, firstChange, reason));
        bytes += size;
        return true;
    }
}

sealed class RemarkBaseline
{
    readonly string source;
    internal string Source { get { return source; } }
    readonly string[] lines;
    readonly int[] offsets;
    readonly Dictionary<Tuple<int, int, string, string, string, string>, int> original;

    internal RemarkBaseline(string source, Diagnostic[] diagnostics)
    {
        this.source = source;
        lines = SplitLines(source);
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

    static string[] SplitLines(string text)
    {
        return text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
    }

    // Use the same alignment as the diagnostics. Within an unmatched block pair
    // replacements first, then mark surplus rows or the edge of a deletion.
    Dictionary<int, LineChange> ChangedLines(string[] current, int[] map)
    {
        var changes = new Dictionary<int, LineChange>();
        int before = source.Length == 0 ? 0 : lines.Length;
        int after = current.Length == 1 && current[0].Length == 0 ? 0 : current.Length;
        int oldStart = 0, newStart = 0;
        for (int i = 0; i <= after; i++)
        {
            int old = i == after ? before : map[i];
            if (i < after && (old < 0 || old >= before)) continue;
            int paired = Math.Min(old - oldStart, i - newStart);
            for (int j = newStart; j < i; j++)
                changes[j] = j - newStart < paired ? LineChange.Modified : LineChange.Added;
            if (old - oldStart > paired)
            {
                bool atEnd = i == after && after > 0;
                int anchor = atEnd ? i - 1 : i;
                LineChange existing;
                changes.TryGetValue(anchor, out existing);
                changes[anchor] = existing | (atEnd ? LineChange.DeletedAfter : LineChange.DeletedBefore);
            }
            if (i < after && current[i] != lines[old]) changes[i] = LineChange.Modified;
            oldStart = old + 1;
            newStart = i + 1;
        }
        return changes;
    }

    // Use the gutter's alignment. Each choice is relative to the same current snapshot.
    internal EditPreviewItem[] Reversions(string text, System.Threading.CancellationToken cancel = default(System.Threading.CancellationToken))
    {
        if (source == text) return new EditPreviewItem[0];
        var current = SplitLines(text);
        var previous = lines;
        cancel.ThrowIfCancellationRequested();
        var map = Align(previous, current);
        var starts = ModuleText.LineOffsets(text);
        string newline = text.Contains("\r\n") || (!text.Contains("\n") && source.Contains("\r\n")) ? "\r\n" : "\n";
        var result = new List<EditPreviewItem>();
        int old = 0, row = 0;
        for (int anchor = 0; anchor <= current.Length; anchor++)
        {
            cancel.ThrowIfCancellationRequested();
            int match = anchor == current.Length ? previous.Length : map[anchor];
            if (match < 0) continue;
            // Include the anchor itself: Align also pairs edited lines.
            while (row < anchor || old < match)
            {
                if (row < anchor && old < match)
                    AddReplacement(result, current, starts, row++, previous[old++]);
                else if (row < anchor)
                {
                    int start = starts[row], end = text.Length;
                    if (row + 1 < current.Length) end = starts[row + 1];
                    else if (row > 0) start = starts[row - 1] + current[row - 1].Length;
                    result.Add(new EditPreviewItem("Удалить добавленную строку " + (row + 1),
                        new ModuleChange(start, end, text.Substring(start, end - start), "")));
                    row++;
                }
                else
                {
                    bool append = row == current.Length;
                    int at = append ? text.Length : starts[row];
                    string value = append ? newline + previous[old] : previous[old] + newline;
                    result.Add(new EditPreviewItem("Восстановить удалённую строку " + (old + 1) + " исходного текста",
                        new ModuleChange(at, at, "", value)));
                    old++;
                }
            }
            if (anchor < current.Length)
                AddReplacement(result, current, starts, row++, previous[old++]);
        }
        return result.ToArray();
    }

    static void AddReplacement(List<EditPreviewItem> result, string[] current, int[] starts, int row, string value)
    {
        if (current[row] == value) return;
        result.Add(new EditPreviewItem("Вернуть исходный текст строки " + (row + 1),
            new ModuleChange(starts[row], starts[row] + current[row].Length, current[row], value)));
    }

    internal NewRemarks FindNew(string text, Diagnostic[] diagnostics)
    {
        bool unchanged = string.Equals(source, text, StringComparison.Ordinal);
        var current = unchanged ? lines : SplitLines(text);
        var map = unchanged ? null : Align(lines, current);
        var changes = unchanged ? null : ChangedLines(current, map);
        if (diagnostics.Length == 0)
            return unchanged ? NewRemarks.Empty : new NewRemarks(diagnostics, null, changes);
        var currentOffsets = unchanged ? offsets : ModuleText.LineOffsets(text);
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
        return new NewRemarks(added.ToArray(), selected, changes);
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
