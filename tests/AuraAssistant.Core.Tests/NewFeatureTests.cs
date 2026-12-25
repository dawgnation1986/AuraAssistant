using AuraAssistant.Core;
using Xunit;

namespace AuraAssistant.Core.Tests;

public class WakeKeywordBuilderTests
{
    [Fact]
    public void BuildLine_KnownChineseWord_ProducesPinyinTokens()
    {
        bool ok = WakeKeywordBuilder.TryBuildLine("小豆同学", out var line, out var error);
        Assert.True(ok, error);
        Assert.EndsWith(" @小豆同学", line);
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // 4 个汉字 × 2 个音素 + @词
        Assert.Equal(9, parts.Length);
        Assert.Equal("@小豆同学", parts[^1]);
    }

    [Fact]
    public void BuildLine_EnglishOrTooLong_IsRejectedWithChineseError()
    {
        Assert.False(WakeKeywordBuilder.TryBuildLine("小豆ABC", out _, out var e1));
        Assert.Contains("英文", e1);
        Assert.False(WakeKeywordBuilder.TryBuildLine("一二三四五六七八九十十一十二", out _, out var e2));
        Assert.Contains("太长", e2);
        Assert.False(WakeKeywordBuilder.TryBuildLine("", out _, out var e3));
        Assert.Contains("为空", e3);
    }

    [Fact]
    public void BuildFileContents_WritesValidWordsAndSkipsInvalidOnes()
    {
        var cfg = new AppConfig();
        cfg.Wake.Keyword = "小豆同学";
        cfg.Wake.CustomKeywords = new List<string> { "小豆小豆", "小豆同学", "小豆ABC" };
        cfg.Wake.IncludeBuiltinKeywords = true;

        var text = WakeKeywordBuilder.BuildFileContents(cfg, out var written, out var skipped);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(written.Count, lines.Length);
        Assert.Contains("小豆同学", written);
        Assert.Contains("小豆小豆", written);
        Assert.Equal(written.Count, written.Distinct().Count());
        Assert.Contains(skipped, s => s.Contains("小豆ABC") && s.Contains("英文"));
    }

    [Fact]
    public void CollectWords_DeduplicatesAndRespectsBuiltinToggle()
    {
        var cfg = new AppConfig();
        cfg.Wake.Keyword = "小豆同学";
        cfg.Wake.CustomKeywords = new List<string> { "小豆同学", "小豆" };
        cfg.Wake.IncludeBuiltinKeywords = false;

        var words = WakeKeywordBuilder.CollectWords(cfg, out _);
        Assert.Equal(new[] { "小豆同学", "小豆" }, words);

        cfg.Wake.IncludeBuiltinKeywords = true;
        var withBuiltin = WakeKeywordBuilder.CollectWords(cfg, out _);
        Assert.Equal(7, withBuiltin.Count); // 2 个自定义 + 6 个内置 - 1 个重复
    }
}

public class PersonaAndMemoryTests
{
    [Theory]
    [InlineData(0, 0, 20, 0)]
    [InlineData(8, 0, 20, 1)]
    [InlineData(30, 0, 20, 2)]
    [InlineData(80, 0, 20, 3)]
    public void StageIndex_ByDaysKnown(int days, int interactions, int affinity, int expected)
    {
        var now = new DateTime(2026, 12, 25);
        var m = new MemoryState { FirstMetDate = now.AddDays(-days).ToString("yyyy-MM-dd"), InteractionCount = interactions, Affinity = affinity };
        Assert.Equal(expected, m.StageIndex(now));
    }

    [Fact]
    public void StageIndex_CombinesInteractionsAndAffinity()
    {
        var now = new DateTime(2026, 12, 25);
        // 50*0.4 + (70-20)*0.6 = 20 + 30 = 50 -> 亲近
        var m = new MemoryState { FirstMetDate = now.ToString("yyyy-MM-dd"), InteractionCount = 50, Affinity = 70 };
        Assert.Equal(2, m.StageIndex(now));
    }

    [Fact]
    public void MemoryExtractor_ParseAndApply_RespectsClampsAndDedup()
    {
        var parsed = MemoryExtractor.Parse("```json\n{\"affinityDelta\":5,\"facts\":[\"喜欢喝拿铁\",\"-喜欢喝拿铁\",\"养了一只猫\"],\"topic\":\"喝咖啡\",\"summary\":\"爱喝拿铁的猫主人\"}\n```");
        Assert.NotNull(parsed);

        var m = new MemoryState { FirstMetDate = "2026-12-01", Affinity = 99 };
        MemoryExtractor.Apply(m, parsed!);
        Assert.Equal(100, m.Affinity); // +3 但封顶 100
        Assert.Equal(new[] { "喜欢喝拿铁", "养了一只猫" }, m.Facts);
        Assert.Equal("喝咖啡", m.RecentTopics[0]);
        Assert.Equal("爱喝拿铁的猫主人", m.Summary);

        MemoryExtractor.Apply(m, new MemoryUpdate { AffinityDelta = -9 });
        Assert.Equal(99, m.Affinity); // 至少 -1
    }

    [Fact]
    public void MemoryExtractor_InvalidJson_ReturnsNull()
    {
        Assert.Null(MemoryExtractor.Parse("没什么可记的"));
        Assert.Null(MemoryExtractor.Parse("{not json}"));
        Assert.Null(MemoryExtractor.Parse(""));
    }

    [Fact]
    public void MemoryState_LimitsFactsAndTopics()
    {
        var m = new MemoryState { FirstMetDate = "2026-12-01" };
        var u = new MemoryUpdate();
        for (int i = 0; i < 12; i++) u.Topic = "话题" + i;
        for (int i = 0; i < 10; i++)
        {
            MemoryExtractor.Apply(m, new MemoryUpdate { Topic = "话题" + i });
        }
        Assert.Equal(8, m.RecentTopics.Count);
        Assert.Equal("话题9", m.RecentTopics[0]);

        for (int i = 0; i < 45; i++) m.Facts.Add("事实" + i);
        m.Normalize();
        Assert.Equal(40, m.Facts.Count);
    }

    [Fact]
    public void ApplyBaseline_GrowsInteractionAndAffinity()
    {
        var m = new MemoryState();
        MemoryExtractor.ApplyBaseline(m, new DateTime(2026, 12, 25));
        MemoryExtractor.ApplyBaseline(m, new DateTime(2026, 12, 26));
        Assert.Equal(2, m.InteractionCount);
        Assert.Equal(22, m.Affinity);
        Assert.Equal("2026-12-25", m.FirstMetDate);
    }

    [Fact]
    public void SystemPrompt_IncludesPersonaMemoryAndMode()
    {
        var now = new DateTime(2026, 12, 25, 20, 0, 0);
        var persona = new PersonaConfig
        {
            AssistantName = "豆包",
            OwnerTitle = "主人",
            IntimateTitle = "亲爱的",
            TitleEvolves = true,
            Tone = "tsundere",
            SpeechStyle = "句尾偶尔哼一声",
            CustomPrompt = "不许叫我笨蛋"
        };
        var memory = new MemoryState
        {
            FirstMetDate = "2026-12-01",
            InteractionCount = 20,
            Affinity = 60,
            Facts = new List<string> { "喜欢喝拿铁" },
            RecentTopics = new List<string> { "咖啡" },
            Summary = "夜猫子程序员"
        };
        var prompt = AssistantPrompts.BuildSystemPrompt(now, 1920, 1080, persona, memory, "game");
        Assert.Contains("「豆包」", prompt);
        Assert.Contains("主人", prompt);
        Assert.Contains("亲爱的", prompt);
        Assert.Contains("句尾偶尔哼一声", prompt);
        Assert.Contains("不许叫我笨蛋", prompt);
        Assert.Contains("喜欢喝拿铁", prompt);
        Assert.Contains("夜猫子程序员", prompt);
        Assert.Contains("游戏模式", prompt);
        Assert.Contains(MemoryState.StageName(memory.StageIndex(now)), prompt);
    }

    [Fact]
    public void SystemPrompt_StageZeroDoesNotUseIntimateTitle()
    {
        var now = new DateTime(2026, 12, 25);
        var persona = new PersonaConfig { OwnerTitle = "老板", IntimateTitle = "宝贝", TitleEvolves = true };
        var memory = new MemoryState { FirstMetDate = now.ToString("yyyy-MM-dd") };
        var prompt = AssistantPrompts.BuildSystemPrompt(now, 1920, 1080, persona, memory, "normal");
        Assert.Contains("固定称呼对方为「老板」", prompt);
    }
}

public class NewIntentRouterTests
{
    [Fact]
    public void Remember_Command_ExtractsFact()
    {
        var r = LocalIntentRouter.Parse("记住我喜欢喝拿铁");
        var a = Assert.Single(r.Actions);
        Assert.Equal(ActionKinds.Remember, a.Kind);
        Assert.Equal("我喜欢喝拿铁", a.Arg("text"));
    }

    [Fact]
    public void ForgetMemory_And_ClearHistory_AreDistinct()
    {
        var r = LocalIntentRouter.Parse("忘掉所有记忆");
        var a = Assert.Single(r.Actions);
        Assert.Equal(ActionKinds.ForgetMemory, a.Kind);

        var r2 = LocalIntentRouter.Parse("清空对话历史");
        var a2 = Assert.Single(r2.Actions);
        Assert.Equal(ActionKinds.ClearHistory, a2.Kind);
    }

    [Theory]
    [InlineData("进入游戏模式", "game")]
    [InlineData("退出游戏模式", "normal")]
    [InlineData("进入情景对话", "scenario")]
    [InlineData("切换到普通模式", "normal")]
    [InlineData("进入连续对话模式", "scenario")]
    [InlineData("开始情景对话", "scenario")]
    public void ModeCommands_MapToExpectedMode(string text, string mode)
    {
        var r = LocalIntentRouter.Parse(text);
        var a = Assert.Single(r.Actions);
        Assert.Equal(ActionKinds.SetMode, a.Kind);
        Assert.Equal(mode, a.Arg("mode"));
    }
}