using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Threading;
using AuraAssistant.Core;
using edge_tts_net;
using SapiSpeechSynthesizer = System.Speech.Synthesis.SpeechSynthesizer;
using SapiVoiceGender = System.Speech.Synthesis.VoiceGender;
using WinRtSpeechSynthesizer = Windows.Media.SpeechSynthesis.SpeechSynthesizer;
using WinRtVoiceGender = Windows.Media.SpeechSynthesis.VoiceGender;
using WinRtDataReader = Windows.Storage.Streams.DataReader;

namespace AuraAssistant.Services;

public sealed class VoiceOption
{
    public string Provider { get; init; } = "edge";
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Gender { get; init; } = "未知";
    public string Locale { get; init; } = "zh-CN";
    public string Tag { get; init; } = "";
    public string Label => $"{DisplayName} · {Gender}" + (Tag.Length > 0 ? $" · {Tag}" : "");
    public override string ToString() => Label;
}

/// <summary>
/// 多引擎语音合成：Edge 神经语音（在线）/ Windows SAPI（离线）/ Windows OneCore（离线）/ OpenAI 兼容 TTS（在线）。
/// 支持任意切换音色、试听，以及主引擎失败时自动回退到本地语音。
/// </summary>
public sealed class TtsService : IDisposable
{
    private readonly LlmClient _llm;
    private readonly Dispatcher _dispatcher;
    private readonly MediaPlayer _player;
    private readonly object _gate = new();

    private CancellationTokenSource? _currentCts;
    private TaskCompletionSource<bool>? _playTcs;
    private List<VoiceOption>? _edgeCache;
    private DateTime _edgeCacheAt = DateTime.MinValue;
    private List<VoiceOption>? _oneCoreCache;

    private static readonly VoiceOption[] CuratedEdge =
    {
        new() { Provider = "edge", Id = "zh-CN-XiaoyiNeural", DisplayName = "晓伊", Gender = "女", Tag = "活泼 · 默认" },
        new() { Provider = "edge", Id = "zh-CN-XiaoxiaoNeural", DisplayName = "晓晓", Gender = "女", Tag = "温柔" },
        new() { Provider = "edge", Id = "zh-CN-YunxiNeural", DisplayName = "云希", Gender = "男", Tag = "阳光" },
        new() { Provider = "edge", Id = "zh-CN-YunjianNeural", DisplayName = "云健", Gender = "男", Tag = "沉稳" },
        new() { Provider = "edge", Id = "zh-CN-YunyangNeural", DisplayName = "云扬", Gender = "男", Tag = "新闻" },
        new() { Provider = "edge", Id = "zh-CN-YunxiaNeural", DisplayName = "云夏", Gender = "男", Tag = "少年" },
        new() { Provider = "edge", Id = "zh-CN-liaoning-XiaobeiNeural", DisplayName = "晓北", Gender = "女", Tag = "东北话" },
        new() { Provider = "edge", Id = "zh-CN-shaanxi-XiaoniNeural", DisplayName = "晓妮", Gender = "女", Tag = "陕西话" },
        new() { Provider = "edge", Id = "zh-HK-HiuGaaiNeural", DisplayName = "晓佳", Gender = "女", Locale = "zh-HK", Tag = "粤语" },
        new() { Provider = "edge", Id = "zh-HK-HiuMaanNeural", DisplayName = "晓曼", Gender = "女", Locale = "zh-HK", Tag = "粤语" },
        new() { Provider = "edge", Id = "zh-HK-WanLungNeural", DisplayName = "云龙", Gender = "男", Locale = "zh-HK", Tag = "粤语" },
        new() { Provider = "edge", Id = "zh-TW-HsiaoChenNeural", DisplayName = "晓臻", Gender = "女", Locale = "zh-TW", Tag = "台湾腔" },
        new() { Provider = "edge", Id = "zh-TW-HsiaoYuNeural", DisplayName = "晓雨", Gender = "女", Locale = "zh-TW", Tag = "台湾腔" },
        new() { Provider = "edge", Id = "zh-TW-YunJheNeural", DisplayName = "云哲", Gender = "男", Locale = "zh-TW", Tag = "台湾腔" }
    };

    private static readonly VoiceOption[] OpenAiVoiceList =
    {
        new() { Provider = "openai", Id = "nova", DisplayName = "Nova 新星", Gender = "女", Tag = "自然" },
        new() { Provider = "openai", Id = "shimmer", DisplayName = "Shimmer 微光", Gender = "女", Tag = "柔和" },
        new() { Provider = "openai", Id = "alloy", DisplayName = "Alloy 合金", Gender = "中性", Tag = "均衡" },
        new() { Provider = "openai", Id = "echo", DisplayName = "Echo 回声", Gender = "男", Tag = "清朗" },
        new() { Provider = "openai", Id = "onyx", DisplayName = "Onyx 黑玛瑙", Gender = "男", Tag = "低沉" },
        new() { Provider = "openai", Id = "fable", DisplayName = "Fable 寓言", Gender = "中性", Tag = "讲故事" }
    };

    public TtsService(LlmClient llm, Dispatcher dispatcher)
    {
        _llm = llm;
        _dispatcher = dispatcher;
        _player = new MediaPlayer();
        _player.Volume = 1.0;
    }

    public static string ProviderDisplayName(string provider) => provider switch
    {
        "edge" => "Edge 神经语音（在线，音质最好）",
        "sapi" => "Windows SAPI（离线）",
        "onecore" => "Windows OneCore（离线）",
        "openai" => "OpenAI 兼容 TTS 接口（在线）",
        _ => provider
    };

    public static string CurrentVoiceId(VoiceConfig v) => v.Provider switch
    {
        "edge" => v.EdgeVoice,
        "sapi" => v.SapiVoice,
        "onecore" => v.OneCoreVoice,
        "openai" => v.OpenAiTtsVoice,
        _ => v.EdgeVoice
    };

    public static void ApplyVoiceToConfig(VoiceConfig v, VoiceOption option)
    {
        v.Provider = option.Provider;
        switch (option.Provider)
        {
            case "edge": v.EdgeVoice = option.Id; break;
            case "sapi": v.SapiVoice = option.Id; break;
            case "onecore": v.OneCoreVoice = option.Id; break;
            case "openai": v.OpenAiTtsVoice = option.Id; break;
        }
    }

    public async Task<IReadOnlyList<VoiceOption>> GetEdgeVoicesAsync(bool force = false, CancellationToken ct = default)
    {
        if (!force && _edgeCache != null && DateTime.Now - _edgeCacheAt < TimeSpan.FromMinutes(10))
            return _edgeCache;

        var list = new List<VoiceOption>(CuratedEdge);
        var known = new HashSet<string>(list.Select(v => v.Id), StringComparer.OrdinalIgnoreCase);
        try
        {
            var client = new EdgeTTSNet(null);
            var voices = await client.GetVoices().WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            if (voices != null)
            {
                foreach (var v in voices)
                {
                    if (string.IsNullOrWhiteSpace(v.ShortName) || v.Locale == null || !v.Locale.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) continue;
                    if (known.Contains(v.ShortName)) continue;
                    known.Add(v.ShortName);
                    var gender = string.Equals(v.Gender, "Female", StringComparison.OrdinalIgnoreCase) ? "女"
                        : string.Equals(v.Gender, "Male", StringComparison.OrdinalIgnoreCase) ? "男" : "未知";
                    var tag = v.VoiceTag?.VoicePersonalities != null && v.VoiceTag.VoicePersonalities.Length > 0
                        ? string.Join("/", v.VoiceTag.VoicePersonalities.Take(2)) : "在线";
                    list.Add(new VoiceOption { Provider = "edge", Id = v.ShortName, DisplayName = string.IsNullOrWhiteSpace(v.DisplayName) ? v.ShortName : v.DisplayName, Gender = gender, Locale = v.Locale, Tag = tag });
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn("Edge voice list fetch failed (use built-in list): " + ex.Message);
        }

        _edgeCache = list;
        _edgeCacheAt = DateTime.Now;
        return list;
    }

    public List<VoiceOption> GetSapiVoices()
    {
        var list = new List<VoiceOption>();
        try
        {
            using var synth = new SapiSpeechSynthesizer();
            foreach (var v in synth.GetInstalledVoices())
            {
                if (!v.Enabled) continue;
                var info = v.VoiceInfo;
                var gender = info.Gender == SapiVoiceGender.Female ? "女" : info.Gender == SapiVoiceGender.Male ? "男" : "未知";
                list.Add(new VoiceOption
                {
                    Provider = "sapi",
                    Id = info.Name,
                    DisplayName = info.Name,
                    Gender = gender,
                    Locale = info.Culture.Name,
                    Tag = "SAPI 离线"
                });
            }
        }
        catch (Exception ex) { AppLog.Warn("SAPI voices unavailable: " + ex.Message); }
        return list;
    }

    public List<VoiceOption> GetOneCoreVoices()
    {
        List<VoiceOption> Load()
        {
            var list = new List<VoiceOption>();
            try
            {
                foreach (var v in WinRtSpeechSynthesizer.AllVoices)
                {
                    var gender = v.Gender == WinRtVoiceGender.Female ? "女" : v.Gender == WinRtVoiceGender.Male ? "男" : "未知";
                    list.Add(new VoiceOption
                    {
                        Provider = "onecore",
                        Id = v.Id,
                        DisplayName = v.DisplayName,
                        Gender = gender,
                        Locale = v.Language,
                        Tag = "OneCore 离线"
                    });
                }
            }
            catch (Exception ex) { AppLog.Warn("OneCore voices unavailable: " + ex.Message); }
            return list.OrderByDescending(v => v.Locale.StartsWith("zh", StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (_oneCoreCache != null) return _oneCoreCache;
        try
        {
            _oneCoreCache = _dispatcher.CheckAccess() ? Load() : _dispatcher.Invoke(Load);
        }
        catch (Exception ex)
        {
            AppLog.Warn("OneCore voice query failed: " + ex.Message);
            _oneCoreCache = new List<VoiceOption>();
        }
        return _oneCoreCache;
    }

    /// <summary>不等待网络的本地/内置音色快照：设置窗先立刻显示友好名称，网络列表返回后再刷新。</summary>
    public List<VoiceOption> GetQuickVoices(string provider)
    {
        switch (provider)
        {
            case "edge": return CuratedEdge.ToList();
            case "sapi": return GetSapiVoices();
            case "onecore": return GetOneCoreVoices();
            case "openai": return OpenAiVoiceList.ToList();
            default: return new List<VoiceOption>();
        }
    }

    public async Task<List<VoiceOption>> GetVoicesAsync(string provider, AppConfig cfg, CancellationToken ct = default)
    {
        switch (provider)
        {
            case "edge": return (await GetEdgeVoicesAsync(false, ct).ConfigureAwait(false)).ToList();
            case "sapi": return GetSapiVoices();
            case "onecore": return GetOneCoreVoices();
            case "openai": return OpenAiVoiceList.ToList();
            default: return new List<VoiceOption>();
        }
    }

    /// <summary>根据用户口述的目标（晓晓 / 云希 / 男声 / 女声 / 下一个）找到对应声音。</summary>
    public async Task<VoiceOption?> ResolveTargetAsync(string target, AppConfig cfg, CancellationToken ct = default)
    {
        var t = (target ?? string.Empty).Trim().ToLowerInvariant();
        if (t.Length == 0) t = "下一个";
        var edge = (await GetEdgeVoicesAsync(false, ct).ConfigureAwait(false)).ToList();

        if (t == "下一个")
        {
            int idx = edge.FindIndex(v => string.Equals(v.Id, cfg.Voice.EdgeVoice, StringComparison.OrdinalIgnoreCase));
            if (cfg.Voice.Provider != "edge") idx = -1;
            return edge[(idx + 1 + edge.Count) % edge.Count];
        }
        if (t is "男声" or "男" or "男生")
            return edge.FirstOrDefault(v => v.Gender == "男") ?? GetAllSync(cfg).FirstOrDefault(v => v.Gender == "男");
        if (t is "女声" or "女" or "女生")
            return edge.FirstOrDefault(v => v.Gender == "女" && v.Id.Contains("Xiaoxiao", StringComparison.OrdinalIgnoreCase))
                   ?? edge.FirstOrDefault(v => v.Gender == "女") ?? GetAllSync(cfg).FirstOrDefault(v => v.Gender == "女");

        // 按语气/风格选声音：例如“冷淡一点”“温柔”“活泼可爱”“低沉大叔”“御姐”“少年音”
        string style = t;
        foreach (var lead in new[] { "换成", "换为", "换到", "变成", "改成", "用", "要", "来一个", "来" })
            if (style.StartsWith(lead, StringComparison.Ordinal) && style.Length > lead.Length) { style = style[lead.Length..]; break; }
        foreach (var tail in new[] { "一点儿", "一点", "一些", "点儿", "点", "些", "感觉", "风格", "一点点的", "的", "吧", "声音", "音色", "嗓音", "说话" })
            while (style.EndsWith(tail, StringComparison.Ordinal) && style.Length > tail.Length) style = style[..^tail.Length].TrimEnd('的', ' ');
        bool wantFemale = style.Contains('女') || style.Contains("御姐") || style.Contains("姐姐") || style.Contains("少女") || style.Contains("萝莉");
        string? styleVoice = null;
        if (style.Contains('冷') || style.Contains("高冷") || style.Contains("清冷") || style.Contains("御姐"))
            styleVoice = wantFemale ? "zh-CN-XiaoxiaoNeural" : "zh-CN-YunjianNeural";
        else if (style.Contains("温柔") || style.Contains("治愈") || style.Contains("知性") || style.Contains("软"))
            styleVoice = "zh-CN-XiaoxiaoNeural";
        else if (style.Contains("活泼") || style.Contains("元气") || style.Contains("可爱") || style.Contains("俏皮") || style.Contains("傲娇") || style.Contains("少女"))
            styleVoice = "zh-CN-XiaoyiNeural";
        else if (style.Contains("沉稳") || style.Contains("低沉") || style.Contains("成熟") || style.Contains("大叔") || style.Contains("磁性") || style.Contains("稳重") || style.Contains("御"))
            styleVoice = "zh-CN-YunjianNeural";
        else if (style.Contains("阳光") || style.Contains("开朗") || style.Contains("暖男"))
            styleVoice = "zh-CN-YunxiNeural";
        else if (style.Contains("少年") || style.Contains("正太") || style.Contains("青春") || style.Contains("小孩"))
            styleVoice = "zh-CN-YunxiaNeural";
        else if (style.Contains("新闻") || style.Contains("播音") || style.Contains("主播") || style.Contains("正式"))
            styleVoice = "zh-CN-YunyangNeural";
        else if (style.Contains("东北"))
            styleVoice = "zh-CN-liaoning-XiaobeiNeural";
        else if (style.Contains("陕西"))
            styleVoice = "zh-CN-shaanxi-XiaoniNeural";
        if (styleVoice != null)
        {
            var styled = edge.FirstOrDefault(v => string.Equals(v.Id, styleVoice, StringComparison.OrdinalIgnoreCase))
                         ?? CuratedEdge.FirstOrDefault(v => string.Equals(v.Id, styleVoice, StringComparison.OrdinalIgnoreCase));
            if (styled != null) return styled;
        }

        var alias = t switch
        {
            "晓伊" or "小伊" => "zh-CN-XiaoyiNeural",
            "晓晓" or "小小" => "zh-CN-XiaoxiaoNeural",
            "云希" => "zh-CN-YunxiNeural",
            "云健" or "云剑" => "zh-CN-YunjianNeural",
            "云扬" or "云阳" => "zh-CN-YunyangNeural",
            "云夏" => "zh-CN-YunxiaNeural",
            "晓北" => "zh-CN-liaoning-XiaobeiNeural",
            "晓妮" => "zh-CN-shaanxi-XiaoniNeural",
            _ => null
        };
        if (alias != null)
        {
            var hit = edge.FirstOrDefault(v => string.Equals(v.Id, alias, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
        }

        var rawTarget = (target ?? string.Empty).Trim();
        if (rawTarget.Length == 0) rawTarget = t;
        foreach (var pool in new[] { edge, GetOneCoreVoices(), GetSapiVoices(), OpenAiVoiceList.ToList() })
        {
            var hit = pool.FirstOrDefault(v =>
                (v.DisplayName ?? "").Contains(rawTarget, StringComparison.OrdinalIgnoreCase) ||
                (v.Id ?? "").Contains(rawTarget, StringComparison.OrdinalIgnoreCase) ||
                (v.Label ?? "").Contains(rawTarget, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
        }
        return null;
    }

    private List<VoiceOption> GetAllSync(AppConfig cfg)
    {
        var list = new List<VoiceOption>(CuratedEdge);
        list.AddRange(GetOneCoreVoices());
        list.AddRange(GetSapiVoices());
        list.AddRange(OpenAiVoiceList);
        return list;
    }

    public async Task<string> DescribeCurrentVoiceAsync(AppConfig cfg, CancellationToken ct = default)
    {
        var id = CurrentVoiceId(cfg.Voice);
        var voices = await GetVoicesAsync(cfg.Voice.Provider, cfg, ct).ConfigureAwait(false);
        var cur = voices.FirstOrDefault(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase));
        if (cur != null) return cur.DisplayName;
        var edge = await GetEdgeVoicesAsync(false, ct).ConfigureAwait(false);
        var e = edge.FirstOrDefault(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase));
        return e?.DisplayName ?? (id.Length > 0 ? id : cfg.Voice.Provider);
    }

    // ---------- 合成 / 播放 ----------

    public async Task SpeakAsync(string text, AppConfig cfg, CancellationToken ct = default, Action<string>? notice = null)
    {
        if (string.IsNullOrWhiteSpace(text) || !cfg.Voice.Enabled) return;

        CancellationTokenSource cts;
        lock (_gate)
        {
            try { _currentCts?.Cancel(); } catch { }
            _currentCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts = _currentCts;
        }
        var token = cts.Token;
        await _dispatcher.InvokeAsync(StopPlayerCore).Task.ConfigureAwait(false);

        string? path = null;
        string? firstError = null;
        try
        {
            token.ThrowIfCancellationRequested();
            try
            {
                path = await SynthesizeAsync(cfg.Voice.Provider, CurrentVoiceId(cfg.Voice), text, cfg, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                firstError = ex.Message;
                AppLog.Warn($"TTS provider '{cfg.Voice.Provider}' failed: {ex.Message}");
            }

            if (path == null)
            {
                foreach (var fb in GetLocalFallbacks(cfg))
                {
                    token.ThrowIfCancellationRequested();
                    if (fb.Provider == cfg.Voice.Provider && string.Equals(fb.Id, CurrentVoiceId(cfg.Voice), StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var fbCfg = cfg.Clone();
                        ApplyVoiceToConfig(fbCfg.Voice, fb);
                        path = await SynthesizeAsync(fb.Provider, fb.Id, text, fbCfg, token).ConfigureAwait(false);
                        notice?.Invoke($"所选声音暂不可用，已临时改用「{fb.DisplayName}」。");
                        break;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex2) { AppLog.Warn($"TTS fallback '{fb.Provider}' failed: {ex2.Message}"); }
                }
            }

            if (path == null) throw new InvalidOperationException(firstError ?? "没有可用的语音合成引擎");
            await PlayAsync(path, cfg.Voice.Volume, token).ConfigureAwait(false);
        }
        finally
        {
            if (path != null)
            {
                try { File.Delete(path); } catch { }
            }
        }
    }

    public async Task PreviewAsync(AppConfig cfg, string provider, string voiceId, string text, CancellationToken ct = default)
    {
        var copy = cfg.Clone();
        copy.Voice.Provider = provider;
        switch (provider)
        {
            case "edge": copy.Voice.EdgeVoice = voiceId; break;
            case "sapi": copy.Voice.SapiVoice = voiceId; break;
            case "onecore": copy.Voice.OneCoreVoice = voiceId; break;
            case "openai": copy.Voice.OpenAiTtsVoice = voiceId; break;
        }
        await SpeakAsync(text, copy, ct).ConfigureAwait(false);
    }

    private IEnumerable<VoiceOption> GetLocalFallbacks(AppConfig cfg)
    {
        // 优先当前配置的同引擎其它声音以外的本地引擎：OneCore → SAPI
        var oneCore = GetOneCoreVoices();
        var sapi = GetSapiVoices();

        var chosenOne = oneCore.FirstOrDefault(v => v.Locale.StartsWith("zh", StringComparison.OrdinalIgnoreCase));
        if (chosenOne != null) yield return chosenOne;

        var chosenSapi = sapi.FirstOrDefault(v => v.Locale.StartsWith("zh", StringComparison.OrdinalIgnoreCase));
        if (chosenSapi != null) yield return chosenSapi;
    }

    private async Task<string> SynthesizeAsync(string provider, string voiceId, string text, AppConfig cfg, CancellationToken ct)
    {
        Directory.CreateDirectory(AppPaths.TempDir);
        switch (provider)
        {
            case "edge": return await SynthesizeEdgeAsync(voiceId, text, cfg, ct).ConfigureAwait(false);
            case "sapi": return await SynthesizeSapiAsync(voiceId, text, cfg, ct).ConfigureAwait(false);
            case "onecore": return await SynthesizeOneCoreAsync(voiceId, text, cfg, ct).ConfigureAwait(false);
            case "openai": return await SynthesizeOpenAiAsync(text, cfg, ct).ConfigureAwait(false);
            default: throw new InvalidOperationException("未知的语音服务商：" + provider);
        }
    }

    private async Task<string> SynthesizeEdgeAsync(string voiceId, string text, AppConfig cfg, CancellationToken ct)
    {
        var voice = string.IsNullOrWhiteSpace(voiceId) ? cfg.Voice.EdgeVoice : voiceId;
        Exception? last = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var ms = new MemoryStream();
                var gate = new object();
                var client = new EdgeTTSNet(null);
                int pct = (int)Math.Round((Math.Clamp(cfg.Voice.Speed, 0.5, 2.0) - 1.0) * 100);
                int pitchHz = (int)Math.Round(Math.Clamp(cfg.Voice.Pitch, -30, 30));
                var option = new TTSOption(voice, (pitchHz >= 0 ? "+" : "") + pitchHz + "Hz", (pct >= 0 ? "+" : "") + pct + "%", "+0%");
                await client.TTS(text, meta =>
                {
                    if (meta.Type == TTSMetadataType.Audio && meta.Data is { Length: > 0 })
                    {
                        lock (gate) ms.Write(meta.Data, 0, meta.Data.Length);
                    }
                }, option, ct).ConfigureAwait(false);

                if (ms.Length == 0) throw new InvalidOperationException("Edge TTS 没有返回音频");
                var path = Path.Combine(AppPaths.TempDir, $"tts_{Guid.NewGuid():N}.mp3");
                await File.WriteAllBytesAsync(path, ms.ToArray(), ct).ConfigureAwait(false);
                return path;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                last = ex;
                if (attempt == 0)
                {
                    try { await Task.Delay(650, ct).ConfigureAwait(false); } catch (OperationCanceledException) { throw; }
                }
            }
        }
        throw new InvalidOperationException("Edge 神经语音请求失败（可能网络不通或被限流）：" + last?.Message, last);
    }

    private Task<string> SynthesizeSapiAsync(string voiceId, string text, AppConfig cfg, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        var path = Path.Combine(AppPaths.TempDir, $"tts_{Guid.NewGuid():N}.wav");
        using var synth = new SapiSpeechSynthesizer();
        if (!string.IsNullOrWhiteSpace(voiceId))
        {
            try { synth.SelectVoice(voiceId); }
            catch (Exception ex) { AppLog.Warn("SAPI SelectVoice failed: " + ex.Message); }
        }
        synth.Rate = Math.Clamp((int)Math.Round((cfg.Voice.Speed - 1.0) * 10), -10, 10);
        synth.Volume = 100;
        synth.SetOutputToWaveFile(path);
        synth.Speak(text);
        synth.SetOutputToNull();
        if (!File.Exists(path) || new FileInfo(path).Length < 100) throw new InvalidOperationException("SAPI 合成失败");
        return path;
    }, ct);

    private async Task<string> SynthesizeOneCoreAsync(string voiceId, string text, AppConfig cfg, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // WinRT 语音合成放在 UI 线程（STA）执行
        var bytes = await _dispatcher.InvokeAsync(async () =>
        {
            var synth = new WinRtSpeechSynthesizer();
            var all = WinRtSpeechSynthesizer.AllVoices;
            Windows.Media.SpeechSynthesis.VoiceInformation? voice = null;
            if (!string.IsNullOrWhiteSpace(voiceId))
                voice = all.FirstOrDefault(v => string.Equals(v.Id, voiceId, StringComparison.OrdinalIgnoreCase));
            voice ??= all.FirstOrDefault(v => v.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) ?? all.FirstOrDefault();
            if (voice != null) synth.Voice = voice;
            synth.Options.SpeakingRate = Math.Clamp(cfg.Voice.Speed, 0.5, 2.0);
            var stream = await synth.SynthesizeTextToStreamAsync(text);
            var reader = new WinRtDataReader(stream.GetInputStreamAt(0));
            await reader.LoadAsync((uint)stream.Size);
            var buffer = new byte[(int)stream.Size];
            reader.ReadBytes(buffer);
            return buffer;
        }).Task.Unwrap().ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        if (bytes.Length < 100) throw new InvalidOperationException("OneCore 合成失败");
        var path = Path.Combine(AppPaths.TempDir, $"tts_{Guid.NewGuid():N}.wav");
        await File.WriteAllBytesAsync(path, bytes, ct).ConfigureAwait(false);
        return path;
    }

    private async Task<string> SynthesizeOpenAiAsync(string text, AppConfig cfg, CancellationToken ct)
    {
        var audio = await _llm.SynthesizeSpeechAsync(cfg.Model, cfg.Voice, text, ct).ConfigureAwait(false);
        var ext = audio.ContentType.Contains("wav", StringComparison.OrdinalIgnoreCase) ? "wav"
            : audio.ContentType.Contains("ogg", StringComparison.OrdinalIgnoreCase) ? "ogg" : "mp3";
        var path = Path.Combine(AppPaths.TempDir, $"tts_{Guid.NewGuid():N}.{ext}");
        await File.WriteAllBytesAsync(path, audio.Data, ct).ConfigureAwait(false);
        return path;
    }

    private async Task PlayAsync(string path, int volume, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler ended = null!;
        EventHandler<ExceptionEventArgs> failed = null!;

        await _dispatcher.InvokeAsync(() =>
        {
            try
            {
                StopPlayerCore();
                _playTcs = tcs;
                ended = (_, _) => { if (ReferenceEquals(_playTcs, tcs)) tcs.TrySetResult(true); };
                failed = (_, e) => { if (ReferenceEquals(_playTcs, tcs)) tcs.TrySetException(e.ErrorException ?? new InvalidOperationException("音频播放失败")); };
                _player.MediaEnded += ended;
                _player.MediaFailed += failed;
                _player.Open(new Uri(path, UriKind.Absolute));
                _player.Volume = Math.Clamp(volume, 0, 100) / 100.0;
                _player.Play();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        using var reg = ct.Register(() =>
        {
            _dispatcher.BeginInvoke(new Action(() =>
            {
                if (ReferenceEquals(_playTcs, tcs))
                {
                    StopPlayerCore();
                    tcs.TrySetCanceled();
                }
            }));
        });

        try
        {
            await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            await _dispatcher.InvokeAsync(() =>
            {
                try { _player.MediaEnded -= ended; _player.MediaFailed -= failed; } catch { }
                if (ReferenceEquals(_playTcs, tcs)) StopPlayerCore();
            }).Task.ConfigureAwait(false);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            try { _currentCts?.Cancel(); } catch { }
        }
        if (_dispatcher.CheckAccess()) StopPlayerCore();
        else _dispatcher.BeginInvoke(new Action(StopPlayerCore));
    }

    private void StopPlayerCore()
    {
        var tcs = _playTcs;
        _playTcs = null;
        try { _player.Stop(); _player.Close(); } catch { }
        tcs?.TrySetCanceled();
    }

    public void Dispose()
    {
        Stop();
        try
        {
            if (_dispatcher.CheckAccess()) { _player.Close(); }
            else _dispatcher.Invoke(() => _player.Close());
        }
        catch { }
    }
}