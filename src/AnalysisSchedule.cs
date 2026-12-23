using System.Globalization;

sealed class AnalysisInput
{
    public readonly bool IsBoundary;

    public AnalysisInput(bool isBoundary)
    {
        IsBoundary = isBoundary;
    }

    public static bool IsBoundaryKey(int key, bool control, bool alt, bool shift, bool rightAlt = false)
    {
        if (control && rightAlt || key == 0xE7 || key == 0xE5) return false; // AltGr, Unicode packet, IME
        if (control || key == 0x0D || key == 0x20 || key >= 0x21 && key <= 0x28) return true;
        if (alt) return key < 0x60 || key > 0x69; // Alt+numpad can insert a character.
        return shift && (key == 0x08 || key == 0x09 || key == 0x1B
            || key == 0x2D || key == 0x2E || key >= 0x70 && key <= 0x87);
    }
}

sealed class AnalysisSchedule
{
    const int QuietMilliseconds = 500;
    AnalysisInput lastInput;
    bool boundaryKeyPending;
    bool pendingEdit;
    bool scheduled;
    long dueAt;

    public void Reset(AnalysisInput input)
    {
        lastInput = input;
        MarkRequested();
    }

    public bool Observe(string previous, string current, AnalysisInput input, long now)
    {
        if (input != lastInput)
        {
            lastInput = input;
            boundaryKeyPending = input != null && input.IsBoundary;
            if (boundaryKeyPending) FinishWord(now);
        }

        if (previous == current) return false;
        pendingEdit = true;
        scheduled = previous == null || boundaryKeyPending || EndsWithBoundary(previous, current);
        dueAt = now + QuietMilliseconds;
        return true;
    }

    // Navigation can repeat while a key is held or focus stays outside the editor.
    // Only a text change should reset an existing deadline.
    public void FinishWord(long now)
    {
        if (!pendingEdit || scheduled) return;
        scheduled = true;
        dueAt = now + QuietMilliseconds;
    }

    public bool IsDue(long now) { return scheduled && now >= dueAt; }

    public void MarkRequested()
    {
        pendingEdit = false;
        scheduled = false;
        boundaryKeyPending = false;
    }

    internal static bool EndsWithBoundary(string previous, string current)
    {
        int start = 0;
        while (start < previous.Length && start < current.Length && previous[start] == current[start])
            start++;

        int oldEnd = previous.Length;
        int newEnd = current.Length;
        while (oldEnd > start && newEnd > start && previous[oldEnd - 1] == current[newEnd - 1])
        {
            oldEnd--;
            newEnd--;
        }
        if (newEnd == start) return oldEnd > start;

        for (int last = newEnd - 1; last >= 0; last--)
        {
            if (last > 0 && char.IsLowSurrogate(current[last]) && char.IsHighSurrogate(current[last - 1]))
                last--;
            var category = CharUnicodeInfo.GetUnicodeCategory(current, last);
            if (category != UnicodeCategory.NonSpacingMark && category != UnicodeCategory.SpacingCombiningMark
                && category != UnicodeCategory.EnclosingMark)
                return !char.IsLetterOrDigit(current, last);
        }
        return true;
    }
}
