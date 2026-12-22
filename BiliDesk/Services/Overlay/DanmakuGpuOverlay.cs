using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using BiliDesk.Helpers;
using Vortice.DirectComposition;
using Vortice.DXGI;

namespace BiliDesk.Services.Overlay;

/// <summary>
/// GPU 弹幕覆盖层窗口: 一个 WS_CHILD | WS_EX_NOREDIRECTIONBITMAP | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE 的原生子窗口,
/// 由 DirectComposition 合成一条 B8G8R8A8 预乘 alpha 的 swapchain(透明背景), 贴在视频区上方、
/// WPF 浮层窗口(ForegroundWindow, 含控制栏/遮罩)下方。它不接收鼠标/焦点, 只负责显示弹幕;
/// 命中测试/手势仍由上面的 ForegroundWindow 处理。
///
/// 线程: 本类公开方法全部在 UI 线程调用(创建窗口/SetWindowPos/ShowWindow/DComp visual 挂接);
/// 渲染在独立后台线程(DanmakuGpuRenderer)。两者只通过 DanmakuGpuShared 的不可变快照交换数据。
/// 失败时通过 onFailed(UI 线程回调)上报, 由 PlayerWindow 回退到 ASS/WPF 并释放本对象。
/// </summary>
public sealed class DanmakuGpuOverlay : IDisposable
{
    private const string WindowClassName = "BiliDesk.DanmakuGpuOverlay";
    private const int WS_CHILD = 0x40000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const uint SWP_NOSENDCHANGING = 0x0400;
    private const int SW_SHOWNOACTIVATE = 4;
    private const int WM_ERASEBKGND = 0x0014;
    private const int WM_NCHITTEST = 0x0020;
    private const int HTTRANSPARENT = -1;
    private const int ERROR_CLASS_ALREADY_EXISTS = 1410;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    private static readonly object ClassLock = new();
    private static bool _classRegistered;
    private static WndProcDelegate? _wndProcDelegate;

    private readonly Action<Action> _postToUi;
    private readonly Action<string> _onFailed;
    private readonly AutoResetEvent _wake = new(false);
    private readonly DanmakuGpuShared _shared = new();
    private readonly DanmakuGpuRenderer _renderer;
    private readonly Thread _renderThread;

    private IntPtr _hwnd;
    private IDCompositionDevice? _dcomp;
    private IDCompositionTarget? _dcompTarget;
    private IDCompositionVisual? _visual;
    // UI 线程只保留引用做存活判断; 释放权归渲染线程(同一个 COM 包装对象不跨线程 Dispose)。
    private IDXGISwapChain1? _uiSwapChain;
    private long _sceneVersion;
    private long _clockVersion;
    private bool _visible;
    private bool _disposed;
    private bool _failedReported;

    /// <summary>覆盖层原生子窗口句柄(HWND)。</summary>
    public IntPtr Handle => _hwnd;
    /// <summary>是否已经因失败被标记(由回调方读取)。</summary>
    public bool Failed => _failedReported;

    /// <summary>
    /// 在 UI 线程创建覆盖层窗口与 DirectComposition 目标, 并启动后台渲染线程(异步初始化 D3D)。
    /// 窗口初始隐藏, 由调用方 SetVisible(true) 显示; 失败抛异常(调用方回退)。
    /// </summary>
    /// <param name="postToUi">把回调异步投递到 UI 线程(如 Dispatcher.BeginInvoke), 不得在渲染线程同步执行。</param>
    /// <param name="onFailed">渲染/DComp 失败回调(已切回 UI 线程); 调用方应释放本对象并回退。</param>
    public DanmakuGpuOverlay(IntPtr parentHwnd, int x, int y, int width, int height,
        Action<Action> postToUi, Action<string> onFailed)
    {
        if (parentHwnd == IntPtr.Zero) throw new ArgumentException("parentHwnd is zero", nameof(parentHwnd));
        _postToUi = postToUi ?? throw new ArgumentNullException(nameof(postToUi));
        _onFailed = onFailed ?? (_ => { });
        try
        {
            CreateOverlayWindow(parentHwnd, x, y, Math.Max(1, width), Math.Max(1, height));
            InitializeComposition();
            _shared.Hwnd = _hwnd;
            _shared.Visible = false;
            _renderer = new DanmakuGpuRenderer(_shared, _wake, Math.Max(1, width), Math.Max(1, height),
                AttachSwapChainFromRenderer, ReportFailedFromRenderer);
            _renderThread = new Thread(RenderThreadMain)
            {
                IsBackground = true,
                Name = "BiliDesk.DanmakuGpu",
            };
        }
        catch
        {
            CleanupOnUi();
            throw;
        }
        _renderThread.Start();
    }

    // ------------------------------------------------------------ 对外 API(UI 线程)

    /// <summary>发布新的排轨/渲染场景快照(整体替换; 自动打上递增场景版本)。</summary>
    public void UpdateScene(DanmakuGpuScene scene)
    {
        if (_disposed || scene == null) return;
        _shared.Scene = scene with { Version = ++_sceneVersion };
        _wake.Set();
    }

    /// <summary>发布新的媒体时钟快照(校准/暂停/恢复/倍速变化时调用, 整体替换)。</summary>
    public void UpdateClock(DanmakuGpuClockState clock)
    {
        if (_disposed) return;
        _shared.Clock = new DanmakuGpuClockBox(clock, ++_clockVersion);
        _wake.Set();
    }

    /// <summary>把覆盖层子窗口摆到父窗口客户区内的物理像素矩形(与 ForegroundWindow 同一矩形)。</summary>
    public void SetBounds(int x, int y, int width, int height)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        SetWindowPos(_hwnd, IntPtr.Zero, x, y, Math.Max(1, width), Math.Max(1, height),
            SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING);
    }

    /// <summary>显示/隐藏覆盖层(不激活窗口)。隐藏时渲染线程停止 Present。</summary>
    public void SetVisible(bool visible)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        if (_visible == visible && _shared.Visible == visible) return;
        _visible = visible;
        _shared.Visible = visible;
        ShowWindow(_hwnd, visible ? SW_SHOWNOACTIVATE : 0);
        _wake.Set();
    }

    /// <summary>
    /// 把覆盖层放到 aboveHwnd 的正下方、其它兄弟之上(Z 序), 不移动/缩放/激活。aboveHwnd=Zero 时置顶。
    /// 注意: 不能直接 SetWindowPos(_hwnd, aboveHwnd) —— 实测当 aboveHwnd 是 WPF 分层子窗(WS_EX_LAYERED)时该调用返回成功但不改变 Z 序，
    /// 覆盖层会留在 HwndHost/Static 视频宿主之下被画面完全盖住。改为两阶段: 先覆盖层 HWND_TOP，再把 aboveHwnd(HWND_TOP) 放到它上方；
    /// 两阶段都只改兄弟 Z 序，不激活窗口。SyncVideoOverlayWithVideoView 每次布局/起播都会重跑，控制栏/遮罩仍压在弹幕之上。
    /// </summary>
    public void PlaceBelow(IntPtr aboveHwnd)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        const uint flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING;
        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, flags);
        if (aboveHwnd != IntPtr.Zero && aboveHwnd != _hwnd)
            SetWindowPos(aboveHwnd, IntPtr.Zero, 0, 0, 0, 0, flags);
    }

    /// <summary>读取渲染线程最近发布的统计快照(可能滞后最多 1 秒)。</summary>
    public DanmakuGpuStats GetStats() => _shared.Stats;

    /// <summary>诊断: 请求渲染线程在下一帧回读 swapchain, 统计透明背景与像素 alpha(结果由 GetAlphaProbeResult 读取)。</summary>
    public void RequestAlphaProbe()
    {
        if (_disposed) return;
        _shared.ProbeRequested = true;
        _wake.Set();
    }

    /// <summary>读取最近一次 alpha 回读探针结果(安全文本, 可写诊断日志)。</summary>
    public string GetAlphaProbeResult() => _shared.ProbeResult;

    /// <summary>渲染线程实际使用的 DXGI 适配器描述(初始化完成后非空, 供诊断日志)。</summary>
    public string GetAdapterInfo() => _shared.AdapterName;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shared.Visible = false;
        _shared.Stop = true;
        _wake.Set();
        try
        {
            _visual?.SetContent(null);
            _dcomp?.Commit();
        }
        catch { }
        try { if (_renderThread.IsAlive) _renderThread.Join(1500); } catch { }
        CleanupOnUi();
        try { _wake.Dispose(); } catch { }
        _uiSwapChain = null;
    }

    private void CleanupOnUi()
    {
        try { _dcompTarget?.Dispose(); } catch { }
        try { _visual?.Dispose(); } catch { }
        try { _dcomp?.Dispose(); } catch { }
        _dcompTarget = null;
        _visual = null;
        _dcomp = null;
        _shared.Hwnd = IntPtr.Zero;
        var h = _hwnd;
        _hwnd = IntPtr.Zero;
        if (h != IntPtr.Zero) { try { DestroyWindow(h); } catch { } }
    }

    // ------------------------------------------------------------ 线程入口

    private void RenderThreadMain()
    {
        try { _renderer.Run(); }
        catch (Exception ex) { ReportFailedFromRenderer("gpu:" + ex.GetType().Name + ":0x" + ex.HResult.ToString("X8")); }
    }

    private void AttachSwapChainFromRenderer(IDXGISwapChain1 swapChain)
    {
        // 渲染线程 → UI 线程: 把 swapchain 设为 composition visual 的内容并提交。
        _postToUi(() =>
        {
            if (_disposed || _visual == null || _dcomp == null) return;
            try
            {
                _visual.SetContent(swapChain);
                _dcomp.Commit();
                _uiSwapChain = swapChain;
            }
            catch (Exception ex)
            {
                ReportFailedFromRenderer("dcomp:" + ex.GetType().Name + ":0x" + ex.HResult.ToString("X8"));
            }
        });
    }

    private void ReportFailedFromRenderer(string reason)
    {
        _postToUi(() =>
        {
            if (_disposed || _failedReported) return;
            _failedReported = true;
            _shared.Failed = true;
            try { _onFailed(reason); } catch { }
        });
    }

    // ------------------------------------------------------------ Win32 窗口 / DirectComposition

    private static bool EnsureWindowClass()
    {
        lock (ClassLock)
        {
            if (_classRegistered) return true;
            _wndProcDelegate = OverlayWndProc;
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                style = 0,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                hInstance = GetModuleHandleW(null),
                hbrBackground = IntPtr.Zero,
                lpszClassName = WindowClassName,
            };
            var atom = RegisterClassExW(ref wc);
            if (atom == 0)
            {
                var err = Marshal.GetLastWin32Error();
                if (err != ERROR_CLASS_ALREADY_EXISTS) return false;
            }
            _classRegistered = true;
            return true;
        }
    }

    private void CreateOverlayWindow(IntPtr parentHwnd, int x, int y, int width, int height)
    {
        if (!EnsureWindowClass())
            throw new Win32Exception(Marshal.GetLastWin32Error(), "RegisterClassExW failed");
        var exStyle = WS_EX_NOREDIRECTIONBITMAP | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
        var hwnd = CreateWindowExW(exStyle, WindowClassName, "", WS_CHILD | WS_CLIPSIBLINGS,
            x, y, width, height, parentHwnd, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowExW(overlay) failed");
        _hwnd = hwnd;
    }

    private void InitializeComposition()
    {
        // DCompositionCreateDevice(nullptr) 创建不绑定具体 D3D 设备的合成设备;
        // visual 内容使用渲染线程自己的 D3D11/D2D swapchain。
        _dcomp = DComp.DCompositionCreateDevice<IDCompositionDevice>(null!);
        if (_dcomp == null) throw new InvalidOperationException("DCompositionCreateDevice returned null");
        _dcomp.CreateTargetForHwnd(_hwnd, true, out _dcompTarget).CheckError();
        _dcomp.CreateVisual(out _visual).CheckError();
        _dcompTarget!.SetRoot(_visual).CheckError();
        _dcomp.Commit().CheckError();
    }

    private static IntPtr OverlayWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_NCHITTEST:
                return new IntPtr(HTTRANSPARENT);
            case WM_ERASEBKGND:
                return new IntPtr(1);
            default:
                return DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int cmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);
}
