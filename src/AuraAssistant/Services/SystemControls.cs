using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using NAudio.CoreAudioApi;

namespace AuraAssistant.Services;

/// <summary>需要 STA/桌面环境的系统控制：主音量、剪贴板、媒体键。</summary>
public static class SystemControls
{
    public static T OnUi<T>(Func<T> func)
    {
        var app = System.Windows.Application.Current;
        if (app == null) return func();
        var dispatcher = app.Dispatcher;
        if (dispatcher.CheckAccess()) return func();
        return dispatcher.Invoke(func);
    }

    public static void OnUi(Action action)
    {
        var app = System.Windows.Application.Current;
        if (app == null) { action(); return; }
        var dispatcher = app.Dispatcher;
        if (dispatcher.CheckAccess()) action();
        else dispatcher.Invoke(action);
    }

    public static (int Level, bool Muted, string Message) SetVolume(int? level, int? delta, bool? mute)
    {
        return OnUi(() =>
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var vol = device.AudioEndpointVolume;

            if (mute.HasValue)
            {
                vol.Mute = mute.Value;
                return (ToPercent(vol.MasterVolumeLevelScalar), vol.Mute, mute.Value ? "已静音。" : "已取消静音。");
            }

            int current = ToPercent(vol.MasterVolumeLevelScalar);
            int target = current;
            if (level.HasValue) target = level.Value;
            else if (delta.HasValue) target = current + delta.Value;
            target = Math.Clamp(target, 0, 100);

            vol.MasterVolumeLevelScalar = target / 100f;
            if (target > 0 && vol.Mute) vol.Mute = false;

            var message = level.HasValue
                ? $"音量已调到 {target}%。"
                : delta.HasValue
                    ? (delta.Value >= 0 ? $"音量已调高到 {target}%。" : $"音量已调低到 {target}%。")
                    : $"当前音量 {target}%。";
            return (target, vol.Mute, message);
        });
    }

    public static int GetVolumePercent()
    {
        return OnUi(() =>
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                return ToPercent(device.AudioEndpointVolume.MasterVolumeLevelScalar);
            }
            catch { return 0; }
        });
    }

    private static int ToPercent(float scalar) => Math.Clamp((int)Math.Round(scalar * 100), 0, 100);

    public static bool SendMediaKey(string action)
    {
        byte vk = action switch
        {
            "next" => 0xB0,
            "previous" => 0xB1,
            "stop" => 0xB2,
            _ => 0xB3 // play_pause / play / pause 都使用播放暂停切换键
        };
        Win32.KeyDown(vk);
        Thread.Sleep(30);
        Win32.KeyUp(vk);
        return true;
    }

    // ---------- 剪贴板（带重试） ----------

    public static bool SetClipboardText(string text)
    {
        return OnUi(() =>
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    System.Windows.Clipboard.SetText(text);
                    return true;
                }
                catch { Thread.Sleep(40); }
            }
            return false;
        });
    }

    public static string GetClipboardText()
    {
        return OnUi(() =>
        {
            for (int i = 0; i < 5; i++)
            {
                try { return System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : string.Empty; }
                catch { Thread.Sleep(40); }
            }
            return string.Empty;
        });
    }

    public static bool SetClipboardImage(string imagePath)
    {
        return OnUi(() =>
        {
            try
            {
                using var bmp = new Bitmap(imagePath);
                var hBitmap = bmp.GetHbitmap();
                try
                {
                    var source = Imaging.CreateBitmapSourceFromHBitmap(hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    source.Freeze();
                    System.Windows.Clipboard.SetImage(source);
                    return true;
                }
                finally
                {
                    DeleteObject(hBitmap);
                }
            }
            catch
            {
                return false;
            }
        });
    }

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}