using BiliDesk.Helpers;

namespace BiliDesk.Tests;

/// <summary>UI 渲染路径诊断的纯逻辑测试(只测格式化判据, 不创建任何窗口)。</summary>
public class UiRenderDiagnosticsTests
{
    [Fact]
    public void AllowsTransparencyWindow_IsReportedAsSoftwareEvenWithHighTier()
    {
        // 进程档位是完整硬件(Tier 2), 但 AllowsTransparency 的分层窗口仍会被 WPF 强制走软件路径。
        var line = UiRenderDiagnostics.DescribeOverlay("播放器浮层", allowsTransparency: true, exStyle: 0, processTier: 2);
        Assert.Contains("Tier2", line);
        Assert.Contains("分层=否", line);
        Assert.Contains("AllowsTransparency=是", line);
        Assert.Contains("软件渲染", line);
        Assert.DoesNotContain("硬件加速", line);
    }

    [Fact]
    public void LayeredExStyle_IsReportedAsSoftware()
    {
        var line = UiRenderDiagnostics.DescribeOverlay("浮层", allowsTransparency: false, exStyle: UiRenderDiagnostics.WS_EX_LAYERED, processTier: 2);
        Assert.Contains("分层=是", line);
        Assert.Contains("软件渲染", line);
    }

    [Fact]
    public void OrdinaryOpaqueWindow_IsReportedAsHardware()
    {
        var line = UiRenderDiagnostics.DescribeOverlay("主窗口", allowsTransparency: false, exStyle: 0, processTier: 2);
        Assert.Contains("分层=否", line);
        Assert.Contains("硬件加速", line);
        Assert.DoesNotContain("软件渲染", line);
    }

    [Fact]
    public void OtherExStyleBits_DoNotFakeLayering()
    {
        // WS_EX_TOPMOST(0x8) / WS_EX_TOOLWINDOW(0x80) 等普通样式位不能被误判成分层。
        var line = UiRenderDiagnostics.DescribeOverlay("普通窗", allowsTransparency: false, exStyle: 0x00000088, processTier: 2);
        Assert.Contains("分层=否", line);
        Assert.Contains("硬件加速", line);
    }

    [Theory]
    [InlineData(-1, "Tier0")]
    [InlineData(0, "Tier0")]
    [InlineData(1, "Tier1")]
    [InlineData(2, "Tier2")]
    [InlineData(7, "Tier2")]
    public void Tier_IsClampedIntoKnownRange(int tier, string expected)
        => Assert.Contains(expected, UiRenderDiagnostics.DescribeOverlay("w", false, 0, tier));
}
