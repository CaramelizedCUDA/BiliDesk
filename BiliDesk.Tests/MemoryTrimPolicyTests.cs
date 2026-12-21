using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 播放期内存回收闸门。
///
/// 锁住的核心契约: 播放期间允许回收(不能因为播放器活着就完全 return, 长时播放内存只涨不落),
/// 但必须够保守 —— 256MB 涨幅 + 5 分钟冷却, 免得"回收太勤"跟解码/渲染抢 CPU。
/// </summary>
public class MemoryTrimPolicyTests
{
    private const long Now = 1_000_000_000;

    [Fact]
    public void 从没回收过且没有基线时放行()
    {
        // 启动阶段没有基线, 不该被闸门挡住(与温和路径的约定一致)
        Assert.True(MemoryTrimPolicy.ShouldPlaybackTrim(Now, lastTrimTick: 0, privateBytes: 0, baselineBytes: 0));
    }

    [Fact]
    public void 涨幅不够不回收()
    {
        var baseline = 500L * 1024 * 1024;
        Assert.False(MemoryTrimPolicy.ShouldPlaybackTrim(
            Now, 0, baseline + MemoryTrimPolicy.PlaybackThresholdBytes - 1, baseline));
        Assert.True(MemoryTrimPolicy.ShouldPlaybackTrim(
            Now, 0, baseline + MemoryTrimPolicy.PlaybackThresholdBytes, baseline));
    }

    [Fact]
    public void 冷却期内不回收()
    {
        var baseline = 500L * 1024 * 1024;
        var grown = baseline + MemoryTrimPolicy.PlaybackThresholdBytes * 2;

        // 距上次回收不到 5 分钟: 再怎么涨也不收
        Assert.False(MemoryTrimPolicy.ShouldPlaybackTrim(
            Now, Now - MemoryTrimPolicy.PlaybackCooldownMs + 1, grown, baseline));
        // 刚好满冷却: 放行
        Assert.True(MemoryTrimPolicy.ShouldPlaybackTrim(
            Now, Now - MemoryTrimPolicy.PlaybackCooldownMs, grown, baseline));
    }

    [Fact]
    public void 拿不到内存数字时放行()
    {
        // privateBytes / baseline 拿不到(返回 0)时按"不知道"处理, 不因为读不到而永久不回收
        Assert.True(MemoryTrimPolicy.ShouldPlaybackTrim(Now, 0, privateBytes: 0, baselineBytes: 12345));
        Assert.True(MemoryTrimPolicy.ShouldPlaybackTrim(Now, 0, privateBytes: 12345, baselineBytes: 0));
    }

    [Fact]
    public void 内存比基线还低时不回收()
    {
        // 回收之后内存掉回基线以下: 差值为负, 不该触发
        Assert.False(MemoryTrimPolicy.ShouldPlaybackTrim(Now, 0, 100L * 1024 * 1024, 500L * 1024 * 1024));
    }

    // ------------------------------------------------------------ 后台并发回收(切页 / 关播放器)

    [Fact]
    public void 后台回收_默认有96MB涨幅闸门()
    {
        var baseline = 500L * 1024 * 1024;
        Assert.Equal(96L * 1024 * 1024, MemoryTrimPolicy.BackgroundThresholdBytes);
        // 涨得不够多: 跳过, 免得来回切页连续做 gen2
        Assert.False(MemoryTrimPolicy.ShouldBackgroundCollect(
            baseline + MemoryTrimPolicy.BackgroundThresholdBytes - 1, baseline, releasedHeavyContent: false));
        Assert.False(MemoryTrimPolicy.ShouldBackgroundCollect(baseline + 1, baseline, releasedHeavyContent: false));
        // 刚好到阈值 / 超过阈值: 放行
        Assert.True(MemoryTrimPolicy.ShouldBackgroundCollect(
            baseline + MemoryTrimPolicy.BackgroundThresholdBytes, baseline, releasedHeavyContent: false));
        Assert.True(MemoryTrimPolicy.ShouldBackgroundCollect(
            baseline + MemoryTrimPolicy.BackgroundThresholdBytes * 2, baseline, releasedHeavyContent: false));
    }

    [Fact]
    public void 后台回收_刚关掉播放器释放了大批内容时绕开闸门()
    {
        // 关窗释放的几百 MB 位图常常落在 96MB 闸门之内: 明确释放过大块内容时必须照样回收(仍是后台并发, 不阻塞 UI)。
        var baseline = 900L * 1024 * 1024;
        Assert.True(MemoryTrimPolicy.ShouldBackgroundCollect(baseline - 300L * 1024 * 1024, baseline, releasedHeavyContent: true));
        Assert.True(MemoryTrimPolicy.ShouldBackgroundCollect(baseline, baseline, releasedHeavyContent: true));
        Assert.True(MemoryTrimPolicy.ShouldBackgroundCollect(baseline + 1024, baseline, releasedHeavyContent: true));
    }

    [Fact]
    public void 后台回收_拿不到内存读数时放行_比基线低时默认不回收()
    {
        Assert.True(MemoryTrimPolicy.ShouldBackgroundCollect(0, 500L * 1024 * 1024, releasedHeavyContent: false));
        Assert.True(MemoryTrimPolicy.ShouldBackgroundCollect(500L * 1024 * 1024, 0, releasedHeavyContent: false));
        // 已经比基线低(回落后): 默认不再触发
        Assert.False(MemoryTrimPolicy.ShouldBackgroundCollect(100L * 1024 * 1024, 500L * 1024 * 1024, releasedHeavyContent: false));
    }
}
