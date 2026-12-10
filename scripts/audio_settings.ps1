param(
    [ValidateSet('Read', 'EffectsOff', 'EffectsOn', 'Select', 'Levels', 'Topology')][string]$Action = 'Read',
    [string]$Playback,
    [string]$Microphone,
    [ValidateRange(0, 1)][double]$PlaybackLevel,
    [ValidateRange(0, 1)][double]$MicrophoneLevel
)

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential)]
public struct AudioPropertyKey {
    public Guid FormatId;
    public uint PropertyId;
}
[StructLayout(LayoutKind.Explicit, Size = 24)]
public struct AudioValue {
    [FieldOffset(0)] public ushort Type;
    [FieldOffset(8)] public uint Value;
}

[ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioPolicy {
    void GetMixFormat();
    void GetDeviceFormat();
    void ResetDeviceFormat();
    void SetDeviceFormat();
    void GetProcessingPeriod();
    void SetProcessingPeriod();
    void GetShareMode();
    void SetShareMode();
    void GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string device, int fx, ref AudioPropertyKey key, out AudioValue value);
    void SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string device, int fx, ref AudioPropertyKey key, ref AudioValue value);
    void SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string device, int role);
}

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioEndpoints {
    void EnumAudioEndpoints();
    IAudioEndpoint GetDefaultAudioEndpoint(int flow, int role);
    IAudioEndpoint GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioEndpoint {
    void Activate(ref Guid id, uint context, IntPtr activationOptions,
        [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    void OpenPropertyStore();
    void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
}

[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioEndpointVolume {
    void RegisterControlChangeNotify();
    void UnregisterControlChangeNotify();
    void GetChannelCount(out uint count);
    void SetMasterVolumeLevel();
    void SetMasterVolumeLevelScalar(float level, IntPtr context);
    void GetMasterVolumeLevel(out float decibels);
    void GetMasterVolumeLevelScalar(out float level);
    void SetChannelVolumeLevel();
    void SetChannelVolumeLevelScalar();
    void GetChannelVolumeLevel();
    void GetChannelVolumeLevelScalar(uint channel, out float level);
    void SetMute();
    void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
}

public static class AudioSettings {
    private static readonly Guid Policy = new Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9");
    private static readonly Guid Enumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");

    public static uint Effects(string device, int update) {
        IAudioPolicy policy = (IAudioPolicy)Activator.CreateInstance(Type.GetTypeFromCLSID(Policy, true));
        var key = new AudioPropertyKey { FormatId = new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), PropertyId = 5 };
        try {
            AudioValue value;
            if (update >= 0) {
                value = new AudioValue { Type = 19, Value = (uint)update };
                policy.SetPropertyValue(device, 1, ref key, ref value);
            }
            policy.GetPropertyValue(device, 1, ref key, out value);
            if (value.Type != 19) throw new InvalidOperationException("Unexpected property type: " + value.Type);
            return value.Value;
        } finally {
            Marshal.FinalReleaseComObject(policy);
        }
    }

    public static string DefaultDevice(int flow, int role) {
        var endpoints = (IAudioEndpoints)Activator.CreateInstance(Type.GetTypeFromCLSID(Enumerator, true));
        try {
            var endpoint = endpoints.GetDefaultAudioEndpoint(flow, role);
            try {
                string id;
                endpoint.GetId(out id);
                return id;
            } finally {
                Marshal.FinalReleaseComObject(endpoint);
            }
        } finally {
            Marshal.FinalReleaseComObject(endpoints);
        }
    }

    public static void SetDefault(string device, int flow) {
        IAudioPolicy policy = (IAudioPolicy)Activator.CreateInstance(Type.GetTypeFromCLSID(Policy, true));
        try {
            for (int role = 0; role < 3; role++)
                if (!String.Equals(DefaultDevice(flow, role), device, StringComparison.OrdinalIgnoreCase))
                    policy.SetDefaultEndpoint(device, role);
        } finally {
            Marshal.FinalReleaseComObject(policy);
        }
    }

    public static string ReadLevel(int flow, string device, float requestedLevel) {
        var endpoints = (IAudioEndpoints)Activator.CreateInstance(Type.GetTypeFromCLSID(Enumerator, true));
        try {
            var endpoint = String.IsNullOrEmpty(device) ? endpoints.GetDefaultAudioEndpoint(flow, 0) : endpoints.GetDevice(device);
            try {
                var iid = typeof(IAudioEndpointVolume).GUID;
                object instance;
                endpoint.Activate(ref iid, 23, IntPtr.Zero, out instance);
                try {
                    var volume = (IAudioEndpointVolume)instance;
                    float level, decibels;
                    bool mute;
                    if (requestedLevel >= 0)
                        volume.SetMasterVolumeLevelScalar(requestedLevel, IntPtr.Zero);
                    volume.GetMasterVolumeLevelScalar(out level);
                    volume.GetMasterVolumeLevel(out decibels);
                    volume.GetMute(out mute);
                    uint channelCount;
                    volume.GetChannelCount(out channelCount);
                    var channels = new string[channelCount];
                    for (uint channel = 0; channel < channelCount; channel++) {
                        float channelLevel;
                        volume.GetChannelVolumeLevelScalar(channel, out channelLevel);
                        channels[channel] = String.Format("{0:P1}", channelLevel);
                    }
                    return String.Format("{0:P1}, {1:F1} dB, muted={2}, scalar={3:R}, channels={4} [{5}]",
                        level, decibels, mute, level, channelCount, String.Join(", ", channels));
                } finally {
                    Marshal.FinalReleaseComObject(instance);
                }
            } finally {
                Marshal.FinalReleaseComObject(endpoint);
            }
        } finally {
            Marshal.FinalReleaseComObject(endpoints);
        }
    }
}
[ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDeviceTopology {
    void GetConnectorCount(out uint count);
    void GetConnector(uint index, out IDeviceConnector connector);
    void GetSubunitCount(out uint count);
    void GetSubunit(uint index, out IDeviceSubunit unit);
}

[ComImport, Guid("9c2c4058-23f5-41de-877a-df3af236a09e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDeviceConnector {
    void UnusedType();
    void UnusedFlow();
    void UnusedConnectTo();
    void UnusedDisconnect();
    void IsConnected([MarshalAs(UnmanagedType.Bool)] out bool connected);
    void GetConnectedTo(out IDeviceConnector connector);
}

[ComImport, Guid("82149A85-DBA6-4487-86BB-EA8F7FEFCC71"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDeviceSubunit {}

[ComImport, Guid("AE2DE0E4-5BCA-4F2D-AA46-5D13F8FDB3A9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDevicePart {
    void GetName([MarshalAs(UnmanagedType.LPWStr)] out string name);
    void GetLocalId(out uint id);
    void UnusedGlobalId();
    void UnusedPartType();
    void GetSubType(out Guid subtype);
    void GetControlInterfaceCount(out uint count);
    void GetControlInterface(uint index, out IDeviceControl control);
    [PreserveSig] int EnumPartsIncoming(out IDeviceParts parts);
    [PreserveSig] int EnumPartsOutgoing(out IDeviceParts parts);
    void GetTopologyObject(out IDeviceTopology topology);
    void Activate(uint context, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
}

[ComImport, Guid("6DAA848C-5EB0-45CC-AEA5-998A2CDA1FFB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDeviceParts {
    void GetCount(out uint count);
    void GetPart(uint index, out IDevicePart part);
}

[ComImport, Guid("45d37c3f-5140-444a-ae24-400789f3cbf3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDeviceControl {
    void GetName([MarshalAs(UnmanagedType.LPWStr)] out string name);
    void GetIID(out Guid iid);
}

[ComImport, Guid("4F03DC02-5E6E-4653-8F72-A030C123D598"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IInputSelection {
    void GetSelection(out uint selected);
}

[ComImport, Guid("DF45AEEA-B74A-4B6B-AFAD-2366B6AA012E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IHardwareMute {
    void SetMute([MarshalAs(UnmanagedType.Bool)] bool muted, IntPtr eventContext);
    void GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
}

public static class AudioTopology {
    public static void Inspect(string device) {
        var clsid = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        var endpoints = (IAudioEndpoints)Activator.CreateInstance(Type.GetTypeFromCLSID(clsid, true));
        var endpoint = endpoints.GetDevice(device);
        var iid = typeof(IDeviceTopology).GUID;
        object reference;
        endpoint.Activate(ref iid, 23, IntPtr.Zero, out reference);
        var topology = (IDeviceTopology)reference;
        uint count;
        topology.GetConnectorCount(out count);
        for (uint j = 0; j < count; ++j) {
            IDeviceConnector connector, driverConnector;
            topology.GetConnector(j, out connector);
            bool connected;
            connector.IsConnected(out connected);
            if (!connected) continue;
            connector.GetConnectedTo(out driverConnector);
            var part = (IDevicePart)driverConnector;
            IDeviceTopology adapter;
            part.GetTopologyObject(out adapter);
            var visited = new System.Collections.Generic.HashSet<uint>();
            Traverse(part, visited);
            uint units;
            adapter.GetSubunitCount(out units);
            for (uint index = 0; index < units; ++index) {
                IDeviceSubunit unit;
                adapter.GetSubunit(index, out unit);
                Traverse((IDevicePart)unit, visited);
            }
        }
    }

    private static void Traverse(IDevicePart part, System.Collections.Generic.HashSet<uint> visited) {
        uint id;
        part.GetLocalId(out id);
        if (!visited.Add(id)) return;
        string name;
        Guid subtype;
        uint count;
        part.GetName(out name);
        part.GetSubType(out subtype);
        part.GetControlInterfaceCount(out count);
        Console.WriteLine("part={0:X} name={1} subtype={2}", id, name, subtype);
        for (uint index = 0; index < count; ++index) {
            IDeviceControl control;
            part.GetControlInterface(index, out control);
            Guid iid;
            control.GetName(out name);
            control.GetIID(out iid);
            string value = "";
            try {
                object data;
                if (iid == typeof(IInputSelection).GUID) {
                    part.Activate(23, ref iid, out data);
                    uint selected;
                    ((IInputSelection)data).GetSelection(out selected);
                    value = String.Format(" selected={0:X}", selected);
                }
                if (iid == typeof(IHardwareMute).GUID) {
                    part.Activate(23, ref iid, out data);
                    bool muted;
                    ((IHardwareMute)data).GetMute(out muted);
                    value = String.Format(" muted={0}", muted);
                }
            } catch (COMException error) {
                value = String.Format(" HRESULT={0:X}", error.ErrorCode);
            }
            Console.WriteLine("    {0} {1}{2}", name, iid, value);
        }
        IDeviceParts before, after;
        int hasBefore = part.EnumPartsIncoming(out before);
        int hasAfter = part.EnumPartsOutgoing(out after);
        foreach (var set in new[] { hasBefore >= 0 ? before : null, hasAfter >= 0 ? after : null }) {
            if (set == null) continue;
            set.GetCount(out count);
            for (uint index = 0; index < count; ++index) {
                IDevicePart neighbor;
                set.GetPart(index, out neighbor);
                uint neighborId;
                neighbor.GetLocalId(out neighborId);
                Console.WriteLine("    link {0:X} {1:X}", id, neighborId);
                Traverse(neighbor, visited);
            }
        }
    }
}
'@

# The endpoint ids change when the USB plug moves to another port, so look them up by name.
function Find-Headset([int]$Flow) {
    $found = Get-PnpDevice -Class AudioEndpoint -Status OK -ErrorAction SilentlyContinue |
        Where-Object { $_.FriendlyName -like '*USB Audio Device*' -and $_.InstanceId -like "*{0.0.$Flow.*" } |
        Select-Object -First 1
    if ($found) { $found.InstanceId -replace '^SWD\\MMDEVAPI\\', '' }
}
$usbIn = Find-Headset 1
$usbOut = Find-Headset 0
if ($Action -eq 'Topology') {
    foreach ($device in @($usbIn, $usbOut)) {
        $device
        [AudioTopology]::Inspect($device)
    }
    return
}
$update = switch ($Action) {
    'EffectsOff' { 1 }
    'EffectsOn' { 0 }
    default { -1 }
}
if ($Action -eq 'Select') {
    if ($Playback) { [AudioSettings]::SetDefault($Playback, 0) }
    if ($Microphone) { [AudioSettings]::SetDefault($Microphone, 1) }
}
if ($Action -in 'EffectsOff', 'EffectsOn') {
    foreach ($endpoint in @($usbIn, $usbOut)) {
        try {
            "$endpoint effects disabled: " + [AudioSettings]::Effects($endpoint, $update)
        } catch {
            Write-Error $_ -ErrorAction Continue
        }
    }
}
foreach ($flow in 0..1) {
    if ($Action -eq 'Levels') {
        $selectedEndpoint = if ($flow -eq 0) { $Playback } else { $Microphone }
        $requestedLevel = -1
        if ($flow -eq 0 -and $PSBoundParameters.ContainsKey('PlaybackLevel')) { $requestedLevel = $PlaybackLevel }
        if ($flow -eq 1 -and $PSBoundParameters.ContainsKey('MicrophoneLevel')) { $requestedLevel = $MicrophoneLevel }
        "flow=$flow " + [AudioSettings]::ReadLevel($flow, $selectedEndpoint, $requestedLevel)
    }
    foreach ($role in 0..2) {
        "flow=$flow role=$role " + [AudioSettings]::DefaultDevice($flow, $role)
    }
}
