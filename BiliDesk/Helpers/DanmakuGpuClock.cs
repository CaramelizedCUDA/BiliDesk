using System;
using System.Diagnostics;

namespace BiliDesk.Helpers;

/// <summary>
/// GPU 弹幕覆盖层的媒体时钟快照(不可变)。UI 线程在媒体时间校准/暂停/倍速变化时发布新快照,
/// 渲染线程每帧只读快照 + Stopwatch.GetTimestamp() 外推当前媒体秒 —— 不读 mpv、不碰 UI 线程。
/// 暂停时 Running=false, 返回值冻结在 BaseMediaSeconds。
/// </summary>
public readonly record struct DanmakuGpuClockState(
    double BaseMediaSeconds, long BaseTimestamp, double Rate, bool Running)
{
    /// <summary>冻结在指定媒体秒(暂停/未起播)。</summary>
    public static DanmakuGpuClockState Frozen(double mediaSeconds)
        => new(mediaSeconds, 0, 1.0, false);

    /// <summary>按真实经过时间(Stopwatch 时基)求当前媒体秒。暂停时值不变。</summary>
    public double MediaSecondsAt(long timestamp)
    {
        if (!Running) return BaseMediaSeconds;
        var elapsedSeconds = (timestamp - BaseTimestamp) / (double)Stopwatch.Frequency;
        return DanmakuMotion.Extrapolate(BaseMediaSeconds, elapsedSeconds, Rate);
    }

    /// <summary>
    /// 从 WPF 弹幕时钟的字段镜像出一个 GPU 时钟快照:
    /// 原时钟以 (_dmClockMedia, _dmWatch.ElapsedMilliseconds - _dmClockStamp) 外推,
    /// 这里把基准换算到 Stopwatch.GetTimestamp() 时基, 保持两边在同一时刻求值相等(误差 &lt;1ms)。
    /// </summary>
    public static DanmakuGpuClockState FromWpfMirror(double mediaSeconds, long wallElapsedMs, long clockStampMs,
        double rate, bool running, long nowTimestamp)
    {
        if (!running) return new(mediaSeconds, nowTimestamp, rate, false);
        var sinceBaseMs = Math.Max(0, wallElapsedMs - clockStampMs);
        var baseTimestamp = nowTimestamp - (long)Math.Round(sinceBaseMs * (double)Stopwatch.Frequency / 1000.0);
        return new(mediaSeconds, baseTimestamp, rate, true);
    }
}

/// <summary>GPU 弹幕逐帧几何/透明度求值(纯函数, 与显示刷新率无关: 每次调用用当前媒体秒重算)。</summary>
public static class DanmakuGpuAnimation
{
    /// <summary>当前左缘 x(DIP): 滚动按 真实经过时间/总时长 线性插值; 固定弹幕不动。</summary>
    public static double XAt(DanmakuGpuEntry entry, double nowSeconds)
    {
        if (entry.IsFixed || entry.DurationSeconds <= 0) return entry.X1;
        var elapsed = nowSeconds - entry.StartSeconds;
        if (elapsed <= 0) return entry.X1;
        if (elapsed >= entry.DurationSeconds) return entry.X2;
        return entry.X1 + (entry.X2 - entry.X1) * (elapsed / entry.DurationSeconds);
    }

    /// <summary>当前整体不透明度: 用户基线 × (固定弹幕最后 0.6s 线性淡出)。</summary>
    public static double OpacityAt(DanmakuGpuEntry entry, double nowSeconds, double baseOpacity,
        double fadeSeconds = DanmakuGpuSchedule.FixedFadeSeconds)
    {
        var b = Math.Clamp(baseOpacity, 0.0, 1.0);
        if (!entry.IsFixed) return b;
        var elapsed = nowSeconds - entry.StartSeconds;
        return b * DanmakuMotion.FixedOpacity(elapsed, entry.DurationSeconds, fadeSeconds);
    }

    /// <summary>当前媒体秒是否处于该条目的显示区间 [Start, End)。</summary>
    public static bool IsVisibleAt(DanmakuGpuEntry entry, double nowSeconds)
    {
        var elapsed = nowSeconds - entry.StartSeconds;
        return elapsed >= 0 && elapsed < entry.DurationSeconds;
    }
}
