using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace Outsound;

abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Notify(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Notify(name);
        return true;
    }
}

/// <summary>A battery drawing: how much of it is filled and in which colour.</summary>
sealed record Gauge(int Percent)
{
    public string Level => Percent switch { <= 20 => "Low", <= 50 => "Middle", _ => "High" };
    /// <summary>Out of 14; a sliver stays visible even at zero.</summary>
    public double Height => Math.Max(2, Math.Round(Percent * 0.14));
}

/// <summary>One line of the panel. Clicking it sends sound there; Bluetooth devices also have a connect button.</summary>
sealed class DeviceRow(string key, Guid? container) : Observable
{
    string _name = "";
    bool _isHidden, _isDefault, _connected, _failed, _isDragged;
    int? _number;
    bool? _target;
    Charge? _charge;
    string? _outputId;

    public string Key { get; } = key;
    public Guid? Container { get; } = container;
    public bool IsBluetooth => Container != null;

    public string Name { get => _name; set => Set(ref _name, value); }
    /// <summary>Hidden by the user; such a line is visible only while the list is being arranged.</summary>
    public bool IsHidden { get => _isHidden; set { if (Set(ref _isHidden, value)) Notify(nameof(HideText)); } }
    /// <summary>Held by the mouse while the list is being arranged.</summary>
    public bool IsDragged { get => _isDragged; set => Set(ref _isDragged, value); }
    bool _isRenaming;
    string _newName = "";
    /// <summary>The name is being typed right now.</summary>
    public bool IsRenaming { get => _isRenaming; set => Set(ref _isRenaming, value); }
    public string NewName { get => _newName; set => Set(ref _newName, value); }
    public string HideText => IsHidden ? "Show" : "Hide";

    /// <summary>Key that picks this line, 1–9; null for lines further down.</summary>
    public int? Number { get => _number; set => Set(ref _number, value); }

    bool _canMoveUp, _canMoveDown;
    public bool CanMoveUp { get => _canMoveUp; set => Set(ref _canMoveUp, value); }
    public bool CanMoveDown { get => _canMoveDown; set => Set(ref _canMoveDown, value); }

    public string? OutputId { get => _outputId; set { if (Set(ref _outputId, value)) { Notify(nameof(CanPlay)); Notify(nameof(CanPick)); } } }
    public bool CanPlay => OutputId != null;
    /// <summary>Headphones that are off can be chosen too: they are connected first.</summary>
    public bool CanPick => CanPlay || IsBluetooth;
    public bool IsDefault { get => _isDefault; set => Set(ref _isDefault, value); }

    public bool Connected { get => _connected; set { if (Set(ref _connected, value)) Refresh(); } }
    public Charge? Charge
    {
        get => _charge;
        set
        {
            if (!Set(ref _charge, value)) return;
            Notify(nameof(Battery)); Notify(nameof(LeftBattery)); Notify(nameof(RightBattery)); Notify(nameof(CaseBattery)); Notify(nameof(ChargeText));
        }
    }
    public bool Failed { get => _failed; set { if (Set(ref _failed, value)) Refresh(); } }
    /// <summary>What is being done right now: true = connecting, false = disconnecting, null = nothing.</summary>
    public bool? Target { get => _target; set { if (Set(ref _target, value)) Refresh(); } }

    public bool IsIdle => Target == null;
    public string Action => (Target is { } t ? !t : Connected) ? "Disconnect" : "Connect";   // does not flip while busy
    public string ButtonName => $"{Name}: {Action.ToLower()}";
    /// <summary>Look of the status button.</summary>
    public string State => Target != null ? "Busy" : Failed ? "Failed" : Connected ? "On" : "Off";
    /// <summary>Only what the status button cannot say by itself; empty most of the time.</summary>
    public string? Status => Target switch
    {
        true => "Connecting…",
        false => "Disconnecting…",
        null when Failed => Connected ? "Could not disconnect" : "Not responding",
        null => null,
    };
    public bool HasStatus => Status != null;

    // An old charge level is not shown: next to a live one it would only mislead.
    Charge? Fresh => Charge is { IsFresh: true } ? Charge : null;
    static Gauge? ToGauge(int? percent) => percent is { } p ? new Gauge(p) : null;
    public Gauge? Battery => ToGauge(Fresh?.Percent);
    public Gauge? LeftBattery => ToGauge(Fresh?.Parts?.Left);
    public Gauge? RightBattery => ToGauge(Fresh?.Parts?.Right);
    public Gauge? CaseBattery => ToGauge(Fresh?.Parts?.Case);
    public string? ChargeText
    {
        get
        {
            var parts = new (string Name, Gauge? Gauge)[] { ("Battery", Battery), ("Left", LeftBattery), ("Right", RightBattery), ("Case", CaseBattery) }
                .Where(p => p.Gauge != null).Select(p => $"{p.Name} {p.Gauge!.Percent}%").ToArray();
            return parts.Length > 0 ? string.Join("\n", parts) : null;
        }
    }

    void Refresh() { Notify(nameof(IsIdle)); Notify(nameof(Action)); Notify(nameof(ButtonName)); Notify(nameof(State)); Notify(nameof(Status)); Notify(nameof(HasStatus)); }
}

/// <summary>State of the panel. Lives on the UI thread; all audio work goes to the thread pool.</summary>
sealed class PanelModel : Observable
{
    readonly AudioService _audio;
    readonly AirPodsBattery _airPods;
    readonly Settings _settings;
    AudioSnapshot _last = new([], null, false);
    bool _refreshing, _refreshAgain, _sendingVolume, _isArranging, _muted, _hasVolume, _renaming;
    int _renamed;
    double _volume;
    float? _volumeToSend;
    readonly DispatcherTimer _volumeHold = new(), _sampleDelay = new();
    bool _draggingVolume, _isOpen, _listening;
    string? _wantedKey;     // chosen for sound, but not connected yet
    long _wantedUntil;

    /// <summary>AirPods dropped by us when their case was closed.</summary>
    sealed class Dropped { public required Device Device; public bool WasPlaying, LinkLost, CaseOpened; public readonly long At = Environment.TickCount64; }
    Dropped? _dropped;
    const int AwakeAfterClosing = 4000;     // for so long the old link is still alive and AirPods are still ours; ms
    readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(3) };
    long _sampleAskedAt, _samplePlayedAt;
    long _volumeSetAt;

    public ObservableCollection<DeviceRow> Devices { get; } = [];

    public PanelModel(AudioService audio, AirPodsBattery airPods, Settings settings)
    {
        _audio = audio;
        _airPods = airPods;
        _settings = settings;
        var ui = System.Windows.Application.Current.Dispatcher;
        audio.Changed += () => ui.BeginInvoke(RequestRefresh);
        airPods.CaseClosed += model => ui.BeginInvoke(() => DropAirPods(model));
        airPods.CaseOpened += model => ui.BeginInvoke(() => { if (_dropped?.Device.AppleModel == model && Environment.TickCount64 - _dropped.At < AwakeAfterClosing) _dropped.CaseOpened = true; });
        airPods.Changed += () => ui.BeginInvoke(RequestRefresh);
        audio.VolumeChanged += (level, muted) => ui.BeginInvoke(() => ShowVolume(level, muted));
        _tick.Tick += (_, _) => RequestRefresh();
        _sampleDelay.Tick += (_, _) => PlaySample();
        _volumeHold.Tick += (_, _) => { _volumeHold.Stop(); RequestRefresh(); };    // now show what the device really settled on
    }

    // ---- Device lists ----

    /// <summary>Re-reads the devices in the background. Calls made during a refresh are merged into one more pass.</summary>
    public async void RequestRefresh()
    {
        _refreshAgain = true;
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            while (_refreshAgain)
            {
                _refreshAgain = false;
                var renamed = _renamed;
                var read = await Task.Run(_audio.Read);
                if (!_renaming && renamed == _renamed) Apply(read);
                else _refreshAgain = true;  // may hold the old name, which would come back as one more device
                await Task.Delay(50);   // Windows sends these events in bursts
            }
        }
        catch (Exception e) { Log.Write("refresh failed: " + e); }
        finally { _refreshing = false; }
    }

    static string? CurrentKey(AudioSnapshot s) => s.Devices.FirstOrDefault(d => d.IsDefault)?.Key;

    public void Apply(AudioSnapshot s)
    {
        if (CurrentKey(s) != CurrentKey(_last)) _volumeHold.Stop();     // another device, another volume
        _last = s;
        KeepPlaces(s.Devices);
        // The device that is playing now is always listed, even if hidden.
        Sync(s.Devices.Where(d => d.IsDefault || _isArranging || !_settings.Hidden.Contains(d.Name))
            .OrderBy(d => _settings.Order.IndexOf(d.Name)).ToList());
        HasVolume = s.Volume != null;
        if (s.Volume is { } level) ShowVolume(level, s.Muted);
        Notify(nameof(IsEmpty));
        ListenIfNeeded();
        FollowWish();
    }

    /// <summary>The charge is needed while the panel is open, the lid of the case whenever AirPods are connected.</summary>
    void ListenIfNeeded()
    {
        var needed = _isOpen || _last.Devices.Any(d => d.Connected && d.AppleModel != null) || _dropped is { LinkLost: false };
        if (needed != _listening) _airPods.Listen(_listening = needed);
    }

    // Without this the sound would go nowhere until Windows notices that they are gone.
    async void DropAirPods(ushort model)
    {
        if (_last.Devices.FirstOrDefault(d => d.Connected && d.AppleModel == model && d.Container != null) is not { } device) return;
        var dropped = _dropped = new Dropped { Device = device, WasPlaying = device.IsDefault };
        var ok = false;
        try { ok = await Task.Run(() => _audio.SetConnectedAsync(device.Container!.Value, false)); }
        catch (Exception e) { Log.Write("AirPods not dropped: " + e); }
        Log.Write($"case closed, {device.Name} dropped: {ok}");
        RequestRefresh();
        if (ok) await BringBack(dropped);
        if (_dropped == dropped) _dropped = null;
        ListenIfNeeded();
    }

    // After such a disconnection Windows no longer turns the sound on when AirPods come back by themselves.
    // Which device to come back to is up to them: here we only wait for their link and never call them ourselves.
    async Task BringBack(Dropped dropped)
    {
        var container = dropped.Device.Container!.Value;
        while (_dropped == dropped)
        {
            await Task.Delay(400);
            if (_last.Devices.Any(d => d.Key == dropped.Device.Key && d.Connected)) return;     // connected in some other way
            if (!await Task.Run(() => BluetoothInfo.IsLinked(container)))
            {
                dropped.LinkLost = true;
                ListenIfNeeded();
                continue;
            }
            if (!dropped.LinkLost && !dropped.CaseOpened) continue;     // the old link, not gone yet
            if (_dropped != dropped) return;

            if (dropped.WasPlaying) { _wantedKey = dropped.Device.Key; _wantedUntil = Environment.TickCount64 + 30_000; }
            bool? ok = false;
            try { ok = await Task.Run(() => _audio.AcceptConnectionAsync(container)); }
            catch (Exception e) { Log.Write("AirPods not brought back: " + e); }
            Log.Write($"{dropped.Device.Name} came back: {ok}");
            RequestRefresh();
            if (ok == true) return;
            dropped.LinkLost = ok == null;
            dropped.CaseOpened = false;
        }
    }

    public bool IsEmpty => Devices.Count == 0;

    /// <summary>Updates lines in place instead of rebuilding the list, so keyboard focus and hover survive.</summary>
    void Sync(List<Device> devices)
    {
        var keys = devices.Select(d => d.Key).ToHashSet();
        var numbers = new HashSet<int>();
        // Devices that are away keep their number, hidden ones do not take any.
        var shown = _settings.Order.Where(n => !_settings.Hidden.Contains(n)).ToList();
        for (var i = Devices.Count - 1; i >= 0; i--)
            if (!keys.Contains(Devices[i].Key)) Devices.RemoveAt(i);
        for (var i = 0; i < devices.Count; i++)
        {
            var d = devices[i];
            var row = Devices.FirstOrDefault(r => r.Key == d.Key);
            if (row == null) Devices.Insert(i, row = new DeviceRow(d.Key, d.Container));
            else if (Devices.IndexOf(row) is var at && at != i) Devices.Move(at, i);

            row.Name = d.Name;
            row.CanMoveUp = i > 0;
            row.CanMoveDown = i < devices.Count - 1;
            row.IsHidden = _settings.Hidden.Contains(d.Name);
            var number = shown.IndexOf(d.Name) + 1;
            row.Number = number is > 0 and <= 9 && numbers.Add(number) ? number : null;    // of two devices with one name the first gets the key
            row.OutputId = d.OutputId;
            row.IsDefault = d.IsDefault;
            if (row.Connected != d.Connected) row.Failed = false;
            row.Connected = d.Connected;
            row.Charge = d.Charge;
        }
    }

    // ---- Permanent order ----

    void KeepPlaces(IEnumerable<Device> devices)
    {
        var added = devices.Select(d => d.Name).Distinct().Except(_settings.Order).ToList();
        if (added.Count == 0) return;
        _settings.Order.AddRange(added);
        _settings.Save();
    }

    /// <summary>Puts the line in another place. Names of devices that are away now stay where they are in the order.</summary>
    public void MoveTo(DeviceRow row, int place)
    {
        var from = Devices.IndexOf(row);
        if (from < 0 || place < 0 || place >= Devices.Count || place == from) return;
        var names = Devices.Select(d => d.Name).ToList();
        names.RemoveAt(from);
        names.Insert(place, row.Name);
        names = names.Distinct().ToList();
        var order = _settings.Order;
        var slots = names.Select(n => order.IndexOf(n)).Order().ToList();
        for (var i = 0; i < slots.Count; i++) order[slots[i]] = names[i];
        ShowAgain();
    }

    public void Move(DeviceRow row, int step)
    {
        MoveTo(row, Devices.IndexOf(row) + step);
        SaveOrder();
    }

    public void SaveOrder() => _settings.Save();

    public void Pick(int number)
    {
        if (Devices.FirstOrDefault(d => d.Number == number) is { } row) Pick(row);
    }

    /// <summary>Sends sound to the device. If it is not connected, connects it, and the sound follows once it is there.</summary>
    public void Pick(DeviceRow row)
    {
        if (row.CanPlay) { SelectOutput(row); return; }
        if (row.Container == null) return;
        _wantedKey = row.Key;
        _wantedUntil = Environment.TickCount64 + 60_000;
        if (!row.Connected) ToggleConnection(row);
    }

    // The headphones may also connect by themselves after our attempt has run out, for example when the case is opened late.
    void FollowWish()
    {
        if (_wantedKey == null) return;
        if (Environment.TickCount64 > _wantedUntil) { _wantedKey = null; return; }
        if (Devices.FirstOrDefault(d => d.Key == _wantedKey) is { CanPlay: true } row) SelectOutput(row);
    }

    // ---- Arranging the list: order and hidden devices ----

    void ShowAgain() => Apply(_last with { Volume = HasVolume ? (float)(Volume / 100) : null, Muted = Muted });

    /// <summary>The list is being arranged: hidden devices are shown too, lines are dragged instead of picked.</summary>
    public bool IsArranging
    {
        get => _isArranging;
        set
        {
            if (!Set(ref _isArranging, value)) return;
            Notify(nameof(ArrangeText));
            if (!value) FinishRenaming(save: true);
            ShowAgain();
        }
    }
    public string ArrangeText => _isArranging ? "Done" : "Edit list";

    public void BeginRenaming(DeviceRow row)
    {
        FinishRenaming(save: true);
        row.NewName = row.Name;
        row.IsRenaming = true;
    }

    /// <returns>False if nothing was being renamed.</returns>
    public bool FinishRenaming(bool save)
    {
        if (Devices.FirstOrDefault(d => d.IsRenaming) is not { } row) return false;
        row.IsRenaming = false;
        if (save && row.NewName.Trim() is var name && name != row.Name) Rename(row, name);
        return true;
    }

    async void Rename(DeviceRow row, string name)
    {
        while (_renaming) await Task.Delay(50);
        _renaming = true;
        var old = row.Name;
        if (name.Length > 0) row.Name = name;   // at once; what Windows has made of it comes below
        try
        {
            var originals = new Dictionary<string, string>(_settings.OriginalNames);    // a copy: settings may be saved meanwhile
            var ok = await Task.Run(() => _audio.Rename(row.Key, row.Container, name, originals));
            _settings.OriginalNames = originals;
            if (!ok) Log.Write($"not renamed: {old} -> {name}");
            var now = await Task.Run(_audio.Read);
            if (now.Devices.FirstOrDefault(d => d.Key == row.Key) is { } device && device.Name != old) KeepUnderNewName(old, device.Name, now.Devices);
            _settings.Save();
            Apply(now);
        }
        catch (Exception e) { Log.Write("not renamed: " + e); }
        finally
        {
            _renaming = false;
            _renamed++;
            RequestRefresh();
        }
    }

    // The place, the number and "hidden" go by name, so they move to the new one.
    void KeepUnderNewName(string old, string name, IReadOnlyList<Device> devices)
    {
        var order = _settings.Order;
        var shared = devices.Any(d => d.Name == old);   // another device still goes by the old name
        if (devices.Count(d => d.Name == name) == 1) order.Remove(name);    // left from a device that is gone
        var at = order.IndexOf(old);
        if (!order.Contains(name)) order.Insert(at < 0 ? order.Count : at, name);
        if (!shared) order.Remove(old);
        if (_settings.Hidden.Contains(old)) _settings.Hidden.Add(name);
        else _settings.Hidden.Remove(name);
        if (!shared) _settings.Hidden.Remove(old);
    }

    public void ToggleHidden(DeviceRow row)
    {
        if (!_settings.Hidden.Remove(row.Name)) _settings.Hidden.Add(row.Name);
        _settings.Save();
        ShowAgain();
    }

    /// <summary>Old error messages and the arranging mode do not carry over to the next opening.</summary>
    public void OnOpening()
    {
        foreach (var row in Devices) row.Failed = false;
        IsArranging = false;
    }

    public void OnOpened()
    {
        RequestRefresh();   // the list is already up to date; this picks up battery levels, which have no events
        _isOpen = true;
        _airPods.Listen(_listening = true);
        _tick.Start();      // the charge has no "gone silent" event
    }

    public void OnClosed()
    {
        _tick.Stop();
        _isOpen = false;
        ListenIfNeeded();
    }

    // ---- Actions ----

    public async void SelectOutput(DeviceRow row)
    {
        _wantedKey = null;      // the latest choice wins
        if (_dropped != null) _dropped.WasPlaying = false;
        if (row.OutputId is not { } id) return;
        foreach (var r in Devices) r.IsDefault = r == row;  // show the choice at once, the refresh below corrects it if needed
        try { if (!await Task.Run(() => _audio.SetDefaultOutput(id))) Log.Write("output not changed: " + row.Name); }
        catch (Exception e) { Log.Write("output not changed: " + e); }
        RequestRefresh();
    }

    public async void ToggleConnection(DeviceRow row)
    {
        if (row.Target != null || row.Container is not { } container) return;
        var connect = !row.Connected;
        if (_dropped?.Device.Key == row.Key) _dropped = null;   // the user has taken over
        if (!connect && row.Key == _wantedKey) _wantedKey = null;
        row.Failed = false;
        row.Target = connect;
        var ok = false;
        try { ok = await Task.Run(() => _audio.SetConnectedAsync(container, connect)); }
        catch (Exception e) { Log.Write("connection failed: " + e); }
        Log.Write($"{(connect ? "connect" : "disconnect")} {row.Name}: {ok}");
        if (ok) row.Connected = connect;
        row.Target = null;
        row.Failed = !ok;
        RequestRefresh();
    }

    // ---- Volume ----

    public bool HasVolume { get => _hasVolume; private set => Set(ref _hasVolume, value); }
    public string VolumeText => HasVolume ? Math.Round(_volume).ToString() : "–";
    public string VolumeIcon => _muted || _volume < 0.5 ? "\uE74F" : _volume < 34 ? "\uE993" : _volume < 67 ? "\uE994" : "\uE995";
    public string MuteText => _muted ? "Unmute" : "Mute";

    /// <summary>0–100. Setting it changes the real volume.</summary>
    public double Volume
    {
        get => _volume;
        set
        {
            value = Math.Clamp(value, 0, 100);
            if (!HasVolume || value == _volume) return;
            _volume = value;
            NotifyVolume();
            _volumeToSend = (float)(value / 100);
            _volumeSetAt = Environment.TickCount64;
            HoldVolume(1500);
            if (Muted && value > 0) Muted = false;
            SendVolume();
            if (!_draggingVolume) RequestSample(350);   // wheel and keys: when the turning stops
        }
    }

    public void BeginVolumeDrag()
    {
        _draggingVolume = true;
        _sampleDelay.Stop();
    }

    public void EndVolumeDrag()
    {
        _draggingVolume = false;
        HoldVolume(1500);
        RequestSample(Environment.TickCount64 - _sampleAskedAt < 500 ? 350 : 0);     // a series of clicks counts as one
    }

    /// <summary>Plays the sample after a quiet time, and never over the previous one: cut off again and again, it only crackles.</summary>
    void RequestSample(int quiet)
    {
        const int length = 1500;    // the sound itself is 1.3 s
        var now = Environment.TickCount64;
        _sampleAskedAt = now;
        _sampleDelay.Stop();
        var wait = Math.Max(quiet, _samplePlayedAt + length - now);
        if (wait <= 0) { PlaySample(); return; }
        _sampleDelay.Interval = TimeSpan.FromMilliseconds(wait);
        _sampleDelay.Start();
    }

    /// <summary>A short sound to judge the new volume by.</summary>
    void PlaySample()
    {
        _sampleDelay.Stop();
        if (!HasVolume || Muted) return;
        _samplePlayedAt = Environment.TickCount64;
        Task.Run(_audio.PlaySample);
    }

    public bool Muted
    {
        get => _muted;
        set
        {
            if (!HasVolume || value == _muted) return;
            _muted = value;
            NotifyVolume();
            Task.Run(() => _audio.SetMute(value));
        }
    }

    // While the slider is dragged only the latest position matters, so skipped ones are never sent.
    async void SendVolume()
    {
        if (_sendingVolume) return;
        _sendingVolume = true;
        try
        {
            while (_volumeToSend is { } level)
            {
                _volumeToSend = null;
                await Task.Run(() => _audio.SetVolume(level));
            }
        }
        catch (Exception e) { Log.Write("volume not set: " + e); }
        finally { _sendingVolume = false; }
    }

    // Some Bluetooth speakers change the volume gradually and report old values up to a second later.
    // Shown as they come, they make the slider jump, and the next wheel step would start from a wrong place.
    void HoldVolume(int milliseconds)
    {
        _volumeHold.Stop();
        _volumeHold.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _volumeHold.Start();
    }

    void ShowVolume(float level, bool muted)
    {
        if (_sendingVolume || _draggingVolume) return;     // the user is moving the slider right now
        if (_volumeHold.IsEnabled)
        {
            // Still on its way: wait for silence, but not forever, as something else may be changing the volume.
            if (Environment.TickCount64 - _volumeSetAt is > 800 and < 4000) HoldVolume(700);
            return;
        }
        _volume = level * 100;
        _muted = muted;
        NotifyVolume();
    }

    void NotifyVolume()
    {
        Notify(nameof(Volume));
        Notify(nameof(VolumeText));
        Notify(nameof(VolumeIcon));
        Notify(nameof(MuteText));
    }
}
