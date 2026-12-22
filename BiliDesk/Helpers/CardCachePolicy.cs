using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 卡片整卡渲染 BitmapCache 的纯策略(第三轮首页滚动优化的核心判据, 可单测):
///   · 封面未就绪/淡入中不挂缓存(淡入每帧改 Opacity, 会把整卡缓存每帧作废重建);
///   · 悬停/编辑态不挂(缩放动画/预览逐帧换画面同样会反复重建);
///   · 离视口上下约 2 屏外的卡片释放缓存, 常驻量有界(约 4 屏), 回到带内下一轮扫描重挂。
/// </summary>
public static class CardCachePolicy
{
    /// <summary>封面淡入(240ms)视为结束的不透明度阈值。</summary>
    public const double CoverSettledOpacity = 0.999;

    public const double KeepAboveScreens = 1.5;
    public const double KeepBelowScreens = 2.5;

    /// <summary>能不能给这张卡挂/保留缓存(封面已贴好且淡入结束、鼠标不在卡片上、非编辑态)。</summary>
    public static bool CanAttach(bool visible, bool mouseOver, bool selectable, bool hasCover, double coverOpacity)
        => visible && !mouseOver && !selectable && hasCover && !double.IsNaN(coverOpacity) && coverOpacity >= CoverSettledOpacity;

    /// <summary>渲染缓存保留带(滚动内容坐标, 不是视口相对坐标): 视口上方 1.5 屏 ~ 下方 2.5 屏。</summary>
    public static (double Top, double Bottom) RetainBand(double viewportTop, double viewport, double panelTop)
    {
        var v = Math.Max(0, viewport);
        return (panelTop + viewportTop - v * KeepAboveScreens, panelTop + viewportTop + v * KeepBelowScreens);
    }

    /// <summary>卡片 [top,bottom] 与保留带是否有交集。含等号: 贴边的留, 避免来回抖。</summary>
    public static bool ShouldRetain(double cardTop, double cardBottom, double keepTop, double keepBottom)
        => cardBottom >= keepTop && cardTop <= keepBottom;
}
