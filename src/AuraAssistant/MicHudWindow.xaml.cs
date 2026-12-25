using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AuraAssistant.Services;

namespace AuraAssistant;

/// <summary>
/// 屏幕右上角的麦克风状态控件：仅在手动点击“开始聆听”/热键/托盘时出现，
/// 语音唤醒与情景自动追问时不显示；聆听时脉冲呼吸，思考/播报时切换文案与配色。
/// </summary>
public partial class MicHudWindow : Window
{
    public event Action? StopRequested;

    private bool _animating;
    private IntPtr _hwnd;
    private string _assistantName = "小豆";

    public void SetAssistantName(string name)
    {
        _assistantName = string.IsNullOrWhiteSpace(name) ? "小豆" : name.Trim();
    }

    public MicHudWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            if (_hwnd != IntPtr.Zero)
            {
                Win32.MakeNonActivatingOverlay(_hwnd);
                HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
            }
            PositionTopRight();
        };
        SizeChanged += (_, _) => PositionTopRight();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(Win32.MA_NOACTIVATE);
        }
        return IntPtr.Zero;
    }

    private void PositionTopRight()
    {
        var area = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : Width;
        Left = Math.Round(area.Right - w - 8);
        Top = Math.Round(area.Top + 8);
    }

    private void HudStopBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        StopRequested?.Invoke();
    }

    // ==================== 对外状态 ====================

    public void ShowListening()
    {
        EnsureVisible();
        TitleText.Text = "正在聆听";
        SubtitleText.Text = "请直接说话，我在听";
        SetBadge("#2563EB", "#3B82F6", "#552563EB");
        StartPulse(speedSeconds: 1.45);
    }

    public void ShowThinking()
    {
        EnsureVisible();
        TitleText.Text = "正在思考";
        SubtitleText.Text = "正在理解你的话，稍等一下…";
        SetBadge("#4F46E5", "#3B82F6", "#554F46E5");
        StartPulse(speedSeconds: 1.9);
    }

    public void ShowSpeaking()
    {
        EnsureVisible();
        TitleText.Text = "正在播报";
        SubtitleText.Text = _assistantName + "正在回答…";
        SetBadge("#1D4ED8", "#60A5FA", "#551D4ED8");
        StartPulse(speedSeconds: 1.7);
    }

    public void HideHud()
    {
        StopPulse();
        if (IsVisible) Hide();
    }

    public void RefreshAccentWhenHidden()
    {
        if (!IsVisible) StopPulse();
    }

    private void EnsureVisible()
    {
        if (!IsVisible)
        {
            PositionTopRight();
            Show();
            PositionTopRight();
        }
    }

    private void SetBadge(string fromHex, string toHex, string ringHex)
    {
        BoundsCheck();
        BadgeFrom.Color = (Color)ColorConverter.ConvertFromString(fromHex);
        BadgeTo.Color = (Color)ColorConverter.ConvertFromString(toHex);
        PulseRing.Stroke = new SolidColorBrush((Color)ColorConverter.ConvertFromString(ringHex));
    }

    private static void BoundsCheck() { }

    private void StartPulse(double speedSeconds)
    {
        StopPulse();
        _animating = true;
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        var dur = TimeSpan.FromSeconds(speedSeconds);

        var sx = new DoubleAnimation(1.0, 1.55, dur) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease };
        var sy = new DoubleAnimation(1.0, 1.55, dur) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease };
        PulseScale.BeginAnimation(ScaleTransform.ScaleXProperty, sx);
        PulseScale.BeginAnimation(ScaleTransform.ScaleYProperty, sy);

        var op = new DoubleAnimation(0.75, 0.0, dur) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease };
        PulseRing.BeginAnimation(OpacityProperty, op);
    }

    private void StopPulse()
    {
        if (!_animating) return;
        _animating = false;
        PulseScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PulseScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        PulseRing.BeginAnimation(OpacityProperty, null);
        PulseScale.ScaleX = 1;
        PulseScale.ScaleY = 1;
        PulseRing.Opacity = 0;
    }
}