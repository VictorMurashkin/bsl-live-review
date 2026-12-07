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
        Console.WriteLine("Analysis waits for word boundaries and non-text commands.");
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
