namespace AuraAssistant.Services;

/// <summary>灵动岛视图接口；实现方负责切回 UI 线程。</summary>
public interface IIslandView
{
    void ShowIdle();
    /// <summary>游戏模式待命：紧凑胶囊显示提示文字，不展开。</summary>
    void ShowAmbient(string text);
    /// <summary>进入聆听展开态；showMicHud=true 表示手动触发（按钮/热键/托盘），此时在屏幕右上角显示麦克风状态控件。</summary>
    void ShowListening(bool showMicHud = false);
    void SetTranscript(string text);
    void ShowThinking(string userText, string caption);
    void SetCaption(string caption);
    void ShowSpeaking(string reply);
    void ShowResult(string reply);
    void ShowError(string message);
    void SetLevel(float level);
}