using AudioLink.Core;

namespace AudioLink.Audio;

internal sealed record CalibrationTarget(string Id, string Name, RouteControls Controls);

public sealed partial class RoutingEngine
{
    private const int FirstProbeMs = 1400;
    private const int DeviceSlotMs = 3250;
    private const int MaxTargets = 16;

    internal async Task<int[]> CalibrateAsync(IReadOnlyList<CalibrationTarget> targets, IProgress<string> progress, CancellationToken token)
    {
        if (targets.Count is < 2 or > MaxTargets)
            throw new InvalidOperationException($"请选择 2–{MaxTargets} 个发声设备。");
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            AudioWorker[] workers;
            lock (_outputsGate)
            {
                if (!SourceHealthy || targets.Count != _outputs.Count || targets.Any(x => !_outputs.ContainsKey(x.Id)))
                    throw new InvalidOperationException("共享设备仍在连接，请稍后重试。");
                workers = targets.Select(x => _outputs[x.Id].Worker).ToArray();
            }
            using var micStop = CancellationTokenSource.CreateLinkedTokenSource(token);
            double clockStart = AudioClock.Now100ns;
            double commonLatencyMs = Volatile.Read(ref _commonLatencyMs);
            int lastProbeMs = FirstProbeMs + (targets.Count - 1) * DeviceSlotMs + (CalibrationSignal.Repetitions - 1) * CalibrationSignal.SpacingMs;
            int totalMs = lastProbeMs + (int)Math.Ceiling(commonLatencyMs) + 820;
            var microphone = new CalibrationCaptureWorker(clockStart, totalMs, micStop.Token);
            microphone.Start();
            try
            {
                await microphone.Ready.WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
                if (AudioClock.Now100ns > clockStart + (FirstProbeMs - 550) * 10_000d)
                    throw new InvalidOperationException("麦克风启动较慢，请重试。");

                int rate = _capture!.Format.SampleRate;
                for (int i = 0; i < targets.Count; i++)
                {
                    double firstTime = clockStart + (FirstProbeMs + i * DeviceSlotMs) * 10_000d;
                    targets[i].Controls.Calibration = new(firstTime, rate);
                }
                for (int i = 0; i < targets.Count; i++)
                {
                    CheckDevices(workers, microphone);
                    progress.Report($"正在测量 {i + 1}/{targets.Count} · {targets[i].Name}");
                    double endMs = i == targets.Count - 1 ? totalMs : FirstProbeMs + (i + 1) * DeviceSlotMs - 500;
                    double waitMs = (clockStart - AudioClock.Now100ns) / 10_000 + endMs;
                    if (waitMs > 0) await Task.Delay(TimeSpan.FromMilliseconds(waitMs), token).ConfigureAwait(false);
                }
                CheckDevices(workers, microphone);
                micStop.Cancel();
                await microphone.Completion.ConfigureAwait(false);
            }
            finally
            {
                foreach (CalibrationTarget target in targets) target.Controls.Calibration = null;
                micStop.Cancel();
                await microphone.Completion.ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            var arrivals = new double[targets.Count];
            for (int i = 0; i < targets.Count; i++)
            {
                double[] readings = new double[CalibrationSignal.Repetitions];
                for (int pulse = 0; pulse < readings.Length; pulse++)
                {
                    double expectedMs = FirstProbeMs + i * DeviceSlotMs + pulse * CalibrationSignal.SpacingMs + commonLatencyMs;
                    int first = (int)((expectedMs - 150) * CalibrationSignal.SampleRate / 1000);
                    int last = (int)((expectedMs + 650) * CalibrationSignal.SampleRate / 1000);
                    double? measured = CalibrationSignal.FindArrival(microphone.Samples, first, last, token);
                    if (measured is null)
                        throw new InvalidOperationException($"没有清晰听到「{targets[i].Name}」。请检查音量、麦克风位置和环境噪声。");
                    readings[pulse] = measured.Value - expectedMs;
                }
                Array.Sort(readings);
                if (readings[^1] - readings[0] > 12)
                    throw new InvalidOperationException($"「{targets[i].Name}」延迟波动较大，请重新校准。");
                arrivals[i] = readings[readings.Length / 2];
            }
            if (!SourceHealthy || workers.Any(x => !x.IsAlive))
                throw new InvalidOperationException("音频设备已断开，请重新连接后重试。");
            return CalibrationSignal.Compensation(arrivals, RouteControls.MaximumDelayMilliseconds);
        }
        finally { _gate.Release(); }
    }

    private void CheckDevices(AudioWorker[] workers, CalibrationCaptureWorker microphone)
    {
        if (!microphone.IsAlive) throw new InvalidOperationException("麦克风已断开，请检查 Windows 输入设备。", microphone.Error);
        if (!SourceHealthy || workers.Any(x => !x.IsAlive))
            throw new InvalidOperationException("音频设备已断开，请重新连接后重试。");
    }
}
