using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using BiliDesk.Helpers;
using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice;
using AlphaMode = Vortice.DCommon.AlphaMode;
using D2DInterpolation = Vortice.Direct2D1.InterpolationMode;

namespace BiliDesk.Services.Overlay;

/// <summary>"供渲染线程读取的时钟快照 + 版本号(每次 UpdateClock 递增, 用于暂停时判断是否要重画冻结帧)。</summary>
internal sealed class DanmakuGpuClockBox
{
    public readonly DanmakuGpuClockState State;
    public readonly long Version;
    public DanmakuGpuClockBox(DanmakuGpuClockState state, long version) { State = state; Version = version; }
}

/// <summary>UI 线程与渲染线程共享的状态。Scene/Clock/Stats 都是整体替换的不可变引用(volatile 读写)。</summary>
internal sealed class DanmakuGpuShared
{
    public volatile DanmakuGpuScene? Scene;
    public volatile DanmakuGpuClockBox? Clock;
    public volatile DanmakuGpuStats Stats = DanmakuGpuStats.Empty;
    public volatile bool Visible;
    public volatile bool Stop;
    public volatile bool Failed;
    public IntPtr Hwnd;
    public volatile bool ProbeRequested;
    public volatile string ProbeResult = "";
    public volatile string AdapterName = "";
}

/// <summary>
/// GPU 弹幕覆盖层的渲染引擎(独占一个后台线程):
///   D3D11(硬件) + Direct2D + DirectWrite 把每条弹幕烘焙成带 alpha 的位图;
///   每个显示刷新只做: 读时钟快照 → 用真实经过时间重算每条弹幕的 x/透明度 → 在透明 swapchain 上贴图 → Present(1)。
///   Present 由显示器 VSync 节流(165Hz 屏即 165 次/秒), 与 mpv 视频帧率无关。
/// 线程模型: D3D/D2D/swapchain 只在本线程创建和使用; UI 线程只通过 DanmakuGpuShared 发布快照、
/// 并接收 AttachSwapChain 回调把 swapchain 设为 DirectComposition visual 的内容。
/// </summary>
internal sealed class DanmakuGpuRenderer
{
    private const int MaxBakesPerFrame = 8;
    private const int MaxBitmapWidth = 8192;
    private const int MaxBitmapHeight = 2048;

    private sealed class BakedEntry
    {
        public ID2D1Bitmap1 Bitmap = null!;
        public int PixelWidth;
        public int PixelHeight;
        public double EndSeconds;
        public float LogicalWidth;
        public ulong Signature;
    }

    private sealed class PreparedText : IDisposable
    {
        public readonly List<(IDWriteTextLayout Layout, DanmakuGpuRun Run, float Width, float Height)> Items = new(4);
        public float TotalWidth;
        public float MaxHeight;
        public void Dispose()
        {
            for (var i = 0; i < Items.Count; i++) { try { Items[i].Layout.Dispose(); } catch { } }
            Items.Clear();
        }
    }

    private readonly DanmakuGpuShared _shared;
    private readonly AutoResetEvent _wake;
    private readonly Action<IDXGISwapChain1> _attachSwapChain;
    private readonly Action<string> _failed;
    private readonly int _initialWidth;
    private readonly int _initialHeight;

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIFactory2? _factory;
    private IDXGISwapChain1? _swapChain;
    private IDXGISwapChain2? _swapChain2;
    private IntPtr _frameWaitHandle;
    private ID2D1Factory1? _d2dFactory;
    private ID2D1Device? _d2dDevice;
    private ID2D1DeviceContext? _dc;
    private IDWriteFactory? _dwrite;
    // Flip 模型的当前后备缓冲索引每帧轮转(GetBuffer(0) 不总是可写缓冲):
    // 为两个缓冲各缓存一个 D2D 目标, 每帧按 IDXGISwapChain3.CurrentBackBufferIndex 选择。
    private readonly ID2D1Bitmap1?[] _backBuffers = new ID2D1Bitmap1?[2];
    private int _currentBufferIndex;
    private bool _canQueryBufferIndex;
    private int _swapWidth;
    private int _swapHeight;
    private bool _disposed;

    private IDWriteTextFormat? _fmtNormal;
    private IDWriteTextFormat? _fmtSemiBold;
    private string _fmtFamily = "";
    private float _fmtSize = -1f;
    private string _stage = "init";

    private readonly Dictionary<int, BakedEntry> _baked = new();
    private DanmakuGpuScene? _bakedScene;

    private bool _hadContent;
    private bool _forceClear;
    private bool _forceRedraw = true;

    // 统计(每秒发布一次)
    private long _statsWindowStartTs;
    private long _statFrames;
    private long _statContentFrames;
    private double _statDrawMsSum;
    private double _statPresentMsSum;
    private long _statBakedTotal;
    private int _statLastActive;
    private string _statLastResult = "";

    public DanmakuGpuRenderer(DanmakuGpuShared shared, AutoResetEvent wake, int initialWidth, int initialHeight,
        Action<IDXGISwapChain1> attachSwapChain, Action<string> failed)
    {
        _shared = shared;
        _wake = wake;
        _initialWidth = Math.Max(1, initialWidth);
        _initialHeight = Math.Max(1, initialHeight);
        _attachSwapChain = attachSwapChain;
        _failed = failed;
    }

    public void Run()
    {
        try
        {
            InitializeDevice();
            var w = _shared.Scene?.PixelWidth ?? 0;
            var h = _shared.Scene?.PixelHeight ?? 0;
            if (w <= 0 || h <= 0) { w = _initialWidth; h = _initialHeight; }
            CreateSwapChain(w, h);
            RunLoop();
        }
        catch (Exception ex)
        {
            _shared.Failed = true;
            try { _failed("gpu:" + _stage + ":" + ex.GetType().Name + ":0x" + ex.HResult.ToString("X8")); } catch { }
        }
        finally
        {
            try { DisposeGpuResources(); } catch { }
        }
    }

    private static string Describe(Exception ex)
        => "gpu:" + ex.GetType().Name + ":0x" + ex.HResult.ToString("X8");

    // ------------------------------------------------------------ 初始化

    private void InitializeDevice()
    {
        _stage = "d3d11-create";
        var levels = new[] { Vortice.Direct3D.FeatureLevel.Level_11_1, Vortice.Direct3D.FeatureLevel.Level_11_0 };
        var picked = PickAdapter(out var pickedName);
        Result hr;
        try
        {
            // 显式指定适配器时 DriverType 必须是 Unknown(D3D11CreateDevice 的约定), 否则 E_INVALIDARG。
            hr = picked != null
                ? D3D11.D3D11CreateDevice(picked, DriverType.Unknown, DeviceCreationFlags.BgraSupport, levels,
                    out _device, out Vortice.Direct3D.FeatureLevel _, out _context)
                : D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels,
                    out _device, out Vortice.Direct3D.FeatureLevel _, out _context);
        }
        finally
        {
            try { picked?.Dispose(); } catch { }
        }
        hr.CheckError();
        using var dxgiDevice = _device!.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        try { _shared.AdapterName = adapter.Description.Description ?? pickedName; }
        catch { _shared.AdapterName = pickedName; }
        _factory = adapter.GetParent<IDXGIFactory2>();
        _stage = "d2d-factory";
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(Vortice.Direct2D1.FactoryType.SingleThreaded);
        _stage = "d2d-device";
        _d2dDevice = _d2dFactory.CreateDevice(dxgiDevice);
        _dc = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
        _stage = "dwrite";
        _dwrite = DWrite.DWriteCreateFactory<IDWriteFactory>(Vortice.DirectWrite.FactoryType.Shared);
    }

    /// <summary>
    /// 选择渲染适配器: 默认用系统默认适配器(内屏 = Intel 核显, 与 DWM 同适配器, Present 无跨适配器拷贝;
    /// 实测 NVIDIA 默认覆盖层 Present ~7.3ms/128-148fps, Intel 4.2-4.8ms/155-162fps, 同时 mpv 被默认优选到 RTX 5060);
    /// 环境变量 BILIDESK_DANMAKU_GPU_ADAPTER=default 同默认; 其他非空值按适配器名子串匹配(例如 NVIDIA)。
    /// 返回 null 表示用系统默认适配器。
    /// </summary>
    private static IDXGIAdapter1? PickAdapter(out string pickedName)
    {
        pickedName = "";
        var want = (Environment.GetEnvironmentVariable("BILIDESK_DANMAKU_GPU_ADAPTER") ?? "").Trim();
        if (want.Length == 0 || string.Equals(want, "default", StringComparison.OrdinalIgnoreCase)) return null;
        IDXGIAdapter1? picked = null;
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint i = 0; ; i++)
            {
                var ehr = factory.EnumAdapters1(i, out var candidate);
                if (ehr.Failure) break;
                string name;
                uint vendor;
                try
                {
                    var d = candidate.Description1;
                    name = d.Description ?? "";
                    vendor = d.VendorId;
                }
                catch
                {
                    candidate.Dispose();
                    continue;
                }
                // 0x1414 = Microsoft Basic Render Driver(WARP), 不作为硬件渲染设备。
                var eligible = vendor != 0x1414;
                var match = eligible && name.Contains(want, StringComparison.OrdinalIgnoreCase);
                if (match && picked == null)
                {
                    picked = candidate;
                    pickedName = name;
                    continue;
                }
                candidate.Dispose();
            }
        }
        catch { }
        return picked;
    }

    private void CreateSwapChain(int width, int height)
    {
        _stage = "swapchain";
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        ReleaseSwapChain();
        var desc = new SwapChainDescription1((uint)width, (uint)height, Format.B8G8R8A8_UNorm,
            stereo: false, Usage.RenderTargetOutput, bufferCount: 2, Scaling.Stretch,
            SwapEffect.FlipSequential, Vortice.DXGI.AlphaMode.Premultiplied,
            SwapChainFlags.None);
        desc.SampleDescription = new SampleDescription(1, 0);
        try
        {
            _swapChain = _factory!.CreateSwapChainForComposition(_device!, desc, null);
        }
        catch
        {
            desc.SwapEffect = SwapEffect.FlipDiscard;
            _swapChain = _factory!.CreateSwapChainForComposition(_device!, desc, null);
        }
        if (_swapChain == null) throw new InvalidOperationException("CreateSwapChainForComposition failed");
        _stage = "swapchain-qi2";
        try
        {
            _swapChain2 = _swapChain.QueryInterface<IDXGISwapChain2>();
            _swapChain2.MaximumFrameLatency = 1;
            _frameWaitHandle = IntPtr.Zero;
        }
        catch { _frameWaitHandle = IntPtr.Zero; }
        _swapWidth = width;
        _swapHeight = height;
        _stage = "swapchain-backbuffer";
        _currentBufferIndex = QueryCurrentBufferIndex(0);
        EnsureBackBufferTarget(_currentBufferIndex);
        _hadContent = false;
        _forceClear = true;
        _forceRedraw = true;
        // 交给 UI 线程挂到 DirectComposition visual 上(初次/重建都需要)。
        _attachSwapChain(_swapChain);
    }

    private ID2D1Bitmap1? EnsureBackBufferTarget(int index)
    {
        if (_dc == null || _swapChain == null) return null;
        if (index < 0 || index >= _backBuffers.Length) index = 0;
        if (_backBuffers[index] != null) return _backBuffers[index];
        _dc.Target = null;
        var props = new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
            96f, 96f, BitmapOptions.Target | BitmapOptions.CannotDraw);
        _stage = "backbuffer-getbuffer";
        using var surface = _swapChain.GetBuffer<IDXGISurface>((uint)index);
        _stage = "backbuffer-createbitmap";
        _backBuffers[index] = _dc.CreateBitmapFromDxgiSurface(surface, props);
        return _backBuffers[index];
    }

    private void DisposeBackBufferTargets()
    {
        for (var i = 0; i < _backBuffers.Length; i++)
        {
            try { _backBuffers[i]?.Dispose(); } catch { }
            _backBuffers[i] = null;
        }
    }

    private int QueryCurrentBufferIndex(int fallback)
    {
        try
        {
            using var sc3 = _swapChain!.QueryInterface<IDXGISwapChain3>();
            var idx = (int)sc3.CurrentBackBufferIndex;
            if (idx >= 0 && idx < _backBuffers.Length) { _canQueryBufferIndex = true; return idx; }
        }
        catch { _canQueryBufferIndex = false; }
        return fallback;
    }

    private void ResizeSwapChain(int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (_dc != null) _dc.Target = null;
        DisposeBackBufferTargets();
        try
        {
            var hr = _swapChain!.ResizeBuffers(0, (uint)width, (uint)height, Format.Unknown, SwapChainFlags.None);
            hr.CheckError();
            _swapWidth = width;
            _swapHeight = height;
            try
            {
                _swapChain2 ??= _swapChain.QueryInterface<IDXGISwapChain2>();
                _swapChain2.MaximumFrameLatency = 1;
                _frameWaitHandle = IntPtr.Zero;
            }
            catch { _frameWaitHandle = IntPtr.Zero; }
            _currentBufferIndex = 0;
            _currentBufferIndex = QueryCurrentBufferIndex(0);
            EnsureBackBufferTarget(_currentBufferIndex);
            _hadContent = false;
            _forceClear = true;
            _forceRedraw = true;
        }
        catch
        {
            CreateSwapChain(width, height);
        }
    }

    // ------------------------------------------------------------ 主循环

    private void RunLoop()
    {
        long frozenKey = -1;
        while (!_shared.Stop)
        {
            var scene = _shared.Scene;
            var clockBox = _shared.Clock;
            var visible = _shared.Visible && _shared.Hwnd != IntPtr.Zero && IsWindowVisible(_shared.Hwnd);
            if (!visible || scene == null || scene.PixelWidth <= 0 || scene.PixelHeight <= 0
                || scene.CanvasWidth <= 0 || scene.CanvasHeight <= 0)
            {
                PublishStatsIfDue(0, false);
                _wake.WaitOne(16);
                continue;
            }

            if (scene.PixelWidth != _swapWidth || scene.PixelHeight != _swapHeight)
            {
                ResizeSwapChain(scene.PixelWidth, scene.PixelHeight);
                frozenKey = -1;
            }

            var clock = clockBox?.State ?? DanmakuGpuClockState.Frozen(0);
            var now = clock.MediaSecondsAt(Stopwatch.GetTimestamp());
            var schedule = scene.Schedule;
            var entries = schedule.Entries;

            // 暂停/冻结: 几何/时钟快照都没变时不再重画, 等唤醒事件(恢复/seek/设置变化)。
            if (!clock.Running && !_forceRedraw)
            {
                var key = scene.Version * 31 + (clockBox?.Version ?? -1);
                if (key == frozenKey)
                {
                    PublishStatsIfDue(0, false);
                    _wake.WaitOne(100);
                    continue;
                }
                frozenKey = key;
            }
            _forceRedraw = false;

            var idx = schedule.LastStartedIndex(now);
            var hasActive = false;
            for (var i = idx; i >= 0 && now - entries[i].StartSeconds <= schedule.MaxDurationSeconds; i--)
            {
                var e = entries[i];
                if (DanmakuGpuAnimation.IsVisibleAt(e, now)
                    && DanmakuGpuAnimation.OpacityAt(e, now, schedule.Options.Opacity) > 0.003)
                { hasActive = true; break; }
            }

            PruneBaked(scene, now);
            if (hasActive) BakeNeeded(scene, now, clock);

            if (!hasActive)
            {
                if (_hadContent || _forceClear)
                {
                    WaitForFrameLatency();
                    PresentFrame(scene, now, clearOnly: true);
                    _hadContent = false;
                    _forceClear = false;
                }
                PublishStatsIfDue(0, false);
                if (!clock.Running) { _wake.WaitOne(100); continue; }
                var nextStart = idx + 1 < entries.Count ? entries[idx + 1].StartSeconds : double.PositiveInfinity;
                double waitMs = double.IsInfinity(nextStart) ? 20.0
                    : Math.Clamp((nextStart - now) / Math.Max(0.05, clock.Rate) * 1000.0, 0.5, 20.0);
                if (waitMs < 1.0) waitMs = 1.0;
                _wake.WaitOne((int)Math.Ceiling(waitMs));
                continue;
            }

            frozenKey = -1;
            WaitForFrameLatency();
            PresentFrame(scene, now, clearOnly: false);
            _hadContent = true;
        }
    }

    private void WaitForFrameLatency()
    {
        if (_frameWaitHandle != IntPtr.Zero) WaitForSingleObject(_frameWaitHandle, 10);
    }

    // ------------------------------------------------------------ 烘焙

    private void PruneBaked(DanmakuGpuScene scene, double now)
    {
        if (!ReferenceEquals(_bakedScene, scene))
        {
            _bakedScene = scene;
            if (_baked.Count > 0)
            {
                // 场景重建(改外观/发送/过滤)时, 外观和几何都没变的条目(按 Id 对齐, 签名含宽度/字号/效果/runs/DPI)
                // 复用已烘焙位图: 拖动不透明度滑杆或追加弹幕时, 在飞弹幕不会闪没也不会全部重烘焙。
                var entries = scene.Schedule.Entries;
                Dictionary<int, BakedEntry>? keep = null;
                foreach (var kv in _baked)
                {
                    var id = kv.Key;
                    var old = kv.Value;
                    if (id >= 0 && id < entries.Count && entries[id].Id == id && ComputeSignature(entries[id], scene) == old.Signature)
                    {
                        old.EndSeconds = entries[id].EndSeconds;
                        (keep ??= new Dictionary<int, BakedEntry>(_baked.Count))[id] = old;
                    }
                    else
                    {
                        try { old.Bitmap.Dispose(); } catch { }
                    }
                }
                _baked.Clear();
                if (keep != null) foreach (var kv in keep) _baked[kv.Key] = kv.Value;
            }
        }
        if (_baked.Count == 0) return;
        List<int>? remove = null;
        foreach (var kv in _baked)
        {
            if (now - kv.Value.EndSeconds > 2.0) (remove ??= new List<int>()).Add(kv.Key);
        }
        if (remove == null) return;
        foreach (var id in remove)
        {
            try { _baked[id].Bitmap.Dispose(); } catch { }
            _baked.Remove(id);
        }
    }

    private void ClearBaked()
    {
        foreach (var kv in _baked)
        {
            try { kv.Value.Bitmap.Dispose(); } catch { }
        }
        _baked.Clear();
    }

    private ulong ComputeSignature(DanmakuGpuEntry e, DanmakuGpuScene scene)
    {
        var opt = scene.Schedule.Options;
        var h = new HashCode();
        h.Add(e.Width); h.Add(e.LaneHeight); h.Add(DanmakuGpuFont.ResolveFamilyName(string.IsNullOrEmpty(scene.FontFamily) ? null : scene.FontFamily));
        h.Add(opt.FontSize); h.Add((int)DanmakuTextEffects.Normalize(opt.Effect)); h.Add(opt.Pill);
        h.Add(_swapWidth); h.Add(_swapHeight); h.Add(scene.CanvasWidth); h.Add(scene.CanvasHeight);
        h.Add(e.IsMine);
        var runs = e.Runs;
        for (var i = 0; i < runs.Count; i++)
        {
            var r = runs[i];
            h.Add(r.Text); h.Add(r.Rgb); h.Add(r.SemiBold); h.Add(r.Underline);
        }
        return (ulong)h.ToHashCode();
    }

    private void BakeNeeded(DanmakuGpuScene scene, double now, DanmakuGpuClockState clock)
    {
        var schedule = scene.Schedule;
        var entries = schedule.Entries;
        var budget = MaxBakesPerFrame;
        var idx = schedule.LastStartedIndex(now);
        // 当前在屏的条目(漏烘焙的立刻补)
        for (var i = idx; i >= 0 && budget > 0; i--)
        {
            var e = entries[i];
            if (now - e.StartSeconds > schedule.MaxDurationSeconds) break;
            if (!DanmakuGpuAnimation.IsVisibleAt(e, now)) continue;
            if (_baked.ContainsKey(e.Id)) continue;
            if (BakeEntry(e, scene) != null) budget--;
        }
        // 预烘焙: 未来 0.4 秒内将上屏的条目提前准备, 避免入场第一帧才烘焙造成抖动
        var lookahead = 0.4 * Math.Max(0.1, clock.Rate);
        for (var i = idx + 1; i < entries.Count && budget > 0; i++)
        {
            var e = entries[i];
            if (e.StartSeconds > now + lookahead) break;
            if (_baked.ContainsKey(e.Id)) continue;
            if (BakeEntry(e, scene) != null) budget--;
        }
    }

    private BakedEntry? BakeEntry(DanmakuGpuEntry e, DanmakuGpuScene scene)
    {
        if (_dc == null || _dwrite == null) return null;
        if (e.Width <= 0 || e.LaneHeight <= 0 || e.Runs.Count == 0) return null;
        var opt = scene.Schedule.Options;
        var dpiX = (float)(_swapWidth / scene.CanvasWidth);
        var dpiY = (float)(_swapHeight / scene.CanvasHeight);
        // 先用 DirectWrite 真实排版出各段宽度: 排轨宽度来自 WPF 快测(近似), 位图宽度取
        // max(元素宽, 实际文本宽 + 两侧内边距 + 1) 保证任何字体回退/半粗差都不会截掉字尾。
        using var prepared = PrepareLayouts(e, scene);
        if (prepared.Items.Count == 0) return null;
        var padX = (float)(opt.Pill ? DanmakuGpuSchedule.PillPaddingX : DanmakuGpuSchedule.PlainPaddingX);
        var logicalWidth = Math.Max((float)e.Width, prepared.TotalWidth + padX * 2f + 1f);
        var pw = Math.Max(1, (int)Math.Ceiling(logicalWidth * dpiX - 1e-4));
        var ph = Math.Max(1, (int)Math.Ceiling(e.LaneHeight * dpiY - 1e-4));
        if (pw > MaxBitmapWidth || ph > MaxBitmapHeight) return null;
        var bDpiX = 96f * pw / logicalWidth;
        var bDpiY = 96f * ph / (float)e.LaneHeight;
        var props = new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
            bDpiX, bDpiY, BitmapOptions.Target);
        var bitmap = _dc.CreateBitmap(new SizeI(pw, ph), props);
        var ok = false;
        try
        {
            _dc.Target = bitmap;
            _dc.SetDpi(bDpiX, bDpiY);
            _dc.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
            _dc.BeginDraw();
            _dc.Clear(new Color4(0f, 0f, 0f, 0f));
            DrawEntryContent(e, scene, prepared, logicalWidth);
            var hr = _dc.EndDraw();
            _dc.Target = null;
            hr.CheckError();
            ok = true;
        }
        finally
        {
            if (!ok)
            {
                try { _dc.Target = null; } catch { }
                try { bitmap.Dispose(); } catch { }
            }
        }
        _statBakedTotal++;
        var baked = new BakedEntry
        {
            Bitmap = bitmap, PixelWidth = pw, PixelHeight = ph, EndSeconds = e.EndSeconds,
            LogicalWidth = logicalWidth, Signature = ComputeSignature(e, scene),
        };
        _baked[e.Id] = baked;
        return baked;
    }

    private PreparedText PrepareLayouts(DanmakuGpuEntry e, DanmakuGpuScene scene)
    {
        var opt = scene.Schedule.Options;
        var fontSize = (float)(opt.FontSize > 0 ? opt.FontSize : 24.0);
        var family = DanmakuGpuFont.ResolveFamilyName(string.IsNullOrEmpty(scene.FontFamily) ? null : scene.FontFamily);
        EnsureFormats(family, fontSize);
        var prepared = new PreparedText();
        try
        {
            var runs = e.Runs;
            for (var i = 0; i < runs.Count; i++)
            {
                var run = runs[i];
                if (run.Text.Length == 0) continue;
                var fmt = run.SemiBold ? _fmtSemiBold! : _fmtNormal!;
                var layout = _dwrite!.CreateTextLayout(run.Text, fmt, 1_000_000f, 100_000f);
                if (run.Underline) layout.SetUnderline(true, new TextRange(0, (uint)run.Text.Length));
                var m = layout.Metrics;
                var w = Math.Max(0f, m.WidthIncludingTrailingWhitespace);
                var h = Math.Max(0f, m.Height);
                prepared.Items.Add((layout, run, w, h));
                prepared.TotalWidth += w;
                if (h > prepared.MaxHeight) prepared.MaxHeight = h;
            }
        }
        catch
        {
            prepared.Dispose();
            throw;
        }
        return prepared;
    }

    private void EnsureFormats(string family, float fontSize)
    {
        if (_fmtNormal != null && _fmtSemiBold != null
            && string.Equals(_fmtFamily, family, StringComparison.Ordinal) && Math.Abs(_fmtSize - fontSize) < 0.01f)
            return;
        try { _fmtNormal?.Dispose(); } catch { }
        try { _fmtSemiBold?.Dispose(); } catch { }
        _fmtNormal = CreateFormat(family, FontWeight.Normal, fontSize);
        _fmtSemiBold = CreateFormat(family, FontWeight.SemiBold, fontSize);
        _fmtFamily = family;
        _fmtSize = fontSize;
    }

    private IDWriteTextFormat CreateFormat(string family, FontWeight weight, float fontSize)
    {
        using var fontCollection = _dwrite!.GetSystemFontCollection(false);
        var fmt = _dwrite.CreateTextFormat(family, fontCollection, weight, FontStyle.Normal, FontStretch.Normal, fontSize, "zh-CN");
        fmt.WordWrapping = WordWrapping.NoWrap;
        fmt.TextAlignment = TextAlignment.Leading;
        fmt.ParagraphAlignment = ParagraphAlignment.Near;
        return fmt;
    }

    private static Color4 BrushColor(uint rgb, float alpha = 1f)
        => new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, alpha);

    /// <summary>把一条弹幕(底衬 + 描边/投影 + 分段着色 + 下划线)画进位图目标(DIP 坐标 = logicalWidth × e.LaneHeight)。</summary>
    private void DrawEntryContent(DanmakuGpuEntry e, DanmakuGpuScene scene, PreparedText prepared, float logicalWidth)
    {
        var opt = scene.Schedule.Options;
        var width = logicalWidth;
        var laneH = (float)e.LaneHeight;
        var fontSize = (float)opt.FontSize;
        var effect = DanmakuTextEffects.Normalize(opt.Effect);

        // ---- 胶囊底衬 / 自己的弹幕徽标描边底衬 ----
        if (e.IsMine || opt.Pill)
        {
            if (opt.Pill)
            {
                var radius = laneH / 2f;
                var rr = new RoundedRectangle { Rect = new RawRectF(0f, 0f, width, laneH), RadiusX = radius, RadiusY = radius };
                using var fill = _dc!.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0x8C / 255f), null);
                _dc.FillRoundedRectangle(rr, fill);
            }
            if (e.IsMine)
            {
                var radius = opt.Pill ? laneH / 2f : Math.Min(6f, laneH / 2f);
                const float border = 1.2f;
                var rr = new RoundedRectangle
                {
                    Rect = new RawRectF(border / 2f, border / 2f, Math.Max(border, width - border / 2f), Math.Max(border, laneH - border / 2f)),
                    RadiusX = radius, RadiusY = radius,
                };
                using var fill = _dc!.CreateSolidColorBrush(new Color4(0x1A / 255f, 0x14 / 255f, 0f, 0xC0 / 255f), null);
                _dc.FillRoundedRectangle(rr, fill);
                using var stroke = _dc.CreateSolidColorBrush(new Color4(0xFF / 255f, 0xC5 / 255f, 0x3D / 255f, 1f), null);
                _dc.DrawRoundedRectangle(rr, stroke, border);
            }
        }

        // ---- 文本分段绘制(排版已在 PrepareLayouts 里完成; 中心仍对齐排轨元素宽, 位图右侧留足余量) ----
        var items = prepared.Items;
        if (items.Count == 0) return;
        const float margin = 1.0f;
        var x = Math.Max(margin, ((float)e.Width - prepared.TotalWidth) / 2f);
        var y = Math.Max(margin, (laneH - prepared.MaxHeight) / 2f);
        var outlineT = effect is DanmakuTextEffect.HeavyInk or DanmakuTextEffect.Outline
            ? (float)DanmakuTextEffects.OutlineThickness(effect, opt.FontSize) : 0f;
        var shadowOffset = effect == DanmakuTextEffect.Shadow45
            ? (float)DanmakuTextEffects.ShadowOffset(effect, opt.FontSize) : 0f;
        ID2D1SolidColorBrush? outlineBrush = null;
        ID2D1SolidColorBrush? shadowBrush = null;
        try
        {
            if (outlineT > 0f)
                outlineBrush = _dc!.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 1f), null);
            if (shadowOffset > 0f)
                shadowBrush = _dc!.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 180f / 255f), null);
            // 描边近似: 围绕原点按圆周多次偏移绘制深色文字(12 方向, 烘焙一次, 后续每帧只贴图)。
            // 真正的几何轮廓描边(GetGlyphRunOutline)留作后续优化; 这里保证与 WPF 重墨/描边档相同的
            // 粗细与观感层级, 且单条只付出一次烘焙成本。
            var cursorX = x;
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (shadowBrush != null)
                    _dc!.DrawTextLayout(new System.Numerics.Vector2(cursorX + shadowOffset, y + shadowOffset), item.Layout, shadowBrush);
                if (outlineBrush != null && outlineT > 0f)
                {
                    const int dirs = 12;
                    for (var d = 0; d < dirs; d++)
                    {
                        var ang = d * (MathF.PI * 2f / dirs);
                        _dc!.DrawTextLayout(new System.Numerics.Vector2(cursorX + MathF.Cos(ang) * outlineT, y + MathF.Sin(ang) * outlineT), item.Layout, outlineBrush);
                    }
                }
                using var mainBrush = _dc!.CreateSolidColorBrush(BrushColor(item.Run.Rgb), null);
                _dc.DrawTextLayout(new System.Numerics.Vector2(cursorX, y), item.Layout, mainBrush);
                cursorX += item.Width;
            }
        }
        finally
        {
            try { outlineBrush?.Dispose(); } catch { }
            try { shadowBrush?.Dispose(); } catch { }
        }
    }


    // ------------------------------------------------------------ 呈现

    private void PresentFrame(DanmakuGpuScene scene, double now, bool clearOnly)
    {
        if (_dc == null || _swapChain == null) return;
        _currentBufferIndex = QueryCurrentBufferIndex(_currentBufferIndex);
        var backBuffer = EnsureBackBufferTarget(_currentBufferIndex);
        if (backBuffer == null) throw new InvalidOperationException("no backbuffer target");
        var dpiX = _swapWidth > 0 && scene.CanvasWidth > 0 ? (float)(_swapWidth / scene.CanvasWidth) : 1f;
        var dpiY = _swapHeight > 0 && scene.CanvasHeight > 0 ? (float)(_swapHeight / scene.CanvasHeight) : 1f;
        var sw = Stopwatch.StartNew();
        var drawn = 0;
        try
        {
            // 注意: dpiX/dpiY 这里是"物理像素/DIP"的倍率(如 150% 缩放 = 1.5), 而 ID2D1RenderTarget.SetDpi 的单位是 DPI(96 = 100%)。
            // 漏乘 96 会把所有 DIP 内容缩成 1/96(只有 Clear 清屏生效) —— 这是"Present 165fps 但画面几乎全透明"的根因。
            _dc.SetDpi(dpiX * 96f, dpiY * 96f);
            _dc.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
            _dc.Target = backBuffer;
            _dc.BeginDraw();
            _dc.Clear(new Color4(0f, 0f, 0f, 0f));
            if (!clearOnly)
            {
                var schedule = scene.Schedule;
                var entries = schedule.Entries;
                var baseOpacity = schedule.Options.Opacity;
                var idx = schedule.LastStartedIndex(now);
                var first = idx;
                while (first > 0 && now - entries[first - 1].StartSeconds <= schedule.MaxDurationSeconds) first--;
                for (var i = first; i <= idx; i++)
                {
                    var e = entries[i];
                    if (!DanmakuGpuAnimation.IsVisibleAt(e, now)) continue;
                    if (!_baked.TryGetValue(e.Id, out var baked)) continue;
                    var opacity = DanmakuGpuAnimation.OpacityAt(e, now, baseOpacity);
                    if (opacity <= 0.003) continue;
                    var x = DanmakuGpuAnimation.XAt(e, now);
                    var left = MathF.Round((float)(x * dpiX)) / dpiX;
                    var top = MathF.Round((float)(e.Y * dpiY)) / dpiY;
                    // 位图按其 DPI 对应的逻辑尺寸(Width × LaneHeight)绘制; 用平移变换贴到 (left, top)。",
                    _dc.Transform = System.Numerics.Matrix3x2.CreateTranslation(left, top);
                    _dc.DrawBitmap(baked.Bitmap, (float)opacity, D2DInterpolation.Linear);
                    drawn++;
                }
                _dc.Transform = System.Numerics.Matrix3x2.Identity;
            }
            var end = _dc.EndDraw();
            _dc.Target = null;
            end.CheckError();
        }
        catch
        {
            try { _dc.Target = null; } catch { }
            throw;
        }
        if (_shared.ProbeRequested)
        {
            _shared.ProbeRequested = false;
            RunAlphaProbe();
        }
        var drawMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        var present = _swapChain.Present(1, PresentFlags.None);
        var presentMs = sw.Elapsed.TotalMilliseconds;
        if (present.Failure)
            throw new InvalidOperationException("present failed:0x" + present.Code.ToString("X8"));
        if (!_canQueryBufferIndex) _currentBufferIndex = (_currentBufferIndex + 1) % _backBuffers.Length;

        _statFrames++;
        if (drawn > 0) _statContentFrames++;
        _statDrawMsSum += drawMs;
        _statPresentMsSum += presentMs;
        _statLastActive = drawn;
        _statLastResult = present.Success ? "ok" : "0x" + present.Code.ToString("X8");
        PublishStatsIfDue(drawn, true);
    }

    /// <summary>诊断: 回读两个 swapchain 缓冲到 staging, 统计非零 alpha 像素数与最大 alpha(定位透明内容/缓冲索引)。</summary>
    private void RunAlphaProbe()
    {
        try
        {
            var sb = new System.Text.StringBuilder();
            var sd = new Texture2DDescription
            {
                Width = (uint)_swapWidth, Height = (uint)_swapHeight, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging, BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read, MiscFlags = ResourceOptionFlags.None,
            };
            for (uint bi = 0; bi < (uint)_backBuffers.Length; bi++)
            {
                using var back = _swapChain!.GetBuffer<ID3D11Texture2D>(bi);
                using var staging = _device!.CreateTexture2D(sd);
                _context!.CopyResource(staging, back);
                var mapped = _context.Map(staging, 0, Vortice.Direct3D11.MapMode.Read);
                try
                {
                    long alphaPixels = 0, redPixels = 0;
                    var maxAlpha = 0;
                    var w = _swapWidth;
                    var h = _swapHeight;
                    var row = new byte[w * 4];
                    for (var y = 0; y < h; y += 3)
                    {
                        Marshal.Copy(new IntPtr(mapped.DataPointer + (long)y * mapped.RowPitch), row, 0, row.Length);
                        for (var x = 0; x < w; x += 2)
                        {
                            var bIdx = x * 4;
                            var a = row[bIdx + 3];
                            if (a > 0) alphaPixels++;
                            if (a > maxAlpha) maxAlpha = a;
                            if (row[bIdx + 2] > 120 && a > 60) redPixels++;
                        }
                    }
                    sb.Append($"[buf{bi}: alphaSampled={alphaPixels} red={redPixels} maxA={maxAlpha}] ");
                }
                finally { _context.Unmap(staging, 0); }
            }
            sb.Append($"current={_currentBufferIndex} canQuery={_canQueryBufferIndex} baked={_baked.Count} size={_swapWidth}x{_swapHeight}");
            _shared.ProbeResult = sb.ToString();
        }
        catch (Exception ex)
        {
            _shared.ProbeResult = "probe-failed:" + ex.GetType().Name + ":0x" + ex.HResult.ToString("X8");
        }
    }

    private void PublishStatsIfDue(int active, bool presented)
    {
        var nowTs = Stopwatch.GetTimestamp();
        if (_statsWindowStartTs == 0)
        {
            if (!presented) return;
            _statsWindowStartTs = nowTs;
        }
        var elapsedMs = (nowTs - _statsWindowStartTs) * 1000.0 / Stopwatch.Frequency;
        if (elapsedMs < 1000.0) return;
        var frames = _statFrames;
        var stats = new DanmakuGpuStats(
            _statFrames, _statContentFrames, _statBakedTotal, active, _baked.Count,
            _swapWidth, _swapHeight,
            frames * 1000.0 / elapsedMs,
            _statContentFrames * 1000.0 / elapsedMs,
            frames > 0 ? _statDrawMsSum / frames : 0.0,
            frames > 0 ? _statPresentMsSum / frames : 0.0,
            _statLastResult, Environment.TickCount64);
        _shared.Stats = stats;
        _statsWindowStartTs = nowTs;
        _statFrames = 0;
        _statContentFrames = 0;
        _statDrawMsSum = 0;
        _statPresentMsSum = 0;
        _statLastActive = 0;
    }

    // ------------------------------------------------------------ 释放

    private void ReleaseSwapChain()
    {
        try { if (_dc != null) _dc.Target = null; } catch { }
        DisposeBackBufferTargets();
        try { _swapChain2?.Dispose(); } catch { }
        _swapChain2 = null;
        try { _swapChain?.Dispose(); } catch { }
        _swapChain = null;
        _frameWaitHandle = IntPtr.Zero;
    }

    private void DisposeGpuResources()
    {
        if (_disposed) return;
        _disposed = true;
        ClearBaked();
        try { _fmtNormal?.Dispose(); } catch { }
        try { _fmtSemiBold?.Dispose(); } catch { }
        ReleaseSwapChain();
        try { _dc?.Dispose(); } catch { }
        try { _d2dDevice?.Dispose(); } catch { }
        try { _d2dFactory?.Dispose(); } catch { }
        try { _dwrite?.Dispose(); } catch { }
        try { _context?.Dispose(); } catch { }
        try { _device?.Dispose(); } catch { }
        try { _factory?.Dispose(); } catch { }
        _dc = null; _d2dDevice = null; _d2dFactory = null; _dwrite = null; _context = null; _device = null; _factory = null;
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
}
