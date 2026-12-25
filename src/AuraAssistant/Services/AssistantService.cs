using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AuraAssistant.Core;

namespace AuraAssistant.Services;

/// <summary>
/// 语音助手主状态机：持续采集麦克风 → KWS 唤醒 → VAD 断句 + 流式离线识别（或云端识别）
/// → 本地多意图路由优先，未命中交给大模型 function calling → 播报 → 按模式决定是否继续聆听。
/// 三种模式：normal 普通一问一答；scenario 情景对话（自动追问）；game 游戏模式（不唤醒、持续待命）。
/// </summary>
public sealed class AssistantService : IDisposable
{
    private sealed class ListenContext
    {
        public ListenContext(int id, CancellationTokenSource cts, bool ambient, string trigger, bool showHud)
        {
            Id = id; Cts = cts; Ambient = ambient; Trigger = trigger; ShowHud = showHud;
        }
        public int Id { get; }
        public CancellationTokenSource Cts { get; }
        public CancellationToken Token => Cts.Token;
        public bool Ambient { get; }
        public string Trigger { get; }
        /// <summary>是否显示右上角麦克风状态控件（仅手动点击/热键/托盘触发时为 true；语音唤醒为 false）。</summary>
        public bool ShowHud { get; }
    }

    private readonly Func<AppConfig> _getConfig;
    private readonly Action _saveConfig;
    private readonly IIslandView _view;
    private readonly Action? _configChangedFromAssistant;

    private readonly AudioCaptureService _audio = new();
    private readonly WakeWordService _wake = new();
    private readonly SpeechRecognizerService _asr = new();
    private readonly ScreenCaptureService _screen = new();
    private readonly Channel<float[]> _channel = Channel.CreateBounded<float[]>(
        new BoundedChannelOptions(100) { SingleWriter = false, SingleReader = false, FullMode = BoundedChannelFullMode.DropOldest });

    private readonly object _gate = new();
    private readonly object _wakeGate = new();
    // 唤醒前预滚缓冲：保留最近约 1.6 秒音频，KWS 检测有延迟时把唤醒词和紧接着的指令开头一起送进识别
    private readonly object _preRollGate = new();
    private readonly List<float[]> _preRollChunks = new();
    private int _preRollSamples;
    private float[]? _wakePreRoll;
    // 环境底噪估计（仅在待唤醒时缓慢更新），用于自适应人声阈值，避免固定阈值在安静/嘈杂环境下漏听
    private double _noiseFloor = 0.004;
    private readonly object _memGate = new();

    private int _mode;          // 0=空闲 1=聆听/待命 2=处理中
    private int _turnSeq;
    private bool _currentAmbient;
    private bool _disposed;
    private CancellationTokenSource? _turnCts;
    private DateTime _lastWakeUtc = DateTime.MinValue;

    public LlmClient Llm { get; }
    public TtsService Tts { get; }
    public AssistantBrain Brain { get; }
    public SpeechRecognizerService Recognizer => _asr;
    public WakeWordService WakeWord => _wake;
    public ScreenCaptureService Screen => _screen;
    public LocalToolExecutor Tools { get; }
    public LocalActionRunner LocalRunner { get; }
    public MemoryState Memory { get; private set; } = new();
    public bool IsBusyNow => Volatile.Read(ref _mode) != 0;

    public AssistantService(Func<AppConfig> getConfig, Action saveConfig, IIslandView view, Action? configChangedFromAssistant = null)
    {
        _getConfig = getConfig;
        _saveConfig = saveConfig;
        _view = view;
        _configChangedFromAssistant = configChangedFromAssistant;

        Llm = new LlmClient();
        Tts = new TtsService(Llm, System.Windows.Threading.Dispatcher.CurrentDispatcher);
        Brain = new AssistantBrain(Llm);
        Tools = new LocalToolExecutor(getConfig, Llm, _screen);
        LocalRunner = new LocalActionRunner(
            getConfig, Llm, Tts, _screen, saveConfig,
            clearHistory: () => { Brain.ClearHistory(); SaveChatHistory(getConfig()); },
            openSettings: () => throw new InvalidOperationException("设置窗口由宿主打开"), // 由 Host 替换
            stopSpeaking: () => Tts.Stop(),
            getMemory: () => Memory,
            saveMemory: SaveMemory,
            onConfigChanged: () => _configChangedFromAssistant?.Invoke());
    }

    /// <summary>由宿主注入“打开设置窗口”的回调。</summary>
    public void SetOpenSettingsAction(Action openSettings) => LocalRunner.SetOpenSettings(openSettings);
    public void SetIslandMover(Func<string, string> moveIsland) => LocalRunner.SetIslandMover(moveIsland);

    // ==================== 生命周期 ====================

    public bool Start(out string? error)
    {
        error = null;
        var cfg = _getConfig();
        Memory = MemoryStore.Load(AppPaths.MemoryFile);
        Brain.ReplaceHistory(ChatHistoryStore.Load(AppPaths.ChatHistoryFile, cfg.Model.MaxHistoryMessages), cfg.Model.MaxHistoryMessages);
        ReloadWake(out _);

        _audio.SamplesAvailable += OnSamples;
        _audio.Failed += OnAudioFailed;
        if (!_audio.Start(out error))
            return false;

        if (cfg.LocalAsr.Enabled)
            _ = _asr.WarmupAsync(cfg);

        AppLog.Info($"Assistant started: mode={cfg.Conversation.Mode}, wakeEnabled={cfg.Wake.Enabled}, wakeKeyword={cfg.Wake.Keyword}, interactions={Memory.InteractionCount}, daysKnown={Memory.DaysKnown(DateTime.Now)}");
        return true;
    }

    /// <summary>重新生成关键词文件并初始化 KWS（修改主唤醒词 / 自定义唤醒词 / 阈值后调用）。</summary>
    public bool ReloadWake(out string? error)
    {
        error = null;
        var cfg = _getConfig();
        bool wrote = WakeWordService.WriteKeywordsFile(cfg, out var written, out var skipped, out var werr);
        if (!wrote)
        {
            error = werr;
            AppLog.Warn("Write keywords failed: " + werr);
        }
        else if (skipped.Count > 0)
        {
            AppLog.Warn("Wake words skipped: " + string.Join("; ", skipped));
        }

        bool ready;
        lock (_wakeGate)
        {
            ready = _wake.Initialize(cfg);
            if (!ready && error == null) error = _wake.LoadError;
        }
        AppLog.Info($"Wake engine reloaded: ready={ready}, words=[{string.Join(",", written)}]" + (skipped.Count > 0 ? $", skipped={skipped.Count}" : ""));
        if (cfg.LocalAsr.Enabled) _ = _asr.WarmupAsync(cfg);
        return ready;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _turnCts?.Cancel(); } catch { }
            _turnCts?.Dispose();
            _turnCts = null;
            _turnSeq++;
            _mode = 0;
        }
        _audio.SamplesAvailable -= OnSamples;
        _audio.Failed -= OnAudioFailed;
        try { _channel.Writer.TryComplete(); } catch { }
        try { _audio.Dispose(); } catch { }
        try { _wake.Dispose(); } catch { }
        try { _asr.Dispose(); } catch { }
        try { Tts.Dispose(); } catch { }
    }

    // ==================== 对外控制 ====================

    /// <summary>手动触发开始聆听；showHud=true 时灵动岛保持小胶囊并在右上角显示麦克风小窗（单击/托盘），false 时展开大面板“正在聆听”（全局热键）。</summary>
    public void RequestManualListen(bool showHud = true)
    {
        var cfg = _getConfig();
        bool ambient = cfg.Conversation.Mode == "game";
        _ = StartListeningAsync(ambient, showHud ? "手动触发" : "热键触发", showHud: showHud);
    }

    /// <summary>停止当前任务：取消聆听/思考/播报，回到收起状态。</summary>
    public void CancelCurrent()
    {
        bool had;
        lock (_gate)
        {
            had = _mode != 0;
            try { _turnCts?.Cancel(); } catch { }
            _turnCts?.Dispose();
            _turnCts = null;
            _turnSeq++;
            _mode = 0;
            _currentAmbient = false;
        }
        Tts.Stop();
        lock (_wakeGate) _wake.Reset();
        if (had) _view.ShowIdle();
        AppLog.Info("Current turn cancelled");
    }

    /// <summary>设置里保存了新的模式/人设/音色后调用：空闲时按新模式进入待命。</summary>
    public void ApplyModeFromUi()
    {
        var cfg = _getConfig();
        bool wasAmbient;
        lock (_gate) { wasAmbient = _currentAmbient && _mode == 1; }
        if (wasAmbient && cfg.Conversation.Mode != "game")
            CancelCurrent();

        bool busy;
        lock (_gate) { busy = _mode != 0; }
        if (busy) return; // 正在一轮对话中：结束后会按最新模式继续

        if (cfg.Conversation.Mode == "game")
            _ = StartListeningAsync(true, "游戏模式");
        else if (cfg.Conversation.Mode == "scenario")
            _ = StartListeningAsync(false, "情景对话");
    }

    /// <summary>清空记忆：清空事实/话题/摘要与聊天历史；resetRelationship=true 时连关系进度也重置。</summary>
    public void ClearAllMemory(bool resetRelationship = true)
    {
        lock (_memGate)
        {
            if (resetRelationship)
            {
                Memory = new MemoryState();
                Memory.EnsureFirstMet(DateTime.Now);
                Memory.Normalize();
            }
            else
            {
                Memory.Facts.Clear();
                Memory.RecentTopics.Clear();
                Memory.Summary = string.Empty;
                Memory.LastUpdated = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            }
            try { MemoryStore.Save(AppPaths.MemoryFile, Memory); } catch (Exception ex) { AppLog.Warn("Save memory: " + ex.Message); }
        }
        Brain.ClearHistory();
        SaveChatHistory(_getConfig());
    }

    public MemoryState GetMemorySnapshot()
    {
        lock (_memGate) return CloneMemory(Memory);
    }

    private static MemoryState CloneMemory(MemoryState m) => new()
    {
        FirstMetDate = m.FirstMetDate,
        InteractionCount = m.InteractionCount,
        Affinity = m.Affinity,
        Facts = new List<string>(m.Facts),
        RecentTopics = new List<string>(m.RecentTopics),
        Summary = m.Summary,
        LastUpdated = m.LastUpdated
    };

    // ==================== 音频事件 ====================

    private static float MapLevel(float rms) => Math.Clamp((float)Math.Pow(Math.Max(0, rms) * 12.0, 0.7), 0f, 1f);

    private static double Rms(float[] buffer)
    {
        double sum = 0;
        for (int i = 0; i < buffer.Length; i++) sum += buffer[i] * buffer[i];
        return buffer.Length == 0 ? 0 : Math.Sqrt(sum / buffer.Length);
    }

    private void OnSamples(float[] samples, float rms)
    {
        int mode = Volatile.Read(ref _mode);
        if (mode == 0)
        {
            var cfg = _getConfig();
            // 持续估计环境底噪（忽略明显的人声/突发噪声），供会话自适应阈值使用
            if (rms > 0.0005 && rms < 0.045)
                _noiseFloor = _noiseFloor * 0.985 + rms * 0.015;
            AppendPreRoll(samples);
            // 游戏模式不做唤醒；唤醒关闭时不喂 KWS
            if (!cfg.Wake.Enabled || cfg.Conversation.Mode == "game") return;
            string? kw;
            lock (_wakeGate) { kw = _wake.Feed(samples); }
            if (kw == null) return;
            if ((DateTime.UtcNow - _lastWakeUtc).TotalMilliseconds < cfg.Wake.CooldownMs) return;
            _lastWakeUtc = DateTime.UtcNow;
            lock (_preRollGate)
            {
                _wakePreRoll = FlattenPreRoll();
                _preRollChunks.Clear();
                _preRollSamples = 0;
            }
            AppLog.Info("Wake word detected: " + kw);
            _ = StartListeningAsync(false, "唤醒词：" + kw);
        }
        else if (mode == 1)
        {
            _channel.Writer.TryWrite(samples);
            _view.SetLevel(MapLevel(rms));
        }
    }

    private void AppendPreRoll(float[] samples)
    {
        if (samples == null || samples.Length == 0) return;
        int maxSamples = AudioCaptureService.SampleRate * 2 + AudioCaptureService.SampleRate / 2; // 1.5s
        if (samples.Length >= maxSamples)
        {
            lock (_preRollGate)
            {
                _preRollChunks.Clear();
                var tail = new float[maxSamples];
                Array.Copy(samples, samples.Length - maxSamples, tail, 0, maxSamples);
                _preRollChunks.Add(tail);
                _preRollSamples = maxSamples;
            }
            return;
        }
        lock (_preRollGate)
        {
            _preRollChunks.Add(samples);
            _preRollSamples += samples.Length;
            while (_preRollSamples > maxSamples && _preRollChunks.Count > 1)
            {
                _preRollSamples -= _preRollChunks[0].Length;
                _preRollChunks.RemoveAt(0);
            }
        }
    }

    private float[] FlattenPreRoll()
    {
        if (_preRollSamples <= 0) return Array.Empty<float>();
        var result = new float[_preRollSamples];
        int pos = 0;
        foreach (var c in _preRollChunks)
        {
            Array.Copy(c, 0, result, pos, c.Length);
            pos += c.Length;
        }
        return result;
    }

    private void OnAudioFailed(string message)
    {
        AppLog.Error("Audio capture failed: " + message);
        if (Volatile.Read(ref _mode) == 0)
            _view.ShowError("麦克风好像出问题了：" + message);
    }

    // ==================== 会话启动 ====================

    private Task StartListeningAsync(bool ambient, string trigger, bool showHud = false)
    {
        ListenContext ctx;
        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
            try { _turnCts?.Cancel(); } catch { }
            _turnCts?.Dispose();
            var cts = new CancellationTokenSource();
            _turnCts = cts;
            _turnSeq++;
            _mode = 1;
            _currentAmbient = ambient;
            ctx = new ListenContext(_turnSeq, cts, ambient, trigger, showHud);
        }
        Tts.Stop();
        DrainChannel();
        lock (_wakeGate) _wake.Reset();
        if (ambient && !ctx.ShowHud) _view.ShowAmbient("游戏模式 · 请讲");
        else _view.ShowListening(ctx.ShowHud);
        AppLog.Info($"Listening started ({trigger}, ambient={ambient}, showHud={ctx.ShowHud})");
        _ = Task.Run(() => SessionLoopAsync(ctx));
        return Task.CompletedTask;
    }

    /// <summary>一轮对话/播报结束后，在情景对话 / 游戏模式下无缝开启下一轮聆听。</summary>
    private void StartFollowUp(int oldId, bool ambient, bool showHud)
    {
        ListenContext? ctx = null;
        lock (_gate)
        {
            if (_disposed || _turnSeq != oldId) return;
            try { _turnCts?.Cancel(); } catch { }
            _turnCts?.Dispose();
            var cts = new CancellationTokenSource();
            _turnCts = cts;
            _turnSeq++;
            _mode = 1;
            _currentAmbient = ambient;
            ctx = new ListenContext(_turnSeq, cts, ambient, ambient ? "游戏模式待命" : "情景对话追问", showHud);
        }
        if (ctx == null) return;
        DrainChannel();
        lock (_wakeGate) _wake.Reset();
        if (ambient && !showHud) _view.ShowAmbient("游戏模式 · 请讲");
        else _view.ShowListening(showHud);
        AppLog.Info($"Follow-up listening started (ambient={ambient}, showHud={ctx.ShowHud})");
        _ = Task.Run(() => SessionLoopAsync(ctx));
    }

    private void DrainChannel()
    {
        while (_channel.Reader.TryRead(out _)) { }
    }

    private bool IsCurrent(int id)
    {
        lock (_gate) return !_disposed && _turnSeq == id;
    }

    private bool SetBusy(int id)
    {
        lock (_gate)
        {
            if (_disposed || _turnSeq != id) return false;
            _mode = 2;
            return true;
        }
    }

    private void SetModeIdle(int id)
    {
        bool changed = false;
        lock (_gate)
        {
            if (_turnSeq == id && _mode != 0)
            {
                _mode = 0;
                _currentAmbient = false;
                changed = true;
            }
        }
        if (changed)
        {
            lock (_wakeGate) _wake.Reset();
            lock (_preRollGate) { _preRollChunks.Clear(); _preRollSamples = 0; }
        }
    }

    // ==================== 主流程 ====================

    private async Task SessionLoopAsync(ListenContext ctx)
    {
        int id = ctx.Id;
        var ct = ctx.Token;
        RecognizerSession? session = null;
        try
        {
            var cfg = _getConfig();
            bool ambient = ctx.Ambient;
            int idleWaitResetMs = cfg.Wake.NoSpeechTimeoutSeconds * 1000;

            if (cfg.LocalAsr.Enabled) session = _asr.CreateSession(cfg);
            bool cloudAvailable = cfg.Model.IsConfigured && cfg.LocalAsr.UseCloudFallback;
            if (session == null && !cloudAvailable)
            {
                if (IsCurrent(id))
                {
                    _view.ShowError(cfg.LocalAsr.Enabled
                        ? "离线识别模型还没装好，也没有配置云端模型。请打开设置下载离线语音模型，或填写模型接口。"
                        : "离线识别已关闭，也没有配置云端模型，暂时听不见你说话。请到设置里开启。");
                    SetModeIdle(id);
                }
                return;
            }

            if (ambient && !ctx.ShowHud) _view.ShowAmbient("游戏模式 · 请讲");

            // ---------- 1. 聆听 + 识别 ----------
            var recorded = new List<float>(16000 * 8);
            float[]? preRoll = null;
            lock (_preRollGate)
            {
                preRoll = _wakePreRoll;
                _wakePreRoll = null;
            }
            if (preRoll != null && preRoll.Length > 0)
            {
                recorded.AddRange(preRoll);
                if (session != null)
                {
                    try { session.Accept(preRoll); } catch (Exception ex) { AppLog.Warn("ASR preroll: " + ex.Message); }
                }
            }

            double noise = _noiseFloor;
            // 自适应人声阈值：略高于底噪（1.45 倍），既能接住轻声，又不会被底噪自身的波动误触发；
            // 用户配置 VoiceThreshold(默认 0.015) 只作为嘈杂环境上限的参考，不再当死上限把小声挡在外面
            double adaptiveThreshold = Math.Clamp(noise * 1.45 + 0.0010, 0.0060, Math.Max(0.024, cfg.Wake.VoiceThreshold * 1.8));
            double releaseThreshold = adaptiveThreshold * 0.86;
            AppLog.Info($"Listening VAD: threshold={adaptiveThreshold:0.0000}, release={releaseThreshold:0.0000}, noiseFloor={noise:0.0000}, prerollMs={(preRoll == null ? 0 : preRoll.Length * 1000 / AudioCaptureService.SampleRate)}");
            int elapsedMs = 0, silenceMs = 0, voiceFrames = 0;
            double peakRms = 0;
            bool hasVoice = false, expanded = !ambient || ctx.ShowHud;
            string shown = "";
            var lastTextAt = DateTime.MinValue;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                float[] buffer;
                try
                {
                    buffer = await _channel.Reader.ReadAsync(ct).ConfigureAwait(false);
                }
                catch (ChannelClosedException) { break; }
                if (buffer.Length == 0) continue;

                int bufMs = (int)Math.Round(buffer.Length * 1000.0 / AudioCaptureService.SampleRate);
                elapsedMs += bufMs;
                double rms = Rms(buffer);
                // VAD 用原始能量判断“是否在说话”；随后给送入 ASR 的这一帧做峰值自动增益（轻声最多放大 5 倍），
                // 让小声说话在离线识别模型里也有足够振幅，同时把放大后的音频一并存入录音用于兜底。
                double voiceThreshold = hasVoice ? releaseThreshold : adaptiveThreshold;
                if (rms >= adaptiveThreshold * 0.45 && rms > 0)
                {
                    float peak = 0f;
                    for (int i = 0; i < buffer.Length; i++) { float a = buffer[i] < 0 ? -buffer[i] : buffer[i]; if (a > peak) peak = a; }
                    if (peak > 0.004f && peak < 0.34f)
                    {
                        float gain = Math.Min(5.0f, 0.34f / peak);
                        if (gain > 1.05f)
                        {
                            for (int i = 0; i < buffer.Length; i++)
                            {
                                float v = buffer[i] * gain;
                                if (v > 0.97f) v = 0.97f; else if (v < -0.97f) v = -0.97f;
                                buffer[i] = v;
                            }
                        }
                    }
                }
                recorded.AddRange(buffer);

                if (!hasVoice)
                {
                    // 起音需要连续 2 帧（50ms 一帧，约 100ms）超过阈值：短促碰撞/点击只触发 1 帧，不会误判为“开始说话”
                    if (rms >= adaptiveThreshold) voiceFrames++; else voiceFrames = 0;
                    if (voiceFrames >= 2)
                    {
                        hasVoice = true;
                        silenceMs = 0;
                        peakRms = rms;
                        if (ambient && !expanded)
                        {
                            expanded = true;
                            _view.ShowListening();
                        }
                    }
                }
                else
                {
                    // 已开始说话：只有“这一帧仍高于释放阈值”才清零静音计时，低于则累加静音时长。
                    // 旧逻辑在 hasVoice 后每帧都把 silenceMs 清零，导致永远不触发句尾静音、只能等 15 秒最长录音。
                    if (rms >= releaseThreshold) silenceMs = 0; else silenceMs += bufMs;
                    if (rms > peakRms) peakRms = rms;
                }

                // 游戏模式待命中：没人说话时不喂识别，定期清掉静音缓存与识别流，保持随时可唤醒状态
                if (ambient && !hasVoice && elapsedMs >= idleWaitResetMs)
                {
                    recorded.Clear();
                    elapsedMs = 0;
                    silenceMs = 0;
                    if (session != null)
                    {
                        session.Dispose();
                        session = cfg.LocalAsr.Enabled ? _asr.CreateSession(cfg) : null;
                    }
                    continue;
                }

                if (session != null && (!ambient || hasVoice))
                {
                    try
                    {
                        session.Accept(buffer);
                        session.Decode();
                        var t = session.Text;
                        if (t != shown && (DateTime.UtcNow - lastTextAt).TotalMilliseconds >= 140)
                        {
                            shown = t;
                            lastTextAt = DateTime.UtcNow;
                            if (expanded) _view.SetTranscript(t);
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { AppLog.Warn("ASR decode: " + ex.Message); }
                }

                if (!hasVoice && elapsedMs >= cfg.Wake.NoSpeechTimeoutSeconds * 1000) break;      // 一直没人声
                if (elapsedMs >= cfg.Wake.MaxRecordSeconds * 1000) break;                          // 说得太久
                // 误触发后给足恢复时间：还没识别出任何字时至少等 1.2 秒静音再结束，避免轻声开口前被截断；识别到文字后按配置的句尾静音结束
                int endSilence = string.IsNullOrEmpty(shown) ? Math.Max(cfg.Wake.EndSilenceMs, 900) : cfg.Wake.EndSilenceMs;
                if (hasVoice && silenceMs >= endSilence) break;                                     // 说完了
            }

            ct.ThrowIfCancellationRequested();

            if (!hasVoice)
            {
                SetModeIdle(id);
                if (IsCurrent(id)) _view.ShowResult("没听到你说话，需要时再叫我就好。");
                return;
            }

            string finalText = "";
            if (session != null)
            {
                try { finalText = session.Finish(); } catch (Exception ex) { AppLog.Warn("ASR finish: " + ex.Message); }
            }

            // 离线识别没有结果时：仅当离线模型不可用、只配置了云端时才兜底 /audio/transcriptions；
            // 离线模型已加载却识别为空，说明这段音频是底噪/瞬态噪声，再调云端不但救不回来还会白等一次网络请求
            if (string.IsNullOrWhiteSpace(finalText) && cloudAvailable && session == null)
            {
                try
                {
                    _view.SetTranscript("正在识别…");
                    var wav = WavUtil.ToWav16(recorded.ToArray());
                    finalText = await Llm.TranscribeAsync(cfg.Model, wav, "speech.wav", ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppLog.Warn("Cloud transcription failed: " + ex.Message);
                }
            }

            finalText = (finalText ?? string.Empty).Trim();
            if (finalText.Length == 0)
            {
                SetModeIdle(id);
                // 峰值只比触发门槛高一点点 → 是底噪/碰撞造成的瞬态误触发：静默收起，不弹“没听清”打扰用户
                bool transientNoise = peakRms < adaptiveThreshold * 1.35;
                AppLog.Info($"Listening ended with empty text: peak={peakRms:0.0000}, threshold={adaptiveThreshold:0.0000}, transient={transientNoise}");
                if (IsCurrent(id))
                {
                    if (transientNoise && !ambient) _view.ShowIdle();
                    else _view.ShowResult("刚才没听清，可以再说一次吗？");
                }
                return;
            }

            var cleaned = StripWakeWords(finalText, cfg);
            AppLog.Info("Heard: " + finalText + (cleaned != finalText ? " -> " + cleaned : ""));

            if (cleaned.Length == 0)
            {
                // 只识别到唤醒词：回应一句并等待下一句
                var onlyWakeReply = "我在，请讲。";
                if (!SetBusy(id)) return;
                _view.ShowSpeaking(onlyWakeReply);
                if (cfg.Voice.Enabled)
                {
                    try { await Tts.SpeakAsync(onlyWakeReply, cfg, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { AppLog.Warn("TTS failed: " + ex.Message); }
                }
                await ContinueAfterReplyAsync(id, onlyWakeReply, ct, ctx.ShowHud).ConfigureAwait(false);
                return;
            }

            if (!SetBusy(id)) return;

            // ---------- 2. 理解与执行 ----------
            var currentCfg = _getConfig();
            _view.ShowThinking(cleaned, "正在理解");
            var parse = LocalIntentRouter.Parse(cleaned);
            var parts = new List<string>();
            string reply;
            bool usedLlm = false;
            bool locked = false;

            async Task RunLocalActionsAsync(IEnumerable<LocalAction> actions)
            {
                foreach (var action in actions)
                {
                    ct.ThrowIfCancellationRequested();
                    _view.SetCaption("正在执行");
                    var r = await LocalRunner.ExecuteAsync(action, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(r.Speak)) parts.Add(r.Speak.Trim());
                    if (action.Kind == ActionKinds.Lock) { locked = true; break; }
                }
            }

            if (parse.IsComplete)
            {
                await RunLocalActionsAsync(parse.Actions).ConfigureAwait(false);
                reply = string.Join("", parts);
                if (reply.Length == 0) reply = "好啦。";
            }
            else if (currentCfg.Model.IsConfigured)
            {
                await RunLocalActionsAsync(parse.Actions).ConfigureAwait(false);
                if (locked)
                {
                    SetModeIdle(id);
                    return;
                }
                var llmInput = parse.Unmatched.Count > 0 ? string.Join("，", parse.Unmatched) : cleaned;
                _view.ShowThinking(cleaned, "正在思考");
                var (sw, sh) = Win32.GetPrimaryScreenSize();
                var memorySnapshot = GetMemorySnapshot();
                var brainResult = await Brain.RunAsync(
                    currentCfg, llmInput, Tools, sw, sh,
                    title => _view.SetCaption("正在执行：" + title),
                    ct, memorySnapshot).ConfigureAwait(false);
                usedLlm = true;
                if (!string.IsNullOrWhiteSpace(brainResult.Reply)) parts.Add(brainResult.Reply.Trim());
                reply = string.Join("", parts);
                if (reply.Length == 0) reply = "好啦。";
            }
            else
            {
                await RunLocalActionsAsync(parse.Actions).ConfigureAwait(false);
                if (locked)
                {
                    SetModeIdle(id);
                    return;
                }
                if (parse.Unmatched.Count > 0)
                    parts.Add("剩下的部分要接入大模型才能处理，去设置里填好接口就能用啦。");
                reply = parts.Count > 0 ? string.Join("", parts) : "这个我还不会，先去设置里接入大模型吧。";
            }

            ct.ThrowIfCancellationRequested();

            // 记录这次互动（基础成长 + 持久化历史 + 后台用模型提炼长期记忆）
            RecordInteraction(cleaned, reply, usedLlm, ct);
            if (usedLlm) SaveChatHistory(currentCfg);

            // ---------- 3. 播报 ----------
            if (!IsCurrent(id)) return;
            _view.ShowSpeaking(reply);
            if (currentCfg.Voice.Enabled)
            {
                try
                {
                    await Tts.SpeakAsync(reply, currentCfg, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppLog.Warn("TTS failed: " + ex.Message);
                }
            }

            await ContinueAfterReplyAsync(id, reply, ct, ctx.ShowHud).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (IsCurrent(id))
            {
                SetModeIdle(id);
                _view.ShowIdle();
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Session failed", ex);
            if (IsCurrent(id))
            {
                string msg = ex is LlmException ? ex.Message : "处理时出了点问题：" + ex.Message;
                _view.ShowError(msg);
                SetModeIdle(id);
            }
        }
        finally
        {
            try { session?.Dispose(); } catch { }
        }
    }

    /// <summary>展示回复，并根据当前对话模式决定收起 / 自动进入下一轮聆听。</summary>
    private async Task ContinueAfterReplyAsync(int id, string reply, CancellationToken ct, bool showHud = false)
    {
        if (!IsCurrent(id)) return;
        var latestCfg = _getConfig();
        var mode = latestCfg.Conversation.Mode;
        _view.ShowResult(reply);
        if (mode is "scenario" or "game")
        {
            try
            {
                await Task.Delay(latestCfg.Conversation.FollowUpPauseMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return; // 用户已打断/开始新聆听，CancelCurrent 或 StartListening 已更新界面
            }
            if (!IsCurrent(id)) return;
            StartFollowUp(id, mode == "game", showHud);
        }
        else
        {
            SetModeIdle(id);
        }
    }

    // ==================== 记忆 / 历史 ====================

    private void SaveChatHistory(AppConfig cfg)
    {
        try { ChatHistoryStore.Save(AppPaths.ChatHistoryFile, Brain.SnapshotHistory(), cfg.Model.MaxHistoryMessages); }
        catch (Exception ex) { AppLog.Warn("Save chat history: " + ex.Message); }
    }

    private void SaveMemory()
    {
        lock (_memGate)
        {
            try { MemoryStore.Save(AppPaths.MemoryFile, Memory); }
            catch (Exception ex) { AppLog.Warn("Save memory: " + ex.Message); }
        }
    }

    private void RecordInteraction(string userText, string reply, bool usedLlm, CancellationToken ct)
    {
        lock (_memGate)
        {
            MemoryExtractor.ApplyBaseline(Memory, DateTime.Now);
            try { MemoryStore.Save(AppPaths.MemoryFile, Memory); }
            catch (Exception ex) { AppLog.Warn("Save memory: " + ex.Message); }
        }

        if (!usedLlm) return;
        // 后台提取长期记忆，不阻塞当前播报
        _ = Task.Run(async () =>
        {
            try
            {
                var cfg = _getConfig();
                MemoryState snapshot;
                lock (_memGate) snapshot = CloneMemory(Memory);
                var update = await MemoryExtractor.ExtractAsync(Llm, cfg, snapshot, userText, reply, CancellationToken.None).ConfigureAwait(false);
                if (update == null) return;
                lock (_memGate)
                {
                    MemoryExtractor.Apply(Memory, update);
                    try { MemoryStore.Save(AppPaths.MemoryFile, Memory); } catch (Exception ex) { AppLog.Warn("Save memory: " + ex.Message); }
                }
                if (update.Facts is { Count: > 0 } || !string.IsNullOrWhiteSpace(update.Topic))
                    AppLog.Info($"Memory updated: affinityDelta={update.AffinityDelta}, facts={update.Facts?.Count ?? 0}, topic={update.Topic}");
            }
            catch (Exception ex)
            {
                AppLog.Warn("Memory extraction: " + ex.Message);
            }
        });
    }

    // ==================== 唤醒词剥离 ====================

    private static string StripWakeWords(string text, AppConfig cfg)
    {
        var words = new List<string>();
        void Add(string? w)
        {
            w = (w ?? string.Empty).Trim();
            if (w.Length > 0) words.Add(w);
        }
        Add(cfg.Wake.Keyword);
        foreach (var w in cfg.Wake.CustomKeywords) Add(w);
        Add("小豆同学"); Add("你好小豆"); Add("小豆"); Add("小爱同学"); Add("小艺小艺"); Add("小米小米"); Add("你好问问");
        var ordered = words.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(w => w.Length).ToList();
        var rx = new Regex("^(?:" + string.Join("|", ordered.Select(Regex.Escape)) + ")[，,、。.！!？?~～\\s]*", RegexOptions.IgnoreCase);
        var t = (text ?? string.Empty).Trim();
        for (int i = 0; i < 3; i++)
        {
            var next = rx.Replace(t, string.Empty).Trim();
            if (next == t) break;
            t = next;
        }
        t = t.TrimStart('，', ',', '。', '.', '！', '!', '？', '?', '、', ' ');
        return t.Trim();
    }
}