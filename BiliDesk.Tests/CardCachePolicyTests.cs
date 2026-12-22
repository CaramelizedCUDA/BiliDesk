using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

public class CardCachePolicyTests
{
    [Theory]
    [InlineData(true, false, false, true, 1.0, true)]
    [InlineData(false, false, false, true, 1.0, false)]   // 隐藏项不挂
    [InlineData(true, true, false, true, 1.0, false)]    // 悬停中(缩放动画/预览)不挂
    [InlineData(true, false, true, true, 1.0, false)]    // 编辑态不挂
    [InlineData(true, false, false, false, 1.0, false)]  // 没有封面不挂
    [InlineData(true, false, false, true, 0.5, false)]   // 淡入中不挂
    [InlineData(true, false, false, true, 0.999, true)]  // 淡入结束可挂
    public void 挂缓存判据(bool visible, bool mouseOver, bool selectable, bool hasCover, double opacity, bool expected)
        => Assert.Equal(expected, CardCachePolicy.CanAttach(visible, mouseOver, selectable, hasCover, opacity));

    [Fact]
    public void 保留带上下不对称且覆盖视口上下两屏()
    {
        var (top, bottom) = CardCachePolicy.RetainBand(viewportTop: 1000, viewport: 800, panelTop: 50);
        Assert.Equal(50 + 1000 - 800 * 1.5, top, 3);
        Assert.Equal(50 + 1000 + 800 * 2.5, bottom, 3);
        Assert.True(CardCachePolicy.ShouldRetain(900, 1100, top, bottom));
        Assert.False(CardCachePolicy.ShouldRetain(-400, -300, top, bottom)); // 远上方释放
        Assert.False(CardCachePolicy.ShouldRetain(3100, 3200, top, bottom)); // 远下方释放
        Assert.True(CardCachePolicy.ShouldRetain(bottom, bottom + 200, top, bottom)); // 贴边保留
    }

    [Theory]
    [InlineData(10, false, 35)]
    [InlineData(10, true, 70)]
    [InlineData(0, false, 0)]
    [InlineData(0, true, 0)]
    [InlineData(12, false, 42)]
    [InlineData(12, true, 84)]
    public void 滚动中常驻上限放宽到两倍(int visible, bool scrolling, int expectedCap)
        => Assert.Equal(expectedCap, CoverWindow.ResidentCapFor(visible, scrolling));
}
