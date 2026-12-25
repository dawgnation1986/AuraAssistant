using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace AuraAssistant.Core;

/// <summary>OpenAI 兼容接口客户端：Chat Completions（function calling / 视觉）、Whisper 语音识别、TTS。</summary>
public sealed class LlmClient
{
    private readonly HttpClient _http;

    public LlmClient(HttpClient? http = null)
    {
        _http = http ?? new HttpClient();
        if (_http.Timeout == Timeout.InfiniteTimeSpan || _http.Timeout > TimeSpan.FromSeconds(300))
            _http.Timeout = Timeout.InfiniteTimeSpan;
    }

    public async Task<AssistantTurn> ChatAsync(
        ModelConfig cfg,
        IReadOnlyList<ChatMessage> messages,
        JsonArray? tools,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cfg.BaseUrl))
            throw new LlmException("还没有配置模型接口（BaseUrl 为空），请在设置里填写 OpenAI 兼容接口地址。");

        var baseUrl = NormalizeBase(cfg.BaseUrl);
        var hasImage = messages.Any(m => m.HasImages);
        var model = hasImage ? cfg.EffectiveVisionModel : cfg.ChatModel;
        if (string.IsNullOrWhiteSpace(model))
            throw new LlmException("没有填写模型名称，请在设置里填写 ChatModel。");

        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = BuildMessages(messages),
            ["temperature"] = cfg.Temperature,
            ["stream"] = false
        };
        if (tools is { Count: > 0 })
        {
            body["tools"] = tools.DeepClone();
            body["tool_choice"] = "auto";
        }

        using var req = CreateJsonRequest(baseUrl + "/chat/completions", cfg, body);
        var text = await SendAsync(req, cfg.RequestTimeoutSeconds, ct).ConfigureAwait(false);

        JsonNode? root;
        try { root = JsonNode.Parse(text); }
        catch (Exception ex) { throw new LlmException("模型返回了无法解析的内容：" + Truncate(text, 200), 0, ex); }

        var message = root?["choices"]?[0]?["message"];
        if (message == null)
        {
            // 有些服务会返回 {"error": ...} 但状态码是 200
            var err = root?["error"]?["message"]?.GetValue<string>();
            throw new LlmException(err != null ? "模型接口报错：" + err : "模型返回格式不正确（缺少 choices）");
        }

        var turn = new AssistantTurn
        {
            Content = ReadContent(message["content"]),
            FinishReason = root?["choices"]?[0]?["finish_reason"]?.GetValue<string>()
        };

        if (message["tool_calls"] is JsonArray calls)
        {
            int idx = 0;
            foreach (var c in calls)
            {
                var fn = c?["function"];
                var name = fn?["name"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(name)) { idx++; continue; }
                var argsNode = fn?["arguments"];
                string argsText = argsNode is JsonValue av && av.TryGetValue<string>(out var s)
                    ? s
                    : argsNode?.ToJsonString() ?? "{}";
                if (string.IsNullOrWhiteSpace(argsText)) argsText = "{}";
                turn.ToolCalls.Add(new ToolCall
                {
                    Id = c?["id"]?.GetValue<string>() is { Length: > 0 } id ? id : $"call_{idx}",
                    Name = name!,
                    Arguments = argsText
                });
                idx++;
            }
        }

        return turn;
    }

    /// <summary>直接问视觉模型一个问题（read_screen 工具用）。</summary>
    public async Task<string> DescribeImageAsync(ModelConfig cfg, string prompt, string imageDataUrl, CancellationToken ct)
    {
        var messages = new List<ChatMessage> { ChatMessage.UserWithImages(prompt, new[] { imageDataUrl }) };
        var turn = await ChatAsync(cfg, messages, null, ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(turn.Content) ? "视觉模型没有返回描述。" : turn.Content!.Trim();
    }

    /// <summary>云端语音识别（/audio/transcriptions）。</summary>
    public async Task<string> TranscribeAsync(ModelConfig cfg, byte[] wavBytes, string fileName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cfg.BaseUrl))
            throw new LlmException("云端语音识别需要先配置模型接口地址。");

        var url = NormalizeBase(cfg.BaseUrl) + "/audio/transcriptions";
        using var form = new MultipartFormDataContent();
        var audio = new ByteArrayContent(wavBytes);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "file", fileName);
        form.Add(new StringContent(string.IsNullOrWhiteSpace(cfg.AsrModel) ? "whisper-1" : cfg.AsrModel), "model");

        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
        AddAuth(req, cfg);
        var text = await SendAsync(req, cfg.RequestTimeoutSeconds, ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        try
        {
            var node = JsonNode.Parse(text);
            if (node is JsonObject obj)
            {
                if (obj["text"] is JsonValue tv && tv.TryGetValue<string>(out var t)) return t.Trim();
                var err = obj["error"]?["message"]?.GetValue<string>();
                if (err != null) throw new LlmException("语音识别接口报错：" + err);
            }
        }
        catch (LlmException) { throw; }
        catch { /* 可能是纯文本结果 */ }
        return text.Trim();
    }

    /// <summary>OpenAI 兼容语音合成（/audio/speech）。</summary>
    public async Task<SpeechAudio> SynthesizeSpeechAsync(ModelConfig cfg, VoiceConfig voice, string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cfg.BaseUrl))
            throw new LlmException("OpenAI 兼容 TTS 需要先配置模型接口地址。");

        var url = NormalizeBase(cfg.BaseUrl) + "/audio/speech";
        var body = new JsonObject
        {
            ["model"] = string.IsNullOrWhiteSpace(voice.OpenAiTtsModel) ? "tts-1" : voice.OpenAiTtsModel,
            ["input"] = text,
            ["voice"] = string.IsNullOrWhiteSpace(voice.OpenAiTtsVoice) ? "alloy" : voice.OpenAiTtsVoice,
            ["speed"] = Math.Clamp(voice.Speed, 0.5, 2.0),
            ["response_format"] = "mp3"
        };
        using var req = CreateJsonRequest(url, cfg, body);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(30, cfg.RequestTimeoutSeconds)));
        HttpResponseMessage resp;
        try { resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new LlmException("语音合成请求超时。"); }
        catch (HttpRequestException ex) { throw new LlmException("无法连接语音合成接口：" + ex.Message, 0, ex); }

        using (resp)
        {
            var mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (!resp.IsSuccessStatusCode)
            {
                var errText = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                throw BuildHttpError((int)resp.StatusCode, errText);
            }
            if (mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) || mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
            {
                var errText = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                throw BuildHttpError(200, errText);
            }
            var bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            if (bytes.Length == 0) throw new LlmException("语音合成接口返回了空音频。");
            return new SpeechAudio { Data = bytes, ContentType = mediaType.Length > 0 ? mediaType : "audio/mpeg" };
        }
    }

    // ---------- 内部实现 ----------

    private HttpRequestMessage CreateJsonRequest(string url, ModelConfig cfg, JsonObject body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(ConfigStore.JsonOptions), Encoding.UTF8, "application/json")
        };
        AddAuth(req, cfg);
        return req;
    }

    private static void AddAuth(HttpRequestMessage req, ModelConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.ApiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.ApiKey);
    }

    private async Task<string> SendAsync(HttpRequestMessage req, int timeoutSeconds, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 10, 300)));
        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw BuildHttpError((int)resp.StatusCode, text);
            return text;
        }
        catch (LlmException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LlmException($"模型响应超时（超过 {timeoutSeconds} 秒）。");
        }
        catch (HttpRequestException ex)
        {
            throw new LlmException("无法连接模型接口：" + ex.Message + "。请检查 BaseUrl、网络或代理设置。", 0, ex);
        }
    }

    private static JsonArray BuildMessages(IReadOnlyList<ChatMessage> messages)
    {
        var arr = new JsonArray();
        foreach (var m in messages)
        {
            var obj = new JsonObject { ["role"] = m.Role };
            if (m.Role == "assistant" && m.ToolCalls is { Count: > 0 })
            {
                obj["content"] = m.Content ?? string.Empty;
                var calls = new JsonArray();
                foreach (var tc in m.ToolCalls)
                {
                    calls.Add(new JsonObject
                    {
                        ["id"] = tc.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = tc.Name, ["arguments"] = tc.Arguments }
                    });
                }
                obj["tool_calls"] = calls;
            }
            else if (m.Role == "tool")
            {
                obj["tool_call_id"] = m.ToolCallId ?? string.Empty;
                obj["content"] = m.Content ?? string.Empty;
            }
            else if (m.HasImages)
            {
                var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = m.Content ?? string.Empty } };
                foreach (var img in m.ImageDataUrls!)
                    content.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = img } });
                obj["content"] = content;
            }
            else
            {
                obj["content"] = m.Content ?? string.Empty;
            }
            arr.Add(obj);
        }
        return arr;
    }

    private static string? ReadContent(JsonNode? node)
    {
        if (node == null) return null;
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        if (node is JsonArray arr)
        {
            var sb = new StringBuilder();
            foreach (var part in arr)
            {
                var t = part?["text"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(t)) sb.Append(t);
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }
        return node.ToJsonString();
    }

    public static string NormalizeBase(string baseUrl)
    {
        var b = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (b.Length == 0) return b;
        foreach (var suffix in new[] { "/chat/completions", "/audio/speech", "/audio/transcriptions" })
        {
            if (b.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                b = b[..^suffix.Length];
                break;
            }
        }
        if (!Uri.TryCreate(b, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            throw new LlmException("BaseUrl 格式不正确，应类似 https://api.openai.com/v1");
        if (uri.AbsolutePath is "" or "/")
            b += "/v1";
        return b.TrimEnd('/');
    }

    private static LlmException BuildHttpError(int status, string body)
    {
        string detail = string.Empty;
        try
        {
            var node = JsonNode.Parse(body);
            detail = node?["error"]?["message"]?.GetValue<string>()
                     ?? node?["message"]?.GetValue<string>()
                     ?? node?["error"]?.ToJsonString()
                     ?? body;
        }
        catch { detail = body; }
        detail = (detail ?? string.Empty).Replace('\n', ' ').Replace('\r', ' ').Trim();
        if (detail.Length > 300) detail = detail[..300] + "…";

        var prefix = status switch
        {
            401 => "API Key 无效或未授权（401）",
            403 => "没有访问权限（403）",
            404 => "接口地址或模型名不正确（404）",
            429 => "请求过于频繁或额度不足（429）",
            >= 500 => $"模型服务暂时不可用（{status}）",
            _ => $"模型接口返回错误（{status}）"
        };
        return new LlmException(detail.Length > 0 ? $"{prefix}：{detail}" : prefix, status);
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max] + "…");
}