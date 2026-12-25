using AuraAssistant.Core;
using Xunit;

namespace AuraAssistant.Core.Tests;

public class LocalIntentRouterTests
{
    private static List<string> Kinds(string text)
    {
        var r = LocalIntentRouter.Parse(text);
        Assert.Empty(r.Unmatched);
        return r.Actions.Select(a =>
        {
            var kind = a.Kind;
            var key = a.Kind switch
            {
                ActionKinds.OpenApp or ActionKinds.CloseApp => a.Arg("app"),
                ActionKinds.VolumeSet => a.Arg("level"),
                ActionKinds.VolumeDelta => a.Arg("delta"),
                ActionKinds.VolumeMute => a.Arg("mute"),
                ActionKinds.Media => a.Arg("action"),
                ActionKinds.SwitchVoice => a.Arg("target"),
                ActionKinds.SpeakText => a.Arg("text"),
                ActionKinds.ClipboardSet => a.Arg("text"),
                ActionKinds.SpeedDelta => a.Arg("delta"),
                ActionKinds.OpenUrl => a.Arg("url"),
                ActionKinds.SearchWeb => a.Arg("query"),
                ActionKinds.MoveIsland => a.Arg("slot"),
                _ => ""
            };
            return key.Length > 0 ? $"{kind}:{key}" : kind;
        }).ToList();
    }

    [Fact]
    public void WakesThenOpenBrowserAndLowerVolume()
    {
        var r = LocalIntentRouter.Parse("小豆同学，帮我打开浏览器然后调低音量");
        Assert.True(r.IsComplete);
        Assert.Equal(new[] { "open_app:浏览器", "volume_delta:-10" }, Kinds("小豆同学，帮我打开浏览器然后调低音量"));
    }

    [Fact]
    public void MultiIntent_OpenVolumeScreenshot()
    {
        Assert.Equal(new[] { "open_app:微信", "volume_set:30", "screenshot" }, Kinds("打开微信，把音量调到30，然后截个屏"));
    }

    [Fact]
    public void MultiIntent_ChinesePercentAndNextTrack()
    {
        Assert.Equal(new[] { "volume_set:50", "media:next" }, Kinds("把音量调到百分之五十再播放下一首"));
    }

    [Fact]
    public void MultiIntent_BareZaiSplit()
    {
        Assert.Equal(new[] { "open_app:浏览器", "volume_delta:-10" }, Kinds("打开浏览器再调低音量"));
    }

    [Fact]
    public void CloseMultipleApps()
    {
        Assert.Equal(new[] { "close_app:微信", "close_app:QQ" }, Kinds("关闭微信和QQ"));
    }

    [Fact]
    public void MultiIntent_VolumeVoiceLock()
    {
        Assert.Equal(new[] { "volume_delta:10", "switch_voice:晓晓", "lock" }, Kinds("把音量大一点然后换成晓晓的声音然后锁屏"));
    }

    [Fact]
    public void VoiceSwitch_Male()
    {
        Assert.Equal(new[] { "switch_voice:男声" }, Kinds("换个男声"));
        Assert.Equal(new[] { "switch_voice:下一个" }, Kinds("换个声音"));
        Assert.Equal(new[] { "switch_voice:云希" }, Kinds("切换到云希"));
    }

    [Fact]
    public void VoiceSwitch_And_Say()
    {
        Assert.Equal(new[] { "switch_voice:云希", "speak_text:我爱你" }, Kinds("用云希的声音说我爱你"));
        Assert.Equal(new[] { "switch_voice:晓晓" }, Kinds("用晓晓的声音说话"));
    }

    [Fact]
    public void OpenKnownSite()
    {
        var r = LocalIntentRouter.Parse("打开B站");
        Assert.True(r.IsComplete);
        Assert.Equal(ActionKinds.OpenUrl, r.Actions[0].Kind);
        Assert.Equal("https://www.bilibili.com", r.Actions[0].Arg("url"));
        Assert.Equal("https://www.baidu.com", LocalIntentRouter.Parse("打开百度网站").Actions[0].Arg("url"));
    }

    [Fact]
    public void SearchWeb()
    {
        Assert.Equal(new[] { "search_web:明天天气" }, Kinds("百度一下明天天气"));
        Assert.Equal(new[] { "search_web:天气" }, Kinds("打开百度搜索天气"));
        Assert.Equal(new[] { "search_web:好看的电影" }, Kinds("搜索一下好看的电影"));
    }

    [Fact]
    public void ScreenDescribe()
    {
        Assert.Equal(new[] { "screen_describe" }, Kinds("看看屏幕上写了什么"));
        Assert.Equal(new[] { "screen_describe" }, Kinds("识别屏幕"));
        Assert.Equal(new[] { "screen_describe" }, Kinds("屏幕上是什么"));
    }

    [Fact]
    public void TimeQuery()
    {
        Assert.Equal(new[] { "get_time" }, Kinds("现在几点了"));
        Assert.Equal(new[] { "get_time" }, Kinds("今天星期几"));
        Assert.Equal(new[] { "get_time" }, Kinds("现在是什么时间"));
    }

    [Fact]
    public void QuestionsAreLeftForModel()
    {
        var r1 = LocalIntentRouter.Parse("怎么截图");
        Assert.False(r1.IsComplete);
        Assert.Empty(r1.Actions);
        Assert.Single(r1.Unmatched);

        var r2 = LocalIntentRouter.Parse("今天天气怎么样");
        Assert.False(r2.IsComplete);
        Assert.Empty(r2.Actions);

        var r3 = LocalIntentRouter.Parse("微信怎么调整音量");
        Assert.Empty(r3.Actions);
    }

    [Fact]
    public void CloseThenOpen()
    {
        Assert.Equal(new[] { "close_app:微信", "open_app:记事本" }, Kinds("把微信关掉然后打开记事本"));
    }

    [Fact]
    public void MiscLocalCommands()
    {
        Assert.Equal(new[] { "clear_history" }, Kinds("清空对话记录"));
        Assert.Equal(new[] { "stop_speaking" }, Kinds("闭嘴"));
        Assert.Equal(new[] { "volume_set:100" }, Kinds("音量调到最大"));
        Assert.Equal(new[] { "volume_set:0" }, Kinds("把音量调到最小"));
        Assert.Equal(new[] { "volume_mute:true" }, Kinds("静音"));
        Assert.Equal(new[] { "volume_mute:false" }, Kinds("取消静音"));
        Assert.Equal(new[] { "speed_delta:0.15" }, Kinds("语速快一点"));
        Assert.Equal(new[] { "speed_delta:-0.15" }, Kinds("说慢点"));
        Assert.Equal(new[] { "open_settings" }, Kinds("打开助手设置"));
        Assert.Equal(new[] { "open_app:网易云音乐" }, Kinds("打开网易云音乐"));
        Assert.Equal(new[] { "greeting" }, Kinds("你好"));
        Assert.Equal(new[] { "help" }, Kinds("你能做什么"));
        Assert.Equal(new[] { "media:pause" }, Kinds("暂停播放"));
        Assert.Equal(new[] { "media:play" }, Kinds("继续播放"));
        Assert.Equal(new[] { "show_desktop" }, Kinds("显示桌面"));
    }

    [Fact]
    public void ClipboardCommands()
    {
        Assert.Equal(new[] { "clipboard_set:你好世界" }, Kinds("复制：你好世界"));
        Assert.Equal(new[] { "clipboard_set:你好" }, Kinds("把你好复制到剪贴板"));
        Assert.Equal(new[] { "clipboard_get" }, Kinds("剪贴板里是什么"));
    }

    [Fact]
    public void PartialMatchIsNotComplete()
    {
        var r = LocalIntentRouter.Parse("打开微信然后帮我写一首关于秋天的诗");
        Assert.Single(r.Actions);
        Assert.Single(r.Unmatched);
        Assert.False(r.IsComplete);
    }

    [Theory]
    [InlineData("30", 30)]
    [InlineData("五十", 50)]
    [InlineData("一百", 100)]
    [InlineData("二十五", 25)]
    [InlineData("八十", 80)]
    [InlineData("０", 0)]
    public void ChineseNumbers(string token, int expected)
    {
        Assert.True(LocalIntentRouter.TryParseNumber(token, out var v));
        Assert.Equal(expected, v);
    }

    [Theory]
    [InlineData("把灵动岛移到右上角", "move_island:top-right")]
    [InlineData("小豆同学，把灵动岛挪到左边", "move_island:left")]
    [InlineData("灵动岛回到顶部居中", "move_island:top-center")]
    [InlineData("把胶囊放到屏幕中间", "move_island:center")]
    [InlineData("悬浮窗移到右下角", "move_island:bottom-right")]
    [InlineData("把灵动岛放到左下角", "move_island:bottom-left")]
    [InlineData("灵动岛去底部中间", "move_island:bottom-center")]
    public void IslandMoveCommands(string text, string expected)
    {
        Assert.Equal(new[] { expected }, Kinds(text));
    }
}