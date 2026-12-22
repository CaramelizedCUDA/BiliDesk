using BiliDesk.Helpers;

namespace BiliDesk.Tests;

/// <summary>装饰类动画策略测试。</summary>
public class UiAnimationPolicyTests
{
    [Fact]
    public void DecorAnimations_FollowDisplayRefresh_NoArtificialFrameCap()
    {
        // 高刷新率专项: 上一轮把进度线/转圈 DesiredFrameRate 限到 30fps 的做法已移除, 动画跟随显示器刷新率。
        Assert.True(UiAnimationPolicy.FollowsDisplayRefresh);
    }

    [Fact]
    public void ControlBarCacheHold_CoversTransitionWithSmallMargin()
    {
        Assert.Equal(180, UiAnimationPolicy.ControlBarTransitionMs);
        Assert.True(UiAnimationPolicy.ControlBarCacheHoldMs > UiAnimationPolicy.ControlBarTransitionMs);
        // 余量不能太长: 过渡结束后应尽快撤缓存, 不让静止的控制栏停在缓存上。
        Assert.True(UiAnimationPolicy.ControlBarCacheHoldMs - UiAnimationPolicy.ControlBarTransitionMs <= 60);
    }
}
