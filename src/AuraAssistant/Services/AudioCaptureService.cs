using System;
using NAudio.Wave;

namespace AuraAssistant.Services;

/// <summary>16k 单声道麦克风采集，输出归一化 float 采样和 RMS 能量。</summary>
public sealed class AudioCaptureService : IDisposable
{
    public const int SampleRate = 16000;

    private WaveInEvent? _waveIn;
    private volatile bool _stopping;

    public event Action<float[], float>? SamplesAvailable;
    public event Action<string>? Failed;

    public bool IsRunning { get; private set; }

    public bool Start(out string? error)
    {
        error = null;
        if (IsRunning) return true;
        try
        {
            _stopping = false;
            _waveIn = new WaveInEvent
            {
                DeviceNumber = -1,
                WaveFormat = new WaveFormat(SampleRate, 16, 1),
                BufferMilliseconds = 50,
                NumberOfBuffers = 6
            };
            _waveIn.DataAvailable += OnDataAvailable;
            _waveIn.RecordingStopped += OnRecordingStopped;
            _waveIn.StartRecording();
            IsRunning = true;
            AppLog.Info("Microphone capture started");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            AppLog.Error("Microphone start failed", ex);
            Cleanup();
            return false;
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        int samples = e.BytesRecorded / 2;
        if (samples <= 0) return;
        var buffer = new float[samples];
        double sumSq = 0;
        // 温和输入增益（1.5x + 软限幅）：小声说话时给 VAD 与离线 ASR 更清晰的信号
        const float gain = 1.5f;
        for (int i = 0; i < samples; i++)
        {
            short v = (short)(e.Buffer[i * 2] | (e.Buffer[i * 2 + 1] << 8));
            float f = (v / 32768f) * gain;
            if (f > 0.98f) f = 0.98f; else if (f < -0.98f) f = -0.98f;
            buffer[i] = f;
            sumSq += (double)f * f;
        }
        float rms = (float)Math.Sqrt(sumSq / samples);
        try { SamplesAvailable?.Invoke(buffer, rms); }
        catch (Exception ex) { AppLog.Error("Audio samples handler failed", ex); }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        IsRunning = false;
        if (!_stopping)
        {
            AppLog.Warn("Microphone recording stopped unexpectedly: " + (e.Exception?.Message ?? "unknown"));
            if (e.Exception != null) Failed?.Invoke("麦克风中断：" + e.Exception.Message);
        }
    }

    public void Stop()
    {
        _stopping = true;
        try { _waveIn?.StopRecording(); } catch { }
        Cleanup();
        IsRunning = false;
    }

    private void Cleanup()
    {
        var w = _waveIn;
        _waveIn = null;
        if (w == null) return;
        try
        {
            w.DataAvailable -= OnDataAvailable;
            w.RecordingStopped -= OnRecordingStopped;
            w.Dispose();
        }
        catch { }
    }

    public void Dispose() => Stop();
}