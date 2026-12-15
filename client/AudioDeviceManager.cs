using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using NAudio.CoreAudioApi;

namespace VoiceBridge.Client;

internal sealed record AudioDevice(string Id, string Name, bool IsDefault, bool IsVbcable,
    bool Active = true, bool IsCommunicationsDefault = false, bool IsConsoleDefault = false)
{
    public object ForUi() => new { id = Id, name = Name, is_default = IsDefault, is_vbcable = IsVbcable };
}

internal sealed record AudioDevices(AudioDevice[] Inputs, AudioDevice[] Outputs)
{
    public static AudioDevices Empty { get; } = new(Array.Empty<AudioDevice>(), Array.Empty<AudioDevice>());
    public AudioDevice? CableInput => Outputs.FirstOrDefault(x => x.Active && x.IsVbcable
        && x.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase));
    public AudioDevice? CableOutput => Inputs.FirstOrDefault(x => x.Active && x.IsVbcable
        && x.Name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase));
    public object ForUi() => new
    {
        inputs = Inputs.Where(x => x.Active).Select(x => x.ForUi()).ToArray(),
        outputs = Outputs.Where(x => x.Active).Select(x => x.ForUi()).ToArray()
    };
}

internal static class AudioDeviceManager
{
    public static AudioDevices Enumerate()
    {
        using var enumerator = new MMDeviceEnumerator();
        return new(Enumerate(enumerator, DataFlow.Capture), Enumerate(enumerator, DataFlow.Render));
    }

    private static AudioDevice[] Enumerate(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        var defaultId = DefaultId(enumerator, flow, Role.Multimedia);
        var consoleId = DefaultId(enumerator, flow, Role.Console);
        var communicationsId = DefaultId(enumerator, flow, Role.Communications);
        var result = new List<AudioDevice>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.All))
        {
            using (device)
            {
                try
                {
                    var id = device.ID;
                    var name = device.FriendlyName;
                    result.Add(new AudioDevice(id, name, id == defaultId, IsCable(name) || IsCable(device.DeviceFriendlyName),
                        device.State == DeviceState.Active, id == communicationsId, id == consoleId));
                }
                catch (COMException) { }
            }
        }
        return result.OrderByDescending(x => x.IsDefault).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(x => x.Id, StringComparer.Ordinal).ToArray();
    }

    private static string? DefaultId(MMDeviceEnumerator enumerator, DataFlow flow, Role role)
    {
        try
        {
            using var device = enumerator.GetDefaultAudioEndpoint(flow, role);
            return device.ID;
        }
        catch (COMException) { return null; }
    }

    internal static bool IsCable(string name) =>
        name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)
        || name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase)
        || name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);

    public static AudioDevice? Resolve(AudioDevice[] devices, string id, string name)
    {
        if (id.Length != 0)
        {
            var exactId = devices.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            // Windows still knows this endpoint. Wait for it instead of switching to another endpoint.
            if (exactId is not null) return exactId.Active ? exactId : null;
        }
        if (name.Length == 0) return null;
        var sameName = devices.Where(x => x.Active && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (sameName.Length > 0) return sameName.Length == 1 ? sameName[0] : null;
        var normalizedName = NormalizeName(name);
        if (normalizedName.Length == 0) return null;
        var sameModel = devices.Where(x => x.Active && NormalizeName(x.Name) == normalizedName).ToArray();
        return sameModel.Length == 1 ? sameModel[0] : null;
    }

    private static string NormalizeName(string name)
    {
        var normalized = Regex.Replace(name.Normalize(NormalizationForm.FormKC), @"\(\s*\d+\s*-\s*", "(");
        normalized = Regex.Replace(normalized, @"[^\p{L}\p{N}]+", " ").Trim();
        return normalized.ToLowerInvariant();
    }

    public static AudioDevice? DefaultPhysical(AudioDevice[] devices) =>
        devices.FirstOrDefault(x => x.Active && !x.IsVbcable && x.IsDefault)
        ?? devices.FirstOrDefault(x => x.Active && !x.IsVbcable && x.IsCommunicationsDefault)
        ?? devices.FirstOrDefault(x => x.Active && !x.IsVbcable);

}
