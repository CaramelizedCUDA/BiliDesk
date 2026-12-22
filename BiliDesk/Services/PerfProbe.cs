using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace BiliDesk.Services;

/// <summary>
/// 高刷新率/交互延迟专项的实机探针（默认关闭、零开销；仅 BILIDESK_PERF_PROBE=1 时启用）。
///
/// 设计原则：
///   · 关闭时：不建线程、不订阅 CompositionTarget.Rendering、不建目录、不写盘；所有入口只读一个
///     静态 bool（BeginUiEvent 返回 default 结构体，无分配）。
///   · 开启时：UI 线程只做 Stopwatch 时间戳 + 内存入队/计数；文件 IO 全部在专用后台线程，
///     每 ~500ms 批量追加 events.csv 并 flush，每 ~1s 重写 summary.csv 快照，正常退出时同步排空。
///   · 产物只含耗时/序列名/场景/线程角色，不含标题、URL、bvid、弹幕文本等任何用户数据。
///
/// 输出目录（确定路径）：
///   · 默认根 %LOCALAPPDATA%\BiliDesk\perf-probe\；
///   · 环境变量 BILIDESK_PERF_PROBE_DIR 可覆盖根目录（脚本给每次场景指定独立目录）；
///   · 每次进程一个会话子目录 {yyyyMMdd-HHmmss}-{pid}\，内含 summary.csv 与 events.csv。
///
/// 指标命名：
///   · dispatcher.input / dispatcher.render —— 后台 pacer 约每 8ms 交替投递 Input/Render 优先级回调，从投递到 UI 执行的等待(ms)；
///   · frames.all / frames.main / frames.player / frames.<scene> —— 相邻 CompositionTarget.Rendering
///     回调间隔(ms)；>500ms 的断档(休眠/遮挡/隐藏)不计入分位，记为 gap 事件；
///   · ui/<事件> —— 埋点作用域进入→处理函数返回(ms)；input_frame/<事件> —— 事件进入→下一次
///     Rendering 回调(ms)；
///   · mpv/<操作> 与 mpv_ui/<操作> —— 原生 mpv 同步调用耗时(ms)，后者只含 UI 线程调用；
///   · preview/render、preview/pump、preview/pump_interval —— 悬停预览后台软件渲染单帧、UI 贴图、
///     贴图间隔(ms)；
///   · 每个 Record 同时产出 "<序列>@<当前场景>" 的分场景行(如 dispatcher.input@player.danmaku)，
///     场景由下方 Note* 钩子自动维护（main.idle / main.scroll / player.open / player.loading /
///     player.playing / player.paused / player.danmaku / player.controls.show / player.controls.hide /
///     player.close 等），summary.csv 即可直接按场景汇总，无需脚本切时间窗；events.csv 带 UTC 时间戳
///     供时间窗对齐。
/// </summary>
public static class PerfProbe
{
    public const string EnableEnv = "BILIDESK_PERF_PROBE";
    public const string DirEnv = "BILIDESK_PERF_PROBE_DIR";

    /// <summary>Dispatcher 探针目标间隔(ms)：8ms≈125Hz，足以分辨 165Hz(6.06ms) 掉拍与 16.7ms 长滞后。</summary>
    public const double DispatcherIntervalMs = 8.0;

    /// <summary>两次 Rendering 间隔达到这个值视为“渲染流断开/恢复”，不计入帧间隔分布(毫秒)。</summary>
    public const double MaxPlausibleFrameMs = 500.0;

    private const int EventQueueCapacity = 4000;
    /// <summary>最后一次 UI 活动后继续采样帧节奏的宽限(毫秒); 到期自动退订 Rendering，空闲零渲染开销。</summary>
    private const double FrameCaptureGraceMs = 1500.0;
    private const double FrameSlowMs = 33.3;
    private const double DispatchSlowMs = 16.7;
    private const double UiSlowMs = 16.7;
    private const double InputToFrameSlowMs = 33.3;
    private const double MpvUiSlowMs = 8.3;
    private const double MpvBgSlowMs = 33.3;

    /// <summary>是否启用（环境变量只读一次）。默认 false。</summary>
    public static bool Enabled { get; } = ComputeEnabled();

    private static bool ComputeEnabled()
    {
        var v = Environment.GetEnvironmentVariable(EnableEnv);
        if (string.IsNullOrWhiteSpace(v)) return false;
        v = v!.Trim();
        return v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static volatile bool _running;
    private static Dispatcher? _dispatcher;
    private static int _uiThreadId;
    private static readonly long Freq = Stopwatch.Frequency;
    private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

    // ------------------------------------------------------------ 序列与事件存储

    private static readonly object SeriesGate = new();
    private static readonly Dictionary<(string Name, string Scene), PerfSeries> Series = new();

    private readonly struct PerfEvent
    {
        public readonly string TimeUtc;
        public readonly string Kind;
        public readonly string Name;
        public readonly double? DurationMs;
        public readonly string Thread;
        public readonly string Scene;
        public readonly string Detail;

        public PerfEvent(string timeUtc, string kind, string name, double? durationMs, string thread, string scene, string detail)
        {
            TimeUtc = timeUtc; Kind = kind; Name = name; DurationMs = durationMs;
            Thread = thread; Scene = scene; Detail = detail;
        }

        public string ToCsvRow()
        {
            var inv = CultureInfo.InvariantCulture;
            return PerfCsv.Join(TimeUtc, Kind, Name,
                DurationMs.HasValue ? DurationMs.Value.ToString("F2", inv) : "",
                Thread, Scene, Detail);
        }
    }

    private static readonly object EventGate = new();
    private static readonly Queue<PerfEvent> Events = new();
    private static int _eventsDropped;

    // ------------------------------------------------------------ 输出文件 / 后台写手

    private static Thread? _writerThread;
    private static AutoResetEvent? _writerWake;
    private static ManualResetEvent? _probeStop;
    private static AutoResetEvent? _pacerWake;
    private static readonly List<Thread> DispatchThreads = new();
    private static string _sessionDir = "";
    private static string _summaryPath = "";
    private static string _eventsPath = "";
    private static long _lastSummaryTs;
    private static int _writerFailures;

    // ------------------------------------------------------------ 场景/窗口路由（只在 UI 线程读写）

    private static string _scope = "other";   // main / player / other
    private static bool _mainAlive;
    private static bool _playerAlive;
    private static string _playerBaseScene = "player.open";
    private static volatile bool _playerDanmaku;
    private static long _controlTransitionUntil;
    private static string _controlTransitionScene = "";
    private static long _mainScrollUntil;
    private static volatile string _currentScene = "other";

    private static long _lastFrameTs;
    private static long _frameGapsSkipped;
    private static bool _framesSubscribed;
    private static long _framesUntil;
    private static DispatcherTimer? _framesTimer;
    private static string _frameCacheScene = "";
    private static PerfSeries? _frameAll;
    private static PerfSeries? _frameScope;
    private static PerfSeries? _frameByScene;

    private struct PendingInput
    {
        public long EntryTs;
        public double HandlerMs;
    }
    private static readonly Dictionary<string, PendingInput> PendingFrame = new(StringComparer.Ordinal);

    /// <summary>本次会话输出目录；未启用/尚未建目录时为空串。</summary>
    public static string SessionDirectory => _sessionDir;

    // ============================================================ 生命周期

    /// <summary>
    /// 在 App 启动、Dispatcher 就绪后调用一次；未设 BILIDESK_PERF_PROBE=1 时立即返回。
    /// 必须在 UI 线程调用（记录 UI 线程 id 并挂两个优先级探针循环）。
    /// </summary>
    public static void Initialize(Dispatcher dispatcher)
    {
        if (!Enabled || _running || dispatcher == null) return;
        try
        {
            _dispatcher = dispatcher;
            _uiThreadId = Environment.CurrentManagedThreadId;
            _running = true;
            _writerWake = new AutoResetEvent(false);
            _writerThread = new Thread(WriterLoop)
            {
                IsBackground = true,
                Name = "BiliDesk.PerfProbeWriter",
            };
            _writerThread.Start();
            _probeStop = new ManualResetEvent(false);
            _pacerWake = new AutoResetEvent(false);
            EnqueueEvent("phase", "startup", null, "");
            StartDispatcherPacer(dispatcher);
        }
        catch
        {
            _running = false;
        }
    }

    /// <summary>进程退出前调用：停订阅、唤醒写手、排空 events 并写最终 summary(最多等 2 秒)。</summary>
    public static void Shutdown()
    {
        if (!_running) return;
        _running = false;
        try { _probeStop?.Set(); } catch { }   // 唤醒睡眠/等待回执的 Dispatcher 探针线程
        try { _pacerWake?.Set(); } catch { }
        try { StopFrameCapture(); } catch { }
        foreach (var t in DispatchThreads) { try { t.Join(600); } catch { } }
        DispatchThreads.Clear();
        try { _probeStop?.Dispose(); } catch { }
        _probeStop = null;
        try { _pacerWake?.Dispose(); } catch { }
        _pacerWake = null;
        try { _writerWake?.Set(); } catch { }
        try { _writerThread?.Join(2000); } catch { }
        try { _writerWake?.Dispose(); } catch { }
        _writerWake = null;
        _writerThread = null;
    }

    /// <summary>把窗口生命周期接到探针：只决定 frames 归到 main 还是 player；不启用时什么都不做。</summary>
    public static void AttachWindow(Window window, string role)
    {
        if (!Enabled || !_running || window == null || string.IsNullOrEmpty(role)) return;
        try
        {
            window.Loaded += (_, _) => OnWindowLoaded(role);
            window.Activated += (_, _) => OnWindowActivated(role);
            window.Closed += (_, _) => OnWindowClosed(role);
        }
        catch { /* 诊断失败不影响业务 */ }
    }

    private static void OnWindowLoaded(string role)
    {
        if (!_running) return;
        if (role == "main") _mainAlive = true;
        else if (role == "player")
        {
            _playerAlive = true;
            _playerBaseScene = "player.open";
            _playerDanmaku = false;
        }
        _scope = role;
        TouchFrameCapture();
        ResolveScene(Stopwatch.GetTimestamp());
    }

    private static void OnWindowActivated(string role)
    {
        if (!_running) return;
        _scope = role;
        TouchFrameCapture();
        ResolveScene(Stopwatch.GetTimestamp());
    }

    private static void OnWindowClosed(string role)
    {
        if (!_running) return;
        if (role == "main") _mainAlive = false;
        else if (role == "player") _playerAlive = false;
        if (role == "player")
        {
            _playerBaseScene = "player.open";
            _playerDanmaku = false;
            var ts = Stopwatch.GetTimestamp();
            _controlTransitionUntil = 0;
            if (_scope == "player") _scope = _mainAlive ? "main" : "other";
            _currentScene = "other";
            TouchFrameCapture();
            ResolveScene(ts);
            EnqueueEvent("phase", "player.closed", null, "scope=" + _scope);
        }
        else if (_scope == role)
        {
            _scope = _playerAlive ? "player" : "other";
            ResolveScene(Stopwatch.GetTimestamp());
        }
    }

    // ---- 场景钩子（全部只在探针启用时生效；调用点已用 PerfProbe.* 一行接线）

    /// <summary>播放器阶段：open/loading/playing/paused/ended/error/close。</summary>
    public static void NotePlayerScene(string token)
    {
        if (!_running || string.IsNullOrEmpty(token)) return;
        _playerBaseScene = token.StartsWith("player.", StringComparison.Ordinal) ? token : "player." + token;
        TouchFrameCapture();
        ResolveScene(Stopwatch.GetTimestamp());
    }

    /// <summary>弹幕是否由 ASS 字幕轨接管（只影响 playing 场景标签：player.playing → player.danmaku）。</summary>
    public static void NotePlayerDanmaku(bool active)
    {
        if (!_running) return;
        _playerDanmaku = active;
        TouchFrameCapture();
        ResolveScene(Stopwatch.GetTimestamp());
    }

    /// <summary>控制栏显隐过渡(180ms 动画 + 少量余量)：320ms 内的帧记到 player.controls.show/hide。</summary>
    public static void NoteControlBarTransition(bool shown)
    {
        if (!_running) return;
        _controlTransitionScene = shown ? "player.controls.show" : "player.controls.hide";
        _controlTransitionUntil = Stopwatch.GetTimestamp() + MsToTicks(320);
        TouchFrameCapture();
        ResolveScene(Stopwatch.GetTimestamp());
    }

    /// <summary>主界面卡片墙滚动事件：其后 320ms 的帧记到 main.scroll。</summary>
    public static void NoteMainScroll()
    {
        if (!_running) return;
        _mainScrollUntil = Stopwatch.GetTimestamp() + MsToTicks(320);
        TouchFrameCapture();
        // 必须传「当前时刻」而不是窗口截止时刻: 传截止时刻会让 now < _mainScrollUntil 恒为 false,
        // 导致滚动事件结束时的 ui/scroll.main 等埋点被归到 main.idle, 场景相位也会立刻抖回 idle。
        if (_scope == "main") ResolveScene(Stopwatch.GetTimestamp());
    }

    private static long MsToTicks(double ms) => (long)(ms * Freq / 1000.0);

    private static string ResolveScene(long nowTs)
    {
        var scope = _scope;
        string scene;
        if (scope == "player")
        {
            if (nowTs < _controlTransitionUntil) scene = _controlTransitionScene;
            else if (_playerBaseScene == "player.playing" && _playerDanmaku) scene = "player.danmaku";
            else scene = _playerBaseScene;
        }
        else if (scope == "main")
        {
            scene = nowTs < _mainScrollUntil ? "main.scroll" : "main.idle";
        }
        else scene = "other";

        if (!string.Equals(scene, _currentScene, StringComparison.Ordinal))
        {
            _currentScene = scene;
            EnqueueEvent("phase", scene, null, "scope=" + scope);
        }
        return scene;
    }

    // ============================================================ Dispatcher 调度滞后

    /// <summary>空闲阶段 Dispatcher 采样间隔(ms)：约 2Hz 的慢速心跳(两优先级各约 1Hz)，额外 CPU 远低于 1%。</summary>
    private const int IdlePacerIntervalMs = 500;

    /// <summary>
    /// 低频、低开销的 Dispatcher 响应延迟采样：单个后台 pacer 线程(内核事件阻塞、不忙等)交替向
    /// Input / Render 优先级投递一次性回调，记录“投递时刻→UI 线程真正执行时刻”的等待。
    ///
    /// 节拍：
    ///   · 空闲(不在 1.5s 活动宽限窗口内) => 约每 500ms 才投一个样本(两优先级交替，各约 1Hz)，
    ///     2 次/秒的内核等待 + BeginInvoke，空闲额外 CPU 远低于 0.03 核；
    ///   · 有交互/滚动/过渡/预览等活动(TouchFrameCapture 激活宽限窗口，pacer 被事件立即唤醒)
    ///     => 每 ~8ms 交替投 Input/Render 样本(Windows 默认 15.6ms 时钟粒度下实测约 16ms 一轮)，
    ///     同一时刻只保留 1 个未完成样本、不追拍不封顶；处理函数阻塞 UI 时，正在排队的样本会量到完整阻塞。
    ///
    /// 历史教训：不能用 UI 线程自排队 BeginInvoke(空队列立即执行 => 满核空转/50 万样本全 0)；
    /// 也不能用 ManualResetEventSlim.Wait(timeout) 控节拍(短超时会自旋) —— 这里只用内核事件阻塞等待。
    /// </summary>
    private static void StartDispatcherPacer(Dispatcher dispatcher)
    {
        var stop = _probeStop;
        var wake = _pacerWake;
        if (stop == null || wake == null) return;
        var thread = new Thread(() =>
        {
            using var done = new ManualResetEvent(false);
            var waitStopWake = new WaitHandle[] { stop, wake };
            var waitDoneStop = new WaitHandle[] { done, stop };
            var toggle = false;
            var first = true;
            while (_running)
            {
                var now = Stopwatch.GetTimestamp();
                var active = now < _framesUntil;
                if (!first)
                {
                    var timeout = active ? (int)DispatcherIntervalMs : IdlePacerIntervalMs;
                    int w;
                    try { w = WaitHandle.WaitAny(waitStopWake, timeout); } catch { break; }
                    if (w == 0) break;                       // stop
                    now = Stopwatch.GetTimestamp();
                    if (w == 1 && now >= _framesUntil) continue; // 已过宽限期后的残留唤醒
                    active = now < _framesUntil;
                }
                first = false;
                if (!_running) break;
                toggle = !toggle;
                var priority = toggle ? DispatcherPriority.Input : DispatcherPriority.Render;
                var seriesName = toggle ? "dispatcher.input" : "dispatcher.render";
                done.Reset();
                var postedTs = Stopwatch.GetTimestamp();
                try
                {
                    dispatcher.BeginInvoke(priority, new Action(() =>
                    {
                        var waitMs = (Stopwatch.GetTimestamp() - postedTs) * MsPerTick;
                        if (_running)
                        {
                            Record(seriesName, waitMs);
                            if (waitMs > DispatchSlowMs)
                                EnqueueEvent("slow", seriesName, waitMs, "priority=" + priority);
                        }
                        try { done.Set(); } catch { /* 关停时可能已释放 */ }
                    }));
                }
                catch { break; }
                int signaled;
                try { signaled = WaitHandle.WaitAny(waitDoneStop); } catch { break; }
                if (signaled != 0) break;   // 收到关停信号(UI 线程可能已停止抽消息)
            }
        })
        {
            IsBackground = true,
            Name = "BiliDesk.PerfProbe.Dispatcher",
        };
        DispatchThreads.Add(thread);
        thread.Start();
    }

    // ============================================================ 帧节奏（CompositionTarget.Rendering）

    /// <summary>
    /// 按需订阅 CompositionTarget.Rendering：只在有 UI 事件/场景变化/滚动/预览/控制栏过渡后的
    /// <see cref="FrameCaptureGraceMs"/>(1.5s) 内采样帧间隔，宽限期结束由 250ms 轻量计时器退订。
    ///
    /// 为什么不做成常驻订阅：WPF 的空闲/分层(AllowsTransparency)窗口一旦常驻 Rendering 订阅就会被
    /// 驱动成持续出帧（CPU 光栅化整窗），探针自身会把播放器/主界面拖慢并制造假数据；按需订阅后
    /// 空闲阶段零渲染开销、零帧样本(此时 WPF 本就不为交互产出新帧)，滚动/过渡/拖滑杆/预览等
    /// 真实有帧的阶段都能连续采到。只在 UI 线程调用。
    /// </summary>
    public static void TouchFrameCapture()
    {
        if (!_running || Environment.CurrentManagedThreadId != _uiThreadId) return;
        try
        {
            var now = Stopwatch.GetTimestamp();
            var wasActive = now < _framesUntil;
            _framesUntil = now + MsToTicks(FrameCaptureGraceMs);
            if (!wasActive) { try { _pacerWake?.Set(); } catch { } }   // 立即把空闲 4Hz 的 pacer 唤到 8ms 节拍
            if (!_framesSubscribed)
            {
                _framesSubscribed = true;
                _lastFrameTs = 0;
                CompositionTarget.Rendering += OnRendering;
            }
            if (_framesTimer == null && _dispatcher != null)
            {
                _framesTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(250),
                };
                _framesTimer.Tick += (_, _) =>
                {
                    if (!_running || Stopwatch.GetTimestamp() >= _framesUntil) StopFrameCapture();
                };
            }
            if (_framesTimer != null && !_framesTimer.IsEnabled) _framesTimer.Start();
        }
        catch
        {
            // 诊断失败不影响业务
        }
    }

    private static void StopFrameCapture()
    {
        try { _framesTimer?.Stop(); } catch { }
        if (_framesSubscribed)
        {
            _framesSubscribed = false;
            try { CompositionTarget.Rendering -= OnRendering; } catch { }
        }
        _lastFrameTs = 0;
    }

    private static void OnRendering(object? sender, EventArgs e)
    {
        if (!_running) return;
        var now = Stopwatch.GetTimestamp();
        FlushPendingInputToFrame(now);
        if (now >= _framesUntil)
        {
            StopFrameCapture();
            return;
        }
        if (_lastFrameTs != 0)
        {
            var dt = (now - _lastFrameTs) * MsPerTick;
            if (dt >= 0 && dt < MaxPlausibleFrameMs)
            {
                RecordFrame(dt);
            }
            else if (dt >= MaxPlausibleFrameMs)
            {
                _frameGapsSkipped++;
                EnqueueEvent("gap", "frames", dt, "gap>=500ms skipped");
            }
        }
        _lastFrameTs = now;
    }

    private static void RecordFrame(double dt)
    {
        var scope = _scope;
        var scene = ResolveScene(Stopwatch.GetTimestamp());
        if (!string.Equals(scene, _frameCacheScene, StringComparison.Ordinal) || _frameAll == null)
        {
            _frameCacheScene = scene;
            _frameAll = GetOrAddSeries("frames.all", "", true)!;
            _frameScope = GetOrAddSeries("frames." + scope, "", true);
            // 没有具体窗口归属时 scene == scope == "other"，不再重复记一份同名的场景序列。
            _frameByScene = string.Equals(scene, scope, StringComparison.Ordinal)
                ? null
                : GetOrAddSeries("frames." + scene, "", true);
        }
        _frameAll!.Record(dt);
        _frameScope?.Record(dt);
        _frameByScene?.Record(dt);
        if (dt > FrameSlowMs)
            EnqueueEvent("slow", "frames." + scene, dt, "scope=" + scope);
    }

    // ============================================================ 交互路径埋点

    /// <summary>
    /// 记录一次 UI 事件处理：在事件处理函数开头 using var _ = PerfProbe.BeginUiEvent("click.nav");
    /// 作用域 Dispose(=处理函数返回)时记 ui/&lt;name&gt;，并挂到下一次 Rendering 记 input_frame/&lt;name&gt;。
    /// 关闭时返回 default(无分配、无副作用)。
    /// </summary>
    public static UiEventScope BeginUiEvent(string name)
    {
        if (!_running || string.IsNullOrEmpty(name)) return default;
        TouchFrameCapture();
        return new UiEventScope(name, Stopwatch.GetTimestamp());
    }

    public readonly struct UiEventScope : IDisposable
    {
        private readonly string? _name;
        private readonly long _startTs;

        internal UiEventScope(string name, long startTs)
        {
            _name = name;
            _startTs = startTs;
        }

        public void Dispose()
        {
            if (_name != null) PerfProbe.EndUiEvent(_name, _startTs);
        }
    }

    private static void EndUiEvent(string name, long startTs)
    {
        if (!_running) return;
        var now = Stopwatch.GetTimestamp();
        var ms = (now - startTs) * MsPerTick;
        Record("ui/" + name, ms);
        if (ms > UiSlowMs) EnqueueEvent("slow", "ui/" + name, ms, "handler");
        if (Environment.CurrentManagedThreadId == _uiThreadId)
        {
            TouchFrameCapture();
            PendingFrame[name] = new PendingInput { EntryTs = startTs, HandlerMs = ms };
        }
    }

    private static void FlushPendingInputToFrame(long nowTs)
    {
        if (PendingFrame.Count == 0) return;
        foreach (var kv in PendingFrame)
        {
            var total = (nowTs - kv.Value.EntryTs) * MsPerTick;
            Record("input_frame/" + kv.Key, total);
            if (total > InputToFrameSlowMs)
                EnqueueEvent("slow", "input_frame/" + kv.Key, total,
                    "handler=" + kv.Value.HandlerMs.ToString("F2", CultureInfo.InvariantCulture));
        }
        PendingFrame.Clear();
    }

    // ============================================================ mpv / 自定义计时

    /// <summary>mpv 同步调用进入时取时间戳；未启用返回 0(零开销)。</summary>
    public static long BeginMpvCall() => _running ? Stopwatch.GetTimestamp() : 0;

    /// <summary>
    /// mpv 同步调用返回时计时：总是记 mpv/&lt;op&gt;；若调用发生在 UI 线程，另记 mpv_ui/&lt;op&gt;
    /// 并在 &gt;8.3ms 时写慢事件，直接暴露 UI 线程阻塞。
    /// </summary>
    public static void EndMpvCall(string op, long startTs)
    {
        if (startTs == 0 || !_running || string.IsNullOrEmpty(op)) return;
        var ms = (Stopwatch.GetTimestamp() - startTs) * MsPerTick;
        var isUi = Environment.CurrentManagedThreadId == _uiThreadId;
        Record("mpv/" + op, ms);
        if (isUi)
        {
            Record("mpv_ui/" + op, ms);
            if (ms > MpvUiSlowMs) EnqueueEvent("slow", "mpv_ui/" + op, ms, "thread=ui");
        }
        else if (ms > MpvBgSlowMs)
        {
            EnqueueEvent("slow", "mpv/" + op, ms, "thread=bg");
        }
    }

    /// <summary>通用计时开始(预览渲染/贴图等)；未启用返回 0。</summary>
    public static long BeginTimed() => _running ? Stopwatch.GetTimestamp() : 0;

    /// <summary>通用计时结束：记 &lt;series&gt;(+@场景)，超过 slowThresholdMs 写慢事件。</summary>
    public static void EndTimed(string series, long startTs, double slowThresholdMs = 16.7, string detail = "")
    {
        if (startTs == 0 || !_running || string.IsNullOrEmpty(series)) return;
        var ms = (Stopwatch.GetTimestamp() - startTs) * MsPerTick;
        Record(series, ms);
        if (ms > slowThresholdMs) EnqueueEvent("slow", series, ms, detail);
    }

    /// <summary>直接记一个已算好的毫秒值；超过 slowThresholdMs 写慢事件。</summary>
    public static void RecordValue(string series, double ms, double slowThresholdMs = double.PositiveInfinity, string detail = "")
    {
        if (!_running || string.IsNullOrEmpty(series)) return;
        // 悬停预览在 UI 线程上的贴图节奏(preview/pump*)说明此刻主界面正在连续出帧: 保持帧采样激活。
        if (Environment.CurrentManagedThreadId == _uiThreadId &&
            series.StartsWith("preview/", StringComparison.Ordinal))
            TouchFrameCapture();
        Record(series, ms);
        if (ms > slowThresholdMs) EnqueueEvent("slow", series, ms, detail);
    }

    // ============================================================ 序列采集

    private static void Record(string name, double ms)
    {
        if (!_running) return;
        PerfSeries global;
        PerfSeries? scoped = null;
        var scene = _currentScene;
        lock (SeriesGate)
        {
            if (!Series.TryGetValue((name, ""), out var g))
            {
                g = new PerfSeries(name);
                Series[(name, "")] = g;
            }
            global = g;
            if (scene.Length > 0 && !string.Equals(scene, "other", StringComparison.Ordinal))
            {
                if (!Series.TryGetValue((name, scene), out scoped))
                {
                    scoped = new PerfSeries(name + "@" + scene);
                    Series[(name, scene)] = scoped;
                }
            }
        }
        global.Record(ms);
        scoped?.Record(ms);
    }

    private static PerfSeries? GetOrAddSeries(string name, string scene, bool create)
    {
        lock (SeriesGate)
        {
            if (Series.TryGetValue((name, scene), out var s)) return s;
            if (!create) return null;
            s = new PerfSeries(name);
            Series[(name, scene)] = s;
            return s;
        }
    }

    private static void EnqueueEvent(string kind, string name, double? durationMs, string detail)
    {
        if (!_running) return;
        var ts = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var thread = Environment.CurrentManagedThreadId == _uiThreadId ? "ui" : "bg";
        var ev = new PerfEvent(ts, kind, name, durationMs, thread, _currentScene, detail ?? "");
        lock (EventGate)
        {
            if (Events.Count >= EventQueueCapacity) { _eventsDropped++; return; }
            Events.Enqueue(ev);
        }
    }

    // ============================================================ 后台写手

    private static void WriterLoop()
    {
        try { SetupSessionDirectory(); } catch { _sessionDir = ""; }
        _lastSummaryTs = Stopwatch.GetTimestamp();
        var lastDrain = _lastSummaryTs;
        while (true)
        {
            try { _writerWake?.WaitOne(250); } catch { }
            var now = Stopwatch.GetTimestamp();
            if (now - lastDrain >= MsToTicks(250) || !_running)
            {
                DrainEventsToFile();
                lastDrain = now;
            }
            if (now - _lastSummaryTs >= Freq || !_running)
            {
                WriteSummary();
                _lastSummaryTs = now;
            }
            if (!_running)
            {
                DrainEventsToFile();
                WriteSummary();
                break;
            }
        }
    }

    private static void SetupSessionDirectory()
    {
        var root = Environment.GetEnvironmentVariable(DirEnv);
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BiliDesk", "perf-probe");
        }
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var pid = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        var dir = Path.Combine(root!, stamp + "-" + pid);
        Directory.CreateDirectory(dir);
        _sessionDir = dir;
        _summaryPath = Path.Combine(dir, "summary.csv");
        _eventsPath = Path.Combine(dir, "events.csv");
    }

    private static void DrainEventsToFile()
    {
        List<PerfEvent>? batch = null;
        var dropped = 0;
        lock (EventGate)
        {
            if (Events.Count > 0)
            {
                batch = new List<PerfEvent>(Events);
                Events.Clear();
            }
            if (_eventsDropped > 0)
            {
                dropped = _eventsDropped;
                _eventsDropped = 0;
            }
        }
        if (string.IsNullOrEmpty(_eventsPath) || (batch == null && dropped == 0)) return;
        try
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            if (!File.Exists(_eventsPath))
                sb.Append("time_utc,kind,name,duration_ms,thread,scene,detail\n");
            if (dropped > 0)
                sb.Append(PerfCsv.Join(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", inv),
                    "meta", "events_dropped", dropped.ToString(inv), "", _currentScene, "queue_capacity")).Append('\n');
            if (batch != null)
                foreach (var ev in batch) sb.Append(ev.ToCsvRow()).Append('\n');
            using var fs = new FileStream(_eventsPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new UTF8Encoding(false).GetBytes(sb.ToString());
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush();
        }
        catch
        {
            _writerFailures++;
        }
    }

    private static void WriteSummary()
    {
        List<PerfSeries> all;
        lock (SeriesGate) all = Series.Values.ToList();
        var snaps = new List<PerfSeriesSnapshot>(all.Count);
        foreach (var s in all) snaps.Add(s.Snapshot());
        snaps.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

        if (!string.IsNullOrEmpty(_summaryPath))
        {
            var sb = new StringBuilder();
            sb.Append(PerfSeriesSnapshot.CsvHeader).Append('\n');
            foreach (var s in snaps) sb.Append(s.ToCsvRow()).Append('\n');
            var text = sb.ToString();
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (var fs = new FileStream(_summaryPath, FileMode.Create, FileAccess.Write, FileShare.Read))
                    using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
                    {
                        sw.Write(text);
                        sw.Flush();
                        fs.Flush();
                    }
                    break;
                }
                catch
                {
                    _writerFailures++;
                    if (attempt < 2) { try { Thread.Sleep(15); } catch { } }
                }
            }
        }

        try { DiagnosticsState.Set("性能探针", BuildCompactSummary(snaps)); } catch { }
    }

    private static string BuildCompactSummary(List<PerfSeriesSnapshot> snaps)
    {
        var sb = new StringBuilder();
        sb.Append("dir=").Append(_sessionDir.Length > 0 ? _sessionDir : "(未创建)")
          .Append(" gaps>=").Append((int)MaxPlausibleFrameMs).Append("ms=").Append(_frameGapsSkipped)
          .Append(" eventsDropped=").Append(Volatile.Read(ref _eventsDropped));
        var wanted = new[] { "dispatcher.input", "dispatcher.render", "frames.main", "frames.player", "frames.all" };
        foreach (var n in wanted)
        {
            var s = snaps.FirstOrDefault(x => string.Equals(x.Name, n, StringComparison.Ordinal));
            if (s != null && s.Count > 0) sb.Append(" | ").Append(s.ToCompact());
        }
        var ui = snaps.Where(x => x.Name.StartsWith("mpv_ui/", StringComparison.Ordinal)).Take(6).ToList();
        foreach (var s in ui) sb.Append(" | ").Append(s.ToCompact());
        if (sb.Length > 1800) sb.Length = 1800;
        return sb.ToString();
    }
}
