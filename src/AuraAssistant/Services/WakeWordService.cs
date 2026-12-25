using System;
using System.Collections.Generic;
using System.IO;
using AuraAssistant.Core;
using SherpaOnnx;

namespace AuraAssistant.Services;

/// <summary>离线唤醒词检测（sherpa-onnx KWS，拼音声韵母模型，约 5MB）。</summary>
public sealed class WakeWordService : IDisposable
{
    private readonly object _gate = new();
    private KeywordSpotter? _spotter;
    private OnlineStream? _stream;

    public bool IsReady { get; private set; }
    public string LoadError { get; private set; } = string.Empty;
    public string ModelDir { get; private set; } = AppPaths.KwsDir;
    /// <summary>实际使用的关键词文件（由 WakeKeywordBuilder 根据主唤醒词 + 自定义唤醒词自动生成）。</summary>
    public string KeywordsFile { get; private set; } = AppPaths.GeneratedKeywordsFile;

    public bool FilesExist(string dir) =>
        File.Exists(Path.Combine(dir, "encoder.int8.onnx")) &&
        File.Exists(Path.Combine(dir, "decoder.int8.onnx")) &&
        File.Exists(Path.Combine(dir, "joiner.int8.onnx")) &&
        File.Exists(Path.Combine(dir, "tokens.txt"));

    /// <summary>根据配置生成 data/keywords.txt（主唤醒词 + 自定义唤醒词 + 可选内置词）。</summary>
    public static bool WriteKeywordsFile(AppConfig cfg, out List<string> written, out List<string> skipped, out string error)
    {
        error = string.Empty;
        var content = WakeKeywordBuilder.BuildFileContents(cfg, out written, out skipped);
        if (written.Count == 0)
        {
            error = "没有可用的唤醒词：" + string.Join("；", skipped);
            return false;
        }
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            var tmp = AppPaths.GeneratedKeywordsFile + ".tmp";
            File.WriteAllText(tmp, content, new System.Text.UTF8Encoding(false));
            File.Move(tmp, AppPaths.GeneratedKeywordsFile, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = "写入唤醒词文件失败：" + ex.Message;
            return false;
        }
    }

    public bool Initialize(AppConfig cfg)
    {
        lock (_gate)
        {
            DisposeCore();
            LoadError = string.Empty;
            ModelDir = AppPaths.KwsDir;
            KeywordsFile = AppPaths.GeneratedKeywordsFile;
            if (!FilesExist(ModelDir))
            {
                LoadError = "缺少唤醒模型文件：" + ModelDir;
                AppLog.Warn(LoadError);
                return false;
            }
            if (!File.Exists(KeywordsFile))
            {
                LoadError = "缺少唤醒词文件：" + KeywordsFile + "（请检查主唤醒词或自定义唤醒词是否为中文）";
                AppLog.Warn(LoadError);
                return false;
            }
            try
            {
                var config = new KeywordSpotterConfig
                {
                    FeatConfig = new FeatureConfig { SampleRate = 16000, FeatureDim = 80 },
                    ModelConfig = new OnlineModelConfig
                    {
                        Transducer = new OnlineTransducerModelConfig
                        {
                            Encoder = Path.Combine(ModelDir, "encoder.int8.onnx"),
                            Decoder = Path.Combine(ModelDir, "decoder.int8.onnx"),
                            Joiner = Path.Combine(ModelDir, "joiner.int8.onnx")
                        },
                        Tokens = Path.Combine(ModelDir, "tokens.txt"),
                        NumThreads = 1,
                        Provider = "cpu",
                        Debug = 0
                    },
                    MaxActivePaths = 4,
                    NumTrailingBlanks = 1,
                    KeywordsScore = cfg.Wake.Score,
                    KeywordsThreshold = cfg.Wake.Threshold,
                    KeywordsFile = this.KeywordsFile
                };
                _spotter = new KeywordSpotter(config);
                _stream = _spotter.CreateStream();
                IsReady = true;
                AppLog.Info($"Wake word engine ready (threshold={cfg.Wake.Threshold:0.00}, score={cfg.Wake.Score:0.0})");
                return true;
            }
            catch (Exception ex)
            {
                LoadError = "唤醒引擎初始化失败：" + ex.Message;
                AppLog.Error("Wake word init failed", ex);
                DisposeCore();
                return false;
            }
        }
    }

    /// <summary>输入一帧 16k 单声道音频；命中唤醒词时返回唤醒词文本。</summary>
    public string? Feed(float[] samples)
    {
        lock (_gate)
        {
            if (!IsReady || _spotter == null || _stream == null) return null;
            try
            {
                _stream.AcceptWaveform(16000, samples);
                while (_spotter.IsReady(_stream))
                {
                    _spotter.Decode(_stream);
                    var result = _spotter.GetResult(_stream);
                    if (!string.IsNullOrEmpty(result.Keyword))
                    {
                        var hit = result.Keyword;
                        _spotter.Reset(_stream);
                        return hit;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("Wake word feed failed", ex);
                IsReady = false;
            }
            return null;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            try
            {
                if (_spotter != null && _stream != null && IsReady) _spotter.Reset(_stream);
            }
            catch (Exception ex) { AppLog.Warn("Wake reset: " + ex.Message); }
        }
    }

    private void DisposeCore()
    {
        IsReady = false;
        try { _stream?.Dispose(); } catch { }
        try { _spotter?.Dispose(); } catch { }
        _stream = null;
        _spotter = null;
    }

    public void Dispose()
    {
        lock (_gate) DisposeCore();
    }
}