using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AuraAssistant.Core;
using AuraAssistant.Services;
using Microsoft.Win32;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;

namespace AuraAssistant;

public sealed class CustomAppItem
{
    public string Alias { get; set; } = "";
    public string Path { get; set; } = "";
}

public sealed class NavItem
{
    public string Title { get; init; } = "";
    /// <summary>Fluent System Icons（来自开源 WPF-UI，MIT）图标枚举，不再是文字代图标。</summary>
    public SymbolRegular Symbol { get; init; }
}

public sealed class ModelPreset
{
    public string Label { get; init; } = "";
    public string ShortName { get; init; } = "";
    public string BaseUrl { get; init; } = "";
    public string ChatModel { get; init; } = "";
    public string VisionModel { get; init; } = "";
    public string ApiKeyUrl { get; init; } = "";
}

public partial class SettingsWindow : Window
{
    private readonly AppConfig _cfg;
    private readonly AssistantService _service;
    private readonly Action<bool> _onSaved;
    private readonly Action _restart;

    private readonly string[] _providerKeys = { "edge", "sapi", "onecore", "openai" };
    private readonly List<(string Key, string Label)> _tones = PersonaConfig.Tones.ToList();
    private readonly List<ModelPreset> _presets = new();
    private readonly List<ScrollViewer> _pages = new();
    private string _currentApiKeyUrl = "";

    private bool _loading = true;
    private bool _fillingPreset;
    private List<VoiceOption> _voices = new();
    private CancellationTokenSource? _voiceLoadCts;
    private CancellationTokenSource? _asrDownloadCts;
    private string _pendingVoiceId = "";
    private string _pendingProvider = "";
    private List<VoicePack> _packs = new();
    private ObservableCollection<CustomAppItem> _apps = new();
    private ObservableCollection<string> _customKeywords = new();

    private bool _recordingHotkey;
    private string? _pendingRoot;

    public SettingsWindow(AppConfig liveConfig, AssistantService service, Action<bool> onSaved, Action restart)
    {
        InitializeComponent();
        _cfg = liveConfig;
        _service = service;
        _onSaved = onSaved;
        _restart = restart;

        BuildPresets();
        SetupStaticLists();
        LoadFromConfig();

        Loaded += async (_, _) =>
        {
            await LoadVoicesAsync();
            RefreshMemoryUi();
            CheckAsrStatus();
            UpdateWakeStatus();
        };
        Closed += (_, _) =>
        {
            try { _asrDownloadCts?.Cancel(); } catch { }
            try { _voiceLoadCts?.Cancel(); } catch { }
            try { _service.Tts.Stop(); } catch { }
        };
    }

    // ==================== 初始化 ====================

    private void BuildPresets()
    {
        _presets.Clear();
        _presets.Add(new ModelPreset { Label = "自定义 / 请选择服务商模板…", ShortName = "", BaseUrl = "", ChatModel = "", VisionModel = "", ApiKeyUrl = "" });
        _presets.Add(new ModelPreset
        {
            Label = "OpenAI（api.openai.com）", ShortName = "OpenAI",
            BaseUrl = "https://api.openai.com/v1", ChatModel = "gpt-4o-mini", VisionModel = "gpt-4o-mini",
            ApiKeyUrl = "https://platform.openai.com/api-keys"
        });
        _presets.Add(new ModelPreset
        {
            Label = "DeepSeek（deepseek.com）", ShortName = "DeepSeek",
            BaseUrl = "https://api.deepseek.com/v1", ChatModel = "deepseek-chat", VisionModel = "",
            ApiKeyUrl = "https://platform.deepseek.com/api_keys"
        });
        _presets.Add(new ModelPreset
        {
            Label = "硅基流动 SiliconFlow", ShortName = "硅基流动",
            BaseUrl = "https://api.siliconflow.cn/v1", ChatModel = "Qwen/Qwen2.5-7B-Instruct", VisionModel = "Qwen/Qwen2.5-VL-72B-Instruct",
            ApiKeyUrl = "https://cloud.siliconflow.cn/account/ak"
        });
        _presets.Add(new ModelPreset
        {
            Label = "通义千问（DashScope 兼容模式）", ShortName = "通义千问",
            BaseUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1", ChatModel = "qwen-plus", VisionModel = "qwen-vl-plus",
            ApiKeyUrl = "https://dashscope.console.aliyun.com/apiKey"
        });
        _presets.Add(new ModelPreset
        {
            Label = "智谱 BigModel", ShortName = "智谱 BigModel",
            BaseUrl = "https://open.bigmodel.cn/api/paas/v4", ChatModel = "glm-4-flash", VisionModel = "glm-4v-flash",
            ApiKeyUrl = "https://open.bigmodel.cn/usercenter/apikeys"
        });
        _presets.Add(new ModelPreset
        {
            Label = "火山方舟（填入你的模型 / 接入点 ID）", ShortName = "火山方舟",
            BaseUrl = "https://ark.cn-beijing.volces.com/api/v3", ChatModel = "", VisionModel = "",
            ApiKeyUrl = "https://console.volcengine.com/ark/region:ark+cn-beijing/apiKey"
        });
        _presets.Add(new ModelPreset
        {
            Label = "Ollama 本地（无需联网、无需 Key）", ShortName = "Ollama",
            BaseUrl = "http://127.0.0.1:11434/v1", ChatModel = "qwen2.5:7b", VisionModel = "qwen2.5vl:7b",
            ApiKeyUrl = ""
        });
        _presets.Add(new ModelPreset
        {
            Label = "LM Studio 本地（填已加载的模型 ID）", ShortName = "LM Studio",
            BaseUrl = "http://127.0.0.1:1234/v1", ChatModel = "", VisionModel = "",
            ApiKeyUrl = ""
        });
    }

    private void SetupStaticLists()
    {
        ModelPresetCombo.ItemsSource = _presets;
        VoiceProviderCombo.ItemsSource = _providerKeys.Select(TtsService.ProviderDisplayName).ToList();
        ToneCombo.ItemsSource = _tones.Select(t => t.Label).ToList();

        _pages.AddRange(new[] { PageModel, PageVoice, PageWake, PageMode, PagePersona, PageApps, PageData });
        NavList.ItemsSource = new[]
        {
            new NavItem { Title = "模型接入", Symbol = SymbolRegular.Bot24 },
            new NavItem { Title = "语音与音色", Symbol = SymbolRegular.Mic24 },
            new NavItem { Title = "唤醒与快捷键", Symbol = SymbolRegular.Keyboard24 },
            new NavItem { Title = "对话模式", Symbol = SymbolRegular.Chat24 },
            new NavItem { Title = "人格与记忆", Symbol = SymbolRegular.Person24 },
            new NavItem { Title = "我的应用", Symbol = SymbolRegular.Apps24 },
            new NavItem { Title = "离线模型与数据", Symbol = SymbolRegular.DataUsage24 }
        };
        NavList.SelectedIndex = 0;
    }

    private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int idx = NavList.SelectedIndex;
        if (idx < 0 || idx >= _pages.Count) return;
        for (int i = 0; i < _pages.Count; i++)
            _pages[i].Visibility = i == idx ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>供宿主或调试使用：直接切到指定设置页。</summary>
    public void SelectPage(int index)
    {
        if (index >= 0 && index < _pages.Count) NavList.SelectedIndex = index;
    }

    private void LoadFromConfig()
    {
        _loading = true;
        try
        {
            ModelBaseUrl.Text = _cfg.Model.BaseUrl;
            ModelApiKey.Password = _cfg.Model.ApiKey;
            ModelChatModel.Text = _cfg.Model.ChatModel;
            ModelVisionModel.Text = _cfg.Model.VisionModel;
            ModelAsrModel.Text = _cfg.Model.AsrModel;
            ModelTemperature.Text = _cfg.Model.Temperature.ToString("0.##", CultureInfo.InvariantCulture);
            ModelMaxHistory.Text = _cfg.Model.MaxHistoryMessages.ToString();
            ModelTimeout.Text = _cfg.Model.RequestTimeoutSeconds.ToString();
            int presetIdx = FindPresetByUrl(_cfg.Model.BaseUrl);
            ModelPresetCombo.SelectedIndex = presetIdx >= 0 ? presetIdx : 0;
            TestResultText.Text = "尚未测试。";

            VoiceEnabledCheck.IsChecked = _cfg.Voice.Enabled;
            _pendingVoiceId = "";
            _pendingProvider = "";
            int pIdx = Array.IndexOf(_providerKeys, _cfg.Voice.Provider);
            VoiceProviderCombo.SelectedIndex = pIdx >= 0 ? pIdx : 0;
            VoiceCustomIdBox.Text = "";
            VoiceSpeedSlider.Value = _cfg.Voice.Speed;
            VoicePitchSlider.Value = _cfg.Voice.Pitch;
            VoiceVolumeSlider.Value = _cfg.Voice.Volume;

            WakeEnabledCheck.IsChecked = _cfg.Wake.Enabled;
            WakeKeywordBox.Text = _cfg.Wake.Keyword;
            _customKeywords = new ObservableCollection<string>(_cfg.Wake.CustomKeywords);
            WakeCustomList.ItemsSource = _customKeywords;
            WakeCustomBox.Text = "";
            WakeIncludeBuiltinCheck.IsChecked = _cfg.Wake.IncludeBuiltinKeywords;
            WakeThresholdSlider.Value = _cfg.Wake.Threshold;
            WakeScoreSlider.Value = _cfg.Wake.Score;
            WakeHotkeyBox.Text = _cfg.Wake.Hotkey;
            EndSilenceSlider.Value = _cfg.Wake.EndSilenceMs;
            MaxRecordSlider.Value = _cfg.Wake.MaxRecordSeconds;
            NoSpeechSlider.Value = _cfg.Wake.NoSpeechTimeoutSeconds;
            VoiceThresholdBox.Text = _cfg.Wake.VoiceThreshold.ToString("0.###", CultureInfo.InvariantCulture);
            HideFullscreenCheck.IsChecked = _cfg.Behavior.HideOnFullscreen;
            AutoStartCheck.IsChecked = _cfg.Behavior.LaunchOnStartup;
            ShowMicHudCheck.IsChecked = _cfg.Behavior.ShowMicHud;
            AutoCollapseSlider.Value = Math.Clamp(_cfg.Behavior.AutoCollapseSeconds, 2, 30);
            GlassStyleCombo.SelectedIndex = string.Equals(_cfg.Behavior.GlassStyle, "frosted", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            ModeNormalRadio.IsChecked = _cfg.Conversation.Mode == "normal";
            ModeScenarioRadio.IsChecked = _cfg.Conversation.Mode == "scenario";
            ModeGameRadio.IsChecked = _cfg.Conversation.Mode == "game";

            AssistantNameBox.Text = _cfg.Persona.AssistantName;
            OwnerTitleBox.Text = _cfg.Persona.OwnerTitle;
            IntimateTitleBox.Text = _cfg.Persona.IntimateTitle;
            TitleEvolvesCheck.IsChecked = _cfg.Persona.TitleEvolves;
            int toneIdx = _tones.FindIndex(t => t.Key == _cfg.Persona.Tone);
            ToneCombo.SelectedIndex = toneIdx >= 0 ? toneIdx : 0;
            EmotionSlider.Value = _cfg.Persona.EmotionLevel;
            SpeechStyleBox.Text = _cfg.Persona.SpeechStyle;
            CustomPromptBox.Text = _cfg.Persona.CustomPrompt;

            _apps = new ObservableCollection<CustomAppItem>(_cfg.CustomApps.Select(kv => new CustomAppItem { Alias = kv.Key, Path = kv.Value }));
            CustomAppsList.ItemsSource = _apps;
            UpdateAppsEmptyHint();

            DataRootBox.Text = _pendingRoot ?? AppPaths.Root;
            DataDirText.Text = "数据目录：" + AppPaths.DataDir + (AppPaths.IsPortable ? "（便携模式：程序目录即数据目录）" : AppPaths.IsCustomRoot ? "（自定义数据目录）" : "（自动选择的非 C 盘目录）");
            LogFileText.Text = "日志文件：" + AppPaths.LogFile;
            TempDirLine.Text = "临时缓存：" + AppPaths.TempDir;

            ReloadPackList();
            UpdateSliderLabels();
            ResetHotkeyRecording();
            HotkeyHintText.Text = "点击「录制快捷键」后直接按下组合键（Esc 取消）；也可以手动输入，例如 Ctrl+Alt+Space、Win+Shift+J、Ctrl+Alt+J。";
        }
        finally
        {
            _loading = false;
        }
        UpdateApiKeyLink();
    }

    private void UpdateSliderLabels()
    {
        VoiceSpeedText.Text = VoiceSpeedSlider.Value.ToString("0.00", CultureInfo.InvariantCulture) + "x";
        double pitch = VoicePitchSlider.Value;
        VoicePitchText.Text = (pitch >= 0 ? "+" : "") + pitch.ToString("0", CultureInfo.InvariantCulture) + "Hz";
        VoiceVolumeText.Text = VoiceVolumeSlider.Value.ToString("0") + "%";
        WakeThresholdText.Text = WakeThresholdSlider.Value.ToString("0.00", CultureInfo.InvariantCulture);
        WakeScoreText.Text = WakeScoreSlider.Value.ToString("0.0", CultureInfo.InvariantCulture);
        EndSilenceText.Text = ((int)Math.Round(EndSilenceSlider.Value)) + "ms";
        MaxRecordText.Text = ((int)Math.Round(MaxRecordSlider.Value)) + " 秒";
        NoSpeechText.Text = ((int)Math.Round(NoSpeechSlider.Value)) + " 秒";
        EmotionText.Text = ((int)Math.Round(EmotionSlider.Value)).ToString();
        AutoCollapseText.Text = ((int)Math.Round(AutoCollapseSlider.Value)) + " 秒";
    }

    private void UpdateWakeStatus()
    {
        if (_service.WakeWord.IsReady)
        {
            string words = "";
            try
            {
                if (File.Exists(_service.WakeWord.KeywordsFile))
                {
                    var list = File.ReadAllLines(_service.WakeWord.KeywordsFile)
                        .Select(l => { int i = l.LastIndexOf('@'); return i >= 0 ? l[(i + 1)..].Trim() : ""; })
                        .Where(s => s.Length > 0).ToList();
                    words = string.Join("、", list);
                }
            }
            catch { }
            WakeStatusText.Text = "唤醒引擎状态：就绪。当前生效（离线检测）的唤醒词：" + (words.Length > 0 ? words : _cfg.Wake.Keyword);
        }
        else
        {
            WakeStatusText.Text = "唤醒引擎状态：未就绪 —— " + (string.IsNullOrWhiteSpace(_service.WakeWord.LoadError) ? "请检查 models/kws 目录是否完整" : _service.WakeWord.LoadError);
        }
    }

    // ==================== 模型预设与 API Key 导航 ====================

    private static string NormalizeUrl(string? url) => (url ?? string.Empty).Trim().TrimEnd('/').ToLowerInvariant();

    private static string UrlAuthority(string? url)
    {
        try
        {
            if (Uri.TryCreate((url ?? string.Empty).Trim(), UriKind.Absolute, out var uri))
                return (uri.Host + (uri.IsDefaultPort ? "" : ":" + uri.Port)).ToLowerInvariant();
        }
        catch { }
        return "";
    }

    private int FindPresetByUrl(string? url)
    {
        var norm = NormalizeUrl(url);
        if (norm.Length == 0) return -1;
        for (int i = 1; i < _presets.Count; i++)
        {
            if (NormalizeUrl(_presets[i].BaseUrl) == norm) return i;
        }
        var auth = UrlAuthority(url);
        if (auth.Length > 0)
        {
            for (int i = 1; i < _presets.Count; i++)
                if (UrlAuthority(_presets[i].BaseUrl) == auth) return i;
        }
        return -1;
    }

    private ModelPreset? CurrentPresetForLink()
    {
        int idx = ModelPresetCombo.SelectedIndex;
        if (idx > 0 && idx < _presets.Count) return _presets[idx];
        int matched = FindPresetByUrl(ModelBaseUrl.Text);
        return matched > 0 ? _presets[matched] : null;
    }

    private void UpdateApiKeyLink()
    {
        if (ApiKeyLinkBtn == null || ApiKeyLinkHint == null) return;
        var p = CurrentPresetForLink();
        if (p != null && p.ApiKeyUrl.Length > 0)
        {
            _currentApiKeyUrl = p.ApiKeyUrl;
            ApiKeyLinkBtn.IsEnabled = true;
            ApiKeyLinkBtn.Content = "获取 " + p.ShortName + " API Key";
            ApiKeyLinkBtn.ToolTip = p.ApiKeyUrl + "（点击用默认浏览器打开）";
            ApiKeyLinkHint.Text = "点击右侧按钮会打开官方 API Key 申请页面：" + p.ApiKeyUrl;
        }
        else if (p != null && p.ApiKeyUrl.Length == 0)
        {
            _currentApiKeyUrl = "";
            ApiKeyLinkBtn.IsEnabled = false;
            ApiKeyLinkBtn.Content = "本地服务无需 API Key";
            ApiKeyLinkBtn.ToolTip = p.ShortName + " 运行在本机，不需要 API Key。";
            ApiKeyLinkHint.Text = p.ShortName + " 运行在本机，不需要 API Key；启动本地服务后直接点下方「测试连接」即可。";
        }
        else
        {
            _currentApiKeyUrl = "";
            ApiKeyLinkBtn.IsEnabled = false;
            ApiKeyLinkBtn.Content = "获取 API Key";
            ApiKeyLinkBtn.ToolTip = "先在上面的下拉里选择一个需要 API Key 的服务商。";
            ApiKeyLinkHint.Text = "选择需要 API Key 的服务商后，这里会直接给出官方 API Key 申请页面的跳转入口。";
        }
    }

    private void ModelPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        int idx = ModelPresetCombo.SelectedIndex;
        if (idx > 0 && idx < _presets.Count)
        {
            var p = _presets[idx];
            _fillingPreset = true;
            try
            {
                ModelBaseUrl.Text = p.BaseUrl;
                ModelChatModel.Text = p.ChatModel;
                ModelVisionModel.Text = p.VisionModel;
            }
            finally { _fillingPreset = false; }
            TestResultText.Text = "已填入 " + p.ShortName + " 的接口模板，请补充 API Key 后测试连接。";
        }
        UpdateApiKeyLink();
    }

    private void ModelBaseUrl_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || _fillingPreset) return;
        if (ModelPresetCombo.SelectedIndex <= 0) UpdateApiKeyLink();
    }

    private void ApiKeyLinkBtn_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentApiKeyUrl)) return;
        try
        {
            Process.Start(new ProcessStartInfo(_currentApiKeyUrl) { UseShellExecute = true });
            StatusText.Text = "已在浏览器中打开 API Key 申请页面。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "打开浏览器失败：" + ex.Message + "。地址：" + _currentApiKeyUrl;
        }
    }

    // ==================== 从界面收集配置 ====================

    private AppConfig BuildDraft()
    {
        var draft = _cfg.Clone();
        ApplyUiTo(draft);
        draft.Normalize();
        return draft;
    }

    private void ApplyUiTo(AppConfig c)
    {
        c.Model.BaseUrl = ModelBaseUrl.Text.Trim();
        c.Model.ApiKey = ModelApiKey.Password.Trim();
        c.Model.ChatModel = ModelChatModel.Text.Trim();
        c.Model.VisionModel = ModelVisionModel.Text.Trim();
        c.Model.AsrModel = ModelAsrModel.Text.Trim();
        if (double.TryParse(ModelTemperature.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var temp)) c.Model.Temperature = temp;
        if (int.TryParse(ModelMaxHistory.Text.Trim(), out var mh)) c.Model.MaxHistoryMessages = mh;
        if (int.TryParse(ModelTimeout.Text.Trim(), out var to)) c.Model.RequestTimeoutSeconds = to;

        int pIdx = VoiceProviderCombo.SelectedIndex;
        string provider = pIdx >= 0 && pIdx < _providerKeys.Length ? _providerKeys[pIdx] : "edge";
        c.Voice.Provider = provider;
        string customId = VoiceCustomIdBox.Text.Trim();
        string id = customId.Length > 0
            ? customId
            : (VoiceListCombo.SelectedItem as VoiceOption)?.Id
              ?? (_pendingVoiceId.Length > 0 && _pendingProvider == provider ? _pendingVoiceId : TtsService.CurrentVoiceId(c.Voice));
        switch (provider)
        {
            case "edge": c.Voice.EdgeVoice = id; break;
            case "sapi": c.Voice.SapiVoice = id; break;
            case "onecore": c.Voice.OneCoreVoice = id; break;
            case "openai": c.Voice.OpenAiTtsVoice = id; break;
        }
        c.Voice.Speed = VoiceSpeedSlider.Value;
        c.Voice.Pitch = VoicePitchSlider.Value;
        c.Voice.Volume = (int)Math.Round(VoiceVolumeSlider.Value);
        c.Voice.Enabled = VoiceEnabledCheck.IsChecked == true;

        c.Wake.Enabled = WakeEnabledCheck.IsChecked == true;
        c.Wake.Keyword = WakeKeywordBox.Text.Trim();
        c.Wake.CustomKeywords = _customKeywords.ToList();
        c.Wake.IncludeBuiltinKeywords = WakeIncludeBuiltinCheck.IsChecked == true;
        c.Wake.Threshold = (float)WakeThresholdSlider.Value;
        c.Wake.Score = (float)WakeScoreSlider.Value;
        c.Wake.Hotkey = WakeHotkeyBox.Text.Trim();
        c.Wake.EndSilenceMs = (int)Math.Round(EndSilenceSlider.Value);
        c.Wake.MaxRecordSeconds = (int)Math.Round(MaxRecordSlider.Value);
        c.Wake.NoSpeechTimeoutSeconds = (int)Math.Round(NoSpeechSlider.Value);
        if (double.TryParse(VoiceThresholdBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var vt)) c.Wake.VoiceThreshold = vt;

        c.Conversation.Mode = ModeGameRadio.IsChecked == true ? "game" : ModeScenarioRadio.IsChecked == true ? "scenario" : "normal";
        c.Behavior.HideOnFullscreen = HideFullscreenCheck.IsChecked == true;
        c.Behavior.LaunchOnStartup = AutoStartCheck.IsChecked == true;
        c.Behavior.ShowMicHud = ShowMicHudCheck.IsChecked == true;
        c.Behavior.AutoCollapseSeconds = (int)Math.Round(AutoCollapseSlider.Value);
        c.Behavior.GlassStyle = GlassStyleCombo.SelectedIndex == 1 ? "frosted" : "liquid";

        c.Persona.AssistantName = AssistantNameBox.Text.Trim();
        c.Persona.OwnerTitle = OwnerTitleBox.Text.Trim();
        c.Persona.IntimateTitle = IntimateTitleBox.Text.Trim();
        c.Persona.TitleEvolves = TitleEvolvesCheck.IsChecked == true;
        int tIdx = ToneCombo.SelectedIndex;
        c.Persona.Tone = tIdx >= 0 && tIdx < _tones.Count ? _tones[tIdx].Key : "gentle";
        c.Persona.EmotionLevel = (int)Math.Round(EmotionSlider.Value);
        c.Persona.CustomPrompt = CustomPromptBox.Text.Trim();
        c.Persona.SpeechStyle = SpeechStyleBox.Text.Trim();

        var apps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _apps)
        {
            if (!string.IsNullOrWhiteSpace(item.Alias) && !string.IsNullOrWhiteSpace(item.Path))
                apps[item.Alias.Trim()] = item.Path.Trim();
        }
        c.CustomApps = apps;
    }

    // ==================== 滑块 / 音色 ====================

    private void VoiceSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        UpdateSliderLabels();
    }

    private void WakeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        UpdateSliderLabels();
    }

    private void EmotionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        UpdateSliderLabels();
    }

    private void AutoCollapseSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        UpdateSliderLabels();
    }

    private async void VoiceProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _pendingVoiceId = "";
        _pendingProvider = "";
        await LoadVoicesAsync();
    }

    private async void VoiceRefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        await LoadVoicesAsync(force: true);
    }

    private async Task LoadVoicesAsync(bool force = false)
    {
        int pIdx = VoiceProviderCombo.SelectedIndex;
        if (pIdx < 0 || pIdx >= _providerKeys.Length) return;
        string provider = _providerKeys[pIdx];
        try
        {
            _voiceLoadCts?.Cancel();
            var cts = new CancellationTokenSource();
            _voiceLoadCts = cts;
            VoiceRefreshBtn.IsEnabled = false;
            // Edge 在线音色列表最多会等 8 秒网络；先用内置整理列表立刻填满下拉框并选中当前音色，
            // 这样不会出现空白或类名显示，网络返回后再合并完整列表。
            if (provider == "edge" && !force)
            {
                _voices = _service.Tts.GetQuickVoices(provider);
                VoiceListCombo.ItemsSource = null;
                VoiceListCombo.ItemsSource = _voices;
                string quickId = _pendingVoiceId.Length > 0 && _pendingProvider == provider ? _pendingVoiceId : TtsService.CurrentVoiceId(_cfg.Voice);
                int quickSel = _voices.FindIndex(v => string.Equals(v.Id, quickId, StringComparison.OrdinalIgnoreCase));
                VoiceListCombo.SelectedIndex = quickSel >= 0 ? quickSel : (_voices.Count > 0 ? 0 : -1);
            }
            var draft = BuildDraft();
            var voices = await _service.Tts.GetVoicesAsync(provider, draft, cts.Token);
            if (cts.IsCancellationRequested) return;
            _voices = voices;
            VoiceListCombo.ItemsSource = null;
            VoiceListCombo.ItemsSource = _voices;
            string currentId = _pendingVoiceId.Length > 0 && _pendingProvider == provider ? _pendingVoiceId : TtsService.CurrentVoiceId(_cfg.Voice);
            int sel = _voices.FindIndex(v => string.Equals(v.Id, currentId, StringComparison.OrdinalIgnoreCase));
            if (sel < 0 && _voices.Count > 0) sel = 0;
            VoiceListCombo.SelectedIndex = sel;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusText.Text = "加载音色列表失败：" + ex.Message;
        }
        finally
        {
            VoiceRefreshBtn.IsEnabled = true;
        }
    }

    private async void VoicePreviewBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var draft = BuildDraft();
            draft.Voice.Enabled = true;
            string voiceId = TtsService.CurrentVoiceId(draft.Voice);
            string text = $"你好呀，我是{draft.Persona.AssistantName}。{draft.Persona.OwnerTitle}，这是现在的声音，听起来还喜欢吗？";
            VoicePreviewBtn.IsEnabled = false;
            StatusText.Text = "正在试听…";
            await _service.Tts.PreviewAsync(draft, draft.Voice.Provider, voiceId, text);
            StatusText.Text = "试听结束。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "试听失败：" + ex.Message;
        }
        finally
        {
            VoicePreviewBtn.IsEnabled = true;
        }
    }

    private void VoiceStopBtn_Click(object sender, RoutedEventArgs e)
    {
        try { _service.Tts.Stop(); } catch { }
        StatusText.Text = "已停止试听。";
    }

    // ==================== 语音包 ====================

    private void ReloadPackList(string? selectName = null)
    {
        _packs = VoicePackStore.All();
        VoicePackCombo.ItemsSource = null;
        VoicePackCombo.ItemsSource = _packs;
        int idx = 0;
        if (!string.IsNullOrWhiteSpace(selectName))
        {
            int hit = _packs.FindIndex(p => string.Equals(p.Name, selectName, StringComparison.OrdinalIgnoreCase));
            if (hit >= 0) idx = hit;
        }
        if (_packs.Count > 0) VoicePackCombo.SelectedIndex = idx;
    }

    private void VoicePackCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VoicePackCombo.SelectedItem is VoicePack p)
        {
            VoicePackDescText.Text = (string.IsNullOrWhiteSpace(p.Description) ? "（没有说明）" : p.Description) + "  |  " + p.Summary + (p.BuiltIn ? "  ·  内置" : "  ·  自定义");
            VoicePackDeleteBtn.IsEnabled = !p.BuiltIn;
        }
        else
        {
            VoicePackDescText.Text = "选择一个语音包查看说明";
        }
    }

    private async void VoicePackApplyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (VoicePackCombo.SelectedItem is not VoicePack pack) return;
        var draft = _cfg.Clone();
        VoicePackStore.Apply(pack, draft.Voice);
        _pendingVoiceId = pack.VoiceId;
        _pendingProvider = draft.Voice.Provider;
        _loading = true;
        try
        {
            int pIdx = Array.IndexOf(_providerKeys, draft.Voice.Provider);
            VoiceProviderCombo.SelectedIndex = pIdx >= 0 ? pIdx : 0;
            VoiceSpeedSlider.Value = draft.Voice.Speed;
            VoicePitchSlider.Value = draft.Voice.Pitch;
            VoiceVolumeSlider.Value = draft.Voice.Volume;
            VoiceCustomIdBox.Text = "";
            UpdateSliderLabels();
        }
        finally { _loading = false; }
        await LoadVoicesAsync();
        StatusText.Text = $"已应用语音包「{pack.Name}」，点「试听当前选择」听听看，满意后别忘了「保存并应用」。";
    }

    private void VoicePackSaveBtn_Click(object sender, RoutedEventArgs e)
    {
        var name = VoicePackNameBox.Text.Trim();
        if (name.Length == 0)
        {
            StatusText.Text = "先给语音包起个名字，例如「我的慵懒早晨」。";
            return;
        }
        var draft = BuildDraft();
        var pack = VoicePackStore.FromConfig(draft.Voice, name, VoicePackDescBox.Text.Trim());
        try
        {
            var users = VoicePackStore.LoadUserPacks();
            users.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            users.Add(pack);
            VoicePackStore.SaveUserPacks(users);
            ReloadPackList(name);
            VoicePackNameBox.Text = "";
            VoicePackDescBox.Text = "";
            StatusText.Text = $"已保存自定义语音包「{name}」。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "保存语音包失败：" + ex.Message;
        }
    }

    private void VoicePackDeleteBtn_Click(object sender, RoutedEventArgs e)
    {
        if (VoicePackCombo.SelectedItem is not VoicePack pack) return;
        if (pack.BuiltIn)
        {
            StatusText.Text = "内置语音包不能删除，可以复制参数另存为自定义语音包。";
            return;
        }
        try
        {
            var users = VoicePackStore.LoadUserPacks();
            users.RemoveAll(p => string.Equals(p.Name, pack.Name, StringComparison.OrdinalIgnoreCase));
            VoicePackStore.SaveUserPacks(users);
            ReloadPackList();
            StatusText.Text = $"已删除语音包「{pack.Name}」。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "删除失败：" + ex.Message;
        }
    }

    private void VoicePackExportBtn_Click(object sender, RoutedEventArgs e)
    {
        if (VoicePackCombo.SelectedItem is not VoicePack pack) return;
        var dlg = new SaveFileDialog
        {
            Title = "导出语音包",
            Filter = "小豆语音包 (*.voicepack.json)|*.voicepack.json|JSON 文件 (*.json)|*.json",
            FileName = pack.Name + ".voicepack.json"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            VoicePackStore.Export(pack, dlg.FileName);
            StatusText.Text = "语音包已导出到：" + dlg.FileName;
        }
        catch (Exception ex)
        {
            StatusText.Text = "导出失败：" + ex.Message;
        }
    }

    private void VoicePackImportBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "导入语音包",
            Filter = "小豆语音包 (*.voicepack.json;*.json)|*.voicepack.json;*.json|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var pack = VoicePackStore.Import(dlg.FileName);
            var users = VoicePackStore.LoadUserPacks();
            users.RemoveAll(p => string.Equals(p.Name, pack.Name, StringComparison.OrdinalIgnoreCase));
            users.Add(pack);
            VoicePackStore.SaveUserPacks(users);
            ReloadPackList(pack.Name);
            StatusText.Text = $"已导入语音包「{pack.Name}」，点「应用此语音包」即可使用。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "导入失败：" + ex.Message;
        }
    }

    // ==================== 唤醒词标签 ====================

    private void WakeCustomBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            AddCustomKeywordsFromInput();
        }
    }

    private void AddCustomKeywordBtn_Click(object sender, RoutedEventArgs e)
    {
        AddCustomKeywordsFromInput();
    }

    private void AddCustomKeywordsFromInput()
    {
        var raw = WakeCustomBox.Text ?? "";
        var parts = raw.Split(new[] { ',', '，', ';', '；', '、', ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return;
        int added = 0;
        var problems = new List<string>();
        foreach (var w in parts)
        {
            if (w.Length > 12) { problems.Add($"「{w}」超过 12 个字"); continue; }
            if (_customKeywords.Any(x => string.Equals(x, w, StringComparison.OrdinalIgnoreCase))) continue;
            if (_customKeywords.Count >= 8) { problems.Add("附加唤醒词最多 8 个"); break; }
            if (!WakeKeywordBuilder.TryBuildLine(w, out _, out var err))
            {
                problems.Add($"「{w}」{err}");
                continue;
            }
            _customKeywords.Add(w);
            added++;
        }
        WakeCustomBox.Text = "";
        if (problems.Count > 0)
            StatusText.Text = "部分唤醒词未添加：" + string.Join("；", problems) + "。";
        else if (added > 0)
            StatusText.Text = $"已添加 {added} 个附加唤醒词（点「保存并应用」后重新加载离线唤醒引擎）。";
    }

    private void RemoveCustomKeywordBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string word)
        {
            _customKeywords.Remove(word);
            StatusText.Text = $"已移除附加唤醒词「{word}」（保存后生效）。";
        }
    }

    // ==================== 快捷键录制 ====================

    private void HotkeyRecordBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_recordingHotkey)
        {
            ResetHotkeyRecording();
            HotkeyHintText.Text = "已取消录制。点击「录制快捷键」后直接按下组合键（Esc 取消）；也可以手动输入。";
            return;
        }
        _recordingHotkey = true;
        HotkeyRecordBtn.Content = "请按组合键…";
        HotkeyHintText.Text = "正在录制：请直接按下想用的组合键（至少包含 Ctrl / Alt / Shift / Win 之一，F1 - F12 可单独使用）；按 Esc 取消。";
    }

    private void ResetHotkeyRecording()
    {
        _recordingHotkey = false;
        if (HotkeyRecordBtn != null) HotkeyRecordBtn.Content = "录制快捷键";
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (_recordingHotkey)
        {
            ResetHotkeyRecording();
            HotkeyHintText.Text = "窗口失去焦点，已取消录制。点「录制快捷键」重新录制，或直接手动输入。";
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_recordingHotkey) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            e.Handled = true;
            ResetHotkeyRecording();
            HotkeyHintText.Text = "已取消录制。点击「录制快捷键」后直接按下组合键（Esc 取消）；也可以手动输入。";
            return;
        }
        if (IsModifierKey(key)) { e.Handled = true; return; }

        e.Handled = true;
        var mods = Keyboard.Modifiers;
        bool win = Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin);
        if (TryFormatHotkey(key, mods, win, out var text, out var error))
        {
            WakeHotkeyBox.Text = text;
            ResetHotkeyRecording();
            HotkeyHintText.Text = $"已录制：{text}。点右下角「保存并应用」后立即生效。";
            StatusText.Text = $"已录制快捷键 {text}（保存并应用后生效）。";
        }
        else
        {
            HotkeyHintText.Text = error;
        }
    }

    private static bool IsModifierKey(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None;

    private static bool TryFormatHotkey(Key key, ModifierKeys mods, bool winDown, out string text, out string error)
    {
        text = "";
        error = "";
        string? keyName = null;
        bool isFunction = false;
        if (key >= Key.A && key <= Key.Z) keyName = key.ToString();
        else if (key >= Key.D0 && key <= Key.D9) keyName = ((char)('0' + (key - Key.D0))).ToString();
        else if (key >= Key.F1 && key <= Key.F12) { keyName = key.ToString(); isFunction = true; }
        else keyName = key switch
        {
            Key.Space => "Space",
            Key.Return => "Enter",
            Key.Tab => "Tab",
            Key.Back => "Backspace",
            Key.Delete => "Delete",
            Key.Up => "Up",
            Key.Down => "Down",
            Key.Left => "Left",
            Key.Right => "Right",
            Key.Home => "Home",
            Key.End => "End",
            Key.PageUp => "PageUp",
            Key.PageDown => "PageDown",
            Key.Insert => "Insert",
            Key.OemPlus => "=",
            Key.OemMinus => "-",
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            Key.OemQuestion => "/",
            Key.OemTilde => "`",
            Key.OemSemicolon => ";",
            Key.OemOpenBrackets => "[",
            Key.OemPipe => "\\",
            Key.OemCloseBrackets => "]",
            Key.OemQuotes => "'",
            _ => null
        };
        if (keyName == null)
        {
            error = "这个按键暂不支持作为全局快捷键，请换一个组合键（字母、数字、F1-F12、空格、方向键等）。";
            return false;
        }
        var parts = new List<string>();
        bool hasModifier = false;
        if (mods.HasFlag(ModifierKeys.Control)) { parts.Add("Ctrl"); hasModifier = true; }
        if (mods.HasFlag(ModifierKeys.Alt)) { parts.Add("Alt"); hasModifier = true; }
        if (mods.HasFlag(ModifierKeys.Shift)) { parts.Add("Shift"); hasModifier = true; }
        if (winDown) { parts.Add("Win"); hasModifier = true; }
        if (!hasModifier && !isFunction)
        {
            error = "全局快捷键至少需要按住 Ctrl / Alt / Shift / Win 中的一个（F1 - F12 可以单独使用），否则容易误触。请重新按下组合键。";
            return false;
        }
        parts.Add(keyName);
        var candidate = string.Join("+", parts);
        if (!Win32.TryParseHotkey(candidate, out _, out _))
        {
            error = "这个组合键无法注册（格式不受支持），请换一个。";
            return false;
        }
        text = candidate;
        return true;
    }

    private void ResetHotkeyBtn_Click(object sender, RoutedEventArgs e)
    {
        ResetHotkeyRecording();
        WakeHotkeyBox.Text = "Ctrl+Alt+Space";
        HotkeyHintText.Text = "已恢复默认快捷键 Ctrl+Alt+Space。点「保存并应用」后生效。";
    }

    // ==================== 测试连接 ====================

    private async void TestConnectionBtn_Click(object sender, RoutedEventArgs e)
    {
        var draft = BuildDraft();
        if (string.IsNullOrWhiteSpace(draft.Model.BaseUrl))
        {
            TestResultText.Text = "请先填写接口地址 BaseUrl。";
            return;
        }
        TestConnectionBtn.IsEnabled = false;
        TestResultText.Text = "正在请求模型…";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            var llm = new LlmClient();
            var messages = new List<ChatMessage> { ChatMessage.User("你好，请只回复四个字：连接成功") };
            var turn = await llm.ChatAsync(draft.Model, messages, null, cts.Token);
            var reply = (turn.Content ?? string.Empty).Trim().Replace("\n", " ");
            if (reply.Length > 80) reply = reply[..80] + "…";
            TestResultText.Text = "连接成功，模型回复：" + (reply.Length > 0 ? reply : "（空）");
        }
        catch (OperationCanceledException)
        {
            TestResultText.Text = "连接超时（45 秒），请检查网络和接口地址。";
        }
        catch (Exception ex)
        {
            TestResultText.Text = "连接失败：" + ex.Message;
        }
        finally
        {
            TestConnectionBtn.IsEnabled = true;
        }
    }

    // ==================== 记忆 ====================

    private void RefreshMemoryUi()
    {
        var snap = _service.GetMemorySnapshot();
        var now = DateTime.Now;
        int days = Math.Max(1, snap.DaysKnown(now));
        int stage = snap.StageIndex(now);
        MemoryStatusText.Text = $"认识第 {days} 天 · 已互动 {snap.InteractionCount} 次 · 亲密度 {snap.Affinity}/100 · 关系阶段：{MemoryState.StageName(stage)}（{snap.FirstMetDate} 第一次见面）";
        MemorySummaryText.Text = string.IsNullOrWhiteSpace(snap.Summary)
            ? "长期印象：暂无（多聊几次，小豆会慢慢形成对你的印象）。"
            : "长期印象：" + snap.Summary;
        MemoryFactsList.ItemsSource = snap.Facts.Count == 0
            ? new[] { "（还没有记住任何事，可以对小豆说“记住我喜欢喝拿铁”）" }
            : snap.Facts.ToArray();
        MemoryTopicsText.Text = snap.RecentTopics.Count == 0 ? "最近聊过：暂无" : "最近聊过：" + string.Join("；", snap.RecentTopics);
    }

    private void RefreshMemoryBtn_Click(object sender, RoutedEventArgs e)
    {
        RefreshMemoryUi();
        StatusText.Text = "记忆状态已刷新。";
    }

    private void ClearMemoryBtn_Click(object sender, RoutedEventArgs e)
    {
        var r = MessageBox.Show(this,
            "确定要清空全部记忆吗？\n\n会清除：\n· 小豆记住的关于你的所有事实\n· 最近话题与长期印象摘要\n· 持久化的聊天历史\n· 认识天数、互动次数与亲密度（回到刚认识的状态）\n\n此操作不可恢复。",
            "清空全部记忆", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (r != MessageBoxResult.Yes) return;
        _service.ClearAllMemory(resetRelationship: true);
        RefreshMemoryUi();
        StatusText.Text = "全部记忆已清空，关系重新从初识开始。";
    }

    // ==================== 自定义 APP 路径 ====================

    private void UpdateAppsEmptyHint()
    {
        AppsEmptyHint.Visibility = _apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AppBrowseBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择应用程序或快捷方式",
            Filter = "程序或快捷方式 (*.exe;*.lnk;*.bat;*.cmd;*.url)|*.exe;*.lnk;*.bat;*.cmd;*.url|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;
        AppPathBox.Text = dlg.FileName;
        if (string.IsNullOrWhiteSpace(AppAliasBox.Text))
            AppAliasBox.Text = System.IO.Path.GetFileNameWithoutExtension(dlg.FileName);
    }

    private void AppAddBtn_Click(object sender, RoutedEventArgs e)
    {
        var alias = AppAliasBox.Text.Trim();
        var path = AppPathBox.Text.Trim().Trim('"');
        if (alias.Length == 0 || path.Length == 0)
        {
            StatusText.Text = "别名和路径都要填写（路径也可以是一个网址）。";
            return;
        }
        if (alias.Length > 24)
        {
            StatusText.Text = "别名太长了，最多 24 个字。";
            return;
        }
        int existing = _apps.ToList().FindIndex(a => string.Equals(a.Alias, alias, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0) _apps.RemoveAt(existing);
        _apps.Add(new CustomAppItem { Alias = alias, Path = path });
        AppAliasBox.Text = "";
        AppPathBox.Text = "";
        UpdateAppsEmptyHint();
        StatusText.Text = $"已添加「{alias}」→ {path}（点「保存并应用」后生效）";
    }

    private void AppRemoveBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is CustomAppItem item)
        {
            _apps.Remove(item);
            UpdateAppsEmptyHint();
            StatusText.Text = $"已移除「{item.Alias}」（点「保存并应用」后生效）";
        }
    }

    // ==================== 离线 ASR 模型 ====================

    private void CheckAsrStatus()
    {
        string dir = _service.Recognizer.ModelDir(_cfg);
        bool installed = _service.Recognizer.IsInstalled(_cfg);
        bool onC = AppPaths.IsOnCDrive(dir);
        AsrDirText.Text = "保存位置：" + dir + (onC ? "（警告：位于 C 盘，请把数据目录改到非 C 盘）" : "（不在 C 盘）");
        if (installed)
        {
            double mb = 0;
            foreach (var f in ModelDownloadService.AsrFiles)
            {
                var p = System.IO.Path.Combine(dir, f.Name);
                if (File.Exists(p)) mb += new FileInfo(p).Length / 1048576.0;
            }
            AsrStatusText.Text = $"离线识别模型已安装完整，共 {mb:0.0} MB。唤醒后的中文识别完全在本机完成，实时流式出字。";
            AsrDownloadBtn.Content = "校验 / 补全离线模型";
            AsrStatusBadge.Background = new SolidColorBrush(Color.FromRgb(0xE7, 0xF8, 0xF1));
            AsrStatusBadgeText.Text = "已安装";
            AsrStatusBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(0x0E, 0x8A, 0x5F));
        }
        else
        {
            var missing = ModelDownloadService.AsrFiles.Where(f => !File.Exists(System.IO.Path.Combine(dir, f.Name))).Select(f => f.Name).ToList();
            AsrStatusText.Text = $"离线识别模型尚未安装完整（缺少 {(missing.Count > 0 ? string.Join("、", missing) : "部分文件")}）。未安装时可以用云端识别兜底，但需要在「模型接入」里配置接口和 AsrModel。";
            AsrDownloadBtn.Content = "一键下载离线模型（约 165 MB）";
            AsrStatusBadge.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF4, 0xE5));
            AsrStatusBadgeText.Text = "未安装";
            AsrStatusBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x5B, 0x00));
            if (_asrDownloadCts == null) AsrProgressBar.Value = 0;
        }
    }

    private async void AsrDownloadBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_asrDownloadCts != null) return;
        string dir = _service.Recognizer.ModelDir(_cfg);
        if (AppPaths.IsOnCDrive(dir))
        {
            AsrProgressText.Text = "拒绝下载：识别模型目录位于 C 盘。请先在「数据目录」里把数据根目录改到非 C 盘并重启小豆。";
            return;
        }
        var cts = new CancellationTokenSource();
        _asrDownloadCts = cts;
        AsrDownloadBtn.IsEnabled = false;
        AsrCancelBtn.IsEnabled = true;
        AsrProgressBar.Value = 0;
        AsrProgressText.Text = "正在准备下载…（约 165 MB，下载到 " + dir + "）";
        try
        {
            var downloader = new ModelDownloadService();
            var progress = new Progress<(string FileName, long Done, long Total)>(p =>
            {
                double pct = p.Total > 0 ? p.Done * 100.0 / p.Total : 0;
                AsrProgressBar.Value = pct;
                AsrProgressText.Text = $"正在下载 {p.FileName} · 总进度 {pct:0.0}% · {p.Done / 1048576.0:0.0} / {p.Total / 1048576.0:0.0} MB";
            });
            await downloader.DownloadAllAsync(dir, progress, cts.Token);
            AsrProgressBar.Value = 100;
            AsrProgressText.Text = "下载完成，正在加载离线识别模型…";
            await _service.Recognizer.WarmupAsync(_cfg);
            CheckAsrStatus();
            AsrProgressText.Text = "离线识别模型已就绪，现在可以完全离线识别中文了。";
            StatusText.Text = "离线识别模型安装完成并已加载。";
        }
        catch (OperationCanceledException)
        {
            AsrProgressText.Text = "已取消下载。已下载的部分会保留，下次点击下载会自动断点续传。";
        }
        catch (Exception ex)
        {
            AsrProgressText.Text = "下载失败：" + ex.Message;
        }
        finally
        {
            _asrDownloadCts = null;
            cts.Dispose();
            AsrDownloadBtn.IsEnabled = true;
            AsrCancelBtn.IsEnabled = false;
        }
    }

    private void AsrCancelBtn_Click(object sender, RoutedEventArgs e)
    {
        try { _asrDownloadCts?.Cancel(); } catch { }
    }

    // ==================== 数据目录 ====================

    private void DataRootBrowseBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择数据根目录（不能是 C 盘）",
            InitialDirectory = Directory.Exists(DataRootBox.Text.Trim()) ? DataRootBox.Text.Trim() : AppPaths.Root
        };
        if (dlg.ShowDialog(this) == true)
        {
            DataRootBox.Text = dlg.FolderName;
            if (AppPaths.IsOnCDrive(dlg.FolderName))
                StatusText.Text = "不能选择 C 盘目录，请换一个非 C 盘位置（例如 D:\\XiaoDouData）。";
        }
    }

    private void DataRootDefaultBtn_Click(object sender, RoutedEventArgs e)
    {
        DataRootBox.Text = AppPaths.DefaultRoot;
        StatusText.Text = "已填入默认数据目录：点「保存并应用」后生效。";
    }

    private static string NormPath(string? p)
    {
        var t = (p ?? "").Trim().Trim('"');
        if (t.Length == 0) return "";
        try { return Path.GetFullPath(t).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return t; }
    }

    private static void CopyFileIfExists(string src, string dst, bool overwrite = true)
    {
        try
        {
            if (!File.Exists(src)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst, overwrite);
        }
        catch (Exception ex) { AppLog.Warn("Migrate file failed " + src + ": " + ex.Message); }
    }

    /// <summary>把当前数据目录里的配置、记忆、语音包、唤醒词和离线模型复制到新的数据根目录（不删旧目录）。</summary>
    private static void MigrateDataToNewRoot(string newRoot)
    {
        try
        {
            var newData = Path.Combine(newRoot, "data");
            Directory.CreateDirectory(newData);
            foreach (var name in new[] { "config.json", "memory.json", "memory_chat.json", "voicepacks.json", "keywords.txt" })
                CopyFileIfExists(Path.Combine(AppPaths.DataDir, name), Path.Combine(newData, name));
            foreach (var name in new[] { "encoder.int8.onnx", "decoder.onnx", "joiner.int8.onnx", "tokens.txt" })
            {
                CopyFileIfExists(Path.Combine(AppPaths.KwsDir, name), Path.Combine(newRoot, "models", "kws", name));
                var srcAsr = Path.Combine(AppPaths.AsrDir, name);
                var dstAsr = Path.Combine(newRoot, "models", "asr", name);
                if (File.Exists(srcAsr))
                {
                    // 已存在的离线模型不重复复制（体积约 165 MB）
                    if (!File.Exists(dstAsr) || new FileInfo(dstAsr).Length != new FileInfo(srcAsr).Length)
                        CopyFileIfExists(srcAsr, dstAsr);
                }
            }
        }
        catch (Exception ex) { AppLog.Warn("Migrate data failed: " + ex.Message); }
    }

    // ==================== 打开目录 / 保存 / 重载 ====================

    private void OpenDataDirBtn_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(AppPaths.DataDir) { UseShellExecute = true }); }
        catch (Exception ex) { StatusText.Text = "打开目录失败：" + ex.Message; }
    }

    private void OpenLogBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(AppPaths.LogFile))
                Process.Start(new ProcessStartInfo("notepad.exe", "\"" + AppPaths.LogFile + "\"") { UseShellExecute = true });
            else
                StatusText.Text = "日志文件还不存在：" + AppPaths.LogFile;
        }
        catch (Exception ex)
        {
            StatusText.Text = "打开日志失败：" + ex.Message;
        }
    }

    private void SaveBtn_Click(object sender, RoutedEventArgs e)
    {
        ResetHotkeyRecording();
        var old = _cfg.Clone();
        var draft = BuildDraft();

        if (draft.Wake.Enabled)
        {
            if (!WakeKeywordBuilder.TryBuildLine(draft.Wake.Keyword, out _, out var kwError))
            {
                StatusText.Text = "主唤醒词无效：" + kwError;
                return;
            }
            var badCustom = new List<string>();
            foreach (var w in draft.Wake.CustomKeywords)
                if (!WakeKeywordBuilder.TryBuildLine(w, out _, out _)) badCustom.Add(w);
            if (badCustom.Count > 0)
            {
                StatusText.Text = "这些附加唤醒词无法使用（请改成中文）：" + string.Join("、", badCustom) + "。请修改后再保存。";
                return;
            }
        }
        if (!Win32.TryParseHotkey(draft.Wake.Hotkey, out _, out _))
        {
            StatusText.Text = $"热键格式不正确：{draft.Wake.Hotkey}。示例：Ctrl+Alt+Space、Win+Shift+J";
            return;
        }
        if (!string.IsNullOrWhiteSpace(draft.LocalAsr.ModelDir) && AppPaths.IsOnCDrive(draft.LocalAsr.ModelDir))
        {
            StatusText.Text = "离线识别模型目录不能放在 C 盘，请把数据目录改到非 C 盘。";
            return;
        }

        // 数据根目录变更预校验（真正写指针在保存配置之后）
        string currentRoot = NormPath(_pendingRoot ?? AppPaths.Root);
        string wantedRootRaw = DataRootBox.Text.Trim();
        string wantedRoot = wantedRootRaw.Length == 0 ? NormPath(AppPaths.DefaultRoot) : NormPath(wantedRootRaw);
        bool rootChangeRequested = !string.Equals(wantedRoot, currentRoot, StringComparison.OrdinalIgnoreCase);
        string validatedRoot = "";
        if (rootChangeRequested)
        {
            if (!AppPaths.ValidateDataRoot(wantedRootRaw.Length == 0 ? AppPaths.DefaultRoot : wantedRootRaw, out validatedRoot, out var rootError))
            {
                StatusText.Text = rootError;
                return;
            }
            wantedRoot = validatedRoot;
        }

        try
        {
            ConfigStore.Save(AppPaths.ConfigFile, draft);
        }
        catch (Exception ex)
        {
            StatusText.Text = "保存配置失败：" + ex.Message;
            return;
        }

        // 把保存后的配置写回宿主持有的同一个 AppConfig 实例
        _cfg.Model = draft.Model;
        _cfg.Wake = draft.Wake;
        _cfg.Voice = draft.Voice;
        _cfg.Conversation = draft.Conversation;
        _cfg.Persona = draft.Persona;
        _cfg.Behavior = draft.Behavior;
        _cfg.LocalAsr = draft.LocalAsr;
        _cfg.CustomApps = draft.CustomApps;

        bool wakeChanged = old.Wake.Keyword != draft.Wake.Keyword
            || !old.Wake.CustomKeywords.SequenceEqual(draft.Wake.CustomKeywords, StringComparer.OrdinalIgnoreCase)
            || old.Wake.IncludeBuiltinKeywords != draft.Wake.IncludeBuiltinKeywords
            || old.Wake.Enabled != draft.Wake.Enabled
            || Math.Abs(old.Wake.Threshold - draft.Wake.Threshold) > 0.001f
            || Math.Abs(old.Wake.Score - draft.Wake.Score) > 0.001f
            || !string.Equals(old.Wake.Hotkey, draft.Wake.Hotkey, StringComparison.OrdinalIgnoreCase);

        try
        {
            _onSaved(wakeChanged);
        }
        catch (Exception ex)
        {
            AppLog.Error("Apply settings failed", ex);
            StatusText.Text = "已写入配置，但应用时出错：" + ex.Message;
            return;
        }

        // 写入自定义数据目录指针 + 迁移数据
        bool rootChanged = false;
        if (rootChangeRequested)
        {
            if (!AppPaths.SetPendingRoot(validatedRoot, out var normalizedRoot, out var rootError))
            {
                StatusText.Text = "配置已保存，但数据目录切换失败：" + rootError;
                return;
            }
            if (!string.Equals(normalizedRoot, currentRoot, StringComparison.OrdinalIgnoreCase))
            {
                rootChanged = true;
                StatusText.Text = "正在把配置、记忆和模型复制到新的数据目录…";
                Mouse.OverrideCursor = Cursors.Wait;
                try { MigrateDataToNewRoot(normalizedRoot); }
                finally { Mouse.OverrideCursor = null; }
                _pendingRoot = normalizedRoot;
            }
        }

        _loading = true;
        try
        {
            // 若只是改了待生效的数据目录，LoadFromConfig 会读 _pendingRoot 显示新目录
            LoadFromConfig();
        }
        finally { _loading = false; }

        StatusText.Text = "已保存并应用。" + (wakeChanged ? " 唤醒词 / 快捷键已重新加载。" : "");
        UpdateWakeStatus();
        _ = LoadVoicesAsync();
        CheckAsrStatus();

        if (rootChanged)
        {
            var res = MessageBox.Show(this,
                "数据目录已改为：\n" + _pendingRoot + "\n\n配置、记忆和模型已复制到新目录（旧目录文件保留）。\n需要重启小豆才能生效，现在立即重启吗？",
                "更改数据目录", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res == MessageBoxResult.Yes)
            {
                _restart();
                return;
            }
            StatusText.Text = "已保存。新的数据目录将在下次启动小豆时生效。";
        }
    }

    private void ReloadBtn_Click(object sender, RoutedEventArgs e)
    {
        ResetHotkeyRecording();
        _pendingRoot = null;
        LoadFromConfig();
        RefreshMemoryUi();
        CheckAsrStatus();
        UpdateWakeStatus();
        _ = LoadVoicesAsync();
        StatusText.Text = "已放弃未保存的修改并重新载入当前配置。";
    }
}