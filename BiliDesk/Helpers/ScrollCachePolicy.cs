using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 滚动期位图缓存(卡片墙滚动降负)的纯策略。
///
/// 背景: 卡片墙是零虚拟化列表, 卡片容器常驻可视树。滚动时每帧都要重新光栅化视口内的卡片
/// (圆角封面重采样、标题文字排版/抗锯齿等)。给正在滚动的视口卡片临时挂上 WPF 的
/// <see cref="System.Windows.Media.BitmapCache"/> 后, 一帧只需要平移已经栅格化好的位图,
/// 滚动停手后立刻撤掉缓存, 静止时的文字清晰度与悬停动画都不受影响。
///
/// 这里只放两个能单测的判据(何时保持缓存 / 缓存倍率), WPF 侧的挂载与撤除见 CardWallPanel。
/// </summary>
public static class ScrollCachePolicy
{
    /// <summary>
    /// 最后一次纵向滚动之后, 位图缓存再保留多久(毫秒)。
    /// 180ms 大于一次扫描间隔(150ms), 连续滚动时不会在两轮扫描之间反复建/撤缓存;
    /// 又足够短, 松手后几乎立刻恢复实时渲染(文字重新走 ClearType, 悬停缩放回到实时重绘)。
    /// </summary>
    public const int HoldMs = 180;

    /// <summary>
    /// 距离最后一次纵向滚动过了 <see cref="HoldMs"/> 没有 —— true 表示还在滚动, 保持缓存。
    /// 时钟回拨(now &lt; lastTick)按"已停止"处理: 宁可早撤一次, 也不让缓存永远挂着。
    /// </summary>
    public static bool ShouldHold(long nowTick, long lastScrollTick)
        => lastScrollTick > 0 && nowTick >= lastScrollTick && nowTick - lastScrollTick < HoldMs;

    /// <summary>
    /// 位图缓存相对 DIP 的渲染倍率。
    ///
    /// 必须按当前显示器 DPI 放大: BitmapCache 默认 RenderAtScale=1 时是先按 1x 栅格化再被
    /// WPF 放大到 125%/150% 的物理像素, 文字和封面会发虚。取 X/Y 两者中较大的一个,
    /// 夹在 [1, 4] 里 —— 0/NaN/负数是显示器句柄切换瞬间的无效读数(退回 1.0),
    /// 超过 4 倍只会在极端缩放设置下白耗显存。
    /// </summary>
    public static double RenderAtScale(double dpiScaleX, double dpiScaleY)
    {
        var x = Sanitize(dpiScaleX);
        var y = Sanitize(dpiScaleY);
        var scale = Math.Max(x, y);
        return Math.Clamp(scale, 1.0, 4.0);
    }

    private static double Sanitize(double scale)
        => double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0 ? 1.0 : scale;
}
