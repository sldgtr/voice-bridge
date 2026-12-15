using System.Runtime.InteropServices;
using NAudio.Wave;

namespace VoiceBridge.Client;

internal sealed class ProcessLoopbackCapture : IDisposable
{
    internal const string Device = "VAD\\Process_Loopback";
    internal static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);
    private static readonly Guid AudioClientId = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid CaptureClientId = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    private static readonly WaveFormat Format = new(44100, 16, 2);
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private volatile bool running;

    public bool Running => running;
    public bool Completed => worker.IsCompleted;

    public ProcessLoopbackCapture(int pid, SamplesAvailable output, Action<Exception> onError)
    {
        var token = stop.Token;
        worker = Task.Factory.StartNew(() =>
        {
            try { Run(pid, output, token); }
            catch (Exception error) when (!token.IsCancellationRequested) { onError(error); }
            catch (Exception) when (token.IsCancellationRequested) { }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void Run(int pid, SamplesAvailable output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var ready = new EventWaitHandle(false, EventResetMode.AutoReset);
        var client = ActivateAsync(pid, token).GetAwaiter().GetResult();
        IAudioCaptureClient? capture = null;
        var started = false;
        try
        {
            token.ThrowIfCancellationRequested();
            var formatPointer = WaveFormat.MarshalToPtr(Format);
            try
            {
                const uint flags = 0x00020000 | 0x00040000 | 0x80000000 | 0x08000000;
                Check(client.Initialize(0, flags, 0, 0, formatPointer, IntPtr.Zero));
            }
            finally { Marshal.FreeHGlobal(formatPointer); }

            var captureId = CaptureClientId;
            Check(client.GetService(ref captureId, out var capturePointer));
            try { capture = (IAudioCaptureClient)Marshal.GetObjectForIUnknown(capturePointer); }
            finally { Marshal.Release(capturePointer); }
            Check(client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle()));
            Check(client.Start());
            started = true;
            running = true;
            var converter = new CaptureAudio(Format, output);
            ReadPackets(capture, converter, ready, token);
        }
        finally
        {
            running = false;
            if (started) client.Stop();
            if (capture is not null) Marshal.ReleaseComObject(capture);
            Marshal.ReleaseComObject(client);
        }
    }

    private static unsafe void ReadPackets(IAudioCaptureClient capture, CaptureAudio converter,
        EventWaitHandle ready, CancellationToken token)
    {
        var signals = new WaitHandle[] { token.WaitHandle, ready };
        var silence = new byte[Format.AverageBytesPerSecond];
        while (!token.IsCancellationRequested)
        {
            if (WaitHandle.WaitAny(signals, 100) == 0) break;
            while (!token.IsCancellationRequested)
            {
                Check(capture.GetNextPacketSize(out var next));
                if (next == 0) break;
                Check(capture.GetBuffer(out var data, out var frames, out var flags, out _, out _));
                try
                {
                    var bytes = checked((int)frames * Format.BlockAlign);
                    if ((flags & 2) != 0 || data == IntPtr.Zero)
                    {
                        if (silence.Length < bytes) silence = new byte[bytes];
                        converter.Push(silence.AsSpan(0, bytes));
                    }
                    else
                    {
                        converter.Push(new ReadOnlySpan<byte>(data.ToPointer(), bytes));
                    }
                }
                finally { Check(capture.ReleaseBuffer(frames)); }
            }
        }
    }

    private static async Task<IAudioClient> ActivateAsync(int pid, CancellationToken token)
    {
        var state = new ActivationCompleted();
        var parameters = ActivationParameters.ForProcess(pid);
        var parametersPtr = Marshal.AllocHGlobal(Marshal.SizeOf<ActivationParameters>());
        IntPtr operation = IntPtr.Zero;
        try
        {
            Marshal.StructureToPtr(parameters, parametersPtr, false);
            var variant = new BlobVariant(parametersPtr);
            var iid = AudioClientId;
            Check(ActivateAudioInterfaceAsync(Device, ref iid, ref variant, state, out operation));
            // The completion handler owns the interface until the awaiting capture claims it.
            IntPtr pointer;
            try { pointer = await state.Result.Task.WaitAsync(TimeSpan.FromSeconds(8), token); }
            catch
            {
                _ = state.Result.Task.ContinueWith(completed =>
                {
                    if (completed.Status == TaskStatus.RanToCompletion) Marshal.Release(completed.Result);
                    else _ = completed.Exception;
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
            try { return (IAudioClient)Marshal.GetObjectForIUnknown(pointer); }
            finally { Marshal.Release(pointer); }
        }
        finally
        {
            if (operation != IntPtr.Zero) Marshal.Release(operation);
            Marshal.FreeHGlobal(parametersPtr);
            GC.KeepAlive(state);
        }
    }

    private static void Check(int result) => Marshal.ThrowExceptionForHR(result);

    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel();
        _ = worker.ContinueWith(_ => stop.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct ActivationParameters
    {
        public readonly uint ActivationType, TargetProcessId, LoopbackMode;
        private ActivationParameters(uint processId) => (ActivationType, TargetProcessId, LoopbackMode) = (1, processId, 0);
        public static ActivationParameters ForProcess(int processId) =>
            processId > 0 ? new ActivationParameters((uint)processId) : throw new ArgumentOutOfRangeException(nameof(processId));
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct BlobVariant
    {
        public readonly ushort VarType, Reserved1, Reserved2, Reserved3;
        public readonly int Size;
        public readonly IntPtr Data;
        public BlobVariant(IntPtr data) => (VarType, Reserved1, Reserved2, Reserved3, Size, Data)
            = (65, 0, 0, 0, Marshal.SizeOf<ActivationParameters>(), data);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class ActivationCompleted : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly TaskCompletionSource<IntPtr> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try
            {
                Check(operation.GetActivateResult(out var hr, out var pointer));
                Check(hr);
                if (pointer == IntPtr.Zero) throw new InvalidOperationException("系统未返回音频捕获接口。");
                if (!Result.TrySetResult(pointer)) Marshal.Release(pointer);
            }
            catch (Exception error) { Result.TrySetException(error); }
            return 0;
        }
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int result, out IntPtr activatedInterface);
    }

    [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAgileObject { }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int mode, uint flags, long duration, long periodicity, IntPtr format, IntPtr session);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int mode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, out IntPtr service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong timestamp);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ActivateAudioInterfaceAsync(string device, ref Guid iid, ref BlobVariant activationParameters,
        IActivateAudioInterfaceCompletionHandler completion, out IntPtr operation);
}
