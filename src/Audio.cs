// Windows audio plumbing: WASAPI streams, the list of audio devices, and PolicyConfig, the
// interface the Sound control panel itself uses to rename devices and change the default ones.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorClass { }
[ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")] class PolicyConfigClass { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator
{
    IMMDeviceCollection EnumAudioEndpoints(int flow, int stateMask);
    [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    IMMDevice GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id);
}

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceCollection
{
    int GetCount();
    IMMDevice Item(int index);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice
{
    [return: MarshalAs(UnmanagedType.IUnknown)] object Activate(ref Guid iid, int context, IntPtr parameters);
    IPropertyStore OpenPropertyStore(int access);
    [return: MarshalAs(UnmanagedType.LPWStr)] string GetId();
}

[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPropertyStore
{
    int GetCount();
    PropertyKey GetAt(int index);
    void GetValue(ref PropertyKey key, out PropVariant value);
}

// Slots that are never called are only placeholders that keep the later methods in place.
[ComImport, Guid("726778CD-F60A-4EDA-82DE-E47610CD78AA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioClient2
{
    void Initialize(int shareMode, int flags, long duration, long periodicity, ref WaveFormat format, IntPtr session);
    int GetBufferSize();
    long GetStreamLatency();
    int GetCurrentPadding();
    void IsFormatSupported();
    void GetMixFormat();
    void GetDevicePeriod();
    void Start();
    void Stop();
    void Reset();
    void SetEventHandle(IntPtr handle);
    [return: MarshalAs(UnmanagedType.IUnknown)] object GetService(ref Guid iid);
    void IsOffloadCapable();
    void SetClientProperties(ref ClientProperties properties);
}

[ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioCaptureClient
{
    void GetBuffer(out IntPtr data, out int frames, out int flags, out long position, out long clock);
    void ReleaseBuffer(int frames);
    int GetNextPacketSize();
}

[ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioRenderClient
{
    IntPtr GetBuffer(int frames);
    void ReleaseBuffer(int frames, int flags);
}

[ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPolicyConfig
{
    void GetMixFormat();
    void GetDeviceFormat();
    void ResetDeviceFormat();
    void SetDeviceFormat();
    void GetProcessingPeriod();
    void SetProcessingPeriod();
    void GetShareMode();
    void SetShareMode();
    void GetPropertyValue();
    void SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, int fxStore, ref PropertyKey key, ref PropVariant value);
    void SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
}

[StructLayout(LayoutKind.Sequential)]
struct PropertyKey
{
    public Guid Format;
    public int Id;
    public PropertyKey(string format, int id) { Format = new Guid(format); Id = id; }
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
struct PropVariant
{
    [FieldOffset(0)] public short Type;
    [FieldOffset(8)] public IntPtr Pointer;
}

[StructLayout(LayoutKind.Sequential, Pack = 2)]
struct WaveFormat
{
    public short Tag, Channels;
    public int Rate, BytesPerSecond;
    public short BlockAlign, Bits, Extra;
}

[StructLayout(LayoutKind.Sequential)]
struct ClientProperties
{
    public int Size, IsOffload, Category, Options;
}

struct Packet
{
    public long Clock;       // QPC time of the first frame, 100 ns units
    public long Position;    // device position of the first frame
    public int Flags;        // 1 = discontinuity, 2 = silent, 4 = timestamp error
    public int Frames;
    public float[] Values;   // Frames x channels, interleaved
}

enum StreamKind { Capture, Loopback, Render }

// One shared-mode WASAPI stream in 48 kHz float, as many channels as asked for (Windows converts).
sealed class AudioStream : IDisposable
{
    static readonly Guid AudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    static readonly Guid AudioClient2 = new Guid("726778CD-F60A-4EDA-82DE-E47610CD78AA");
    static readonly Guid CaptureClient = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    static readonly Guid RenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    IAudioClient2 client;
    IAudioCaptureClient capture;
    IAudioRenderClient render;
    bool started;
    public readonly int Channels;
    public readonly int Capacity;

    public AudioStream(IMMDeviceEnumerator devices, string id, StreamKind kind, int channels, bool raw)
    {
        Channels = channels;
        IMMDevice device = devices.GetDevice(id);
        try
        {
            Guid iid = raw ? AudioClient2 : AudioClient;
            client = (IAudioClient2)device.Activate(ref iid, 23, IntPtr.Zero);
        }
        finally { Marshal.ReleaseComObject(device); }
        try
        {
            if (raw)
            {
                ClientProperties properties = new ClientProperties { Size = 16, Options = 1 };  // raw: no Windows voice processing
                client.SetClientProperties(ref properties);
            }
            WaveFormat format = new WaveFormat
            {
                Tag = 3, Channels = (short)channels, Rate = Dsp.Rate, BytesPerSecond = Dsp.Rate * channels * 4,
                BlockAlign = (short)(channels * 4), Bits = 32
            };
            int flags = unchecked((int)0x88000000) | (kind == StreamKind.Loopback ? 0x00020000 : 0);  // auto-convert, loopback
            client.Initialize(0, flags, 1000000, 0, ref format, IntPtr.Zero);
            Guid service = kind == StreamKind.Render ? RenderClient : CaptureClient;
            object interfaceObject = client.GetService(ref service);
            if (kind == StreamKind.Render) render = (IAudioRenderClient)interfaceObject;
            else capture = (IAudioCaptureClient)interfaceObject;
            Capacity = client.GetBufferSize();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Start()
    {
        client.Start();
        started = true;
    }

    public int Remaining { get { return Capacity - client.GetCurrentPadding(); } }

    public bool Read(out Packet packet)
    {
        packet = new Packet();
        if (capture.GetNextPacketSize() == 0) return false;
        IntPtr data;
        capture.GetBuffer(out data, out packet.Frames, out packet.Flags, out packet.Position, out packet.Clock);
        try
        {
            packet.Values = new float[packet.Frames * Channels];
            if ((packet.Flags & 2) == 0 && packet.Frames > 0) Marshal.Copy(data, packet.Values, 0, packet.Values.Length);
        }
        finally { capture.ReleaseBuffer(packet.Frames); }
        return true;
    }

    public void Write(float[] interleaved, int frames)
    {
        if (frames == 0) return;
        IntPtr destination = render.GetBuffer(frames);
        Marshal.Copy(interleaved, 0, destination, frames * Channels);
        render.ReleaseBuffer(frames, 0);
    }

    public void Dispose()
    {
        try
        {
            if (started)
            {
                started = false;
                client.Stop();
            }
        }
        catch (COMException) { }  // the device may already be gone
        finally
        {
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (render != null) Marshal.ReleaseComObject(render);
            if (client != null) Marshal.ReleaseComObject(client);
            capture = null;
            render = null;
            client = null;
        }
    }
}

sealed class Endpoint
{
    public string Id, Name, Interface, Hardware;
    public int Flow;   // 0 = playback, 1 = recording
}

static class AudioDevices
{
    static readonly PropertyKey DeviceDesc = new PropertyKey("a45c254e-df1c-4efd-8020-67d146a850e0", 2);     // "Mikrofon"
    static readonly PropertyKey InterfaceName = new PropertyKey("b3f8fa53-0004-438e-9003-51a46e139bfc", 6);  // "USB Audio Device"
    static readonly PropertyKey HardwarePath = new PropertyKey("b3f8fa53-0004-438e-9003-51a46e139bfc", 2);   // "{1}.USB\VID_...&PID_..."

    [DllImport("ole32.dll")]
    static extern int PropVariantClear(ref PropVariant value);

    public static IMMDeviceEnumerator Enumerator() { return (IMMDeviceEnumerator)new MMDeviceEnumeratorClass(); }

    static string Text(IPropertyStore store, PropertyKey key)
    {
        PropVariant value;
        store.GetValue(ref key, out value);
        try { return value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) ?? "" : ""; }  // 31 = text
        finally { PropVariantClear(ref value); }
    }

    // The active (present and enabled) endpoints, with the names the Sound settings show.
    public static List<Endpoint> List()
    {
        List<Endpoint> list = new List<Endpoint>();
        IMMDeviceEnumerator enumerator = Enumerator();
        try
        {
            for (int flow = 0; flow < 2; flow++)
            {
                IMMDeviceCollection collection = enumerator.EnumAudioEndpoints(flow, 1);
                try
                {
                    for (int i = 0; i < collection.GetCount(); i++)
                    {
                        IMMDevice device = collection.Item(i);
                        try
                        {
                            IPropertyStore store = device.OpenPropertyStore(0);
                            try
                            {
                                list.Add(new Endpoint
                                {
                                    Id = device.GetId(), Flow = flow, Name = Text(store, DeviceDesc),
                                    Interface = Text(store, InterfaceName), Hardware = Text(store, HardwarePath)
                                });
                            }
                            finally { Marshal.ReleaseComObject(store); }
                        }
                        finally { Marshal.ReleaseComObject(device); }
                    }
                }
                finally { Marshal.ReleaseComObject(collection); }
            }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
        return list;
    }

    public static void Rename(string id, string name)
    {
        IPolicyConfig policy = (IPolicyConfig)new PolicyConfigClass();
        PropertyKey key = DeviceDesc;
        PropVariant value = new PropVariant { Type = 31, Pointer = Marshal.StringToCoTaskMemUni(name) };
        try { policy.SetPropertyValue(id, 0, ref key, ref value); }
        finally
        {
            Marshal.FreeCoTaskMem(value.Pointer);
            Marshal.ReleaseComObject(policy);
        }
    }

    public static string DefaultId(int flow, int role)
    {
        IMMDeviceEnumerator enumerator = Enumerator();
        try
        {
            IMMDevice device;
            if (enumerator.GetDefaultAudioEndpoint(flow, role, out device) != 0 || device == null) return null;
            try { return device.GetId(); }
            finally { Marshal.ReleaseComObject(device); }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    // Makes the endpoint the default for all three roles (console, multimedia, communications).
    public static void SetDefault(string id, int flow)
    {
        IPolicyConfig policy = (IPolicyConfig)new PolicyConfigClass();
        try
        {
            for (int role = 0; role < 3; role++)
                if (!string.Equals(DefaultId(flow, role), id, StringComparison.OrdinalIgnoreCase)) policy.SetDefaultEndpoint(id, role);
        }
        finally { Marshal.ReleaseComObject(policy); }
    }
}

// The four endpoints the filter needs: the R36's two ends and the virtual cable's two ends.
sealed class Devices
{
    public Endpoint Headphone, HeadsetMic, CableIn, CableMic;

    public bool Complete { get { return Headphone != null && HeadsetMic != null && CableIn != null && CableMic != null; } }

    // The microphone end of the VB-CABLE virtual cable, whatever Windows currently calls it.
    public static Endpoint FindCableMic(List<Endpoint> all)
    {
        return all.Find(delegate(Endpoint e) { return e.Flow == 1 && e.Interface == Cable.Interface; });
    }

    public static Devices Find()
    {
        List<Endpoint> all = AudioDevices.List();
        Devices found = new Devices();
        // The R36 Drop's USB dongle is a C-Media chip with this hardware id. Other hardware revisions
        // may differ, so fall back to the generic name Windows gives such chips.
        List<Endpoint> headset = all.FindAll(delegate(Endpoint e) { return e.Hardware.IndexOf("VID_0D8C&PID_0012", StringComparison.OrdinalIgnoreCase) >= 0; });
        if (headset.Count == 0) headset = all.FindAll(delegate(Endpoint e) { return e.Interface.IndexOf("USB Audio Device", StringComparison.OrdinalIgnoreCase) >= 0; });
        found.Headphone = headset.Find(delegate(Endpoint e) { return e.Flow == 0; });
        found.HeadsetMic = headset.Find(delegate(Endpoint e) { return e.Flow == 1; });
        // The cleaned microphone goes out through the virtual cable: the filter plays into its
        // playback end (not the 16-channel one) and Windows offers the other end as a microphone.
        found.CableMic = FindCableMic(all);
        if (found.CableMic != null)
            found.CableIn = all.Find(delegate(Endpoint e)
            {
                return e.Flow == 0 && e.Interface == Cable.Interface && !Regex.IsMatch(e.Name, @"16\s*ch", RegexOptions.IgnoreCase);
            });
        return found;
    }
}
