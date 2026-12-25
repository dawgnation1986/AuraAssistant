using System;
using System.IO;
using System.Threading.Tasks;
using AuraAssistant.Core;
using SherpaOnnx;

namespace AuraAssistant.Services;

/// <summary>离线流式中文识别（sherpa-onnx streaming zipformer，中英混说）。</summary>
public sealed class SpeechRecognizerService : IDisposable
{
    private readonly object _gate = new();
    private OnlineRecognizer? _recognizer;
    private string _loadedDir = string.Empty;
    private string _loadError = string.Empty;

    public static readonly string[] RequiredFiles =
    {
        "encoder.int8.onnx", "decoder.onnx", "joiner.int8.onnx", "tokens.txt"
    };

    public string ResolveModelDir(AppConfig cfg) =>
        string.IsNullOrWhiteSpace(cfg.LocalAsr.ModelDir) ? AppPaths.AsrDir : cfg.LocalAsr.ModelDir.Trim();

    public bool IsInstalled(AppConfig cfg)
    {
        var dir = ResolveModelDir(cfg);
        foreach (var f in RequiredFiles)
        {
            var p = Path.Combine(dir, f);
            if (!File.Exists(p) || new FileInfo(p).Length < 10000) return false;
        }
        return true;
    }

    public string ModelDir(AppConfig cfg) => ResolveModelDir(cfg);

    public bool EnsureLoaded(AppConfig cfg, out string? error)
    {
        error = null;
        if (!cfg.LocalAsr.Enabled) { error = "离线识别已关闭"; return false; }
        var dir = ResolveModelDir(cfg);
        lock (_gate)
        {
            if (_recognizer != null && _loadedDir == dir) return true;
            if (!IsInstalled(cfg))
            {
                _loadError = "离线识别模型未安装";
                error = _loadError;
                return false;
            }
            try
            {
                DisposeCore();
                var config = new OnlineRecognizerConfig
                {
                    FeatConfig = new FeatureConfig { SampleRate = 16000, FeatureDim = 80 },
                    ModelConfig = new OnlineModelConfig
                    {
                        Transducer = new OnlineTransducerModelConfig
                        {
                            Encoder = Path.Combine(dir, "encoder.int8.onnx"),
                            Decoder = Path.Combine(dir, "decoder.onnx"),
                            Joiner = Path.Combine(dir, "joiner.int8.onnx")
                        },
                        Tokens = Path.Combine(dir, "tokens.txt"),
                        NumThreads = 2,
                        Provider = "cpu",
                        Debug = 0
                    },
                    DecodingMethod = "greedy_search",
                    MaxActivePaths = 4,
                    EnableEndpoint = 0,
                    Rule1MinTrailingSilence = 2.4f,
                    Rule2MinTrailingSilence = 1.2f,
                    Rule3MinUtteranceLength = 30f
                };
                _recognizer = new OnlineRecognizer(config);
                _loadedDir = dir;
                _loadError = string.Empty;
                AppLog.Info("Offline ASR loaded from " + dir);
                return true;
            }
            catch (Exception ex)
            {
                _loadError = "离线识别模型加载失败：" + ex.Message;
                error = _loadError;
                AppLog.Error("ASR init failed", ex);
                DisposeCore();
                return false;
            }
        }
    }

    public Task WarmupAsync(AppConfig cfg) => Task.Run(() => EnsureLoaded(cfg, out _));

    public RecognizerSession? CreateSession(AppConfig cfg)
    {
        if (!EnsureLoaded(cfg, out _)) return null;
        lock (_gate)
        {
            if (_recognizer == null) return null;
            try { return new RecognizerSession(_recognizer); }
            catch (Exception ex) { AppLog.Error("Create ASR session failed", ex); return null; }
        }
    }

    private void DisposeCore()
    {
        try { _recognizer?.Dispose(); } catch { }
        _recognizer = null;
        _loadedDir = string.Empty;
    }

    public void Dispose()
    {
        lock (_gate) DisposeCore();
    }
}

public sealed class RecognizerSession : IDisposable
{
    private readonly OnlineRecognizer _recognizer;
    private readonly OnlineStream _stream;
    private bool _finished;

    public RecognizerSession(OnlineRecognizer recognizer)
    {
        _recognizer = recognizer;
        _stream = recognizer.CreateStream();
    }

    public void Accept(float[] samples)
    {
        if (_finished) return;
        _stream.AcceptWaveform(16000, samples);
    }

    public void Decode()
    {
        while (_recognizer.IsReady(_stream)) _recognizer.Decode(_stream);
    }

    public string Text
    {
        get
        {
            try { return _recognizer.GetResult(_stream).Text ?? string.Empty; }
            catch { return string.Empty; }
        }
    }

    public string Finish()
    {
        if (!_finished)
        {
            _finished = true;
            try
            {
                _stream.InputFinished();
                while (_recognizer.IsReady(_stream)) _recognizer.Decode(_stream);
            }
            catch (Exception ex) { AppLog.Warn("ASR finish: " + ex.Message); }
        }
        return Text;
    }

    public void Dispose()
    {
        try { _stream.Dispose(); } catch { }
    }
}

public static class WavUtil
{
    public static byte[] ToWav16(float[] samples, int sampleRate = 16000)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        int dataBytes = samples.Length * 2;
        bw.Write(new[] { 'R', 'I', 'F', 'F' });
        bw.Write(36 + dataBytes);
        bw.Write(new[] { 'W', 'A', 'V', 'E' });
        bw.Write(new[] { 'f', 'm', 't', ' ' });
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(new[] { 'd', 'a', 't', 'a' });
        bw.Write(dataBytes);
        foreach (var s in samples)
        {
            short v = (short)Math.Clamp(Math.Round(s * 32767f), -32768, 32767);
            bw.Write(v);
        }
        bw.Flush();
        return ms.ToArray();
    }
}