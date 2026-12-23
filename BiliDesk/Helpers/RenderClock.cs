using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace BiliDesk.Helpers;

/// <summary>
/// WPF 高刷新率渲染时钟保持器。
///
/// 问题: 没有活动 WPF 动画时，仅靠 CompositionTarget.Rendering 驱动自定义动画(如滚轮弹簧)
/// WPF 走的是旧的非交错呈现路径，Rendering 回调只有 ~32-64Hz(随系统定时器量化为 15.6/31.25ms)，
/// 高刷屏上可见位移只能以 30-60Hz 跳步，帧间隔抖动大。只要有一个真正参与渲染的 WPF Timeline
/// 处于活动状态，WPF 就进入与 DWM 的交错呈现(interlocked presentation)，Rendering 回调跟随
/// 显示器 vblank(本机 165Hz 实测 158-165Hz)。
///
/// 做法: 主窗口放一个 6x6 的容器，里面是动画元素 + 完全覆盖它的同色不透明层(视觉上不可见，
/// 也不参与命中测试)。滚动等 Rendering 驱动的交互开始时 Acquire()，结束时 Release() 停掉动画。
///
/// 第四轮:
///   · Stop 只清动画，不再把 holder 切回 Collapsed —— 避免每次启停都触发一次布局/视觉树失效；
///     静态 6×6 元素在没有 Timeline 时不会产生持续渲染或 GPU 唤醒（空闲功耗路径不变）。
///   · 复用同一个 TranslateTransform；Acquire 只启动动画、Release 只移除动画。
///   · 与 WheelScroll 的 Release 宽限(停止后 600ms)配合：相邻滚动不必反复冷启动时钟；
///     真正空闲超过宽限后时钟停止。
/// </summary>
public static class RenderClock
{
    private static FrameworkElement? _holder;
    private static FrameworkElement? _dot;
    private static TranslateTransform? _transform;
    private static int _holders;
    private static bool _running;

    public static bool IsRunning => _running;

    /// <summary>由主窗口构造时调用一次(UI 线程)。</summary>
    public static void Register(FrameworkElement holder, FrameworkElement dot)
    {
        _holder = holder;
        _dot = dot;
        if (_holders > 0) Start();
    }

    /// <summary>请求保持高刷新渲染时钟(可重入计数)。</summary>
    public static void Acquire()
    {
        if (_holders++ == 0) Start();
    }

    /// <summary>释放一次请求；计数归零时停掉动画。调用方保证配对。</summary>
    public static void Release()
    {
        if (_holders <= 0) return;
        if (--_holders == 0) Stop();
    }

    private static void Start()
    {
        var holder = _holder;
        var dot = _dot;
        if (holder == null || dot == null || _running) return;
        if (!holder.Dispatcher.CheckAccess()) { holder.Dispatcher.BeginInvoke(new Action(Start)); return; }
        _running = true;
        ScrollDiag.Note("clockstart", 0, 0);
        // 仅首次切 Visible（此后即使 Release 也保持这个 6×6、同色、不可命中的静态元素）。
        if (holder.Visibility != Visibility.Visible) holder.Visibility = Visibility.Visible;
        if (_transform == null)
        {
            _transform = new TranslateTransform();
            dot.RenderTransform = _transform;
        }
        var anim = new DoubleAnimation(0, 3, TimeSpan.FromSeconds(1))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        };
        _transform.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    private static void Stop()
    {
        var holder = _holder;
        if (holder == null || !_running) return;
        if (!holder.Dispatcher.CheckAccess()) { holder.Dispatcher.BeginInvoke(new Action(Stop)); return; }
        _running = false;
        ScrollDiag.Note("clockstop", 0, 0);
        try { _transform?.BeginAnimation(TranslateTransform.XProperty, null); } catch { }
        if (_transform != null) _transform.X = 0;
        // 不切 Collapsed：没有 Timeline 时 WPF 不产生持续呈现；避免下一次 Acquire 再触发一轮布局失效。
    }
}
