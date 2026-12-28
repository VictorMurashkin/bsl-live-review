using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyProduct("BSL Live Review")]
[assembly: System.Reflection.AssemblyTitle("BSL Live Review")]

sealed class LivePreview : Form
{
    [DllImport("user32.dll")]
    static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")]
    static extern IntPtr GetWindow(IntPtr window, uint relationship);
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    const uint PreviousWindow = 3;
    // SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_NOOWNERZORDER
    const uint KeepPlacement = 0x0001 | 0x0002 | 0x0010 | 0x0200;
    [DllImport("user32.dll")]
    static extern uint GetClipboardSequenceNumber();

    readonly IntPtr designer;
    readonly AutomationElement root;
    readonly BslLanguageClient client;
    ModuleAnalysis analysis;
    internal ModuleAnalysis Analysis { get { return analysis ?? (analysis = new ModuleAnalysis(snapshot)); } }
    void ResetAnalysis()
    {
        if (analysis != null) analysis.Cancel();
        analysis = null;
    }

    long lastActivity;
    bool lastActive;
    internal static int PollDelay(bool input, bool active, long idle)
    {
        return input ? 180 : !active && idle >= 30000 ? 5000 : 2000;
    }

    static readonly Condition VisibleModuleToolbar = new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ToolBar),
        new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
        new OrCondition(new PropertyCondition(AutomationElement.NameProperty, "Модуль"),
            new PropertyCondition(AutomationElement.NameProperty, "Module")));
    readonly Task jarPreparation;
    Task initialization;
    long launchStartedAt;
    readonly Timer timer = new Timer { Interval = 180 };

    public string StopReason { get; private set; }
    public bool CanRetry { get; private set; }
    internal readonly ModuleHistory History = new ModuleHistory();
    internal Report CurrentReport { get { return report; } }
    internal bool HasRemarkBaseline { get { return remarkBaseline != null; } }
    internal bool OnlyNewRemarks { get; private set; }
    internal Diagnostic[] DisplayedRemarks
    {
        get { return report == null ? null : OnlyNewRemarks ? newRemarks.Items : report.diagnostics; }
    }
    internal bool DiagnosticsPopupVisible { get; private set; }
    internal event Action PopupVisibilityChanged;
    internal event Action OutlineChanged;
    readonly Stopwatch clock = Stopwatch.StartNew();
    volatile bool preparingFormatShortcut;
    int shortcutPending;
    AutomationElement editor;
    TextPattern provider;
    string snapshot;
    int revision;
    int requested;
    bool awaitingReport;
    Task pendingAnalysis;
    bool awaitingOutline;
    Task pendingOutline;
    bool awaitingCommand, loadingMetrics;
    System.Threading.CancellationTokenSource metricsStop;
    Task<MethodMetric[]> metricsTask;

    internal Task<MethodMetric[]> LoadMetrics(ModuleOutline current, Diagnostic[] diagnostics, Action<MethodMetric[]> progress)
    {
        if (loadingMetrics) return metricsTask;
        if (IsDisposed || report == null || current != CurrentOutline || awaitingReport || awaitingCommand || applyingChange)
            throw ChangedModule();
        var stop = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(
            Analysis.Token, System.Threading.CancellationToken.None);
        metricsStop = stop;
        return metricsTask = QueryModule(current.Revision, client =>
            client.GetMethodMetrics(current.Revision, current.Symbols, diagnostics, stop.Token, progress), true);
    }

    async Task InterruptMetrics()
    {
        if (!loadingMetrics || metricsTask == null || metricsStop == null) return;
        var pending = metricsTask;
        metricsStop.Cancel();
        try { await pending; }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) { }
    }
    bool applyingChange;
    AnalysisInput lastReadInput;
    long nextSourceRead;
    Task pendingOccurrences;
    int occurrenceRevision = -1;
    long occurrenceInput = -1;
    long occurrenceDue;
    Position occurrencePosition;
    Span[] occurrenceRanges;
    bool ReadingOccurrences { get { return pendingOccurrences != null && !pendingOccurrences.IsCompleted; } }
    ModuleOutline outline;
    internal ModuleOutline CurrentOutline
    {
        get { return report != null && outline != null && outline.Revision == revision ? outline : null; }
    }
    readonly AnalysisSchedule analysisSchedule = new AnalysisSchedule();

    Report report;
    RemarkBaseline remarkBaseline;
    NewRemarks newRemarks;
    List<Marker> markers = new List<Marker>();
    Dictionary<Rectangle, LineChange> lineMarks = new Dictionary<Rectangle, LineChange>();
    Rectangle[] occurrenceBoxes = new Rectangle[0];
    Marker[] hovered = new Marker[0];
    string frame;
    int paintedRevision = -1;
    ViewportPaintGate paintGate;
    ViewportNavigation navigation;
    long pendingEpoch = -1;
    long renderedEpoch = -1;

    internal bool InlineRemarks;
    internal readonly HashSet<string> DisabledQueryRules = new HashSet<string>();
    int paintedLabels;

    internal static int InlinePriority(object severity)
    {
        switch (Convert.ToString(severity))
        {
            case "1": case "Error": return 1;
            case "2": case "Warning": return 2;
            case "3": case "Information": return 3;
            default: return 4;
        }
    }

    // A split or partial row cannot establish the end of the line on its own.
    internal static void IncludeRow(Dictionary<int, Rectangle> rows, System.Windows.Rect rect)
    {
        if (rect.IsEmpty || rect.Height < 2 || rect.Width < 1) return;
        var box = Rectangle.FromLTRB((int)rect.Left, (int)rect.Top, (int)rect.Right, (int)rect.Bottom);
        rows[box.Top] = rows.ContainsKey(box.Top) ? Rectangle.Empty : box;
    }

    internal static Rectangle InlineArea(Rectangle lineEnd, Rectangle mark, Rectangle clip, int unit)
    {
        if (lineEnd.Width <= 0 || lineEnd.Right < mark.Right || lineEnd.Top < clip.Top ||
            lineEnd.Bottom > clip.Bottom || !lineEnd.IntersectsWith(new Rectangle(lineEnd.X, mark.Y, lineEnd.Width, mark.Height)))
            return Rectangle.Empty;
        int left = lineEnd.Right + unit;
        int right = clip.Right - 2 * unit;
        return right - left < 8 * unit ? Rectangle.Empty :
            Rectangle.FromLTRB(left, lineEnd.Top, right, lineEnd.Bottom);
    }

    sealed class Marker
    {
        public Diagnostic Diagnostic;
        public int Start;
        public Point[] Wave;
        public Rectangle Label;
        public Rectangle Bounds;
    }

    [STAThread]
    static void Main(string[] args)
    {
        try
        {
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); }
            catch (EntryPointNotFoundException)
            {
                throw new PlatformNotSupportedException("Для BSL Live Review требуется Windows 10 версии 1703 или новее.");
            }
            Application.EnableVisualStyles();
            PreviewLaunch.Run(args, AppDomain.CurrentDomain.BaseDirectory);
        }
        catch (Exception error)
        {
            Log(error.ToString());
            Environment.ExitCode = 1;
            MessageBox.Show(error.Message, "BSL Live Review", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { ReviewLog.Finish(); }
    }

    public string StartupStatus
    {
        get
        {
            if (initialization == null) return PreviewSession.PreparingMessage;
            if (initialization.Status != TaskStatus.RanToCompletion) return "Запускаем BSL Language Server…";
            return provider == null ? "Анализатор готов. Откройте модуль." : "Анализатор готов.";
        }
    }

    Font tooltipTitle;
    Font tooltipBody;

    internal void ApplyFonts(PreviewFonts fonts)
    {
        var oldTitle = tooltipTitle;
        var oldBody = tooltipBody;
        tooltipTitle = fonts.Create(FontRole.TooltipTitle);
        tooltipBody = fonts.Create(FontRole.TooltipText);
        if (oldTitle != null) oldTitle.Dispose();
        if (oldBody != null) oldBody.Dispose();
        Invalidate();
    }

    public LivePreview(ConfiguratorWindow target, string java, string configuration, Task jarPreparation,
        PreviewFonts fonts = null, Dictionary<string, object> diagnosticParameters = null)
        : this(target, java, configuration, jarPreparation, fonts, diagnosticParameters,
            AutomationElement.FromHandle(target.Handle)) { }

    internal LivePreview(ConfiguratorWindow target, string java, string configuration, Task jarPreparation,
        PreviewFonts fonts, Dictionary<string, object> diagnosticParameters, AutomationElement root)
    {
        designer = target.Handle;
        this.root = root;
        string directory = AppDomain.CurrentDomain.BaseDirectory;
        this.jarPreparation = jarPreparation;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        BackColor = Color.Magenta;
        TransparencyKey = Color.Magenta;
        Opacity = 0;
        DoubleBuffered = true;
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(-30000, -30000, 1, 1);
        client = new BslLanguageClient(java, directory, configuration, Log, target.BinPath, diagnosticParameters);
        Load += (sender, e) =>
        {
            var window = Handle;
            paintGate = new ViewportPaintGate(() => clock.ElapsedMilliseconds,
                alpha => ViewportNavigation.SetLayeredWindowAttributes(window, 0xFF00FF, alpha, 3));
            navigation = new ViewportNavigation(designer, window, paintGate, Log, QueueEditorShortcut, QueueHistorySave);
            timer.Start();
            Log("Designer window=" + designer + " pid=" + target.Pid + " platform=" + target.Version);
        };
        FormClosed += (sender, e) =>
        {
            ResetAnalysis();
            timer.Dispose();
            if (navigation != null) navigation.Dispose();
            client.Dispose();
        };
        timer.Tick += (sender, e) => RefreshEditor();
        ApplyFonts(fonts ?? new PreviewFonts());
        Disposed += (sender, args) =>
        {
            tooltipTitle.Dispose();
            tooltipBody.Dispose();
        };
    }

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= 0x08000000 | 0x00000020 | 0x00000080;
            return parameters;
        }
    }

    void PlaceAboveDesigner()
    {
        IntPtr previous = GetWindow(designer, PreviousWindow);
        if (previous != Handle)
            SetWindowPos(Handle, previous, 0, 0, 0, 0, KeepPlacement);
    }

    internal static void Log(string value) { ReviewLog.Write(value); }

    void Receive(Report result, long elapsed)
    {
        Log(ReviewLog.Summary(result.revision, result.serverPid, elapsed, result.diagnostics, ReviewLog.Detailed));
        if (result.revision == revision)
        {
            newRemarks = remarkBaseline == null ? null : remarkBaseline.FindNew(snapshot, result.diagnostics);
            report = result;
        }
    }

    internal RemarkBaseline Baseline { get { return remarkBaseline; } }

    internal async Task WaitForEditor()
    {
        // Returning focus from the assistant to another UI thread is asynchronous.
        for (int i = 0; i < 10 && GetForegroundWindow() != designer; i++)
            await Task.Delay(15);
        if (IsDisposed || GetForegroundWindow() != designer) throw ChangedModule();
    }

    internal async Task RememberRemarks()
    {
        var expected = report;
        if (expected == null) throw ChangedModule();
        await WaitForEditor();
        if (expected != report) throw ChangedModule();
        CurrentDocument(expected.revision, snapshot);
        remarkBaseline = new RemarkBaseline(snapshot, report.diagnostics);
        newRemarks = NewRemarks.Empty;
        ClearFrame();
    }

    internal void ShowOnlyNewRemarks(bool enabled)
    {
        enabled = enabled && HasRemarkBaseline;
        if (OnlyNewRemarks == enabled) return;
        OnlyNewRemarks = enabled;
        ClearFrame();
    }

    internal void ResetRemarkBaseline()
    {
        remarkBaseline = null;
        newRemarks = null;
        OnlyNewRemarks = false;
        lineMarks.Clear();
        ClearFrame();
    }

    AutomationElement FindEditor()
    {
        bool focused;
        return FindEditor(out focused);
    }

    AutomationElement FindEditor(out bool focused)
    {
        focused = false;
        var documents = root.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
        var visible = documents.Cast<AutomationElement>().Where(item => !item.Current.IsOffscreen).ToArray();
        var focus = AutomationElement.FocusedElement;
        for (var ancestor = focus;
            ancestor != null && ancestor.Current.ProcessId == root.Current.ProcessId;
            ancestor = TreeWalker.RawViewWalker.GetParent(ancestor))
        {
            var active = visible.FirstOrDefault(item => item.Equals(ancestor));
            if (active != null)
            {
                focused = IsModuleDocument(active);
                return focused ? active : null;
            }
        }
        // UIA can keep covered documents visible when a non-module MDI window
        // is active. Require the module toolbar before using an unfocused editor.
        if (visible.Length == 0 || root.FindFirst(TreeScope.Descendants, VisibleModuleToolbar) == null)
            return null;
        var exposed = visible.Where(IsModuleDocument).Where(IsEditorExposed).Take(2).ToArray();
        return exposed.Length == 1 ? exposed[0] : null;
    }

    static bool IsModuleDocument(AutomationElement document)
    {
        var panes = new System.Windows.Rect[3];
        var parent = document;
        for (int i = 0; i < panes.Length; i++)
        {
            parent = TreeWalker.RawViewWalker.GetParent(parent);
            if (parent == null) return false;
            var info = parent.Current;
            if (info.ControlType != ControlType.Pane) return false;
            panes[i] = info.BoundingRectangle;
        }
        return HasModuleLayout(document.Current.BoundingRectangle, panes[0], panes[1], panes[2]);
    }

    internal static bool HasModuleLayout(System.Windows.Rect document, System.Windows.Rect innerPane,
        System.Windows.Rect middlePane, System.Windows.Rect outerPane)
    {
        // The BSL editor adds three matching panes around its text viewport.
        // Ordinary text documents and docked text panels use fewer such panes.
        return !document.IsEmpty && document.Width >= 2 && document.Height >= 2
            && innerPane == middlePane && middlePane == outerPane && innerPane.Contains(document);
    }

    // 8.5 exposes the backing MDI form as visible even when the module fills its area.
    internal static bool CanBeBackingPane(int depth, System.Windows.Rect pane, System.Windows.Rect document)
    {
        return depth >= 4 && !document.IsEmpty && document.Width >= 80 && document.Height >= 64 &&
            pane.Contains(document);
    }

    bool IsEditorExposed(AutomationElement candidate)
    {
        var bounds = candidate.Current.BoundingRectangle;
        if (bounds.IsEmpty || bounds.Width < 2 || bounds.Height < 2) return false;
        double x = Math.Min(70, bounds.Width / 4);
        double y = Math.Min(25, bounds.Height / 4);
        return IsEditorAt(candidate, bounds.Left + x, bounds.Top + y)
            || IsEditorAt(candidate, bounds.Right - x, bounds.Top + y)
            || IsEditorAt(candidate, bounds.Left + x, bounds.Bottom - y)
            || IsEditorAt(candidate, bounds.Right - x, bounds.Bottom - y)
            || IsEditorAt(candidate, bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
    }

    bool IsEditorAt(AutomationElement candidate, double x, double y)
    {
        return IsEditorAt(navigation, candidate, x, y, null);
    }

    static bool IsEditorAt(ViewportNavigation navigation, AutomationElement candidate, double x, double y, FrameRead read)
    {
        if (read != null) read.Check();
        if (!navigation.IsOverDesigner(x, y)) return false;
        int process = candidate.Current.ProcessId;
        if (read != null) read.Check();
        var hit = AutomationElement.FromPoint(new System.Windows.Point(x, y));
        while (hit != null)
        {
            if (read != null) read.Check();
            if (hit.Current.ProcessId != process) break;
            if (hit.Equals(candidate)) return true;
            if (read != null) read.Check();
            hit = TreeWalker.RawViewWalker.GetParent(hit);
        }
        return false;
    }

    bool polling;

    async void RefreshEditor()
    {
        // Hover needs only published screen rectangles, even during slow UIA reads.
        if (pendingEpoch >= 0 && paintGate.IsCurrent(pendingEpoch) && !preparingFormatShortcut)
            UpdateHover(GetForegroundWindow() == designer);
        if (preparingFormatShortcut || polling) return;
        polling = true;
        try
        {
            if (!IsWindow(designer))
            {
                Stop("Выбранный Конфигуратор закрыт.", false);
                return;
            }

            var exitCode = client.ExitCode;
            if (exitCode.HasValue)
            {
                Stop(JavaExitMessage(exitCode.Value));
                return;
            }
            if (!EnsureAnalyzerReady()) return;
            if (IsIconic(designer) || !IsWindowVisible(designer) || !IsWindowEnabled(designer))
            {
                navigation.EditorShortcutsAvailable = false;
                ClearFrame();
                return;
            }

            if (Visible) PlaceAboveDesigner();
            bool designerActive = GetForegroundWindow() == designer;
            var previous = editor;
            var previousProvider = provider;
            var originalRevision = revision;
            var input = navigation.LastInput;
            var originalText = snapshot;
            bool readSource = originalText == null || input != lastReadInput || designerActive != lastActive ||
                clock.ElapsedMilliseconds >= nextSourceRead;
            var poll = await Task.Run(() =>
            {
                bool focused = false;
                var active = new Lazy<AutomationElement>(() =>
                {
                    if (previous != null && !previous.Current.IsOffscreen)
                    {
                        if (!designerActive) return previous;
                        if (EditorHasFocus(previous)) { focused = true; return previous; }
                    }
                    return FindEditor(out focused);
                });
                bool popup = navigation.HasVisiblePopup(() => active.Value == null ?
                    System.Windows.Rect.Empty : active.Value.Current.BoundingRectangle);
                var target = popup ? previous : active.Value;
                bool changed = !Equals(target, previous);
                var pattern = changed ? null : previousProvider;
                object value;
                if (!popup && pattern == null && target != null && target.TryGetCurrentPattern(TextPattern.Pattern, out value))
                    pattern = (TextPattern)value;
                var document = popup || pattern == null ? null : pattern.DocumentRange;
                string source = document != null && (changed || readSource) ? document.GetText(-1) : originalText;
                return new { popup, target, changed, pattern, document, source, focused };
            });
            if (IsDisposed || Disposing || preparingFormatShortcut || applyingChange || revision != originalRevision ||
                !ReferenceEquals(previous, editor) || previousProvider != provider || input != navigation.LastInput ||
                designerActive != (GetForegroundWindow() == designer)) return;
            bool nativePopup = poll.popup;
            if (paintGate.SetPopupVisible(nativePopup))
            {
                DiagnosticsPopupVisible = nativePopup;
                Log(nativePopup ? "native popup visible" : "native popup closed");
                if (PopupVisibilityChanged != null) PopupVisibilityChanged();
            }
            if (nativePopup)
            {
                navigation.EditorShortcutsAvailable = false;
                ClearFrame();
                return;
            }

            if (poll.changed)
            {
                ClearFrame();
                ResetRemarkBaseline();
                History.Clear();
                editor = poll.target;
                provider = null;
                ResetAnalysis();
                snapshot = null;
                report = null;
                analysisSchedule.Reset(navigation.LastInput);
                revision++;
                Log(editor == null ? "editor hidden r" + revision : "editor active r" + revision);
            }
            provider = poll.pattern;
            navigation.EditorShortcutsAvailable = designerActive && poll.focused && provider != null && (!awaitingCommand || loadingMetrics) && !applyingChange;
            if (provider == null) { ClearFrame(); return; }

            var current = poll.source;
            if (poll.changed || readSource)
            {
                // An input hook can run before the editor finishes processing the key.
                long now = clock.ElapsedMilliseconds;
                if (poll.changed || input != lastReadInput || designerActive || originalText != current) lastActivity = now;
                lastActive = designerActive;
                nextSourceRead = now + PollDelay(input != lastReadInput, designerActive, now - lastActivity);
                lastReadInput = input;
            }
            ObserveText(current, input);
            History.Tick(current, clock.ElapsedMilliseconds);
            if (!designerActive || !poll.focused) analysisSchedule.FinishWord(clock.ElapsedMilliseconds);
            if (!awaitingReport && !awaitingOutline && !awaitingCommand && !applyingChange && !ReadingOccurrences &&
                requested != revision && analysisSchedule.IsDue(clock.ElapsedMilliseconds))
            {
                BeginAnalysis();
            }
            if (report == null) { ClearFrame(); return; }
            if (awaitingCommand && !loadingMetrics) return;
            long epoch;
            if (paintGate.TryCapture(out epoch))
            {
                if (awaitingOutline && pendingEpoch == epoch) return;
                try
                {
                    if (frame != null && !loadingMetrics) TrackOccurrences(poll.document, epoch, designerActive && poll.focused);
                    DrawFrame(epoch, designerActive);
                }
                catch (FrameSupersededException) { }
            }
        }
        catch (ElementNotAvailableException)
        {
            if (IsDisposed) return;
            navigation.EditorShortcutsAvailable = false;
            History.Clear();
            ResetAnalysis();
            editor = null;
            provider = null;
            report = null;
            ResetRemarkBaseline();
            ClearFrame();
        }
        catch (COMException error)
        {
            if (IsDisposed) return;
            // Switching window state can invalidate a UI Automation text range mid-read.
            navigation.EditorShortcutsAvailable = false;
            provider = null;
            ClearFrame();
            Log("UI Automation frame unavailable: " + error.Message);
        }
        catch (IOException error) { Stop("Не удалось обновить подсветку.", true, error); }
        finally { polling = false; }
    }

    bool EnsureAnalyzerReady()
    {
        if (initialization == null)
        {
            if (!jarPreparation.IsCompleted) return false;
            if (jarPreparation.IsFaulted)
            {
                var error = jarPreparation.Exception.GetBaseException();
                Stop(PreviewSession.PreparationError(error), true, error);
                return false;
            }

            launchStartedAt = clock.ElapsedMilliseconds;
            initialization = Task.Run(() => client.Initialize());
        }

        if (initialization.IsFaulted)
            AnalyzerFailed(initialization.Exception.GetBaseException());
        else if (!initialization.IsCompleted && !client.HasStarted &&
            clock.ElapsedMilliseconds - launchStartedAt >= 15000)
            Stop("Java не запустилась за 15 секунд.");
        return initialization.Status == TaskStatus.RanToCompletion;
    }

    void QueueHistorySave()
    {
        var expected = provider;
        if (expected == null) return;
        try
        {
            BeginInvoke((Action)(() =>
            {
                if (IsDisposed || expected != provider || editor == null) return;
                try { History.Record(expected.DocumentRange.GetText(-1), "Ctrl+S"); }
                catch (ElementNotAvailableException) { }
                catch (COMException) { }
                catch (InvalidOperationException) { }
            }));
        }
        catch (InvalidOperationException) { }
    }

    internal bool RememberVersion()
    {
        if (provider == null || GetForegroundWindow() != designer ||
            (!EditorHasFocus() && !Equals(FindEditor(), editor))) throw ChangedModule();
        return History.Record(provider.DocumentRange.GetText(-1), "Вручную");
    }

    void ObserveText(string text, AnalysisInput input)
    {
        if (!analysisSchedule.Observe(snapshot, text, input, clock.ElapsedMilliseconds)) return;
        History.Observe(text, clock.ElapsedMilliseconds);
        ResetAnalysis();
        snapshot = text;
        revision++;
        report = null;
        Log("edit r" + revision);
    }

    void BeginAnalysis()
    {
        requested = revision;
        awaitingReport = true;
        analysisSchedule.MarkRequested();
        Log("queued r" + revision);
        if (measurePerformance)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                string hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(snapshot))).Replace("-", "");
                Log("benchmark snapshot r" + revision + " chars=" + snapshot.Length + " sha256=" + hash);
            }
        }
        pendingAnalysis = Analyze(revision, snapshot, Analysis);
    }

    async Task Analyze(int requestedRevision, string source, ModuleAnalysis cache)
    {
        var elapsed = Stopwatch.StartNew();
        try
        {
            var result = await Task.Run(() =>
            {
                var analyzed = client.Analyze(requestedRevision, source);
                cache.Token.ThrowIfCancellationRequested();
                analyzed.TableHints = QueryTable.Hints(source, cache);
                if (DisabledQueryRules.Count < DiagnosticRuleCatalog.LocalQueries.Count)
                {
                    var local = QueryParameters.Check(source, cache);
                    if (local.Count != 0) analyzed.diagnostics = analyzed.diagnostics
                        .Concat(local.Where(item => !DisabledQueryRules.Contains(item.code))).ToArray();
                }
                return analyzed;
            });
            if (!IsDisposed) Receive(result, elapsed.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { AnalyzerFailed(error); }
        finally { awaitingReport = false; }
    }

    internal void RequestOutline(bool retryFailure = false)
    {
        if (retryFailure && CurrentOutline != null && outline.Symbols == null) outline = null;
        if (report == null || CurrentOutline != null || awaitingReport || awaitingOutline || awaitingCommand || applyingChange || ReadingOccurrences) return;
        awaitingOutline = true;
        pendingOutline = ReadOutline(revision);
    }

    async Task ReadOutline(int requestedRevision)
    {
        try
        {
            var symbols = await Task.Run(() =>
            {
                LogOutlineTiming("query started");
                var result = client.GetModuleSymbols(requestedRevision);
                LogOutlineTiming("query returned");
                return result;
            });
            if (!IsDisposed && report != null && revision == requestedRevision)
            {
                outline = new ModuleOutline(requestedRevision, symbols);
                Log("module outline r" + revision + " symbols=" + symbols.Length);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!IsDisposed && report != null && revision == requestedRevision)
            {
                outline = new ModuleOutline(requestedRevision, null);
                Log("module outline unavailable: " + error.Message);
            }
        }
        finally { awaitingOutline = false; }
        if (!IsDisposed && revision == requestedRevision && CurrentOutline != null && OutlineChanged != null)
            OutlineChanged();
    }

    internal string SourceFor(Report source)
    {
        if (source == null || !ReferenceEquals(report, source)) throw ChangedModule();
        return snapshot;
    }

    internal ModuleSelection CaptureSelection()
    {
        if (report == null) throw ChangedModule();
        var document = CurrentDocument(revision, snapshot);
        long epoch;
        if (!paintGate.TryCapture(out epoch)) throw ChangedModule();
        return ReadSelection(document, new FrameRead(paintGate, epoch));
    }

    internal ModuleSelection ReportSnapshot()
    {
        return new ModuleSelection(revision, snapshot, null);
    }

    internal async Task<bool> NavigateToSnapshot(ModuleSelection module, Span range, string kind)
    {
        await WaitForEditor();
        return !IsDisposed && module.Revision == revision && ReferenceEquals(module.Source, snapshot) &&
            NavigateToRange(range, null, null, kind);
    }

    internal ModuleSelection CaptureModule()
    {
        if (report == null) throw ChangedModule();
        CurrentDocument(revision, snapshot);
        return new ModuleSelection(revision, snapshot, new Span { start = new Position(),
            end = ModuleText.PositionAt(ModuleText.LineOffsets(snapshot), snapshot.Length) });
    }

    ModuleSelection ReadSelection(TextPatternRange document, FrameRead read)
    {
        var selected = read.Get(provider.GetSelection);
        if (selected.Length != 1) throw new InvalidOperationException("Выберите один фрагмент в редакторе модуля.");
        int start = read.Get(() => Prefix(read, document, selected[0], TextPatternRangeEndpoint.Start).GetText(-1)).Length;
        string selectedText = read.Get(() => selected[0].GetText(-1));
        if (start > snapshot.Length || selectedText.Length > snapshot.Length - start ||
            string.CompareOrdinal(snapshot, start, selectedText, 0, selectedText.Length) != 0) throw ChangedModule();
        int end = start + selectedText.Length;
        var lines = ModuleText.LineOffsets(snapshot);
        return new ModuleSelection(revision, snapshot, new Span {
            start = ModuleText.PositionAt(lines, start), end = ModuleText.PositionAt(lines, end)
        });
    }

    void TrackOccurrences(TextPatternRange document, long epoch, bool focused)
    {
        if (!focused || applyingChange)
        {
            occurrenceInput = -1;
            occurrencePosition = null;
            occurrenceRanges = null;
            return;
        }
        long input = navigation.CaretInput;
        if (occurrenceRevision != revision || occurrenceInput != input)
        {
            var position = ReadCaretPosition(document, new FrameRead(paintGate, epoch));
            if (input != navigation.CaretInput) return;
            if (occurrenceRevision != revision || !SamePosition(occurrencePosition, position))
            {
                occurrencePosition = position;
                occurrenceRanges = null;
                occurrenceDue = clock.ElapsedMilliseconds + 150;
            }
            occurrenceRevision = revision;
            occurrenceInput = input;
        }
        if (occurrencePosition != null && occurrenceRanges == null && !ReadingOccurrences &&
            !awaitingOutline && clock.ElapsedMilliseconds >= occurrenceDue)
            pendingOccurrences = ReadOccurrences(revision, occurrencePosition);
    }

    Position ReadCaretPosition(TextPatternRange document, FrameRead read)
    {
        try
        {
            var selection = read.Get(provider.GetSelection);
            if (selection.Length != 1 || read.Get(() => selection[0].CompareEndpoints(
                TextPatternRangeEndpoint.Start, selection[0], TextPatternRangeEndpoint.End)) != 0) return null;
            int offset = read.Get(() => Prefix(read, document, selection[0], TextPatternRangeEndpoint.Start).GetText(-1)).Length;
            return offset <= snapshot.Length ? ModuleText.PositionAt(ModuleText.LineOffsets(snapshot), offset) : null;
        }
        catch (InvalidOperationException) { return null; }
        catch (NotImplementedException) { return null; }
        catch (COMException) { return null; }
    }

    static bool SamePosition(Position first, Position second)
    {
        return first == second || (first != null && second != null && first.line == second.line && first.character == second.character);
    }

    async Task ReadOccurrences(int expectedRevision, Position position)
    {
        Span[] result;
        try { result = await Task.Run(() => client.GetHighlights(expectedRevision, position)); }
        catch (OperationCanceledException) { return; }
        catch (Exception error)
        {
            Log("document highlights unavailable: " + error.GetType().Name);
            result = new Span[0];
        }
        if (!IsDisposed && revision == expectedRevision && SamePosition(occurrencePosition, position))
            occurrenceRanges = result;
    }

    internal async Task<T> QueryModule<T>(int expectedRevision, Func<BslLanguageClient, T> query, bool metrics = false)
    {
        if (IsDisposed || report == null || revision != expectedRevision) throw ChangedModule();
        if (!metrics && loadingMetrics) await InterruptMetrics();
        if (awaitingReport || awaitingCommand || applyingChange)
            throw new InvalidOperationException("BSL Language Server занят. Повторите команду после завершения запроса.");
        awaitingCommand = true;
        loadingMetrics = metrics;
        try
        {
            if (awaitingOutline) await pendingOutline;
            if (ReadingOccurrences) await pendingOccurrences;
            if (IsDisposed || report == null || revision != expectedRevision) throw ChangedModule();
            var result = await Task.Run(() => query(client));
            if (IsDisposed || report == null || revision != expectedRevision) throw ChangedModule();
            return result;
        }
        finally
        {
            if (metrics && metricsStop != null) { metricsStop.Dispose(); metricsStop = null; metricsTask = null; }
            awaitingCommand = false;
            loadingMetrics = false;
        }
    }

    static InvalidOperationException ChangedModule()
    {
        return new InvalidOperationException("Открытый текст изменился или ещё не проверен. Повторите команду для текущего модуля.");
    }

    TextPatternRange CurrentDocument(int expectedRevision, string source)
    {
        if (IsDisposed || revision != expectedRevision || provider == null || GetForegroundWindow() != designer ||
            (!EditorHasFocus() && !Equals(FindEditor(), editor))) throw ChangedModule();
        var document = provider.DocumentRange;
        if (!string.Equals(document.GetText(-1), source, StringComparison.Ordinal)) throw ChangedModule();
        return document;
    }

    bool EditorHasFocus() { return EditorHasFocus(editor); }

    static bool EditorHasFocus(AutomationElement editor)
    {
        var focus = AutomationElement.FocusedElement;
        if (Equals(focus, editor)) return true;
        int editorProcessId = editor.Current.ProcessId;
        for (; focus != null && focus.Current.ProcessId == editorProcessId;
            focus = TreeWalker.RawViewWalker.GetParent(focus))
            if (focus.Equals(editor)) return true;
        return false;
    }

    internal event Action<ModuleSelection> FormatSelectionRequested;
    internal event Action<ModuleSelection> SignatureRequested;
    internal event Action<ModuleSelection> QueryParametersRequested;

    static readonly bool measurePerformance = Environment.GetEnvironmentVariable("BSL_REVIEW_BENCHMARK") == "1";

    internal static void LogFormatTiming(string stage)
    {
        if (measurePerformance) Log("format timing " + stage);
    }

    internal static void LogOutlineTiming(string stage)
    {
        if (measurePerformance) Log("outline timing " + stage);
    }

    internal void ActivatePreviewDialog(IntPtr dialog) { navigation.ActivatePreviewDialog(dialog); }

    internal event Action CompareRequested;

    void QueueEditorShortcut(EditorCommand command, DateTimeOffset requestedAt, bool alt)
    {
        bool format = command == EditorCommand.Format;
        if (System.Threading.Interlocked.Exchange(ref shortcutPending, 1) != 0) return;
        preparingFormatShortcut = true;
        long input = navigation.CaretInput;
        var requestedEditor = editor;
        try
        {
            BeginInvoke((Action)(async () =>
            {
                try
                {
                    if (loadingMetrics) await InterruptMetrics();
                    if (alt)
                    {
                        if (format) LogFormatTiming("released=" + requestedAt.ToString("O"));
                        // Allow the native menu to handle Alt release.
                        await Task.Delay(15);
                    }
                    if (!CanRunEditorShortcut(requestedEditor) || input != navigation.CaretInput) return;
                    if (alt && !EditorHasFocus())
                    {
                        var active = FindEditor();
                        if (active != null && !Equals(active, requestedEditor)) return;
                        NativeModuleInput.DismissMenu();
                        input = navigation.CaretInput;
                    }
                    long deadline = clock.ElapsedMilliseconds + 2 * ViewportPaintGate.SettleMilliseconds;
                    long epoch;
                    while (!paintGate.TryCapture(out epoch) || !EditorHasFocus())
                    {
                        if (clock.ElapsedMilliseconds >= deadline) return;
                        await Task.Delay(15);
                        if (!CanRunEditorShortcut(requestedEditor) || input != navigation.CaretInput) return;
                    }
                    var read = new FrameRead(paintGate, epoch);
                    var document = provider.DocumentRange;
                    ObserveText(read.Get(() => document.GetText(-1)), navigation.LastInput);
                    var selection = ReadSelection(document, read);
                    if (input != navigation.CaretInput) return;
                    preparingFormatShortcut = false;
                    if (report == null)
                    {
                        // The explicit command finishes the current word. Share any
                        // in-flight request, then analyze exactly the captured text.
                        while (awaitingReport || awaitingOutline || ReadingOccurrences)
                        {
                            await (awaitingReport ? pendingAnalysis : awaitingOutline ? pendingOutline : pendingOccurrences);
                            if (!CanRunEditorShortcut(requestedEditor) || revision != selection.Revision ||
                                input != navigation.CaretInput) return;
                        }
                        if (report == null)
                        {
                            if (requested == revision) return;
                            BeginAnalysis();
                            await pendingAnalysis;
                        }
                        if (!CanRunEditorShortcut(requestedEditor) || input != navigation.CaretInput || report == null) return;
                        ValidateSelection(selection);
                    }
                    if (!CanRunEditorShortcut(requestedEditor) || input != navigation.CaretInput || report == null) return;
                    if (!EditorHasFocus() || revision != selection.Revision) return;
                    if (command == EditorCommand.Compare)
                    {
                        if (CompareRequested != null) CompareRequested();
                        return;
                    }
                    var dispatch = format ? FormatSelectionRequested :
                        command == EditorCommand.QueryParameters ? QueryParametersRequested : SignatureRequested;
                    if (format) LogFormatTiming("editor ready");
                    if (dispatch != null) dispatch(selection);
                }
                catch (ElementNotAvailableException) { }
                catch (OperationCanceledException) { }
                catch (COMException) { }
                catch (InvalidOperationException error) { Log("editor shortcut: " + error.Message); }
                finally { preparingFormatShortcut = false; System.Threading.Interlocked.Exchange(ref shortcutPending, 0); }
            }));
        }
        catch (InvalidOperationException)
        {
            preparingFormatShortcut = false;
            System.Threading.Interlocked.Exchange(ref shortcutPending, 0);
        }
    }

    bool CanRunEditorShortcut(AutomationElement expected)
    {
        return !IsDisposed && expected != null && Equals(editor, expected) && provider != null && !awaitingCommand && !applyingChange &&
            !DiagnosticsPopupVisible && GetForegroundWindow() == designer;
    }

    internal void ValidateSelection(ModuleSelection expected)
    {
        var actual = CaptureSelection();
        if (actual.Revision != expected.Revision || !SamePosition(actual.Range.start, expected.Range.start) ||
            !SamePosition(actual.Range.end, expected.Range.end)) throw ChangedModule();
    }

    internal async Task ApplyChange(int expectedRevision, string source, ModuleChange change, string reason)
    {
        if (applyingChange) throw ChangedModule();
        applyingChange = true;
        IDataObject clipboard = null;
        uint clipboardVersion = 0;
        bool restoreClipboard = false;
        try
        {
            var document = CurrentDocument(expectedRevision, source);
            if (!EditorHasFocus()) editor.SetFocus();
            if (!EditorHasFocus()) throw ChangedModule();
            long epoch;
            if (!paintGate.TryCapture(out epoch)) throw ChangedModule();
            var read = new FrameRead(paintGate, epoch);
            var target = DiagnosticRange(snapshot, read, document, change.Start, change.End);
            if (target == null) throw ChangedModule();
            if (change.After.Length != 0)
            {
                clipboard = Clipboard.GetDataObject();
                var payload = new DataObject();
                payload.SetData(DataFormats.UnicodeText, true, change.After);
                using (var historyMarker = new MemoryStream(new byte[] { 1 }))
                {
                    payload.SetData("ExcludeClipboardContentFromMonitorProcessing", false, historyMarker);
                    Clipboard.SetDataObject(payload, true);
                }
                clipboardVersion = GetClipboardSequenceNumber();
                restoreClipboard = true;
            }

            target.Select();
            occurrenceInput = -1;
            var selection = provider.GetSelection();
            if (selection.Length != 1 || selection[0].CompareEndpoints(TextPatternRangeEndpoint.Start, target, TextPatternRangeEndpoint.Start) != 0 ||
                selection[0].CompareEndpoints(TextPatternRangeEndpoint.End, target, TextPatternRangeEndpoint.End) != 0 ||
                !EditorHasFocus() || GetForegroundWindow() != designer || document.GetText(-1) != source ||
                (restoreClipboard && GetClipboardSequenceNumber() != clipboardVersion)) throw ChangedModule();

            paintGate.Navigate(null);
            NativeModuleInput.CheckEditModifiers();
            bool paste = restoreClipboard;
            // SendInput queues the paste. A late Ctrl+V must still find its payload.
            restoreClipboard = false;
            History.Record(source, reason);
            NativeModuleInput.ReplaceSelection(paste);
            string expected = source.Substring(0, change.Start) + change.After + source.Substring(change.End);
            var originalProvider = provider;
            for (int attempt = 0; attempt < 15; attempt++)
            {
                await Task.Delay(60);
                if (IsDisposed || GetForegroundWindow() != designer || !EditorHasFocus()) break;
                if (originalProvider.DocumentRange.GetText(-1) == expected)
                {
                    restoreClipboard = paste;
                    nextSourceRead = 0;
                    Log("module edit applied r" + expectedRevision);
                    return;
                }
            }
            throw new InvalidOperationException("Конфигуратор не подтвердил ожидаемый результат. Проверьте текст перед повтором.");
        }
        finally
        {
            try
            {
                if (restoreClipboard && GetClipboardSequenceNumber() == clipboardVersion)
                {
                    if (clipboard == null) Clipboard.Clear();
                    else Clipboard.SetDataObject(clipboard, true);
                }
            }
            finally { applyingChange = false; }
        }
    }

    void AnalyzerFailed(Exception error)
    {
        if (IsDisposed) return;
        var exitCode = client.ExitCode;
        string reason = exitCode.HasValue ? JavaExitMessage(exitCode.Value)
            : error is TimeoutException ? "BSL Language Server не ответил вовремя."
            : error is System.ComponentModel.Win32Exception ? "Не удалось запустить Java."
            : "BSL Language Server остановил анализ.";
        Stop(reason, true, error);
    }

    static string JavaExitMessage(int exitCode)
    {
        return "Java завершилась (код " + exitCode + ").";
    }

    void Stop(string reason, bool canRetry = true, Exception error = null)
    {
        if (IsDisposed || StopReason != null) return;
        StopReason = reason;
        CanRetry = canRetry;
        ClearFrame();
        try
        {
            Log("Analysis stopped: " + reason);
            if (error != null) Log(error.ToString());
        }
        finally { Close(); }
    }

    static TextPatternRange Prefix(FrameRead read, TextPatternRange document, TextPatternRange range,
        TextPatternRangeEndpoint endpoint)
    {
        var prefix = read.Get(document.Clone);
        read.Call(() => prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, range, endpoint));
        return prefix;
    }

    static TextPatternRange Endpoint(string snapshot, FrameRead read, TextPatternRange document, int offset)
    {
        var prefix = Prefix(read, document, document, TextPatternRangeEndpoint.Start);
        read.Get(() => prefix.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, offset));
        for (int attempt = 0; attempt < 5; attempt++)
        {
            string actual = read.Get(() => prefix.GetText(-1));
            if (actual.Length == offset && snapshot.StartsWith(actual, StringComparison.Ordinal))
            {
                read.Call(() => prefix.MoveEndpointByRange(TextPatternRangeEndpoint.Start, prefix, TextPatternRangeEndpoint.End));
                return prefix;
            }
            if (read.Get(() => prefix.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character,
                offset - actual.Length)) == 0) break;
        }
        return null;
    }

    static TextPatternRange DiagnosticRange(string snapshot, FrameRead read, TextPatternRange document, int start, int end)
    {
        var range = Endpoint(snapshot, read, document, start);
        if (range == null) return null;

        int length = end - start;
        string expected = snapshot.Substring(start, length);
        if (length != 0) read.Get(() => range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, length));
        if (read.Get(() => range.GetText(-1)) == expected) return range;

        // UI Automation character units can differ from LSP UTF-16 offsets.
        var right = Endpoint(snapshot, read, document, end);
        if (right == null) return null;
        read.Call(() => range.MoveEndpointByRange(TextPatternRangeEndpoint.End, right, TextPatternRangeEndpoint.End));
        return read.Get(() => range.GetText(-1)) == expected ? range : null;
    }

    internal bool NavigateToDiagnostic(Report source, Diagnostic item)
    {
        return source != null && ReferenceEquals(report, source) && item != null &&
            NavigateToRange(item.range, item.code, item.message, "diagnostic",
                span => !OnlyNewRemarks || newRemarks.IncludesSpan(item, span));
    }

    internal bool NavigateToSymbol(ModuleOutline source, ModuleSymbol item)
    {
        return source != null && ReferenceEquals(CurrentOutline, source) && item != null &&
            NavigateToRange(item.selectionRange, null, null, "symbol");
    }

    internal bool NavigateToDefinition(ModuleSelection source, Span definition)
    {
        return source != null && source.Revision == revision && ReferenceEquals(source.Source, snapshot) &&
            NavigateToRange(definition, null, null, "definition");
    }

    bool NavigateToRange(Span range, string code, string message, string kind, Func<TypoDisplaySpan.Span, bool> include = null)
    {
        if (provider == null || GetForegroundWindow() != designer || range == null) return false;
        try
        {
            var document = CurrentDocument(revision, snapshot);
            var lines = ModuleText.LineOffsets(snapshot);
            int start = ModuleText.Offset(lines, snapshot, range.start);
            int end = ModuleText.Offset(lines, snapshot, range.end);
            long epoch;
            if (start < 0 || end < start || !paintGate.TryCapture(out epoch)) return false;
            var spans = TypoDisplaySpan.Resolve(snapshot, start, end, code, message);
            if (include != null) spans = spans.Where(include);
            var matches = spans.Take(1).ToArray();
            if (matches.Length == 0) return false;
            var read = new FrameRead(paintGate, epoch);
            var target = DiagnosticRange(snapshot, read, document, matches[0].Start, matches[0].End);
            if (target == null || GetForegroundWindow() != designer ||
                !string.Equals(read.Get(() => document.GetText(-1)), snapshot, StringComparison.Ordinal)) return false;

            paintGate.Navigate(null);
            // Configurator scrolls to the selection. Its provider does not implement ScrollIntoView.
            target.Select();
            Log(kind + " navigation r" + revision + " line=" + (range.start.line + 1));
            return true;
        }
        catch (ElementNotAvailableException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (FrameSupersededException) { return false; }
        catch (NotImplementedException) { return false; }
        catch (COMException) { return false; }
    }

    internal static Rectangle LineMarkBox(int left, int top, int height, int dpi)
    {
        return new Rectangle(left, top, Math.Max(1, (16 * dpi + 48) / 96), height);
    }

    internal static void PaintLineMark(Graphics graphics, Rectangle box, LineChange change)
    {
        if ((change & LineChange.Added) != 0) graphics.FillRectangle(Brushes.LightGreen, box);
        if ((change & LineChange.Modified) != 0) graphics.FillRectangle(Brushes.DodgerBlue, box);
        int thickness = Math.Min(box.Height, Math.Max(2, (box.Width * 3 + 8) / 16));
        if ((change & LineChange.DeletedBefore) != 0)
            graphics.FillRectangle(Brushes.Crimson, box.Left, box.Top, box.Width, thickness);
        if ((change & LineChange.DeletedAfter) != 0)
            graphics.FillRectangle(Brushes.Crimson, box.Left, box.Bottom - thickness, box.Width, thickness);
    }


    // One layout job owns all UIA ranges for a viewport. Only the UI thread publishes results.
    sealed class FrameLayout
    {
        internal readonly long Epoch;
        readonly int revision;
        readonly AutomationElement editor, root;
        readonly TextPattern provider;
        readonly ViewportNavigation navigation;
        readonly ViewportPaintGate paintGate;
        readonly int DeviceDpi;
        readonly string snapshot;
        readonly Diagnostic[] DisplayedRemarks, tableHints;
        readonly NewRemarks newRemarks;
        readonly bool InlineRemarks, OnlyNewRemarks;
        readonly Span[] occurrenceRanges;
        readonly AnalysisInput input;
        readonly bool active;
        internal System.Windows.Rect surface;
        internal Rectangle clip;
        internal int candidates;
        internal List<Marker> next;
        internal List<Rectangle> nextOccurrences;
        internal Dictionary<Rectangle, LineChange> nextLines;

        internal FrameLayout(LivePreview view, long epoch, bool designerActive)
        {
            Epoch = epoch;
            active = designerActive;
            editor = view.editor;
            root = view.root;
            revision = view.revision;
            provider = view.provider;
            navigation = view.navigation;
            paintGate = view.paintGate;
            DeviceDpi = view.DeviceDpi;
            snapshot = view.snapshot;
            DisplayedRemarks = view.DisplayedRemarks;
            tableHints = view.report.TableHints;
            newRemarks = view.newRemarks;
            InlineRemarks = view.InlineRemarks;
            OnlyNewRemarks = view.OnlyNewRemarks;
            occurrenceRanges = view.CurrentOccurrences;
            input = view.lastReadInput;
            // A completed job can hand its expensive text ranges to the next job.
            // Do not reuse hit tests when focus or occlusion might have changed.
            var previous = view.layout;
            if (previous != null && previous.Epoch == epoch && previous.revision == revision &&
                previous.provider == provider && ReferenceEquals(previous.snapshot, snapshot))
            {
                markerRanges = previous.markerRanges;
                viewportOffsets = previous.viewportOffsets;
                frameLines = previous.frameLines;
            }
        }

        internal bool Matches(LivePreview view, long epoch, bool designerActive)
        {
            return Epoch == epoch && active == designerActive && revision == view.revision &&
                ReferenceEquals(editor, view.editor) && provider == view.provider && DeviceDpi == view.DeviceDpi &&
                input == navigation.LastInput && ReferenceEquals(snapshot, view.snapshot) &&
                DisplayedRemarks == view.DisplayedRemarks && tableHints == view.report.TableHints && newRemarks == view.newRemarks &&
                InlineRemarks == view.InlineRemarks && OnlyNewRemarks == view.OnlyNewRemarks &&
                occurrenceRanges == view.CurrentOccurrences;
        }

        // 1C exposes the editor as a virtual document, often with no HWND of its own.
        // Validate the UIA hierarchy once per frame before relying on WindowFromPoint.
        bool? directSurface;

        bool Hit(double x, double y, FrameRead read)
        {
            read.Check();
            if (!navigation.IsOverDesigner(x, y)) return false;
            if (DisplayedRemarks.Length + tableHints.Length < 4 || !surface.Contains(x, y) || !navigation.IsDesignerSurface(x, y))
                return IsEditorAt(navigation, editor, x, y, read);
            if (!directSurface.HasValue)
            {
                bool matches = IsEditorAt(navigation, editor, x, y, read);
                directSurface = matches && UnobstructedDocument(read);
                return matches;
            }
            return directSurface.Value || IsEditorAt(navigation, editor, x, y, read);
        }

        bool UnobstructedDocument(FrameRead read)
        {
            try
            {
                var node = editor;
                bool backingPane = false;
                var request = new CacheRequest();
                request.Add(AutomationElement.BoundingRectangleProperty);
                request.Add(AutomationElement.ControlTypeProperty);
                request.Add(AutomationElement.IsOffscreenProperty);
                var children = TreeScope.Children;
                var all = System.Windows.Automation.Condition.TrueCondition;
                if (read.Get(() => node.FindFirst(children, all)) != null) return false;
                for (int depth = 0; depth < 16; depth++)
                {
                    var parent = read.Get(() => TreeWalker.RawViewWalker.GetParent(node));
                    if (parent == null) return false;
                    var bounds = read.Get(() => parent.Current.BoundingRectangle);
                    if (!bounds.Contains(surface)) return false;
                    AutomationElementCollection siblings;
                    using (request.Activate()) siblings = read.Get(() => parent.FindAll(children, all));
                    bool found = false;
                    foreach (AutomationElement sibling in siblings)
                    {
                        if (sibling.Equals(node)) { found = true; continue; }
                        if (sibling.Cached.IsOffscreen) continue;
                        var rect = sibling.Cached.BoundingRectangle;
                        if (!rect.IntersectsWith(surface)) continue;
                        // Some builds expose the editor frame as an empty pane beside the document.
                        if (depth == 0 && rect == bounds && sibling.Cached.ControlType == ControlType.Pane &&
                            read.Get(() => sibling.FindFirst(children, all)) == null) continue;
                        if (sibling.Cached.ControlType == ControlType.Pane && CanBeBackingPane(depth, rect, surface))
                        {
                            backingPane = true;
                            continue;
                        }
                        return false;
                    }
                    if (!found) return false;
                    if (parent.Equals(root))
                    {
                        // A full-size pane can also be in front. Verify the editor at separated
                        // points. Partial overlaps always use the per-point UIA path above.
                        if (!backingPane) return true;
                        int verified = 0;
                        foreach (var point in new[] {
                            new System.Windows.Point(surface.Left + 36, surface.Top + 12),
                            new System.Windows.Point(surface.Right - 36, surface.Bottom - 28),
                            new System.Windows.Point(surface.Left + surface.Width / 2, surface.Top + surface.Height / 2),
                            new System.Windows.Point(surface.Right - 36, surface.Top + 12),
                            new System.Windows.Point(surface.Left + 36, surface.Bottom - 28) })
                        {
                            // External windows are already rejected by Hit at every point.
                            if (!navigation.IsDesignerSurface(point.X, point.Y)) continue;
                            if (!IsEditorAt(navigation, editor, point.X, point.Y, read)) return false;
                            verified++;
                        }
                        return verified >= 3;
                    }
                    node = parent;
                }
            }
            catch (InvalidOperationException) { }
            catch (COMException) { }
            catch (NotSupportedException) { }
            return false;
        }

        internal void Calculate()
        {
            var read = new FrameRead(paintGate, Epoch);
            var document = read.Get(() => provider.DocumentRange);
            surface = read.Get(() => editor.Current.BoundingRectangle);
            if (surface.IsEmpty || surface.Width < 2 || surface.Height < 2) { clip = Rectangle.Empty; return; }
            clip = Rectangle.FromLTRB((int)surface.Left, (int)surface.Top, (int)surface.Right, (int)surface.Bottom);
            if (frameLines == null) frameLines = ModuleText.LineOffsets(snapshot);
            var visible = read.Get(provider.GetVisibleRanges).Select(range => new {
                Start = ViewportOffset(read, document, range, TextPatternRangeEndpoint.Start),
                End = ViewportOffset(read, document, range, TextPatternRangeEndpoint.End)
            }).ToArray();
            var lineOffsets = frameLines;
            directSurface = null;
            int viewportStart = 0, viewportEnd = snapshot.Length;
            bool useViewport = (visible.Length == 0 ||
                (visible.Length == 1 && visible[0].Start == 0 && visible[0].End == snapshot.Length))
                && TryGetViewport(read, document, clip, lineOffsets, out viewportStart, out viewportEnd);
            candidates = 0;
            next = new List<Marker>();
            var displayedTypos = new HashSet<Tuple<int, int, string>>();
            foreach (var diagnostic in DisplayedRemarks.Concat(tableHints))
            {
                if (diagnostic.range == null) continue;
                int start = ModuleText.Offset(lineOffsets, snapshot, diagnostic.range.start);
                int end = ModuleText.Offset(lineOffsets, snapshot, diagnostic.range.end);
                if (start < 0 || end < start) continue;
                if (start == end && end < snapshot.Length && snapshot[end] != '\n') end++;
                if (useViewport && (start >= viewportEnd || end <= viewportStart)) continue;
                foreach (var span in TypoDisplaySpan.Resolve(snapshot, start, end, diagnostic.code, diagnostic.message))
                {
                    if (!diagnostic.HoverOnly && OnlyNewRemarks && !newRemarks.IncludesSpan(diagnostic, span)) continue;
                    if (useViewport)
                    {
                        if (span.Start >= viewportEnd || span.End <= viewportStart) continue;
                    }
                    else if (visible.Length != 0 && !visible.Any(range => span.Start < range.End && span.End > range.Start))
                        continue;
                    if (diagnostic.code == "Typo" && !displayedTypos.Add(Tuple.Create(span.Start, span.End, diagnostic.message)))
                        continue;
                    candidates++;
                    foreach (var box in EditorBoxes(read, document, clip, span.Start, span.End))
                        next.Add(new Marker { Diagnostic = diagnostic, Bounds = box, Start = span.Start });
                }
            }

            if (InlineRemarks && DisplayedRemarks.Length > 0)
            {
                var rows = new Dictionary<int, Rectangle>();
                if (directSurface == true && next.Count > 1)
                {
                    try
                    {
                        foreach (var rect in read.Get(document.GetBoundingRectangles)) IncludeRow(rows, rect);
                    }
                    catch (NotSupportedException) { rows.Clear(); }
                    catch (COMException) { rows.Clear(); }
                }
                int unit = Math.Max(12, DeviceDpi / 7);
                foreach (var row in next.GroupBy(m => m.Bounds.Top))
                {
                    var mark = row.Where(m => !m.Diagnostic.HoverOnly && !string.IsNullOrWhiteSpace(m.Diagnostic.message))
                        .OrderBy(m => InlinePriority(m.Diagnostic.severity)).ThenBy(m => m.Bounds.Left).FirstOrDefault();
                    if (mark == null) continue;
                    int end = snapshot.IndexOf('\n', mark.Start);
                    if (end < 0) end = snapshot.Length;
                    if (end > 0 && snapshot[end - 1] == '\r') end--;
                    if (end <= mark.Start || char.IsSurrogate(snapshot[end - 1])) continue;
                    Rectangle last;
                    if (!rows.TryGetValue(mark.Bounds.Top, out last) || !last.Contains(mark.Bounds) ||
                        last.Height != mark.Bounds.Height || !clip.Contains(last) ||
                        !Hit(last.Right - 1, last.Top + last.Height / 2, read))
                        last = EditorBoxes(read, document, clip, end - 1, end).FirstOrDefault();
                    if (last.IsEmpty || last.Right + 11 * unit > clip.Right ||
                        !Hit(clip.Right - 2 * unit - 1, last.Top + last.Height / 2, read)) continue;
                    mark.Label = InlineArea(last, mark.Bounds, clip, unit);
                }
            }

            nextOccurrences = new List<Rectangle>();
            if (occurrenceRanges != null)
            {
                foreach (var range in occurrenceRanges)
                {
                    if (range == null) continue;
                    int start = ModuleText.Offset(lineOffsets, snapshot, range.start);
                    int end = ModuleText.Offset(lineOffsets, snapshot, range.end);
                    if (start < 0 || end <= start || (useViewport && (start >= viewportEnd || end <= viewportStart))) continue;
                    if (!useViewport && visible.Length != 0 && !visible.Any(span => start < span.End && end > span.Start)) continue;
                    nextOccurrences.AddRange(EditorBoxes(read, document, clip, start, end));
                }
            }

            nextLines = new Dictionary<Rectangle, LineChange>();
            if (newRemarks != null && newRemarks.Lines.Count != 0)
            {
                if (blankClip != clip) { blankRows.Clear(); blankClip = clip; }
                foreach (var pair in newRemarks.Lines)
                {
                    int line = pair.Key;
                    int start = lineOffsets[line];
                    int end = line + 1 < lineOffsets.Length ? lineOffsets[line + 1] : snapshot.Length;
                    if (useViewport && (start > viewportEnd || (end <= viewportStart && start != end))) continue;
                    if (!useViewport && visible.Length != 0 &&
                        !visible.Any(v => start <= v.End && (end > v.Start || start == end))) continue;
                    var bounds = LineMarkBounds(read, document, clip, start, end);
                    if (!bounds.IsEmpty) nextLines[bounds] = pair.Value;
                }
            }

            read.Check();
        }

        readonly Dictionary<int, Rectangle> blankRows = new Dictionary<int, Rectangle>();
        Rectangle blankClip;
        int[] frameLines;
        readonly Dictionary<Tuple<int, int>, TextPatternRange> markerRanges = new Dictionary<Tuple<int, int>, TextPatternRange>();
        // Endpoints returned by UIA can be compared without copying their text through UIA.
        readonly List<KeyValuePair<TextPatternRange, int>> viewportOffsets = new List<KeyValuePair<TextPatternRange, int>>();

        int ViewportOffset(FrameRead read, TextPatternRange document, TextPatternRange range, TextPatternRangeEndpoint endpoint)
        {
            foreach (var cached in viewportOffsets)
                if (read.Get(() => cached.Key.CompareEndpoints(TextPatternRangeEndpoint.End, range, endpoint)) == 0)
                    return cached.Value;
            var prefix = Prefix(read, document, range, endpoint);
            int offset = read.Get(() => prefix.GetText(-1)).Length;
            if (viewportOffsets.Count >= 16) viewportOffsets.RemoveAt(0);
            viewportOffsets.Add(new KeyValuePair<TextPatternRange, int>(prefix, offset));
            return offset;
        }

        bool TryGetViewport(FrameRead read, TextPatternRange document, Rectangle surface, int[] lines,
            out int start, out int end)
        {
            start = end = 0;
            double x = surface.Left + Math.Min(32, surface.Width / 2);
            double top = surface.Top + 3;
            double bottom = surface.Bottom - 3;
            if (!Hit(x, bottom, read)) bottom = surface.Bottom - 22;
            if (top >= bottom || !Hit(x, top, read) || !Hit(x, bottom, read))
                return false;

            try
            {
                var first = read.Get(() => provider.RangeFromPoint(new System.Windows.Point(x, top)));
                var last = read.Get(() => provider.RangeFromPoint(new System.Windows.Point(x, bottom)));
                if (first == null || last == null) return false;
                int firstOffset = ViewportOffset(read, document, first, TextPatternRangeEndpoint.Start);
                int lastOffset = ViewportOffset(read, document, last, TextPatternRangeEndpoint.Start);
                if (firstOffset > lastOffset || lastOffset > snapshot.Length) return false;

                int firstLine = Array.BinarySearch(lines, firstOffset);
                if (firstLine < 0) firstLine = ~firstLine - 1;
                int lastLine = Array.BinarySearch(lines, lastOffset);
                if (lastLine < 0) lastLine = ~lastLine - 1;
                start = lines[Math.Max(firstLine - 1, 0)];
                end = lastLine + 2 < lines.Length ? lines[lastLine + 2] : snapshot.Length;
                return true;
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        Rectangle LineMarkBounds(FrameRead read, TextPatternRange document, Rectangle clip, int start, int end)
        {
            if (end > start && snapshot[end - 1] == '\n') end--;
            if (end > start && snapshot[end - 1] == '\r') end--;
            var range = CachedRange(read, document, start, end);
            if (range == null) return Rectangle.Empty;
            foreach (var rect in read.Get(range.GetBoundingRectangles))
            {
                if (rect.IsEmpty || rect.Height < 3 || rect.Top < clip.Top || rect.Bottom > clip.Bottom) continue;
                var box = LineMarkBox(clip.Left, (int)rect.Top, (int)rect.Height, DeviceDpi);
                if (Hit(box.Left + box.Width / 2, box.Top + box.Height / 2, read)) return box;
            }
            if (start != end) return Rectangle.Empty;

            // Empty rows may expose no bounding rectangle. Locate the vertical interval
            // whose hit test returns this exact insertion point. Folded rows have none.
            Rectangle blank;
            if (!blankRows.TryGetValue(start, out blank))
            {
                try
                {
                    int top = RowEdge(read, clip, range, false);
                    int bottom = RowEdge(read, clip, range, true);
                    int height = Math.Min(bottom - top, Math.Max(12, DeviceDpi / 5));
                    blank = height < 3 ? Rectangle.Empty : LineMarkBox(clip.Left, top, height, DeviceDpi);
                    blankRows[start] = blank;
                }
                catch (ArgumentException) { return Rectangle.Empty; }
                catch (InvalidOperationException) { return Rectangle.Empty; }
            }
            return !blank.IsEmpty && Hit(blank.Left + blank.Width / 2, blank.Top + blank.Height / 2, read)
                ? blank : Rectangle.Empty;
        }

        int RowEdge(FrameRead read, Rectangle clip, TextPatternRange target, bool bottom)
        {
            int low = clip.Top, high = clip.Bottom;
            while (low < high)
            {
                int y = low + (high - low) / 2;
                var point = new System.Windows.Point(clip.Left + Math.Min(32, clip.Width / 2), y);
                var hit = read.Get(() => provider.RangeFromPoint(point));
                if (hit == null) return clip.Bottom;
                int order = read.Get(() => hit.CompareEndpoints(TextPatternRangeEndpoint.Start, target, TextPatternRangeEndpoint.Start));
                if (order < 0 || (bottom && order == 0)) low = y + 1;
                else high = y;
            }
            return low;
        }

        // Only use direct offsets when the provider confirms both the prefix and the exact token.
        bool useDirectOffsets = true;
        TextPatternRange DirectRange(FrameRead read, TextPatternRange document, int start, int end)
        {
            if (!useDirectOffsets || end <= start) return null;
            var range = read.Get(document.Clone);
            if (end < snapshot.Length)
                read.Get(() => range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, end - snapshot.Length));
            string prefix = read.Get(() => range.GetText(-1));
            if (prefix.Length == end && snapshot.StartsWith(prefix, StringComparison.Ordinal))
            {
                read.Get(() => range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, start));
                if (read.Get(() => range.GetText(-1)) == snapshot.Substring(start, end - start)) return range;
            }
            useDirectOffsets = false;
            return null;
        }

        TextPatternRange CachedRange(FrameRead read, TextPatternRange document, int start, int end)
        {
            var key = Tuple.Create(start, end);
            TextPatternRange range;
            if (markerRanges.TryGetValue(key, out range)) return range;
            try { range = DirectRange(read, document, start, end); }
            catch (ArgumentException) { useDirectOffsets = false; range = null; }
            catch (NotSupportedException) { useDirectOffsets = false; range = null; }
            if (range == null) range = DiagnosticRange(snapshot, read, document, start, end);
            if (range != null) markerRanges[key] = range;
            return range;
        }

        IEnumerable<Rectangle> EditorBoxes(FrameRead read, TextPatternRange document, Rectangle clip, int start, int end)
        {
            var range = CachedRange(read, document, start, end);
            if (range == null) yield break;
            foreach (var rect in read.Get(range.GetBoundingRectangles))
            {
                var box = Rectangle.Intersect(clip, Rectangle.FromLTRB(
                    (int)rect.Left, (int)rect.Top, (int)rect.Right, (int)rect.Bottom));
                int leftEdge = box.Left, rightEdge = box.Right;
                int centerY = box.Top + box.Height / 2;
                if (box.Height >= 2 && VisibleDiagnosticSpan.TryClip(
                    ref leftEdge, ref rightEdge, x => Hit(x, centerY, read)))
                    yield return Rectangle.FromLTRB(leftEdge, box.Top, rightEdge, box.Bottom);
            }
        }

    }

    Span[] CurrentOccurrences
    {
        get { return occurrenceRevision == revision && occurrenceInput == navigation.CaretInput ? occurrenceRanges : null; }
    }

    FrameLayout layout;
    bool calculating;
    long nextLayout;

    static Marker[] HoverAt(List<Marker> visible, bool active)
    {
        var cursor = Cursor.Position;
        return visible.Where(item => active && item.Bounds.Contains(cursor))
            .GroupBy(item => item.Diagnostic).Select(group => group.First()).ToArray();
    }

    Point lastHoverPoint;
    bool lastHoverActive;
    List<Marker> lastHoverMarkers;
    void UpdateHover(bool active)
    {
        var cursor = Cursor.Position;
        if (active == lastHoverActive && cursor == lastHoverPoint && ReferenceEquals(lastHoverMarkers, markers)) return;
        lastHoverMarkers = markers;
        lastHoverPoint = cursor;
        lastHoverActive = active;
        var next = HoverAt(markers, active);
        if (hovered.SequenceEqual(next)) return;
        hovered = next;
        Invalidate();
        if (ReviewLog.Detailed) Log("hover r" + revision + " hover=" + hovered.Length + " viewport=" + pendingEpoch);
    }

    async void DrawFrame(long epoch, bool designerActive)
    {
        if (calculating) return;
        var job = layout;
        if (job == null || !job.Matches(this, epoch, designerActive))
        {
            layout = job = new FrameLayout(this, epoch, designerActive);
            nextLayout = 0;
        }
        long started = clock.ElapsedMilliseconds;
        long duration;
        if (started < nextLayout) return;
        calculating = true;
        try
        {
            await Task.Run((Action)job.Calculate);
            duration = clock.ElapsedMilliseconds - started;
        }
        catch (FrameSupersededException) { if (job == layout) layout = null; return; }
        catch (Exception error)
        {
            if (!(error is ElementNotAvailableException || error is COMException || error is InvalidOperationException ||
                error is ArgumentException || error is NotSupportedException)) throw;
            if (!IsDisposed && layout == job)
            {
                ClearFrame();
                Log("Frame calculation failed: " + error.GetType().Name);
            }
            return;
        }
        finally { calculating = false; }
        if (IsDisposed || Disposing || layout != job || !paintGate.IsCurrent(epoch) ||
            !job.Matches(this, epoch, GetForegroundWindow() == designer) || applyingChange || (awaitingCommand && !loadingMetrics))
        {
            if (layout == job) nextLayout = 0;
            return;
        }
        if (job.clip.IsEmpty) { ClearFrame(); return; }
        // Input and viewport events invalidate immediately. Poll again for external occlusion.
        nextLayout = clock.ElapsedMilliseconds + 1000;
        var next = job.next;
        var nextLines = job.nextLines;
        var nextOccurrences = job.nextOccurrences;
        var candidates = job.candidates;
        var clip = job.clip;
        var surface = job.surface;
        var underCursor = HoverAt(next, designerActive);
        if (!paintGate.IsCurrent(epoch)) return;
        navigation.SetEditorClickArea(new EditorClickArea(surface, DeviceDpi, epoch));
        var key = epoch + "|" + revision + "|" + clip + "|" + string.Join(";", next.Select(item => item.Bounds + item.Diagnostic.code + item.Label))
            + "|" + string.Join(";", nextOccurrences);
        if (nextLines.Count > 0) key += "|" + string.Join(";", nextLines);
        if (frame == key && markers.Select(m => m.Diagnostic).SequenceEqual(next.Select(m => m.Diagnostic))) return;
        frame = key;
        markers = next;
        occurrenceBoxes = nextOccurrences.ToArray();
        lineMarks = nextLines;
        hovered = underCursor;
        bool hasMarks = markers.Count > 0 || occurrenceBoxes.Length > 0 || lineMarks.Count > 0;
        pendingEpoch = hasMarks ? epoch : -1;
        if (!hasMarks) { if (Visible) Hide(); return; }
        if (Bounds != clip) Bounds = clip;
        if (!Visible) Show();
        PlaceAboveDesigner();
        Invalidate();
        if (ReviewLog.Detailed) Log("frame r" + revision + " marks=" + markers.Count + " hover=" + hovered.Length
            + " labels=" + next.Count(m => !m.Label.IsEmpty) + " candidates=" + candidates + " layoutMs=" + duration
            + " viewport=" + epoch + " occurrences=" + occurrenceBoxes.Length + " changes=" + lineMarks.Count);
    }

    void ClearFrame()
    {
        layout = null;
        navigation.SetEditorClickArea(null);
        occurrenceInput = -1;
        pendingEpoch = -1;
        if (Visible) Hide();
        frame = null;
    }

    protected override void WndProc(ref Message message)
    {
        const int paint = 0x000F;
        if (message.Msg == paint) renderedEpoch = -1;
        base.WndProc(ref message);
        // WinForms transfers the double buffer after OnPaint returns.
        if (message.Msg != paint || renderedEpoch < 0 || renderedEpoch != pendingEpoch
            || !paintGate.TryReveal(renderedEpoch)) return;
        if (paintedRevision == revision || !markers.Any(m => !m.Diagnostic.HoverOnly)) return;

        paintedRevision = revision;
        Log("first paint r" + revision + " marks=" + markers.Count + " labels=" + paintedLabels);
    }

    internal static bool DrawInlineLabel(Graphics graphics, Font font, Rectangle label, Diagnostic diagnostic)
    {
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        string text = diagnostic.message.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        // Measure the entire message. Ellipsis applies only to the final drawing rectangle.
        var size = TextRenderer.MeasureText(graphics, text, font, new Size(int.MaxValue, int.MaxValue), flags);
        if (size.Height > label.Height) return false;
        label.Width = Math.Min(label.Width, size.Width + 8);
        graphics.FillRectangle(Brushes.AliceBlue, label);
        label.Inflate(-3, 0);
        TextRenderer.DrawText(graphics, text, font, label,
            InlinePriority(diagnostic.severity) == 1 ? Color.Firebrick : Color.DarkSlateGray,
            flags | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);
        return true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (pendingEpoch < 0 || !paintGate.IsCurrent(pendingEpoch)) return;
        if (occurrenceBoxes.Length > 0 && occurrenceInput == navigation.CaretInput)
        {
            using (var pen = new Pen(Color.Teal))
                foreach (var box in occurrenceBoxes)
                    e.Graphics.DrawRectangle(pen, box.Left - Left, box.Top - Top, box.Width - 1, box.Height - 1);
        }
        foreach (var pair in lineMarks)
        {
            var box = pair.Key;
            box.Offset(-Left, -Top);
            PaintLineMark(e.Graphics, box, pair.Value);
        }
        paintedLabels = 0;
        foreach (var mark in markers)
        {
            if (mark.Diagnostic.HoverOnly) continue;
            var rect = mark.Bounds;
            rect.Offset(-Left, -Top);
            string severity = Convert.ToString(mark.Diagnostic.severity);
            var color = severity == "1" || severity == "Error" ? Color.Crimson
                : severity == "2" || severity == "Warning" ? Color.DarkOrange : Color.SteelBlue;
            var label = mark.Label;
            if (!label.IsEmpty)
            {
                label.Offset(-Left, -Top);
                if (DrawInlineLabel(e.Graphics, Font, label, mark.Diagnostic)) paintedLabels++;
            }
            using (var pen = new Pen(color, 1.5f))
            {
                if (mark.Wave == null)
                {
                    var points = new Point[rect.Width];
                    for (int x = 0; x < points.Length; x++)
                        points[x] = new Point(rect.Left + x, rect.Bottom - 3 + Math.Min(x % 6, 6 - x % 6));
                    mark.Wave = points;
                }
                if (mark.Wave.Length > 1) e.Graphics.DrawLines(pen, mark.Wave);
            }
        }
        if (hovered.Length > 0) DrawTooltip(e.Graphics);
        renderedEpoch = pendingEpoch;
    }

    void DrawTooltip(Graphics graphics)
    {
        int preferredWidth = (int)Math.Ceiling(460 * Math.Max(1f, Math.Max(tooltipTitle.SizeInPoints / 10f, tooltipBody.SizeInPoints / 9f)));
        int width = Math.Min(preferredWidth, ClientSize.Width - 8);
        if (width < 80 || ClientSize.Height < 24) return;
        var sections = hovered.Select(item => item.Diagnostic).ToArray();
        var anchor = hovered[0].Bounds;
        const TextFormatFlags flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
        var available = new Size(width - 20, int.MaxValue);
        int height = Math.Min(ClientSize.Height - 4, 16 + sections.Sum(item =>
            TextRenderer.MeasureText(item.message, tooltipTitle, available, flags).Height
            + TextRenderer.MeasureText(item.explanation ?? "", tooltipBody, available, flags).Height + 12));
        int left = Math.Max(4, Math.Min(anchor.Left - Left, ClientSize.Width - width - 4));
        int top = anchor.Bottom - Top + 6;
        if (top + height > ClientSize.Height) top = Math.Max(2, anchor.Top - Top - height - 6);
        using (var background = new SolidBrush(Color.FromArgb(255, 253, 241)))
            graphics.FillRectangle(background, left, top, width, height);
        graphics.DrawRectangle(Pens.DimGray, left, top, width, height);
        int y = top + 8;
        int bottom = top + height - 4;
        foreach (var item in sections)
        {
            if (y >= bottom) break;
            int titleHeight = TextRenderer.MeasureText(item.message, tooltipTitle, available, flags).Height;
            TextRenderer.DrawText(graphics, item.message, tooltipTitle, new Rectangle(left + 10, y, available.Width,
                Math.Min(titleHeight, bottom - y)), Color.Black, flags);
            y += titleHeight + 4;
            if (!string.IsNullOrWhiteSpace(item.explanation) && y < bottom)
            {
                int explanationHeight = TextRenderer.MeasureText(item.explanation, tooltipBody, available, flags).Height;
                TextRenderer.DrawText(graphics, item.explanation, tooltipBody, new Rectangle(left + 10, y, available.Width,
                    Math.Min(explanationHeight, bottom - y)), Color.FromArgb(55, 50, 45), flags);
                y += explanationHeight;
            }
            y += 8;
        }
    }
}
