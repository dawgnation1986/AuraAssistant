using System.Text.Json;
using System.Text.Json.Nodes;

namespace AuraAssistant.Core;

/// <summary>暴露给大模型的工具清单（OpenAI function calling 格式）。</summary>
public static class ToolCatalog
{
    public const string OpenApp = "open_app";
    public const string CloseApp = "close_app";
    public const string OpenUrl = "open_url";
    public const string OpenPath = "open_path";
    public const string SetVolume = "set_volume";
    public const string MediaControl = "media_control";
    public const string PressHotkey = "press_hotkey";
    public const string TypeText = "type_text";
    public const string Click = "click";
    public const string MoveMouse = "move_mouse";
    public const string Scroll = "scroll";
    public const string TakeScreenshot = "take_screenshot";
    public const string ReadScreen = "read_screen";
    public const string ListWindows = "list_windows";
    public const string ControlWindow = "control_window";
    public const string Clipboard = "clipboard";
    public const string LockScreen = "lock_screen";
    public const string Wait = "wait";

    private sealed record ToolDef(string Name, string Title, string Description, Dictionary<string, object?>? Properties, string[]? Required);

    private static readonly ToolDef[] Definitions =
    {
        new(OpenApp, "打开应用",
            "打开 Windows 应用。app 传中文名或别名即可（如 微信、浏览器、记事本、计算器、设置、资源管理器、终端），程序会优先匹配用户在设置里自定义的应用路径，其次查找开始菜单快捷方式和常见安装路径。",
            new() { ["app"] = Prop("string", "应用名称或别名") }, new[] { "app" }),

        new(CloseApp, "关闭应用",
            "关闭正在运行的应用。process 可以是中文别名（微信、浏览器、记事本、计算器、QQ、网易云音乐）或进程名（notepad、msedge）。",
            new() { ["process"] = Prop("string", "应用别名或进程名") }, new[] { "process" }),

        new(OpenUrl, "打开网址",
            "用默认浏览器打开一个网址。",
            new() { ["url"] = Prop("string", "完整网址，如 https://www.bilibili.com") }, new[] { "url" }),

        new(OpenPath, "打开路径",
            "用默认程序打开本地文件或文件夹路径。",
            new() { ["path"] = Prop("string", "绝对路径，如 D:\\\\资料\\\\报告.pdf") }, new[] { "path" }),

        new(SetVolume, "调节音量",
            "设置或调节系统主音量 / 静音。level 是 0-100 的目标音量；delta 是相对增减（如 -10 调低 10、+10 调高 10）；mute 为 true 静音、false 取消静音。至少提供一个参数。",
            new()
            {
                ["level"] = Prop("integer", "目标音量 0-100", 0, 100),
                ["delta"] = Prop("integer", "相对增减，如 10 或 -10", -100, 100),
                ["mute"] = Prop("boolean", "true 静音，false 取消静音")
            }, null),

        new(MediaControl, "控制媒体播放",
            "控制当前媒体播放（播放/暂停/切歌）。action 取值：play_pause（播放暂停切换）、play、pause、next（下一首）、previous（上一首）、stop。",
            new() { ["action"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = new[] { "play_pause", "play", "pause", "next", "previous", "stop" }, ["description"] = "媒体控制动作" } },
            new[] { "action" }),

        new(PressHotkey, "发送快捷键",
            "按下组合快捷键，键名用 + 连接，例如 'win+d'、'ctrl+c'、'ctrl+v'、'alt+tab'、'alt+f4'、'ctrl+shift+esc'、'enter'、'esc'、'f5'。支持 ctrl/alt/shift/win 与字母、数字、方向键、f1-f12 等。",
            new() { ["keys"] = Prop("string", "快捷键组合，如 ctrl+shift+s") }, new[] { "keys" }),

        new(TypeText, "输入文字",
            "在当前拥有焦点的窗口输入文字（通过剪贴板粘贴，支持中文）。会插入到光标处或替换选中内容；输入前可先用 click 点击目标输入框。",
            new() { ["text"] = Prop("string", "要输入的文字") }, new[] { "text" }),

        new(Click, "点击鼠标",
            "点击屏幕。x、y 是相对主屏幕左上角的 0-1000 归一化坐标（左上角 0,0，右下角 1000,1000）；不传坐标则点击鼠标当前位置。button 为 left（默认）或 right；double=true 表示双击。",
            new()
            {
                ["x"] = Prop("integer", "归一化横坐标 0-1000（左到右）", 0, 1000),
                ["y"] = Prop("integer", "归一化纵坐标 0-1000（上到下）", 0, 1000),
                ["button"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = new[] { "left", "right" }, ["description"] = "鼠标按键，默认 left" },
                ["double"] = Prop("boolean", "是否双击")
            }, null),

        new(MoveMouse, "移动鼠标",
            "把鼠标移动到主屏幕归一化坐标 x、y（0-1000）。",
            new() { ["x"] = Prop("integer", "归一化横坐标 0-1000", 0, 1000), ["y"] = Prop("integer", "归一化纵坐标 0-1000", 0, 1000) },
            new[] { "x", "y" }),

        new(Scroll, "滚动页面",
            "滚动鼠标滚轮。amount 以 120 为一格：正数向上滚动，负数向下滚动（例如 3 格=360，-5 格=-600）。",
            new() { ["amount"] = Prop("integer", "滚动量，正数向上，负数向下", -12000, 12000) }, new[] { "amount" }),

        new(TakeScreenshot, "截取屏幕",
            "截取当前主屏幕并保存。执行后你会在下一轮收到这张截图，可据此识别界面元素；再用 click、type_text 等操作。坐标始终使用 0-1000 归一化坐标。",
            new(), null),

        new(ReadScreen, "识别屏幕内容",
            "截取当前主屏幕并让视觉模型看图后回答问题，返回文字描述。适合回答“屏幕上写的什么”“现在是什么界面”“帮我找一下某个按钮在哪”。question 是具体的问题。",
            new() { ["question"] = Prop("string", "想从屏幕画面中了解的问题") }, new[] { "question" }),

        new(ListWindows, "查看打开的窗口",
            "列出当前可见的顶层窗口标题和进程名。",
            new(), null),

        new(ControlWindow, "操作窗口",
            "按窗口标题关键词操作窗口。action 取值：focus（切到前台）、minimize、maximize、restore（还原）、close（关闭）。title 为窗口标题中包含的关键词。",
            new()
            {
                ["action"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = new[] { "focus", "minimize", "maximize", "restore", "close" }, ["description"] = "窗口操作" },
                ["title"] = Prop("string", "窗口标题关键词")
            },
            new[] { "action", "title" }),

        new(Clipboard, "剪贴板",
            "读写系统剪贴板。action=get 读取剪贴板中的文字；action=set 并传 text 把文字写入剪贴板。",
            new()
            {
                ["action"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = new[] { "get", "set" }, ["description"] = "get 读取，set 写入" },
                ["text"] = Prop("string", "写入剪贴板的文字（action=set 时必填）")
            },
            new[] { "action" }),

        new(LockScreen, "锁定电脑", "锁定电脑屏幕（Win+L）。", new(), null),

        new(Wait, "等待", "等待指定秒数（0.2-5 秒），用于等待应用启动或界面切换。",
            new() { ["seconds"] = new Dictionary<string, object?> { ["type"] = "number", ["minimum"] = 0.2, ["maximum"] = 5, ["description"] = "等待秒数" } },
            new[] { "seconds" })
    };

    private static Dictionary<string, object?> Prop(string type, string description, int? minimum = null, int? maximum = null)
    {
        var d = new Dictionary<string, object?> { ["type"] = type, ["description"] = description };
        if (minimum.HasValue) d["minimum"] = minimum.Value;
        if (maximum.HasValue) d["maximum"] = maximum.Value;
        return d;
    }

    public static IReadOnlyList<string> Names => Definitions.Select(d => d.Name).ToArray();

    public static string GetTitle(string name) => Definitions.FirstOrDefault(d => d.Name == name)?.Title ?? name;

    public static JsonArray BuildOpenAiTools()
    {
        var arr = new JsonArray();
        foreach (var def in Definitions)
        {
            var properties = new JsonObject();
            if (def.Properties != null)
            {
                foreach (var kv in def.Properties)
                    properties[kv.Key] = JsonSerializer.SerializeToNode(kv.Value, ConfigStore.JsonOptions);
            }

            var parameters = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["additionalProperties"] = false
            };
            if (def.Required is { Length: > 0 })
                parameters["required"] = new JsonArray(def.Required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray());

            var fn = new JsonObject
            {
                ["name"] = def.Name,
                ["description"] = def.Description,
                ["parameters"] = parameters
            };
            arr.Add(new JsonObject { ["type"] = "function", ["function"] = fn });
        }
        return arr;
    }
}