using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace VoiceBridge.Client;

internal static class SystemAudioRouting
{
    internal static IReadOnlyList<Role> CaptureRoles { get; } =
        Array.AsReadOnly(new[] { Role.Console, Role.Multimedia, Role.Communications });

    public static AudioDevice? SelectPhysicalMicrophone(AudioDevices devices, ClientConfig config)
    {
        var current = devices.Inputs.FirstOrDefault(x => x.Active && x.IsDefault)
            ?? devices.Inputs.FirstOrDefault(x => x.Active && x.IsConsoleDefault)
            ?? devices.Inputs.FirstOrDefault(x => x.Active && x.IsCommunicationsDefault);
        if (IsPhysical(current)) return current;
        return ResolvePhysicalMicrophone(devices, config.MicDeviceId, config.MicDeviceName)
            ?? PreviousMicrophone(devices, config)
            ?? AudioDeviceManager.DefaultPhysical(devices.Inputs);
    }

    public static AudioDevice? ResolveCaptureMicrophone(AudioDevices devices, ClientConfig config) =>
        config.GlobalMicTakeover ? PreviousMicrophone(devices, config)
        : ResolvePhysicalMicrophone(devices, config.MicDeviceId, config.MicDeviceName);

    public static AudioDevice? PreviousMicrophone(AudioDevices devices, ClientConfig config, bool requireActive = true) =>
        devices.Inputs.FirstOrDefault(x => !x.IsVbcable && (x.Active || !requireActive)
            && x.Id.Equals(config.PreviousDefaultMicId, StringComparison.OrdinalIgnoreCase));

    private static AudioDevice? ResolvePhysicalMicrophone(AudioDevices devices, string id, string name)
    {
        var microphone = AudioDeviceManager.Resolve(devices.Inputs, id, name);
        return IsPhysical(microphone) ? microphone : null;
    }

    private static bool IsPhysical(AudioDevice? device) => device is { Active: true, IsVbcable: false };

    public static bool IsTakeoverApplied(AudioDevices devices) =>
        devices.CableOutput is { IsConsoleDefault: true, IsDefault: true, IsCommunicationsDefault: true };

    public static Role[] CableDefaultRoles(AudioDevices devices)
    {
        var cable = devices.CableOutput;
        if (cable is null) return Array.Empty<Role>();
        var roles = new List<Role>(CaptureRoles.Count);
        if (cable.IsConsoleDefault) roles.Add(Role.Console);
        if (cable.IsDefault) roles.Add(Role.Multimedia);
        if (cable.IsCommunicationsDefault) roles.Add(Role.Communications);
        return roles.ToArray();
    }

    public static void SetDefaultCaptureEndpoint(string deviceId, IReadOnlyList<Role> roles)
    {
        var instance = new PolicyConfigClient();
        try
        {
            var policy = (IPolicyConfig)instance;
            var failures = new List<Exception>();
            foreach (var role in roles)
            {
                var result = policy.SetDefaultEndpoint(deviceId, role);
                if (result < 0) failures.Add(new COMException($"{role}: HRESULT 0x{result:X8}", result));
            }
            if (failures.Count > 0) throw new AggregateException("Windows 默认麦克风切换失败。", failures);
        }
        finally { Marshal.ReleaseComObject(instance); }
    }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class PolicyConfigClient { }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        // These unused methods reserve the preceding slots of the native IUnknown vtable.
        [PreserveSig] int GetMixFormat();
        [PreserveSig] int GetDeviceFormat();
        [PreserveSig] int ResetDeviceFormat();
        [PreserveSig] int SetDeviceFormat();
        [PreserveSig] int GetProcessingPeriod();
        [PreserveSig] int SetProcessingPeriod();
        [PreserveSig] int GetShareMode();
        [PreserveSig] int SetShareMode();
        [PreserveSig] int GetPropertyValue();
        [PreserveSig] int SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, Role role);
    }
}
