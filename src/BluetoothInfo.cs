using System.Runtime.InteropServices;

namespace Outsound;

/// <param name="Battery">Charge in percent, if the device reports it to Windows.</param>
/// <param name="AppleModel">Apple product number, for AirPods.</param>
record BluetoothDetails(int? Battery, ushort? AppleModel);

/// <summary>What Windows knows about Bluetooth devices besides sound, by device container.</summary>
static class BluetoothInfo
{
    static readonly PropertyKey Battery = new("104EA319-6EE2-4701-BD47-8DDBF425BBE5", 2);
    static readonly PropertyKey Linked = new("83DA6326-97A6-4088-9453-A1923F573B29", 15);
    static readonly PropertyKey Container = new("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c", 2);

    public static Dictionary<Guid, BluetoothDetails> ReadAll()
    {
        var result = new Dictionary<Guid, BluetoothDetails>();
        var percent = new byte[1];
        var container = new byte[16];
        foreach (var (id, node) in Nodes())
        {
            int? battery = Read(node, Battery, percent) && percent[0] <= 100 ? percent[0] : null;
            var model = AppleModel(id);
            if ((battery == null && model == null) || !Read(node, Container, container)) continue;
            var key = new Guid(container);
            var known = result.GetValueOrDefault(key);  // one device has several entries, each with a part of the data
            result[key] = new BluetoothDetails(battery ?? known?.Battery, model ?? known?.AppleModel);
        }
        return result;
    }

    /// <summary>There is a radio link to the device. It may exist without sound.</summary>
    public static bool IsLinked(Guid device)
    {
        var linked = new byte[1];
        var container = new byte[16];
        foreach (var (id, node) in Nodes())
            if (id.StartsWith(@"BTHENUM\DEV_", StringComparison.OrdinalIgnoreCase) && Read(node, Container, container) && new Guid(container) == device)
                return Read(node, Linked, linked) && linked[0] != 0;
        return false;
    }

    /// <summary>Changes the name in the Windows list of Bluetooth devices. The device itself keeps its own.</summary>
    public static bool Rename(Guid device, string name)
    {
        const string prefix = @"BTHENUM\DEV_";
        var container = new byte[16];
        foreach (var (id, node) in Nodes())
        {
            if (!id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !Read(node, Container, container) || new Guid(container) != device) continue;
            var record = new DeviceRecord { Size = Marshal.SizeOf<DeviceRecord>() };
            if (!ulong.TryParse(id.AsSpan(prefix.Length, 12), System.Globalization.NumberStyles.HexNumber, null, out record.Address)) return false;
            if (BluetoothGetDeviceInfo(IntPtr.Zero, ref record) != 0) return false;
            record.Name = name;
            return BluetoothUpdateDeviceRecord(ref record) == 0;
        }
        return false;
    }

    // BLUETOOTH_DEVICE_INFO
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DeviceRecord
    {
        public int Size;
        public ulong Address;
        public uint Class;
        public int Connected, Remembered, Authenticated;
        public long LastSeen1, LastSeen2, LastUsed1, LastUsed2;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string Name;
    }

    [DllImport("bluetoothapis.dll")]
    static extern int BluetoothGetDeviceInfo(IntPtr radio, ref DeviceRecord record);
    [DllImport("bluetoothapis.dll")]
    static extern int BluetoothUpdateDeviceRecord(ref DeviceRecord record);

    static IEnumerable<(string Id, uint Node)> Nodes()
    {
        const uint byEnumerator = 1, includeNotPresent = 1;
        if (CM_Get_Device_ID_List_SizeW(out var size, "BTHENUM", byEnumerator) != 0 || size == 0) yield break;
        var buffer = new char[size];
        if (CM_Get_Device_ID_ListW("BTHENUM", buffer, size, byEnumerator) != 0) yield break;
        foreach (var id in new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            if (CM_Locate_DevNodeW(out var node, id, includeNotPresent) == 0) yield return (id, node);
    }

    // BTHENUM\{service}_VID&0001004C_PID&2013\...
    static ushort? AppleModel(string id)
    {
        const string mark = "_VID&0001004C_PID&";
        var at = id.IndexOf(mark, StringComparison.OrdinalIgnoreCase);
        return at >= 0 && id.Length >= at + mark.Length + 4
            && ushort.TryParse(id.AsSpan(at + mark.Length, 4), System.Globalization.NumberStyles.HexNumber, null, out var model) ? model : null;
    }

    static bool Read(uint node, PropertyKey key, byte[] buffer)
    {
        var size = (uint)buffer.Length;
        return CM_Get_DevNode_PropertyW(node, ref key, out _, buffer, ref size, 0) == 0 && size == buffer.Length;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_ID_List_SizeW(out uint size, string filter, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint size, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_DevNode_PropertyW(uint node, ref PropertyKey key, out uint type, [Out] byte[] buffer, ref uint size, uint flags);
}
