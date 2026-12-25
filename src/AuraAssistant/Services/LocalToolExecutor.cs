using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AuraAssistant.Core;

namespace AuraAssistant.Services;

/// <summary>本地电脑工具执行器（供大模型 function calling 调用）。</summary>
public sealed class LocalToolExecutor : IToolExecutor
{
    private readonly Func<AppConfig> _getConfig;
    private readonly LlmClient _llm;
    private readonly ScreenCaptureService _screen;
    private readonly List<string> _pendingImages = new();
    private readonly object _gate = new();

    public LocalToolExecutor(Func<AppConfig> getConfig, LlmClient llm, ScreenCaptureService screen)
    {
        _getConfig = getConfig;
        _llm = llm;
        _screen = screen;
    }

    public IReadOnlyList<string> TakePendingImages()
    {
        lock (_gate)
        {
            var copy = _pendingImages.ToList();
            _pendingImages.Clear();
            return copy;
        }
    }

    public async Task<ToolExecutionResult> ExecuteAsync(ToolCall call, CancellationToken ct)
    {
        JsonObject args;
        try
        {
            args = string.IsNullOrWhiteSpace(call.Arguments)
                ? new JsonObject()
                : JsonNode.Parse(call.Arguments) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new ToolExecutionResult { Ok = false, Content = Fail("工具参数不是合法的 JSON 对象") };
        }

        try
        {
            var content = await DispatchAsync(call.Name, args, ct).ConfigureAwait(false);
            bool ok = !content.Contains("\"ok\":false", StringComparison.Ordinal);
            return new ToolExecutionResult { Ok = ok, Content = content };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Error($"Tool '{call.Name}' failed", ex);
            return new ToolExecutionResult { Ok = false, Content = Fail(ex.Message) };
        }
    }

    private async Task<string> DispatchAsync(string name, JsonObject args, CancellationToken ct)
    {
        switch (name)
        {
            case ToolCatalog.OpenApp:
            {
                var app = Str(args, "app");
                if (app.Length == 0) return Fail("缺少参数 app");
                var r = AppLauncher.Open(app, _getConfig().CustomApps);
                return Ok(new { ok = r.Ok, message = r.Message, error = r.Ok ? null : r.Message });
            }
            case ToolCatalog.CloseApp:
            {
                var proc = Str(args, "process");
                if (proc.Length == 0) return Fail("缺少参数 process");
                var r = AppLauncher.Close(proc);
                return Ok(new { ok = r.Ok, message = r.Message, error = r.Ok ? null : r.Message });
            }
            case ToolCatalog.OpenUrl:
            {
                var url = Str(args, "url");
                var opened = OpenUrlCore(url, out var finalUrl, out var error);
                return opened ? Ok(new { ok = true, message = "已打开 " + finalUrl }) : Fail(error);
            }
            case ToolCatalog.OpenPath:
            {
                var path = Str(args, "path");
                if (path.Length == 0) return Fail("缺少参数 path");
                if (!File.Exists(path) && !Directory.Exists(path)) return Fail("路径不存在：" + path);
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return Ok(new { ok = true, message = "已打开 " + path });
            }
            case ToolCatalog.SetVolume:
                return await Task.FromResult(SetVolumeTool(args));
            case ToolCatalog.MediaControl:
            {
                var action = Str(args, "action").ToLowerInvariant();
                if (action is not ("play_pause" or "play" or "pause" or "next" or "previous" or "stop"))
                    return Fail("action 只能是 play_pause、play、pause、next、previous、stop");
                SystemControls.SendMediaKey(action);
                var note = action is "play" or "pause" ? "（Windows 播放键为切换语义）" : "";
                return Ok(new { ok = true, message = "已发送媒体控制：" + action + note });
            }
            case ToolCatalog.PressHotkey:
            {
                var keys = Str(args, "keys");
                if (keys.Length == 0) return Fail("缺少参数 keys");
                if (!Win32.SendHotkey(keys)) return Fail($"无法识别快捷键“{keys}”，示例：win+d、ctrl+shift+s、alt+tab、enter");
                await Task.Delay(120, ct).ConfigureAwait(false);
                return Ok(new { ok = true, message = "已发送快捷键 " + keys });
            }
            case ToolCatalog.TypeText:
                return await TypeTextAsync(args, ct).ConfigureAwait(false);
            case ToolCatalog.Click:
                return await ClickAsync(args, ct).ConfigureAwait(false);
            case ToolCatalog.MoveMouse:
            {
                var x = Int(args, "x"); var y = Int(args, "y");
                if (x == null || y == null) return Fail("缺少参数 x 或 y（0-1000 归一化坐标）");
                var (w, h) = Win32.GetPrimaryScreenSize();
                int px = NormToPixel(x.Value, w), py = NormToPixel(y.Value, h);
                Win32.SetCursorPos(px, py);
                await Task.Delay(40, ct).ConfigureAwait(false);
                return Ok(new { ok = true, message = $"鼠标已移动到 ({Math.Clamp(x.Value, 0, 1000)}, {Math.Clamp(y.Value, 0, 1000)})（{px},{py} 像素）" });
            }
            case ToolCatalog.Scroll:
            {
                var amount = Int(args, "amount");
                if (amount == null) return Fail("缺少参数 amount（120 为一格）");
                Win32.mouse_event(Win32.MOUSEEVENTF_WHEEL, 0, 0, Math.Clamp(amount.Value, -12000, 12000), UIntPtr.Zero);
                await Task.Delay(80, ct).ConfigureAwait(false);
                return Ok(new { ok = true, message = $"已滚动 {amount.Value}（120 为一格）" });
            }
            case ToolCatalog.TakeScreenshot:
            {
                var shot = _screen.Capture();
                lock (_gate) _pendingImages.Add(shot.DataUrl);
                return Ok(new
                {
                    ok = true,
                    path = shot.Path,
                    screen_width = shot.ScreenWidth,
                    screen_height = shot.ScreenHeight,
                    image_width = shot.ImageWidth,
                    image_height = shot.ImageHeight,
                    message = "已截取主屏幕。下一轮你会收到这张截图图片，click 坐标请继续使用 0-1000 归一化坐标。"
                });
            }
            case ToolCatalog.ReadScreen:
                return await ReadScreenAsync(args, ct).ConfigureAwait(false);
            case ToolCatalog.ListWindows:
            {
                var list = Win32.ListVisibleWindows(25);
                return Ok(new
                {
                    ok = true,
                    windows = list.Select(w => new { title = Truncate(w.Title, 70), process = w.ProcessName }).ToArray()
                });
            }
            case ToolCatalog.ControlWindow:
            {
                var action = Str(args, "action").ToLowerInvariant();
                var title = Str(args, "title");
                if (title.Length == 0) return Fail("缺少参数 title（窗口标题关键词）");
                var win = Win32.FindWindowByTitle(title);
                if (win == null) return Fail($"没有找到标题包含「{title}」的可见窗口，可以先用 list_windows 查看。");
                switch (action)
                {
                    case "focus":
                        Win32.ForceForeground(win.Handle);
                        break;
                    case "minimize":
                        Win32.ShowWindow(win.Handle, Win32.SW_MINIMIZE);
                        break;
                    case "maximize":
                        Win32.ShowWindow(win.Handle, Win32.SW_MAXIMIZE);
                        Win32.ForceForeground(win.Handle);
                        break;
                    case "restore":
                        Win32.ShowWindow(win.Handle, Win32.IsIconic(win.Handle) ? Win32.SW_RESTORE : Win32.SW_SHOWNORMAL);
                        Win32.ForceForeground(win.Handle);
                        break;
                    case "close":
                        Win32.PostMessage(win.Handle, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                        break;
                    default:
                        return Fail("action 只能是 focus、minimize、maximize、restore、close");
                }
                await Task.Delay(150, ct).ConfigureAwait(false);
                return Ok(new { ok = true, message = $"已对窗口「{Truncate(win.Title, 40)}」执行 {action}" });
            }
            case ToolCatalog.Clipboard:
            {
                var action = Str(args, "action").ToLowerInvariant();
                if (action == "get")
                {
                    var text = SystemControls.GetClipboardText();
                    return Ok(new { ok = true, text = Truncate(text, 6000), message = text.Length == 0 ? "剪贴板里没有文字" : "已读取剪贴板文字" });
                }
                if (action == "set")
                {
                    var text = Str(args, "text");
                    if (text.Length == 0) return Fail("action=set 时需要传 text");
                    return SystemControls.SetClipboardText(text)
                        ? Ok(new { ok = true, message = "已写入剪贴板" })
                        : Fail("写入剪贴板失败");
                }
                return Fail("action 只能是 get 或 set");
            }
            case ToolCatalog.LockScreen:
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
                bool ok = Win32.LockWorkStation();
                return Ok(new { ok, message = ok ? "已锁定电脑" : "锁定电脑失败" });
            }
            case ToolCatalog.Wait:
            {
                var sec = Num(args, "seconds") ?? 1.0;
                sec = Math.Clamp(sec, 0.2, 5.0);
                await Task.Delay((int)(sec * 1000), ct).ConfigureAwait(false);
                return Ok(new { ok = true, message = $"已等待 {sec:0.0} 秒" });
            }
            default:
                return Fail("未知工具：" + name);
        }
    }

    private string SetVolumeTool(JsonObject args)
    {
        var level = Int(args, "level");
        var delta = Int(args, "delta");
        var mute = Bool(args, "mute");
        if (level == null && delta == null && mute == null)
            return Fail("至少提供 level、delta 或 mute 之一");
        var (newLevel, newMute, message) = SystemControls.SetVolume(level, delta, mute);
        return Ok(new { ok = true, level = newLevel, muted = newMute, message });
    }

    private async Task<string> TypeTextAsync(JsonObject args, CancellationToken ct)
    {
        var text = Str(args, "text");
        if (text.Length == 0) return Fail("缺少参数 text");

        string? old = SystemControls.OnUi(() =>
        {
            try { return System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : null; }
            catch { return null; }
        });
        if (!SystemControls.SetClipboardText(text)) return Fail("无法写入剪贴板，输入失败");

        Win32.SendHotkey("ctrl+v");
        await Task.Delay(350, ct).ConfigureAwait(false);

        if (old != null && old.Length < 5000)
        {
            SystemControls.OnUi(() =>
            {
                try
                {
                    if (System.Windows.Clipboard.ContainsText() && System.Windows.Clipboard.GetText() == text)
                        System.Windows.Clipboard.SetText(old);
                }
                catch { }
            });
        }
        return Ok(new { ok = true, message = $"已在当前窗口输入 {text.Length} 个字符" });
    }

    private async Task<string> ClickAsync(JsonObject args, CancellationToken ct)
    {
        var x = Int(args, "x");
        var y = Int(args, "y");
        var button = Str(args, "button").ToLowerInvariant();
        var dbl = Bool(args, "double") ?? false;
        if (button.Length == 0) button = "left";
        if (button is not ("left" or "right")) return Fail("button 只能是 left 或 right");

        var (w, h) = Win32.GetPrimaryScreenSize();
        string where;
        if (x.HasValue || y.HasValue)
        {
            if (!x.HasValue || !y.HasValue) return Fail("x 和 y 必须同时提供（0-1000 归一化坐标），或者都不提供");
            int px = NormToPixel(x.Value, w), py = NormToPixel(y.Value, h);
            Win32.SetCursorPos(px, py);
            await Task.Delay(50, ct).ConfigureAwait(false);
            where = $"({Math.Clamp(x.Value, 0, 1000)}, {Math.Clamp(y.Value, 0, 1000)}) → 像素 ({px}, {py})";
        }
        else
        {
            Win32.GetCursorPos(out var pos);
            where = $"当前位置 ({pos.X}, {pos.Y})";
        }

        if (button == "right") Win32.RightClick();
        else Win32.LeftClick(dbl);
        await Task.Delay(140, ct).ConfigureAwait(false);
        return Ok(new { ok = true, message = $"已{(button == "right" ? "右键" : dbl ? "双击" : "左键")}点击 {where}" });
    }

    private async Task<string> ReadScreenAsync(JsonObject args, CancellationToken ct)
    {
        var question = Str(args, "question");
        if (question.Length == 0) question = "请描述当前屏幕上的内容和正在运行的界面。";
        var cfg = _getConfig();
        if (!cfg.Model.IsConfigured)
            return Fail("读屏需要先在设置里配置支持视觉的模型接口（BaseUrl、ApiKey、VisionModel）。");

        var shot = _screen.Capture();
        var prompt =
            "你是一个 Windows 屏幕理解助手。请看这张主屏幕截图，用简洁、准确的中文回答问题。\n" +
            "问题：" + question + "\n" +
            "如果问题要求定位按钮、输入框等控件，请说明它的位置，并给出相对整张截图左上角的 0-1000 归一化坐标（左上角 0,0，右下角 1000,1000）。" +
            $"截图尺寸 {shot.ImageWidth}x{shot.ImageHeight}，对应实际主屏幕 {shot.ScreenWidth}x{shot.ScreenHeight}。";
        var text = await _llm.DescribeImageAsync(cfg.Model, prompt, shot.DataUrl, ct).ConfigureAwait(false);
        return Ok(new
        {
            ok = true,
            description = text,
            screen_width = shot.ScreenWidth,
            screen_height = shot.ScreenHeight,
            screenshot_path = shot.Path
        });
    }

    private static bool OpenUrlCore(string rawUrl, out string finalUrl, out string error)
    {
        finalUrl = (rawUrl ?? string.Empty).Trim();
        error = string.Empty;
        if (finalUrl.Length == 0) { error = "缺少 url"; return false; }
        if (!finalUrl.Contains("://", StringComparison.Ordinal)) finalUrl = "https://" + finalUrl;
        if (!Uri.TryCreate(finalUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
        {
            error = "网址格式不正确：" + rawUrl;
            return false;
        }
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            error = "打开网址失败：" + ex.Message;
            return false;
        }
    }

    private static int NormToPixel(int norm, int dim)
    {
        double n = Math.Clamp(norm, 0, 1000) / 1000.0;
        return (int)Math.Round(n * Math.Max(1, dim - 1));
    }

    private static string Ok(object o) => JsonSerializer.Serialize(o, ConfigStore.JsonOptions);
    private static string Fail(string message) => JsonSerializer.Serialize(new { ok = false, error = message }, ConfigStore.JsonOptions);

    private static string Str(JsonObject o, string key)
    {
        if (!o.TryGetPropertyValue(key, out var n) || n == null) return string.Empty;
        if (n is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s.Trim();
            return n.ToString().Trim();
        }
        return string.Empty;
    }

    private static int? Int(JsonObject o, string key)
    {
        if (!o.TryGetPropertyValue(key, out var n) || n == null) return null;
        if (n is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d)) return (int)Math.Round(d);
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p)) return p;
        }
        return null;
    }

    private static double? Num(JsonObject o, string key)
    {
        if (!o.TryGetPropertyValue(key, out var n) || n == null) return null;
        if (n is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<string>(out var s) && double.TryParse(s, out var p)) return p;
        }
        return null;
    }

    private static bool? Bool(JsonObject o, string key)
    {
        if (!o.TryGetPropertyValue(key, out var n) || n == null) return null;
        if (n is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<string>(out var s))
            {
                if (bool.TryParse(s, out var b2)) return b2;
                if (s is "1" or "true" or "是") return true;
                if (s is "0" or "false" or "否") return false;
            }
        }
        return null;
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max] + "…");
}