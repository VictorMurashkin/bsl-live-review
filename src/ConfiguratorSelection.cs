using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using System.Threading.Tasks;

sealed class ConfiguratorWindow
{
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr window, StringBuilder title, int capacity);

    public readonly int Pid;
    public readonly IntPtr Handle;
    public readonly string BinPath;
    public readonly string Version;

    public ConfiguratorWindow(int pid, IntPtr handle, string binPath, string version)
    {
        Pid = pid;
        Handle = handle;
        BinPath = binPath;
        Version = version;
    }

    internal static ConfiguratorWindow FindByPid(int pid)
    {
        try
        {
            using (var process = Process.GetProcessById(pid))
                return FromWindow(process.MainWindowHandle);
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (Win32Exception) { return null; }
    }

    internal static ConfiguratorWindow FromWindow(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return null;
        var title = new StringBuilder(1024);
        if (GetWindowText(handle, title, title.Capacity) == 0 || !IsDesignerTitle(title.ToString())) return null;
        int pid;
        if (GetWindowThreadProcessId(handle, out pid) == 0) return null;
        try
        {
            using (var process = Process.GetProcessById(pid))
            {
                if (!process.ProcessName.Equals("1cv8", StringComparison.OrdinalIgnoreCase)) return null;
                var module = process.MainModule;
                return new ConfiguratorWindow(pid, handle, Path.GetDirectoryName(module.FileName),
                    module.FileVersionInfo.FileVersion);
            }
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (Win32Exception) { return null; }
    }

    internal static bool IsDesignerTitle(string title)
    {
        if (string.IsNullOrEmpty(title)) return false;
        var parts = title.Split(new[] { " - " }, StringSplitOptions.None);
        if (parts[0].Equals("1С:Предприятие", StringComparison.OrdinalIgnoreCase) ||
            parts[0].Equals("1C:Enterprise", StringComparison.OrdinalIgnoreCase)) return false;
        // A maximized editor puts its document caption before the application name.
        foreach (string part in parts)
            if (part.Equals("Конфигуратор", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("Designer", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static bool ShouldAttach(ConfiguratorWindow current, ConfiguratorWindow active)
    {
        return active != null && (current == null || current.Handle != active.Handle || current.Pid != active.Pid);
    }
}

sealed class DesignerConnection
{
    readonly Func<long> now;
    int delay;
    long retryAt;
    internal ConfiguratorWindow Pending { get; private set; }

    internal DesignerConnection(Func<long> now) { this.now = now; }

    internal void Reset()
    {
        Pending = null;
        delay = 0;
        retryAt = 0;
    }

    internal T Open<T>(ConfiguratorWindow target, Func<T> open) where T : class
    {
        if (ConfiguratorWindow.ShouldAttach(Pending, target)) Reset();
        if (now() < retryAt) return null;
        try
        {
            T result = open();
            if (result == null) throw new System.Windows.Automation.ElementNotAvailableException();
            Reset();
            return result;
        }
        catch (System.Windows.Automation.ElementNotAvailableException e) { Failed(target, e); }
        catch (COMException e) { Failed(target, e); }
        catch (UnauthorizedAccessException e) { Failed(target, e); }
        catch (TimeoutException e) { Failed(target, e); }
        return null;
    }

    void Failed(ConfiguratorWindow target, Exception error)
    {
        Pending = target;
        delay = delay == 0 ? 1000 : Math.Min(10000, delay * 2);
        retryAt = now() + delay;
        LivePreview.Log("UI Automation attach pid=" + target.Pid + " hwnd=" + target.Handle +
            " platform=" + target.Version + " " + error.GetType().Name + " HRESULT=0x" +
            error.HResult.ToString("X8") + " retryMs=" + delay);
    }
}

sealed class PreviewSession : ApplicationContext
{
    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")]
    static extern bool IsWindow(IntPtr window);

    readonly string java;
    readonly string configuration;
    readonly PreviewTray tray;
    readonly Icon appIcon;
    readonly Control dispatcher = new Control();
    readonly Timer requests = new Timer { Interval = 350 };
    bool diagnosticsShown;
    bool inlineRemarks;
    static readonly string InlinePath = Path.Combine(Path.GetDirectoryName(DiagnosticSettings.SettingsPath), "inline-remarks.txt");
    PreviewFonts fonts = PreviewFonts.Load(PreviewFonts.SettingsPath);
    FontSettingsDialog fontSettings;
    DiagnosticSettingsDialog diagnosticSettingsDialog;
    DiagnosticRuleCatalog diagnosticCatalog;
    DiagnosticSettings diagnosticSettings;
    readonly string diagnosticsPlacementFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BSL Live Review", "diagnostics-panel.txt");
    LivePreview preview;
    ConfiguratorWindow current;
    internal const string PreparingMessage = "Подготавливаем анализатор…";
    string stopReason;
    bool canRetry;
    Task preparation;
    bool followForeground;
    readonly DesignerConnection connection = new DesignerConnection(() => Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1000));
    DiagnosticsWindow diagnostics;
    Rectangle? diagnosticsPlacement;
    bool adjustingDiagnostics;
    bool closingDiagnostics;
    bool exiting;

    public PreviewSession(string java, string configuration, System.Threading.EventWaitHandle activation)
    {
        this.java = java;
        this.configuration = configuration;
        requests.Tick += (sender, args) =>
        {
            FollowActiveDesigner();
            UpdateStatus();
            if (activation.WaitOne(0)) tray.ShowCurrentStatus();
        };
        using (var iconStream = typeof(PreviewSession).Assembly.GetManifestResourceStream("BslLiveReview.ico"))
            appIcon = new Icon(iconStream, SystemInformation.SmallIconSize);
        dispatcher.CreateControl();
        try { inlineRemarks = File.Exists(InlinePath) && File.ReadAllText(InlinePath).Trim() == "1"; }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        EditorShortcuts.Current = EditorShortcuts.Load(EditorShortcuts.SettingsPath);
        tray = new PreviewTray(appIcon, PostToSession, Retry, ToggleDiagnostics, inlineRemarks, enabled =>
        {
            inlineRemarks = enabled;
            if (preview != null) preview.InlineRemarks = enabled;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(InlinePath));
                File.WriteAllText(InlinePath, enabled ? "1" : "0");
            }
            catch (IOException e) { LivePreview.Log(e.Message); }
            catch (UnauthorizedAccessException e) { LivePreview.Log(e.Message); }
        }, ShowFontSettings, ShowShortcuts,
            configuration == null ? (Action)ShowDiagnosticSettings : null, ExitThread, dpi => {
                var active = current;
                string runtime = "не определена";
                try { if (File.Exists(java)) runtime = FileVersionInfo.GetVersionInfo(java).ProductVersion; }
                catch (IOException) { }
                catch (Win32Exception) { }
                return PreviewTray.SupportInfo(active == null ? "нет подключения" : active.Version, runtime, dpi);
            });
    }

    void PostToSession(Action command)
    {
        try
        {
            dispatcher.BeginInvoke((MethodInvoker)(() =>
            {
                if (!exiting) command();
            }));
        }
        catch (InvalidOperationException) { }
    }

    public bool Start(int pid)
    {
        followForeground = pid == 0;
        var target = followForeground ? null : ConfiguratorWindow.FindByPid(pid);
        if (!followForeground && target == null)
            throw new InvalidOperationException("Открытый Конфигуратор с PID " + pid + " не найден.");

        PrepareJar();
        tray.Show();
        requests.Start();
        if (!followForeground) return Attach(target) || connection.Pending != null;
        FollowActiveDesigner();
        return true;
    }

    void FollowActiveDesigner()
    {
        var pending = connection.Pending;
        if (pending != null && !IsWindow(pending.Handle)) connection.Reset();
        if (!followForeground)
        {
            if (connection.Pending != null) Attach(connection.Pending);
            return;
        }
        IntPtr foreground = GetForegroundWindow();
        if (current != null && current.Handle == foreground && connection.Pending == null) return;
        var active = ConfiguratorWindow.FromWindow(foreground);
        if (active == null) return;
        if (ConfiguratorWindow.ShouldAttach(connection.Pending, active)) connection.Reset();
        if ((connection.Pending != null || ConfiguratorWindow.ShouldAttach(current, active)) && GetForegroundWindow() == foreground)
            Attach(active);
    }
    void PrepareJar()
    {
        preparation = Task.Run(() =>
        {
            LivePreview.Log("Preparing BSL LS JAR");
            using (var file = File.OpenRead(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, BslLanguageClient.JarName)))
                if (file.ReadByte() == -1) throw new InvalidDataException("Файл анализатора пуст.");
            LivePreview.Log("BSL LS JAR ready");
        });
        stopReason = null;
        canRetry = false;
        UpdateStatus();
    }

    internal static string PreparationError(Exception error)
    {
        if (error is FileNotFoundException || error is DirectoryNotFoundException)
            return "Файл анализатора не найден. Восстановите установку.";
        if (error is InvalidDataException)
            return "Файл анализатора пуст. Восстановите установку.";
        return "Не удалось прочитать файл анализатора.";
    }

    void UpdateStatus()
    {
        bool preparationFailed = preparation.IsFaulted;
        string message = connection.Pending != null ? "Нет доступа к окну Конфигуратора. Повторяем подключение…" : stopReason ?? (preview != null ? preview.StartupStatus
            : preparationFailed ? PreparationError(preparation.Exception.GetBaseException())
            : preparation.IsCompleted ? "Ожидаем активное окно Конфигуратора." : PreparingMessage);
        bool canRetryNow = connection.Pending != null || canRetry || preparationFailed;
        tray.UpdateStatus(message, canRetryNow, preview != null || diagnosticsShown, diagnosticsShown);
        UpdateDiagnostics();
    }

    void ToggleDiagnostics()
    {
        diagnosticsShown = !diagnosticsShown;
        if (diagnosticsShown)
        {
            diagnosticsPlacement = DiagnosticsPlacement.Load(diagnosticsPlacementFile);
            if (current != null && !IsIconic(current.Handle)) SetForegroundWindow(current.Handle);
        }
        else CloseDiagnostics();
        UpdateStatus();
    }

    void CreateDiagnostics()
    {
        diagnostics = new DiagnosticsWindow((source, item) =>
            preview != null && current != null && ReferenceEquals(preview.CurrentReport, source) &&
            SetForegroundWindow(current.Handle) && preview.NavigateToDiagnostic(source, item), (source, item) =>
            preview != null && current != null && ReferenceEquals(preview.CurrentOutline, source) &&
            SetForegroundWindow(current.Handle) && preview.NavigateToSymbol(source, item), ActivateCurrentEditor, fonts) { Icon = appIcon };
        diagnostics.BrowsersRequested += () => { if (preview != null) diagnostics.UpdateBrowsers(preview); };
        if (configuration == null) diagnostics.WordRequested += AddDictionaryWord;
        diagnostics.ShortcutFeedback += message =>
        {
            if (!diagnosticsShown) tray.ShowCommandMessage(message);
        };
        diagnostics.OutlineRequested += () => RequestPanelOutline(true);
        diagnostics.RemarkFilterChanged += enabled =>
        {
            if (preview == null) return;
            preview.ShowOnlyNewRemarks(enabled);
            UpdateDiagnostics();
        };
        diagnostics.RemarkBaselineReset += () =>
        {
            if (preview == null) return;
            preview.ResetRemarkBaseline();
            UpdateDiagnostics();
        };
        diagnostics.ResizeBegin += (sender, args) => adjustingDiagnostics = true;
        diagnostics.ResizeEnd += (sender, args) =>
        {
            adjustingDiagnostics = false;
            var area = DiagnosticsWindow.OwnerArea(current.Handle);
            if (area.IsEmpty) return;
            var bounds = diagnostics.Bounds;
            bounds.Offset(-area.X, -area.Y);
            diagnosticsPlacement = bounds;
            DiagnosticsPlacement.Save(diagnosticsPlacementFile, bounds);
            UpdateDiagnostics();
        };
        diagnostics.FormClosed += (sender, args) =>
        {
            diagnostics = null;
            adjustingDiagnostics = false;
            if (!closingDiagnostics) diagnosticsShown = false;
        };
    }

    LivePreview ActivateCurrentEditor()
    {
        if (current == null || preview == null) return null;
        return GetForegroundWindow() == current.Handle || SetForegroundWindow(current.Handle) ? preview : null;
    }

    async Task RunEditShortcut(Func<DiagnosticsWindow, Task> execute)
    {
        if (preview == null || current == null || GetForegroundWindow() != current.Handle) return;
        // The command uses the panel's edit pipeline without showing or activating it.
        if (diagnostics == null) CreateDiagnostics();
        var panel = diagnostics;
        if (panel.ShowingConfirmation || panel.CommandRunning) return;
        try
        {
            await execute(panel);
        }
        finally
        {
            if (ReferenceEquals(diagnostics, panel) && !diagnosticsShown) CloseDiagnostics();
        }
    }

    async Task RunSignatureShortcut(ModuleSelection selection)
    {
        if (preview == null || current == null || GetForegroundWindow() != current.Handle) return;
        if (!diagnosticsShown)
        {
            diagnosticsPlacement = DiagnosticsPlacement.Load(diagnosticsPlacementFile);
            diagnosticsShown = true;
        }
        if (diagnostics == null) CreateDiagnostics();
        if (diagnostics.ShowingConfirmation) return;
        await diagnostics.ShowSignature(() => ShowDiagnostics(false), selection);
        UpdateDiagnostics();
    }

    void UpdateDiagnostics() { ShowDiagnostics(true); }

    void ShowDiagnostics(bool populate)
    {
        if (!diagnosticsShown || preview == null || current == null) return;
        if (diagnostics != null && diagnostics.ShowingConfirmation) return;
        var owner = current.Handle;
        var foreground = GetForegroundWindow();
        bool panelActive = diagnostics != null && diagnostics.IsHandleCreated && foreground == diagnostics.Handle;
        if ((foreground != owner && !panelActive) || IsIconic(owner) ||
            !IsWindowEnabled(owner) || preview.DiagnosticsPopupVisible)
        {
            if (diagnostics != null && diagnostics.Visible) diagnostics.Hide();
            return;
        }

        var area = DiagnosticsWindow.OwnerArea(owner);
        if (diagnostics == null) CreateDiagnostics();
        if (area.Width < diagnostics.MinimumSize.Width || area.Height < diagnostics.MinimumSize.Height)
        {
            if (diagnostics.Visible) diagnostics.Hide();
            return;
        }

        if (!adjustingDiagnostics)
        {
            var bounds = DiagnosticsPlacement.Restore(area, diagnosticsPlacement, diagnostics.MinimumSize);
            if (diagnostics.Bounds != bounds) diagnostics.Bounds = bounds;
        }
        if (populate)
        {
            diagnostics.UpdateReport(preview.CurrentReport, preview.DisplayedRemarks,
                preview.HasRemarkBaseline, preview.OnlyNewRemarks);
            diagnostics.UpdateBrowsers(preview);
            diagnostics.UpdateOutline(preview.CurrentOutline);
            RequestPanelOutline();
        }
        if (!diagnostics.Visible) diagnostics.Show();
    }

    void RequestPanelOutline(bool retryFailure = false)
    {
        if (preview != null && diagnostics != null && diagnostics.ShowingOutline)
            preview.RequestOutline(retryFailure);
    }

    void CloseDiagnostics()
    {
        if (diagnostics == null) return;
        closingDiagnostics = true;
        try { diagnostics.Dispose(); }
        finally
        {
            diagnostics = null;
            adjustingDiagnostics = false;
            closingDiagnostics = false;
        }
    }

    void Retry()
    {
        var target = connection.Pending ?? current;
        connection.Reset();
        if (target != null && IsWindow(target.Handle) && (Attach(target) || connection.Pending != null)) return;
        ClosePreview();
        PrepareJar();
        FollowActiveDesigner();
    }
    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr window, int command);

    void ActivateDialog(Form dialog)
    {
        // A hidden process launch can leave the first modal dialog focused but invisible.
        const int SW_SHOW = 5;
        if (!IsWindowVisible(dialog.Handle)) ShowWindow(dialog.Handle, SW_SHOW);
        if (!SetForegroundWindow(dialog.Handle) && preview != null)
            preview.ActivatePreviewDialog(dialog.Handle);
    }

    ShortcutDialog shortcutDialog;

    void ShowShortcuts()
    {
        if (shortcutDialog != null) { shortcutDialog.Activate(); return; }
        using (var dialog = new ShortcutDialog { Icon = appIcon })
        {
            shortcutDialog = dialog;
            dialog.Shown += (sender, args) => ActivateDialog(dialog);
            try
            {
                if (dialog.ShowDialog() == DialogResult.OK && diagnostics != null)
                    diagnostics.RefreshShortcuts();
            }
            finally { shortcutDialog = null; }
        }
    }

    void ShowFontSettings()
    {
        if (fontSettings != null) { fontSettings.Activate(); return; }
        using (var dialog = new FontSettingsDialog(fonts) { Icon = appIcon })
        {
            fontSettings = dialog;
            dialog.Shown += (sender, args) => ActivateDialog(dialog);
            try
            {
                while (dialog.ShowDialog() == DialogResult.OK && !exiting)
                {
                    var selected = dialog.SelectedFonts();
                    try { selected.Save(PreviewFonts.SettingsPath); }
                    catch (IOException) { ShowFontSaveError(dialog); continue; }
                    catch (UnauthorizedAccessException) { ShowFontSaveError(dialog); continue; }
                    fonts = selected;
                    if (preview != null) preview.ApplyFonts(fonts);
                    if (diagnostics != null) diagnostics.ApplyFonts(fonts);
                    break;
                }
            }
            finally { fontSettings = null; }
        }
    }

    static void ShowFontSaveError(Form owner)
    {
        MessageBox.Show(owner, "Не удалось сохранить настройки шрифтов в профиле BSL Live Review.",
            "Настройка шрифтов", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    void LoadDiagnosticSettings()
    {
        if (configuration != null || diagnosticCatalog != null) return;
        diagnosticCatalog = DiagnosticRuleCatalog.Load();
        diagnosticSettings = DiagnosticSettings.Load(DiagnosticSettings.SettingsPath, diagnosticCatalog);
    }

    string AddDictionaryWord(Report source, string word)
    {
        if (exiting || preview == null || current == null || !IsWindow(current.Handle) ||
            !ReferenceEquals(preview.CurrentReport, source)) return "Выберите слово ещё раз.";
        if (diagnosticSettingsDialog != null) return "Сначала закройте настройку замечаний.";
        var updated = diagnosticSettings.Copy(diagnosticCatalog);
        if (!updated.AddIgnoredWord(diagnosticCatalog, word)) return "Слово уже в словаре или имеет недопустимый формат.";
        try { updated.Save(DiagnosticSettings.SettingsPath); }
        catch (IOException e) { return "Ошибка сохранения словаря. " + e.Message; }
        catch (UnauthorizedAccessException e) { return "Нет доступа к словарю. " + e.Message; }
        diagnosticSettings = updated;
        return Attach(current) ? null : "Слово сохранено. Откройте модуль для перепроверки.";
    }

    void ShowDiagnosticSettings()
    {
        if (diagnosticSettingsDialog != null) { diagnosticSettingsDialog.Activate(); return; }
        LoadDiagnosticSettings();
        using (var dialog = new DiagnosticSettingsDialog(diagnosticCatalog, diagnosticSettings) { Icon = appIcon })
        {
            diagnosticSettingsDialog = dialog;
            dialog.Shown += (sender, args) => ActivateDialog(dialog);
            try
            {
                if (dialog.ShowDialog() != DialogResult.OK || exiting) return;
                diagnosticSettings = dialog.SavedSettings;
            }
            finally { diagnosticSettingsDialog = null; }
        }
        if (current != null && IsWindow(current.Handle)) Attach(current);
    }

    bool Attach(ConfiguratorWindow target)
    {
        if (!IsWindow(target.Handle)) return false;
        var root = connection.Open(target, () => System.Windows.Automation.AutomationElement.FromHandle(target.Handle));
        if (root == null) return false;
        if (preparation.IsFaulted) PrepareJar();
        LivePreview next;
        try
        {
            LoadDiagnosticSettings();
            var parameters = diagnosticSettings == null ? null : diagnosticSettings.ToServerParameters(diagnosticCatalog);
            next = new LivePreview(target, java, configuration, preparation, fonts, parameters, root);
            if (diagnosticSettings != null)
                foreach (var code in DiagnosticRuleCatalog.LocalQueries.Keys)
                    if (!diagnosticSettings.IsEnabled(diagnosticCatalog.Rules[code])) next.DisabledQueryRules.Add(code);
        }
        catch (System.Windows.Automation.ElementNotAvailableException) { return false; }

        ClosePreview();
        current = target;
        preview = next;
        preview.InlineRemarks = inlineRemarks;
        preview.FormClosed += PreviewClosed;
        preview.PopupVisibilityChanged += UpdateDiagnostics;
        preview.OutlineChanged += UpdateDiagnostics;
        preview.FormatSelectionRequested += async selection => await RunEditShortcut(panel => panel.FormatSelected(selection));
        preview.QueryParametersRequested += async selection => await RunEditShortcut(panel => panel.AddQueryParameters(selection));
        preview.CompareRequested += async () => await RunEditShortcut(panel => panel.CompareFromEditor());
        preview.SignatureRequested += async selection => await RunSignatureShortcut(selection);
        preview.Show();
        stopReason = null;
        canRetry = false;
        UpdateStatus();
        return true;
    }
    void PreviewClosed(object sender, FormClosedEventArgs args)
    {
        var closed = (LivePreview)sender;
        CloseDiagnostics();
        preview = null;
        canRetry = closed.CanRetry;
        stopReason = canRetry ? closed.StopReason ?? "Анализ остановлен." : null;
        if (!canRetry) current = null;
        UpdateStatus();
        if (canRetry) tray.ShowStopReason(stopReason);
    }

    void ClosePreview()
    {
        CloseDiagnostics();
        if (preview != null)
        {
            preview.FormClosed -= PreviewClosed;
            preview.Close();
            preview = null;
        }
        current = null;
    }
    protected override void ExitThreadCore()
    {
        exiting = true;
        requests.Stop();
        if (fontSettings != null) fontSettings.Close();
        if (diagnosticSettingsDialog != null) diagnosticSettingsDialog.Close();
        ClosePreview();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ClosePreview();
            requests.Dispose();
            tray.Dispose();
            appIcon.Dispose();
            dispatcher.Dispose();
        }
        base.Dispose(disposing);
    }
}


sealed class PreviewTray : IDisposable
{
    readonly System.Threading.Thread worker;
    readonly Control dispatcher;
    NotifyIcon icon;
    ContextMenuStrip menu;
    ToolStripMenuItem status;
    ToolStripMenuItem retryItem;
    ToolStripMenuItem diagnosticsItem;
    string previousMessage;
    bool previousCanRetry;
    bool previousCanShowDiagnostics;
    bool previousDiagnosticsShown;

    internal PreviewTray(Icon appIcon, Action<Action> postToSession, Action retry, Action diagnostics,
        bool inlineRemarks, Action<bool> toggleInline, Action showFonts, Action showShortcuts, Action showDiagnosticSettings, Action exit, Func<int, string> support)
    {
        var ready = new TaskCompletionSource<Control>();
        var trayIcon = (Icon)appIcon.Clone();
        worker = new System.Threading.Thread(() =>
        {
            try
            {
                using (trayIcon)
                using (var queue = new Control())
                using (menu = new ContextMenuStrip())
                using (icon = new NotifyIcon { Icon = trayIcon, ContextMenuStrip = menu })
                {
                    status = new ToolStripMenuItem { Enabled = false };
                    retryItem = new ToolStripMenuItem("Повторить анализ") { Available = false };
                    diagnosticsItem = new ToolStripMenuItem(DiagnosticsWindow.PanelName);
                    menu.Items.Add(status);
                    menu.Items.Add(retryItem);
                    menu.Items.Add(diagnosticsItem);
                    var inline = new ToolStripMenuItem("Замечания справа от кода") { CheckOnClick = true, Checked = inlineRemarks };
                    inline.Click += (sender, args) =>
                    {
                        bool enabled = inline.Checked;
                        postToSession(() => toggleInline(enabled));
                    };
                    menu.Items.Add(inline);
                    var detail = new ToolStripMenuItem("Подробный журнал") { CheckOnClick = true, Checked = ReviewLog.Detailed };
                    detail.CheckedChanged += (sender, args) => ReviewLog.Detailed = detail.Checked;
                    menu.Items.Add(detail);
                    retryItem.Click += (sender, args) => postToSession(retry);
                    diagnosticsItem.Click += (sender, args) => postToSession(diagnostics);
                    menu.Items.Add("Горячие клавиши…", null, (sender, args) => postToSession(showShortcuts));
                    menu.Items.Add("Настройка шрифтов…", null, (sender, args) => postToSession(showFonts));
                    if (showDiagnosticSettings != null)
                        menu.Items.Add(DiagnosticSettingsDialog.MenuText, null, (sender, args) => postToSession(showDiagnosticSettings));
                    menu.Items.Add(ReviewTheme.Menu(ReviewTheme.SettingsPath));
                    menu.Items.Add("Руководство пользователя", null, (sender, args) => {
                        string guide = "https://github.com/VictorMurashkin/bsl-live-review/blob/v" + Application.ProductVersion + "/docs/USER-GUIDE.md";
                        try { using (Process.Start(new ProcessStartInfo(guide) { UseShellExecute = true })) { } }
                        catch (Win32Exception) { MessageBox.Show("Откройте USER-GUIDE.md рядом с программой."); }
                    });
                    menu.Items.Add("О программе", null, (sender, args) => ShowAbout(support));
                    menu.Items.Add("Выход", null, (sender, args) => postToSession(exit));

                    queue.CreateControl();
                    ready.SetResult(queue);
                    Application.Run();
                }
            }
            catch (Exception error)
            {
                if (!ready.TrySetException(error)) LivePreview.Log("tray: " + error.Message);
            }
        }) { IsBackground = true, Name = "Notification area" };
        worker.SetApartmentState(System.Threading.ApartmentState.STA);
        worker.Start();
        dispatcher = ready.Task.GetAwaiter().GetResult();
    }

    internal static string SupportInfo(string platform, string javaVersion, int dpi)
    {
        var folder = Path.GetDirectoryName(Application.ExecutablePath);
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BSL Live Review");
        return string.Join(Environment.NewLine, new[] {
            "BSL Live Review " + Application.ProductVersion,
            "BSL Language Server " + BslLanguageClient.JarName.Replace("bsl-language-server-", "").Replace("-exec.jar", ""),
            "Java " + javaVersion,
            "Windows x64, сборка " + Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", "?"),
            "Платформа 1С " + platform,
            "Масштаб окна " + Math.Round(dpi * 100.0 / 96) + "%",
            "Папка запуска " + (string.Equals(folder, installed, StringComparison.OrdinalIgnoreCase)
                ? "стандартная для MSI" : "отдельная (Portable или ручная сборка)")
        });
    }

    void ShowAbout(Func<int, string> support)
    {
        using (var dialog = CreateAbout(icon.Icon, url =>
        {
            using (Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })) { }
        }, support)) dialog.ShowDialog();
    }

    internal static Form CreateAbout(Icon appIcon, Action<string> openLink, Func<int, string> support = null)
    {
        const string repository = "https://github.com/VictorMurashkin/bsl-live-review";
        var dialog = new ReviewForm {
            Text = "О программе", Icon = appIcon, StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Font = SystemFonts.MessageBoxFont
        };
        var content = new FlowLayoutPanel {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(16),
            FlowDirection = FlowDirection.TopDown, WrapContents = false
        };
        content.Controls.Add(new Label { Text = "BSL Live Review", AutoSize = true });
        content.Controls.Add(new Label { Text = "Версия " + Application.ProductVersion, AutoSize = true });
        var link = new LinkLabel {
            Text = repository, AutoSize = true, TabStop = true, AccessibleName = "BSL Live Review на GitHub",
            Margin = new Padding(3, 12, 3, 12)
        };
        link.LinkClicked += (sender, args) =>
        {
            try { openLink(repository); link.LinkVisited = true; }
            catch (Win32Exception)
            {
                MessageBox.Show(dialog, "Не удалось открыть браузер. Адрес проекта на GitHub" +
                    Environment.NewLine + repository, "BSL Live Review", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        content.Controls.Add(link);
        var copy = new Button { Text = "Скопировать информацию для обращения", AutoSize = true };
        copy.Click += (sender, args) => {
            try {
                using (var graphics = dialog.CreateGraphics())
                    Clipboard.SetText(support == null ? Application.ProductVersion : support((int)graphics.DpiX));
                copy.Text = "Информация скопирована";
            }
            catch (ExternalException) { MessageBox.Show(dialog, "Буфер обмена занят. Повторите копирование."); }
            catch (UnauthorizedAccessException) { MessageBox.Show(dialog, "Не удалось прочитать сведения о системе."); }
            catch (System.Security.SecurityException) { MessageBox.Show(dialog, "Нет доступа к сведениям о системе."); }
        };
        content.Controls.Add(copy);
        var close = new Button { Text = "Закрыть", DialogResult = DialogResult.OK, AutoSize = true, Anchor = AnchorStyles.Right };
        content.Controls.Add(close);
        dialog.Controls.Add(content);
        dialog.AcceptButton = dialog.CancelButton = close;
        return dialog;
    }

    void Post(Action action)
    {
        try { dispatcher.BeginInvoke((MethodInvoker)(() => action())); }
        catch (InvalidOperationException) { }
    }

    internal void Show() { Post(() => icon.Visible = true); }

    internal void UpdateStatus(string message, bool canRetry, bool canShowDiagnostics, bool diagnosticsShown)
    {
        if (message == previousMessage && canRetry == previousCanRetry &&
            canShowDiagnostics == previousCanShowDiagnostics && diagnosticsShown == previousDiagnosticsShown) return;
        previousMessage = message;
        previousCanRetry = canRetry;
        previousCanShowDiagnostics = canShowDiagnostics;
        previousDiagnosticsShown = diagnosticsShown;
        Post(() =>
        {
            status.Text = message;
            retryItem.Available = canRetry;
            diagnosticsItem.Enabled = canShowDiagnostics;
            diagnosticsItem.Checked = diagnosticsShown;
            icon.Text = message.Length <= 63 ? message : "BSL Live Review";
        });
    }

    internal void ShowCommandMessage(string message)
    {
        Post(() => icon.ShowBalloonTip(4000, "BSL Live Review", message, ToolTipIcon.Info));
    }

    internal void ShowStopReason(string message)
    {
        Post(() => icon.ShowBalloonTip(5000, "BSL Live Review", message, ToolTipIcon.Warning));
    }

    internal void ShowCurrentStatus()
    {
        Post(() => icon.ShowBalloonTip(4000, "BSL Live Review", status.Text, ToolTipIcon.Info));
    }

    public void Dispose()
    {
        Post(() =>
        {
            menu.Close();
            Application.ExitThread();
        });
        worker.Join(1000);
    }
}
