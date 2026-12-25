using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AuraAssistant.Core;

namespace AuraAssistant.Services;

public sealed class LocalActionResult
{
    public bool Ok { get; init; } = true;
    public string Speak { get; init; } = "";
    public string Detail { get; init; } = "";
}

/// <summary>执行本地多意图路由产生的动作，并返回要朗读的确认语。</summary>
public sealed class LocalActionRunner
{
    private readonly Func<AppConfig> _getConfig;
    private readonly LlmClient _llm;
    private readonly TtsService _tts;
    private readonly ScreenCaptureService _screen;
    private readonly Action _saveConfig;
    private readonly Action _clearHistory;
    private Action _openSettings;
    private readonly Action _stopSpeaking;
    private readonly Func<MemoryState> _getMemory;
    private readonly Action _saveMemory;
    private readonly Action? _onConfigChanged;
    private Func<string, string>? _moveIsland;

    public LocalActionRunner(
        Func<AppConfig> getConfig,
        LlmClient llm,
        TtsService tts,
        ScreenCaptureService screen,
        Action saveConfig,
        Action clearHistory,
        Action openSettings,
        Action stopSpeaking,
        Func<MemoryState> getMemory,
        Action saveMemory,
        Action? onConfigChanged = null)
    {
        _getConfig = getConfig;
        _llm = llm;
        _tts = tts;
        _screen = screen;
        _saveConfig = saveConfig;
        _clearHistory = clearHistory;
        _openSettings = openSettings;
        _stopSpeaking = stopSpeaking;
        _getMemory = getMemory;
        _saveMemory = saveMemory;
        _onConfigChanged = onConfigChanged;
    }

    public void SetOpenSettings(Action openSettings) => _openSettings = openSettings;
    public void SetIslandMover(Func<string, string> moveIsland) => _moveIsland = moveIsland;

    public async Task<LocalActionResult> ExecuteAsync(LocalAction action, CancellationToken ct)
    {
        var cfg = _getConfig();
        try
        {
            switch (action.Kind)
            {
                case ActionKinds.StopSpeaking:
                    _stopSpeaking();
                    return Speak("好。");

                case ActionKinds.ClearHistory:
                    _clearHistory();
                    return Speak("好的，已经清空对话记忆。");

                case ActionKinds.Remember:
                {
                    var fact = action.Arg("text").Trim();
                    if (fact.Length == 0) return Fail("要记什么呢？可以说“记住我喜欢喝拿铁”。");
                    var memory = _getMemory();
                    if (memory.Facts.Any(f => string.Equals(f, fact, StringComparison.OrdinalIgnoreCase)))
                        return Speak($"这个我已经记得啦：{fact}。");
                    memory.Facts.Add(fact);
                    if (memory.Facts.Count > 40) memory.Facts = memory.Facts.Skip(memory.Facts.Count - 40).ToList();
                    memory.LastUpdated = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                    _saveMemory();
                    AppLog.Info("Remembered fact: " + fact);
                    return Speak($"嗯，我记住了：{fact}。");
                }

                case ActionKinds.ForgetMemory:
                {
                    var memory = _getMemory();
                    memory.Facts.Clear();
                    memory.RecentTopics.Clear();
                    memory.Summary = string.Empty;
                    memory.LastUpdated = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                    _saveMemory();
                    _clearHistory();
                    return Speak("好，关于你的记忆和聊天记录都清空了。不过我们认识多久，我还是记得的。");
                }

                case ActionKinds.SetMode:
                {
                    var mode = action.Arg("mode", "normal");
                    if (mode is not ("normal" or "scenario" or "game")) mode = "normal";
                    cfg.Conversation.Mode = mode;
                    _saveConfig();
                    _onConfigChanged?.Invoke();
                    AppLog.Info("Conversation mode -> " + mode);
                    return Speak(mode switch
                    {
                        "scenario" => "好呀，情景对话模式。你可以一直往下说，不用再叫我了。",
                        "game" => "游戏模式开启。不用叫我，直接说话就行；想退出就说退出游戏模式。",
                        _ => "好的，回到普通模式。"
                    });
                }

                case ActionKinds.OpenSettings:
                    _openSettings();
                    return Speak("好的，设置窗口打开啦。");

                case ActionKinds.SwitchVoice:
                {
                    var target = action.Arg("target", "下一个");
                    var voice = await _tts.ResolveTargetAsync(target, cfg, ct).ConfigureAwait(false);
                    if (voice == null)
                        return Fail($"没有找到叫「{target}」的声音。你可以说：换成晓晓、换成云希、换个男声、换个女声。");
                    TtsService.ApplyVoiceToConfig(cfg.Voice, voice);
                    _saveConfig();
                    AppLog.Info($"Voice switched to {voice.Provider}:{voice.Id}");
                    return Speak($"已切换到{voice.DisplayName}的声音。");
                }

                case ActionKinds.SpeedDelta:
                {
                    var delta = double.TryParse(action.Arg("delta"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0.15;
                    cfg.Voice.Speed = Math.Round(Math.Clamp(cfg.Voice.Speed + delta, 0.5, 2.0), 2);
                    _saveConfig();
                    return Speak($"语速已调到 {cfg.Voice.Speed:0.0#} 倍。");
                }

                case ActionKinds.SpeedSet:
                {
                    var v = double.TryParse(action.Arg("value"), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : 1.0;
                    cfg.Voice.Speed = Math.Round(Math.Clamp(v, 0.5, 2.0), 2);
                    _saveConfig();
                    return Speak($"语速已调到 {cfg.Voice.Speed:0.0#} 倍。");
                }

                case ActionKinds.VolumeSet:
                {
                    int level = int.TryParse(action.Arg("level"), out var l) ? l : 50;
                    var (_, _, msg) = SystemControls.SetVolume(level, null, null);
                    return Speak(msg);
                }

                case ActionKinds.VolumeDelta:
                {
                    int delta = int.TryParse(action.Arg("delta"), out var d) ? d : 10;
                    var (_, _, msg) = SystemControls.SetVolume(null, delta, null);
                    return Speak(msg);
                }

                case ActionKinds.VolumeMute:
                {
                    bool mute = action.Arg("mute", "true") != "false";
                    var (_, _, msg) = SystemControls.SetVolume(null, null, mute);
                    return Speak(msg);
                }

                case ActionKinds.Media:
                {
                    var act = action.Arg("action", "play_pause");
                    SystemControls.SendMediaKey(act);
                    var text = act switch
                    {
                        "next" => "好的，下一首。",
                        "previous" => "好的，上一首。",
                        "pause" => "已暂停。",
                        "stop" => "已停止播放。",
                        "play" => "好的，继续播放。",
                        _ => "好的。"
                    };
                    return Speak(text);
                }

                case ActionKinds.SearchWeb:
                {
                    var engine = action.Arg("engine", "baidu");
                    var query = action.Arg("query");
                    var url = engine == "bing"
                        ? "https://www.bing.com/search?q=" + Uri.EscapeDataString(query)
                        : "https://www.baidu.com/s?wd=" + Uri.EscapeDataString(query);
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                    return Speak($"好的，帮你搜一下{query}。");
                }

                case ActionKinds.OpenUrl:
                {
                    var url = action.Arg("url");
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                        return Fail("这个网址看起来不太对：" + url);
                    Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                    var label = action.Arg("label");
                    return Speak(label.Length > 0 ? $"已打开{label}。" : "已打开网页。");
                }

                case ActionKinds.OpenApp:
                {
                    var app = action.Arg("app");
                    var r = AppLauncher.Open(app, cfg.CustomApps);
                    return new LocalActionResult { Ok = r.Ok, Speak = r.Message, Detail = r.Message };
                }

                case ActionKinds.CloseApp:
                {
                    var app = action.Arg("app");
                    var r = AppLauncher.Close(app);
                    return new LocalActionResult { Ok = r.Ok, Speak = r.Message, Detail = r.Message };
                }

                case ActionKinds.SpeakText:
                    return Speak(action.Arg("text"));

                case ActionKinds.GetTime:
                {
                    var now = DateTime.Now;
                    var culture = CultureInfo.GetCultureInfo("zh-CN");
                    var weekday = culture.DateTimeFormat.GetDayName(now.DayOfWeek);
                    return Speak($"现在是 {now:yyyy年M月d日} {weekday} {now:HH:mm}。");
                }

                case ActionKinds.ClipboardGet:
                {
                    var text = SystemControls.GetClipboardText();
                    if (text.Length == 0) return Speak("剪贴板里没有文字。");
                    var shown = text.Length > 150 ? text[..150] + "……等" : text;
                    return Speak("剪贴板里是：" + shown);
                }

                case ActionKinds.ClipboardSet:
                {
                    var text = action.Arg("text");
                    bool ok = SystemControls.SetClipboardText(text);
                    return ok ? Speak("好的，已经复制到剪贴板。") : Fail("写入剪贴板失败。");
                }

                case ActionKinds.Screenshot:
                {
                    var shot = _screen.Capture();
                    bool copied = SystemControls.SetClipboardImage(shot.Path);
                    return Speak(copied ? "已截图，并复制到剪贴板啦。" : $"已截图并保存到 {shot.Path}。");
                }

                case ActionKinds.ScreenDescribe:
                {
                    if (!cfg.Model.IsConfigured)
                        return Fail("读屏需要在设置里配置支持视觉的大模型接口，配好之后我就能帮你看屏幕啦。");
                    var question = action.Arg("question", "请描述当前屏幕内容");
                    var shot = _screen.Capture();
                    var prompt =
                        "你是一个 Windows 屏幕理解助手。请看这张主屏幕截图，用简洁、口语化的中文回答用户的问题。\n" +
                        "用户问题：" + question + "\n" +
                        "如果涉及按钮/控件的位置，请补充 0-1000 归一化坐标（左上角 0,0，右下角 1000,1000）。回答控制在 120 字以内。";
                    var text = await _llm.DescribeImageAsync(cfg.Model, prompt, shot.DataUrl, ct).ConfigureAwait(false);
                    var spoken = text.Length > 300 ? text[..300] + "……" : text;
                    return new LocalActionResult { Ok = true, Speak = spoken, Detail = text };
                }

                case ActionKinds.Lock:
                {
                    await Task.Delay(150, ct).ConfigureAwait(false);
                    Win32.LockWorkStation();
                    return new LocalActionResult { Ok = true, Speak = "", Detail = "locked" };
                }

                case ActionKinds.ShowDesktop:
                {
                    Win32.SendHotkey("win+d");
                    return Speak("好的，已显示桌面。");
                }

                case ActionKinds.Help:
                    return Speak(AssistantPrompts.HelpText);

                case ActionKinds.MoveIsland:
                {
                    if (_moveIsland == null) return Fail("灵动岛窗口还没有准备好，暂时移不了。");
                    string slot = action.Arg("slot", "top-center");
                    string msg = _moveIsland(slot);
                    return Speak(string.IsNullOrWhiteSpace(msg) ? "好的，已经移动灵动岛。" : msg);
                }

                case ActionKinds.Greeting:
                    return Speak("我在，有什么可以帮你？");

                default:
                    return Fail("这个指令我还不会执行。");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Error("Local action failed: " + action.Kind, ex);
            return Fail(ex.Message);
        }
    }

    private static LocalActionResult Speak(string text) => new() { Ok = true, Speak = text, Detail = text };
    private static LocalActionResult Fail(string text) => new() { Ok = false, Speak = text, Detail = text };
}