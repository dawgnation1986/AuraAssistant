using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AuraAssistant.Core;
using Xunit;

namespace AuraAssistant.Core.Tests;

public class LlmAndBrainTests
{
    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses;
        public List<string> RequestBodies { get; } = new();
        public List<HttpRequestMessage> Requests { get; } = new();
        public FakeHandler(params (HttpStatusCode, string)[] responses) => _responses = new Queue<(HttpStatusCode, string)>(responses);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            RequestBodies.Add(request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            var (status, body) = _responses.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class MockTools : IToolExecutor
    {
        public List<ToolCall> Calls { get; } = new();
        private readonly List<string> _pending = new();
        public Task<ToolExecutionResult> ExecuteAsync(ToolCall call, CancellationToken ct)
        {
            Calls.Add(call);
            if (call.Name == ToolCatalog.TakeScreenshot) _pending.Add("data:image/jpeg;base64,AAAA");
            return Task.FromResult(new ToolExecutionResult { Ok = true, Content = "{\"ok\":true,\"message\":\"done\"}" });
        }
        public IReadOnlyList<string> TakePendingImages()
        {
            var list = _pending.ToList();
            _pending.Clear();
            return list;
        }
    }

    private static AppConfig Cfg() => new()
    {
        Model = new ModelConfig { BaseUrl = "https://api.example.com/v1", ApiKey = "sk-test", ChatModel = "chat-x", VisionModel = "vision-y" }
    };

    [Fact]
    public async Task Chat_ParsesToolCallsAndFinalContent()
    {
        var h = new FakeHandler(
            (HttpStatusCode.OK, """{"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[{"id":"c1","type":"function","function":{"name":"open_app","arguments":"{\"app\":\"微信\"}"}}]},"finish_reason":"tool_calls"}]}"""),
            (HttpStatusCode.OK, """{"choices":[{"message":{"role":"assistant","content":"已经帮你打开微信了。"},"finish_reason":"stop"}]}"""));
        var llm = new LlmClient(new HttpClient(h));

        var tools = new MockTools();
        var brain = new AssistantBrain(llm);
        var result = await brain.RunAsync(Cfg(), "打开微信", tools, 1920, 1080);

        Assert.Equal("已经帮你打开微信了。", result.Reply);
        Assert.Single(tools.Calls);
        Assert.Equal("open_app", tools.Calls[0].Name);
        Assert.Contains("\"app\":\"微信\"", tools.Calls[0].Arguments);
        Assert.Equal(2, result.Rounds);
        Assert.Equal(2, brain.HistoryCount);

        var firstReq = JsonNode.Parse(h.RequestBodies[0])!;
        Assert.Equal("chat-x", firstReq["model"]!.GetValue<string>());
        Assert.NotNull(firstReq["tools"]);
        Assert.Equal("auto", firstReq["tool_choice"]!.GetValue<string>());
        var secondReq = JsonNode.Parse(h.RequestBodies[1])!;
        var msgs = secondReq["messages"]!.AsArray();
        Assert.Contains(msgs, m => m!["role"]!.GetValue<string>() == "tool" && m["tool_call_id"]!.GetValue<string>() == "c1");
    }

    [Fact]
    public async Task Brain_ExecutesMultipleToolCallsInOneTurn_InOrder()
    {
        var h = new FakeHandler(
            (HttpStatusCode.OK, """
            {"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[
              {"id":"a","type":"function","function":{"name":"open_app","arguments":"{\"app\":\"浏览器\"}"}},
              {"id":"b","type":"function","function":{"name":"set_volume","arguments":"{\"level\":30}"}},
              {"id":"c","type":"function","function":{"name":"take_screenshot","arguments":"{}"}}
            ]},"finish_reason":"tool_calls"}]}
            """),
            (HttpStatusCode.OK, """{"choices":[{"message":{"role":"assistant","content":"都办好了。"},"finish_reason":"stop"}]}"""));
        var llm = new LlmClient(new HttpClient(h));
        var tools = new MockTools();
        var brain = new AssistantBrain(llm);
        var titles = new List<string>();
        var result = await brain.RunAsync(Cfg(), "打开浏览器，音量调到30，然后截屏", tools, 1920, 1080, t => titles.Add(t));

        Assert.Equal(new[] { "open_app", "set_volume", "take_screenshot" }, tools.Calls.Select(c => c.Name));
        Assert.Equal(3, result.ToolCallCount);
        Assert.Equal(new[] { "打开应用", "调节音量", "截取屏幕" }, titles);

        // 第二轮请求应带上截图（使用 VisionModel）以及 tool 结果
        var second = JsonNode.Parse(h.RequestBodies[1])!;
        Assert.Equal("vision-y", second["model"]!.GetValue<string>());
        var msgs = second["messages"]!.AsArray();
        Assert.Contains(msgs, m => m!["role"]!.GetValue<string>() == "user" && m["content"] is JsonArray);
    }

    [Fact]
    public async Task Chat_UsesVisionModel_WhenImagesPresent_AndNormalizesBaseUrl()
    {
        var h = new FakeHandler((HttpStatusCode.OK, """{"choices":[{"message":{"role":"assistant","content":"屏幕上是一个浏览器。"},"finish_reason":"stop"}]}"""));
        var llm = new LlmClient(new HttpClient(h));
        var cfg = Cfg();
        cfg.Model.BaseUrl = "https://api.example.com";
        var text = await llm.DescribeImageAsync(cfg.Model, "屏幕上是什么", "data:image/jpeg;base64,AAAA", CancellationToken.None);
        Assert.Contains("浏览器", text);
        Assert.Equal("https://api.example.com/v1/chat/completions", h.Requests[0].RequestUri!.ToString());
        Assert.Equal("vision-y", JsonNode.Parse(h.RequestBodies[0])!["model"]!.GetValue<string>());
        Assert.Equal("Bearer", h.Requests[0].Headers.Authorization!.Scheme);
        Assert.Equal("sk-test", h.Requests[0].Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task Chat_401_ThrowsFriendlyLlmException()
    {
        var h = new FakeHandler((HttpStatusCode.Unauthorized, """{"error":{"message":"Incorrect API key provided"}}"""));
        var llm = new LlmClient(new HttpClient(h));
        var ex = await Assert.ThrowsAsync<LlmException>(() => llm.ChatAsync(Cfg().Model, new[] { ChatMessage.User("hi") }, null, CancellationToken.None));
        Assert.Equal(401, ex.StatusCode);
        Assert.Contains("API Key", ex.Message);
        Assert.Contains("Incorrect API key", ex.Message);
    }

    [Fact]
    public async Task History_IsTrimmedAndCleared()
    {
        var h = new FakeHandler(
            (HttpStatusCode.OK, """{"choices":[{"message":{"role":"assistant","content":"1"},"finish_reason":"stop"}]}"""),
            (HttpStatusCode.OK, """{"choices":[{"message":{"role":"assistant","content":"2"},"finish_reason":"stop"}]}"""),
            (HttpStatusCode.OK, """{"choices":[{"message":{"role":"assistant","content":"3"},"finish_reason":"stop"}]}"""));
        var llm = new LlmClient(new HttpClient(h));
        var cfg = Cfg();
        cfg.Model.MaxHistoryMessages = 2;
        var brain = new AssistantBrain(llm);
        var tools = new MockTools();
        await brain.RunAsync(cfg, "q1", tools, 1920, 1080);
        await brain.RunAsync(cfg, "q2", tools, 1920, 1080);
        await brain.RunAsync(cfg, "q3", tools, 1920, 1080);
        Assert.Equal(2, brain.HistoryCount);
        // 第三次请求只应包含 system + 最近 2 条历史 + 当前 user
        var msgs = JsonNode.Parse(h.RequestBodies[2])!["messages"]!.AsArray();
        Assert.Equal(4, msgs.Count);
        Assert.Equal("q2", msgs[1]!["content"]!.GetValue<string>());
        Assert.Equal("q3", msgs[3]!["content"]!.GetValue<string>());
        brain.ClearHistory();
        Assert.Equal(0, brain.HistoryCount);
    }

    [Fact]
    public async Task Transcribe_ParsesTextAndSendsMultipart()
    {
        var h = new FakeHandler((HttpStatusCode.OK, """{"text":"你好小豆"}"""));
        var llm = new LlmClient(new HttpClient(h));
        var text = await llm.TranscribeAsync(Cfg().Model, new byte[] { 1, 2, 3 }, "a.wav", CancellationToken.None);
        Assert.Equal("你好小豆", text);
        Assert.Equal("https://api.example.com/v1/audio/transcriptions", h.Requests[0].RequestUri!.ToString());
        Assert.Contains("whisper-1", h.RequestBodies[0]);
    }

    [Fact]
    public void Config_RoundTrip_And_BrokenBackup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aura-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "config.json");
        var cfg = ConfigStore.Load(path);
        Assert.True(File.Exists(path));
        cfg.Voice.Provider = "openai";
        cfg.Voice.Speed = 1.3;
        cfg.Model.BaseUrl = "https://api.openai.com/v1";
        ConfigStore.Save(path, cfg);
        var loaded = ConfigStore.Load(path);
        Assert.Equal("openai", loaded.Voice.Provider);
        Assert.Equal(1.3, loaded.Voice.Speed);
        Assert.Equal("https://api.openai.com/v1", loaded.Model.BaseUrl);

        File.WriteAllText(path, "{ not json");
        var recovered = ConfigStore.Load(path);
        Assert.Equal("edge", recovered.Voice.Provider);
        Assert.NotEmpty(Directory.GetFiles(dir, "*.bak"));
        Directory.Delete(dir, true);
    }
}