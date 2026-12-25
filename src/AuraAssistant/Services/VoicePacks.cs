using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AuraAssistant.Core;

namespace AuraAssistant.Services;

/// <summary>一套可保存 / 分享的音色配置（引擎 + 音色 + 语速 + 音调 + 音量）。</summary>
public sealed class VoicePack
{
    public string Name { get; set; } = "";
    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? "未命名语音包" : Name;
    public string Provider { get; set; } = "edge";
    public string VoiceId { get; set; } = "";
    public double Speed { get; set; } = 1.0;
    public double Pitch { get; set; } = 0;
    public int Volume { get; set; } = 100;
    public string Description { get; set; } = "";
    [JsonIgnore] public bool BuiltIn { get; set; }

    [JsonIgnore]
    public string Summary
    {
        get
        {
            var sb = new StringBuilder();
            sb.Append(Provider == "edge" ? "Edge" : TtsService.ProviderDisplayName(Provider));
            sb.Append(" · ").Append(VoiceId);
            sb.Append(" · 语速 ").Append(Speed.ToString("0.0#")).Append("x");
            if (Math.Abs(Pitch) > 0.01) sb.Append(" · 音调 ").Append(Pitch > 0 ? "+" : "").Append(Pitch.ToString("0.#")).Append("Hz");
            return sb.ToString();
        }
    }
}

public static class VoicePackStore
{
    private static readonly VoicePack[] BuiltIn =
    {
        new() { Name = "活泼晓伊（默认）", Provider = "edge", VoiceId = "zh-CN-XiaoyiNeural", Speed = 1.0, Pitch = 0, Volume = 100, Description = "清亮活泼的少女音，日常陪伴默认音色", BuiltIn = true },
        new() { Name = "温柔晓晓", Provider = "edge", VoiceId = "zh-CN-XiaoxiaoNeural", Speed = 0.95, Pitch = -2, Volume = 100, Description = "温柔自然，适合闲聊和哄睡", BuiltIn = true },
        new() { Name = "元气少女", Provider = "edge", VoiceId = "zh-CN-XiaoxiaoNeural", Speed = 1.18, Pitch = 6, Volume = 100, Description = "语速轻快、音调略高，元气满满", BuiltIn = true },
        new() { Name = "傲娇少女", Provider = "edge", VoiceId = "zh-CN-XiaoyiNeural", Speed = 1.08, Pitch = 8, Volume = 100, Description = "语速略快、音调偏高，搭配傲娇人格", BuiltIn = true },
        new() { Name = "清冷御姐", Provider = "edge", VoiceId = "zh-CN-XiaoxiaoNeural", Speed = 0.88, Pitch = -8, Volume = 100, Description = "慢一点、低一点的冷静声线，适合冷淡人格", BuiltIn = true },
        new() { Name = "阳光少年云希", Provider = "edge", VoiceId = "zh-CN-YunxiNeural", Speed = 1.0, Pitch = 2, Volume = 100, Description = "清爽阳光的年轻男声", BuiltIn = true },
        new() { Name = "低沉云健", Provider = "edge", VoiceId = "zh-CN-YunjianNeural", Speed = 0.92, Pitch = -4, Volume = 100, Description = "低沉沉稳，适合讲新闻和故事", BuiltIn = true },
        new() { Name = "东北话晓北", Provider = "edge", VoiceId = "zh-CN-liaoning-XiaobeiNeural", Speed = 1.0, Pitch = 0, Volume = 100, Description = "自带喜剧感的东北话", BuiltIn = true },
        new() { Name = "陕西话晓妮", Provider = "edge", VoiceId = "zh-CN-shaanxi-XiaoniNeural", Speed = 1.0, Pitch = 0, Volume = 100, Description = "接地气的陕西话", BuiltIn = true },
        new() { Name = "粤语晓佳", Provider = "edge", VoiceId = "zh-HK-HiuGaaiNeural", Speed = 1.0, Pitch = 0, Volume = 100, Description = "温柔粤语女声", BuiltIn = true }
    };

    private static readonly JsonSerializerOptions JsonOpts = new(ConfigStore.JsonOptions) { WriteIndented = true };

    public static List<VoicePack> LoadUserPacks()
    {
        try
        {
            if (!File.Exists(AppPaths.VoicePacksFile)) return new List<VoicePack>();
            var json = File.ReadAllText(AppPaths.VoicePacksFile, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<VoicePack>>(json, JsonOpts) ?? new List<VoicePack>();
            foreach (var p in list) p.BuiltIn = false;
            return list.Where(p => !string.IsNullOrWhiteSpace(p.Name)).ToList();
        }
        catch
        {
            return new List<VoicePack>();
        }
    }

    public static void SaveUserPacks(IEnumerable<VoicePack> userPacks)
    {
        var list = userPacks.Where(p => !p.BuiltIn).ToList();
        var json = JsonSerializer.Serialize(list, JsonOpts);
        var tmp = AppPaths.VoicePacksFile + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, AppPaths.VoicePacksFile, overwrite: true);
    }

    public static List<VoicePack> All() => BuiltIn.Concat(LoadUserPacks()).ToList();

    public static VoicePack FromConfig(VoiceConfig v, string name, string description)
    {
        return new VoicePack
        {
            Name = name.Trim(),
            Provider = v.Provider,
            VoiceId = TtsService.CurrentVoiceId(v),
            Speed = v.Speed,
            Pitch = v.Pitch,
            Volume = v.Volume,
            Description = description.Trim(),
            BuiltIn = false
        };
    }

    public static void Apply(VoicePack pack, VoiceConfig v)
    {
        v.Provider = pack.Provider is "edge" or "sapi" or "onecore" or "openai" ? pack.Provider : "edge";
        switch (v.Provider)
        {
            case "edge": v.EdgeVoice = pack.VoiceId; break;
            case "sapi": v.SapiVoice = pack.VoiceId; break;
            case "onecore": v.OneCoreVoice = pack.VoiceId; break;
            case "openai": v.OpenAiTtsVoice = pack.VoiceId; break;
        }
        v.Speed = Math.Clamp(pack.Speed, 0.5, 2.0);
        v.Pitch = Math.Clamp(pack.Pitch, -30, 30);
        v.Volume = Math.Clamp(pack.Volume, 0, 100);
    }

    public static void Export(VoicePack pack, string path)
    {
        var copy = new VoicePack
        {
            Name = pack.Name, Provider = pack.Provider, VoiceId = pack.VoiceId,
            Speed = pack.Speed, Pitch = pack.Pitch, Volume = pack.Volume, Description = pack.Description
        };
        File.WriteAllText(path, JsonSerializer.Serialize(copy, JsonOpts), new UTF8Encoding(false));
    }

    public static VoicePack Import(string path)
    {
        var json = File.ReadAllText(path, Encoding.UTF8);
        var pack = JsonSerializer.Deserialize<VoicePack>(json, JsonOpts) ?? throw new InvalidOperationException("语音包文件内容无效");
        pack.BuiltIn = false;
        if (string.IsNullOrWhiteSpace(pack.Name)) pack.Name = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(pack.VoiceId)) throw new InvalidOperationException("语音包缺少 VoiceId");
        pack.Provider = pack.Provider is "edge" or "sapi" or "onecore" or "openai" ? pack.Provider : "edge";
        pack.Speed = Math.Clamp(pack.Speed, 0.5, 2.0);
        pack.Pitch = Math.Clamp(pack.Pitch, -30, 30);
        pack.Volume = Math.Clamp(pack.Volume, 0, 100);
        return pack;
    }
}