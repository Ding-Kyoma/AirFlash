using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
namespace AirFlash.App.Services;

/// <summary>
/// Reads endpoint names by property key. MMDevice.FriendlyName walks the whole
/// property store, which takes hundreds of milliseconds per endpoint on systems
/// whose drivers publish many properties, and stalls every queued audio operation.
/// </summary>
internal static class EndpointNames
{
    private static readonly Guid DeviceProperties = new("a45c254e-df1c-4efd-8020-67d146a850e0");
    private static readonly Guid InterfaceProperties = new("026e516e-b814-414b-83cd-856d6fef4822");
    private const int FriendlyNameId = 14, DescriptionId = 2, ReadAccess = 0;
    private const ushort UnicodeString = 31;

    /// <summary>True for the properties that make up an endpoint's display name.</summary>
    internal static bool IsNameProperty(PropertyKey key) =>
        key.formatId == DeviceProperties && key.propertyId is FriendlyNameId or DescriptionId
        || key.formatId == InterfaceProperties && key.propertyId == DescriptionId;

    /// <summary>The friendly name, or null when it cannot be read directly.</summary>
    internal static string? Read(string endpointId)
    {
        IEnumerator? enumerator = null;
        IDevice? device = null;
        IStore? store = null;
        try
        {
            var (type, id) = (EnumeratorClass, typeof(IEnumerator).GUID);
            if (CoCreateInstance(ref type, IntPtr.Zero, AnyContext, ref id, out var pointer) < 0) return null;
            enumerator = Own<IEnumerator>(pointer);
            if (enumerator.GetDevice(endpointId, out pointer) < 0) return null;
            device = Own<IDevice>(pointer);
            if (device.OpenPropertyStore(ReadAccess, out pointer) < 0) return null;
            store = Own<IStore>(pointer);
            var key = new Key { Format = DeviceProperties, Id = FriendlyNameId };
            if (store.GetValue(ref key, out var value) < 0) return null;
            try { return value.Type == UnicodeString ? Marshal.PtrToStringUni(value.Pointer) : null; }
            finally { _ = PropVariantClear(ref value); }
        }
        catch (Exception error) when (error is COMException or InvalidCastException) { return null; }
        finally
        {
            if (store is not null) Marshal.FinalReleaseComObject(store);
            if (device is not null) Marshal.FinalReleaseComObject(device);
            if (enumerator is not null) Marshal.FinalReleaseComObject(enumerator);
        }
    }

    // The system enumerator is a process-wide singleton that NAudio also wraps. A
    // unique wrapper keeps both the managed type and the release separate from it.
    private static T Own<T>(IntPtr pointer) where T : class
    {
        try { return (T)Marshal.GetUniqueObjectForIUnknown(pointer); }
        finally { Marshal.Release(pointer); }
    }

    private const int AnyContext = 23;
    private static readonly Guid EnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(ref Guid type, IntPtr outer, int context, ref Guid id, out IntPtr result);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref Variant value);
    [StructLayout(LayoutKind.Sequential)] private struct Key { public Guid Format; public int Id; }
    [StructLayout(LayoutKind.Sequential)] private struct Variant { public ushort Type; private ushort _a, _b, _c; public IntPtr Pointer; private IntPtr _d; }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IntPtr device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr device);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        [PreserveSig] int Activate(ref Guid id, int context, IntPtr parameters, out IntPtr result);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
    }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out Key key);
        [PreserveSig] int GetValue(ref Key key, out Variant value);
    }
}
