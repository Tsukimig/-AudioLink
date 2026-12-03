using System.Runtime.InteropServices;
using AudioLink.Audio;
using AudioLink.Services;

namespace AudioLink.ViewModels;

public sealed partial class MainViewModel
{
    private CancellationTokenSource? _calibrationStop;
    private OutputDeviceViewModel[]? _calibrationDevices;
    private string _calibrationStatus = "";

    public bool IsCalibrating => _calibrationStop is not null;
    public string CalibrationButtonText => IsCalibrating ? "取消校准" : "初始化同步";
    public string CalibrationStatus { get => _calibrationStatus; private set => Set(ref _calibrationStatus, value); }

    private OutputDeviceViewModel[] ActiveRouteDevices()
    {
        var devices = Outputs.Where(x => x.Selected && x.Available).ToList();
        if (SourceSyncEnabled && CanSynchronizeSource && SourceOutput is { } source) devices.Add(source);
        return devices.ToArray();
    }

    private void CancelCalibration() => _calibrationStop?.Cancel();

    private void RunOrCancelCalibration()
    {
        if (_calibrationStop is not null) CancelCalibration();
        else _ = CalibrateAsync();
    }

    private async Task CalibrateAsync()
    {
        if (_closing) return;
        if (!Running || _applying || _routeDebounce.IsEnabled)
        {
            CalibrationStatus = "请先开始共享，等设备连接后再初始化同步。";
            return;
        }
        var devices = ActiveRouteDevices();
        if (devices.Length < 2)
        {
            CalibrationStatus = "至少需要两个共享输出。校准原音源时请开启音源同步。";
            return;
        }
        if (devices.FirstOrDefault(x => x.Muted || x.Volume < 1 || x.Controls.Gain < 0.01f) is { } quiet)
        {
            CalibrationStatus = $"请先调高「{quiet.Name}」的音量并解除静音。";
            return;
        }

        using var stop = new CancellationTokenSource();
        _calibrationStop = stop;
        _calibrationDevices = devices;
        string? captureId = CaptureDeviceId;
        LatencyProfile profile = Profile;
        int[] previous = devices.Select(x => x.DelayMs).ToArray();
        Raise(nameof(IsCalibrating)); Raise(nameof(CalibrationButtonText));
        ClearHistoryCommand.Notify();
        CalibrationStatus = "正在打开默认麦克风…";
        try
        {
            var targets = devices.Select(x => new CalibrationTarget(x.Id, x.Name, x.Controls)).ToArray();
            var progress = new Progress<string>(value => { if (_calibrationStop == stop && !stop.IsCancellationRequested) CalibrationStatus = value; });
            int[] delays = await _engine.CalibrateAsync(targets, progress, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            if (!_requested || _closing || CaptureDeviceId != captureId || Profile != profile ||
                !ActiveRouteDevices().SequenceEqual(devices) || !devices.Select(x => x.DelayMs).SequenceEqual(previous))
            {
                CalibrationStatus = "设备或同步设置已改变，请重新校准。";
                return;
            }
            for (int i = 0; i < devices.Length; i++) devices[i].DelayMs = delays[i];
            _saveDebounce.Stop();
            if (!Save())
            {
                for (int i = 0; i < devices.Length; i++) devices[i].DelayMs = previous[i];
                _settings.Devices = _known.Values.Select(x => x.ToPreference()).ToList();
                CalibrationStatus = "无法保存校准值，已恢复原设置。";
                return;
            }
            CalibrationStatus = $"已校准 {devices.Length} 个设备 · 补偿 0–{delays.Max()} ms";
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { CalibrationStatus = "已取消 · 原同步设置保留"; }
        catch (Exception ex)
        {
            AppLog.Write("同步校准", ex);
            CalibrationStatus = ex is COMException or UnauthorizedAccessException or TimeoutException
                ? "无法读取默认麦克风。请检查 Windows 输入设备和麦克风权限。" : ex.Message;
        }
        finally
        {
            _calibrationDevices = null;
            _calibrationStop = null;
            Raise(nameof(IsCalibrating)); Raise(nameof(CalibrationButtonText));
            ClearHistoryCommand.Notify();
            if (_requested && !_closing) ScheduleRoutes();
        }
    }
}
