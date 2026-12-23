using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;

sealed class ViewportPaintGate
{
    public const int SettleMilliseconds = 90;
    const int CompletionOpenMilliseconds = 450;
    readonly object sync = new object();
    readonly Func<long> clock;
    readonly Action<byte> setOpacity;
    long generation;
    long quietUntil;
    long completionUntil;
    bool dragging;
    bool popupVisible;

    public ViewportPaintGate(Func<long> clock, Action<byte> setOpacity)
    {
        this.clock = clock;
        this.setOpacity = setOpacity;
    }

    public void Navigate(bool? pointerDown)
    {
        lock (sync)
        {
            if (pointerDown.HasValue) dragging = pointerDown.Value;
            generation++;
            quietUntil = clock() + SettleMilliseconds;
            setOpacity(0);
        }
    }

    public void InterruptFrameRead()
    {
        lock (sync) generation++;
    }

    public void BeginCompletion()
    {
        lock (sync)
        {
            completionUntil = clock() + CompletionOpenMilliseconds;
            generation++;
            setOpacity(0);
        }
    }

    public bool SetPopupVisible(bool visible)
    {
        lock (sync)
        {
            if (popupVisible == visible) return false;
            popupVisible = visible;
            generation++;
            quietUntil = clock() + SettleMilliseconds;
            if (!visible) completionUntil = 0;
            setOpacity(0);
            return true;
        }
    }

    bool CanDraw()
    {
        return !dragging && !popupVisible && clock() >= Math.Max(quietUntil, completionUntil);
    }

    public bool TryCapture(out long epoch)
    {
        lock (sync)
        {
            epoch = generation;
            return CanDraw();
        }
    }

    public bool IsCurrent(long epoch)
    {
        lock (sync)
            return epoch == generation && CanDraw();
    }

    public bool TryReveal(long epoch)
    {
        lock (sync)
        {
            if (epoch != generation || !CanDraw()) return false;
            setOpacity(255);
            return true;
        }
    }
}

sealed class FrameSupersededException : OperationCanceledException { }

sealed class EditorClickArea
{
    readonly Rect textInterior;
    internal readonly long Epoch;

    internal EditorClickArea(Rect surface, int dpi, long epoch)
    {
        double scale = dpi / 96.0;
        // Leave the folding gutter, scrollbars and potentially clipped lines to immediate invalidation.
        double gutter = 36 * scale, right = 24 * scale, top = 3 * scale, bottom = 28 * scale;
        textInterior = surface.Width > gutter + right && surface.Height > top + bottom
            ? new Rect(surface.Left + gutter, surface.Top + top,
                surface.Width - gutter - right, surface.Height - top - bottom)
            : Rect.Empty;
        Epoch = epoch;
    }

    internal bool Contains(int x, int y) { return textInterior.Contains(x, y); }
}

sealed class ViewportMouseDrag
{
    readonly ViewportPaintGate gate;
    bool pendingClick;
    bool dragging;
    int pressX, pressY;

    internal ViewportMouseDrag(ViewportPaintGate gate) { this.gate = gate; }

    internal void Press(int x, int y, bool insideText)
    {
        pressX = x;
        pressY = y;
        pendingClick = insideText;
        if (!insideText) BeginDrag();
    }

    internal void Move(int x, int y)
    {
        if (pendingClick && (Math.Abs(x - pressX) >= 4 || Math.Abs(y - pressY) >= 4)) BeginDrag();
    }

    void BeginDrag()
    {
        pendingClick = false;
        dragging = true;
        gate.Navigate(true);
    }

    internal void Release()
    {
        pendingClick = false;
        if (!dragging) return;
        dragging = false;
        gate.Navigate(false);
    }
}

sealed class FrameRead
{
    readonly ViewportPaintGate gate;
    readonly long epoch;

    public FrameRead(ViewportPaintGate gate, long epoch)
    {
        this.gate = gate;
        this.epoch = epoch;
    }

    public void Check()
    {
        if (!gate.IsCurrent(epoch)) throw new FrameSupersededException();
    }

    public T Get<T>(Func<T> read)
    {
        Check();
        var result = read();
        Check();
        return result;
    }

    public void Call(Action read)
    {
        Check();
        read();
        Check();
    }
}

static class VisibleDiagnosticSpan
{
    public static bool TryClip(ref int left, ref int right, Predicate<int> isEditor)
    {
        if (right - left < 2) return false;
        int end = right - 1;
        bool atLeft = isEditor(left), atRight = isEditor(end);
        int center = left + (end - left) / 2;
        if (atLeft && atRight) return isEditor(center);

        int visible = atLeft ? left : atRight ? end : center;
        if (!atLeft && !atRight && !isEditor(visible)) return false;
        if (!atLeft) left = NearestVisible(left, visible, isEditor);
        if (!atRight) right = NearestVisible(end, visible, isEditor) + 1;
        return right - left >= 2;
    }

    static int NearestVisible(int covered, int visible, Predicate<int> isEditor)
    {
        while (Math.Abs(visible - covered) > 1)
        {
            int middle = covered + (visible - covered) / 2;
            if (isEditor(middle)) visible = middle;
            else covered = middle;
        }
        return visible;
    }
}

sealed class ViewportNavigation : IDisposable
{
    const int KeyboardHook = 13;
    const int MouseHook = 14;
    const int KeyDown = 0x100;
    const int KeyUp = 0x101;
    const int SystemKeyDown = 0x104;
    const int SystemKeyUp = 0x105;
    const int AltDownFlag = 0x20;
    const int MouseMove = 0x200;
    const int LeftDown = 0x201;
    const int LeftUp = 0x202;
    const int RightDown = 0x204;
    const int MiddleDown = 0x207;
    const int Wheel = 0x20A;
    const int HorizontalWheel = 0x20E;
    const int Quit = 0x12;
    const uint RootOwner = 3;
    const int WindowStyleIndex = -16;
    const int PopupStyle = unchecked((int)0x80000000);
    const int ControlKey = 0x11;
    const int SpaceKey = 0x20;
    const int SignatureKey = 'A';
    const int QueryKey = 'Q';

    [StructLayout(LayoutKind.Sequential)]
    struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    struct WindowRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct Message
    {
        public IntPtr Window;
        public uint Id;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public Point Point;
        public uint Private;
    }

    delegate IntPtr HookCallback(int code, IntPtr message, IntPtr data);
    delegate bool WindowCallback(IntPtr window, IntPtr data);
    [DllImport("user32.dll")]
    static extern bool EnumThreadWindows(uint thread, WindowCallback callback, IntPtr data);
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr process);
    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr window, out WindowRect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    static extern int GetWindowStyle(IntPtr window, int index);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr SetWindowsHookEx(int hook, HookCallback callback, IntPtr module, uint thread);
    [DllImport("user32.dll")]
    static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")]
    static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")]
    static extern bool AttachThreadInput(uint source, uint target, bool attach);
    [DllImport("user32.dll")]
    static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")]
    static extern IntPtr GetAncestor(IntPtr window, uint flag);
    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")]
    static extern bool PeekMessage(out Message message, IntPtr window, uint min, uint max, uint remove);
    [DllImport("user32.dll")]
    static extern int GetMessage(out Message message, IntPtr window, uint min, uint max);
    [DllImport("user32.dll")]
    static extern IntPtr DispatchMessage(ref Message message);
    [DllImport("user32.dll")]
    static extern bool PostThreadMessage(uint thread, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll")]
    internal static extern bool SetLayeredWindowAttributes(IntPtr window, uint color, byte alpha, uint flags);

    readonly IntPtr designer;
    readonly IntPtr overlay;
    readonly uint designerThread;
    readonly ViewportPaintGate gate;
    readonly Action<string> log;
    readonly Action<DateTimeOffset> formatSelection;
    readonly Action signatureHelp;
    readonly Action queryParameters;
    readonly HookCallback keyboard;
    readonly HookCallback mouse;
    readonly ViewportMouseDrag mouseDrag;
    readonly Thread worker;
    volatile uint threadId;
    volatile bool disposed;
    volatile AnalysisInput lastInput;
    volatile EditorClickArea editorClickArea;
    internal volatile bool EditorShortcutsAvailable;
    long caretInput;
    bool formatKeyHeld;
    bool formatPending;
    int heldCommandKey;

    public AnalysisInput LastInput { get { return lastInput; } }
    internal long CaretInput { get { return Interlocked.Read(ref caretInput); } }

    public ViewportNavigation(IntPtr designer, IntPtr overlay, ViewportPaintGate gate, Action<string> log,
        Action<DateTimeOffset> formatSelection, Action signatureHelp, Action queryParameters)
    {
        this.designer = designer;
        this.overlay = overlay;
        designerThread = GetWindowThreadProcessId(designer, IntPtr.Zero);
        this.gate = gate;
        this.log = log;
        this.formatSelection = formatSelection;
        this.signatureHelp = signatureHelp;
        this.queryParameters = queryParameters;
        mouseDrag = new ViewportMouseDrag(gate);
        keyboard = OnKeyboard;
        mouse = OnMouse;
        worker = new Thread(Listen) { IsBackground = true, Name = "Viewport navigation" };
        worker.Start();
    }

    internal void SetEditorClickArea(EditorClickArea area) { editorClickArea = area; }

    internal bool IsOverDesigner(double x, double y)
    {
        const uint rootWindow = 2;
        var target = WindowFromPoint(new Point { X = (int)x, Y = (int)y });
        return GetAncestor(target, rootWindow) == designer;
    }

    internal void ActivatePreviewDialog(IntPtr dialog)
    {
        if (GetForegroundWindow() != designer || SetForegroundWindow(dialog)) return;
        var dialogThread = GetCurrentThreadId();
        if (designerThread == 0 || !AttachThreadInput(dialogThread, designerThread, true)) return;
        try
        {
            if (GetForegroundWindow() == designer) SetForegroundWindow(dialog);
        }
        finally { AttachThreadInput(dialogThread, designerThread, false); }
    }

    void Listen()
    {
        Message message;
        PeekMessage(out message, IntPtr.Zero, 0, 0, 0);
        threadId = GetCurrentThreadId();
        if (disposed) return;

        var module = GetModuleHandle(null);
        var keyboardHandle = SetWindowsHookEx(KeyboardHook, keyboard, module, 0);
        var mouseHandle = SetWindowsHookEx(MouseHook, mouse, module, 0);
        try
        {
            log("viewport watchers keyboard=" + (keyboardHandle != IntPtr.Zero)
                + " mouse=" + (mouseHandle != IntPtr.Zero));
            while (!disposed && GetMessage(out message, IntPtr.Zero, 0, 0) > 0)
                DispatchMessage(ref message);
        }
        finally
        {
            if (mouseHandle != IntPtr.Zero) UnhookWindowsHookEx(mouseHandle);
            if (keyboardHandle != IntPtr.Zero) UnhookWindowsHookEx(keyboardHandle);
        }
    }

    public bool HasVisiblePopup(Func<Rect> editorBounds)
    {
        WindowRect main;
        if (designerThread == 0 || !GetWindowRect(designer, out main)) return false;

        List<Tuple<string, Rect>> popups = null;
        EnumThreadWindows(designerThread, (window, data) =>
        {
            WindowRect popup;
            if (window != designer && IsWindowVisible(window)
                && (GetWindowStyle(window, WindowStyleIndex) & PopupStyle) != 0
                && GetWindowRect(window, out popup)
                && popup.Left < main.Right && main.Left < popup.Right
                && popup.Top < main.Bottom && main.Top < popup.Bottom)
            {
                var windowClass = new StringBuilder(256);
                GetClassName(window, windowClass, windowClass.Capacity);
                if (popups == null) popups = new List<Tuple<string, Rect>>();
                popups.Add(Tuple.Create(windowClass.ToString(),
                    new Rect(new System.Windows.Point(popup.Left, popup.Top),
                        new System.Windows.Point(popup.Right, popup.Bottom))));
            }
            return true;
        }, IntPtr.Zero);
        return popups != null && popups.Exists(popup => PopupBlocksEditor(popup.Item1, popup.Item2, editorBounds));
    }

    internal static bool PopupBlocksEditor(string windowClass, Rect popup, Func<Rect> editorBounds)
    {
        if (windowClass != "V8ToolTipWindow") return true;

        // Captions on tabs and toolbars need no space in the editor overlay.
        var editor = editorBounds();
        return editor.IsEmpty || editor.Width < 2 || editor.Height < 2 || editor.IntersectsWith(popup);
    }

    IntPtr OnKeyboard(int code, IntPtr message, IntPtr data)
    {
        int type = message.ToInt32();
        if (code < 0) return CallNextHookEx(IntPtr.Zero, code, message, data);
        int key = Marshal.ReadInt32(data);
        bool down = type == KeyDown || type == SystemKeyDown;
        bool up = type == KeyUp || type == SystemKeyUp;
        if (up && formatPending && (key == 0x12 || key == 0xA4 || key == 0xA5))
        {
            formatPending = false;
            if (GetForegroundWindow() == designer)
            {
                var released = DateTimeOffset.UtcNow;
                gate.InterruptFrameRead();
                formatSelection(released);
            }
        }
        if (key == 'F' && formatKeyHeld)
        {
            if (up) formatKeyHeld = false;
            return new IntPtr(1);
        }
        if (heldCommandKey != 0 && key == heldCommandKey)
        {
            if (up)
            {
                heldCommandKey = 0;
                if (GetForegroundWindow() == designer && EditorShortcutsAvailable)
                {
                    if (key == QueryKey) queryParameters();
                    else signatureHelp();
                }
            }
            return new IntPtr(1);
        }
        if (down && GetForegroundWindow() == designer)
        {
            bool control = GetAsyncKeyState(ControlKey) < 0;
            bool alt = GetAsyncKeyState(0x12) < 0;
            bool shift = GetAsyncKeyState(0x10) < 0;
            if (key == 'F' && EditorShortcutsAvailable && IsFormatShortcut(key,
                alt || (Marshal.ReadInt32(data, 2 * sizeof(int)) & AltDownFlag) != 0, control, shift,
                GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0))
            {
                formatKeyHeld = true;
                formatPending = true;
                return new IntPtr(1);
            }
            if (EditorShortcutsAvailable && heldCommandKey == 0 && (key == SignatureKey || key == QueryKey))
            {
                bool windows = GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0;
                if (IsSignatureShortcut(key, alt, control, shift, windows) ||
                    IsQueryShortcut(key, alt, control, shift, windows))
                {
                    heldCommandKey = key;
                    return new IntPtr(1);
                }
            }
            if (InvalidatesFrame(key))
            {
                // Text input leaves the editor focused. Focus-changing commands and
                // native completion must release shortcuts until the next focus check.
                if (key == 0x1B || key == 0x09 && control || key >= 0x70 && key <= 0x87 || key == SpaceKey && control || alt)
                    EditorShortcutsAvailable = false;
                Interlocked.Increment(ref caretInput);
                lastInput = new AnalysisInput(AnalysisInput.IsBoundaryKey(key, control, alt, shift,
                    control && GetAsyncKeyState(0xA5) < 0));
            }
            if (key == SpaceKey && control)
                gate.BeginCompletion();
            else if (InvalidatesFrame(key))
                gate.Navigate(null);
        }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    internal static bool IsFormatShortcut(int key, bool alt, bool control, bool shift, bool windows)
    {
        return key == 'F' && alt && !control && !shift && !windows;
    }

    internal static bool IsQueryShortcut(int key, bool alt, bool control, bool shift, bool windows)
    {
        return key == QueryKey && !alt && control && shift && !windows;
    }

    internal static bool IsSignatureShortcut(int key, bool alt, bool control, bool shift, bool windows)
    {
        return key == SignatureKey && !alt && control && shift && !windows;
    }

    internal static bool InvalidatesFrame(int key)
    {
        // Standalone Shift, Ctrl, Alt, and Windows keys do not change the editor.
        return !(key >= 0x10 && key <= 0x12 || key >= 0xA0 && key <= 0xA5 || key == 0x5B || key == 0x5C);
    }

    IntPtr OnMouse(int code, IntPtr message, IntPtr data)
    {
        int type = message.ToInt32();
        if (code >= 0)
        {
            if (type == LeftUp)
            {
                mouseDrag.Release();
                if (GetForegroundWindow() == designer) Interlocked.Increment(ref caretInput);
            }
            else if (type == MouseMove)
                mouseDrag.Move(Marshal.ReadInt32(data), Marshal.ReadInt32(data, sizeof(int)));
            else if (type == LeftDown || type == RightDown || type == MiddleDown
                || type == Wheel || type == HorizontalWheel)
            {
                var point = new Point { X = Marshal.ReadInt32(data), Y = Marshal.ReadInt32(data, sizeof(int)) };
                var target = WindowFromPoint(point);
                if (target == designer || GetAncestor(target, RootOwner) == designer || target == overlay)
                {
                    if (type == LeftDown || type == RightDown || type == MiddleDown)
                        lastInput = new AnalysisInput(false);
                    if (type == LeftDown)
                    {
                        var text = editorClickArea;
                        bool insideText = text != null && text.Contains(point.X, point.Y) && gate.IsCurrent(text.Epoch);
                        if (!insideText) EditorShortcutsAvailable = false;
                        mouseDrag.Press(point.X, point.Y, insideText);
                    }
                    else gate.Navigate(null);
                }
                else if ((type == LeftDown || type == RightDown) && GetForegroundWindow() == designer)
                    gate.InterruptFrameRead();
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    public void Dispose()
    {
        disposed = true;
        uint owner = threadId;
        if (owner != 0) PostThreadMessage(owner, Quit, IntPtr.Zero, IntPtr.Zero);
        worker.Join(500);
    }
}
