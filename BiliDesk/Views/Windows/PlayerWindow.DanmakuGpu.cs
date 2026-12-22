using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Services.Overlay;

namespace BiliDesk.Views;

/// <summary>
/// VOD 弹幕的 GPU 覆盖层后端(第二轮高刷新率流畅度专项): 独立于 mpv 视频帧率的弹幕层。
///
/// 架构: D3D11(优先 NVIDIA 独显) + Direct2D + DirectWrite 在后台渲染线程把弹幕烘焙成透明位图;
/// 每帧按真实经过时间(Stopwatch 外推的媒体时钟)重算所有在飞弹幕的 x/透明度, 在随显示器 VSync 的
/// FlipSequential 透明 swapchain 上贴图并 Present(1); DirectComposition 把该 swapchain 合成到一个
/// 不抢焦点、点击穿透的子窗口(位于视频宿主之上、WPF 浮层窗口/控制栏之下)。
/// 排轨/调度纯逻辑在 Helpers/DanmakuGpuSchedule.cs / DanmakuGpuClock.cs(可单测)。
///
/// 后端选择(优先级): GPU 覆盖层 → 旧 ASS 字幕轨(mpv) → WPF 逐帧弹幕。
///   · 环境变量 BILIDESK_DANMAKU_ASS=1 强制旧 ASS(A/B 对比), 不走 GPU;
///   · BILIDESK_DANMAKU_WPF=1 仍强制 WPF(最先判断);
///   · BILIDESK_DANMAKU_GPU=0 或 BILIDESK_DANMAKU_GPU_OFF=1 关闭 GPU 覆盖层(回退 ASS);
///   · BILIDESK_DANMAKU_GPU_ADAPTER 默认(空)/default 用系统默认显示适配器; 或按适配器名子串指定(如 NVIDIA)，实测显示适配器 Present 更低;
///   · BILIDESK_DANMAKU_GPU_DIAG=1 每 2 秒写一行 [DanmakuGpuStats] 安全统计日志。
/// GPU 初始化/渲染失败: 本次会话标记 Unavailable(只记一次安全日志), 自动回退 ASS(可用时)或 WPF。
/// </summary>
public partial class PlayerWindow
{
    /// <summary>GPU 弹幕后端状态(引用类型整体作一个字段, 避免散落简单字段被状态自检点名)。</summary>
    private sealed class DanmakuGpuState
    {
        /// <summary>GPU 已接管当前弹幕显示(场景已发布到覆盖层)。</summary>
        public bool Active;
        /// <summary>GPU 覆盖层初始化/渲染/排轨失败, 本次会话不再尝试(换片 Reset 可重试)。</summary>
        public bool Unavailable;
        public bool UnavailableLogged;
        /// <summary>当前代次的后台排轨生成在途。</summary>
        public bool Generating;
        /// <summary>生成期间又有新请求, 完成后需要再重建一轮。</summary>
        public bool Dirty;
        /// <summary>代次: 请求/失败/换片/关窗时递增, 过期后台结果丢弃。</summary>
        public int Gen;
        public DanmakuGpuOverlay? Overlay;
        public DanmakuGpuSchedule? Schedule;
        /// <summary>最近一次推给覆盖层的媒体时钟快照(也是命中测试现算位置的时间源)。</summary>
        public DanmakuGpuClockState LastClock = DanmakuGpuClockState.Frozen(0);
        public DispatcherTimer? Debounce;
        public DispatcherTimer? DiagTimer;
        /// <summary>上层(信息栏展开/详情态)是否要求隐藏覆盖层; 默认可见。</summary>
        public bool VisibleRequested = true;
        /// <summary>最近一次同步的覆盖层物理像素矩形(主窗口客户区坐标, 与 ForegroundWindow 相同)。</summary>
        public int LastX = int.MinValue, LastY = int.MinValue, LastW = -1, LastH = -1;
    }

    private DanmakuGpuState _danmakuGpu = new();

    // 环境变量只读一次(进程级)。注意这些是静态字段, 不进入 PlayerWindow 实例状态自检。
    private static readonly bool DanmakuAssForcedByEnv = ComputeDanmakuAssForcedByEnv();
    private static readonly bool DanmakuGpuDisabledByEnv = ComputeDanmakuGpuDisabledByEnv();
    private static readonly bool DanmakuGpuDiagEnabled = ComputeDanmakuGpuDiagEnabled();

    private static bool IsEnvTruthy(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return false;
        v = v!.Trim();
        return !(v == "0" || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(v, "off", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(v, "no", StringComparison.OrdinalIgnoreCase));
    }

    private static bool ComputeDanmakuAssForcedByEnv()
        => IsEnvTruthy(Environment.GetEnvironmentVariable("BILIDESK_DANMAKU_ASS"));

    private static bool ComputeDanmakuGpuDisabledByEnv()
    {
        var v = (Environment.GetEnvironmentVariable("BILIDESK_DANMAKU_GPU") ?? "").Trim();
        if (v.Length > 0 && (v == "0" || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase)
            || string.Equals(v, "off", StringComparison.OrdinalIgnoreCase)
            || string.Equals(v, "no", StringComparison.OrdinalIgnoreCase)))
            return true;
        return IsEnvTruthy(Environment.GetEnvironmentVariable("BILIDESK_DANMAKU_GPU_OFF"));
    }

    private static bool ComputeDanmakuGpuDiagEnabled()
        => IsEnvTruthy(Environment.GetEnvironmentVariable("BILIDESK_DANMAKU_GPU_DIAG"));

    // ------------------------------------------------------------ 后端选择(与 ASS 共用)

    /// <summary>ASS/GPU 两个覆盖层后端的公共前置条件(不含环境变量与各自失败标记)。</summary>
    private bool CanUseDanmakuOverlayCommon(out string reason)
    {
        reason = "";
        if (_closing) { reason = "closing"; return false; }
        if (!_danmakuOn) { reason = "disabled"; return false; }
        if (_isLive) { reason = "live"; return false; }
        if (_isListenMode) { reason = "listen"; return false; }
        // 胶囊底衬(半透明圆角底 + 内边距变化)由 WPF 路径精确还原; GPU 覆盖层当前只接无胶囊场景(与 ASS 同口径)。
        if (_danmakuPill) { reason = "pill"; return false; }
        if (_mpv == null) { reason = "no-mpv"; return false; }
        return true;
    }

    /// <summary>当前是否满足走 GPU 弹幕覆盖层的条件(纯状态判断, 不创建窗口/不发起生成)。</summary>
    private bool CanUseDanmakuGpu(out string reason)
    {
        if (!CanUseDanmakuOverlayCommon(out reason)) return false;
        if (DanmakuAssDisabledByEnv()) { reason = "env-wpf"; return false; }
        if (DanmakuAssForcedByEnv) { reason = "env-ass"; return false; }
        if (DanmakuGpuDisabledByEnv) { reason = "env-gpu-off"; return false; }
        if (_danmakuGpu.Unavailable) { reason = "gpu-unavailable"; return false; }
        return true;
    }

    private bool PreferDanmakuGpuOverlay() => CanUseDanmakuGpu(out _);

    // ------------------------------------------------------------ 安全诊断日志

    private void LogDanmakuGpu(int events, int dropped, long buildMs, bool applied, string reason)
    {
        try
        {
            var bvid = string.IsNullOrEmpty(_currentBvid) ? "-" : _currentBvid;
            var adapter = _danmakuGpu.Overlay?.GetAdapterInfo() ?? "";
            // 只写安全字段: bvid/条数/耗时/结果/原因/适配器名; 不写弹幕原文、文件路径或 URL。
            WritePlayerDebug($"[DanmakuGpu] bvid={bvid} events={events} dropped={dropped} buildMs={buildMs} " +
                $"applied={(applied ? "true" : "false")} adapter=\"{SanitizeGpuText(adapter)}\" reason={SanitizeGpuText(reason)}\n");
        }
        catch { /* 日志失败不影响播放 */ }
    }

    private static string SanitizeGpuText(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "-";
        var r = s!.Replace('\r', ' ').Replace('\n', ' ').Replace('"', '\'');
        return r.Length > 96 ? r[..96] : r;
    }

    private void LogDanmakuGpuStats()
    {
        var ov = _danmakuGpu.Overlay;
        if (_closing || ov == null) return;
        try
        {
            var st = ov.GetStats();
            // 安全字段: 帧率/帧数/活跃与烘焙条数/像素尺寸/耗时/Present 结果; 不含弹幕原文或 URL。
            WritePlayerDebug($"[DanmakuGpuStats] fps={st.Fps:0.0} contentFps={st.ContentFps:0.0} frames={st.Frames} " +
                $"contentFrames={st.ContentFrames} active={st.ActiveEntries} baked={st.BakedEntries} bakedTotal={st.BakedTotal} " +
                $"px={st.PixelWidth}x{st.PixelHeight} avgDrawMs={st.AvgDrawMs:0.000} avgPresentMs={st.AvgPresentMs:0.000} " +
                $"result={SanitizeGpuText(st.LastResult)}\n");
        }
        catch { }
    }

    /// <summary>仅 BILIDESK_DANMAKU_GPU_DIAG=1 时每 2 秒写一行统计。</summary>
    private void StartDanmakuGpuDiag()
    {
        if (!DanmakuGpuDiagEnabled || _closing || _danmakuGpu.DiagTimer != null) return;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => LogDanmakuGpuStats();
        _danmakuGpu.DiagTimer = timer;
        timer.Start();
    }

    private void StopDanmakuGpuDiag()
    {
        var timer = _danmakuGpu.DiagTimer;
        _danmakuGpu.DiagTimer = null;
        if (timer != null)
        {
            try { timer.Stop(); } catch { }
        }
    }

    // ------------------------------------------------------------ 刷新调度

    /// <summary>弹幕数据/设置/发送/尺寸变化后 GPU 后端的统一入口(防抖或立即重建整条时间轴)。</summary>
    private void RequestDanmakuGpuRefresh(bool immediate = false)
    {
        if (_closing) return;
        if (!CanUseDanmakuGpu(out _)) { DisarmDanmakuGpu(); return; }
        _danmakuGpu.Dirty = true;
        if (immediate)
        {
            StopDanmakuGpuDebounce();
            _ = GenerateAndApplyDanmakuGpuAsync();
        }
        else
        {
            StartDanmakuGpuDebounce();
        }
    }

    private void StartDanmakuGpuDebounce()
    {
        if (_danmakuGpu.Debounce == null)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                _ = GenerateAndApplyDanmakuGpuAsync();
            };
            _danmakuGpu.Debounce = timer;
        }
        _danmakuGpu.Debounce.Stop();
        _danmakuGpu.Debounce.Start();
    }

    private void StopDanmakuGpuDebounce() => _danmakuGpu.Debounce?.Stop();

    /// <summary>起播/恢复(PLAYBACK_RESTART)时由 OnDanmakuAssPlaybackReady 分流调用。</summary>
    private void OnDanmakuGpuPlaybackReady()
    {
        if (_closing || _isLive || _isListenMode) return;
        if (!_danmakuGpu.Active || _danmakuGpu.Overlay == null || _danmakuGpu.Schedule == null)
        {
            RequestDanmakuGpuRefresh(immediate: true);
            return;
        }
        // 已接管: seek/恢复只影响媒体时钟, 排轨条目按绝对媒体时间求值, 不需要重建; 补同步时钟/显隐/几何即可。
        SyncDanmakuGpuClock();
        SyncDanmakuGpuGeometryAndZ(bringToTop: true);
    }

    /// <summary>视频区尺寸变化(窗口缩放/全屏/铺满)时由 OnDanmakuAssViewportChanged 分流调用。</summary>
    private void OnDanmakuGpuViewportChanged()
    {
        if (_closing) return;
        if (!CanUseDanmakuGpu(out _)) { DisarmDanmakuGpu(); return; }
        SyncDanmakuGpuGeometryAndZ(bringToTop: false);
        if (_danmakuGpu.Active) RequestDanmakuGpuRefresh(immediate: false);
    }

    /// <summary>非 GPU 接管时停用 GPU 后端(隐藏覆盖层、清场景、作废在途结果), 保留窗口以便复用。</summary>
    private void DisarmDanmakuGpu()
    {
        _danmakuGpu.Gen++;
        _danmakuGpu.Generating = false;
        _danmakuGpu.Dirty = false;
        StopDanmakuGpuDebounce();
        StopDanmakuGpuDiag();
        _danmakuGpu.Active = false;
        _danmakuGpu.Schedule = null;
        var ov = _danmakuGpu.Overlay;
        if (ov != null)
        {
            try { ov.SetVisible(false); } catch { }
            try { ov.UpdateScene(DanmakuGpuScene.Empty(0)); } catch { }
        }
    }

    /// <summary>GPU 初始化/渲染/排轨失败: 清理并回退 ASS(可用时)或 WPF; 只记一次安全日志, 不弹 Toast 打扰。</summary>
    private void MarkDanmakuGpuUnavailable(string reason)
    {
        if (_danmakuGpu.Unavailable && _danmakuGpu.Overlay == null && !_danmakuGpu.Active) return;
        var wasActive = _danmakuGpu.Active;
        _danmakuGpu.Gen++;
        _danmakuGpu.Generating = false;
        _danmakuGpu.Dirty = false;
        _danmakuGpu.Unavailable = true;
        _danmakuGpu.Active = false;
        _danmakuGpu.Schedule = null;
        StopDanmakuGpuDebounce();
        StopDanmakuGpuDiag();
        var ov = _danmakuGpu.Overlay;
        _danmakuGpu.Overlay = null;
        if (ov != null)
        {
            try { ov.SetVisible(false); } catch { }
            try { ov.Dispose(); } catch { }
        }
        if (!_danmakuGpu.UnavailableLogged)
        {
            _danmakuGpu.UnavailableLogged = true;
            LogDanmakuGpu(0, 0, 0, applied: false, reason: "fallback:" + reason);
        }
        if (_closing) return;
        // 回退链: GPU → ASS(若满足条件, 由 RequestDanmakuAssRefresh 走原 ASS 分支); 否则 WPF。
        if (CanUseDanmakuAss(out _))
        {
            RequestDanmakuAssRefresh(immediate: true);
            return;
        }
        if (wasActive && _danmakuOn && !_isLive && !_isListenMode && !DanmakuAssDisabledByEnv())
        {
            // ASS 也不可用(例如之前标记 Unavailable): 把 WPF 路径从当前位置接续起来。
            try { ActivateWpfDanmakuFallback(); } catch { }
        }
    }

    private void OnDanmakuGpuOverlayFailed(string reason)
    {
        if (_closing || _danmakuGpu.Overlay == null) return;
        MarkDanmakuGpuUnavailable(reason);
    }

    // ------------------------------------------------------------ 背景线程排轨 → 发布场景

    private async Task GenerateAndApplyDanmakuGpuAsync()
    {
        if (_closing) return;
        if (!CanUseDanmakuGpu(out _)) { DisarmDanmakuGpu(); return; }
        if (_danmakuGpu.Generating) { _danmakuGpu.Dirty = true; return; }
        if (_mpv == null) return;
        if (!EnsureDanmakuGpuOverlay()) return;
        var ov = _danmakuGpu.Overlay;
        if (ov == null) return;
        var dipW = DanmakuCanvas?.ActualWidth ?? 0;
        var dipH = DanmakuCanvas?.ActualHeight ?? 0;
        if (dipW <= 1 || dipH <= 1)
        {
            dipW = VideoAreaRoot?.ActualWidth ?? 0;
            dipH = VideoAreaRoot?.ActualHeight ?? 0;
        }
        if (dipW <= 1 || dipH <= 1) return;
        if (!TryComputeOverlayClientRect(out var bx, out var by, out var pw, out var ph)) return;
        if (pw < 2 || ph < 2) return;
        var fontSource = "";
        try { fontSource = UiFont.Current?.Source ?? ""; } catch { }
        var fontFamily = DanmakuGpuFont.ResolveFamilyName(fontSource);
        var opts = new DanmakuGpuLayoutOptions
        {
            CanvasWidth = dipW,
            CanvasHeight = dipH,
            FontSize = _danmakuFontSize,
            Opacity = _danmakuOpacity,
            SpeedLevel = _danmakuSpeedLevel,
            Effect = _danmakuTextEffect,
            Colorful = _danmakuColorful,
            AreaRatio = _danmakuAreaRatio,
            Pill = _danmakuPill,
            TopOffset = 6.0,
            LaneGap = 12.0,
        };
        var gen = ++_danmakuGpu.Gen;
        var epoch = _mediaEpoch;
        var items = _danmaku.ToArray(); // 后台线程只读副本
        var sw = Stopwatch.StartNew();
        _danmakuGpu.Generating = true;
        _danmakuGpu.Dirty = false;
        DanmakuGpuSchedule? schedule = null;
        var failed = "";
        try
        {
            schedule = await Task.Run(() =>
            {
                using var measurer = new DanmakuGpuTextMeasurer(fontFamily, opts.FontSize);
                return DanmakuGpuSchedule.Build(items, opts, measurer.Measure);
            });
        }
        catch (Exception ex)
        {
            failed = ex.GetType().Name;
        }
        if (_closing || gen != _danmakuGpu.Gen || epoch != _mediaEpoch) return;
        _danmakuGpu.Generating = false;
        if (!CanUseDanmakuGpu(out _)) { DisarmDanmakuGpu(); return; }
        var buildMs = sw.ElapsedMilliseconds;
        if (schedule == null)
        {
            LogDanmakuGpu(0, 0, buildMs, applied: false, reason: "schedule-failed:" + failed);
            MarkDanmakuGpuUnavailable("schedule-failed:" + failed);
            return;
        }
        // 生成期间尺寸/视口又变了: 丢弃本次结果并立刻按最新状态重建(避免旧尺寸场景闪一下)。
        var curDipW = DanmakuCanvas?.ActualWidth ?? 0;
        var curDipH = DanmakuCanvas?.ActualHeight ?? 0;
        if (curDipW <= 1 || curDipH <= 1) { curDipW = VideoAreaRoot?.ActualWidth ?? 0; curDipH = VideoAreaRoot?.ActualHeight ?? 0; }
        if (!TryComputeOverlayClientRect(out var bx2, out var by2, out var pw2, out var ph2) || pw2 < 2 || ph2 < 2
            || pw2 != pw || ph2 != ph || Math.Abs(curDipW - dipW) > 0.5 || Math.Abs(curDipH - dipH) > 0.5)
        {
            if (!_closing) _ = GenerateAndApplyDanmakuGpuAsync();
            return;
        }
        _danmakuGpu.Schedule = schedule;
        var scene = new DanmakuGpuScene
        {
            Schedule = schedule,
            FontFamily = fontFamily,
            PixelWidth = pw,
            PixelHeight = ph,
        };
        try
        {
            ov.UpdateScene(scene);
            ov.SetBounds(bx2, by2, pw2, ph2);
            _danmakuGpu.LastX = bx2; _danmakuGpu.LastY = by2; _danmakuGpu.LastW = pw2; _danmakuGpu.LastH = ph2;
            var wasActive = _danmakuGpu.Active;
            _danmakuGpu.Active = true;
            ov.PlaceBelow(GetVideoOverlayWindowHandle());
            SyncDanmakuGpuClock();
            ApplyDanmakuGpuVisibility();
            LogDanmakuGpu(schedule.EventCount, schedule.DroppedCount, buildMs, applied: true, reason: wasActive ? "ok" : "ok-first");
            StartDanmakuGpuDiag();
            if (_danmakuGpu.Dirty && !_closing) _ = GenerateAndApplyDanmakuGpuAsync();
        }
        catch (Exception ex)
        {
            MarkDanmakuGpuUnavailable("apply:" + ex.GetType().Name + ":0x" + ex.HResult.ToString("X8"));
        }
    }

    // ------------------------------------------------------------ 覆盖层窗口/几何可见性

    private bool EnsureDanmakuGpuOverlay()
    {
        if (_danmakuGpu.Overlay != null) return true;
        if (_closing) return false;
        if (!TryComputeOverlayClientRect(out var x, out var y, out var w, out var h)) return false;
        if (w < 2 || h < 2) return false;
        var hwnd = IntPtr.Zero;
        try { hwnd = new WindowInteropHelper(this).Handle; } catch { }
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            var ov = new DanmakuGpuOverlay(hwnd, x, y, w, h,
                action =>
                {
                    // 渲染线程 → UI 线程: 一律异步投递, 不阻塞渲染线程, 也不与关窗/释放抢锁。
                    try { Dispatcher.BeginInvoke(action, DispatcherPriority.Normal); } catch { }
                },
                reason => OnDanmakuGpuOverlayFailed(reason));
            _danmakuGpu.Overlay = ov;
            _danmakuGpu.LastX = x; _danmakuGpu.LastY = y; _danmakuGpu.LastW = w; _danmakuGpu.LastH = h;
            return true;
        }
        catch (Exception ex)
        {
            MarkDanmakuGpuUnavailable("init:" + ex.GetType().Name + ":0x" + ex.HResult.ToString("X8"));
            return false;
        }
    }

    private IntPtr GetVideoOverlayWindowHandle()
    {
        try
        {
            var fw = _overlayKeyboardWindow ?? VideoView?.ForegroundWindow;
            return fw != null ? new WindowInteropHelper(fw).Handle : IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }

    /// <summary>
    /// 跟随 ForegroundWindow(视频区浮层)同步 GPU 覆盖层的位置/尺寸与 Z 序, 并更新显隐;
    /// 由 SyncVideoOverlayWithVideoView 与 GPU 激活/布局变化时调用。
    /// 覆盖层必须位于 ForegroundWindow 正下方、所有视频宿主之上, 这样控制栏/字幕/遮罩仍盖在弹幕上。
    /// </summary>
    private void SyncDanmakuGpuGeometryAndZ(bool bringToTop)
    {
        var gpu = _danmakuGpu;
        var ov = gpu.Overlay;
        if (_closing || ov == null) return;
        try
        {
            if (TryComputeOverlayClientRect(out var x, out var y, out var w, out var h) && w >= 2 && h >= 2)
            {
                var changed = x != gpu.LastX || y != gpu.LastY || w != gpu.LastW || h != gpu.LastH;
                if (changed)
                {
                    gpu.LastX = x; gpu.LastY = y; gpu.LastW = w; gpu.LastH = h;
                    ov.SetBounds(x, y, w, h);
                }
                if (changed || bringToTop)
                    ov.PlaceBelow(GetVideoOverlayWindowHandle());
                // 尺寸变化: 物理像素与 DIP 画布的对应关系变了, 需要重建场景(重建 swapchain/位图)。
                if (changed && gpu.Active) RequestDanmakuGpuRefresh(immediate: false);
            }
            ApplyDanmakuGpuVisibility();
        }
        catch { /* 布局切换中偶发失败, 下一次布局/DPI 事件会再同步 */ }
    }

    /// <summary>由 ApplyVideoOverlayVisibility 调用: 上层(详情栏展开等)要求隐藏/恢复整个视频浮层时同步 GPU 覆盖层。</summary>
    private void SetDanmakuGpuRequestedVisible(bool visible)
    {
        _danmakuGpu.VisibleRequested = visible;
        ApplyDanmakuGpuVisibility();
    }

    private void ApplyDanmakuGpuVisibility()
    {
        var gpu = _danmakuGpu;
        var ov = gpu.Overlay;
        if (ov == null) return;
        var fwVisible = false;
        try
        {
            var fw = _overlayKeyboardWindow ?? VideoView?.ForegroundWindow;
            fwVisible = fw != null && fw.IsVisible;
        }
        catch { }
        var visible = gpu.Active && gpu.VisibleRequested && fwVisible && !_closing;
        try { ov.SetVisible(visible); } catch { }
    }

    // ------------------------------------------------------------ 时钟 / 命中 / 生命周期

    /// <summary>把 WPF 弹幕时钟(Stopwatch 外推 + 4Hz 校准 + 倍速)镜像成 GPU 覆盖层的不可变时钟快照。</summary>
    private void SyncDanmakuGpuClock()
    {
        var gpu = _danmakuGpu;
        var ov = gpu.Overlay;
        if (_closing || ov == null || !gpu.Active) return;
        try
        {
            var state = DanmakuGpuClockState.FromWpfMirror(_dmClockMedia, _dmWatch.ElapsedMilliseconds, _dmClockStamp,
                _dmClockRate, _dmClockRunning, Stopwatch.GetTimestamp());
            gpu.LastClock = state;
            ov.UpdateClock(state);
        }
        catch { }
    }

    /// <summary>GPU 弹幕后端下的空降时间点命中(坐标: VideoAreaRoot 的 DIP, 与排轨画布同一坐标空间)。</summary>
    private long? HitDanmakuGpuTimestamp(Point pointInVideoArea)
    {
        if (_closing || _isLive) return null;
        var schedule = _danmakuGpu.Schedule;
        if (schedule == null || schedule.Entries.Count == 0) return null;
        double now;
        try { now = _danmakuGpu.LastClock.MediaSecondsAt(Stopwatch.GetTimestamp()); }
        catch { return null; }
        if (now < 0) return null;
        return schedule.HitTimestamp(now, pointInVideoArea.X, pointInVideoArea.Y);
    }

    /// <summary>换片/重置(ResetForNewMedia): 作废在途生成、清场景/隐藏覆盖层、允许新片重新尝试 GPU。</summary>
    private void ResetDanmakuGpuForNewMedia()
    {
        _danmakuGpu.Gen++;
        _danmakuGpu.Generating = false;
        _danmakuGpu.Dirty = false;
        _danmakuGpu.Active = false;
        _danmakuGpu.Unavailable = false;
        _danmakuGpu.UnavailableLogged = false;
        _danmakuGpu.Schedule = null;
        _danmakuGpu.LastClock = DanmakuGpuClockState.Frozen(0);
        StopDanmakuGpuDebounce();
        StopDanmakuGpuDiag();
        var ov = _danmakuGpu.Overlay;
        if (ov != null)
        {
            try { ov.SetVisible(false); } catch { }
            try { ov.UpdateScene(DanmakuGpuScene.Empty(0)); } catch { }
        }
    }

    /// <summary>关窗: 停后台渲染线程、释放 DComp/窗口与设备(在引擎释放前调用, 不依赖 mpv)。</summary>
    private void DisposeDanmakuGpuOnClose()
    {
        _danmakuGpu.Gen++;
        _danmakuGpu.Generating = false;
        _danmakuGpu.Dirty = false;
        _danmakuGpu.Active = false;
        _danmakuGpu.Schedule = null;
        StopDanmakuGpuDebounce();
        _danmakuGpu.Debounce = null;
        StopDanmakuGpuDiag();
        var ov = _danmakuGpu.Overlay;
        _danmakuGpu.Overlay = null;
        if (ov != null) { try { ov.Dispose(); } catch { } }
    }
}
