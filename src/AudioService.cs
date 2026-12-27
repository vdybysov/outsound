using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Outsound;

/// <summary>One line of the panel: an audio output, a Bluetooth audio device, or both at once.</summary>
/// <param name="OutputId">Where to send sound; null while a Bluetooth device is not connected.</param>
/// <param name="Container">Bluetooth device to connect or disconnect; null for wired outputs.</param>
record Device(string Key, string Name, string? OutputId, bool IsDefault, Guid? Container, bool Connected, Charge? Charge, ushort? AppleModel = null);
/// <param name="IsFresh">False = the last known value, it may be out of date.</param>
/// <param name="Percent">For devices with one battery; AirPods have <paramref name="Parts"/> instead.</param>
record Charge(int? Percent, bool IsFresh, AirPodsCharge? Parts = null);
record AudioSnapshot(IReadOnlyList<Device> Devices, float? Volume, bool Muted);

/// <summary>
/// Everything that talks to Windows audio. Create it and call it only from thread-pool threads: they share
/// one COM apartment, so the objects kept here never need marshalling and the UI thread never waits on a driver.
/// </summary>
sealed class AudioService(AirPodsBattery airPods) : IMMNotificationClient, IAudioEndpointVolumeCallback
{
    static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(18), DisconnectTimeout = TimeSpan.FromSeconds(12), RepeatAfter = TimeSpan.FromSeconds(6);

    // Names that say nothing about the device; for these the adapter name is shown instead, unless the user has chosen such a name.
    static readonly HashSet<string> GenericNames = new(StringComparer.CurrentCultureIgnoreCase)
        { "Speakers", "Headphones", "Headset", "Headset Earphone", "Динамики", "Наушники", "Головной телефон", "Гарнитура" };

    readonly IMMDeviceEnumerator _devices = CoreAudio.CreateEnumerator();
    readonly IPolicyConfig _policy = CoreAudio.CreatePolicyConfig();
    readonly Lock _volumeLock = new();
    Guid _context = Guid.NewGuid();     // marks our own volume changes, so they are not echoed back to the slider
    IAudioEndpointVolume? _volume;
    string? _volumeDeviceId;

    /// <summary>The device list or the default output changed. Raised on a Windows audio thread.</summary>
    public event Action? Changed;
    /// <summary>Volume or mute was changed by something other than this app. Raised on a Windows audio thread.</summary>
    public event Action<float, bool>? VolumeChanged;

    /// <summary>Outputs with a name given by the user in the panel.</summary>
    public IReadOnlyCollection<string> Renamed { get => _renamed; set => _renamed = value; }
    volatile IReadOnlyCollection<string> _renamed = [];

    public void StartListening() => _devices.RegisterEndpointNotificationCallback(this);

    sealed record Endpoint(IMMDevice Device, string Id, uint State, bool IsOutput, string Desc, string Adapter, Guid Container, string? BluetoothFilter, bool IsRenamed)
    {
        public bool IsHandsFree => BluetoothFilter?.Contains("bthhfenum", StringComparison.OrdinalIgnoreCase) == true;
        public string BluetoothName => Adapter.Replace(" Hands-Free", "").Trim();
    }

    List<Endpoint> ReadEndpoints()
    {
        var result = new List<Endpoint>();
        if (_devices.EnumAudioEndpoints(CoreAudio.All, CoreAudio.Active | CoreAudio.Disabled | CoreAudio.Unplugged, out var all) != 0) return result;
        all.GetCount(out var count);
        for (uint i = 0; i < count; i++)
        {
            // Devices come and go while we read them: skip whatever stops answering.
            if (all.Item(i, out var device) != 0 || device.GetId(out var id) != 0 || device.GetState(out var state) != 0) continue;
            if (device.OpenPropertyStore(0, out var props) != 0) continue;
            result.Add(new Endpoint(device, id, state,
                IsOutput: id.StartsWith("{0.0.0", StringComparison.Ordinal),
                Desc: props.Read(CoreAudio.DeviceDesc) as string ?? "",
                Adapter: props.Read(CoreAudio.InterfaceName) as string ?? "",
                Container: props.Read(CoreAudio.ContainerId) is Guid c ? c : Guid.Empty,
                BluetoothFilter: FindBluetoothFilter(device),
                IsRenamed: _renamed.Contains(id)));
        }
        return result;
    }

    static string? FindBluetoothFilter(IMMDevice device)
    {
        if (device.Activate<IDeviceTopology>() is not { } topology) return null;
        if (topology.GetConnector(0, out var connector) != 0) return null;
        if (connector.GetDeviceIdConnectedTo(out var id) != 0) return null;
        return id.Contains(@"\bth", StringComparison.OrdinalIgnoreCase) ? id : null;
    }

    public AudioSnapshot Read()
    {
        var endpoints = ReadEndpoints();
        string? defaultId = null;
        if (_devices.GetDefaultAudioEndpoint(CoreAudio.Render, 0, out var def) == 0) def.GetId(out defaultId);

        var outputs = endpoints.Where(e => e.IsOutput && e.State == CoreAudio.Active).ToList();
        var details = BluetoothInfo.ReadAll();
        var bluetooth = endpoints
            .Where(e => e.BluetoothFilter != null && e.Container != Guid.Empty)
            .GroupBy(e => e.Container)
            .Select(g =>
            {
                // Some headsets have a separate low-quality "Hands-Free" output next to the music one: prefer the music one.
                var output = outputs.Where(o => o.Container == g.Key).OrderBy(o => o.Id != defaultId).ThenBy(o => o.IsHandsFree).FirstOrDefault();
                var connected = g.Any(e => e.State == CoreAudio.Active);
                return new Device(g.Key.ToString(), BluetoothName(g),
                    output?.Id, output != null && output.Id == defaultId,
                    g.Key, connected, FindCharge(details.GetValueOrDefault(g.Key), connected), details.GetValueOrDefault(g.Key)?.AppleModel);
            });
        var wired = outputs
            .Where(e => e.BluetoothFilter == null || e.Container == Guid.Empty)
            .Select(e => new Device(e.Id, OutputName(e), e.Id, e.Id == defaultId, null, true, null));
        // Bluetooth first, then by name: lines keep their places when something connects.
        var devices = bluetooth.Concat(wired)
            .OrderBy(d => d.Container == null).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

        var (volume, muted) = ReadVolume(defaultId);
        return new AudioSnapshot(devices, volume, muted);
    }

    // Not connected but heard: the case is open nearby. It falls silent when closed, and the charge should go with it.
    static readonly TimeSpan ConnectedChargeFor = TimeSpan.FromMinutes(10), NearbyChargeFor = TimeSpan.FromSeconds(10);

    Charge? FindCharge(BluetoothDetails? details, bool connected)
    {
        if (details?.AppleModel is { } model && airPods.Get(model) is { } heard)
            return new Charge(null, heard.Age < (connected ? ConnectedChargeFor : NearbyChargeFor), heard.Charge);
        return details?.Battery is { } percent ? new Charge(percent, IsFresh: connected) : null;
    }

    // The name given by the user is on the music output; without it the device goes by its own name.
    static string BluetoothName(IEnumerable<Endpoint> parts)
    {
        var own = parts.OrderBy(e => e.IsHandsFree).ThenBy(e => !e.IsOutput).First();
        return own.IsOutput ? OutputName(own) : own.BluetoothName;
    }

    static string OutputName(Endpoint e)
    {
        if (e.Desc.Length > 0 && (e.IsRenamed || !GenericNames.Contains(e.Desc))) return e.Desc;
        return e.BluetoothFilter != null ? e.BluetoothName : e.Adapter;
    }

    /// <summary>Renames the device in Windows itself: in the sound settings, and Bluetooth devices in their list too.</summary>
    /// <param name="name">Empty = the name it had before.</param>
    /// <param name="originals">Names from before the first renaming; updated here.</param>
    public bool Rename(string key, Guid? container, string name, Dictionary<string, string> originals)
    {
        var parts = ReadEndpoints().Where(e => container != null ? e.Container == container && e.BluetoothFilter != null : e.Id == key).ToList();
        var outputs = parts.Where(e => e.IsOutput && !e.IsHandsFree).ToList();
        if (outputs.Count == 0) outputs = parts.Where(e => e.IsOutput).ToList();
        if (outputs.Count == 0) return false;

        var ownName = outputs[0].BluetoothName;
        if (container != null && !originals.TryAdd(key, ownName)) ownName = originals[key];
        foreach (var e in outputs) originals.TryAdd(e.Id, e.Desc);
        var before = OutputName(outputs[0] with { Desc = originals[outputs[0].Id], IsRenamed = false });
        var restore = name.Length == 0 || name == (container != null ? ownName : before);

        var ok = true;
        foreach (var e in outputs)
        {
            ok &= SetDescription(e.Id, restore ? originals[e.Id] : name);
            if (restore && ok) originals.Remove(e.Id);
        }
        if (container is { } device)
        {
            if (!BluetoothInfo.Rename(device, restore ? ownName : name)) Log.Write("not renamed in the Bluetooth list: " + key);
            if (restore && ok) originals.Remove(key);
        }
        Renamed = [.. originals.Keys];
        return ok;
    }

    bool SetDescription(string id, string text)
    {
        var property = CoreAudio.DeviceDesc;
        var value = new PropVariant { Type = 31, Pointer = Marshal.StringToCoTaskMemUni(text) };     // VT_LPWSTR
        try { return _policy.SetPropertyValue(id, 0, ref property, ref value) == 0; }
        finally { Marshal.FreeCoTaskMem(value.Pointer); }
    }

    public bool SetDefaultOutput(string id)
    {
        var ok = true;
        for (var role = 0; role < 3; role++) ok &= _policy.SetDefaultEndpoint(id, role) == 0;   // console, multimedia, calls
        return ok;
    }

    // ---- Bluetooth ----

    /// <summary>Connects or disconnects and waits for the real result: Windows reports success even if the device is off.</summary>
    public async Task<bool> SetConnectedAsync(Guid container, bool connect)
    {
        if (!SendConnection(container, connect)) return false;
        var clock = Stopwatch.StartNew();
        var sentAt = clock.Elapsed;
        while (true)
        {
            var connected = ReadEndpoints().Any(e => e.Container == container && e.BluetoothFilter != null && e.State == CoreAudio.Active);
            if (connected == connect) return true;
            if (clock.Elapsed > (connect ? ConnectTimeout : DisconnectTimeout)) return false;
            if (connect && clock.Elapsed - sentAt > RepeatAfter)
            {
                // One call lasts about 5 s; the headphones may have been taken out of the case only after it.
                SendConnection(container, connect);
                sentAt = clock.Elapsed;
            }
            await Task.Delay(150).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Turns the sound on for a device that has opened a link to this computer by itself. Never calls the device:
    /// it may be in use by a phone, and which of its owners it goes to is its own choice.
    /// </summary>
    /// <returns>Null if the link was lost on the way.</returns>
    public async Task<bool?> AcceptConnectionAsync(Guid container)
    {
        var clock = Stopwatch.StartNew();
        TimeSpan? sentAt = null;
        while (clock.Elapsed < TimeSpan.FromSeconds(8))
        {
            if (ReadEndpoints().Any(e => e.Container == container && e.BluetoothFilter != null && e.State == CoreAudio.Active)) return true;
            if (!BluetoothInfo.IsLinked(container)) return null;
            if (sentAt == null || clock.Elapsed - sentAt > TimeSpan.FromSeconds(2.5))
            {
                SendConnection(container, connect: true);
                sentAt = clock.Elapsed;
            }
            await Task.Delay(150).ConfigureAwait(false);
        }
        return false;
    }

    bool SendConnection(Guid container, bool connect)
    {
        // Looked up again on every call: Windows may recreate these entries at any time.
        var filters = ReadEndpoints().Where(e => e.Container == container && e.BluetoothFilter != null)
            .Select(e => e.BluetoothFilter!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var sent = false;
        foreach (var id in filters)
        {
            if (_devices.GetDevice(id, out var device) != 0 || device.Activate<IKsControl>() is not { } control) continue;
            var command = new KsProperty
            {
                Set = CoreAudio.BtAudioPropertySet,
                Id = connect ? CoreAudio.OneShotReconnect : CoreAudio.OneShotDisconnect,
                Flags = 1,  // KSPROPERTY_TYPE_GET: that is how these one-shot commands are sent
            };
            sent |= control.KsProperty(ref command, (uint)Marshal.SizeOf<KsProperty>(), IntPtr.Zero, 0, out _) == 0;
        }
        return sent;
    }

    // ---- Volume of the current output ----

    (float?, bool) ReadVolume(string? deviceId)
    {
        lock (_volumeLock)
        {
            if (deviceId != _volumeDeviceId)
            {
                _volume?.UnregisterControlChangeNotify(this);
                _volume = null;
                _volumeDeviceId = null;
                if (deviceId != null && _devices.GetDevice(deviceId, out var device) == 0 && device.Activate<IAudioEndpointVolume>() is { } volume)
                {
                    volume.RegisterControlChangeNotify(this);
                    _volume = volume;
                    _volumeDeviceId = deviceId;
                }
            }
            if (_volume == null || _volume.GetMasterVolumeLevelScalar(out var level) != 0) return (null, false);
            _volume.GetMute(out var muted);
            return (level, muted);
        }
    }

    public void SetVolume(float level)
    {
        lock (_volumeLock) _volume?.SetMasterVolumeLevelScalar(Math.Clamp(level, 0, 1), ref _context);
    }

    /// <summary>Plays the standard Windows sound, the one its own volume slider uses. Cuts off the previous one.</summary>
    public void PlaySample()
    {
        const uint async = 0x1, alias = 0x10000;
        var played = PlaySound(".Default", IntPtr.Zero, async | alias);
        Log.Write("volume sample played: " + played);
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "PlaySoundW")]
    static extern bool PlaySound(string name, IntPtr module, uint flags);

    public void SetMute(bool mute)
    {
        lock (_volumeLock) _volume?.SetMute(mute, ref _context);
    }

    // ---- Callbacks from Windows: only pass the news on, calling audio functions from here can deadlock ----

    int IMMNotificationClient.OnDeviceStateChanged(string id, uint state) { Changed?.Invoke(); return 0; }
    int IMMNotificationClient.OnDeviceAdded(string id) { Changed?.Invoke(); return 0; }
    int IMMNotificationClient.OnDeviceRemoved(string id) { Changed?.Invoke(); return 0; }
    int IMMNotificationClient.OnDefaultDeviceChanged(int flow, int role, string? id)
    {
        if (flow == CoreAudio.Render && role == 0) Changed?.Invoke();
        return 0;
    }
    int IMMNotificationClient.OnPropertyValueChanged(string id, PropertyKey key) => 0;

    int IAudioEndpointVolumeCallback.OnNotify(IntPtr notification)
    {
        var n = Marshal.PtrToStructure<VolumeNotification>(notification);
        if (n.Context != _context) VolumeChanged?.Invoke(n.Volume, n.Muted != 0);
        return 0;
    }
}
