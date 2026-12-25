namespace AuraAssistant.Core;

public interface IToolExecutor
{
    /// <summary>执行一个大模型工具调用；Content 是回传给模型的字符串（通常是 JSON）。</summary>
    Task<ToolExecutionResult> ExecuteAsync(ToolCall call, CancellationToken ct);
    /// <summary>取出执行 take_screenshot 后待附带给模型的截图 data URL。</summary>
    IReadOnlyList<string> TakePendingImages();
}

public sealed class ToolExecutionResult
{
    public bool Ok { get; init; }
    public string Content { get; init; } = "{\"ok\":true}";
}

public sealed class BrainRunResult
{
    public string Reply { get; init; } = string.Empty;
    public int Rounds { get; init; }
    public List<string> ExecutedTools { get; } = new();
    public bool HitRoundLimit { get; init; }
    public int ToolCallCount { get; init; }
}

/// <summary>大模型多轮 tool calling 编排器：支持一句话多个意图、连续多轮工具调用与截图回传。</summary>
public sealed class AssistantBrain
{
    public const int DefaultMaxRounds = 10;

    private readonly LlmClient _llm;
    private readonly List<ChatMessage> _history = new();
    private readonly object _gate = new();

    public AssistantBrain(LlmClient llm)
    {
        _llm = llm;
    }

    public int HistoryCount { get { lock (_gate) return _history.Count; } }

    public void ClearHistory()
    {
        lock (_gate) _history.Clear();
    }

    /// <summary>导出仅含 user / assistant 文本的历史，用于持久化到磁盘。</summary>
    public List<ChatMessage> SnapshotHistory()
    {
        lock (_gate)
        {
            var list = new List<ChatMessage>(_history.Count);
            foreach (var m in _history)
            {
                if (m.Role is not ("user" or "assistant")) continue;
                if (string.IsNullOrWhiteSpace(m.Content)) continue;
                list.Add(new ChatMessage { Role = m.Role, Content = m.Content });
            }
            return list;
        }
    }

    /// <summary>启动时恢复历史对话，让模型跨重启记得之前聊过什么。</summary>
    public void ReplaceHistory(IEnumerable<ChatMessage> messages, int maxMessages)
    {
        lock (_gate)
        {
            _history.Clear();
            foreach (var m in messages)
            {
                if (m == null) continue;
                if (m.Role is not ("user" or "assistant")) continue;
                if (string.IsNullOrWhiteSpace(m.Content)) continue;
                _history.Add(new ChatMessage { Role = m.Role, Content = m.Content });
            }
            TrimHistory(maxMessages);
        }
    }

    public async Task<BrainRunResult> RunAsync(
        AppConfig cfg,
        string userText,
        IToolExecutor tools,
        int screenWidth,
        int screenHeight,
        Action<string>? onToolStarting = null,
        CancellationToken ct = default,
        MemoryState? memory = null)
    {
        var messages = new List<ChatMessage>
        {
            ChatMessage.System(AssistantPrompts.BuildSystemPrompt(DateTime.Now, screenWidth, screenHeight, cfg.Persona, memory, cfg.Conversation.Mode))
        };
        lock (_gate) messages.AddRange(_history);
        messages.Add(ChatMessage.User(userText));

        var toolSchemas = ToolCatalog.BuildOpenAiTools();
        var executedTitles = new List<string>();
        string? finalReply = null;
        int rounds = 0;
        int toolCallCount = 0;
        bool hitRoundLimit = false;
        int maxRounds = DefaultMaxRounds;

        while (rounds < maxRounds)
        {
            ct.ThrowIfCancellationRequested();
            rounds++;
            var turn = await _llm.ChatAsync(cfg.Model, messages, toolSchemas, ct).ConfigureAwait(false);

            if (turn.ToolCalls.Count == 0)
            {
                finalReply = (turn.Content ?? string.Empty).Trim();
                if (finalReply.Length == 0) finalReply = "好的。";
                break;
            }

            messages.Add(ChatMessage.Assistant(turn.Content, turn.ToolCalls));

            // 同一轮里模型可能返回多个工具调用（多意图并行/顺序指令），按顺序依次执行。
            foreach (var call in turn.ToolCalls)
            {
                ct.ThrowIfCancellationRequested();
                var title = ToolCatalog.GetTitle(call.Name);
                onToolStarting?.Invoke(title);
                ToolExecutionResult exec;
                try
                {
                    exec = await tools.ExecuteAsync(call, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    var msg = ex.Message.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ");
                    exec = new ToolExecutionResult { Ok = false, Content = "{\"ok\":false,\"error\":\"工具执行异常：" + msg + "\"}" };
                }

                executedTitles.Add(title);
                toolCallCount++;
                messages.Add(ChatMessage.Tool(call.Id, exec.Content));
            }

            // take_screenshot 截到的图片在这一轮工具执行完后作为用户消息附给视觉模型
            var pending = tools.TakePendingImages();
            if (pending.Count > 0)
            {
                messages.Add(ChatMessage.UserWithImages(
                    "这是刚才截取的屏幕画面。请结合图片继续完成任务；click/move_mouse 的坐标仍然用相对主屏幕的 0-1000 归一化坐标。",
                    pending));
            }
        }

        if (finalReply == null)
        {
            hitRoundLimit = true;
            finalReply = "操作步骤有点多，我先停在这里，你可以把任务拆开再说一次。";
        }

        // 写入历史：只保留 user / assistant 最终回复，不保留中间 tool 消息，避免上下文膨胀。
        lock (_gate)
        {
            _history.Add(ChatMessage.User(userText));
            _history.Add(ChatMessage.Assistant(finalReply));
            TrimHistory(cfg.Model.MaxHistoryMessages);
        }

        var result = new BrainRunResult
        {
            Reply = finalReply,
            Rounds = rounds,
            HitRoundLimit = hitRoundLimit,
            ToolCallCount = toolCallCount
        };
        result.ExecutedTools.AddRange(executedTitles);
        return result;
    }

    private void TrimHistory(int maxMessages)
    {
        if (maxMessages <= 0)
        {
            _history.Clear();
            return;
        }
        while (_history.Count > maxMessages)
            _history.RemoveAt(0);
        // 历史必须从 user 开始
        while (_history.Count > 0 && _history[0].Role != "user")
            _history.RemoveAt(0);
    }
}