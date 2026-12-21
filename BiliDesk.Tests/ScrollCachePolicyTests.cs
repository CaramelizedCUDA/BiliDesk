using BiliDesk.Helpers;

namespace BiliDesk.Tests;

/// <summary>滚动期位图缓存的纯策略测试。</summary>
public class ScrollCachePolicyTests
{
    [Theory]
    [InlineData(0, 0, false)]                                      // 从未滚动过: 不缓存
    [InlineData(10_000, 0, false)]                                 // lastTick=0 是哨兵值
    [InlineData(10_000, 10_000, true)]                             // 刚滚过一拍
    [InlineData(10_000 + ScrollCachePolicy.HoldMs - 1, 10_000, true)]
    [InlineData(10_000 + ScrollCachePolicy.HoldMs, 10_000, false)] // 停手满 HoldMs: 立刻撤缓存
    [InlineData(10_000 + ScrollCachePolicy.HoldMs + 500, 10_000, false)]
    [InlineData(9_000, 10_000, false)]                             // 时钟回拨: 宁可早撤
    public void ShouldHold_OnlyDuringAndShortlyAfterScroll(long now, long lastScroll, bool expected)
        => Assert.Equal(expected, ScrollCachePolicy.ShouldHold(now, lastScroll));

    [Theory]
    [InlineData(1.0, 1.0, 1.0)]
    [InlineData(1.25, 1.25, 1.25)]
    [InlineData(1.5, 1.5, 1.5)]
    [InlineData(1.25, 1.0, 1.25)]      // 取较大边, 不能按较小的边栅格化后放大
    [InlineData(1.0, 1.5, 1.5)]
    [InlineData(0.0, 0.0, 1.0)]        // 无效读数: 退回 1.0
    [InlineData(double.NaN, 1.25, 1.25)]
    [InlineData(-2.0, -1.0, 1.0)]
    [InlineData(double.PositiveInfinity, double.NegativeInfinity, 1.0)]
    [InlineData(8.0, 8.0, 4.0)]        // 极端缩放: 夹到显存上限
    public void RenderAtScale_FollowsDisplayDpiWithinBounds(double sx, double sy, double expected)
        => Assert.Equal(expected, ScrollCachePolicy.RenderAtScale(sx, sy), precision: 6);

    [Fact]
    public void HoldWindow_LongerThanOneScanInterval_ButShort()
    {
        // 大于一轮扫描间隔(150ms), 连续滚动时不会在扫描间隙里反复建/撤缓存。
        Assert.True(ScrollCachePolicy.HoldMs > 150);
        Assert.True(ScrollCachePolicy.HoldMs <= 250);
    }
}
