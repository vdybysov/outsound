using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;

namespace Outsound;

/// <summary>Charge in percent, in steps of 10. Null = the AirPods did not say.</summary>
record AirPodsCharge(int? Left, int? Right, int? Case);

/// <summary>
/// AirPods do not report their charge to Windows, but they broadcast it over Bluetooth LE when worn or when the case is open.
/// The format is not documented by Apple. It carries no owner, only the model, so of several alike the nearest one wins.
/// </summary>
sealed class AirPodsBattery
{
    const ushort Apple = 0x004C;
    const int TooFar = -86;     // dBm
    static readonly TimeSpan RepeatAfter = TimeSpan.FromMinutes(10), ForgetSignalAfter = TimeSpan.FromSeconds(15);

    sealed record Heard(AirPodsCharge Charge, short Signal, DateTime At);
    readonly Dictionary<ushort, Heard> _heard = [];
    readonly Lock _gate = new(), _watcherGate = new();
    BluetoothLEAdvertisementWatcher? _watcher;
    volatile bool _wanted;
    readonly Dictionary<ushort, DateTime> _closedSince = [];     // MaxValue = already reported

    /// <summary>A charge level changed. Raised on a background thread.</summary>
    public event Action? Changed;

    /// <summary>The case was closed with both buds in it. They go silent, but Windows notices the lost link only about 20 s later.</summary>
    public event Action<ushort>? CaseClosed;
    /// <summary>The case reported as closed is open again.</summary>
    public event Action<ushort>? CaseOpened;

    /// <summary>Meant to be on only when needed: scanning takes some radio time from Bluetooth sound.</summary>
    public void Listen(bool on)
    {
        _wanted = on;
        Task.Run(() =>
        {
            lock (_watcherGate)
            {
                if (_watcher is { Status: BluetoothLEAdvertisementWatcherStatus.Aborted or BluetoothLEAdvertisementWatcherStatus.Stopped })
                {
                    _watcher.Received -= OnReceived;    // Bluetooth was switched off in the meantime
                    _watcher = null;
                }
                // Quick open-close may run these out of order, so each run applies the latest wish, not its own.
                if (_wanted == (_watcher != null)) return;
                try
                {
                    if (_watcher != null)
                    {
                        _watcher.Received -= OnReceived;
                        _watcher.Stop();
                        _watcher = null;
                    }
                    else
                    {
                        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Passive };
                        watcher.AdvertisementFilter.Advertisement.ManufacturerData.Add(new BluetoothLEManufacturerData { CompanyId = Apple });
                        watcher.Received += OnReceived;
                        watcher.Start();
                        _watcher = watcher;
                    }
                    Log.Write("AirPods listener on: " + (_watcher != null));
                }
                catch (Exception e)     // for example, Bluetooth is off
                {
                    _watcher = null;
                    Log.Write("AirPods listener: " + e.Message);
                }
            }
        });
    }

    public (AirPodsCharge Charge, TimeSpan Age)? Get(ushort model)
    {
        lock (_gate) return _heard.TryGetValue(model, out var h) ? (h.Charge, DateTime.UtcNow - h.At) : null;
    }

    void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs e)
    {
        var signal = e.RawSignalStrengthInDBm;
        if (signal < TooFar) return;
        foreach (var section in e.Advertisement.ManufacturerData)
        {
            if (section.CompanyId != Apple) continue;
            var data = new byte[section.Data.Length];
            using (var reader = DataReader.FromBuffer(section.Data)) reader.ReadBytes(data);
            if (!TryParse(data, out var model, out var charge)) continue;

            bool changed, closed, opened;
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                var known = _heard.GetValueOrDefault(model);
                // A clearly weaker signal right after a strong one is somebody else's pair.
                if (known != null && now - known.At < ForgetSignalAfter && signal < known.Signal - 12) continue;
                changed = known == null || known.Charge != charge || now - known.At >= RepeatAfter;
                _heard[model] = new Heard(charge, signal, now);
                opened = !IsCaseClosed(data) && _closedSince.GetValueOrDefault(model) == DateTime.MaxValue;
                closed = JustClosed(model, IsCaseClosed(data), now);
            }
            if (closed) CaseClosed?.Invoke(model);
            if (opened) CaseOpened?.Invoke(model);
            if (changed) Changed?.Invoke();
        }
    }

    // Only when it stays closed for a moment: other AirPods of this model nearby would break the row with their own state.
    bool JustClosed(ushort model, bool closed, DateTime now)
    {
        if (!closed) { _closedSince.Remove(model); return false; }
        if (!_closedSince.TryGetValue(model, out var since)) { _closedSince[model] = now; return false; }
        if (since == DateTime.MaxValue || now - since < TimeSpan.FromMilliseconds(400)) return false;
        _closedSince[model] = DateTime.MaxValue;
        return true;
    }

    // State bit 2 = both buds are in the case, lid bit 3 = the lid is closed.
    internal static bool IsCaseClosed(byte[] data) => (data[5] & 0x04) != 0 && (data[8] & 0x08) != 0;

    // 07 = headphones nearby, length, 01 = normal mode, model (2 bytes), state, charge of the two buds (4 bits each),
    // charging flags (4 bits) + charge of the case (4 bits), ... Charge is 0–10, anything above means "unknown".
    // The bud that is sending puts itself in the low bits; state bit 5 says that it is the left one.
    internal static bool TryParse(byte[] data, out ushort model, out AirPodsCharge charge)
    {
        model = 0;
        charge = new AirPodsCharge(null, null, null);
        if (data.Length < 9 || data[0] != 0x07 || data[2] != 0x01) return false;
        model = (ushort)(data[3] | data[4] << 8);
        int? sender = Percent(data[6] & 15), other = Percent(data[6] >> 4), box = Percent(data[7] & 15);
        charge = (data[5] & 0x20) != 0 ? new AirPodsCharge(sender, other, box) : new AirPodsCharge(other, sender, box);
        return charge != new AirPodsCharge(null, null, null);
    }

    static int? Percent(int tenths) => tenths <= 10 ? tenths * 10 : null;
}
