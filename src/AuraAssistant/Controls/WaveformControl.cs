using System;
using System.Windows;
using System.Windows.Media;

namespace AuraAssistant.Controls;

/// <summary>灵动岛里的音频律动条：聆听时跟随麦克风音量，播报时自动律动，空闲时缩成小点。</summary>
public sealed class WaveformControl : FrameworkElement
{
    public static readonly DependencyProperty LevelProperty = DependencyProperty.Register(
        nameof(Level), typeof(double), typeof(WaveformControl),
        new PropertyMetadata(0.0, (d, _) => ((WaveformControl)d).UpdateState()));

    public static readonly DependencyProperty ActiveProperty = DependencyProperty.Register(
        nameof(Active), typeof(bool), typeof(WaveformControl),
        new PropertyMetadata(false, (d, _) => ((WaveformControl)d).UpdateState()));

    public static readonly DependencyProperty SpeakingProperty = DependencyProperty.Register(
        nameof(Speaking), typeof(bool), typeof(WaveformControl),
        new PropertyMetadata(false, (d, _) => ((WaveformControl)d).UpdateState()));

    public double Level { get => (double)GetValue(LevelProperty); set => SetValue(LevelProperty, value); }
    public bool Active { get => (bool)GetValue(ActiveProperty); set => SetValue(ActiveProperty, value); }
    public bool Speaking { get => (bool)GetValue(SpeakingProperty); set => SetValue(SpeakingProperty, value); }

    private const int BarCount = 26;
    private readonly double[] _bars = new double[BarCount];
    private readonly double[] _targets = new double[BarCount];
    private readonly Random _random = new(20241225);
    private readonly LinearGradientBrush _brush;
    private DateTime _lastFrame = DateTime.UtcNow;
    private DateTime _lastRandom = DateTime.UtcNow;
    private double _phase;
    private bool _hooked;

    public WaveformControl()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        _brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5),
            GradientStops = new GradientStopCollection
            {
                new GradientStop(Color.FromRgb(0x25, 0x63, 0xEB), 0.0),
                new GradientStop(Color.FromRgb(0x3B, 0x82, 0xF6), 0.55),
                new GradientStop(Color.FromRgb(0x7D, 0xD3, 0xFC), 1.0)
            }
        };
        _brush.Freeze();
        for (int i = 0; i < BarCount; i++) { _bars[i] = 0.08; _targets[i] = 0.08; }
        Loaded += (_, _) => Hook();
        Unloaded += (_, _) => Unhook();
        SizeChanged += (_, _) => InvalidateVisual();
    }

    private void UpdateState()
    {
        if (Active || Speaking) Hook();
        InvalidateVisual();
    }

    private void Hook()
    {
        if (_hooked) return;
        _hooked = true;
        _lastFrame = DateTime.UtcNow;
        CompositionTarget.Rendering += OnRendering;
    }

    private void Unhook()
    {
        if (!_hooked) return;
        _hooked = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        double dt = Math.Min(0.05, (now - _lastFrame).TotalSeconds);
        _lastFrame = now;
        if (dt <= 0) return;

        bool active = Active || Speaking;
        if (Speaking)
        {
            _phase += dt * 5.2;
            for (int i = 0; i < BarCount; i++)
            {
                double center = BarCount / 2.0;
                double envelope = 0.45 + 0.55 * Math.Max(0, 1.0 - Math.Abs(i - center) / center);
                double wave = 0.5 + 0.5 * Math.Sin(_phase + i * 0.52) * Math.Sin(_phase * 0.61 + i * 0.23);
                _targets[i] = Math.Clamp(envelope * (0.25 + 0.75 * wave), 0.12, 1.0);
            }
        }
        else if (Active)
        {
            double level = Math.Clamp(Level, 0.0, 1.0);
            if ((now - _lastRandom).TotalMilliseconds > 90)
            {
                _lastRandom = now;
                for (int i = 0; i < BarCount; i++)
                {
                    double center = BarCount / 2.0;
                    double envelope = 0.5 + 0.5 * Math.Max(0, 1.0 - Math.Abs(i - center) / center);
                    double v = 0.18 + _random.NextDouble() * 0.82;
                    _targets[i] = Math.Clamp(0.10 + level * envelope * v * 1.25, 0.08, 1.0);
                }
            }
        }
        else
        {
            for (int i = 0; i < BarCount; i++) _targets[i] = 0.08;
        }

        double k = Math.Min(1.0, dt * 16.0);
        for (int i = 0; i < BarCount; i++)
            _bars[i] += (_targets[i] - _bars[i]) * k;

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        double step = width / BarCount;
        double barWidth = Math.Clamp(step * 0.42, 2.0, 4.2);
        double radius = barWidth / 2.0;
        double cy = height / 2.0;
        bool active = Active || Speaking;

        for (int i = 0; i < BarCount; i++)
        {
            double value = active ? _bars[i] : 0.08;
            double h = Math.Max(radius * 2.0, value * height);
            double x = i * step + (step - barWidth) / 2.0;
            var rect = new Rect(x, cy - h / 2.0, barWidth, h);
            dc.DrawRoundedRectangle(_brush, null, rect, radius, radius);
        }
    }
}