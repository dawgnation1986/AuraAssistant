using System.Text;
using System.Text.Json;

namespace AuraAssistant.Core;

/// <summary>用大模型把一轮对话整理成长期记忆更新（事实、话题、亲密度）。失败时静默回退到本地的基础成长规则。</summary>
public static class MemoryExtractor
{
    public static MemoryUpdate? Parse(string? content)
    {
        var text = (content ?? string.Empty).Trim();
        if (text.Length == 0) return null;
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            int nl = text.IndexOf('\n');
            if (nl >= 0) text = text[(nl + 1)..];
            if (text.EndsWith("```", StringComparison.Ordinal)) text = text[..^3];
            text = text.Trim();
        }
        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        var json = text[start..(end + 1)];
        try
        {
            var update = JsonSerializer.Deserialize<MemoryUpdate>(json, ConfigStore.JsonOptions);
            return update;
        }
        catch
        {
            return null;
        }
    }

    public static void Apply(MemoryState memory, MemoryUpdate update)
    {
        if (update == null) return;
        int delta = Math.Clamp(update.AffinityDelta, -1, 3);
        memory.Affinity = Math.Clamp(memory.Affinity + delta, 0, 100);

        if (update.Facts != null)
        {
            foreach (var raw in update.Facts)
            {
                var f = (raw ?? string.Empty).Trim().Trim('-', '·', '「', '」', '"');
                if (f.Length < 2) continue;
                if (f.Length > 80) f = f[..80];
                if (memory.Facts.Any(x => string.Equals(x, f, StringComparison.OrdinalIgnoreCase))) continue;
                memory.Facts.Add(f);
            }
            if (memory.Facts.Count > 40) memory.Facts = memory.Facts.Skip(memory.Facts.Count - 40).ToList();
        }

        var topic = (update.Topic ?? string.Empty).Trim();
        if (topic.Length > 0)
        {
            if (topic.Length > 30) topic = topic[..30];
            memory.RecentTopics.RemoveAll(t => string.Equals(t, topic, StringComparison.OrdinalIgnoreCase));
            memory.RecentTopics.Insert(0, topic);
            if (memory.RecentTopics.Count > 8) memory.RecentTopics.RemoveRange(8, memory.RecentTopics.Count - 8);
        }

        var summary = (update.Summary ?? string.Empty).Trim();
        if (summary.Length > 0) memory.Summary = summary.Length > 600 ? summary[..600] : summary;

        memory.LastUpdated = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        memory.Normalize();
    }

    /// <summary>本地基础成长：每完成一轮对话互动 +1、亲密度 +1（封顶 100）。</summary>
    public static void ApplyBaseline(MemoryState memory, DateTime now)
    {
        memory.EnsureFirstMet(now);
        memory.InteractionCount++;
        if (memory.Affinity < 100) memory.Affinity++;
        memory.LastUpdated = now.ToString("yyyy-MM-dd HH:mm");
    }

    public static string BuildPrompt(MemoryState memory, string userText, string reply)
    {
        var facts = memory.Facts.Count == 0 ? "（暂无）" : string.Join("；", memory.Facts);
        var sb = new StringBuilder();
        sb.AppendLine("你是语音伙伴的“长期记忆整理模块”。请阅读下面这一轮对话，提取值得长期记住的关于用户的信息，并判断这轮互动让亲密度变化多少。");
        sb.AppendLine("只输出一个 JSON 对象，不要输出任何解释或 markdown 代码块，字段如下：");
        sb.AppendLine("{\"affinityDelta\": 整数(-1到3), \"facts\": [字符串...], \"topic\": \"不超过20字\", \"summary\": \"不超过150字\"}");
        sb.AppendLine("规则：");
        sb.AppendLine("- facts 只记录用户本人透露的、以后聊天用得上的稳定信息（名字、希望被怎么称呼、喜好、习惯、重要的人、计划、近期状态等），每条不超过 40 字，最多 3 条；不要记录一次性的电脑指令；“记住……”之类明确要求要记下来。没有新信息就给空数组。");
        sb.AppendLine("- affinityDelta：用户友善、分享心事、夸你、说谢谢可以给 1；特别投缘给 2 或 3；用户冷淡、批评你给 -1；普通指令和闲聊给 0。");
        sb.AppendLine("- topic：用短短几个字概括这轮聊了什么。");
        sb.AppendLine("- summary：结合已有事实和最近话题，给出一段更新后的、对用户的长期印象摘要（称呼、性格、喜好、相处感觉）；没有新信息就留空字符串。");
        sb.AppendLine();
        sb.AppendLine("已有事实：" + facts);
        sb.AppendLine("已有摘要：" + (string.IsNullOrWhiteSpace(memory.Summary) ? "（暂无）" : memory.Summary));
        sb.AppendLine("用户说：" + userText);
        sb.AppendLine("你说：" + reply);
        return sb.ToString();
    }

    public static async Task<MemoryUpdate?> ExtractAsync(LlmClient llm, AppConfig cfg, MemoryState memory, string userText, string reply, CancellationToken ct = default)
    {
        if (!cfg.Model.IsConfigured) return null;
        try
        {
            var messages = new List<ChatMessage>
            {
                ChatMessage.System("你是一个只输出 JSON 的记忆整理模块，输出必须能被 JSON.parse 直接解析。"),
                ChatMessage.User(BuildPrompt(memory, userText, reply))
            };
            var turn = await llm.ChatAsync(cfg.Model, messages, null, ct).ConfigureAwait(false);
            return Parse(turn.Content);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("Memory extraction failed: " + ex.Message);
            return null;
        }
    }
}