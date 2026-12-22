using System;
using System.Globalization;
using BiliDesk.Services;

namespace BiliDesk.Tests;

/// <summary>性能探针的纯统计/调度数学/CSV 规则测试(不依赖 WPF 或 Robo 环境)。</summary>
public class PerfProbeStatsTests
{
    [Fact]
    public void Snapshot_NearestRankPercentilesAndStrictThresholds()
    {
        var s = new PerfSeries("demo");
        // 1..100 毫秒: p50=50, p95=95, p99=99, max=100；严格大于阈值计数。
        for (var i = 1; i <= 100; i++) s.Record(i);
        var snap = s.Snapshot();
        Assert.Equal(100, snap.Count);
        Assert.Equal(0, snap.Dropped);
        Assert.Equal(50, snap.P50Ms);
        Assert.Equal(95, snap.P95Ms);
        Assert.Equal(99, snap.P99Ms);
        Assert.Equal(100, snap.MaxMs);
        // >8.3 => 9..100 = 92；>16.7 => 17..100 = 84；>33.3 => 34..100 = 67；>50 => 50 条。
        Assert.Equal(92, snap.Over[0]);
        Assert.Equal(84, snap.Over[1]);
        Assert.Equal(67, snap.Over[2]);
        Assert.Equal(50, snap.Over[3]);
    }

    [Fact]
    public void Snapshot_ThresholdsAreStrictlyGreater()
    {
        var s = new PerfSeries("edge");
        s.Record(8.3);
        s.Record(16.7);
        s.Record(33.3);
        s.Record(50.0);
        var snap = s.Snapshot();
        // 每个阈值都是严格大于：恰好等于阈值的样本不计入该档，但会高于更低的档。
        Assert.Equal(3, snap.Over[0]);   // 16.7 / 33.3 / 50 > 8.3
        Assert.Equal(2, snap.Over[1]);   // 33.3 / 50 > 16.7
        Assert.Equal(1, snap.Over[2]);   // 50 > 33.3
        Assert.Equal(0, snap.Over[3]);   // 50 不 > 50
    }

    [Fact]
    public void Record_IgnoresInvalidAndNegativeValues()
    {
        var s = new PerfSeries("invalid");
        s.Record(double.NaN);
        s.Record(double.PositiveInfinity);
        s.Record(double.NegativeInfinity);
        s.Record(-0.1);
        Assert.Equal(0, s.Count);
        Assert.Equal(0, s.Snapshot().Count);
    }

    [Fact]
    public void Record_CapacityOverflowCountsDroppedWithoutCorruptingStats()
    {
        var s = new PerfSeries("capped", capacity: 3);
        s.Record(10);
        s.Record(20);
        s.Record(30);
        s.Record(9999);
        Assert.Equal(3, s.Count);
        Assert.Equal(1, s.Dropped);
        var snap = s.Snapshot();
        Assert.Equal(3, snap.Count);
        Assert.Equal(1, snap.Dropped);
        Assert.Equal(30, snap.MaxMs);
        Assert.DoesNotContain("9999", snap.ToCsvRow());
    }

    [Fact]
    public void Snapshot_EmptySeries_ReturnsZeroes()
    {
        var snap = new PerfSeries("empty").Snapshot();
        Assert.Equal(0, snap.Count);
        Assert.Equal(0, snap.P50Ms);
        Assert.Equal(0, snap.MaxMs);
        Assert.All(snap.Over, n => Assert.Equal(0, n));
    }

    [Fact]
    public void CsvRow_HasElevenColumnsAndInvariantNumbers()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var s = new PerfSeries("dispatcher.input");
            s.Record(2);
            s.Record(20);
            var row = s.Snapshot().ToCsvRow();
            var cols = row.Split(',');
            Assert.Equal(11, cols.Length);
            Assert.Equal(PerfSeriesSnapshot.CsvHeader.Split(',').Length, cols.Length);
            Assert.Equal("dispatcher.input", cols[0]);
            Assert.Equal("2", cols[1]);
            Assert.Equal("2.00", cols[3]);
            Assert.Equal("20.00", cols[6]);   // 小数点必须是点而不是逗号
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [Fact]
    public void Csv_Escape_QuotesCommaQuoteAndNewline()
    {
        Assert.Equal("abc", PerfCsv.Escape("abc"));
        Assert.Equal("", PerfCsv.Escape(null));
        Assert.Equal("\"a,b\"", PerfCsv.Escape("a,b"));
        Assert.Equal("\"a\"\"b\"", PerfCsv.Escape("a\"b"));
        Assert.Equal("\"line1\nline2\"", PerfCsv.Escape("line1\nline2"));
        Assert.Equal("a,\"b,c\",d", PerfCsv.Join("a", "b,c", "d"));
    }

    [Fact]
    public void Compact_IncludesCountsAndPercentiles()
    {
        var s = new PerfSeries("frames.player");
        s.Record(6);
        s.Record(10);
        s.Record(40);
        var text = s.Snapshot().ToCompact();
        Assert.Contains("frames.player", text);
        Assert.Contains("n=3", text);
        Assert.Contains("max=40.00", text);
        Assert.Contains(">33.3=1", text);
    }

    [Fact]
    public void Math_LagMs_ClampsEarlyArrivalAndBadFrequency()
    {
        Assert.Equal(0, PerfProbeMath.LagMs(1000, 1200, 1000));
        Assert.Equal(0, PerfProbeMath.LagMs(1000, 1000, 0));
        Assert.Equal(12.5, PerfProbeMath.LagMs(1_012_500, 1_000_000, 1_000_000), 6);
    }

    [Fact]
    public void Math_NextExpected_KeepsCadenceWhenOnTime_AndReanchorsAfterStall()
    {
        // 按时到达：保持固定节拍，不累加误差到采样值里。
        Assert.Equal(108, PerfProbeMath.NextExpected(103, 100, 8));
        // 晚了一点点(仍在下一拍之前)：下一拍仍锚在旧节拍上。
        Assert.Equal(108, PerfProbeMath.NextExpected(104, 100, 8));
        // 卡了 200ms：不在卡顿后连发补拍，直接从 now 重新锚定。
        Assert.Equal(308, PerfProbeMath.NextExpected(300, 108, 8));
    }

    [Fact]
    public void Probe_DisabledIsSafeNoOp()
    {
        // 单测进程通常没设 BILIDESK_PERF_PROBE；即使外部设置了，这里也只验证调用不抛、不产生副作用。
        using var scope = PerfProbe.BeginUiEvent("unit.test");
        if (!PerfProbe.Enabled)
        {
            Assert.True(PerfProbe.BeginMpvCall() == 0);
            Assert.Equal("", PerfProbe.SessionDirectory);
        }
    }
}
