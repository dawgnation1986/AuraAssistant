# 小豆 AuraAssistant — Windows 灵动岛语音助手（C# / .NET 8 / WPF）

版本：v2.2.4（2026-12-25）

> v2.2.4：中键拖动改为按胶囊本体贴边限制，不再按 696×188 透明画布限制，胶囊现在可以真正贴到屏幕上、下、左、右任意一边；窗口允许透明留边伸出屏幕并做了屏外采样裁剪；展开大面板时若贴边会自动挪回屏幕内保证面板完整显示，收起后还原贴边位置。默认顶部居中时胶囊直接贴住屏幕上沿。
>
> v2.2.3：灵动岛胶囊距屏幕上沿由 28 DIP 收紧到 8 DIP，几乎贴顶，上方不再留一大段空白；玻璃渲染、展开动画同步使用新位置。
>
> v2.2.2 修复：① 展开大面板里点麦克风不再缩回小胶囊，直接在大面板内聆听（再点一次停止）；停止/关闭按钮在待命概览里也有响应；② 修复句尾静音计时每帧被清零的缺陷（此前只能等到 15 秒最长录音才结束，表现为“说完了还一直正在聆听”），现在停顿约 0.9 秒即结束并识别；③ 送入离线 ASR 的音频帧增加峰值自动增益（轻声最高放大 5 倍并软限幅），小声说话识别率明显提升。
>
> v2.2.1 性能修复：静止状态不再以 20fps 持续重绘整块玻璃，改为按需渲染（动画结束立即停止定时器，空闲约 0 重绘），实测静止 6 秒 CPU 累计约 187ms（约 3% 单核，含音频/唤醒采集），大幅缓解拖慢系统与操作卡顿；悬停、单击、双击与玻璃视觉效果不变。

小豆是一款常驻 Windows 桌面顶部的灵动岛语音助手，使用 C# + .NET 8 + WPF 原生开发，不使用 WebView、不依赖容器或浏览器内核。支持本地离线语音唤醒与离线流式识别、OpenAI 兼容大模型对话与工具调用、长期记忆、拟人称呼、自定义语音包与本地系统控制。

---

## 一、v2.2.0 本次更新

### 1. 真正的液态玻璃（固定画布 + 水感模糊 + 强折射与彩色光晕）
- 重写 `Effects/LiquidGlassRenderer.cs` 为固定画布光学渲染器：窗口固定 696×188 DIP，胶囊在画布内做尺寸与圆角形变，不再改 Window 宽高或 `SizeToContent`，从源头消除展开瞬间的尖角、椭圆形拉伸与残影。
- 胶囊内部完全不透明（alpha = 1），内容来自由桌面背景快照经双通道盒式模糊（液态半径 10 两遍；毛玻璃半径 16 两遍再叠 10）后与冷白底色混合的结果；完全不再靠窗口透明透出实时桌面，因此不会再“透字”，呈现水下磨砂质感。内部还叠加沿像素流动的水感焦散光纹与滑动高光带。
- 边缘沿圆角 SDF 外法线做真实折射：液态玻璃折射 19 DIP、红通道 5.2 DIP / 蓝通道 2.4 DIP 双向色散；外圈 18 DIP 棱镜彩色光晕（冷青蓝为主、随角度与时间流动），底部柔和投影；内缘 1.9 DIP 细亮边 + 沿圆角流动的棱镜色 + 随光源摆动的高光。
- 新增「液态玻璃 / 毛玻璃」双模式：液态玻璃强调强折射、色散与彩色光晕；毛玻璃是水感磨砂，内部模糊更厚、边缘低折射（5 DIP）、光晕柔和。可在 设置 → 对话模式 → 灵动岛玻璃质感 切换，保存后立即生效，配置写入 `behavior.glassStyle`（`liquid` / `frosted`，缺省为 `liquid`）。
- 性能：动画期间不截屏、不分配位图，只对固定 696×188 画布重绘（实测单帧渲染约 5–7 ms）；展开/收起约 320 ms，16 ms 定时逐帧插值，一次动画约 10–13 帧。静止待命时降到 50 ms（20fps）以节省 CPU。展开/聆听/结果期间保留展开前抓到的桌面快照做水感模糊，只有收起空闲态才每 1.2 秒刷新一次背景。
- 说明：当前仍是优化的 CPU 逐像素渲染器，不是 GPU 着色器。原因是 WPF `AllowsTransparency=True` 分层窗口下 `ShaderEffect` 的输入纹理恒为透明黑（已实测截图验证），要真正走 GPU 需要脱离 WPF 分层窗口改用 DirectComposition / D3DImage 原生合成，属于后续独立架构改造。

### 2. 灵动岛交互修正
- 默认停靠主显示器顶部居中，胶囊顶部固定距屏幕上沿 28 DIP，展开只向下生长，不再整体上下移动。
- **鼠标悬停小胶囊**：文字变为「点击说话」（110 ms 淡入，不改变胶囊宽度、不闪烁），移出恢复助手名。
- **单击小胶囊**：灵动岛保持小胶囊并显示「正在聆听」，屏幕右上角弹出 MicHud 麦克风状态小窗；聆听中单击停止。
- **双击小胶囊 / 大面板**：始终切换展开/收起 640 DIP 待命概览大面板（助手名、唤醒词、模式、称呼与操作提示）；若第一下单击已开始聆听，双击会先取消聆听再展开；从聆听/结果/播报态双击也会先停止当前任务再固定为概览，解决了此前双击触发不稳定的问题。
- **全局热键（默认 Ctrl+Alt+Space）与语音唤醒**：用展开大面板显示「正在聆听 / 我在听，请讲…」，不弹右上角 MicHud；单击/托盘触发才显示 MicHud。
- **鼠标中键拖动 / 语音移动**：位置写入 `config.json`（`islandPlacement=manual`、`islandLeft`、`islandTop`），重启恢复；顶部居中为默认。
- 图标全部使用 Fluent System Icons（WPF-UI 的 `SymbolIcon`），不使用文字代图标。

### 3. 小声拾音与识别优化
- 音频采集帧从 100 ms 改为 50 ms（起音判定由 300 ms 缩短到约 100 ms，2 帧），原始采样增加 1.5 倍温和增益与软限幅，让轻声在 VAD 与离线 ASR 中都更清晰。
- 自适应 VAD 阈值改为 `noise * 1.45 + 0.001`，夹在 `[0.006, max(0.024, 配置值*1.8)]`；开始说话后释放阈值为其 86%，小停顿/句尾轻声不会提前截断，同时底噪不会让聆听永远结束不了。
- 还没识别出任何文字时句尾静音至少等 1.2 秒；离线模型已加载但最终为空时不再调用云端 `/audio/transcriptions` 兜底（避免 DeepSeek 等不支持转写的接口产生 404 与无效等待）。
- 峰值只略高于触发门限的底噪/碰撞误触发会静默收起，不再弹出「刚才没听清」。
- 唤醒预滚缓冲（最长 2500 ms，实测可取到 900 ms）与离线 ASR 后台预热保持不变。

### 4. 设置窗口
- 接入开源 **WPF-UI 4.3.0**（MIT，lepo.co/wpfui），统一 Fluent 控件、圆角、描边与 Fluent System Icons 图标字体。
- 7 个分页：模型接入、语音与音色、唤醒与快捷键、对话模式、人格与记忆、我的应用、离线模型与数据。
- 对话模式页新增「灵动岛玻璃质感」下拉（液态玻璃 / 毛玻璃）并更新 MicHud 文案：单击/托盘显示小胶囊与 MicHud，热键/语音唤醒展开大面板。
- 左侧导航、卡片、底栏采用浅色半透明层次与四色柔光；版本号更新为小豆 v2.2.0。

---

## 二、功能总览

### 1. 语音唤醒
- 本地离线 KWS 唤醒（sherpa-onnx Zipformer 中文关键词模型），默认主唤醒词「小豆同学」，可自定义附加中文唤醒词，保存后自动转换为音素并热重载。
- 可通过全局热键（默认 `Ctrl+Alt+Space`）直接触发聆听。

### 2. 语音识别
- 离线流式中文 ASR（sherpa-onnx streaming zipformer zh int8），边听边显示实时文字。
- 可在设置中下载/更新模型，也可配置 OpenAI 兼容云端 ASR 作为备用。

### 3. 大模型接入（OpenAI 兼容）
- 支持 OpenAI、DeepSeek、火山方舟、通义千问、Kimi、硅基流动、Ollama、自定义等预设；可一键测试连接。
- 未配置模型时，本地规则意图引擎仍可离线执行音量、媒体、开关应用/网址、键鼠、剪贴板、窗口、截图、时间、锁屏、语音切换等指令。
- 配置模型后支持多意图拆解、function calling、读屏与视觉理解。

### 4. 大模型工具（function calling）
open_app / close_app / open_url / open_path / set_volume / media_control / press_hotkey / type_text / click / move_mouse / scroll / take_screenshot / read_screen / list_windows / control_window / clipboard / lock_screen / wait。

### 5. 本地规则指令（无模型离线可用）
- 音量、媒体播放控制、打开/关闭应用、打开网址、搜索、截屏、窗口管理、剪贴板、锁屏、显示桌面。
- 语音移动灵动岛：右上角、左上角、顶部居中、屏幕中间、右下角、左下角、底部中间。
- 切换声音/语音包/语速、记住与清空记忆、切换普通/情景对话/游戏模式、多意图串联。

### 6. 人格、称呼与长期记忆
- 助手名与对主人的称呼均可自定义，灵动岛与设置窗口实时读取并显示（不再固定显示“小豆同学”或“用户”）。
- 支持亲密称呼与称呼演化（初识→熟悉→亲近→默契）、7 种语气、情绪浓度、口癖、人设补充。
- 长期记忆保存于 `data/memory.json`，含认识日期、互动次数、亲密度、事实清单、最近话题与印象摘要。

### 7. 三种对话模式
普通模式（一问一答）、情景对话（连续追问）、游戏模式（紧凑待命、检测人声展开、极简播报）。

### 8. 语音引擎与语音包
- 支持 edge、onecore、sapi、openai 四种 TTS 引擎与 10 个内置语音包，可导入/导出 `.voicepack.json` 自定义语音包。

### 9. 数据与自启
- 所有数据、模型、缓存、配置与日志均放在程序所在目录（当前交付位于 D 盘），不写 C 盘用户目录；支持开机自启、全屏自动隐藏、托盘菜单与全局热键。

---

## 三、快速开始

1. 程序位于 `D:\XiaoDou\`（自包含 win-x64，无需另装 .NET 运行时）；也可解压 `dist\AuraAssistant-win-x64-v2.2.0.zip` 到任意可写 D 盘目录。
2. 双击 `AuraAssistant.exe`，首次启动会在同级读取/生成 `data\config.json`、`models\`、`data\logs\`。
3. 鼠标移到顶部胶囊上会显示「点击说话」，单击开始聆听（右上角出现 MicHud）；双击展开/收起待命概览；按 `Ctrl+Alt+Space` 或语音唤醒则直接展开大面板聆听；鼠标中键按住可拖动位置；托盘右键可打开设置。
4. 在「模型接入」中填写 BaseUrl、ApiKey、ChatModel 并测试连接；在「离线模型与数据」确认 ASR 模型已就绪。
5. 说「小豆同学」或按 `Ctrl+Alt+Space` 唤醒后直接说指令。

> 离线 ASR 模型约 165 MB，位于 `models\asr`；KWS 唤醒模型约 5 MB，位于 `models\kws`。

---

## 四、设置窗口（7 个分页）

1. **模型接入**：预设模板、BaseUrl、ApiKey、ChatModel、VisionModel、AsrModel、Temperature、上下文条数、超时与连接测试。
2. **语音与音色**：语音开关、TTS 引擎、当前音色（在线引擎先即时填充内置音色，再后台合并列表）、试听/停止、语速/音调/音量、语音包应用/保存/删除/导出/导入。
3. **唤醒与快捷键**：语音唤醒开关、主唤醒词、附加自定义唤醒词、内置词开关、唤醒阈值与分数、静音检测、最长录音、无语音超时、人声阈值、全局热键。
4. **对话模式**：普通、情景对话、游戏模式的说明与切换；灵动岛玻璃质感（液态玻璃 / 毛玻璃）、MicHud 显示、全屏自动隐藏、开机自启、结果自动收起时长。
5. **人格与记忆**：助手名、对主人的称呼、亲密称呼、称呼演化、语气、情绪浓度、口癖、人设补充；关系阶段与长期记忆查看/清空。
6. **我的应用**：自定义 APP「别名 → 路径」增删改与浏览。
7. **离线模型与数据**：离线 ASR 模型状态与下载/取消/进度、数据目录与日志目录、版本与开源声明。

---

## 五、从源码构建与测试

环境：.NET 8 SDK，Windows 10 19041+ / Windows 11 x64，PowerShell 7。

```powershell
# 缓存与临时目录保持在 D 盘
$env:DOTNET_CLI_HOME='D:\XiaoDouProject\.dotnet_home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:TEMP='D:\XiaoDouProject\.tmp'
$env:TMP='D:\XiaoDouProject\.tmp'
Set-Location D:\XiaoDouProject\AuraAssistant

# 单元测试（Core 层，60 个测试）
& 'C:\Program Files\dotnet\dotnet.exe' test tests\AuraAssistant.Core.Tests\AuraAssistant.Core.Tests.csproj -c Release --nologo

# 调试构建
& 'C:\Program Files\dotnet\dotnet.exe' build src\AuraAssistant\AuraAssistant.csproj -c Release --nologo

# 发布自包含目录
& 'C:\Program Files\dotnet\dotnet.exe' publish src\AuraAssistant\AuraAssistant.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=false -p:DebugType=none -o artifacts\publish --nologo
```

未启用 `PublishSingleFile`，因为 sherpa-onnx 通过 P/Invoke 加载原生 DLL，目录形式最稳。发布产物约 204 MB。

---

## 六、目录结构

```
D:\XiaoDouProject\AuraAssistant\
├─ AuraAssistant.sln
├─ README.md
├─ models\kws\                        离线唤醒模型（随包）
├─ models\asr\                        离线 ASR 模型（用户数据目录）
├─ tests\AuraAssistant.Core.Tests\    xUnit 测试（60 个）
├─ src\AuraAssistant.Core\            纯 .NET 类库（配置、路由、LLM、工具、编排、记忆）
├─ src\AuraAssistant\                 WPF 应用
│  ├─ MainWindow.xaml(.cs)            灵动岛窗口、MicHud、动画、玻璃接入、中键拖动
│  ├─ SettingsWindow.xaml(.cs)        7 页 Fluent 设置窗口
│  ├─ Effects\LiquidGlassRenderer.cs  CPU 液态玻璃光学渲染器
│  ├─ Controls\WaveformControl.cs     自绘声波
│  └─ Services\                       音频/KWS/ASR/TTS/截屏/系统控制/助手状态机等
├─ artifacts\publish\                 win-x64 自包含发布目录
└─ dist\                              AuraAssistant-win-x64-v2.2.0.zip 与 SHA256
```

运行数据（exe 同级）：

```
data\config.json         主配置（含助手名、称呼、灵动岛位置等）
data\memory.json         长期记忆
data\memory_chat.json    对话历史
data\voicepacks.json     自定义语音包
data\logs\app.log        运行日志
models\kws\              唤醒模型
models\asr\              离线 ASR 模型（decoder.onnx / encoder.int8.onnx / joiner.int8.onnx / tokens.txt）
```

---

## 七、第三方开源组件、素材与参考

| 组件 / 来源 | 用途 | 许可 / 说明 |
| --- | --- | --- |
| WPF-UI 4.3.0（lepo.co/wpfui） | 设置窗口 Fluent 控件、主题资源、Fluent System Icons | MIT |
| Fluent System Icons | 界面图标 | MIT（经 WPF-UI 内置字体使用） |
| WinOrbit | 液态玻璃/灵动岛光学与交互思路参考 | GPL-3.0；仅参考光学与交互思路，未复制其代码 |
| Atoll（Evelyn / Atoll） | 灵动岛形态调研参考 | 仅调研，未复制代码 |
| liquidglassdesign.com | 液态玻璃定义、HIG 设计原则与浏览器复刻方案参考 | 仅设计参考 |
| sherpa-onnx 2.0.4 | 离线 KWS 唤醒与离线流式 ASR | Apache-2.0 |
| KWS 模型 sherpa-onnx-kws-zipformer-wenetspeech-3.3M-2024-01-01 | 中文唤醒 | 见 models\kws\README.txt |
| ASR 模型 sherpa-onnx-streaming-zipformer-zh-int8-2025-06-30 | 中文流式识别 | 用户数据目录，不含在源码仓库 |
| NAudio 2.2.1 | 音频采集、音量、媒体键 | MIT |
| edge-tts-net 2.0.0 | Edge 在线 TTS | NuGet 包 |
| System.Speech 8.0.0 / WinRT OneCore | Windows 离线 TTS | Microsoft |
| System.Drawing.Common 8.0.0 | 截屏、托盘 | MIT |

---

## 八、已知限制

1. 当前玻璃效果是优化的 CPU 逐像素渲染器 + WPF 分层窗口软件合成，不是 GPU 着色器（原因见上文）；实测单帧渲染约 5–7 ms、320 ms 展开/收起动画约 10–13 帧（约 30–40fps），静止态 20fps。远程桌面或低性能设备上动态流光会略耗 CPU，可切换到毛玻璃模式降低边缘计算量。后续若迁移到 DirectComposition / D3DImage 原生合成可进一步把流光与动画交给 GPU。
2. 自定义唤醒词仅支持中文；多音字取常用读音，若名字读不准可手工编辑 `data\keywords.txt` 音素。
3. 语音切换音色映射到最接近的预置音色，并非真正情绪风格迁移。
4. Edge TTS 为在线接口，遇到限流会重试并回退离线 onecore/sapi。
5. 云端模型、云端 ASR、OpenAI 兼容 TTS 需自备 BaseUrl 与 API Key；本程序不内置任何 Key。
6. 未配置模型时，AI 对话、读屏理解与记忆摘要不可用，本地规则指令、离线唤醒/ASR 与离线 TTS 仍可工作。
7. 所有对外网络请求只发生在：调用用户配置的大模型/ASR/TTS 接口、下载离线 ASR 模型、Edge TTS 在线朗读；其余全部本地处理。

---

## 九、版本历史

- v2.2.1（2026-12-25）：性能修复——玻璃改为按需渲染，静止态停止定时重绘与周期截屏，动画结束立即停表；空闲实测约 3% 单核占用，交互与视觉效果保持不变。
- v2.2.0（2026-12-25）：固定画布液态玻璃渲染器（水感模糊不透字、19 DIP 强折射、RGB 色散、18 DIP 棱镜彩色光晕、流动焦散与高光）、液态玻璃 / 毛玻璃双模式（设置可切换）、顶部固定展开无尖角、悬停显示「点击说话」、单击小胶囊 + MicHud、热键/语音唤醒大面板聆听、双击稳定展开/收起概览、50 ms 音频帧 + 1.5 倍输入增益 + 新自适应 VAD 与瞬态噪声静默处理、跳过无效云端兜底、版本 2.2.0 发布包。
- v2.1.0（2026-12-25）：真实透底液态玻璃渲染器（折射、色散、高光、投影）、悬停不闪烁、单击小胶囊 + 右上角 MicHud、双击展开大面板、中键拖动与语音移动持久化、WPF-UI 4.3.0 + Fluent 图标 7 页设置窗口、当前音色下拉修复、自适应人声阈值与唤醒预滚、离线 ASR 后台预热、版本号与发布包更新。
- v1.0.0（2026-12-25）：首个完整版本（灵动岛基础 UI、本地/云端语音链路、自定义唤醒词、APP 路径、模型工具调用、读屏、人格与称呼演化、长期记忆、三种对话模式、语音包、托盘与全局热键、5 标签页设置窗口）。