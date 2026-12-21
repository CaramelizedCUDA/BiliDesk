using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 「DASH 双流有独立音轨地址、起播后却始终没有音轨」的兜底判定。
///
/// 锁住的行为契约: 有音轨/非双流/过渡期绝不误伤、缺失持续够久才动作、同一片只自动重取重建一次、
/// 重建后有观察宽限期、重取无效或再次确认缺失就收手(只返回一次 GiveUp)、换片 Reset 后预算复位。
/// 真实数据由播放器每秒一次的心跳采样喂进来, 这里直接喂毫秒时间戳。
/// </summary>
public class MissingAudioSourcePolicyTests
{
    private static MissingAudioAction Tick(MissingAudioSourcePolicy p, long ms, bool eligible = true,
        bool hasSeparateAudio = true, int trackCount = 0, int audioTrack = -1)
        => p.Tick(ms, eligible, hasSeparateAudio, trackCount, audioTrack);

    [Fact]
    public void 有音轨时持续多久都不动作()
    {
        var p = new MissingAudioSourcePolicy();
        for (long ms = 0; ms <= 30_000; ms += 1_000)
            Assert.Equal(MissingAudioAction.None, Tick(p, ms, trackCount: 2, audioTrack: 1));

        Assert.Equal(0, p.Recoveries);
        Assert.False(p.GaveUp);
    }

    [Fact]
    public void 过渡期不计时_也不消耗预算()
    {
        var p = new MissingAudioSourcePolicy();
        Assert.Equal(MissingAudioAction.None, Tick(p, 0));            // 开始计时
        Assert.Equal(MissingAudioAction.None, Tick(p, 1_500));        // 还没到 2.5s
        Assert.Equal(MissingAudioAction.None, Tick(p, 1_600, eligible: false));  // 缓冲/拖动: 清计时
        Assert.Equal(MissingAudioAction.None, Tick(p, 2_000));        // 重新开始计时
        Assert.Equal(MissingAudioAction.None, Tick(p, 4_499));        // 距重新计时 2.499s
        Assert.Equal(MissingAudioAction.RefreshSource, Tick(p, 4_500));
        Assert.Equal(1, p.Recoveries);
    }

    [Fact]
    public void 缺失持续到宽限期才重取且只给一次机会()
    {
        var p = new MissingAudioSourcePolicy();
        Assert.Equal(MissingAudioAction.None, Tick(p, 0));
        Assert.Equal(MissingAudioAction.None, Tick(p, 1_000));
        Assert.Equal(MissingAudioAction.None, Tick(p, 2_499));
        Assert.Equal(MissingAudioAction.RefreshSource, Tick(p, 2_500));
        Assert.Equal(1, p.Recoveries);

        // 未重建(或重建尚未生效)又持续缺失: 预算已用完 → 收手, 且 GiveUp 只返回一次。
        Assert.Equal(MissingAudioAction.None, Tick(p, 3_000));
        Assert.Equal(MissingAudioAction.None, Tick(p, 5_499));
        Assert.Equal(MissingAudioAction.GiveUp, Tick(p, 5_500));
        Assert.True(p.GaveUp);
        Assert.Equal(MissingAudioAction.None, Tick(p, 5_600));
        Assert.Equal(MissingAudioAction.None, Tick(p, 60_000));
    }

    [Fact]
    public void 非双流片源不判()
    {
        var p = new MissingAudioSourcePolicy();
        for (long ms = 0; ms <= 20_000; ms += 1_000)
            Assert.Equal(MissingAudioAction.None, Tick(p, ms, hasSeparateAudio: false));

        Assert.Equal(0, p.Recoveries);
        Assert.False(p.GaveUp);
    }

    [Fact]
    public void 音轨中途出现时清计时_不浪费预算()
    {
        var p = new MissingAudioSourcePolicy();
        Assert.Equal(MissingAudioAction.None, Tick(p, 0));
        Assert.Equal(MissingAudioAction.None, Tick(p, 2_000));
        Assert.Equal(MissingAudioAction.None, Tick(p, 2_500, trackCount: 2, audioTrack: 1));  // 音轨来了
        Assert.Equal(MissingAudioAction.None, Tick(p, 3_000));      // 又没了: 重新计时
        Assert.Equal(MissingAudioAction.None, Tick(p, 5_499));
        Assert.Equal(MissingAudioAction.RefreshSource, Tick(p, 5_500));
        Assert.Equal(1, p.Recoveries);
    }

    [Fact]
    public void 重建后有观察宽限期_再次确认缺失只放弃一次()
    {
        var p = new MissingAudioSourcePolicy();
        Assert.Equal(MissingAudioAction.None, Tick(p, 0));
        Assert.Equal(MissingAudioAction.RefreshSource, Tick(p, 2_500));
        p.NoteRebuilt(2_600);

        // 宽限期内(到 8_600)即使还未枚举出音轨, 也不判、不重复重建。
        for (long ms = 2_700; ms < 8_600; ms += 500)
            Assert.Equal(MissingAudioAction.None, Tick(p, ms));
        Assert.Equal(1, p.Recoveries);
        Assert.False(p.GaveUp);

        // 宽限期过后重新计时 2.5s: 仍无音轨 → GiveUp, 且只返回一次。
        Assert.Equal(MissingAudioAction.None, Tick(p, 8_600));
        Assert.Equal(MissingAudioAction.None, Tick(p, 11_099));
        Assert.Equal(MissingAudioAction.GiveUp, Tick(p, 11_100));
        Assert.True(p.GaveUp);
        Assert.Equal(MissingAudioAction.None, Tick(p, 11_100 + 60_000));
        Assert.Equal(1, p.Recoveries);
    }

    [Fact]
    public void 重取地址无效时直接放弃不再动作()
    {
        var p = new MissingAudioSourcePolicy();
        Assert.Equal(MissingAudioAction.None, Tick(p, 0));
        Assert.Equal(MissingAudioAction.RefreshSource, Tick(p, 2_500));
        p.NoteRefreshIneffective();
        Assert.True(p.GaveUp);
        for (long ms = 3_000; ms <= 60_000; ms += 1_000)
            Assert.Equal(MissingAudioAction.None, Tick(p, ms));
    }

    [Fact]
    public void 换片Reset后预算与放弃状态归零()
    {
        var p = new MissingAudioSourcePolicy();
        Assert.Equal(MissingAudioAction.None, Tick(p, 0));
        Assert.Equal(MissingAudioAction.RefreshSource, Tick(p, 2_500));
        p.NoteRefreshIneffective();
        Assert.True(p.GaveUp);

        p.Reset();
        Assert.False(p.GaveUp);
        Assert.Equal(0, p.Recoveries);
        Assert.Equal(MissingAudioAction.None, Tick(p, 10_000));
        Assert.Equal(MissingAudioAction.None, Tick(p, 12_499));
        Assert.Equal(MissingAudioAction.RefreshSource, Tick(p, 12_500));
    }
}
