using System.Diagnostics;

namespace VoiceBridge.Client;

internal sealed partial class AppController
{
    private readonly Mutex micRoutingMutex = new(false, @"Local\VoiceBridge.DefaultCaptureEndpoint");
    private bool micRestorePending;
    private int audioRoutingRevision;

    private bool GlobalMicTakeoverActive => config.GlobalMicTakeover && SystemAudioRouting.IsTakeoverApplied(devices);

    private void ToggleGlobalMicTakeover(bool enabled)
    {
        if (enabled) RunWithMicRoutingLock(EnableGlobalMicTakeover);
        else RestoreDefaultMic();
    }

    private void EnableGlobalMicTakeover()
    {
        RefreshRoutingDevices();
        if (devices.CableOutput is not { } cable || devices.CableInput is null)
        {
            Toast("warn", "请先安装 VB-Cable，并启用 CABLE Input 和 CABLE Output。");
            PublishMicRouting();
            return;
        }
        if (GlobalMicTakeoverActive) return;

        var physical = (micRestorePending ? SystemAudioRouting.PreviousMicrophone(devices, config) : null)
            ?? SystemAudioRouting.SelectPhysicalMicrophone(devices, config)
            ?? throw new InvalidOperationException("没有可用的物理麦克风。请连接并启用麦克风后再接管。");
        var takeover = config with
        {
            GlobalMicTakeover = true, PreviousDefaultMicId = physical.Id,
            MicDeviceId = physical.Id, MicDeviceName = physical.Name
        };
        // Persist the physical endpoint before Windows changes any default.
        store.Save(takeover);
        config = takeover;
        configError = null;
        micRestorePending = true;
        try
        {
            microphone.SetAccepting(false);
            microphone.SetInput(null);
            SystemAudioRouting.SetDefaultCaptureEndpoint(cable.Id, SystemAudioRouting.CaptureRoles);
            RefreshRoutingDevices();
            if (!GlobalMicTakeoverActive)
                throw new InvalidOperationException("Windows 尚未将 CABLE Output 设为所有默认麦克风。");
        }
        catch (Exception error)
        {
            try { RestoreDefaultMicCore(allowFallback: false); }
            catch (Exception restoreError)
            {
                config = config with { GlobalMicTakeover = false };
                throw new InvalidOperationException($"接管麦克风失败，自动恢复也失败。请使用「恢复默认麦克风」。{error.Message} {restoreError.Message}",
                    new AggregateException(error, restoreError));
            }
            throw new InvalidOperationException("接管麦克风失败。 " + error.Message, error);
        }
        finally { PublishMicRouting(); }

        Toast("success", $"Windows 默认麦克风已切换为 {cable.Name}，VoiceBridge 继续采集 {physical.Name}。");
    }

    private void RestoreDefaultMic() => RunWithMicRoutingLock(() =>
    {
        AudioDevice? restored;
        try { restored = RestoreDefaultMicCore(allowFallback: true); }
        finally { PublishMicRouting(); }
        Toast("success", restored is null ? "Windows 默认麦克风已脱离 VB-Cable。"
            : $"Windows 默认麦克风已恢复为 {restored.Name}。");
    });

    private AudioDevice? RestoreDefaultMicCore(bool allowFallback)
    {
        RefreshRoutingDevices();
        var roles = SystemAudioRouting.CableDefaultRoles(devices);
        AudioDevice? restored = null;
        if (roles.Length > 0)
        {
            restored = SystemAudioRouting.PreviousMicrophone(devices, config)
                ?? (allowFallback ? SystemAudioRouting.SelectPhysicalMicrophone(devices, config) : null)
                ?? throw new InvalidOperationException("原物理麦克风当前不可用。请重新连接麦克风后恢复。");
            try { SystemAudioRouting.SetDefaultCaptureEndpoint(restored.Id, roles); }
            finally { RefreshRoutingDevices(); }
            if (SystemAudioRouting.CableDefaultRoles(devices).Length > 0)
                throw new InvalidOperationException("Windows 仍有默认麦克风指向 CABLE Output。请重试恢复。");
        }

        if (allowFallback || config.GlobalMicTakeover || micRestorePending)
        {
            micRestorePending = false;
            config = config with { GlobalMicTakeover = false };
            store.Save(config);
            configError = null;
        }
        return restored;
    }

    private void RefreshRoutingDevices()
    {
        devices = AudioDeviceManager.Enumerate();
        audioRoutingRevision++;
    }

    private void PublishMicRouting()
    {
        RebindAudio();
        Emit("state_patch", new { config = UiConfig(), runtime = Runtime(), devices = devices.ForUi(), vbcable = CableState() });
    }

    private void RestoreMicOnExit()
    {
        if (!micRestorePending) return;
        try { RestoreDefaultMicCore(allowFallback: false); }
        catch (Exception error) { Trace.TraceError("VoiceBridge 默认麦克风恢复失败。 {0}", error); }
        finally
        {
            micRestorePending = false;
            micRoutingMutex.ReleaseMutex();
        }
    }

    private void RunWithMicRoutingLock(Action action)
    {
        if (!micRestorePending && !TryEnterMicRouting())
            throw new InvalidOperationException("另一个 VoiceBridge 窗口正在接管系统麦克风，请在该窗口关闭接管。");
        try
        {
            if (!micRestorePending && store.ReadPreviousDefaultMicId() is { Length: > 0 } previousId)
                config = config with { PreviousDefaultMicId = previousId };
            action();
        }
        finally
        {
            if (!micRestorePending) micRoutingMutex.ReleaseMutex();
        }
    }

    private bool CanRestoreMicRouting()
    {
        if (micRestorePending) return true;
        if (!TryEnterMicRouting()) return false;
        micRoutingMutex.ReleaseMutex();
        return true;
    }

    private bool TryEnterMicRouting()
    {
        try { return micRoutingMutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }
}
