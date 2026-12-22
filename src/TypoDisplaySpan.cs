using System;
using System.Collections.Generic;
using System.Globalization;

static class TypoDisplaySpan
{
    const string RussianPrefix = "Возможная опечатка в \"";
    const string EnglishPrefix = "Possible typo in word \"";

    public struct Span
    {
        public readonly int Start;
        public readonly int End;

        public Span(int start, int end)
        {
            Start = start;
            End = end;
        }
    }

    public static IEnumerable<Span> Resolve(string source, int start, int end, string code, string message)
    {
        string word = code == "Typo" ? ExtractWord(message) : null;
        bool found = false;
        if (word != null)
        {
            for (int index = start; index <= end - word.Length;)
            {
                int match = source.IndexOf(word, index, end - index, StringComparison.Ordinal);
                if (match < 0) break;
                int matchEnd = match + word.Length;
                if (IsBoundary(source, match, start, end) && IsBoundary(source, matchEnd, start, end))
                {
                    found = true;
                    yield return new Span(match, matchEnd);
                }
                index = match + 1;
            }
        }
        if (!found) yield return new Span(start, end);
    }

    internal static string ExtractWord(string message)
    {
        if (string.IsNullOrEmpty(message) || message[message.Length - 1] != '"') return null;
        string prefix;
        if (message.StartsWith(RussianPrefix, StringComparison.Ordinal)) prefix = RussianPrefix;
        else if (message.StartsWith(EnglishPrefix, StringComparison.Ordinal)) prefix = EnglishPrefix;
        else return null;
        int length = message.Length - prefix.Length - 1;
        return length > 0 ? message.Substring(prefix.Length, length) : null;
    }

    static bool IsBoundary(string source, int index, int start, int end)
    {
        if (index == start || index == end) return true;
        var previous = char.GetUnicodeCategory(source[index - 1]);
        var current = char.GetUnicodeCategory(source[index]);
        if (previous == UnicodeCategory.UppercaseLetter && current == UnicodeCategory.LowercaseLetter)
            return false;
        // BSL LS splits a run of uppercase letters before the first mixed-case word.
        return previous != current ||
            (current == UnicodeCategory.UppercaseLetter && index + 1 < end && char.IsLower(source[index + 1]));
    }
}
