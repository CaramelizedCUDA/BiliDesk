# 高性能 GPU 选择（高刷新率专项）

## 背景与已实测事实

- 主代理 WGC/perf-monitor 实测：默认 mpv `gpu-next` 在本机落到 **Intel UHD**，960×540 30fps 时该进程 3D 引擎占用约 **33%**（60fps 约 **59%**）；切到 **RTX 5060 Laptop** 后约 **1.5–3%**。WPF/桌面也使用 iGPU 时，mpv 会与 WPF/DWM 抢同一条 iGPU 渲染/拷贝管线。
- 我在本 worktree 用独立 headless libmpv-0.42 探针（未启动真实 BiliDesk）实测：`gpu-api=d3d11`、`gpu-context=d3d11`、`d3d11-adapter=<adapter name>` 三个选项 `mpv_set_option_string` 均 rc=0；初始化后 `mpv_get_property_string("d3d11-adapter")` 能原样读回 `NVIDIA GeForce RTX 5060 Laptop GPU`。
- 同一探针实测 `mpv_command_async(ctx, 42, ["show-text","probe"])` rc=0，并收到 `MPV_EVENT_COMMAND_REPLY`(id=5, replyUserdata=42, error=0)：③ 的异步 seek 所依赖的导出在本机 libmpv-2.dll 可用。
- 本机适配器：`NVIDIA GeForce RTX 5060 Laptop GPU`、`Intel(R) UHD Graphics`、`OrayIddDriver Device`（虚拟显示）。

## A) 仅 mpv 指定 RTX（推荐先做 A/B 实验）

环境变量（默认不设 = 原行为，系统自动选适配器，零改动）：

```
BILIDESK_MPV_ADAPTER=NVIDIA GeForce RTX 5060 Laptop GPU
```

实现（`GpuPreferencePolicy` + `PlayerWindow.EnsureMpvEngine`）：

- 设置 `BILIDESK_MPV_ADAPTER` 时，给 `MpvEngineConfig.ExtraOptions` 加 `gpu-api=d3d11`、`gpu-context=d3d11`、`d3d11-adapter=<名>`；启动诊断里 `DiagnosticsState["GPU 偏好"]` 与 `player-debug.txt` 的 `[mpv] engine initialized ... gpuAdapter=...` 会记录实际使用值。
- **失败回退自动**：若 `engine.OptionFailures` 命中 `d3d11-adapter`/`gpu-api`/`gpu-context` 任一被拒，立即释放并去掉覆盖重建一次（回退默认自动适配器），日志记 `GPU adapter override rejected ... fallback auto adapter`。
- 仅影响播放器 mpv 实例；悬停预览是 libmpv 软件渲染（无 D3D 适配器），WPF/主界面仍走默认适配器。
- 运行 `BilibiliDesk` 验证：设环境变量启动播放器 → 播放 960×540/1080p 30fps 视频，用 perf-monitor 看进程 GPU Engine 3D 占用与 UI 探测结果（dispatcher.input/render、frames.*、input_frame/*）；对照不设环境变量的默认。

## B) 整应用（含 WPF）偏好高性能 GPU：`UserGpuPreferences`

Windows 每用户、按 exe 的 GPU 偏好：`HKCU\Software\Microsoft\DirectX\UserGpuPreferences`，值名 = exe 完整路径，数据 `GpuPreference=2;`（2 = 高性能；1 = 节能；删除值 = 恢复让 Windows 决定）。该设置对下一次启动的整个进程生效（WPF + mpv 都受影响）。

- **默认不写**：`GpuPreferencePolicy.RecordDiagnostics()` 只读取并写 `DiagnosticsState["GPU 偏好"]`，不修改任何全局/用户设置。
- 可逆设置请显式运行（先备份原值；`tools/gpu-preference.ps1` 会打印 Previous 值）：

```powershell
# 查看当前 BiliDesk 相关条目（只读）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\gpu-preference.ps1 -Action Show
# 设置当前测试用 BiliDesk.exe 为高性能（先用 -ExePath 指向你的测试构建）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\gpu-preference.ps1 -Action SetHigh -ExePath <BiliDesk.exe 完整路径>
# 恢复默认（删除该 exe 条目）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\gpu-preference.ps1 -Action Remove -ExePath <BiliDesk.exe 完整路径>
```

- 也可以直接在「设置 → 系统 → 屏幕 → 显示卡 → 添加桌面应用 → 选项 → 高性能」里点选，效果相同、可用图形界面撤销。
- 实测前请确认注册表里该 exe 原本没有条目（脚本 `-Action Show` 可见）；有的话先记下原值，验证完恢复原值而不是直接删除。
- 说明：`UserGpuPreferences` 是否会同时把 WPF 的 D3D9/软件分层窗口路径切到独显，取决于驱动/WPF 版本；WPF 的 `AllowsTransparency=true` 分层窗口本身仍走软件渲染路径（见 `UiRenderDiagnostics`），所以 B 可能主要改善 mpv 与 DWM 合成，需以 perf-monitor 实测为准。

## 还没做/需主代理实机确认

- 我没有启动真实 BiliDesk，因此 A/B 两种方式对真实播放器的 GPU Engine 占用、UI 调度延迟和帧节奏的改善幅度需主代理实测（before: 默认 Intel；A: `BILIDESK_MPV_ADAPTER`；B: 可选注册表偏好）。
- `d3d11-adapter` 选项被 mpv 接受并回读已实测；真实 `vo=gpu-next` 创建 D3D11 交换链时是否一定按该名选定独显、以及驱动缺失时的运行时回退行为，需要真实播放器 + perf-monitor 确认（失败回退针对的是选项被拒的构建/驱动）。
- 未实现自动枚举 DXGI 适配器并按显存挑选：需要更多 COM 互操作且难以无 GPU 单测，先提供显式适配器名（本机已知）+ Windows 整应用偏好；`BILIDESK_MPV_ADAPTER` 可在部署脚本里按机器填写。
