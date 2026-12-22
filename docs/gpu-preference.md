# 高性能 GPU 选择（高刷新率专项）

## 背景与实机证据

- 主代理 perf-monitor / perf-probe 实测（同一视频 30fps ASS 弹幕，约同场景）：
  - 默认（mpv 落 **Intel UHD**）：`frames.player.danmaku` p50=8.55ms / p95=18.35ms / >16.7ms 占 **9.5%**；`dispatcher.input@player.danmaku` p50=0.81 / p95=13.47 / p99=28.39 / max 53.13ms，>16.7ms 占 2.8%；GPU 引擎占用均值约 **35%**。
  - `BILIDESK_MPV_ADAPTER=NVIDIA GeForce RTX 5060 Laptop GPU`：`frames.player.danmaku` p50=**6.18ms**（≈162fps）/ p95=13.0 / p99=16.63 / max 32.12ms，>16.7ms 仅 **0.97%**、>33ms=0；`dispatcher.input` p50=0.72 / p95=8.74 / p99=15.03 / max 28.1ms，>16.7ms 仅 0.6%；GPU 引擎 10s 均值 **10.27%**。日志 `[mpv] engine initialized ... gpuAdapter=NVIDIA GeForce RTX 5060 Laptop GPU optionFailures=[]`。
- 结论：mpv 默认与 WPF/DWM 抢 iGPU 是真实交互卡顿根因之一。**现在默认行为 = 自动优选硬件独显**；`BILIDESK_MPV_ADAPTER=default|off|0` 可强制系统默认（本机 Intel UHD）做对照。
- 本机独立 headless 探针实测：libmpv-0.42 接受 `gpu-api=d3d11`、`gpu-context=d3d11`、`d3d11-adapter=<适配器名>`（rc=0）且 `d3d11-adapter` 可原样读回；`mpv_command_async` 返回 rc=0 并收到 `COMMAND_REPLY(userdata=42, error=0)`。
- 本机 DXGI 枚举（`DxgiAdapterEnumerator`，独立控制台实测）：
  - `Intel(R) UHD Graphics` vendor=0x8086 dedicated≈128MB ×2 项
  - `NVIDIA GeForce RTX 5060 Laptop GPU` vendor=0x10DE dedicated≈7899MB
  - `Microsoft Basic Render Driver` vendor=0x1414 dedicated=0 software=True
  - → 自动选择 **NVIDIA GeForce RTX 5060 Laptop GPU**。

## A) mpv 适配器选择（默认自动）

选择规则（`GpuPreferencePolicy.ResolveAdapterOverride` / `SelectAutoAdapter`，纯逻辑已单测）：

| `BILIDESK_MPV_ADAPTER` | 行为 |
| --- | --- |
| 未设置 / 空 / `auto` / `discrete` | 枚举 DXGI 适配器；过滤软件标记（DXGI `Flags & 2`）、`vendor == 0x1414`（Microsoft 基础渲染）、`DedicatedVideoMemory == 0`、空名；过滤后少于 2 块硬件适配器（单 GPU / 无独显）返回 null 保持系统默认；否则选 `DedicatedVideoMemory` 最大者（显存并列按名称 Ordinal、再按 VendorId 升序） |
| `default` / `off` / `0` | 强制系统默认（本机 Intel UHD），不走自动选择 |
| 其它非空值 | 作为显式 `d3d11-adapter` 名称原样生效 |

- DXGI 枚举通过 `dxgi.dll` 的 `CreateDXGIFactory1` → `IDXGIFactory1.EnumAdapters1` → `IDXGIAdapter1.GetDesc1`（自写最小 COM 互操作，不新增 NuGet 依赖）；非 Windows/无 dxgi/COM 失败返回空表 → 自动路径返回 null 保持默认，不抛异常。
- `ReadAdapterOverride()` 只在「未设/auto/discrete」时枚举 DXGI；**从不修改系统/用户设置**。
- `EnsureMpvEngine`：有选中适配器时给 `MpvEngineConfig.ExtraOptions` 加 `gpu-api=d3d11`、`gpu-context=d3d11`、`d3d11-adapter=<名>`；若 `OptionFailures` 命中 `d3d11-adapter`/`gpu-api`/`gpu-context` 任一被拒，自动释放并去掉覆盖重建一次回退默认适配器（日志 `GPU adapter override rejected ... fallback auto adapter`）。
- 诊断：`DiagnosticsState["GPU 偏好"]` 与 `player-debug.txt` 的 `[mpv] engine initialized ... gpuAdapter=<名或(auto)>`；强制系统默认时 `gpuAdapter=(auto)` 且不传适配器选项。
- 仅影响播放器 mpv 实例；悬停预览为 libmpv 软件渲染（无 D3D 适配器），WPF/主界面仍使用系统默认（见 B 可选偏好）。

运行对照（用于 perf-monitor / 探针）：

```powershell
# 自动优选独显（默认，可不设环境变量）
$env:BILIDESK_PERF_PROBE = "1"
# 强制系统默认（本机即 Intel UHD，对照 before）
$env:BILIDESK_MPV_ADAPTER = "default"
# 或显式指定
$env:BILIDESK_MPV_ADAPTER = "NVIDIA GeForce RTX 5060 Laptop GPU"
```

## B) 整应用（含 WPF）偏好高性能 GPU：`UserGpuPreferences`

Windows 每用户、按 exe 的 GPU 偏好：`HKCU\Software\Microsoft\DirectX\UserGpuPreferences`，值名 = exe 完整路径，数据 `GpuPreference=2;`（2 = 高性能；1 = 节能；删除值 = 恢复让 Windows 决定）。该设置对下一次启动的整个进程生效（WPF + mpv 都受影响）。

- **默认不写**：`GpuPreferencePolicy.RecordDiagnostics()` 只读取并写 `DiagnosticsState["GPU 偏好"]`，不修改任何全局/用户设置。
- 可逆设置为显式操作（`tools/gpu-preference.ps1` 打印 Previous 值；本机当前查无 BiliDesk 条目）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\gpu-preference.ps1 -Action Show
powershell -NoProfile -ExecutionPolicy Bypass -File tools\gpu-preference.ps1 -Action SetHigh -ExePath <BiliDesk.exe 完整路径>
powershell -NoProfile -ExecutionPolicy Bypass -File tools\gpu-preference.ps1 -Action Remove -ExePath <BiliDesk.exe 完整路径>
```

- 也可在「设置 → 系统 → 屏幕 → 显示卡 → 添加桌面应用 → 选项 → 高性能」点选，图形界面撤销。
- 说明：WPF 的 `AllowsTransparency=true` 分层窗口本身仍走软件渲染路径（见 `UiRenderDiagnostics`），B 主要可能改善 mpv 与 DWM 合成，需以 perf-monitor 实测为准；A 已由主代理实机验证有效。

## 尚未验证

- 自动选择路径（默认 NVIDIA）与 `default/off/0` 对照的实机结果需主代理在集成分支重建后复测；DXGI 枚举/选择规则已在开发机独立控制台 + 单测验证，mpv 适配器选项由主代理实机验证。
- 选项被拒的失败回退分支仅单测覆盖判定逻辑；真实驱动拒绝场景未构造。
- 真实 `vo=gpu-next` 创建 D3D11 交换链时是否始终按 `d3d11-adapter` 名称选定（主代理日志 `gpuAdapter=...` + GPU 引擎占用已验证有效）。
