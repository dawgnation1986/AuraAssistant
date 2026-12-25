using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AuraAssistant.Effects;
using AuraAssistant.Services;

namespace AuraAssistant;

public partial class MainWindow : Window, IIslandView
{
    private enum IslandState { Idle, Ambient, Listening, Thinking, Speaking, Result, Error }

    private const double CompactWidth = 168;
    private const double HoverWidth = 208;
    private const double AmbientWidth = 198;
    private const double ExpandedWidth = 640;
    private const double CompactHeight = 46;
    private const double ExpandedHeight = 108;
    private const double ExpandedHeightTall = 132;
    private const double CompactRadius = 23;
    private const double ExpandedRadius = 38;
    private const double GlassInset = 28;
    /// <summary>胶囊距屏幕上沿 DIP：由 28 收紧到 8，几乎贴顶，只保留一圈光晕/折射的可见空间。</summary>
    private const double PillTopOffset = 8;
    // 固定画布尺寸：最大展开面板 + 四周留边，用于折射采样（19 DIP）、光晕（15 DIP）与投影
    private const double RootWidth = ExpandedWidth + GlassInset * 2;
    private const double RootHeight = ExpandedHeightTall + GlassInset * 2;
    private const int HotkeyId = 0xA11A;
    private const double PillAnimMs = 320;

    private IslandState _state = IslandState.Idle;
    private bool _hover;
    private string _wakeWord = "小豆同学";
    private string _assistantName = "小豆";

    // 中键拖动 / 位置持久化
    private bool _dragging;
    private Point _dragStartCursorDip;
    private double _dragStartLeft, _dragStartTop;
    private bool _manualPlacement;
    private double _manualLeft, _manualTop;
    public event Action<double, double, string>? PlacementChanged;
    private readonly DispatcherTimer _collapseTimer;
    private int _autoCollapseSeconds = 6;
    private bool _showMicHud = true;
    private bool _panelPinned;
    private string _modeText = "普通模式";
    private string _ownerTitleText = "";
    private bool _pendingSingleClick;
    private readonly DispatcherTimer _clickTimer;
    private IntPtr _hwnd;
    private HwndSource? _source;

    // 液态/毛玻璃：固定画布 + 缓存桌面背景 + 逐帧重绘（折射/色散/流动高光/外圈光晕/内部水感模糊）
    private readonly GlassBackdropSampler _sampler = new();
    private readonly LiquidGlassRenderer _glass = new();
    private readonly DispatcherTimer _glassTimer;
    private readonly DateTime _startedAt = DateTime.UtcNow;
    private bool _glassReady;
    private int _tickCount;
    // 胶囊当前动画值（DIP）：窗口固定，胶囊在 Root 内居中变形
    private double _pillW = CompactWidth;
    private double _pillH = CompactHeight;
    private double _pillRadius = CompactRadius;
    private double _animFromW = CompactWidth, _animFromH = CompactHeight, _animFromR = CompactRadius;
    private double _animToW = CompactWidth, _animToH = CompactHeight, _animToR = CompactRadius;
    private DateTime _animStart = DateTime.MinValue;
    private DateTime _lastCaptureAt = DateTime.MinValue;
    private bool _captureScheduled;
        private DateTime _lastRenderLogAt = DateTime.MinValue;
    private GlassKind _glassKind = GlassKind.Liquid;
    private Color _glassTintColor = Color.FromRgb(0xF4, 0xF8, 0xFF);
    private double _glassTime = 0.5;

    private string DisplayName => string.IsNullOrWhiteSpace(_assistantName) ? _wakeWord : _assistantName.Trim();

    // 右上角麦克风状态控件（仅在手动触发的聆听会话中出现）
    private MicHudWindow? _hud;
    private bool _hudWanted;

    public event Action? ManualListenRequested;
    /// <summary>在展开大面板里点击麦克风：保持大面板聆听，不缩回小胶囊。</summary>
    public event Action? ExpandedListenRequested;
    public event Action? SettingsRequested;
    public event Action? StopRequested;
    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    public event Action? HotkeyPressed;

    public bool IsBusy => _state is IslandState.Listening or IslandState.Thinking or IslandState.Speaking;
    public bool IsIdleLike => _state is IslandState.Idle or IslandState.Result or IslandState.Error;
    /// <summary>灵动岛胶囊底边（DIP），供设置窗口避让。</summary>
    public double IslandBottomDip => Top + PillTopOffset + _pillH;

    public MainWindow()
    {
        InitializeComponent();

        _collapseTimer = new DispatcherTimer();
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            if (!_hover && _state is IslandState.Result or IslandState.Error) ShowIdle();
        };

        // 单击立即反馈（150ms 内先不动作，给双击留出判定窗口）：双击命中时取消待执行的单击，不闪一下聆听
        _clickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _clickTimer.Tick += (_, _) =>
        {
            _clickTimer.Stop();
            if (!_pendingSingleClick) return;
            _pendingSingleClick = false;
            HandlePillSingleClick();
        };

        // 性能：只有当灵动岛展开/收起时才启动这个定时器做形变动画；静止待命/展开/结果态完全不重绘（0 CPU）。
        // 之前静止态 20fps 持续重绘整块 696×188 分层窗口，在远程桌面/软件合成下会把整个系统拖卡。
        _glassTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _glassTimer.Tick += (_, _) => OnGlassTick();

        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) =>
        {
            AppLog.Info("MainWindow Loaded: entering");
            _pillW = CompactWidth; _pillH = CompactHeight; _pillRadius = CompactRadius;
            Pill.Width = _pillW; Pill.Height = _pillH;
            PositionTopCenter();
            ShowIdle();
            SampleBackdrop();
            RenderGlass();
            AppLog.Info("Glass renderer initialized (on-demand rendering, idle timer stopped)");
            AppLog.Info("MainWindow Loaded: done");
        };
        Closed += (_, _) =>
        {
            try { _glassTimer.Stop(); } catch { }
            try { _hud?.Close(); } catch { }
            _sampler.Dispose();
        };
    }

    private void MicBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        // 展开面板里的麦克风按钮：空闲时直接在大面板内开始聆听（不缩成小胶囊）；正在聆听/思考时再点一次等于停止
        if (IsBusy) { StopRequested?.Invoke(); ShowIdle(); }
        else ExpandedListenRequested?.Invoke();
    }

    private void StopBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        StopRequested?.Invoke();
        // 待命概览里没有进行中的任务时，停止按钮也要有反馈：直接收起回小胶囊
        ShowIdle();
    }

    private void SettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        SettingsRequested?.Invoke();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (IsBusy) StopRequested?.Invoke();
        else ShowIdle();
    }

    public void ApplyBehavior(int autoCollapseSeconds, bool showMicHud = true)
    {
        _autoCollapseSeconds = Math.Clamp(autoCollapseSeconds, 2, 60);
        RunOnUi(() =>
        {
            _showMicHud = showMicHud;
            if (!_showMicHud && _hudWanted) HideHud();
        });
    }

    /// <summary>更新收起状态显示的助手名/唤醒词（悬停时显示“点击说话”，不改变宽度）。</summary>
    public void ApplyWakeWord(string keyword)
    {
        var w = string.IsNullOrWhiteSpace(keyword) ? "小豆同学" : keyword.Trim();
        RunOnUi(() =>
        {
            _wakeWord = w;
            if (_state == IslandState.Idle) ApplyIdleVisual();
            else if (_state == IslandState.Listening && CompactContent.Visibility == Visibility.Visible) SetCompactText("正在聆听");
        });
    }

    /// <summary>更新收起小窗与展开面板的称呼信息：助手名、主唤醒词、当前模式、对主人的称呼。</summary>
    public void ApplySummary(string keyword, string modeText, string ownerTitle, string assistantName = "")
    {
        RunOnUi(() =>
        {
            _wakeWord = string.IsNullOrWhiteSpace(keyword) ? "小豆同学" : keyword.Trim();
            _assistantName = string.IsNullOrWhiteSpace(assistantName) ? "小豆" : assistantName.Trim();
            _modeText = string.IsNullOrWhiteSpace(modeText) ? "普通模式" : modeText.Trim();
            _ownerTitleText = (ownerTitle ?? "").Trim();
            if (_hud != null) _hud.SetAssistantName(_assistantName);
            if (_state == IslandState.Idle) ApplyIdleVisual();
        });
    }

    /// <summary>启动时恢复上次保存的放置方式：top-center 自动居中，manual 使用上次拖动/语音移动后的坐标。</summary>
    public void ApplyPlacement(string mode, double? left, double? top)
    {
        RunOnUi(() =>
        {
            if (string.Equals(mode, "manual", StringComparison.OrdinalIgnoreCase) && left.HasValue && top.HasValue
                && !double.IsNaN(left.Value) && !double.IsNaN(top.Value))
            {
                _manualPlacement = true;
                _manualLeft = left.Value;
                _manualTop = top.Value;
            }
            else
            {
                _manualPlacement = false;
            }
            if (IsLoaded) PositionTopCenter();
        });
    }

    // ==================== 液态玻璃 ====================

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        if (_hwnd == IntPtr.Zero) return;
        Win32.MakeNonActivatingOverlay(_hwnd);
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);

        // 实时采样：直接截屏后把胶囊覆盖的区域用外圈桌面像素重建（不做捕获排除），
        // 所以灵动岛在屏幕上、录屏、云电脑串流和用户截屏里始终可见，也不会阻塞 UI 线程。
        // 静态截图调试模式（AURA_GLASS_BACKDROP）不采样屏幕，直接裁静态图。
        AppLog.Info("Liquid glass sampling: " + (_sampler.UsesStaticBackdrop ? "static backdrop (debug)" : "live capture + edge inpaint"));
    }

    private int _animFrames;
    private double _animRenderMs;

    public void ApplyGlassStyle(string? style)
    {
        var k = string.Equals(style, "frosted", StringComparison.OrdinalIgnoreCase) ? GlassKind.Frosted : GlassKind.Liquid;
        if (_glassKind == k) return;
        _glassKind = k;
        if (IsLoaded) RenderGlass();
    }

    private void OnGlassTick()
    {
        if (!IsVisible || _animStart == DateTime.MinValue)
        {
            _glassTimer.Stop();
            return;
        }
        var now = DateTime.UtcNow;
        double tsec = (now - _startedAt).TotalSeconds;
        _glassTime = 0.5 + 0.26 * Math.Sin(tsec * 0.9);

        double p = Math.Clamp((now - _animStart).TotalMilliseconds / PillAnimMs, 0.0, 1.0);
        double e = 1.0 - Math.Pow(1.0 - p, 3.0);
        _pillW = _animFromW + (_animToW - _animFromW) * e;
        _pillH = _animFromH + (_animToH - _animFromH) * e;
        _pillRadius = _animFromR + (_animToR - _animFromR) * e;
        double maxR = Math.Min(_pillW, _pillH) * 0.5;
        if (_pillRadius > maxR) _pillRadius = maxR;
        Pill.Width = _pillW;
        Pill.Height = _pillH;
        if (p >= 1.0)
        {
            _pillW = _animToW; _pillH = _animToH; _pillRadius = Math.Min(_animToR, Math.Min(_pillW, _pillH) * 0.5);
            Pill.Width = _pillW; Pill.Height = _pillH;
            _animStart = DateTime.MinValue;
        }
        _tickCount++;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        RenderGlass();
        sw.Stop();
        _animFrames++;
        _animRenderMs += sw.Elapsed.TotalMilliseconds;

        if (p >= 1.0)
        {
            _glassTimer.Stop();
            if (_animFrames > 0)
                AppLog.Info($"Glass anim: frames={_animFrames}, avgRender={_animRenderMs / _animFrames:0.0}ms, pill={_pillW:0}x{_pillH:0}");
            _animFrames = 0; _animRenderMs = 0;
        }
    }

    private void RenderGlass()
    {
        int outW = (int)Math.Round(RootWidth), outH = (int)Math.Round(RootHeight);
        double pillX = (RootWidth - _pillW) * 0.5;
        double pillY = PillTopOffset; // 顶部固定：胶囊贴近屏幕上沿，展开只向下生长
        bool expanded = _pillW > 320 || _panelPinned;
        var bmp = _glass.Render(outW, outH, pillX, pillY, _pillW, _pillH, _pillRadius, _glassTime, _glassKind, expanded, _glassTintColor);
        if (bmp != null && !ReferenceEquals(GlassImage.Source, bmp)) GlassImage.Source = bmp;
    }

    private void SampleBackdrop()
    {
        if (!IsLoaded || !IsVisible) return;
        try
        {
            int outW = (int)Math.Round(RootWidth), outH = (int)Math.Round(RootHeight);
            var dpi = VisualTreeHelper.GetDpi(Root);
            var origin = Root.PointToScreen(new Point(0, 0));
            int pxX = (int)Math.Round(origin.X);
            int pxY = (int)Math.Round(origin.Y);
            int pxW = Math.Max(8, (int)Math.Round(outW * dpi.DpiScaleX));
            int pxH = Math.Max(8, (int)Math.Round(outH * dpi.DpiScaleY));
            int pillX = (int)Math.Round((RootWidth - _pillW) * 0.5);
            int pillY = (int)Math.Round(PillTopOffset);
            int pillW = Math.Max(8, (int)Math.Round(_pillW));
            int pillH = Math.Max(8, (int)Math.Round(_pillH));
            // 外扩 22 DIP 覆盖外圈彩色光晕（18）+投影（14），保证玻璃不会采到自己的倒影
            var img = _sampler.Sample(pxX, pxY, pxW, pxH, outW, outH, pillX, pillY, pillW, pillH, 22, inpaint: true);
            if (img != null)
            {
                bool first = !_glass.HasBackdrop;
                if (_glass.SetBackdrop(img as BitmapSource, outW, outH))
                {
                    _lastCaptureAt = DateTime.UtcNow;
                    _glassReady = true;
                    if (first)
                        AppLog.Info($"Glass first sample: px=({pxX},{pxY}) phys={pxW}x{pxH} -> canvas={outW}x{outH}, dpi={dpi.DpiScaleX:0.##}, static={_sampler.UsesStaticBackdrop}");
                }
            }
        }
        catch (Exception ex)
        {
            if (_glassReady) AppLog.Warn("SampleBackdrop: " + ex.Message);
            else { _glassReady = true; AppLog.Warn("SampleBackdrop failed: " + ex.Message); }
        }
    }

    private void UpdateGlassTint(Color tint)
    {
        _glassTintColor = tint;
        // 按需渲染：不在动画中时立即重绘这一帧（状态切换只画一次，不再靠常驻定时器轮询）
        if (IsLoaded && _animStart == DateTime.MinValue) RenderGlass();
    }

    // ==================== 热键 / 窗口消息 ====================

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(Win32.MA_NOACTIVATE);
        }
        if (msg == Win32.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            HotkeyPressed?.Invoke();
            return IntPtr.Zero;
        }
        return IntPtr.Zero;
    }

    /// <summary>注册全局热键；失败时返回 false 并给出原因。</summary>
    public bool RegisterGlobalHotkey(string hotkey, out string? error)
    {
        error = null;
        if (_hwnd == IntPtr.Zero)
        {
            error = "窗口尚未创建";
            return false;
        }
        Win32.UnregisterHotKey(_hwnd, HotkeyId);
        if (!Win32.TryParseHotkey(hotkey, out uint mods, out uint vk))
        {
            error = $"无法识别的热键：{hotkey}";
            return false;
        }
        if (!Win32.RegisterHotKey(_hwnd, HotkeyId, mods, vk))
        {
            error = $"热键 {hotkey} 可能已被其他程序占用";
            return false;
        }
        return true;
    }

    private void PositionTopCenter(double? widthOverride = null)
    {
        if (widthOverride is <= 0) widthOverride = null;
        if (_manualPlacement)
        {
            var (cl, ct) = ClampToVirtualScreen(_manualLeft, _manualTop);
            Left = cl;
            Top = ct;
            return;
        }
        double sw, sx;
        var dpi = VisualTreeHelper.GetDpi(this);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && Win32.TryGetMonitorBounds(hwnd, out var mb))
        {
            // Win32 返回物理像素；WPF 的 Left/Top 是 DIP，高 DPI 下必须除以缩放比，否则会偏到屏幕右侧
            sx = mb.Left / dpi.DpiScaleX;
            sw = (mb.Right - mb.Left) / dpi.DpiScaleX;
        }
        else
        {
            sx = 0;
            sw = SystemParameters.PrimaryScreenWidth;
        }
        double w = widthOverride ?? RootWidth;
        Left = Math.Round(sx + (sw - w) / 2.0);
        // 顶部直接贴屏幕上沿（胶囊本体 y=0，光晕超出屏幕部分自然裁掉）
        Top = hwnd != IntPtr.Zero && Win32.TryGetMonitorBounds(hwnd, out var mb2) ? mb2.Top / dpi.DpiScaleY - PillTopOffset : -PillTopOffset;
    }

    private bool _expandedAdjusted;
    private double _compactReturnLeft, _compactReturnTop;

    /// <summary>按“胶囊本体”而不是整个透明画布限制拖动范围：胶囊可以真正贴到屏幕任意一边，透明留边允许伸出屏幕。</summary>
    private (double left, double top) ClampToVirtualScreen(double left, double top)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var vb = Win32.GetVirtualScreenBoundsPhysical();
        double vl = vb.Left / dpi.DpiScaleX;
        double vt = vb.Top / dpi.DpiScaleY;
        double vw = (vb.Right - vb.Left) / dpi.DpiScaleX;
        double vh = (vb.Bottom - vb.Top) / dpi.DpiScaleY;
        double w = _pillW > 0 ? _pillW : CompactWidth;
        double h = _pillH > 0 ? _pillH : CompactHeight;
        double px = (RootWidth - w) * 0.5;
        double py = PillTopOffset;
        double minL = vl - px;
        double maxL = vl + vw - px - w;
        double minT = vt - py;
        double maxT = vt + vh - py - h;
        return (Math.Clamp(left, Math.Min(minL, maxL), Math.Max(minL, maxL)),
                Math.Clamp(top, Math.Min(minT, maxT), Math.Max(minT, maxT)));
    }

    /// <summary>展开成大面板时若窗口有一部分在屏幕外，自动把窗口挪回屏幕内，保证 640 宽的面板完整可见；收起时还原用户拖动的位置。</summary>
    private void EnsureExpandedPanelFits(double width, double height)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var vb = Win32.GetVirtualScreenBoundsPhysical();
        double vl = vb.Left / dpi.DpiScaleX;
        double vt = vb.Top / dpi.DpiScaleY;
        double vw = (vb.Right - vb.Left) / dpi.DpiScaleX;
        double vh = (vb.Bottom - vb.Top) / dpi.DpiScaleY;
        double px = (RootWidth - width) * 0.5;
        double minL = vl - px;
        double maxL = vl + vw - px - width;
        double minT = vt - PillTopOffset;
        double maxT = vt + vh - PillTopOffset - height;
        double targetL = Math.Clamp(Left, Math.Min(minL, maxL), Math.Max(minL, maxL));
        double targetT = Math.Clamp(Top, Math.Min(minT, maxT), Math.Max(minT, maxT));
        if (Math.Abs(targetL - Left) > 0.5 || Math.Abs(targetT - Top) > 0.5)
        {
            if (!_expandedAdjusted)
            {
                _compactReturnLeft = Left;
                _compactReturnTop = Top;
                _expandedAdjusted = true;
            }
            Left = targetL;
            Top = targetT;
        }
    }

    private Point CursorScreenDip(MouseEventArgs e)
    {
        var px = PointToScreen(e.GetPosition(this));
        var dpi = VisualTreeHelper.GetDpi(this);
        return new Point(px.X / dpi.DpiScaleX, px.Y / dpi.DpiScaleY);
    }

    // ==================== 中键拖动 / 语音移动 ====================

    private void Pill_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        e.Handled = true;
        _dragging = true;
        _dragStartCursorDip = CursorScreenDip(e);
        _dragStartLeft = Left;
        _dragStartTop = Top;
        Pill.CaptureMouse();
        Pill.Cursor = Cursors.SizeAll;
    }

    private void Pill_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || e.MiddleButton != MouseButtonState.Pressed) return;
        e.Handled = true;
        var p = CursorScreenDip(e);
        double nl = _dragStartLeft + (p.X - _dragStartCursorDip.X);
        double nt = _dragStartTop + (p.Y - _dragStartCursorDip.Y);
        var (cl, ct) = ClampToVirtualScreen(nl, nt);
        _manualPlacement = true;
        _manualLeft = cl;
        _manualTop = ct;
        Left = cl;
        Top = ct;
    }

    private void Pill_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || !_dragging) return;
        e.Handled = true;
        _dragging = false;
        Pill.ReleaseMouseCapture();
        Pill.Cursor = Cursors.Hand;
        _manualPlacement = true;
        _manualLeft = Left;
        _manualTop = Top;
        _expandedAdjusted = false;
        PlacementChanged?.Invoke(Left, Top, "manual");
    }

    private (double left, double top, double width, double height) GetMonitorDipBounds()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && Win32.TryGetMonitorBounds(hwnd, out var mb))
        {
            return (mb.Left / dpi.DpiScaleX, mb.Top / dpi.DpiScaleY,
                    (mb.Right - mb.Left) / dpi.DpiScaleX, (mb.Bottom - mb.Top) / dpi.DpiScaleY);
        }
        return (0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
    }

    /// <summary>语音指令触发的移动：支持九宫格方位与左右居中等（坐标全部换算为当前显示器 DIP）。</summary>
    public string MoveIslandToSlot(string slot)
    {
        string s = (slot ?? "top-center").Trim().ToLowerInvariant();
        string label = s switch
        {
            "top-left" => "左上角", "top-right" => "右上角", "center" => "屏幕中间",
            "bottom-left" => "左下角", "bottom-center" => "底部居中", "bottom-right" => "右下角",
            "left" => "屏幕左侧", "right" => "屏幕右侧", _ => "顶部居中"
        };
        RunOnUi(() =>
        {
            var (ml, mt, mw, mh) = GetMonitorDipBounds();
            double w = ActualWidth > 0 ? ActualWidth : RootWidth;
            double h = ActualHeight > 0 ? ActualHeight : RootHeight;
            double left, top;
            switch (s)
            {
                case "top-left": left = ml; top = mt; break;
                case "top-right": left = ml + mw - w; top = mt; break;
                case "center": left = ml + (mw - w) / 2; top = mt + (mh - h) / 2; break;
                case "bottom-left": left = ml; top = mt + mh - h - 8; break;
                case "bottom-center": left = ml + (mw - w) / 2; top = mt + mh - h - 8; break;
                case "bottom-right": left = ml + mw - w; top = mt + mh - h - 8; break;
                case "left": left = ml; top = mt + (mh - h) / 2; break;
                case "right": left = ml + mw - w; top = mt + (mh - h) / 2; break;
                default: left = ml + (mw - w) / 2; top = mt; s = "top-center"; break;
            }
            var (cl, ct) = ClampToVirtualScreen(left, top);
            if (s == "top-center")
            {
                // 回顶部居中 = 回到自动跟随屏幕居中，不写死坐标
                _manualPlacement = false;
                PositionTopCenter();
                cl = Left; ct = Top;
                PlacementChanged?.Invoke(cl, ct, "top-center");
            }
            else
            {
                _manualPlacement = true;
                _manualLeft = cl;
                _manualTop = ct;
                Left = cl;
                Top = ct;
                PlacementChanged?.Invoke(cl, ct, "manual");
            }
            SampleBackdrop();
        });
        return "好的，灵动岛已经移到" + label + "。";
    }

    private bool IsInsideButton(object? source)
    {
        var d = source as DependencyObject;
        while (d != null)
        {
            if (d is Button) return true;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : null;
        }
        return false;
    }

    // 悬停：助手名字平滑切换为「点击说话」，不改变胶囊宽度、不重建内容，鼠标停在上面不会闪烁
    private void Pill_MouseEnter(object sender, MouseEventArgs e)
    {
        _hover = true;
        CompactOrbGlow.Opacity = 0.68;
        if (_state == IslandState.Idle && !_panelPinned)
        {
            SetCompactText("点击说话", animate: true);
        }
        if (_state is IslandState.Result or IslandState.Error) _collapseTimer.Stop();
    }

    private void Pill_MouseLeave(object sender, MouseEventArgs e)
    {
        _hover = false;
        CompactOrbGlow.Opacity = 0.45;
        if (_state == IslandState.Idle && !_panelPinned)
        {
            SetCompactText(DisplayName, animate: true);
        }
        if (_state is IslandState.Result or IslandState.Error) RestartCollapseTimer();
    }

    private void SetCompactText(string text, bool animate = false)
    {
        if (CompactText.Text == text) return;
        CompactText.Text = text;
        if (animate && IsLoaded)
        {
            CompactText.BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1.0, TimeSpan.FromMilliseconds(110)));
        }
    }

    private DateTime _lastClickUpAt = DateTime.MinValue;

    // 自己按时间窗口判定双击（无激活分层窗的 ClickCount 不稳定）：
    // 第一次抬起后等 150ms 执行单击；在双击窗口内再次抬起则取消待执行单击/或撤销已开始的单击聆听，直接切换大面板。
    private double DoubleClickWindowMs => Math.Clamp(GetDoubleClickTime(), 380, 520) + 80;

    private void Pill_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource)) return;
        e.Handled = true;
        var now = DateTime.UtcNow;
        if ((now - _lastClickUpAt).TotalMilliseconds <= DoubleClickWindowMs)
        {
            _lastClickUpAt = DateTime.MinValue;
            _clickTimer.Stop();
            _pendingSingleClick = false;
            HandlePillDoubleClick();
            return;
        }
        _lastClickUpAt = now;
        _pendingSingleClick = true;
        _clickTimer.Stop();
        _clickTimer.Start();
    }

    private void HandlePillSingleClick()
    {
        if (_panelPinned)
        {
            _panelPinned = false;
            ApplyIdleVisual();
            return;
        }
        if (IsBusy)
        {
            StopRequested?.Invoke();
            return;
        }
        ManualListenRequested?.Invoke();
    }

    private void HandlePillDoubleClick()
    {
        // 双击：始终打开/收起「待命概览」大面板；若第一下单击已经启动了聆听，先取消再展开
        if (_panelPinned)
        {
            _panelPinned = false;
            if (IsBusy) StopRequested?.Invoke();
            HideHud();
            _state = IslandState.Idle;
            ApplyIdleVisual();
            return;
        }
        if (IsBusy || _state is IslandState.Result or IslandState.Error)
        {
            StopRequested?.Invoke();
            HideHud();
        }
        // StopRequested 可能同步触发 ShowIdle 并启动“收起”动画；双击意图是固定在展开概览，必须撤销那段动画。
        _animStart = DateTime.MinValue;
        _glassTimer.Interval = TimeSpan.FromMilliseconds(50);
        _captureScheduled = false;
        _state = IslandState.Idle;
        _panelPinned = true;
        ApplyIdleVisual();
    }

    // ==================== 右上角麦克风状态控件 ====================

    private void EnsureHud()
    {
        if (_hud != null) return;
        _hud = new MicHudWindow();
        _hud.SetAssistantName(DisplayName);
        _hud.StopRequested += () => StopRequested?.Invoke();
    }

    private void ShowHudListening()
    {
        if (!_showMicHud) return;
        EnsureHud();
        _hudWanted = true;
        _hud!.ShowListening();
    }

    private void ShowHudThinking()
    {
        if (!_showMicHud || !_hudWanted || _hud == null) return;
        _hud.ShowThinking();
    }

    private void ShowHudSpeaking()
    {
        if (!_showMicHud || !_hudWanted || _hud == null) return;
        _hud.ShowSpeaking();
    }

    private void HideHud()
    {
        _hudWanted = false;
        try { _hud?.HideHud(); } catch { }
    }

    // ==================== IIslandView ====================

    public void ShowIdle()
    {
        RunOnUi(() =>
        {
            _pendingSingleClick = false;
            _clickTimer.Stop();
            _panelPinned = false;
            HideHud();
            _state = IslandState.Idle;
            _collapseTimer.Stop();
            SetWave(active: false, speaking: false);
            ApplyIdleVisual();
        });
    }

    public void ShowAmbient(string text)
    {
        RunOnUi(() =>
        {
            HideHud();
            _state = IslandState.Ambient;
            _collapseTimer.Stop();
            CompactContent.Visibility = Visibility.Visible;
            ExpandedContent.Visibility = Visibility.Collapsed;
            BodyText.TextWrapping = TextWrapping.NoWrap;
            BodyText.MaxHeight = double.PositiveInfinity;
            CompactText.Text = string.IsNullOrWhiteSpace(text) ? "游戏模式 · 请讲" : text;
            SetOrbColors("#3B82F6", "#67E8F9");
            UpdateGlassTint(Color.FromArgb(0x10, 0xF4, 0xF9, 0xFF));
            SetWave(active: false, speaking: false);
            AnimatePill(AmbientWidth, CompactHeight, CompactRadius);
        });
    }

    public void ShowListening(bool showMicHud = false)
    {
        RunOnUi(() =>
        {
            _pendingSingleClick = false;
            _clickTimer.Stop();
            _state = IslandState.Listening;
            _collapseTimer.Stop();
            _panelPinned = false;
            SetOrbColors("#2563EB", "#38BDF8");
            if (showMicHud)
            {
                // 单击胶囊 / 托盘触发：灵动岛保持小胶囊（显示“正在聆听”），屏幕右上角显示麦克风小窗
                UpdateGlassTint(Color.FromArgb(0xE0, 0xF2, 0xF8, 0xFF));
                ShowHudListening();
                CompactContent.Visibility = Visibility.Visible;
                ExpandedContent.Visibility = Visibility.Collapsed;
                SetCompactText("正在聆听", animate: true);
                SetWave(active: false, speaking: false);
                AnimatePill(CompactWidth, CompactHeight, CompactRadius);
            }
            else
            {
                // 全局热键 / 语音唤醒：没有右上角小窗，用展开大面板给出“正在聆听”的反馈
                HideHud();
                UpdateGlassTint(Color.FromArgb(0xE0, 0xF2, 0xF8, 0xFF));
                EnterExpanded("正在聆听", "我在听，请讲…", twoLines: false);
                SetWave(active: true, speaking: false);
            }
        });
    }

    public void SetTranscript(string text)
    {
        RunOnUi(() =>
        {
            if (_state != IslandState.Listening) return;
            if (ExpandedContent.Visibility == Visibility.Visible)
                BodyText.Text = string.IsNullOrWhiteSpace(text) ? "我在听，请讲…" : text;
        });
    }

    public void ShowThinking(string userText, string caption)
    {
        RunOnUi(() =>
        {
            _state = IslandState.Thinking;
            _collapseTimer.Stop();
            ShowHudThinking();
            SetOrbColors("#4338CA", "#3B82F6");
            UpdateGlassTint(Color.FromArgb(0xD8, 0xF3, 0xF7, 0xFF));
            EnterExpanded(string.IsNullOrWhiteSpace(caption) ? "正在思考" : caption,
                string.IsNullOrWhiteSpace(userText) ? "……" : userText, twoLines: false);
            SetWave(active: false, speaking: false);
        });
    }

    public void SetCaption(string caption)
    {
        RunOnUi(() =>
        {
            if (_state == IslandState.Thinking) CaptionText.Text = caption;
        });
    }

    public void ShowSpeaking(string reply)
    {
        RunOnUi(() =>
        {
            _state = IslandState.Speaking;
            _collapseTimer.Stop();
            ShowHudSpeaking();
            SetOrbColors("#1D4ED8", "#60A5FA");
            UpdateGlassTint(Color.FromArgb(0xDC, 0xF2, 0xF8, 0xFF));
            EnterExpanded(DisplayName, reply, twoLines: reply.Length > 26);
            SetWave(active: true, speaking: true);
        });
    }

    public void ShowResult(string reply)
    {
        RunOnUi(() =>
        {
            HideHud();
            _state = IslandState.Result;
            SetOrbColors("#2563EB", "#22D3EE");
            UpdateGlassTint(Color.FromArgb(0xE0, 0xF6, 0xFA, 0xFF));
            EnterExpanded(DisplayName, reply, twoLines: reply.Length > 26);
            SetWave(active: false, speaking: false);
            RestartCollapseTimer();
        });
    }

    public void ShowError(string message)
    {
        RunOnUi(() =>
        {
            HideHud();
            _state = IslandState.Error;
            SetOrbColors("#DC2626", "#FB923C");
            UpdateGlassTint(Color.FromArgb(0xE6, 0xFF, 0xF8, 0xF6));
            EnterExpanded("出了点状况", message, twoLines: true);
            SetWave(active: false, speaking: false);
            RestartCollapseTimer();
        });
    }

    public void SetLevel(float level)
    {
        double v = Math.Clamp(level, 0.0f, 1.0f);
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => { if (_state == IslandState.Listening) Wave.Level = v; }));
            return;
        }
        if (_state == IslandState.Listening) Wave.Level = v;
    }

    // ==================== 视觉辅助 ====================

    private void RunOnUi(Action action)
    {
        if (Dispatcher.CheckAccess()) action();
        else Dispatcher.BeginInvoke(action);
    }

    private void RestartCollapseTimer()
    {
        _collapseTimer.Stop();
        _collapseTimer.Interval = TimeSpan.FromSeconds(_autoCollapseSeconds);
        _collapseTimer.Start();
    }

    private void ApplyIdleVisual()
    {
        if (_panelPinned)
        {
            // 双击展开的大面板：概览当前唤醒词 / 模式 / 对主人的称呼
            string owner = string.IsNullOrWhiteSpace(_ownerTitleText) ? "未设置" : _ownerTitleText;
            string body = $"助手「{DisplayName}」 · 唤醒「{_wakeWord}」 · {_modeText}\n称呼「{owner}」 · 单击胶囊聆听 · 双击收起 · 中键拖动";
            CompactContent.Visibility = Visibility.Collapsed;
            ExpandedContent.Visibility = Visibility.Visible;
            CaptionText.Text = DisplayName + " · 待命";
            BodyText.Text = body;
            BodyText.ToolTip = body;
            BodyText.TextWrapping = TextWrapping.Wrap;
            BodyText.MaxHeight = 44;
            SetOrbColors("#2F7BFF", "#62D6FF");
            UpdateGlassTint(Color.FromArgb(0xE0, 0xF6, 0xFA, 0xFF));
            SetWave(active: false, speaking: false);
            AnimatePill(ExpandedWidth, ExpandedHeightTall, ExpandedRadius);
            return;
        }
        CompactContent.Visibility = Visibility.Visible;
        ExpandedContent.Visibility = Visibility.Collapsed;
        BodyText.TextWrapping = TextWrapping.NoWrap;
        BodyText.MaxHeight = double.PositiveInfinity;
        CompactText.Text = _hover ? "点击说话" : DisplayName;
        SetOrbColors("#2F7BFF", "#62D6FF");
        // 收起状态：内部水感模糊 + 边缘强折射与彩色光晕
        UpdateGlassTint(Color.FromArgb(0xE0, 0xF4, 0xF8, 0xFF));
        AnimatePill(CompactWidth, CompactHeight, CompactRadius);
    }

    private void EnterExpanded(string caption, string body, bool twoLines)
    {
        CompactContent.Visibility = Visibility.Collapsed;
        ExpandedContent.Visibility = Visibility.Visible;
        CaptionText.Text = caption;
        BodyText.Text = body;
        BodyText.ToolTip = body;
        BodyText.TextWrapping = twoLines ? TextWrapping.Wrap : TextWrapping.NoWrap;
        BodyText.TextTrimming = twoLines ? TextTrimming.CharacterEllipsis : TextTrimming.CharacterEllipsis;
        BodyText.MaxHeight = twoLines ? 44 : 22;
        AnimatePill(ExpandedWidth, twoLines ? ExpandedHeightTall : ExpandedHeight, ExpandedRadius);
    }

    private void SetWave(bool active, bool speaking)
    {
        Wave.Active = active;
        Wave.Speaking = speaking;
        if (!active) Wave.Level = 0;
    }

    private void AnimatePill(double width, double height, double radius)
    {
        double clampedR = Math.Min(radius, Math.Min(width, height) * 0.5);
        if (!IsLoaded)
        {
            _pillW = width; _pillH = height; _pillRadius = clampedR;
            Pill.Width = width; Pill.Height = height;
            return;
        }
        double dw = Math.Abs(_pillW - width), dh = Math.Abs(_pillH - height), dr = Math.Abs(_pillRadius - clampedR);
        if (dw < 0.35 && dh < 0.35 && dr < 0.25) return;

        if (_animStart == DateTime.MinValue)
        {
            if (width > 320)
            {
                EnsureExpandedPanelFits(width, height);
            }
            else if (_expandedAdjusted)
            {
                // 回到小胶囊：还原用户拖动到的屏幕边缘位置
                Left = _compactReturnLeft;
                Top = _compactReturnTop;
                _expandedAdjusted = false;
            }
        }

        // 只在“收起 → 展开”时采样：此时旧胶囊很小，新展开区域采到的是真实桌面（仅小块旧胶囊被重建）。
        // 大面板展开期间不再重新采样（见 OnGlassTick），避免把整块背景重建为纯渐变、丢失水感模糊纹理；收起动画也无需截屏。
        if (_animStart == DateTime.MinValue && width > _pillW + 0.5 && (DateTime.UtcNow - _lastCaptureAt).TotalMilliseconds > 350)
            SampleBackdrop();

        _animFromW = _pillW; _animFromH = _pillH; _animFromR = _pillRadius;
        _animToW = width; _animToH = height; _animToR = clampedR;
        _animStart = DateTime.UtcNow;
        _animFrames = 0; _animRenderMs = 0;
        _captureScheduled = false;
        // 动画期间 16ms 定时逐帧重绘（背景用缓存，不截屏、不分配）；动画结束立即停表回到 0 重绘
        _glassTimer.Interval = TimeSpan.FromMilliseconds(16);
        if (!_glassTimer.IsEnabled) _glassTimer.Start();
    }

    private void SetOrbColors(string fromHex, string toHex)
    {
        var a = (Color)ColorConverter.ConvertFromString(fromHex);
        var b = (Color)ColorConverter.ConvertFromString(toHex);

        var main = new LinearGradientBrush(a, b, new Point(0, 0), new Point(1, 1));
        main.Freeze();
        OrbMain.Fill = main;
        CompactOrb.Fill = main;

        var glow = new RadialGradientBrush
        {
            GradientStops = new GradientStopCollection
            {
                new GradientStop(a, 0.0),
                new GradientStop(b, 0.55),
                new GradientStop(Color.FromArgb(0, b.R, b.G, b.B), 1.0)
            }
        };
        glow.Freeze();
        OrbGlow.Fill = glow;
        CompactOrbGlow.Fill = glow;
    }
}