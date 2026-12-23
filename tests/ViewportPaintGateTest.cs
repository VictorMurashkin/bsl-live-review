using System;
using System.Linq;
using System.Windows;

static class ViewportPaintGateTest
{
    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static int Main()
    {
        var keys = EditorShortcuts.Defaults();
        Require(keys.Match('F', true, false, false, false) == EditorCommand.Format &&
            keys.Match('A', false, true, true, false) == EditorCommand.Signature &&
            keys.Match('Q', false, true, true, false) == EditorCommand.QueryParameters &&
            keys.Match('D', false, true, true, false) == EditorCommand.Compare, "Default shortcuts");
        Require(keys.Match('F', true, true, false, false) == null &&
            keys.Match('A', false, true, false, false) == null &&
            keys.Match('D', false, true, true, true) == null &&
            keys.Match('Q', true, true, true, false) == null &&
            keys.Match(32, false, true, false, false) == null &&
            keys.Match('F', false, false, false, false) == null, "Native shortcuts and input");
        var path = System.IO.Path.GetTempFileName();
        try
        {
            var custom = new EditorShortcuts(new[] { "", "Alt+B", "Ctrl+Shift+7", "Alt+D" });
            custom.Save(path);
            var loaded = EditorShortcuts.Load(path);
            Require(loaded.Match('F', true, false, false, false) == null &&
                loaded.Match('D', false, true, true, false) == null &&
                loaded.Match('D', true, false, false, false) == EditorCommand.Compare &&
                loaded.Match('7', false, true, true, false) == EditorCommand.QueryParameters, "Shortcut persistence");
            var disabled = new EditorShortcuts(new[] { "Alt+B", "", "", "-Alt+B" });
            disabled.Save(path);
            loaded = EditorShortcuts.Load(path);
            Require(loaded[EditorCommand.Compare] == "" && loaded.SavedBinding(EditorCommand.Compare) == "Alt+B" &&
                loaded.Match('B', true, false, false, false) == EditorCommand.Format,
                "Disabled shortcuts retain their keys without reserving them");
            foreach (var bad in new[] { "Alt+B", "Ctrl+S", "Ctrl+Space", "A" })
            {
                bool rejected = false;
                try { new EditorShortcuts(new[] { bad, "Alt+B", "", "" }); }
                catch (ArgumentException) { rejected = true; }
                Require(rejected, "Invalid or duplicate binding");
            }
        }
        finally { System.IO.File.Delete(path); }
        var editor = new Rect(-2100, 100, 1800, 690);
        var tabCaption = new Rect(-2310, 1337, 285, 20);
        var editorHint = new Rect(-2080, 140, 250, 28);
        Require(!ViewportNavigation.PopupBlocksEditor("V8ToolTipWindow", tabCaption, () => editor),
            "A native tab caption outside the module must not delay the diagnostic frame.");
        Require(ViewportNavigation.PopupBlocksEditor("V8ToolTipWindow", editorHint, () => editor),
            "A native hint inside the module retains priority.");
        Require(ViewportNavigation.PopupBlocksEditor("V8ToolTipWindow", tabCaption, () => Rect.Empty),
            "An unknown editor viewport must keep the conservative popup behavior.");
        Func<Rect> unexpectedEditorLookup = () => { throw new InvalidOperationException("Popup classification should not read the editor."); };
        Require(ViewportNavigation.PopupBlocksEditor("V8NewLocalFrameBaseWnd", tabCaption, unexpectedEditorLookup)
            && ViewportNavigation.PopupBlocksEditor(null, tabCaption, unexpectedEditorLookup),
            "Completion and unrecognized native windows retain priority regardless of position.");

        long now = 0;
        int opacity = 255;
        var gate = new ViewportPaintGate(() => now, alpha => opacity = alpha);
        long before;
        Require(gate.TryCapture(out before), "Initial geometry is allowed.");

        gate.InterruptFrameRead();
        Require(!gate.IsCurrent(before) && gate.TryCapture(out before) && opacity == 255,
            "A command invalidates an in-flight frame without imposing a paint delay or hiding the last frame.");

        var area = new EditorClickArea(editor, 144, before);
        Require(area.Contains(-2000, 145) && !area.Contains(-2087, 145) &&
            !area.Contains(-306, 145) && !area.Contains(-2000, 785),
            "Only the editor interior may keep the overlay during a click.");
        var defaultDpi = new EditorClickArea(new Rect(410, 130, 700, 390), 96, before);
        Require(!defaultDpi.Contains(436, 140) && defaultDpi.Contains(448, 140),
            "Keep the Configurator folding button outside the direct caret-click area.");
        var mouse = new ViewportMouseDrag(gate);
        mouse.Press(300, 200, true);
        mouse.Move(302, 201);
        mouse.Release();
        Require(opacity == 255 && gate.IsCurrent(before),
            "A caret click with a little pointer movement preserves the current frame.");
        mouse.Press(300, 200, true);
        mouse.Move(310, 200);
        Require(opacity == 0 && !gate.IsCurrent(before), "Dragging from the text invalidates the current frame.");
        mouse.Release();
        now += ViewportPaintGate.SettleMilliseconds;
        Require(gate.TryCapture(out before) && gate.TryReveal(before), "The new frame settles after the drag.");

        mouse.Press(300, 200, false);
        Require(opacity == 0, "Scrollbar and gutter presses hide the layer immediately.");
        now += 500;
        long next;
        Require(!gate.TryCapture(out next), "A held scrollbar cannot reveal the layer.");
        mouse.Release();
        Require(!gate.TryReveal(before), "The pre-scroll frame is obsolete after release.");

        now += ViewportPaintGate.SettleMilliseconds;
        Require(gate.TryCapture(out next), "Geometry may be refreshed after release and quiet time.");
        gate.Navigate(null);
        Require(!gate.TryReveal(next) && opacity == 0, "Navigation invalidates in-flight geometry.");

        now += ViewportPaintGate.SettleMilliseconds;
        Require(gate.TryCapture(out next) && gate.TryReveal(next) && opacity == 255,
            "The current complete frame restores the layer.");
        var read = new FrameRead(gate, next);
        bool continued = false;
        try
        {
            read.Get(() =>
            {
                gate.Navigate(null);
                return 1;
            });
            read.Get(() => { continued = true; return 2; });
            throw new InvalidOperationException("An input invalidated the in-flight read.");
        }
        catch (FrameSupersededException) { }
        Require(!continued && opacity == 0 && !gate.TryReveal(next),
            "A superseded frame stops after the current UI Automation call and stays hidden.");
        bool obsoleteReadStarted = false;
        try
        {
            read.Get(() => { obsoleteReadStarted = true; return 1; });
            throw new InvalidOperationException("An obsolete frame must not start another read.");
        }
        catch (FrameSupersededException) { }
        Require(!obsoleteReadStarted, "No UI Automation call starts for an obsolete frame.");
        Require(ViewportNavigation.InvalidatesFrame('A') && ViewportNavigation.InvalidatesFrame(0x08)
            && ViewportNavigation.InvalidatesFrame(0xE7) && !ViewportNavigation.InvalidatesFrame(0x10)
            && !ViewportNavigation.InvalidatesFrame(0xA3),
            "Text input invalidates the old geometry, standalone modifiers do not.");
        now += ViewportPaintGate.SettleMilliseconds;
        Require(gate.TryCapture(out next), "A fresh request can compute geometry after input.");
        long beforeCompletion = next;
        gate.BeginCompletion();
        Require(opacity == 0 && !gate.TryReveal(beforeCompletion),
            "Ctrl+Space hides the old overlay before the completion window opens.");
        Require(!gate.TryCapture(out next), "Wait for the completion window to appear.");
        gate.SetPopupVisible(true);
        now += 2000;
        Require(!gate.TryCapture(out next), "Keep the overlay hidden while the native list is visible.");
        gate.SetPopupVisible(false);
        Require(!gate.TryReveal(beforeCompletion), "Closing the list must not revive the old frame.");
        now += ViewportPaintGate.SettleMilliseconds;
        Require(gate.TryCapture(out next) && gate.TryReveal(next),
            "Fresh diagnostics can draw once the native list is closed.");
        gate.BeginCompletion();
        gate.SetPopupVisible(false);
        now += 2000;
        Require(gate.TryCapture(out next), "Resume if Ctrl+Space did not open a native list.");
        int left = 0, right = 100;
        Require(VisibleDiagnosticSpan.TryClip(ref left, ref right, x => x < 25) && left == 0 && right == 25,
            "A right dock must clip the wave even if the original midpoint is covered.");
        left = 0;
        right = 100;
        Require(VisibleDiagnosticSpan.TryClip(ref left, ref right, x => x >= 75) && left == 75 && right == 100,
            "A left dock leaves the visible suffix of the wave.");
        left = 0;
        right = 100;
        Require(!VisibleDiagnosticSpan.TryClip(ref left, ref right, x => false),
            "A fully covered diagnostic must not have a wave.");
        const string literal = "\"Выполнин расчот                         Выполнин расчот\"";
        const string russian = "Возможная опечатка в \"расчот\"";
        var matches = TypoDisplaySpan.Resolve(literal, 0, literal.Length, "Typo", russian).ToArray();
        Require(matches.Length == 2 &&
            matches[0].Start == literal.IndexOf("расчот", StringComparison.Ordinal) &&
            matches[1].Start == literal.LastIndexOf("расчот", StringComparison.Ordinal) &&
            matches.All(match => match.End - match.Start == "расчот".Length),
            "Repeated typos must have separate word ranges, even when the server gives the full literal.");

        const string identifier = "PrepareHTTPResltAndResult";
        const string english = "Possible typo in word \"Reslt\"";
        var word = TypoDisplaySpan.Resolve(identifier, 0, identifier.Length, "Typo", english).Single();
        Require(identifier.Substring(word.Start, word.End - word.Start) == "Reslt",
            "A typo in a camel-case identifier must match the corresponding word.");

        const string longerWord = "PrefixReslter";
        var unmatched = TypoDisplaySpan.Resolve(longerWord, 0, longerWord.Length, "Typo", english).Single();
        Require(unmatched.Start == 0 && unmatched.End == longerWord.Length,
            "A partial word match must keep the server range.");

        var original = TypoDisplaySpan.Resolve(literal, 0, literal.Length, "Typo", "Unknown format").Single();
        Require(original.Start == 0 && original.End == literal.Length, "Unknown messages keep the server range.");
        original = TypoDisplaySpan.Resolve(literal, 0, literal.Length, "OtherRule", russian).Single();
        Require(original.Start == 0 && original.End == literal.Length, "Other diagnostics keep the server range.");
        Console.WriteLine("Navigation, native popup priority and visible diagnostic span checks passed.");
        return 0;
    }
}
