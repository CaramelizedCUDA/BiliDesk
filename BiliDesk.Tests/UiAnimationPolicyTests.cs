using BiliDesk.Helpers;

namespace BiliDesk.Tests;

/// <summary>装饰类动画的降负策略测试。</summary>
public class UiAnimationPolicyTests
{
    [Fact]
    public void MiniProgressTween_IsCappedLowEnoughToCutSoftwareRedraws_ButSmoothEnough()
    {
        // 30fps 足够平滑(进度线每 500ms 只走几像素), 同时把分层浮层的重绘频率从高刷屏的 100+Hz 降下来。
        Assert.InRange(UiAnimationPolicy.MiniProgressTweenFps, 24, 30);
    }

    [Fact]
    public void Spinner_IsCappedAtThirtyFps()
        => Assert.InRange(UiAnimationPolicy.SpinnerFps, 24, 30);

    [Fact]
    public void ControlBarCacheHold_CoversTransitionWithSmallMargin()
    {
        Assert.Equal(180, UiAnimationPolicy.ControlBarTransitionMs);
        Assert.True(UiAnimationPolicy.ControlBarCacheHoldMs > UiAnimationPolicy.ControlBarTransitionMs);
        // 余量不能太长: 过渡结束后应尽快撤缓存, 不让静止的控制栏停在缓存上。
        Assert.True(UiAnimationPolicy.ControlBarCacheHoldMs - UiAnimationPolicy.ControlBarTransitionMs <= 60);
    }
}
