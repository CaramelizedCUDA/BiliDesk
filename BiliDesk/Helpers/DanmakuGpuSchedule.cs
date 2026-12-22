using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace BiliDesk.Helpers;

/// <summary>
/// GPU 弹幕覆盖层的排轨参数(DIP 逻辑像素, 与 WPF 弹幕层同一坐标口径)。
/// 与 <see cref="DanmakuAssOptions"/> 的差异: 这里全部是 DIP, 不含 DPI 倍率 ——
/// 覆盖层窗口按物理像素建 swapchain, 文字/位置用 DIP 排布, 由 D2D 的 DPI 映射到物理像素。
/// </summary>
public sealed record DanmakuGpuLayoutOptions
{
    /// <summary>画布宽(DIP)。</summary>
    public double CanvasWidth { get; init; } = 1280;
    /// <summary>画布高(DIP)。</summary>
    public double CanvasHeight { get; init; } = 720;
    /// <summary>字号(DIP)。</summary>
    public double FontSize { get; init; } = 24;
    /// <summary>用户基线不透明度 0~1。</summary>
    public double Opacity { get; init; } = 0.8;
    /// <summary>速度档位 0~4, 与 DanmakuMotion 同一口径。</summary>
    public int SpeedLevel { get; init; } = 2;
    /// <summary>文字效果(重墨/描边/45°投影/关)。</summary>
    public DanmakuTextEffect Effect { get; init; } = DanmakuTextEffects.Default;
    /// <summary>是否按原色显示(关 = 一律白)。</summary>
    public bool Colorful { get; init; } = true;
    /// <summary>显示区域占画布高度的比例(0~1)。</summary>
    public double AreaRatio { get; init; } = 0.25;
    /// <summary>胶囊底衬(开启时使用更宽的左右内边距与更高的泳道)。</summary>
    public bool Pill { get; init; } = false;
    /// <summary>顶部/底部留白(DIP)。</summary>
    public double TopOffset { get; init; } = 6;
    /// <summary>同泳道前后两条弹幕的最小安全间距(DIP)。</summary>
    public double LaneGap { get; init; } = 12;
}

/// <summary>一段同色/同字重的文字(我 徽标、空降时间点、正文各成一段)。</summary>
public readonly record struct DanmakuGpuRun(string Text, uint Rgb, bool SemiBold, bool Underline);

/// <summary>排好轨的一条 GPU 弹幕: 起始/结束媒体秒、目标几何与分段着色。</summary>
public sealed class DanmakuGpuEntry
{
    public int Id { get; init; }
    public string Text { get; init; } = "";
    public int Mode { get; init; }
    /// <summary>带空降时间点时的目标毫秒(点击命中用), 否则 null。</summary>
    public long? TimestampMs { get; init; }
    public bool IsMine { get; init; }
    /// <summary>固定弹幕(顶/底)。</summary>
    public bool IsFixed { get; init; }
    /// <summary>顶部固定(mode 5); 底部固定为 false。</summary>
    public bool IsTop { get; init; }
    /// <summary>在媒体时间轴上的上屏时刻(秒, 已按 ASS 口径取整到厘秒)。</summary>
    public double StartSeconds { get; init; }
    /// <summary>停留/滚动时长(秒)。</summary>
    public double DurationSeconds { get; init; }
    public double EndSeconds => StartSeconds + DurationSeconds;
    /// <summary>滚动起始左缘(画布宽); 固定弹幕是居中后的左缘。</summary>
    public double X1 { get; init; }
    /// <summary>滚动终点左缘(-元素宽); 固定弹幕等于 X1。</summary>
    public double X2 { get; init; }
    /// <summary>上缘(DIP, 泳道顶)。</summary>
    public double Y { get; init; }
    /// <summary>元素总宽(DIP, 含左右内边距; 决定滚动终点与命中框)。</summary>
    public double Width { get; init; }
    /// <summary>泳道高(DIP)。</summary>
    public double LaneHeight { get; init; }
    public IReadOnlyList<DanmakuGpuRun> Runs { get; init; } = Array.Empty<DanmakuGpuRun>();
}

/// <summary>
/// GPU 弹幕覆盖层的纯逻辑排轨器(不依赖 WPF/mpv/D3D, 可单测)。
///
/// 排轨规则与 <see cref="DanmakuAssRenderer"/> 一致(滚动泳道/固定槽位/前后间距/厘秒量化),
/// 但输出的是可按任意显示刷新率实时求值的"时间轴条目":
///   位置 = f(当前媒体时间, 条目 StartSeconds/DurationSeconds), 与视频帧率解耦。
/// 宽度由调用方注入测量委托(生产为 DirectWrite 实测; DIP 坐标, 不含左右内边距),
/// 元素宽 = 文本宽 + 左右内边距(无胶囊各 6 DIP, 胶囊各 12 DIP)。
/// </summary>
public sealed class DanmakuGpuSchedule
{
    public const double PlainPaddingX = 6.0;
    public const double PillPaddingX = 12.0;
    public const double FixedFadeSeconds = 0.6;
    /// <summary>金色: 自己的弹幕徽标/空降时间点(#FFD566)。</summary>
    public const uint AccentRgb = 0xFFD566;

    public DanmakuGpuLayoutOptions Options { get; private init; } = new();
    public IReadOnlyList<DanmakuGpuEntry> Entries { get; private init; } = Array.Empty<DanmakuGpuEntry>();
    public int InputCount { get; private init; }
    public int EventCount { get; private init; }
    public int DroppedCount { get; private init; }
    /// <summary>单条弹幕最大停留时长(秒); 渲染线程按它决定回看多远的条目。</summary>
    public double MaxDurationSeconds { get; private init; } = 8.0;

    /// <summary>
    /// 排轨入口。items 不要求有序(乱序时稳定排序, 不修改入参); measure 返回纯文本宽度(DIP),
    /// 参数为(文本, 是否半粗)。measure 为 null 时用内置估算(仅兜底/单测)。
    /// </summary>
    public static DanmakuGpuSchedule Build(IReadOnlyList<RawDanmaku> items,
        DanmakuGpuLayoutOptions options, Func<string, bool, double>? measure = null)
    {
        if (items == null) throw new ArgumentNullException(nameof(items));
        if (options == null) throw new ArgumentNullException(nameof(options));

        var w = options.CanvasWidth > 0 ? options.CanvasWidth : 1280;
        var h = options.CanvasHeight > 0 ? options.CanvasHeight : 720;
        var fontSize = options.FontSize > 0 ? options.FontSize : 24;
        var areaRatio = Math.Clamp(options.AreaRatio, 0.05, 1.0);
        var level = Math.Clamp(options.SpeedLevel, DanmakuMotion.MinSpeedLevel, DanmakuMotion.MaxSpeedLevel);
        var publish = options with { CanvasWidth = w, CanvasHeight = h, FontSize = fontSize, AreaRatio = areaRatio, SpeedLevel = level };
        var scrollSeconds = Math.Round(DanmakuMotion.ScrollSeconds(level), 2);
        var fixedSeconds = Math.Round(DanmakuMotion.FixedSeconds(level), 2);
        var laneHeight = DanmakuMotion.LaneHeight(fontSize, options.Pill);
        var laneCount = Math.Max(1, (int)(h * areaRatio / laneHeight));
        var topOffset = options.TopOffset;
        var laneGap = options.LaneGap > 0 ? options.LaneGap : 12.0;
        var areaHeight = h * areaRatio;
        var padX = options.Pill ? PillPaddingX : PlainPaddingX;
        Func<string, bool, double> measureSafe = measure ?? ((text, semiBold) =>
            DanmakuAssRenderer.EstimateWidth(text, fontSize) * (semiBold ? 1.03 : 1.0));

        IReadOnlyList<RawDanmaku> list = items;
        var sorted = true;
        for (var i = 1; i < items.Count; i++)
        {
            if (items[i].Time < items[i - 1].Time) { sorted = false; break; }
        }
        if (!sorted) list = items.OrderBy(x => x.Time).ToList();

        var laneFreeAt = new double[laneCount];
        var laneLastWidth = new double[laneCount];
        var topSlots = new List<(double until, int slot)>(laneCount);
        var bottomSlots = new List<(double until, int slot)>(laneCount);
        var entries = new List<DanmakuGpuEntry>(Math.Min(list.Count, 4096));
        var dropped = 0;
        var nextId = 0;

        foreach (var item in list)
        {
            var text = item.Text;
            if (string.IsNullOrEmpty(text)) { dropped++; continue; }

            var startCs = Math.Max(0L, (long)Math.Round(item.Time * 100.0));
            var startSec = startCs / 100.0;
            var mode = item.Mode;
            var fixedTop = mode == 5;
            var fixedBottom = mode == 4;
            var isFixed = fixedTop || fixedBottom;
            var durSec = isFixed ? fixedSeconds : scrollSeconds;

            var hasTimestamp = TimestampParser.TryFindFirst(text, out var tsSpan);
            long? tsMs = hasTimestamp ? tsSpan.Milliseconds : null;
            if (hasTimestamp && tsMs <= 0) tsMs = null;

            var useColor = options.Colorful && item.Color != 0 && item.Color != 0xFFFFFF;
            var mainRgb = useColor ? item.Color : 0xFFFFFFu;
            var runs = BuildRuns(text, mainRgb, item.IsMine, hasTimestamp, tsSpan);
            double textWidth = 0;
            for (var r = 0; r < runs.Count; r++)
            {
                var run = runs[r];
                if (run.Text.Length == 0) continue;
                double mw;
                try { mw = measureSafe(run.Text, run.SemiBold); }
                catch { mw = DanmakuAssRenderer.EstimateWidth(run.Text, fontSize); }
                if (double.IsNaN(mw) || double.IsInfinity(mw) || mw < 0) mw = DanmakuAssRenderer.EstimateWidth(run.Text, fontSize);
                textWidth += mw;
            }
            var width = Math.Max(1.0, textWidth) + padX * 2.0;

            if (isFixed)
            {
                var table = fixedTop ? topSlots : bottomSlots;
                for (var i = table.Count - 1; i >= 0; i--)
                {
                    if (table[i].until <= startSec) table.RemoveAt(i);
                }
                var slot = -1;
                for (var s = 0; s < laneCount; s++)
                {
                    var used = false;
                    for (var k = 0; k < table.Count; k++)
                    {
                        if (table[k].slot == s) { used = true; break; }
                    }
                    if (!used) { slot = s; break; }
                }
                if (slot < 0) { dropped++; continue; }
                table.Add((startSec + fixedSeconds, slot));
                double top;
                if (fixedTop) top = topOffset + slot * laneHeight;
                else top = Math.Max(topOffset, areaHeight - topOffset - (slot + 1) * laneHeight);
                var left = (w - width) / 2.0;
                entries.Add(new DanmakuGpuEntry
                {
                    Id = nextId++,
                    Text = text,
                    Mode = mode,
                    TimestampMs = tsMs,
                    IsMine = item.IsMine,
                    IsFixed = true,
                    IsTop = fixedTop,
                    StartSeconds = startSec,
                    DurationSeconds = fixedSeconds,
                    X1 = left,
                    X2 = left,
                    Y = top,
                    Width = width,
                    LaneHeight = laneHeight,
                    Runs = runs,
                });
            }
            else
            {
                // 泳道分配与 DanmakuAssRenderer 同一套规则: 先用已腾空的泳道;
                // 否则看仍在占用的泳道里, 前一条的右缘是否已留出 laneGap 的安全距离。
                var bestLane = -1;
                var bestFreeAt = double.MaxValue;
                for (var i = 0; i < laneCount; i++)
                {
                    var freeAt = laneFreeAt[i];
                    if (freeAt <= startSec)
                    {
                        bestLane = i;
                        bestFreeAt = freeAt;
                        break;
                    }
                    if (freeAt >= bestFreeAt) continue;
                    var remaining = freeAt - startSec;
                    var prevWidth = laneLastWidth[i] > 0 ? laneLastWidth[i] : width;
                    var prevSpeed = (w + prevWidth) / scrollSeconds;
                    var prevElapsed = scrollSeconds - remaining;
                    var prevLeft = w - prevElapsed * prevSpeed;
                    if (prevLeft + prevWidth + laneGap <= w)
                    {
                        bestLane = i;
                        bestFreeAt = freeAt;
                    }
                }
                if (bestLane < 0) { dropped++; continue; }
                laneFreeAt[bestLane] = startSec + scrollSeconds;
                laneLastWidth[bestLane] = width;
                var y = topOffset + bestLane * laneHeight;
                entries.Add(new DanmakuGpuEntry
                {
                    Id = nextId++,
                    Text = text,
                    Mode = mode,
                    TimestampMs = tsMs,
                    IsMine = item.IsMine,
                    IsFixed = false,
                    IsTop = false,
                    StartSeconds = startSec,
                    DurationSeconds = scrollSeconds,
                    X1 = w,
                    X2 = -width,
                    Y = y,
                    Width = width,
                    LaneHeight = laneHeight,
                    Runs = runs,
                });
            }
        }

        return new DanmakuGpuSchedule
        {
            Options = publish,
            Entries = entries,
            InputCount = list.Count,
            EventCount = entries.Count,
            DroppedCount = dropped,
            MaxDurationSeconds = Math.Max(scrollSeconds, fixedSeconds) + 0.05,
        };
    }

    private static List<DanmakuGpuRun> BuildRuns(string text, uint mainRgb, bool mine,
        bool hasTimestamp, TimestampParser.TimestampSpan ts)
    {
        var runs = new List<DanmakuGpuRun>(4);
        if (mine) runs.Add(new DanmakuGpuRun("我 ", AccentRgb, SemiBold: true, Underline: false));
        if (hasTimestamp)
        {
            if (ts.Start > 0) runs.Add(new DanmakuGpuRun(text[..ts.Start], mainRgb, false, false));
            runs.Add(new DanmakuGpuRun(text.Substring(ts.Start, ts.Length), AccentRgb, true, true));
            var tail = ts.Start + ts.Length;
            if (tail < text.Length) runs.Add(new DanmakuGpuRun(text[tail..], mainRgb, false, false));
        }
        else
        {
            runs.Add(new DanmakuGpuRun(text, mainRgb, false, false));
        }
        return runs;
    }

    /// <summary>上屏时刻 &lt;= now 的最后一条下标(找不到返回 -1)。按 StartSeconds 升序二分。</summary>
    public int LastStartedIndex(double nowSeconds)
    {
        var entries = Entries;
        int lo = 0, hi = entries.Count;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (entries[mid].StartSeconds <= nowSeconds) lo = mid + 1;
            else hi = mid;
        }
        return lo - 1;
    }

    /// <summary>
    /// 空降时间点命中(与 WPF/ASS 版同一手势语义): 倒序判定可见条目(后画在上),
    /// 固定弹幕淡出到几乎不可见(剩余 &lt;0.3s)后不再可点。坐标为弹幕层 DIP。
    /// </summary>
    public long? HitTimestamp(double nowSeconds, double x, double y)
    {
        var entries = Entries;
        var idx = LastStartedIndex(nowSeconds);
        for (var i = idx; i >= 0; i--)
        {
            var e = entries[i];
            if (nowSeconds - e.StartSeconds > MaxDurationSeconds) break;
            if (e.TimestampMs is not { } ts) continue;
            var elapsed = nowSeconds - e.StartSeconds;
            if (elapsed < 0 || elapsed > e.DurationSeconds) continue;
            if (e.IsFixed && e.DurationSeconds - elapsed < 0.3) continue;
            var left = DanmakuGpuAnimation.XAt(e, nowSeconds);
            if (x < left || x > left + e.Width) continue;
            if (y < e.Y || y > e.Y + e.LaneHeight) continue;
            return ts;
        }
        return null;
    }
}
