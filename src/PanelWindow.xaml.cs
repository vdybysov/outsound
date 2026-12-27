using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace Outsound;

partial class PanelWindow : Window
{
    const double Gap = 12;
    readonly PanelModel _model;
    long _hiddenAt;
    bool _warmingUp;

    public event Action? HotkeyPressed;
    public IntPtr Handle { get; private set; }

    internal PanelWindow(PanelModel model)
    {
        InitializeComponent();
        DataContext = _model = model;
        SizeChanged += (_, _) => Place();
        Deactivated += (_, _) => HidePanel();
        PreviewKeyDown += OnKey;
        PreviewMouseWheel += (_, e) => { _model.Volume = Math.Round(_model.Volume) + Math.Sign(e.Delta) * 2; e.Handled = true; };
    }

    /// <summary>Shows and hides the window once off-screen, so the first real opening is as fast as the rest.</summary>
    public void WarmUp()
    {
        _warmingUp = true;
        ShowActivated = false;
        Left = Top = -10000;
        Show();
        UpdateLayout();
        Hide();
        ShowActivated = true;
        _warmingUp = false;
    }

    /// <param name="fromTray">A click on the tray icon has already closed the open panel by taking focus: do not open it again.</param>
    public void Toggle(bool fromTray)
    {
        if (IsVisible) HidePanel();
        else if (!fromTray || Environment.TickCount64 - _hiddenAt > 300) ShowPanel();
    }

    public void ShowPanel()
    {
        var clock = Stopwatch.StartNew();
        _model.OnOpening();
        ApplyGlass();   // the Windows setting may have changed since last time
        Place();
        Show();
        Activate();
        SetForegroundWindow(Handle);
        FocusCurrentOutput();
        _model.OnOpened();
        void Rendered(object? s, EventArgs e)
        {
            CompositionTarget.Rendering -= Rendered;
            Log.Write($"panel shown in {clock.ElapsedMilliseconds} ms");
        }
        CompositionTarget.Rendering += Rendered;
    }

    void HidePanel()
    {
        if (!IsVisible) return;
        _hiddenAt = Environment.TickCount64;
        _model.FinishRenaming(save: true);
        Hide();
        _model.OnClosed();
    }

    // Bottom right corner, above the taskbar. The bottom edge stays put when the list grows.
    void Place()
    {
        if (_warmingUp) return;
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - Gap;
        Top = area.Bottom - ActualHeight - Gap;
    }

    void FocusCurrentOutput()
    {
        var row = _model.Devices.FirstOrDefault(d => d.IsDefault);
        if (row != null && DeviceList.ItemContainerGenerator.ContainerFromItem(row) is ContentPresenter item)
            item.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    static DeviceRow RowOf(object sender) => (DeviceRow)((FrameworkElement)sender).DataContext;
    void OnKey(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;    // the same keys work while Alt is still held after Alt+`
        if (key == Key.Escape)
        {
            if (_dragged != null) DeviceList.ReleaseMouseCapture();
            else if (_model.FinishRenaming(save: false)) Focus();
            else if (_model.IsArranging) _model.IsArranging = false;
            else HidePanel();
        }
        else if (key == Key.Enter && _model.FinishRenaming(save: true)) Focus();
        else if (_model.IsArranging) return;
        else if (key is >= Key.D1 and <= Key.D9) _model.Pick(key - Key.D0);
        else if (key is >= Key.NumPad1 and <= Key.NumPad9) _model.Pick(key - Key.NumPad0);
        else return;
        e.Handled = true;
    }

    void OnMoveUpClick(object sender, RoutedEventArgs e) => _model.Move(RowOf(sender), -1);
    void OnMoveDownClick(object sender, RoutedEventArgs e) => _model.Move(RowOf(sender), +1);
    void OnConnectClick(object sender, RoutedEventArgs e) => _model.ToggleConnection(RowOf(sender));
    void OnOutputClick(object sender, RoutedEventArgs e) => _model.Pick(RowOf(sender));
    void OnHideClick(object sender, RoutedEventArgs e) => _model.ToggleHidden(RowOf(sender));
    void OnRenameClick(object sender, RoutedEventArgs e) => _model.BeginRenaming(RowOf(sender));

    void OnNameBoxShown(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true) return;
        var box = (TextBox)sender;
        Dispatcher.BeginInvoke(() => { box.Focus(); box.SelectAll(); });
    }

    void OnNameBoxLeft(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (((TextBox)sender).DataContext is DeviceRow { IsRenaming: true }) _model.FinishRenaming(save: true);
    }

    void OnArrangeClick(object sender, RoutedEventArgs e) => _model.IsArranging = !_model.IsArranging;

    // ---- Dragging a line to another place, while the list is being arranged ----

    DeviceRow? _dragged;
    double _grabbedAt;      // where on the line the mouse took it

    FrameworkElement? LineOf(DeviceRow row) => DeviceList.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement;

    void OnListPress(object sender, MouseButtonEventArgs e)
    {
        if (!_model.IsArranging) return;
        DeviceRow? row = null;
        for (var at = e.OriginalSource as DependencyObject; at != null && at != DeviceList; at = VisualTreeHelper.GetParent(at))
        {
            if (at is Button { Name: "Eye" or "Pen" } or TextBox) return;
            if (at is ContentPresenter { Content: DeviceRow found }) row = found;
        }
        if (row == null || LineOf(row) is not { } line) return;
        _model.FinishRenaming(save: true);
        e.Handled = true;
        _grabbedAt = e.GetPosition(line).Y;
        if (!DeviceList.CaptureMouse()) return;
        _dragged = row;
        row.IsDragged = true;
        Panel.SetZIndex(line, 1);
    }

    void OnListDrag(object sender, MouseEventArgs e)
    {
        if (_dragged == null) return;
        if (LineOf(_dragged) is not { ActualHeight: > 0 and var height } line) { DeviceList.ReleaseMouseCapture(); return; }    // the device is gone

        var top = Math.Clamp(e.GetPosition(DeviceList).Y - _grabbedAt, 0, height * (_model.Devices.Count - 1));
        int from = _model.Devices.IndexOf(_dragged), to = (int)Math.Round(top / height);
        if (to != from)
        {
            _model.MoveTo(_dragged, to);
            to = _model.Devices.IndexOf(_dragged);
            // The lines it has passed slide into their new places.
            for (var i = Math.Min(from, to); i <= Math.Max(from, to); i++)
                if (i != to && LineOf(_model.Devices[i]) is { } passed) Slide(passed, to > from ? height : -height);
        }
        var shift = ShiftOf(line);
        shift.BeginAnimation(TranslateTransform.YProperty, null);
        shift.Y = top - to * height;
    }

    void OnListRelease(object sender, MouseButtonEventArgs e)
    {
        if (_dragged != null) DeviceList.ReleaseMouseCapture();
    }

    // Also when the drag is interrupted: the line stays where it has got to.
    void OnListDrop(object sender, MouseEventArgs e)
    {
        if (_dragged is not { } row || DeviceList.IsMouseCaptured) return;
        _dragged = null;
        row.IsDragged = false;
        if (LineOf(row) is { } line)
        {
            Slide(line, ShiftOf(line).Y);
            Panel.SetZIndex(line, 0);
        }
        _model.SaveOrder();
    }

    static TranslateTransform ShiftOf(FrameworkElement line)
    {
        if (line.RenderTransform is not TranslateTransform { IsFrozen: false } shift) line.RenderTransform = shift = new TranslateTransform();
        return shift;
    }

    static void Slide(FrameworkElement line, double from) => ShiftOf(line).BeginAnimation(TranslateTransform.YProperty,
        new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(130)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

    // Pressing anywhere on the slider brings the knob there and takes hold of it, so the drag can start from any place.
    void OnSliderPress(object sender, MouseButtonEventArgs e)
    {
        var slider = (Slider)sender;
        if (slider.Template.FindName("PART_Track", slider) is not Track { Thumb: { IsMouseOver: false } knob } track) return;
        slider.Value = track.ValueFromPoint(e.GetPosition(track));
        slider.UpdateLayout();      // the knob has to be under the mouse before it is grabbed
        knob.RaiseEvent(new MouseButtonEventArgs(e.MouseDevice, e.Timestamp, MouseButton.Left) { RoutedEvent = MouseLeftButtonDownEvent, Source = knob });
        e.Handled = true;
    }

    void OnSliderDragStarted(object sender, DragStartedEventArgs e) => _model.BeginVolumeDrag();
    void OnSliderDragCompleted(object sender, DragCompletedEventArgs e) => _model.EndVolumeDrag();

    void OnMuteClick(object sender, RoutedEventArgs e) => _model.Muted = !_model.Muted;

    // ---- Window look and messages ----

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var source = (HwndSource)PresentationSource.FromVisual(this)!;
        Handle = source.Handle;
        source.CompositionTarget.BackgroundColor = Colors.Transparent;
        source.AddHook(OnMessage);

        SetDwm(20, 1);  // dark mode
        SetDwm(33, 2);  // rounded corners
        ApplyGlass();

        const int exStyle = -20, toolWindow = 0x80;     // keeps the panel out of Alt+Tab
        SetWindowLongPtrW(Handle, exStyle, GetWindowLongPtrW(Handle, exStyle) | toolWindow);
    }

    IntPtr OnMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int sysCommand = 0x0112, keyMenu = 0xF100;
        if (message == Hotkey.Message) { handled = true; HotkeyPressed?.Invoke(); }
        // Releasing Alt after Alt+` would open the (invisible) system menu and swallow the next key.
        else if (message == sysCommand && (wParam.ToInt64() & 0xFFF0) == keyMenu) handled = true;
        return IntPtr.Zero;
    }

    /// <summary>
    /// Dark blurred glass, or a plain dark panel when transparency effects are off in Windows.
    /// The documented backdrop (DWMWA_SYSTEMBACKDROP_TYPE) stays solid grey on a borderless window like this one,
    /// so this uses the older undocumented call. It also evens out the brightness behind, which keeps text readable.
    /// </summary>
    void ApplyGlass()
    {
        const string themeKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        var glass = Registry.GetValue(themeKey, "EnableTransparency", 1) is not 0;
        const int disabled = 0, acrylic = 4, accentPolicy = 19;
        var accent = new AccentPolicy { State = glass ? acrylic : disabled, Flags = 2, Color = 0x18202020 };   // Flags 2: use Color (AABBGGRR); without it the glass is too light for white text
        var size = Marshal.SizeOf<AccentPolicy>();
        var memory = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, memory, false);
            var data = new CompositionData { Attribute = accentPolicy, Data = memory, Size = size };
            glass &= SetWindowCompositionAttribute(Handle, ref data) != 0;
        }
        finally { Marshal.FreeHGlobal(memory); }
        Surface.Background = glass ? Brushes.Transparent : SolidSurface;
    }

    static readonly Brush SolidSurface = new SolidColorBrush(Color.FromRgb(0x2B, 0x2B, 0x2B));

    void SetDwm(int attribute, int value) => DwmSetWindowAttribute(Handle, attribute, ref value, sizeof(int));

    [StructLayout(LayoutKind.Sequential)] struct AccentPolicy { public int State, Flags; public uint Color; public int Animation; }
    [StructLayout(LayoutKind.Sequential)] struct CompositionData { public int Attribute; public IntPtr Data; public int Size; }
    [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr window, ref CompositionData data);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr GetWindowLongPtrW(IntPtr window, int index);
    [DllImport("user32.dll")] static extern IntPtr SetWindowLongPtrW(IntPtr window, int index, IntPtr value);
}
