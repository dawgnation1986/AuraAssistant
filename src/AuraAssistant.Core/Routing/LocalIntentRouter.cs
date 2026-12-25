using System.Text;
using System.Text.RegularExpressions;

namespace AuraAssistant.Core;

public static class ActionKinds
{
    public const string StopSpeaking = "stop_speaking";
    public const string ClearHistory = "clear_history";
    public const string Remember = "remember";
    public const string ForgetMemory = "forget_memory";
    public const string SetMode = "set_mode";
    public const string OpenSettings = "open_settings";
    public const string MoveIsland = "move_island";
    public const string SwitchVoice = "switch_voice";
    public const string SpeedSet = "speed_set";
    public const string SpeedDelta = "speed_delta";
    public const string ScreenDescribe = "screen_describe";
    public const string GetTime = "get_time";
    public const string ClipboardGet = "clipboard_get";
    public const string ClipboardSet = "clipboard_set";
    public const string Screenshot = "screenshot";
    public const string Lock = "lock";
    public const string ShowDesktop = "show_desktop";
    public const string Help = "help";
    public const string Greeting = "greeting";
    public const string VolumeSet = "volume_set";
    public const string VolumeDelta = "volume_delta";
    public const string VolumeMute = "volume_mute";
    public const string Media = "media";
    public const string SearchWeb = "search_web";
    public const string OpenUrl = "open_url";
    public const string OpenApp = "open_app";
    public const string CloseApp = "close_app";
    public const string SpeakText = "speak_text";
}

public sealed record LocalAction(string Kind, Dictionary<string, string>? Args = null)
{
    public string Arg(string key, string fallback = "") =>
        Args != null && Args.TryGetValue(key, out var v) ? v : fallback;
}

public sealed class LocalParseResult
{
    public List<LocalAction> Actions { get; } = new();
    public List<string> Unmatched { get; } = new();
    public bool IsComplete => Actions.Count > 0 && Unmatched.Count == 0;
    public bool HasAny => Actions.Count > 0 || Unmatched.Count > 0;
}

/// <summary>
/// 零延迟本地多意图路由：把一句话拆成多个子句并逐一匹配规律明确的电脑操作。
/// 全部命中时无需模型即可执行；只要有一句没听懂，就交给大模型 tool calling 整体处理。
/// </summary>
public static class LocalIntentRouter
{
    private const RegexOptions Opt = RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // 多意图拆分：标点和中文连接词；"再" 只在后面跟动词时拆分，避免误伤普通词。
    private static readonly Regex SplitRx = new(
        @"(?:[，,。；;！!？?\n]+|然后|接着|紧接着|随后|之后再|并且|同时|顺便|另外|还有|以及|再(?=帮我|把|将|打开|关闭|关掉|关一下|调|放|暂停|切|换|截|锁|看|读|说|来|给|开|静|播|设|退|最小|保存|显示|回到|复制))",
        Opt);

    private static readonly Regex LeadingNoise = new(
        @"^(?:好吧|那|嗯+|然后|接着|并且|同时|顺便|另外|还有|再|请|麻烦你|麻烦|帮我|帮忙|给我|你帮我|能不能|可以帮我|可以|小豆同学|小豆|你好小豆)[，,\s]*",
        Opt);

    private static readonly Regex TrailingNoise = new(
        @"(?:[吧呀啊哦啦嘛哈]|好吗|行吗|可以吗|谢谢|一下吧|一下)+$",
        Opt);

    private static readonly Regex WakePrefix = new(
        @"^(?:小豆同学|你好小豆|小豆|小爱同学|小艺小艺)[，,。！!？?\s~～]*",
        Opt);

    private static readonly Regex QuestionWords = new(
        @"怎么|如何|为什么|为啥|什么是|是什么|能不能教|教我|咋办|怎么办|啥意思|什么意思",
        Opt);

    private static readonly Dictionary<string, string> KnownSites = new(StringComparer.OrdinalIgnoreCase)
    {
        ["百度"] = "https://www.baidu.com",
        ["必应"] = "https://www.bing.com",
        ["bing"] = "https://www.bing.com",
        ["哔哩哔哩"] = "https://www.bilibili.com",
        ["bilibili"] = "https://www.bilibili.com",
        ["b站"] = "https://www.bilibili.com",
        ["淘宝"] = "https://www.taobao.com",
        ["天猫"] = "https://www.tmall.com",
        ["京东"] = "https://www.jd.com",
        ["抖音"] = "https://www.douyin.com",
        ["知乎"] = "https://www.zhihu.com",
        ["微博"] = "https://weibo.com",
        ["github"] = "https://github.com",
        ["小红书"] = "https://www.xiaohongshu.com",
        ["豆瓣"] = "https://www.douban.com",
        ["腾讯视频"] = "https://v.qq.com",
        ["爱奇艺"] = "https://www.iqiyi.com",
        ["优酷"] = "https://www.youku.com",
        ["芒果tv"] = "https://www.mgtv.com",
        ["qq邮箱"] = "https://mail.qq.com",
        ["网易邮箱"] = "https://mail.163.com"
    };

    private static readonly string[] VoiceNames = { "晓晓", "晓伊", "云希", "云健", "云扬", "云夏", "晓北", "晓妮" };

    public static LocalParseResult Parse(string? raw)
    {
        var result = new LocalParseResult();
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0) return result;

        // 去掉开头的唤醒词（唤醒后转写可能仍带上它）
        text = WakePrefix.Replace(text, string.Empty).Trim();
        if (text.Length == 0) return result;

        foreach (var rawSeg in SplitRx.Split(text))
        {
            var seg = CleanSegment(rawSeg);
            if (seg.Length == 0) continue;
            if (!ParseSegment(seg, result.Actions))
                result.Unmatched.Add(seg);
        }
        return result;
    }

    public static string CleanSegment(string seg)
    {
        seg = (seg ?? string.Empty).Trim();
        for (int i = 0; i < 3; i++)
        {
            var next = LeadingNoise.Replace(seg, string.Empty).Trim();
            if (next == seg) break;
            seg = next;
        }
        for (int i = 0; i < 3; i++)
        {
            var next = TrailingNoise.Replace(seg, string.Empty).Trim();
            if (next == seg || next.Length == 0) break;
            seg = next;
        }
        return seg.Trim().Trim('：', ':').Trim();
    }

    private static bool ParseSegment(string seg, List<LocalAction> actions)
    {
        bool isQuestion = QuestionWords.IsMatch(seg);

        // ---------- 在任何“问题句”判断之前就能确定的高置信规则 ----------
        if (Regex.IsMatch(seg, @"^(?:闭嘴|别说了|不要说了|停止说话|停止朗读|别念了|别吵了|安静|安静一点)$", Opt) || seg.Contains("别说了"))
        {
            actions.Add(new LocalAction(ActionKinds.StopSpeaking));
            return true;
        }

        // ---------- 长期记忆：让我记住 / 清空记忆 ----------
        var remember = Regex.Match(seg, @"^(?:请)?(?:你)?(?:帮我)?(?:一定要|要)?(?:记住|记一下|记下来|记下)[：:，,\s]*(.+)$", Opt);
        if (remember.Success && !isQuestion && remember.Groups[1].Value.Trim().Length > 0)
        {
            var fact = remember.Groups[1].Value.Trim().Trim('。', '！', '!', '，', ',');
            if (fact.Length > 0)
            {
                actions.Add(new LocalAction(ActionKinds.Remember) { Args = new() { ["text"] = fact } });
                return true;
            }
        }
        if (Regex.IsMatch(seg, @"^(?:请)?(?:你)?(?:帮我)?(?:清空|清除|清掉|删除|重置|忘掉|忘记)(?:一下)?(?:关于我的|你的)?(?:所有|全部)?(?:长期)?记忆(?:吧|一下)?$", Opt)
            || Regex.IsMatch(seg, @"^(?:请)?(?:你)?(?:忘掉|忘记|删掉|删除)(?:关于我的|有关我的)(?:一切|所有事|所有事情|事情|事|信息)$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.ForgetMemory));
            return true;
        }

        if (Regex.IsMatch(seg, @"(?:清空|清除|忘掉|忘记|重置|删掉)(?:一下)?(?:对话|历史记录|历史|聊天记录|上下文)", Opt)
            || Regex.IsMatch(seg, @"^(?:忘记之前(?:说的|的话|的内容)|重新开始对话|清空上下文)$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.ClearHistory));
            return true;
        }

        if (Regex.IsMatch(seg, @"^(?:打开|进入)?(?:小豆的?|助手的?)?(?:助手设置|小豆设置|设置助手|设置面板|设置窗口|设置页面)$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.OpenSettings));
            return true;
        }

        if (TryParseIslandMove(seg, actions)) return true;

        // ---------- 声音切换 / 语速 ----------
        if (TryParseVoiceSwitch(seg, actions)) return true;
        if (TryParseSpeed(seg, actions)) return true;

        // ---------- 读屏 / 时间 / 剪贴板 / 截图 / 锁屏 / 桌面 / 帮助 ----------
        if (Regex.IsMatch(seg, @"^(?:帮我|请|给我)?(?:看看|看一下|看下|瞧瞧|识别一下|识别|读一下|读读|读屏|分析一下|分析)(?:我的|当前|现在的|这个)?(?:屏幕|桌面|画面)(.*)$", Opt)
            || Regex.IsMatch(seg, @"^(?:我的|当前|现在)?屏幕上(?:写(?:了|的)?(?:什么|啥)|是什么|有什么|显示的是什么|的内容是什么|显示啥)?$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.ScreenDescribe) { Args = new() { ["question"] = seg } });
            return true;
        }

        if (Regex.IsMatch(seg, @"^(?:今天|今日|现在|当前)?(?:是)?(?:什么时间|什么时候|几点(?:了|钟)?|什么日期|几号|星期几|周几|几月几号|几月几日|日期|几月几号几点)$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.GetTime));
            return true;
        }

        if (seg.Contains("剪贴板") && !seg.Contains("复制到") && !seg.Contains("放到") && !seg.Contains("放入")
            && Regex.IsMatch(seg, @"(什么|啥|内容|读一下|看看|看一下|是什么|有啥)", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.ClipboardGet));
            return true;
        }

        if (Regex.IsMatch(seg, @"^(?:帮我|请|给我)?(?:截个屏|截个图|截屏|截图|屏幕截图|保存截图|全屏截图|保存屏幕)(?:一下|吧|保存)?$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.Screenshot));
            return true;
        }

        if (Regex.IsMatch(seg, @"^(?:帮我|请|给我)?(?:锁屏|锁一下屏|锁定电脑|锁定屏幕|锁定|锁电脑)(?:一下|吧)?$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.Lock));
            return true;
        }

        if (Regex.IsMatch(seg, @"^(?:帮我|请|给我)?(?:显示桌面|回到桌面|返回桌面|最小化所有窗口|把所有窗口最小化|最小化全部窗口)(?:一下|吧)?$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.ShowDesktop));
            return true;
        }

        if (Regex.IsMatch(seg, @"^(?:帮助|使用帮助|你能做什么|你会什么|你都会什么|你有什么功能|有什么功能|怎么用|使用说明)$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.Help));
            return true;
        }

        if (Regex.IsMatch(seg, @"^(?:你好|你好呀|在吗|在不在|嗨|哈喽|hello|hi|早上好|晚上好|下午好|中午好)$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.Greeting));
            return true;
        }

        // ---------- 对话模式：普通 / 情景对话 / 游戏模式 ----------
        if (TryParseMode(seg, actions)) return true;

        // 疑问句不猜操作，交给大模型
        if (isQuestion) return false;

        // ---------- 音量 ----------
        if (Regex.IsMatch(seg, @"^(?:取消静音|解除静音|恢复声音|打开声音|开启声音|恢复音量|退出静音)$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.VolumeMute) { Args = new() { ["mute"] = "false" } });
            return true;
        }
        if (Regex.IsMatch(seg, @"^(?:帮我|请)?(?:把)?(?:电脑|系统|声音|音量)?(?:设置为|设为|调成|调为)?(?:静音)(?:一下|掉|吧)?$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.VolumeMute) { Args = new() { ["mute"] = "true" } });
            return true;
        }
        if (Regex.IsMatch(seg, @"(?:音量|声音).*(?:最大|拉满|调到最大|调最大|调到最高|最高|全开)", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.VolumeSet) { Args = new() { ["level"] = "100" } });
            return true;
        }
        if (Regex.IsMatch(seg, @"(?:音量|声音).*(?:最小|调到最小|调最小|调到最低|最低)", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.VolumeSet) { Args = new() { ["level"] = "0" } });
            return true;
        }
        var volSet = Regex.Match(seg,
            @"^(?:请|帮我)?(?:把|将)?(?:电脑|系统)?(?:的)?(?:音量|声音)(?:调到|调成|调为|调至|设为|设置成|设置为|设成|改到|改成|改成为|到|为|成|=)?(?:百分之)?\s*([0-9０-９零〇一二两三四五六七八九十百]+)\s*(?:%|％)?$",
            Opt);
        if (volSet.Success && TryParseNumber(volSet.Groups[1].Value, out var level))
        {
            actions.Add(new LocalAction(ActionKinds.VolumeSet) { Args = new() { ["level"] = Math.Clamp(level, 0, 100).ToString() } });
            return true;
        }
        if (Regex.IsMatch(seg, @"^(?:大点声|大声点|大声一点|声音大点|声音大一点|声音大一些|大一点声|大点声音|声音大点声|调大一点声音|调大点声音)$", Opt)
            || (seg.Contains("音量") || seg.Contains("声音")) && Regex.IsMatch(seg, @"(调大|调高|增大|加大|提高|大一点|大点|大一些|放大|加一点|加一点音量)", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.VolumeDelta) { Args = new() { ["delta"] = "10" } });
            return true;
        }
        if (Regex.IsMatch(seg, @"^(?:小点声|小声点|小声一点|轻点声|声音小点|声音小一点|声音小一些|小一点声|调小一点声音|调小点声音)$", Opt)
            || (seg.Contains("音量") || seg.Contains("声音")) && Regex.IsMatch(seg, @"(调小|调低|减小|降低|小一点|小点|小一些|放小|降一点)", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.VolumeDelta) { Args = new() { ["delta"] = "-10" } });
            return true;
        }

        // ---------- 媒体播放 ----------
        if (Regex.IsMatch(seg, @"^(?:帮我|请|给我)?(?:播放|切到|切换到)?(?:下一首|下一曲|下首歌|下首|切歌|换首歌|换一首|上一首|上一曲|上首歌)(?:吧)?$", Opt))
        {
            var act = seg.Contains("上一") || seg.Contains("上首") ? "previous" : "next";
            actions.Add(new LocalAction(ActionKinds.Media) { Args = new() { ["action"] = act } });
            return true;
        }
        if (Regex.IsMatch(seg, @"^(?:播放/暂停|播放暂停|暂停播放|切换播放|暂停一下|暂停音乐|暂停播放|暂停|停止播放音乐|停止播放|停止音乐|关掉音乐|继续播放|恢复播放|开始播放|播放音乐|继续|播放)(?:一下|吧)?$", Opt))
        {
            var action = seg switch
            {
                var s when s.StartsWith("暂停") => "pause",
                var s when s.StartsWith("停止") || s.StartsWith("关掉") => "stop",
                var s when s.Contains("切换") || s.Contains("/") => "play_pause",
                var s when s.StartsWith("继续") || s.StartsWith("恢复") || s.StartsWith("开始") || s.StartsWith("播放音乐") || s == "播放" || s == "继续" => "play",
                _ => "play_pause"
            };
            actions.Add(new LocalAction(ActionKinds.Media) { Args = new() { ["action"] = action } });
            return true;
        }

        // ---------- 网页搜索 / 打开网址 ----------
        var search = Regex.Match(seg, @"^(?:帮我|请)?(?:百度一下|百度搜索|百度搜|搜索一下|搜索|搜一下|帮我搜一下|帮我搜|搜(?!狗|狐|韵))(.+)$", Opt);
        if (search.Success)
        {
            var q = CleanQuery(search.Groups[1].Value);
            if (q.Length > 0)
            {
                actions.Add(new LocalAction(ActionKinds.SearchWeb) { Args = new() { ["engine"] = "baidu", ["query"] = q } });
                return true;
            }
        }
        var engineSearch = Regex.Match(seg, @"^(?:打开|用)(百度|必应)(?:搜索|搜|查)(.+)$", Opt);
        if (engineSearch.Success)
        {
            var engine = engineSearch.Groups[1].Value == "必应" ? "bing" : "baidu";
            var q = CleanQuery(engineSearch.Groups[2].Value);
            if (q.Length > 0)
            {
                actions.Add(new LocalAction(ActionKinds.SearchWeb) { Args = new() { ["engine"] = engine, ["query"] = q } });
                return true;
            }
        }

        var urlMatch = Regex.Match(seg, @"^(?:打开|访问|去|上)(https?://\S+)$", Opt);
        if (urlMatch.Success)
        {
            actions.Add(new LocalAction(ActionKinds.OpenUrl) { Args = new() { ["url"] = urlMatch.Groups[1].Value } });
            return true;
        }

        var openVerb = Regex.Match(seg, @"^(?:打开|访问|去|上)(.+)$", Opt);
        if (openVerb.Success)
        {
            var target = CleanAppTarget(openVerb.Groups[1].Value);
            if (target.Length > 0)
            {
                var siteKey = target.EndsWith("网站") || target.EndsWith("网页") || target.EndsWith("官网")
                    ? target[..^2] : target;
                siteKey = siteKey.EndsWith("官网") ? siteKey[..^2] : siteKey;

                if (KnownSites.TryGetValue(siteKey, out var knownUrl))
                {
                    actions.Add(new LocalAction(ActionKinds.OpenUrl) { Args = new() { ["url"] = knownUrl, ["label"] = siteKey } });
                    return true;
                }
                if (target.EndsWith("网站") || target.EndsWith("网页") || target.EndsWith("官网"))
                {
                    if (siteKey.Contains('.') && !siteKey.Contains(' '))
                    {
                        actions.Add(new LocalAction(ActionKinds.OpenUrl) { Args = new() { ["url"] = "https://" + siteKey, ["label"] = siteKey } });
                    }
                    else
                    {
                        actions.Add(new LocalAction(ActionKinds.SearchWeb) { Args = new() { ["engine"] = "baidu", ["query"] = CleanQuery(siteKey) } });
                    }
                    return true;
                }

                // “打开百度搜索天气”之类已在上面处理；这里按应用处理
                if (target.Contains("怎么") || target.Contains("如何") || target.Contains("什么") || target.Contains('?')) return false;
                var appParts = target.Split(new[] { '和', '跟', '、' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                bool any = false;
                foreach (var p in appParts)
                {
                    var cleaned = CleanAppTarget(p);
                    if (cleaned.Length == 0) continue;
                    actions.Add(new LocalAction(ActionKinds.OpenApp) { Args = new() { ["app"] = cleaned } });
                    any = true;
                }
                if (any) return true;
            }
        }

        // ---------- 关闭应用 ----------
        var close = Regex.Match(seg, @"^(?:帮我|请)?(?:关闭|关掉|退出|关了|关一下|退出一下)(.+)$", Opt);
        if (!close.Success) close = Regex.Match(seg, @"^(?:把|将)(.+?)(?:关闭|关掉|退出|关了|关一下)$", Opt);
        if (close.Success)
        {
            var target = CleanAppTarget(close.Groups[1].Value);
            if (target.Length > 0 && !target.Contains("怎么") && !target.Contains("如何") && !target.Contains("什么"))
            {
                var parts = target.Split(new[] { '和', '跟', '、' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                bool any = false;
                foreach (var p in parts)
                {
                    var cleaned = CleanAppTarget(p);
                    if (cleaned.Length == 0) continue;
                    actions.Add(new LocalAction(ActionKinds.CloseApp) { Args = new() { ["app"] = cleaned } });
                    any = true;
                }
                if (any) return true;
            }
        }

        // ---------- 朗读文本 / 写剪贴板 ----------
        var speak = Regex.Match(seg, @"^(?:读一下|念一下|读出来|读一读|念一念|说一句|跟我说)(.+)$", Opt);
        if (speak.Success)
        {
            var body = speak.Groups[1].Value.Trim().Trim('：', ':', '，', ',', '。');
            if (body.Length > 0)
            {
                actions.Add(new LocalAction(ActionKinds.SpeakText) { Args = new() { ["text"] = body } });
                return true;
            }
        }

        var copy1 = Regex.Match(seg, @"^复制(?:这段)?(?:文字|内容|话)?[：:]\s*(.+?)(?:到剪贴板)?$", Opt);
        if (copy1.Success)
        {
            actions.Add(new LocalAction(ActionKinds.ClipboardSet) { Args = new() { ["text"] = copy1.Groups[1].Value.Trim() } });
            return true;
        }
        var copy2 = Regex.Match(seg, @"^(?:把|将)(.+?)(?:复制到|放到|放入|存到)(?:系统)?剪贴板(?:里|中|里面)?$", Opt);
        if (copy2.Success)
        {
            actions.Add(new LocalAction(ActionKinds.ClipboardSet) { Args = new() { ["text"] = copy2.Groups[1].Value.Trim() } });
            return true;
        }

        return false;
    }

    private static bool TryParseMode(string seg, List<LocalAction> actions)
    {
        // 退出类必须最先判断，避免“退出游戏模式”被当成打开游戏模式
        if (Regex.IsMatch(seg, @"^(?:退出|关闭|结束|取消|离开)(?:游戏模式|情景模式|情景对话|连续对话模式?|陪伴模式?)$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.SetMode) { Args = new() { ["mode"] = "normal" } });
            return true;
        }
        if (Regex.IsMatch(seg, @"^(?:(?:切换|切|换|改|调|回)(?:到|成|为)?|进入|打开|开启|使用|回到)?(?:普通|正常|默认)(?:对话)?模式(?:吧|一下)?$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.SetMode) { Args = new() { ["mode"] = "normal" } });
            return true;
        }
        if (Regex.IsMatch(seg, @"^(?:(?:切换|切|换|改|调|回)(?:到|成|为)?|进入|打开|开启|启动|使用|来)?(?:游戏|开黑|陪玩)模式(?:吧|一下)?$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.SetMode) { Args = new() { ["mode"] = "game" } });
            return true;
        }
        if (Regex.IsMatch(seg, @"^(?:(?:切换|切|换|改|调|回)(?:到|成|为)?|进入|打开|开启|启动|使用|来)?(?:情景对话|情景聊天|情景|连续对话|连续聊天|陪伴|话痨)模式(?:吧|一下)?$", Opt)
            || Regex.IsMatch(seg, @"^(?:进入|开启|打开|切换到?|开始)(?:情景对话|连续对话|连续聊天)$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.SetMode) { Args = new() { ["mode"] = "scenario" } });
            return true;
        }
        return false;
    }

    /// <summary>解析“把灵动岛移到右上角 / 去中间 / 回到顶部居中”等语音移动指令。</summary>
    private static bool TryParseIslandMove(string seg, List<LocalAction> actions)
    {
        if (!Regex.IsMatch(seg, @"灵动岛|胶囊|小窗口|悬浮窗", Opt)) return false;
        var m = Regex.Match(seg, @"(?:移到|移动到|挪到|挪去|挪一下|挪|搬到|放到|移至|移去|移到屏幕|去|回到|靠)(.+)$", Opt);
        if (!m.Success) return false;
        string target = m.Groups[1].Value;
        if (!Regex.IsMatch(target, @"左上|右上|左下|右下|中间|中央|正中|居中|顶部|上面|上方|底部|下面|下方|左边|左侧|左面|靠左|右边|右侧|右面|靠右|中间", Opt))
            return false;

        string slot;
        if (target.Contains("左上")) slot = "top-left";
        else if (target.Contains("右上")) slot = "top-right";
        else if (target.Contains("左下")) slot = "bottom-left";
        else if (target.Contains("右下")) slot = "bottom-right";
        else if (target.Contains("中间") || target.Contains("中央") || target.Contains("正中") || target.Contains("居中"))
        {
            bool bottom = target.Contains("底") || target.Contains("下");
            bool top = target.Contains("顶") || target.Contains("上");
            slot = bottom ? "bottom-center" : top ? "top-center" : "center";
        }
        else if (target.Contains("顶") || target.Contains("上")) slot = "top-center";
        else if (target.Contains("底") || target.Contains("下")) slot = "bottom-center";
        else if (target.Contains("左")) slot = "left";
        else if (target.Contains("右")) slot = "right";
        else return false;

        actions.Add(new LocalAction(ActionKinds.MoveIsland) { Args = new() { ["slot"] = slot } });
        return true;
    }

    private static bool TryParseVoiceSwitch(string seg, List<LocalAction> actions)
    {
        // 用 X 的声音说/读/讲：...
        var combo = Regex.Match(seg, @"^用(.+?)的?(?:声音|音色|嗓音)(?:来)?(说|讲|读|念|回答)(.+)$", Opt);
        if (combo.Success)
        {
            var target = CleanVoiceTarget(combo.Groups[1].Value);
            if (target.Length == 0) return false;
            actions.Add(new LocalAction(ActionKinds.SwitchVoice) { Args = new() { ["target"] = target } });
            var rest = combo.Groups[3].Value.Trim().Trim('：', ':', '，', ',', '。', ' ');
            if (rest.Length > 0 && !(rest.StartsWith("话") && rest.TrimEnd('吧', '呀', '啊', '哦').Length <= 1))
                actions.Add(new LocalAction(ActionKinds.SpeakText) { Args = new() { ["text"] = rest } });
            return true;
        }

        var m = Regex.Match(seg,
            @"^(?:把|将)?(?:你的)?(?:声音|音色|嗓音)(?:给)?(?:换成|换到|换为|切成|切到|切换到|切换成|改成|改为|调成|变成)(.+)$", Opt);
        if (!m.Success)
            m = Regex.Match(seg, @"^换成(.+?)(?:的)?(?:声音|音色|嗓音)$", Opt);
        if (!m.Success)
            m = Regex.Match(seg, @"^用(.+?)的?(?:声音|音色|嗓音)$", Opt);
        if (!m.Success)
            m = Regex.Match(seg, @"^(?:切换|切|换|改|变)(?:个|一个|一下)?(男声|女声|男的声音|女的声音|男音|女音|下一个声音|下一个音色|下个声音|下一个|下个声音|声音|音色)$", Opt);
        if (!m.Success)
        {
            var name = VoiceNames.FirstOrDefault(n => seg.StartsWith("切换到" + n) || seg.StartsWith("切到" + n) || seg == "换成" + n);
            if (name != null)
            {
                actions.Add(new LocalAction(ActionKinds.SwitchVoice) { Args = new() { ["target"] = name } });
                return true;
            }
            return false;
        }

        var targetName = CleanVoiceTarget(m.Groups[1].Value);
        if (targetName.Length == 0) return false;
        actions.Add(new LocalAction(ActionKinds.SwitchVoice) { Args = new() { ["target"] = targetName } });
        return true;
    }

    private static string CleanVoiceTarget(string raw)
    {
        var t = (raw ?? string.Empty).Trim().Trim('的', ' ', '，', ',');
        if (t.StartsWith("你的")) t = t[2..];
        foreach (var suffix in new[] { "的声音", "声音", "音色", "嗓音", "说话", "一下" })
        {
            if (t.EndsWith(suffix) && t.Length > suffix.Length) { t = t[..^suffix.Length].Trim(); break; }
        }
        t = t.Trim().Trim('的');
        return t switch
        {
            "男声" or "男的声音" or "男音" or "男生" => "男声",
            "女声" or "女的声音" or "女音" or "女生" => "女声",
            "下一个" or "下个" or "下一个声音" or "下一个音色" or "下个声音" or "声音" or "音色" or "" => "下一个",
            _ => t
        };
    }

    private static bool TryParseSpeed(string seg, List<LocalAction> actions)
    {
        if (Regex.IsMatch(seg, @"^(?:把)?语速(?:调)?(?:快|提高|加快|加快一点|快一点)(?:一)?(?:点|些)?$", Opt)
            || Regex.IsMatch(seg, @"^(?:说|讲)(?:话)?快(?:一)?点$", Opt)
            || Regex.IsMatch(seg, @"^(?:加快|提高|调快)(?:语速)?(?:一)?(?:点|些)?$", Opt)
            || Regex.IsMatch(seg, @"^加快语速$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.SpeedDelta) { Args = new() { ["delta"] = "0.15" } });
            return true;
        }
        if (Regex.IsMatch(seg, @"^(?:把)?语速(?:调)?(?:慢|降低|放慢|慢一点)(?:一)?(?:点|些)?$", Opt)
            || Regex.IsMatch(seg, @"^(?:说|讲)(?:话)?慢(?:一)?点$", Opt)
            || Regex.IsMatch(seg, @"^(?:语速)?放慢(?:一)?(?:点|些)?$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.SpeedDelta) { Args = new() { ["delta"] = "-0.15" } });
            return true;
        }
        if (Regex.IsMatch(seg, @"^(?:恢复|重置|改回)?(?:正常|默认)语速$", Opt))
        {
            actions.Add(new LocalAction(ActionKinds.SpeedSet) { Args = new() { ["value"] = "1.0" } });
            return true;
        }
        var set = Regex.Match(seg, @"^(?:把)?语速(?:调到|调成|设为|设置为|改到|改成)?\s*([0-9.]+)\s*倍?$", Opt);
        if (set.Success && double.TryParse(set.Groups[1].Value, out var v))
        {
            actions.Add(new LocalAction(ActionKinds.SpeedSet) { Args = new() { ["value"] = Math.Clamp(v, 0.5, 2.0).ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture) } });
            return true;
        }
        return false;
    }

    private static string CleanAppTarget(string raw)
    {
        var t = (raw ?? string.Empty).Trim().Trim('，', ',', '。', '：', ':', ' ');
        t = Regex.Replace(t, @"^(?:一下|一个|下|我的)", string.Empty);
        t = Regex.Replace(t, @"(?:吧|呀|啊|一下|看看|这个应用|这个软件|这个程序|应用|软件|程序)$", string.Empty).Trim();
        return t;
    }

    private static string CleanQuery(string raw)
    {
        var q = (raw ?? string.Empty).Trim().Trim('，', ',', '。', '：', ':', ' ');
        return Regex.Replace(q, @"(?:吧|呀|啊|一下)$", string.Empty).Trim();
    }

    /// <summary>解析阿拉伯数字或 0-100 的中文数字（含“百分之”已被外部去除）。</summary>
    public static bool TryParseNumber(string? token, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(token)) return false;
        var s = new StringBuilder();
        foreach (var ch in token.Trim())
        {
            if (ch >= '０' && ch <= '９') s.Append((char)('0' + (ch - '０')));
            else if (ch is '％' or '%' or ' ') { }
            else s.Append(ch);
        }
        var t = s.ToString();
        if (t.Length == 0) return false;
        if (int.TryParse(t, out value)) return true;

        int total = 0, current = 0;
        bool any = false;
        foreach (var ch in t)
        {
            int digit = ch switch
            {
                '零' or '〇' => 0,
                '一' => 1,
                '二' or '两' => 2,
                '三' => 3,
                '四' => 4,
                '五' => 5,
                '六' => 6,
                '七' => 7,
                '八' => 8,
                '九' => 9,
                _ => -1
            };
            if (digit >= 0) { current = digit; any = true; continue; }
            if (ch == '十') { total += (current == 0 ? 1 : current) * 10; current = 0; any = true; continue; }
            if (ch == '百') { total += (current == 0 ? 1 : current) * 100; current = 0; any = true; continue; }
            return false;
        }
        if (!any) return false;
        value = total + current;
        return true;
    }
}