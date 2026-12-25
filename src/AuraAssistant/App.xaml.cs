using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AuraAssistant.Services;

namespace AuraAssistant;

public partial class App : Application
{
    private Mutex? _mutex;
    private AssistantHost? _host;
    private bool _restarting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mutex = new Mutex(true, @"Local\AuraAssistant.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("小豆语音助手已经在运行了，看看屏幕顶部的灵动岛吧。", "小豆 · 灵动岛语音助手",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        AppPaths.EnsureCreated();
        try
        {
            AppLog.Info("Render: tier=" + (RenderCapability.Tier >> 16) + ", processRenderMode=" + RenderOptions.ProcessRenderMode
                + ", dpi=" + (SystemParameters.PrimaryScreenWidth.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "x" + SystemParameters.PrimaryScreenHeight.ToString("0", System.Globalization.CultureInfo.InvariantCulture)));
        }
        catch { }
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        try
        {
            _host = new AssistantHost();
            _host.Start();
        }
        catch (Exception ex)
        {
            AppLog.Error("App startup failed", ex);
            MessageBox.Show("小豆启动失败：" + ex.Message + "\n\n日志位置：" + AppPaths.LogFile,
                "小豆 · 启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("Unhandled dispatcher exception", e.Exception);
        e.Handled = true;
    }

    /// <summary>更改数据目录等需要重启时调用：释放单实例锁、关闭旧进程并拉起新进程。</summary>
    public void RestartApplication()
    {
        if (_restarting) return;
        _restarting = true;
        var exe = Environment.ProcessPath;
        try { _host?.Dispose(); } catch { }
        _host = null;
        try { _mutex?.ReleaseMutex(); } catch { }
        try { _mutex?.Dispose(); } catch { }
        _mutex = null;
        if (!string.IsNullOrEmpty(exe))
        {
            try
            {
                Process.Start(new ProcessStartInfo(exe)
                {
                    UseShellExecute = true,
                    WorkingDirectory = AppContext.BaseDirectory
                });
            }
            catch (Exception ex)
            {
                AppLog.Error("Restart failed", ex);
            }
        }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _host?.Dispose(); } catch { }
        if (!_restarting)
        {
            try { _mutex?.ReleaseMutex(); } catch { }
            try { _mutex?.Dispose(); } catch { }
        }
        _mutex = null;
        base.OnExit(e);
    }
}