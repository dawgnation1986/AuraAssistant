using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using AuraAssistant.Core;
using AuraAssistant.Services;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace AuraAssistant;

/// <summary>宿主：组装配置、灵动岛窗口、托盘、全局热键、全屏隐藏和设置窗口。</summary>
public sealed class AssistantHost : IDisposable
{
    private AppConfig _config = new();
    private MainWindow? _island;
    private AssistantService? _service;
    private SettingsWindow? _settings;
    private Forms.NotifyIcon? _tray;
    private Forms.ToolStripMenuItem? _modeNormalItem;
    private Forms.ToolStripMenuItem? _modeScenarioItem;
    private Forms.ToolStripMenuItem? _modeGameItem;
    private Forms.ToolStripMenuItem? _listenItem;
    private Drawing.Font? _menuFontNormal;
    private Drawing.Font? _menuFontBold;
    private DispatcherTimer? _fullscreenTimer;
    private bool _disposed;

    public void Start()
    {
        _config = ConfigStore.Load(AppPaths.ConfigFile);

        _island = new MainWindow();
        _island.ApplyPlacement(_config.Behavior.IslandPlacement, _config.Behavior.IslandLeft, _config.Behavior.IslandTop);
        ApplySummaryToIsland();
        _island.ApplyBehavior(_config.Behavior.AutoCollapseSeconds, _config.Behavior.ShowMicHud);
        _island.ApplyGlassStyle(_config.Behavior.GlassStyle);
        _island.PlacementChanged += (left, top, mode) =>
        {
            _config.Behavior.IslandPlacement = mode;
            if (mode == "manual")
            {
                _config.Behavior.IslandLeft = left;
                _config.Behavior.IslandTop = top;
            }
            SaveConfig();
        };
        _island.Show(); // 触发 SourceInitialized，创建窗口句柄

        _service = new AssistantService(() => _config, SaveConfig, _island, OnAssistantConfigChanged);
        _service.SetOpenSettingsAction(ShowSettings);
        _service.SetIslandMover(slot => _island?.MoveIslandToSlot(slot) ?? "灵动岛还没有准备好。");

        _island.ManualListenRequested += () => OnManualListen(showHud: true);
        _island.ExpandedListenRequested += () => OnManualListen(showHud: false);
        _island.SettingsRequested += ShowSettings;
        _island.StopRequested += () => _service?.CancelCurrent();
        // 全局热键：展开大面板“正在聆听”（单击胶囊/托盘才走右上角 MicHud）
        _island.HotkeyPressed += () => OnManualListen(showHud: false);

        if (!_service.Start(out var audioError))
        {
            AppLog.Error("Audio start failed: " + audioError);
            _island.ShowError("麦克风打不开：" + (audioError ?? "未知错误") + "。请检查 Windows 设置 → 隐私和安全性 → 麦克风权限。");
        }

        if (!_island.RegisterGlobalHotkey(_config.Wake.Hotkey, out var hkError))
        {
            AppLog.Warn("Hotkey register failed: " + hkError);
            _island.ShowError("全局热键 " + _config.Wake.Hotkey + " 没注册成功（" + hkError + "）。可以点胶囊或双击托盘图标和我说话。");
        }

        ApplyAutoStart(_config.Behavior.LaunchOnStartup);
        SetupTray();

        _fullscreenTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _fullscreenTimer.Tick += (_, _) => UpdateFullscreenVisibility();
        _fullscreenTimer.Start();

        AppLog.Info("Host started. DataDir=" + AppPaths.DataDir);

        if (Environment.GetEnvironmentVariable("AURA_OPEN_SETTINGS") == "1")
            Application.Current?.Dispatcher.BeginInvoke(new Action(ShowSettings), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private void SaveConfig()
    {
        try { ConfigStore.Save(AppPaths.ConfigFile, _config); }
        catch (Exception ex) { AppLog.Warn("Save config failed: " + ex.Message); }
    }

    private void ApplySummaryToIsland()
    {
        if (_island == null) return;
        string mode = _config.Conversation.Mode switch
        {
            "scenario" => "情景对话",
            "game" => "游戏模式",
            _ => "普通模式"
        };
        _island.ApplySummary(_config.Wake.Keyword, mode, _config.Persona.OwnerTitle, _config.Persona.AssistantName);
    }

    private void OnManualListen(bool showHud = true)
    {
        if (_island == null || _service == null) return;
        if (!_island.IsVisible) _island.Show();
        _service.RequestManualListen(showHud);
    }

    /// <summary>设置窗口点击“保存并应用”后调用。</summary>
    private void OnSaved(bool wakeChanged)
    {
        if (_island == null || _service == null) return;
        ApplySummaryToIsland();
        _island.ApplyBehavior(_config.Behavior.AutoCollapseSeconds, _config.Behavior.ShowMicHud);
        _island.ApplyGlassStyle(_config.Behavior.GlassStyle);
        ApplyAutoStart(_config.Behavior.LaunchOnStartup);
        if (_listenItem != null) _listenItem.Text = "开始聆听（热键 " + _config.Wake.Hotkey + "）";

        if (wakeChanged)
        {
            if (!_island.RegisterGlobalHotkey(_config.Wake.Hotkey, out var hkError))
            {
                AppLog.Warn("Hotkey register failed: " + hkError);
                ShowBalloon("热键没有生效：" + hkError, Forms.ToolTipIcon.Warning);
            }
            bool wakeOk = _service.ReloadWake(out var wakeError);
            if (!wakeOk && !string.IsNullOrWhiteSpace(wakeError))
            {
                AppLog.Warn("Wake reload failed: " + wakeError);
                ShowBalloon("唤醒词加载失败：" + wakeError, Forms.ToolTipIcon.Warning);
            }
        }

        _service.ApplyModeFromUi();
        RefreshTrayModeChecks();
    }

    /// <summary>语音指令在会话中改了模式（如“进入游戏模式”），刷新托盘勾选即可，后续聆听由 AssistantService 自己接续。</summary>
    private void OnAssistantConfigChanged()
    {
        var app = Application.Current;
        if (app == null) return;
        app.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_disposed) return;
            if (_island != null) ApplySummaryToIsland();
            if (_island != null) _island.ApplyBehavior(_config.Behavior.AutoCollapseSeconds, _config.Behavior.ShowMicHud);
            if (_island != null) _island.ApplyGlassStyle(_config.Behavior.GlassStyle);
            RefreshTrayModeChecks();
        }));
    }

    private void UpdateFullscreenVisibility()
    {
        if (_disposed || _island == null) return;
        bool busy = _island.IsBusy;
        bool fullscreen = _config.Behavior.HideOnFullscreen && Win32.IsForegroundFullscreenExcluding(Environment.ProcessId, out _);
        if (fullscreen && !busy)
        {
            if (_island.IsVisible) _island.Hide();
        }
        else if (!_island.IsVisible)
        {
            _island.Show();
            ApplySummaryToIsland();
        }
    }

    // ==================== 托盘 ====================

    private void SetupTray()
    {
        _menuFontNormal = new Drawing.Font("Microsoft YaHei UI", 9F, Drawing.FontStyle.Regular);
        _menuFontBold = new Drawing.Font("Microsoft YaHei UI", 9F, Drawing.FontStyle.Bold);

        var menu = new Forms.ContextMenuStrip
        {
            Renderer = new Forms.ToolStripProfessionalRenderer(new LightMenuColorTable()) { RoundedEdges = false },
            BackColor = Drawing.Color.FromArgb(255, 255, 255),
            ForeColor = Drawing.Color.FromArgb(24, 38, 68),
            ShowImageMargin = false,
            Font = _menuFontNormal
        };

        _listenItem = new Forms.ToolStripMenuItem("开始聆听（热键 " + _config.Wake.Hotkey + "）");
        _listenItem.Click += (_, _) => OnManualListen(showHud: true);

        var stopItem = new Forms.ToolStripMenuItem("停止当前任务");
        stopItem.Click += (_, _) => _service?.CancelCurrent();

        _modeNormalItem = new Forms.ToolStripMenuItem();
        _modeNormalItem.Click += (_, _) => SwitchModeFromTray("normal");
        _modeScenarioItem = new Forms.ToolStripMenuItem();
        _modeScenarioItem.Click += (_, _) => SwitchModeFromTray("scenario");
        _modeGameItem = new Forms.ToolStripMenuItem();
        _modeGameItem.Click += (_, _) => SwitchModeFromTray("game");

        var settingsItem = new Forms.ToolStripMenuItem("设置…");
        settingsItem.Click += (_, _) => ShowSettings();

        var dataItem = new Forms.ToolStripMenuItem("打开数据目录");
        dataItem.Click += (_, _) => OpenPath(AppPaths.DataDir);

        var logItem = new Forms.ToolStripMenuItem("查看日志");
        logItem.Click += (_, _) =>
        {
            try
            {
                if (File.Exists(AppPaths.LogFile))
                    Process.Start(new ProcessStartInfo("notepad.exe", "\"" + AppPaths.LogFile + "\"") { UseShellExecute = true });
                else ShowBalloon("日志文件还没有生成。", Forms.ToolTipIcon.Info);
            }
            catch (Exception ex) { AppLog.Warn("Open log failed: " + ex.Message); }
        };

        var exitItem = new Forms.ToolStripMenuItem("退出小豆");
        exitItem.Click += (_, _) => ExitApplication();

        menu.Items.AddRange(new Forms.ToolStripItem[]
        {
            _listenItem, stopItem, new Forms.ToolStripSeparator(),
            _modeNormalItem, _modeScenarioItem, _modeGameItem, new Forms.ToolStripSeparator(),
            settingsItem, dataItem, logItem, new Forms.ToolStripSeparator(), exitItem
        });
        foreach (Forms.ToolStripItem item in menu.Items)
        {
            if (item is Forms.ToolStripSeparator) continue;
            item.ForeColor = Drawing.Color.FromArgb(24, 38, 68);
            item.Font = _menuFontNormal;
        }

        _tray = new Forms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "小豆 · 灵动岛语音助手",
            Visible = true,
            ContextMenuStrip = menu
        };
        _tray.DoubleClick += (_, _) => OnManualListen(showHud: true);

        RefreshTrayModeChecks();
    }

    private void RefreshTrayModeChecks()
    {
        string mode = _config.Conversation.Mode;
        void Apply(Forms.ToolStripMenuItem? item, string m, string label)
        {
            if (item == null) return;
            bool active = mode == m;
            item.Text = (active ? "✓ " : "　 ") + label;
            item.Font = active ? _menuFontBold : _menuFontNormal;
        }
        Apply(_modeNormalItem, "normal", "普通模式（一问一答）");
        Apply(_modeScenarioItem, "scenario", "情景对话（连续追问）");
        Apply(_modeGameItem, "game", "游戏模式（不唤醒，持续待命）");
        if (_tray != null)
            _tray.Text = "小豆 · " + ConversationConfig.ModeDisplayName(mode);
    }

    private void SwitchModeFromTray(string mode)
    {
        _config.Conversation.Mode = mode;
        SaveConfig();
        RefreshTrayModeChecks();
        _service?.ApplyModeFromUi();
    }

    private void ShowBalloon(string text, Forms.ToolTipIcon icon)
    {
        try { _tray?.ShowBalloonTip(4000, "小豆", text, icon); } catch { }
    }

    private static Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var res = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (res != null) return new Drawing.Icon(res.Stream, new Drawing.Size(32, 32));
        }
        catch { }
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path))
            {
                var ico = Drawing.Icon.ExtractAssociatedIcon(path);
                if (ico != null) return ico;
            }
        }
        catch { }
        return Drawing.SystemIcons.Application;
    }

    private void OpenPath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { AppLog.Warn("Open path failed: " + ex.Message); }
    }

    private sealed class LightMenuColorTable : Forms.ProfessionalColorTable
    {
        public override Drawing.Color ToolStripDropDownBackground => Drawing.Color.FromArgb(255, 255, 255);
        public override Drawing.Color MenuBorder => Drawing.Color.FromArgb(220, 228, 243);
        public override Drawing.Color MenuItemBorder => Drawing.Color.FromArgb(234, 241, 255);
        public override Drawing.Color MenuItemSelected => Drawing.Color.FromArgb(234, 241, 255);
        public override Drawing.Color MenuItemSelectedGradientBegin => Drawing.Color.FromArgb(234, 241, 255);
        public override Drawing.Color MenuItemSelectedGradientEnd => Drawing.Color.FromArgb(234, 241, 255);
        public override Drawing.Color MenuItemPressedGradientBegin => Drawing.Color.FromArgb(220, 233, 255);
        public override Drawing.Color MenuItemPressedGradientEnd => Drawing.Color.FromArgb(220, 233, 255);
        public override Drawing.Color ImageMarginGradientBegin => Drawing.Color.FromArgb(255, 255, 255);
        public override Drawing.Color ImageMarginGradientMiddle => Drawing.Color.FromArgb(255, 255, 255);
        public override Drawing.Color ImageMarginGradientEnd => Drawing.Color.FromArgb(255, 255, 255);
        public override Drawing.Color SeparatorDark => Drawing.Color.FromArgb(232, 237, 246);
        public override Drawing.Color SeparatorLight => Drawing.Color.FromArgb(255, 255, 255);
    }

    // ==================== 设置窗口 ====================

    private void ShowSettings()
    {
        if (_disposed || _service == null || _island == null) return;
        if (_settings != null && _settings.IsLoaded)
        {
            if (_settings.WindowState == WindowState.Minimized) _settings.WindowState = WindowState.Normal;
            _settings.Activate();
            return;
        }
        _settings = new SettingsWindow(_config, _service, OnSaved, RestartApplication);
        _settings.Closed += (_, _) => _settings = null;
        // 把设置窗口放在灵动岛下方：避免顶部的灵动岛盖住设置窗口标题栏/页面标题
        var wa = SystemParameters.WorkArea;
        var dock = _island as MainWindow;
        double topOffset = dock != null ? dock.IslandBottomDip + 10 : 84;
        _settings.WindowStartupLocation = WindowStartupLocation.Manual;
        _settings.Height = Math.Min(_settings.Height, Math.Max(560, wa.Height - topOffset - 12));
        _settings.Top = wa.Top + topOffset;
        _settings.Left = wa.Left + Math.Max(0, (wa.Width - _settings.Width) / 2);
        if (!_island.IsBusy) _island.ShowIdle();
        _settings.Show();
        if (int.TryParse(Environment.GetEnvironmentVariable("AURA_SETTINGS_PAGE"), out var page) && page > 0)
            _settings.SelectPage(page);
        _settings.Activate();
    }

    private void RestartApplication()
    {
        if (Application.Current is App app) app.RestartApplication();
    }

    // ==================== 开机自启 ====================

    private static void ApplyAutoStart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (key == null) return;
            if (enabled)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe)) key.SetValue("AuraAssistant", "\"" + exe + "\"");
            }
            else
            {
                key.DeleteValue("AuraAssistant", throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("AutoStart registry update failed: " + ex.Message);
        }
    }

    // ==================== 退出 ====================

    public void ExitApplication()
    {
        try { _settings?.Close(); } catch { }
        Dispose();
        try { Application.Current?.Shutdown(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _fullscreenTimer?.Stop(); } catch { }
        try
        {
            if (_tray != null)
            {
                _tray.Visible = false;
                _tray.Dispose();
                _tray = null;
            }
        }
        catch { }
        try { _service?.Dispose(); } catch { }
        try
        {
            if (_island != null && _island.IsLoaded) _island.Close();
        }
        catch { }
        try { _menuFontNormal?.Dispose(); } catch { }
        try { _menuFontBold?.Dispose(); } catch { }
    }
}