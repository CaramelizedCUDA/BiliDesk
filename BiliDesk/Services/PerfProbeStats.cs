using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BiliDesk.Services;

/// <summary>
/// 性能探针的纯统计单元：保留原始毫秒样本，输出精确分位数与固定阈值的超阈计数。
/// 不碰 WPF / 时钟 / 文件 IO，便于单测；时间戳采集与 CSV 落盘在 <see cref="PerfProbe"/> 里。
///
/// 精度口径：
///   · 样本按原样保存(上限 <see cref="DefaultCapacity"/> 条, 超出只计 dropped 不污染分位)，
///     分位数用 nearest-rank(升序第 ceil(n*q) 条)，不插值；
///   · 阈值固定为 { 8.3, 16.7, 33.3, 50.0 } ms，严格大于才计数：
///     >8.3 对 165Hz(6.06ms) 掉拍敏感，>16.7 对 60Hz 一帧，>33.3 对 30fps，>50 是明显卡顿；
///   · 负值/NaN/无穷是时钟回拨或调用错误，直接丢弃。
/// </summary>
public sealed class PerfSeries
{
    public const int DefaultCapacity = 500_000;

    /// <summary>固定阈值(毫秒)。索引：0=>8.3, 1=>16.7, 2=>33.3, 3=>50。</summary>
    public static readonly double[] ThresholdsMs = { 8.3, 16.7, 33.3, 50.0 };

    private readonly object _gate = new();
    private readonly List<double> _samples;
    private readonly int _capacity;
    private long _dropped;

    public PerfSeries(string name, int capacity = DefaultCapacity)
    {
        Name = name ?? "";
        _capacity = Math.Max(1, capacity);
        _samples = new List<double>(Math.Min(_capacity, 512));
    }

    public string Name { get; }

    public int Count
    {
        get { lock (_gate) return _samples.Count; }
    }

    public long Dropped
    {
        get { lock (_gate) return _dropped; }
    }

    /// <summary>记一个毫秒样本(线程安全)。非法值丢弃；超出容量只累加 dropped。</summary>
    public void Record(double ms)
    {
        if (double.IsNaN(ms) || double.IsInfinity(ms) || ms < 0) return;
        lock (_gate)
        {
            if (_samples.Count >= _capacity) { _dropped++; return; }
            _samples.Add(ms);
        }
    }

    /// <summary>生成一次快照：复制样本后在锁外排序，不长时间占住采集线程。</summary>
    public PerfSeriesSnapshot Snapshot()
    {
        double[] copy;
        long dropped;
        lock (_gate)
        {
            copy = _samples.ToArray();
            dropped = _dropped;
        }

        Array.Sort(copy);
        var n = copy.Length;
        double Percentile(double q)
        {
            if (n == 0) return 0;
            var rank = (int)Math.Ceiling(n * q) - 1;
            if (rank < 0) rank = 0;
            if (rank >= n) rank = n - 1;
            return copy[rank];
        }

        var over = new long[ThresholdsMs.Length];
        foreach (var s in copy)
        {
            if (s > ThresholdsMs[0]) over[0]++;
            if (s > ThresholdsMs[1]) over[1]++;
            if (s > ThresholdsMs[2]) over[2]++;
            if (s > ThresholdsMs[3]) over[3]++;
        }

        return new PerfSeriesSnapshot(
            Name, n, dropped,
            Percentile(0.50), Percentile(0.95), Percentile(0.99),
            n == 0 ? 0 : copy[n - 1], over);
    }
}

/// <summary>一个指标序列在某一时刻的不可变统计快照。</summary>
public sealed class PerfSeriesSnapshot
{
    public const string CsvHeader = "series,count,dropped,p50_ms,p95_ms,p99_ms,max_ms,over8_3,over16_7,over33_3,over50";

    public PerfSeriesSnapshot(string name, int count, long dropped,
        double p50Ms, double p95Ms, double p99Ms, double maxMs, long[] over)
    {
        Name = name;
        Count = count;
        Dropped = dropped;
        P50Ms = p50Ms;
        P95Ms = p95Ms;
        P99Ms = p99Ms;
        MaxMs = maxMs;
        Over = over ?? new long[PerfSeries.ThresholdsMs.Length];
    }

    public string Name { get; }
    public int Count { get; }
    public long Dropped { get; }
    public double P50Ms { get; }
    public double P95Ms { get; }
    public double P99Ms { get; }
    public double MaxMs { get; }
    /// <summary>对应 >8.3 / >16.7 / >33.3 / >50 ms 的样本数。</summary>
    public IReadOnlyList<long> Over { get; }

    /// <summary>summary.csv 的一行(表头见 <see cref="CsvHeader"/>), 固定 InvariantCulture。</summary>
    public string ToCsvRow()
    {
        var inv = CultureInfo.InvariantCulture;
        return PerfCsv.Join(
            Name,
            Count.ToString(inv),
            Dropped.ToString(inv),
            P50Ms.ToString("F2", inv),
            P95Ms.ToString("F2", inv),
            P99Ms.ToString("F2", inv),
            MaxMs.ToString("F2", inv),
            Over[0].ToString(inv),
            Over[1].ToString(inv),
            Over[2].ToString(inv),
            Over[3].ToString(inv));
    }

    /// <summary>写进 DiagnosticsState 的单行摘要(覆盖写, 不占事件流水)。</summary>
    public string ToCompact()
    {
        var inv = CultureInfo.InvariantCulture;
        return string.Format(inv,
            "{0}(n={1} p50={2:F2} p95={3:F2} p99={4:F2} max={5:F2} >8.3={6} >16.7={7} >33.3={8} >50={9})",
            Name, Count, P50Ms, P95Ms, P99Ms, MaxMs, Over[0], Over[1], Over[2], Over[3]);
    }
}

/// <summary>CSV 小工具(纯函数, 单独放出来便于单测): 字段按 RFC 4180 最小规则转义。</summary>
public static class PerfCsv
{
    public static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var mustQuote = value!.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0;
        if (!mustQuote) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    public static string Join(params string?[] fields)
    {
        if (fields == null || fields.Length == 0) return "";
        var sb = new StringBuilder();
        for (var i = 0; i < fields.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(Escape(fields[i]));
        }
        return sb.ToString();
    }
}

/// <summary>
/// 调度滞后/下一拍时刻的纯函数(共享给 Dispatcher 两路探针, 便于单测防漂移/防追帧风暴)。
/// 时间戳单位是 Stopwatch ticks, frequency 为 Stopwatch.Frequency。
/// </summary>
public static class PerfProbeMath
{
    /// <summary>现在相对"期望时刻"晚了多少毫秒；没晚(或时钟回拨)返回 0。</summary>
    public static double LagMs(long nowTs, long expectedTs, long frequency)
    {
        if (frequency <= 0) return 0;
        var lateTicks = nowTs - expectedTs;
        if (lateTicks <= 0) return 0;
        return lateTicks * 1000.0 / frequency;
    }

    /// <summary>
    /// 下一拍的期望时刻：按时到达/略早 => expected + interval(保持固定节拍)；
    /// 已迟到超过一个间隔 => 以 now 重新锚定 + interval，不在卡顿后连续补拍(避免把一次 200ms 卡顿
    /// 放大成一串背靠背采样, 也避免追赶期间自己制造负载)。
    /// </summary>
    public static long NextExpected(long nowTs, long expectedTs, long intervalTicks)
    {
        if (intervalTicks <= 0) intervalTicks = 1;
        var next = expectedTs + intervalTicks;
        return next > nowTs ? next : nowTs + intervalTicks;
    }
}
