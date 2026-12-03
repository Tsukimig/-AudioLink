using System.Runtime.InteropServices;
using AudioLink.Core;
using NAudio.CoreAudioApi;

namespace AudioLink.Audio;

internal sealed class CalibrationCaptureWorker(double startTime100ns, int durationMs, CancellationToken token)
    : AudioWorker("calibration microphone", token)
{
    public float[] Samples { get; } = new float[checked(durationMs * CalibrationSignal.SampleRate / 1000)];

    protected override void Run()
    {
        using var enumerator = new MMDeviceEnumerator();
        if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia))
            throw new InvalidOperationException("未找到默认麦克风，请在 Windows 声音设置中选择输入设备。");
        using MMDevice device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
        using AudioClient client = device.AudioClient;
        var waveFormat = client.MixFormat;
        NativeFormat format = NativeFormat.From(waveFormat);
        using var signal = new EventWaitHandle(false, EventResetMode.AutoReset);
        client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.EventCallback, 0, 0, waveFormat, Guid.Empty);
        client.SetEventHandle(signal.SafeWaitHandle.DangerousGetHandle());
        AudioCaptureClient capture = client.AudioCaptureClient;
        byte[] bytes = new byte[client.BufferSize * format.BlockAlign];
        float[] decoded = new float[client.BufferSize * format.Channels];
        WaitHandle[] handles = [Token.WaitHandle, signal];
        client.Start();
        SetReady();
        try
        {
            while (!Token.IsCancellationRequested && WaitHandle.WaitAny(handles, 100) != 0)
            {
                while (!Token.IsCancellationRequested && capture.GetNextPacketSize() > 0)
                {
                    IntPtr read = capture.GetBuffer(out int frames, out AudioClientBufferFlags flags, out _, out long timestamp);
                    try
                    {
                        if (frames < 2 || timestamp <= 0 || (flags & (AudioClientBufferFlags.Silent | AudioClientBufferFlags.TimestampError)) != 0) continue;
                        int byteCount = frames * format.BlockAlign;
                        int sampleCount = frames * format.Channels;
                        if (byteCount > bytes.Length) Array.Resize(ref bytes, byteCount);
                        if (sampleCount > decoded.Length) Array.Resize(ref decoded, sampleCount);
                        Marshal.Copy(read, bytes, 0, byteCount);
                        PcmConverter.Decode(bytes.AsSpan(0, byteCount), decoded.AsSpan(0, sampleCount), format.Bits, format.IsFloat);
                        RecordPacket(decoded, frames, format, timestamp);
                    }
                    finally { capture.ReleaseBuffer(frames); }
                }
            }
        }
        finally { StopSafely(client); }
    }

    private void RecordPacket(float[] decoded, int frames, NativeFormat format, long timestamp)
    {
        double origin = (timestamp - startTime100ns) * CalibrationSignal.SampleRate / 10_000_000;
        double outputPerInput = CalibrationSignal.SampleRate / (double)format.SampleRate;
        int from = Math.Max(0, (int)Math.Ceiling(origin));
        int to = Math.Min(Samples.Length, (int)Math.Ceiling(origin + (frames - 1) * outputPerInput));
        for (int index = from; index < to; index++)
        {
            double position = (index - origin) / outputPerInput;
            int frame = (int)position;
            float a = decoded[frame * format.Channels];
            float b = decoded[(frame + 1) * format.Channels];
            Samples[index] = a + (b - a) * (float)(position - frame);
        }
    }
}
