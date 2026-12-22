# 实机性能探针（`BILIDESK_PERF_PROBE=1`）

高刷新率/交互延迟专项的诊断探针。默认关闭：不建线程、不订阅 `CompositionTarget.Rendering`、不建目录、不写盘；所有入口只读一个静态开关。开启后 UI 线程只做 `Stopwatch` 时间戳与内存入队/计数，文件 IO 全在专用后台线程（`BiliDesk.PerfProbeWriter`）。

## 启用与输出

| 环境变量 | 作用 |
| --- | --- |
| `BILIDESK_PERF_PROBE=1` | 启用探针（`true` 等同；其它值/不设=关闭） |
| `BILIDESK_PERF_PROBE_DIR=<目录>` | 可选，覆盖输出根目录（脚本给每个场景单独指定目录时用） |

- 默认输出根：`%LOCALAPPDATA%\BiliDesk\perf-probe\`
- 每次进程一个会话目录：`<根>\<yyyyMMdd-HHmmss>-<pid>\`（目录内容确定性路径；权限为当前用户默认 ACL）
  - `summary.csv`：每约 1 秒覆盖更新的累计快照；进程正常退出时在 `App.OnExit` 里再排空写最终版。
  - `events.csv`：每约 250ms 批量追加并 flush；含 `phase`（场景切换）、`slow`（超阈事件）、`gap`（渲染断档 ≥500ms）及 UTC 时间戳。
- 读文件提示：`summary.csv` 每次整份重写（短时可能读到空/半截，脚本重试 1~2 次即可）；`events.csv` 是批量 append 后 close，普通只读可随时读。
- 正常退出（托盘「退出」/系统退出）会等后台写手排空（最多 2s）；异常终止/断电最多丢最近约 250ms 的 events，summary 为上一秒快照。
- `DiagnosticsState` 增加键 `性能探针`：当前会话目录、断档计数、关键序列紧凑摘要（随「导出诊断报告」带出）。

构建与启动（由主代理在测试机上执行；本分支开发时未启动真实 BiliDesk）：

```powershell
cd D:\Software_projects\BiliDesk-wt\latency
D:\Software_projects\BiliDesk-tools\dotnet\dotnet.exe build BiliDesk.Tests\BiliDesk.Tests.csproj -c Release --nologo
$env:BILIDESK_PERF_PROBE = "1"
# 可选：$env:BILIDESK_PERF_PROBE_DIR = "D:\Software_projects\BiliDesk-tools\perf-runs\before-idle"
& .\BiliDesk\bin\Release\net10.0-windows\BiliDesk.exe
```

脚本驱动 UIA 做动作时，可按场景给 `BILIDESK_PERF_PROBE_DIR` 分目录（一次一个进程），或保持同一进程按 `events.csv` 的 `phase` 时间戳切时间窗；每个序列还会自动产出 `@<场景>` 行（见下），同一进程也能直接按场景看累计分位。

## CSV 列

`summary.csv` 表头：

`series,count,dropped,p50_ms,p95_ms,p99_ms,max_ms,over8_3,over16_7,over33_3,over50`

- 样本保留原始毫秒值（单序列上限 50 万条，超出只累加 `dropped`，不污染分位）；p50/p95/p99 为 nearest-rank（升序第 `ceil(n*q)` 条，不插值）。
- `over8_3/over16_7/over33_3/over50` 是严格大于 8.3 / 16.7 / 33.3 / 50.0 ms 的样本数（所有序列统一 4 列）。
- 序列名带 `@场景` 的行是自动分场景累计（如 `dispatcher.input@player.danmaku`、`mpv_ui/AddExternalSubtitle@player.loading`）；`frames.<场景>` 是帧间隔的场景行（如 `frames.player.controls.show`）。

`events.csv` 表头：`time_utc,kind,name,duration_ms,thread,scene,detail`（只含耗时/序列名/场景/线程角色/阈值说明，不含标题、URL、bvid、弹幕内容等用户数据）。

## 指标说明

| 序列 | 含义 | 备注 |
| --- | --- | --- |
| `dispatcher.input` / `dispatcher.render` | 单个后台 pacer 线程交替向 UI 线程投递 Input / Render 优先级回调，从投递时刻到 UI 线程真正执行的等待(ms) | 自适应节拍：空闲时约 2Hz 慢速心跳（两优先级各约 1Hz，额外 CPU 远低于 0.03 核）；任意 UI 活动/埋点/滚动/过渡/预览后的 1.5s 宽限窗口内切到约 8ms/轮（每优先级约 32Hz，被 UI 事件立即唤醒）。同一时刻只有 1 个未完成样本、不追拍不封顶；pacer 唤醒抖动不计入；只用内核事件阻塞等待 |
| `frames.all` / `frames.main` / `frames.player` | `CompositionTarget.Rendering` 相邻回调间隔(ms) | 探针开启时**按需订阅**：window Loaded/Activated、任意埋点事件、滚动、场景/控制栏过渡、预览贴图后 1.5s 内采样，宽限到期由 250ms 轻量计时器退订（常驻订阅会被 WPF 驱动成持续出帧，自身拖慢分层窗口且制造假数据）；`frames.main`/`frames.player` 按当前激活窗口路由 |
| `frames.<场景>` | 同上，按场景细分：`main.idle`、`main.scroll`、`player.open`、`player.loading`、`player.playing`、`player.paused`、`player.danmaku`、`player.controls.show`、`player.controls.hide`、`player.close` | ≥500ms 的间隔视为渲染流断开（隐藏/最小化/挂起），不计入分位，记 `gap` 事件并累加 `gaps` |
| `ui/<事件>` | UI 事件处理函数进入→返回耗时(ms) | 现有埋点：`loaded.main`、`closing.main`、`click.nav`、`scroll.main`、`loaded.player`、`closing.player`、`click.playpause`、`slider.progress`、`slider.volume`、`slider.listenProgress`、`slider.listenVolume`、`controls.show`、`controls.hide` |
| `input_frame/<事件>` | UI 事件进入→下一次 `CompositionTarget.Rendering` 回调(ms) | 含处理耗时 + 等下一帧；每个事件名每帧只取最后一次(高频滚动不会灌水) |
| `mpv/<操作>` / `mpv_ui/<操作>` | 原生 mpv 同步调用耗时(ms)；`mpv_ui/*` 只统计发生在 UI 线程的调用 | 操作：`Load`、`Stop`、`Seek`、`SetPause`、`SetSpeed`、`SetVolume`、`SetMute`、`SetAudioTrack`、`AddExternalSubtitle`、`RemoveExternalSubtitle`、`GetPropertyString:<属性名>`（如 `GetPropertyString:osd-dimensions`、`GetPropertyString:aid`）、`GetTracks(track-list)`、`ReadEstimatedFrameNumber` |
| `preview/render` / `preview/pump` / `preview/pump_interval` | 悬停预览：后台软件渲染单帧耗时、UI 线程 `WritePixels` 贴图耗时、相邻贴图起点间隔(ms) | 用于衡量“预览恢复跟随源帧率(去掉 30fps 上限)”的真实代价与贴图节奏 |

场景钩子（均只在探针开启时生效）：

- 主窗口：`Loaded`/`Activated`/`Closed` 自动路由；`CardWallPanel.OnCoverScrollChanged` 标记 `main.scroll` 320ms。
- 播放器：`Loaded`/`Activated`/`Closed` 路由；`OnMpvPlaybackRestart`→`player.playing`、`OnMpvPaused`→`player.paused`、`ShowLoading`→`player.loading`、`OnClosing`→`player.close`；ASS 弹幕轨挂载成功→`player.danmaku`，`DisarmDanmakuAss`/`ResetDanmakuAssForNewMedia` 调 `NotePlayerDanmaku(false)` 后回落到 `player.playing`。
- 控制栏 `ShowControls`/`HideControls`：`player.controls.show` / `player.controls.hide` 各保持 320ms，随后回到当前播放态场景。

## 已知边界

- WPF 的 `CompositionTarget.Rendering` 是进程级静态事件，无法分别按窗口各订阅一次而不重复计数；探针只订阅一次，按当前激活/加载的窗口路由 `main`/`player`。拿不到每窗口独立呈现时间戳（更贴近呈现的验证需 PPresent/ETW 或录屏）。
- `CompositionTarget.Rendering` 回调时刻是 WPF 提交渲染前、不是像素上屏的准确 DWM 呈现时刻；它反映 WPF 的渲染节拍，用于前后对比与定位 UI 线程卡顿。
- WPF 的 `CompositionTarget.Rendering` 只在真有帧提交/动画时回调：完全静止的 idle 场景 `frames.*` 样本数会很少（这是 WPF 按需渲染的正常现象，不代表掉帧）；帧间隔分布主要看滚动、控制栏过渡、弹幕运动等有连续帧的阶段。
- `main.scroll` 只在 `CardWallPanel.OnCoverScrollChanged` 的 `VerticalChange != 0`（纵向滚动偏移真的变化）时标记 320ms；初始布局/懒加载内容导致 `ExtentHeightChange` 不再误记成滚动。
- `summary.csv` 为累计值；按时间窗看局部请用 `events.csv`（慢事件/阶段/断档）或由 UIA 脚本按场景重启进程/分目录采集，或直接读 `@<场景>` 行。
- 探针自身开销：空闲时仅约 2 次/秒的内核等待+Dispatcher 样本与 4 次/秒写手唤醒（无计时器、无 Rendering 订阅）；仅在 UI 活动后的 1.5s 宽限窗口内以约 8ms 节拍交替采样并订阅 Rendering，测量瞬间对被测帧有少量扰动；关闭时零订阅零线程。
