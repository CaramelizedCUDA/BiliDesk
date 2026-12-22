namespace BiliDesk.Helpers;

/// <summary>
/// 装饰/过渡类 WPF 动画的采样策略。
///
/// 结论（高刷新率专项）：不再用 <c>Timeline.DesiredFrameRate</c> 把动画硬限到 30fps。
/// WPF 的 Storyboard/DoubleAnimation 默认由渲染线程按显示器刷新率采样（本机 165Hz）。
/// 分层窗口(AllowsTransparency=true)里的动画每帧仍要走软件光栅化，但“降到 30fps 换流畅”是拿
/// 动画平滑度抵 UI 线程卡顿，用户审查已明确不接受。真正减少无效工作的手段是：
///   · 过渡期临时 BitmapCache：首帧栅格化一次，之后按刷新率只合成位图(见 PlayerWindow.BeginControlBarCache)；
///   · 移除 UI 线程上的同步 mpv 调用/缓存原生读数(见 PlayerWindow.DanmakuAss / MpvPlayerEngine)；
///   · 用 PerfProbe 实测优化前后帧节奏与调度滞后，而不是用降低动画帧率掩盖数字。
/// </summary>
public static class UiAnimationPolicy
{
    /// <summary>装饰动画是否跟随显示器刷新率：true = 不设置 DesiredFrameRate 上限(上一轮的 30fps 硬限已移除)。</summary>
    public const bool FollowsDisplayRefresh = true;

    /// <summary>控制栏显隐过渡动画时长(毫秒), 与 HideControls/ShowControls 里的 180ms 对应。</summary>
    public const int ControlBarTransitionMs = 180;

    /// <summary>
    /// 控制栏过渡期间临时位图缓存的保留时长(毫秒): 过渡 180ms + 40ms 余量。
    /// 余量给渲染线程留出最后一帧, 到期即撤缓存, 静止时不再缓存(保证文字/图标清晰与悬停实时)。
    /// 缓存只降低每帧的栅格化成本，合成仍跟随刷新率，不做降帧。
    /// </summary>
    public const int ControlBarCacheHoldMs = ControlBarTransitionMs + 40;
}
