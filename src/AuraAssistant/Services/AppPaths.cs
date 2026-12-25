using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AuraAssistant.Services;

/// <summary>
/// 数据目录规划：程序产生的配置、日志、临时缓存、截图、记忆、语音包、模型全部放在数据根目录下，
/// 默认取非 C 盘（便携目录在非 C 盘时直接用程序目录，否则自动选第一个可用的非 C 盘固定磁盘），
/// 并支持在设置里自定义数据根目录（写入程序目录下的 auraroot.txt，重启后生效）。
/// 任何情况下都不会把数据写进 C 盘。
/// </summary>
public static class AppPaths
{
    public const string PointerFileName = "auraroot.txt";
    private const string FallbackFolderName = "XiaoDouData";

    public static string BaseDir { get; }
    /// <summary>当前生效的数据根目录（config.json 里的 config/memory/models 等都在它下面）。</summary>
    public static string Root { get; private set; } = string.Empty;
    /// <summary>数据根目录是否就是程序所在目录（绿色便携模式）。</summary>
    public static bool IsPortable => string.Equals(Path.GetFullPath(Root).TrimEnd('\\', '/'), Path.GetFullPath(BaseDir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
    /// <summary>是否使用了用户自定义的数据根目录。</summary>
    public static bool IsCustomRoot { get; private set; }
    public static string PointerFile => Path.Combine(BaseDir, PointerFileName);

    public static string DataDir { get; private set; } = string.Empty;
    public static string ConfigFile { get; private set; } = string.Empty;
    public static string LogsDir { get; private set; } = string.Empty;
    public static string LogFile { get; private set; } = string.Empty;
    public static string TempDir { get; private set; } = string.Empty;
    public static string ScreenshotsDir { get; private set; } = string.Empty;
    public static string ModelsDir { get; private set; } = string.Empty;
    public static string KwsDir { get; private set; } = string.Empty;
    public static string AsrDir { get; private set; } = string.Empty;
    public static string HistoryDir { get; private set; } = string.Empty;
    /// <summary>启动时由 WakeKeywordBuilder 自动生成的自定义唤醒词文件（供用户手工微调）。</summary>
    public static string GeneratedKeywordsFile { get; private set; } = string.Empty;
    public static string MemoryFile { get; private set; } = string.Empty;
    public static string ChatHistoryFile { get; private set; } = string.Empty;
    public static string VoicePacksFile { get; private set; } = string.Empty;

    static AppPaths()
    {
        BaseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Root = ResolveRoot();
        ApplyRoot(Root, custom: false);
    }

    // ==================== 路径解析与校验 ====================

    /// <summary>判断路径是否位于 C 盘（含目录联接/相对路径解析后的盘符）。</summary>
    public static bool IsOnCDrive(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var full = Path.GetFullPath(path.Trim().Trim('"'));
            if (full.Length >= 2 && full[1] == ':')
                return char.ToUpperInvariant(full[0]) == 'C';
            // UNC 路径 \\server\share：不落在本机 C 盘
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsUnderCDrive(string? path) => IsOnCDrive(path);

    /// <summary>校验自定义数据根目录：必须是绝对路径、不在 C 盘、可创建且可写。</summary>
    public static bool ValidateDataRoot(string? path, out string normalized, out string error)
    {
        normalized = string.Empty;
        error = string.Empty;
        var raw = (path ?? string.Empty).Trim().Trim('"');
        if (raw.Length == 0)
        {
            error = "数据目录不能为空。";
            return false;
        }
        string full;
        try
        {
            if (!Path.IsPathFullyQualified(raw))
            {
                error = "请输入带盘符的完整路径，例如 D:\\XiaoDouData。";
                return false;
            }
            full = Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (full.Length == 0) full = raw;
        }
        catch (Exception ex)
        {
            error = "路径格式不正确：" + ex.Message;
            return false;
        }
        if (IsOnCDrive(full))
        {
            error = "所有模型、缓存、配置和日志都不能放在 C 盘，请换一个非 C 盘目录（例如 D:\\XiaoDouData）。";
            return false;
        }
        try
        {
            Directory.CreateDirectory(full);
            var probe = Path.Combine(full, ".write-test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch (Exception ex)
        {
            error = "该目录无法写入：" + ex.Message;
            return false;
        }
        normalized = full;
        return true;
    }

    private static string ResolveRoot()
    {
        // 1) 环境变量优先（方便便携与排障）
        var env = Environment.GetEnvironmentVariable("AURA_DATA_ROOT");
        if (!string.IsNullOrWhiteSpace(env) && ValidateDataRoot(env, out var envRoot, out _))
        {
            IsCustomRoot = true;
            return envRoot;
        }

        // 2) 程序目录里的指针文件（设置里自定义过数据目录）
        try
        {
            if (File.Exists(PointerFile))
            {
                var saved = File.ReadAllLines(PointerFile).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();
                if (!string.IsNullOrEmpty(saved) && ValidateDataRoot(saved, out var savedRoot, out _))
                {
                    IsCustomRoot = true;
                    return savedRoot;
                }
            }
        }
        catch { }

        // 3) 程序目录本身在非 C 盘且可写：绿色便携模式，兼容旧版全部数据
        if (!IsOnCDrive(BaseDir) && ValidateDataRoot(BaseDir, out var baseRoot, out _))
        {
            IsCustomRoot = false;
            return baseRoot;
        }

        // 4) 程序装在 C 盘（或程序目录不可写）：自动挑选第一个可用的非 C 盘固定磁盘
        var drive = PickNonCDrive();
        if (drive != null)
        {
            var candidate = Path.Combine(drive, FallbackFolderName);
            if (ValidateDataRoot(candidate, out var autoRoot, out _))
            {
                IsCustomRoot = false;
                return autoRoot;
            }
        }

        // 5) 极少数没有任何非 C 盘磁盘的机器：不落 C 盘，落到程序目录旁并提示用户尽快自定义
        var emergency = Path.Combine(Path.GetDirectoryName(BaseDir) ?? BaseDir, FallbackFolderName);
        try { Directory.CreateDirectory(emergency); } catch { }
        IsCustomRoot = false;
        return emergency;
    }

    public static string? PickNonCDrive()
    {
        try
        {
            var drives = DriveInfo.GetDrives()
                .Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable)
                .Where(d => d.Name.Length >= 1 && char.ToUpperInvariant(d.Name[0]) != 'C')
                .OrderByDescending(d => d.DriveType == DriveType.Fixed)
                .ThenByDescending(d => d.AvailableFreeSpace)
                .ToList();
            foreach (var d in drives)
            {
                var name = d.Name.TrimEnd('\\', '/');
                if (name.Length >= 2) return name;
            }
        }
        catch { }
        return null;
    }

    /// <summary>默认建议的数据根目录（设置里“恢复默认”用）。</summary>
    public static string DefaultRoot
    {
        get
        {
            if (!IsOnCDrive(BaseDir)) return BaseDir;
            var drive = PickNonCDrive();
            return drive != null ? Path.Combine(drive, FallbackFolderName) : BaseDir;
        }
    }

    private static void ApplyRoot(string root, bool custom)
    {
        Root = root;
        IsCustomRoot = custom;
        DataDir = Path.Combine(Root, "data");
        ConfigFile = Path.Combine(DataDir, "config.json");
        LogsDir = Path.Combine(DataDir, "logs");
        LogFile = Path.Combine(LogsDir, "app.log");
        TempDir = Path.Combine(DataDir, "temp");
        ScreenshotsDir = Path.Combine(DataDir, "screenshots");
        HistoryDir = Path.Combine(DataDir, "history");
        ModelsDir = Path.Combine(Root, "models");
        KwsDir = Path.Combine(ModelsDir, "kws");
        AsrDir = Path.Combine(ModelsDir, "asr");
        GeneratedKeywordsFile = Path.Combine(DataDir, "keywords.txt");
        MemoryFile = Path.Combine(DataDir, "memory.json");
        ChatHistoryFile = Path.Combine(DataDir, "memory_chat.json");
        VoicePacksFile = Path.Combine(DataDir, "voicepacks.json");

        // 让 .NET、edge-tts、sherpa 等所有使用临时目录的组件都落在数据目录内，绝不写 C:\Users\...\Temp
        try
        {
            Directory.CreateDirectory(TempDir);
            Environment.SetEnvironmentVariable("TMP", TempDir);
            Environment.SetEnvironmentVariable("TEMP", TempDir);
            Environment.SetEnvironmentVariable("TMPDIR", TempDir);
        }
        catch { }
    }

    /// <summary>
    /// 写入（或清除）自定义数据根目录指针，下次启动生效。传空字符串或默认目录表示恢复默认。
    /// 不会立刻改动当前进程正在使用的路径。
    /// </summary>
    public static bool SetPendingRoot(string? newRoot, out string normalized, out string error)
    {
        normalized = string.Empty;
        error = string.Empty;
        var raw = (newRoot ?? string.Empty).Trim().Trim('"');
        var def = DefaultRoot;
        bool isDefault = raw.Length == 0 || string.Equals(Path.GetFullPath(raw).TrimEnd('\\', '/'), Path.GetFullPath(def).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        if (isDefault)
        {
            try
            {
                if (File.Exists(PointerFile)) File.Delete(PointerFile);
            }
            catch (Exception ex)
            {
                error = "写入数据目录设置失败：" + ex.Message;
                return false;
            }
            normalized = def;
            return true;
        }
        if (!ValidateDataRoot(raw, out normalized, out error)) return false;
        try
        {
            File.WriteAllText(PointerFile, normalized, new System.Text.UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            error = "写入数据目录设置失败：" + ex.Message;
            return false;
        }
        return true;
    }

    /// <summary>切换当前进程的数据根目录（仅测试或宿主主动切换时使用；正常流程是重启后由静态构造读取）。</summary>
    public static void SwitchRoot(string newRoot)
    {
        if (!ValidateDataRoot(newRoot, out var normalized, out var error))
            throw new InvalidOperationException(error);
        ApplyRoot(normalized, custom: !string.Equals(normalized, DefaultRoot, StringComparison.OrdinalIgnoreCase));
    }

    // ==================== 目录创建与内置资源引导 ====================

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(TempDir);
        Directory.CreateDirectory(ScreenshotsDir);
        Directory.CreateDirectory(HistoryDir);
        Directory.CreateDirectory(ModelsDir);
        Directory.CreateDirectory(KwsDir);
        Directory.CreateDirectory(AsrDir);

        // 如果使用了自定义数据目录，把随程序分发的唤醒模型（约 5 MB）复制到数据目录
        try
        {
            if (!string.Equals(Path.GetFullPath(KwsDir).TrimEnd('\\'), Path.GetFullPath(Path.Combine(BaseDir, "models", "kws")).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                BootstrapKws();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Bootstrap KWS model failed: " + ex.Message);
        }

        // 清理两天前的临时音频 / 截图缓存
        try
        {
            foreach (var f in Directory.GetFiles(TempDir))
            {
                if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-2))
                {
                    try { File.Delete(f); } catch { }
                }
            }
        }
        catch { }
    }

    private static void BootstrapKws()
    {
        const string names = "encoder.int8.onnx,decoder.int8.onnx,joiner.int8.onnx,tokens.txt";
        var source = Path.Combine(BaseDir, "models", "kws");
        if (!Directory.Exists(source)) return;
        bool allThere = names.Split(',').All(n => File.Exists(Path.Combine(KwsDir, n)));
        if (allThere) return;
        Directory.CreateDirectory(KwsDir);
        foreach (var name in names.Split(','))
        {
            var src = Path.Combine(source, name);
            var dst = Path.Combine(KwsDir, name);
            if (File.Exists(src) && !File.Exists(dst)) File.Copy(src, dst, overwrite: false);
        }
        AppLog.Info("Bundled KWS model copied to " + KwsDir);
    }
}