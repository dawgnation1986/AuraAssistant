using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace AuraAssistant.Services;

public sealed class LaunchResult
{
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public string LaunchedName { get; init; } = "";
}

/// <summary>打开/关闭应用：支持中文别名、开始菜单快捷方式搜索、UWP URI 和常见安装路径兜底。</summary>
public static class AppLauncher
{
    private static readonly Dictionary<string, string[]> AppAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["浏览器"] = new[] { "Microsoft Edge", "Google Chrome", "Firefox", "msedge", "chrome" },
        ["默认浏览器"] = new[] { "Microsoft Edge", "Google Chrome", "msedge", "chrome" },
        ["edge"] = new[] { "Microsoft Edge", "msedge" },
        ["微软浏览器"] = new[] { "Microsoft Edge", "msedge" },
        ["chrome"] = new[] { "Google Chrome", "chrome" },
        ["谷歌浏览器"] = new[] { "Google Chrome", "chrome" },
        ["火狐"] = new[] { "Firefox", "firefox" },
        ["firefox"] = new[] { "Firefox", "firefox" },
        ["记事本"] = new[] { "记事本", "Notepad", "notepad.exe" },
        ["notepad"] = new[] { "记事本", "Notepad", "notepad.exe" },
        ["计算器"] = new[] { "计算器", "Calculator", "calc.exe" },
        ["calc"] = new[] { "计算器", "Calculator", "calc.exe" },
        ["画图"] = new[] { "画图", "Paint", "mspaint.exe" },
        ["资源管理器"] = new[] { "文件资源管理器", "explorer.exe" },
        ["文件管理器"] = new[] { "文件资源管理器", "explorer.exe" },
        ["此电脑"] = new[] { "文件资源管理器", "explorer.exe" },
        ["explorer"] = new[] { "文件资源管理器", "explorer.exe" },
        ["终端"] = new[] { "Windows Terminal", "wt.exe", "命令提示符", "cmd.exe" },
        ["windows终端"] = new[] { "Windows Terminal", "wt.exe", "cmd.exe" },
        ["命令提示符"] = new[] { "命令提示符", "cmd.exe" },
        ["cmd"] = new[] { "命令提示符", "cmd.exe" },
        ["powershell"] = new[] { "PowerShell", "powershell.exe" },
        ["任务管理器"] = new[] { "任务管理器", "Task Manager", "taskmgr.exe" },
        ["控制面板"] = new[] { "控制面板", "Control Panel", "control.exe" },
        ["设置"] = new[] { "ms-settings:" },
        ["windows设置"] = new[] { "ms-settings:" },
        ["系统设置"] = new[] { "ms-settings:" },
        ["微软商店"] = new[] { "ms-windows-store:" },
        ["应用商店"] = new[] { "ms-windows-store:" },
        ["商店"] = new[] { "ms-windows-store:" },
        ["相机"] = new[] { "microsoft.windows.camera:" },
        ["照片"] = new[] { "ms-photos:" },
        ["时钟"] = new[] { "ms-clock:" },
        ["闹钟"] = new[] { "ms-clock:" },
        ["日历"] = new[] { "outlookcal:" },
        ["地图"] = new[] { "bingmaps:" },
        ["音乐"] = new[] { "mswindowsmusic:" },
        ["视频"] = new[] { "mswindowsvideo:" },
        ["微信"] = new[] { "微信", "WeChat.exe", "Weixin.exe" },
        ["wechat"] = new[] { "微信", "WeChat.exe", "Weixin.exe" },
        ["qq"] = new[] { "QQ", "QQ.exe" },
        ["腾讯qq"] = new[] { "QQ", "QQ.exe" },
        ["钉钉"] = new[] { "钉钉", "DingTalk.exe" },
        ["网易云音乐"] = new[] { "网易云音乐", "cloudmusic.exe" },
        ["qq音乐"] = new[] { "QQ音乐", "QQMusic.exe" },
        ["qqmusic"] = new[] { "QQ音乐", "QQMusic.exe" },
        ["vscode"] = new[] { "Visual Studio Code", "Code.exe" },
        ["vs code"] = new[] { "Visual Studio Code", "Code.exe" },
        ["visual studio code"] = new[] { "Visual Studio Code", "Code.exe" },
        ["code"] = new[] { "Visual Studio Code", "Code.exe" },
        ["idea"] = new[] { "IntelliJ IDEA", "idea64.exe" },
        ["pycharm"] = new[] { "PyCharm", "pycharm64.exe" },
        ["steam"] = new[] { "Steam", "steam.exe" },
        ["wps"] = new[] { "WPS Office", "wps.exe" },
        ["word"] = new[] { "Word", "WINWORD.EXE" },
        ["excel"] = new[] { "Excel", "EXCEL.EXE" },
        ["powerpoint"] = new[] { "PowerPoint", "POWERPNT.EXE" },
        ["ppt"] = new[] { "PowerPoint", "POWERPNT.EXE" },
        ["飞书"] = new[] { "飞书", "Feishu.exe", "Lark.exe" },
        ["lark"] = new[] { "飞书", "Lark.exe" },
        ["剪映"] = new[] { "剪映", "JianyingPro.exe" },
        ["抖音"] = new[] { "抖音", "douyin.exe" },
        ["b站"] = new[] { "哔哩哔哩", "bilibili.exe" },
        ["哔哩哔哩"] = new[] { "哔哩哔哩", "bilibili.exe" },
        ["bilibili"] = new[] { "哔哩哔哩", "bilibili.exe" },
        ["百度网盘"] = new[] { "百度网盘", "BaiduNetdisk.exe" },
        ["迅雷"] = new[] { "迅雷", "Thunder.exe" },
        ["微信开发者工具"] = new[] { "微信开发者工具", "wechatdevtools.exe" }
    };

    private static readonly Dictionary<string, string[]> ProcessAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["微信"] = new[] { "WeChat", "Weixin" },
        ["wechat"] = new[] { "WeChat", "Weixin" },
        ["qq"] = new[] { "QQ" },
        ["腾讯qq"] = new[] { "QQ" },
        ["浏览器"] = new[] { "msedge", "chrome", "firefox" },
        ["edge"] = new[] { "msedge" },
        ["微软浏览器"] = new[] { "msedge" },
        ["chrome"] = new[] { "chrome" },
        ["谷歌浏览器"] = new[] { "chrome" },
        ["火狐"] = new[] { "firefox" },
        ["记事本"] = new[] { "notepad" },
        ["计算器"] = new[] { "Calculator", "CalculatorApp", "calc" },
        ["网易云音乐"] = new[] { "cloudmusic" },
        ["qq音乐"] = new[] { "QQMusic" },
        ["钉钉"] = new[] { "DingTalk" },
        ["steam"] = new[] { "steam" },
        ["vscode"] = new[] { "Code" },
        ["vs code"] = new[] { "Code" },
        ["word"] = new[] { "WINWORD" },
        ["excel"] = new[] { "EXCEL" },
        ["powerpoint"] = new[] { "POWERPNT" },
        ["ppt"] = new[] { "POWERPNT" },
        ["wps"] = new[] { "wps" },
        ["任务管理器"] = new[] { "Taskmgr" },
        ["飞书"] = new[] { "Feishu", "Lark" },
        ["剪映"] = new[] { "JianyingPro" },
        ["抖音"] = new[] { "douyin" },
        ["b站"] = new[] { "bilibili" },
        ["哔哩哔哩"] = new[] { "bilibili" },
        ["百度网盘"] = new[] { "BaiduNetdisk" },
        ["迅雷"] = new[] { "Thunder" },
        ["pycharm"] = new[] { "pycharm64" },
        ["idea"] = new[] { "idea64" }
    };

    private static readonly Regex UriRx = new(@"^[a-zA-Z][a-zA-Z0-9+.\-]*:", RegexOptions.Compiled);
    private static readonly object CacheGate = new();
    private static List<(string Name, string Path)>? _shortcutCache;
    private static DateTime _shortcutCacheAt = DateTime.MinValue;

    public static LaunchResult Open(string rawName, IReadOnlyDictionary<string, string>? customApps = null)
    {
        var name = CleanName(rawName);
        if (name.Length == 0) return new LaunchResult { Ok = false, Message = "没有说要打开哪个应用。" };

        // 1) 设置里自定义的 APP 路径最优先
        if (customApps != null && customApps.Count > 0 && TryMatchCustomApp(name, customApps, out var customAlias, out var customPath))
        {
            var expanded = Environment.ExpandEnvironmentVariables(customPath.Trim().Trim('"'));
            try
            {
                if (UriRx.IsMatch(expanded) && !Path.IsPathRooted(expanded))
                {
                    if (TryStart(expanded)) return Success(customAlias);
                }
                else if (Directory.Exists(expanded))
                {
                    if (TryStart(expanded)) return Success(customAlias);
                }
                else if (File.Exists(expanded))
                {
                    var psi = new ProcessStartInfo(expanded) { UseShellExecute = true };
                    var dir = Path.GetDirectoryName(expanded);
                    if (!string.IsNullOrEmpty(dir)) psi.WorkingDirectory = dir;
                    Process.Start(psi);
                    return Success(customAlias);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Launch custom app '{customAlias}' failed: {ex.Message}");
            }
            return new LaunchResult
            {
                Ok = false,
                Message = $"自定义应用「{customAlias}」的路径不存在或打不开：{expanded}，请到设置里检查应用路径。"
            };
        }

        var candidates = new List<string>();
        if (AppAliases.TryGetValue(name, out var alias)) candidates.AddRange(alias);
        candidates.Add(name);

        var shortcuts = GetShortcuts();
        foreach (var cand in candidates)
        {
            var token = cand.Trim();
            if (token.Length == 0) continue;

            if (UriRx.IsMatch(token) && !Path.IsPathRooted(token))
            {
                if (TryStart(token)) return Success(DisplayNameFor(name, token));
                continue;
            }

            var searchName = token.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileNameWithoutExtension(token) : token;
            var hit = FindShortcut(shortcuts, searchName, token);
            if (hit.Path.Length > 0 && TryStart(hit.Path))
                return Success(hit.Name.Length > 0 ? hit.Name : DisplayNameFor(name, token));

            if (TryStart(token))
                return Success(DisplayNameFor(name, token));
        }

        if (File.Exists(name) && TryStart(name))
            return Success(Path.GetFileNameWithoutExtension(name));

        return new LaunchResult
        {
            Ok = false,
            Message = $"没有找到应用「{rawName.Trim()}」。可以确认一下名称，或者把程序路径发给我。"
        };
    }

    /// <summary>自定义别名匹配：精确匹配优先，其次互相包含（取最长的别名）。</summary>
    private static bool TryMatchCustomApp(string name, IReadOnlyDictionary<string, string> customApps, out string alias, out string path)
    {
        alias = "";
        path = "";
        foreach (var kv in customApps)
        {
            if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                alias = kv.Key; path = kv.Value; return true;
            }
        }
        int bestLen = 0;
        foreach (var kv in customApps)
        {
            var key = kv.Key;
            if (key.Length < 2) continue;
            bool hit = name.Contains(key, StringComparison.OrdinalIgnoreCase) || key.Contains(name, StringComparison.OrdinalIgnoreCase);
            if (!hit) continue;
            if (key.Length > bestLen)
            {
                bestLen = key.Length; alias = key; path = kv.Value;
            }
        }
        return bestLen > 0;
    }

    private static LaunchResult Success(string launched) => new()
    {
        Ok = true,
        LaunchedName = launched,
        Message = $"已打开应用：{launched}"
    };

    private static string DisplayNameFor(string requested, string token)
    {
        if (AppAliases.ContainsKey(requested)) return requested;
        var n = Path.GetFileNameWithoutExtension(token);
        return n.Length > 0 ? n : token;
    }

    private static string CleanName(string raw)
    {
        var t = (raw ?? string.Empty).Trim().Trim('「', '」', '“', '”', '"', '\'', '。', '，', ',');
        foreach (var suffix in new[] { "这个应用", "这个软件", "这个程序", "客户端", "软件", "应用", "程序" })
        {
            if (t.EndsWith(suffix) && t.Length > suffix.Length) { t = t[..^suffix.Length].Trim(); break; }
        }
        return t;
    }

    private static bool TryStart(string target)
    {
        try
        {
            var psi = new ProcessStartInfo(target) { UseShellExecute = true };
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Launch '{target}' failed: {ex.Message}");
            return false;
        }
    }

    private static List<(string Name, string Path)> GetShortcuts()
    {
        lock (CacheGate)
        {
            if (_shortcutCache != null && DateTime.Now - _shortcutCacheAt < TimeSpan.FromSeconds(60)) return _shortcutCache;
            var list = new List<(string Name, string Path)>();
            var roots = new List<string>();
            try
            {
                var user = Environment.GetFolderPath(Environment.SpecialFolder.StartMenu);
                var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu);
                if (!string.IsNullOrEmpty(user)) roots.Add(Path.Combine(user, "Programs"));
                if (!string.IsNullOrEmpty(common)) roots.Add(Path.Combine(common, "Programs"));
            }
            catch { }

            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
                    {
                        var ext = Path.GetExtension(file).ToLowerInvariant();
                        if (ext is not (".lnk" or ".url" or ".appref-ms")) continue;
                        var name = Path.GetFileNameWithoutExtension(file);
                        if (name.Contains("卸载", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("uninstall", StringComparison.OrdinalIgnoreCase)) continue;
                        list.Add((name, file));
                    }
                }
                catch (Exception ex) { AppLog.Warn("Enumerate start menu failed: " + ex.Message); }
            }

            _shortcutCache = list;
            _shortcutCacheAt = DateTime.Now;
            return list;
        }
    }

    private static (string Name, string Path) FindShortcut(List<(string Name, string Path)> shortcuts, string searchName, string fallbackName)
    {
        (string Name, string Path) best = ("", "");
        int bestScore = int.MaxValue;
        foreach (var s in shortcuts)
        {
            int score;
            if (string.Equals(s.Name, searchName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.Name, fallbackName, StringComparison.OrdinalIgnoreCase)) score = 0;
            else if (s.Name.StartsWith(searchName, StringComparison.OrdinalIgnoreCase)) score = 1;
            else if (s.Name.Contains(searchName, StringComparison.OrdinalIgnoreCase)) score = 2;
            else continue;

            // 同分时优先名字更短的，避免命中到奇怪的长名字快捷方式
            score = score * 1000 + Math.Min(s.Name.Length, 999);
            if (score < bestScore)
            {
                bestScore = score;
                best = s;
            }
        }
        return best;
    }

    // ---------- 关闭应用 ----------

    public static LaunchResult Close(string rawName)
    {
        var name = CleanName(rawName);
        if (name.Length == 0) return new LaunchResult { Ok = false, Message = "没有说要关闭哪个应用。" };

        if (name is "小豆" or "小豆同学" or "助手" or "语音助手" or "你")
            return new LaunchResult { Ok = false, Message = "我还得继续为你服务，不能关掉自己哦。" };
        if (name is "资源管理器" or "文件管理器" or "explorer")
            return new LaunchResult { Ok = false, Message = "关掉资源管理器会让桌面消失，我就不动它了。" };
        if (name is "设置" or "windows设置" or "系统设置")
            return new LaunchResult { Ok = false, Message = "系统设置是系统的界面进程，不方便直接结束，可以手动关掉窗口。" };

        string[] names;
        if (ProcessAliases.TryGetValue(name, out var alias)) names = alias;
        else names = new[] { name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(name) : name };

        var closed = 0;
        var denied = 0;
        var ownPid = Environment.ProcessId;
        foreach (var pname in names)
        {
            Process[] procs;
            try { procs = Process.GetProcessesByName(pname); }
            catch { continue; }

            foreach (var p in procs)
            {
                using (p)
                {
                    if (p.Id == ownPid || p.HasExited) continue;
                    try
                    {
                        if (p.MainWindowHandle != IntPtr.Zero)
                        {
                            p.CloseMainWindow();
                            try { p.WaitForExit(1000); } catch { }
                        }
                        if (!p.HasExited)
                        {
                            p.Kill();
                            p.WaitForExit(800);
                        }
                        if (p.HasExited) closed++;
                    }
                    catch (Exception ex)
                    {
                        denied++;
                        AppLog.Warn($"Close '{pname}' failed: {ex.Message}");
                    }
                }
            }
        }

        if (closed > 0) return new LaunchResult { Ok = true, Message = $"已关闭{name}。" };
        if (denied > 0) return new LaunchResult { Ok = false, Message = $"找到了{name}，但没有权限关闭它（可能以管理员身份运行）。" };
        return new LaunchResult { Ok = false, Message = $"没有找到正在运行的「{name}」。" };
    }
}