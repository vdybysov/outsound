using System.Windows;
using Forms = System.Windows.Forms;

namespace Outsound;

partial class App : Application
{
    const string InstanceName = "Outsound-7c1f3a52";
    readonly Settings _settings = Settings.Load();
    EventWaitHandle? _showSignal;
    Forms.NotifyIcon? _tray;
    PanelWindow? _panel;
    Hotkey? _hotkey;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, x) => Log.Write("unhandled: " + x.Exception);

        // A second copy only asks the running one to open its panel.
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName, out var isFirst);
        if (!isFirst) { _showSignal.Set(); Shutdown(); return; }

        try
        {
            var airPods = new AirPodsBattery();
            var (audio, snapshot) = await Task.Run(() => { var a = new AudioService(airPods) { Renamed = [.. _settings.OriginalNames.Keys] }; a.StartListening(); return (a, a.Read()); });
            var model = new PanelModel(audio, airPods, _settings);
            model.Apply(snapshot);
            _panel = new PanelWindow(model);
            _panel.WarmUp();
        }
        catch (Exception x)
        {
            Log.Write("start failed: " + x);
            MessageBox.Show("Outsound could not start: " + x.Message, "Outsound", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }

        CreateTray();
        _hotkey = new Hotkey(_panel.Handle);
        _panel.HotkeyPressed += () => _panel.Toggle(fromTray: false);
        ApplyHotkey();
        ThreadPool.RegisterWaitForSingleObject(_showSignal, (_, _) => Dispatcher.BeginInvoke(_panel.ShowPanel), null, Timeout.Infinite, executeOnlyOnce: false);
        Log.Write("started");
    }

    void ApplyHotkey()
    {
        if (_hotkey!.Register(_settings.Hotkey)) _tray!.Text = $"Outsound ({_settings.Hotkey})";
        else
        {
            _tray!.Text = "Outsound";
            _tray.ShowBalloonTip(5000, "Outsound", $"{_settings.Hotkey} is taken by another program. Right-click the icon and choose Hotkey to pick another one.", Forms.ToolTipIcon.Warning);
        }
    }

    void CreateTray()
    {
        Forms.Application.SetColorMode(Forms.SystemColorMode.System);
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => _panel!.ShowPanel());
        menu.Items.Add(new Forms.ToolStripSeparator());

        var hotkeys = new Forms.ToolStripMenuItem("Hotkey");
        foreach (var preset in Hotkey.Presets.Append(_settings.Hotkey).Distinct())
            hotkeys.DropDownItems.Add(new Forms.ToolStripMenuItem(preset, null, (_, _) => { _settings.Hotkey = preset; _settings.Save(); ApplyHotkey(); }));
        menu.Items.Add(hotkeys);

        var autostart = new Forms.ToolStripMenuItem("Start with Windows", null, (_, _) => Settings.Autostart = !Settings.Autostart);
        menu.Items.Add(autostart);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Shutdown());

        menu.Opening += (_, _) =>
        {
            autostart.Checked = Settings.Autostart;
            foreach (Forms.ToolStripMenuItem item in hotkeys.DropDownItems) item.Checked = item.Text == _settings.Hotkey;
        };

        using var icon = GetResourceStream(new Uri("outsound.ico", UriKind.Relative))!.Stream;
        _tray = new Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(icon, Forms.SystemInformation.SmallIconSize),
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.MouseUp += (_, x) => { if (x.Button == Forms.MouseButtons.Left) _panel!.Toggle(fromTray: true); };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();   // otherwise a dead icon stays in the tray until the mouse passes over it
        base.OnExit(e);
    }
}
