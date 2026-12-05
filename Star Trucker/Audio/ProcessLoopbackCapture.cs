using System.Runtime.InteropServices;

namespace SpotifyRadio.Audio;

/// <summary>
/// Captures the audio rendered by one process (and its child processes) using the
/// Windows 10 2004+/Windows 11 per-process loopback API (VAD\Process_Loopback).
/// Output is always interleaved 32-bit float at the requested sample rate / channel count
/// (the Windows audio engine converts for us via AUTOCONVERTPCM).
/// </summary>
public sealed class ProcessLoopbackCapture : IDisposable
{
    public delegate void DataHandler(ReadOnlySpan<float> interleaved);

    private readonly int _pid;
    private readonly bool _includeTree;
    private Thread? _thread;
    private volatile bool _stop;
    private long _framesCaptured;

    public int ProcessId => _pid;
    public int SampleRate { get; }
    public int Channels { get; }
    public string? NegotiatedFormat { get; private set; }
    public Exception? Error { get; private set; }
    public long FramesCaptured => Interlocked.Read(ref _framesCaptured);
    public bool IsRunning => _thread is { IsAlive: true };
    public ManualResetEventSlim Started { get; } = new(false);

    /// <summary>Invoked on the capture thread. Do not block.</summary>
    public event DataHandler? DataAvailable;

    public ProcessLoopbackCapture(int processId, bool includeProcessTree, int sampleRate, int channels = 2)
    {
        _pid = processId;
        _includeTree = includeProcessTree;
        SampleRate = sampleRate;
        Channels = channels;
    }

    public void Start()
    {
        if (IsRunning) return;
        _stop = false;
        Error = null;
        Started.Reset();
        _thread = new Thread(Run) { IsBackground = true, Name = "SpotifyRadio.ProcessLoopback" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Stop()
    {
        _stop = true;
        _thread?.Join(2000);
        _thread = null;
    }

    public void Dispose() => Stop();

    private void Run()
    {
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        IntPtr evt = IntPtr.Zero;
        try
        {
            const uint flags = Wasapi.AUDCLNT_STREAMFLAGS_LOOPBACK | Wasapi.AUDCLNT_STREAMFLAGS_EVENTCALLBACK |
                               Wasapi.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | Wasapi.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            const long bufferDuration = 20 * 10_000; // 20 ms in 100ns units

            // Prefer float; fall back to 16-bit PCM if the engine refuses.
            bool isFloat = true;
            client = Activate(_pid, _includeTree);
            var fmt = WaveFormatEx.Create(Wasapi.WAVE_FORMAT_IEEE_FLOAT, SampleRate, Channels, 32);
            int hr = client.Initialize(0, flags, bufferDuration, 0, ref fmt, IntPtr.Zero);
            if (hr < 0)
            {
                Wasapi.Release(client);
                client = Activate(_pid, _includeTree);
                fmt = WaveFormatEx.Create(Wasapi.WAVE_FORMAT_PCM, SampleRate, Channels, 16);
                hr = client.Initialize(0, flags, bufferDuration, 0, ref fmt, IntPtr.Zero);
                isFloat = false;
            }
            Wasapi.Check(hr, "IAudioClient.Initialize");
            NegotiatedFormat = $"{SampleRate} Hz, {Channels} ch, {(isFloat ? "float32" : "pcm16")}";

            evt = Wasapi.CreateEventW(IntPtr.Zero, false, false, null);
            Wasapi.Check(client.SetEventHandle(evt), "IAudioClient.SetEventHandle");

            var iid = Wasapi.IID_IAudioCaptureClient;
            Wasapi.Check(client.GetService(ref iid, out object svc), "IAudioClient.GetService");
            capture = (IAudioCaptureClient)svc;

            Wasapi.Check(client.Start(), "IAudioClient.Start");
            Started.Set();

            float[] scratch = new float[SampleRate * Channels];
            while (!_stop)
            {
                Wasapi.WaitForSingleObject(evt, 50);
                while (!_stop)
                {
                    Wasapi.Check(capture.GetNextPacketSize(out uint packet), "GetNextPacketSize");
                    if (packet == 0) break;

                    Wasapi.Check(capture.GetBuffer(out IntPtr data, out uint frames, out uint bufFlags, out _, out _), "GetBuffer");
                    int n = (int)frames * Channels;
                    if (scratch.Length < n) scratch = new float[n];

                    if ((bufFlags & Wasapi.AUDCLNT_BUFFERFLAGS_SILENT) != 0 || data == IntPtr.Zero)
                        Array.Clear(scratch, 0, n);
                    else if (isFloat)
                        Marshal.Copy(data, scratch, 0, n);
                    else
                        ConvertPcm16(data, scratch, n);

                    capture.ReleaseBuffer(frames);
                    Interlocked.Add(ref _framesCaptured, frames);
                    DataAvailable?.Invoke(new ReadOnlySpan<float>(scratch, 0, n));
                }
            }
            client.Stop();
        }
        catch (Exception e)
        {
            Error = e;
        }
        finally
        {
            Started.Set();
            Wasapi.Release(capture);
            Wasapi.Release(client);
            if (evt != IntPtr.Zero) Wasapi.CloseHandle(evt);
        }
    }

    private static unsafe void ConvertPcm16(IntPtr src, float[] dst, int count)
    {
        short* s = (short*)src;
        for (int i = 0; i < count; i++) dst[i] = s[i] / 32768f;
    }

    private static IAudioClient Activate(int pid, bool includeTree)
    {
        // AUDIOCLIENT_ACTIVATION_PARAMS { ActivationType; { TargetProcessId; ProcessLoopbackMode; } }
        IntPtr prms = Marshal.AllocHGlobal(12);
        // PROPVARIANT (VT_BLOB) pointing at the params. x64 layout: vt@0, BLOB.cbSize@8, BLOB.pBlobData@16
        IntPtr pv = Marshal.AllocHGlobal(24);
        try
        {
            Marshal.WriteInt32(prms, 0, Wasapi.AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK);
            Marshal.WriteInt32(prms, 4, pid);
            Marshal.WriteInt32(prms, 8, includeTree
                ? Wasapi.PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
                : Wasapi.PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE);

            for (int i = 0; i < 24; i += 4) Marshal.WriteInt32(pv, i, 0);
            Marshal.WriteInt16(pv, 0, 65); // VT_BLOB
            Marshal.WriteInt32(pv, 8, 12);
            Marshal.WriteIntPtr(pv, 16, prms);

            var handler = new ActivationHandler();
            var iid = Wasapi.IID_IAudioClient;
            Wasapi.Check(Wasapi.ActivateAudioInterfaceAsync(Wasapi.VirtualAudioDeviceProcessLoopback, ref iid, pv, handler, out var op),
                "ActivateAudioInterfaceAsync");
            if (!handler.Done.Wait(5000)) throw new TimeoutException("Process loopback activation timed out");

            Wasapi.Check(op.GetActivateResult(out int activateHr, out object unk), "GetActivateResult");
            Wasapi.Check(activateHr, "Process loopback activation");
            Wasapi.Release(op);
            return (IAudioClient)unk;
        }
        finally
        {
            Marshal.FreeHGlobal(pv);
            Marshal.FreeHGlobal(prms);
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEventSlim Done = new(false);

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            Done.Set();
            return 0;
        }
    }
}
