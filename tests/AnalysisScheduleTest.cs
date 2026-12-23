using System;

static class AnalysisScheduleTest
{
    static void Main()
    {
        var schedule = new AnalysisSchedule();
        schedule.Reset(null);
        schedule.Observe(null, "Модуль", null, 0);
        Require(schedule.IsDue(500), "Opening a module still requests diagnostics.");
        schedule.MarkRequested();

        var typing = new AnalysisInput(false);
        schedule.Observe("Модуль", "МодульÑ2", typing, 1000);
        Require(!schedule.IsDue(2000), "A pause inside a word does not request diagnostics.");
        schedule.Observe("МодульÑ2", "МодульÑ2 ", new AnalysisInput(false), 2100);
        Require(!schedule.IsDue(2599) && schedule.IsDue(2600), "A space schedules a single debounced request.");
        schedule.MarkRequested();

        schedule.Observe("МодульÑ2 ", "МодульÑ2 a", new AnalysisInput(false), 2700);
        schedule.Observe("МодульÑ2 a", "МодульÑ2 a;", new AnalysisInput(false), 2800);
        schedule.Observe("МодульÑ2 a;", "МодульÑ2 a;b", new AnalysisInput(false), 2900);
        Require(!schedule.IsDue(4600), "Typing the next word before dispatch postpones the request.");

        var save = new AnalysisInput(AnalysisInput.IsBoundaryKey('S', true, false, false));
        schedule.Observe("МодульÑ2 a;b", "МодульÑ2 a;b", save, 4600);
        Require(schedule.IsDue(5100), "Ctrl+S can dispatch pending text without inserting a separator.");
        schedule.MarkRequested();
        schedule.Observe("МодульÑ2 a;b", "МодульÑ2 a;bc", save, 5300);
        Require(!schedule.IsDue(6300), "A used command cannot dispatch later unrelated typing.");

        var undo = new AnalysisInput(true);
        schedule.Observe("МодульÑ2 a;bc", "МодульÑ2 a;bc", undo, 6400);
        schedule.Observe("МодульÑ2 a;bc", "МодульÑ2 a;b", undo, 6500);
        Require(schedule.IsDue(7000), "A command may change text after it was first observed.");
        schedule.MarkRequested();

        schedule.Observe("МодульÑ2 a;b", "МодульÑ2 a;", new AnalysisInput(false), 7100);
        schedule.Observe("МодульÑ2 a;", "МодульÑ2 a", new AnalysisInput(false), 7300);
        Require(!schedule.IsDue(7799) && schedule.IsDue(7800), "A burst of deletions triggers one check after the last removal.");
        schedule.MarkRequested();
        schedule.Observe("МодульÑ2 a", "Мо a", new AnalysisInput(false), 7900);
        schedule.Observe("Мо a", "Мод a", new AnalysisInput(false), 8000);
        Require(!schedule.IsDue(9000), "Typing a letter after deleting a selection postpones the check.");
        schedule.Observe("Мод a", "Мод a\r\n", new AnalysisInput(false), 9100);
        Require(schedule.IsDue(9600), "Enter terminates the pending edit.");

        Require(AnalysisSchedule.EndsWithBoundary("АБ", "А.Б"), "A separator in the middle of a module counts.");
        Require(AnalysisSchedule.EndsWithBoundary("АБ", "А_Б"), "An underscore counts as a separator.");
        Require(!AnalysisSchedule.EndsWithBoundary("АБ", "А١Б"), "Unicode digits remain part of a word.");
        Require(!AnalysisSchedule.EndsWithBoundary("a", "a\u0301"), "A combining mark remains part of a word.");
        Require(!AnalysisSchedule.EndsWithBoundary("a", "a\U00010400"), "Supplementary letters remain part of a word.");
        Require(AnalysisSchedule.EndsWithBoundary("a", "a\U0001F642"), "A supplementary symbol counts as a separator.");
        Require(AnalysisSchedule.EndsWithBoundary("a", "a\u2764\uFE0F"),
            "A variation selector preserves the boundary of its base symbol.");
        Require(AnalysisInput.IsBoundaryKey(0x0D, false, false, false)
            && AnalysisInput.IsBoundaryKey(0x20, false, false, false),
            "Enter and Space finish input even when the editor consumes the key.");
        Require(!AnalysisInput.IsBoundaryKey('A', true, true, false, true), "AltGr can input printable text.");
        Require(AnalysisInput.IsBoundaryKey('A', true, true, false), "A Ctrl+Alt shortcut finishes input.");
        Require(AnalysisInput.IsBoundaryKey(0x2D, false, false, true), "Shift+Insert finishes input.");
        Require(!AnalysisInput.IsBoundaryKey('A', false, false, true), "Shift+letter inputs text.");
        foreach (int key in new[] { 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28 })
            Require(AnalysisInput.IsBoundaryKey(key, false, false, false), "Navigation ends a word: " + key);

        const string before = "Контрагент";
        const string after = "Контрагент2";
        schedule.Reset(null);
        schedule.Observe(before, before, new AnalysisInput(true), 0);
        Require(!schedule.IsDue(1000), "Clicks without changes never schedule a report.");
        schedule.Observe(before, after, new AnalysisInput(false), 1100);
        Require(!schedule.IsDue(5000), "A digit alone must not start analysis.");
        schedule.Observe(after, after, new AnalysisInput(true), 5100);
        schedule.Observe(after, after, new AnalysisInput(true), 5450);
        Require(!schedule.IsDue(5599) && schedule.IsDue(5600), "More navigation must not postpone pending analysis.");
        schedule.MarkRequested();
        schedule.Observe(after, after, new AnalysisInput(true), 6000);
        Require(!schedule.IsDue(7100), "No repeat after dispatch.");
        schedule.Observe(before, after, new AnalysisInput(false), 7200);
        schedule.FinishWord(7300);
        schedule.FinishWord(7700);
        Require(!schedule.IsDue(7799) && schedule.IsDue(7800), "Focus loss schedules just once.");
        schedule.MarkRequested();
        schedule.FinishWord(8000);
        Require(!schedule.IsDue(9100), "Focus loss with clean text is idle.");
        schedule.Observe(before, after, new AnalysisInput(true), 9200);
        Require(schedule.IsDue(9700), "A click can coincide with the first read of the digit.");
        schedule.Reset(null);
        schedule.FinishWord(9900);
        Require(!schedule.IsDue(11000), "Switching modules clears pending edits.");
        Console.WriteLine("Analysis waits for word boundaries and non-text commands.");
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
