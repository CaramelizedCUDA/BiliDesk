using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BiliDesk.Helpers;
using BiliDesk.Services.Overlay;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// GPU 弹幕覆盖层的纯逻辑断言(排轨、时间轴求值、时钟外推、命中几何、与 ASS 排轨一致性、字体名解析)。
/// 不创建窗口/D3D 设备, 可在无显示环境跑。
/// </summary>
public class DanmakuGpuScheduleTests
{
    private static DanmakuGpuLayoutOptions Options(double w = 1280, double h = 720, double fontSize = 24,
        double opacity = 0.8, int speed = 2, DanmakuTextEffect effect = DanmakuTextEffect.Off,
        bool colorful = true, double area = 0.25, bool pill = false, double top = 6, double gap = 12) => new()
    {
        CanvasWidth = w,
        CanvasHeight = h,
        FontSize = fontSize,
        Opacity = opacity,
        SpeedLevel = speed,
        Effect = effect,
        Colorful = colorful,
        AreaRatio = area,
        Pill = pill,
        TopOffset = top,
        LaneGap = gap,
    };

    /// <summary>与字号成比例的假测宽器(每个 UTF-16 码元 0.5em; 半粗稍宽)。</summary>
    private static double FakeWidth(string text, bool semiBold, double fontSize = 24)
        => text.Length * fontSize * 0.5 * (semiBold ? 1.05 : 1.0);

    private static List<string> Dialogues(DanmakuAssResult r)
        => r.Text.Split('\n').Where(l => l.StartsWith("Dialogue:", StringComparison.Ordinal)).ToList();

    [Fact]
    public void 滚动弹幕_从右缘外到左缘外_按元素宽含内边距与速度档时长()
    {
        var items = new List<RawDanmaku> { new(1.234, "弹幕", 1, 0xFFFFFF) };
        var measure = (Func<string, bool, double>)((t, b) => FakeWidth(t, b));
        var s = DanmakuGpuSchedule.Build(items, Options(speed: 2), measure);
        var e = Assert.Single(s.Entries);
        Assert.Equal(1.23, e.StartSeconds, 3);            // 按 ASS 口径取整到厘秒
        Assert.Equal(8.0, e.DurationSeconds, 3);          // 档位 2 = 横穿 8 秒
        Assert.False(e.IsFixed);
        Assert.Equal(1280.0, e.X1);
        var textW = FakeWidth("弹幕", false);
        Assert.Equal(textW + 12.0, e.Width, 3);           // 左右各 6 DIP 内边距
        Assert.Equal(-e.Width, e.X2);
        Assert.Equal(6.0, e.Y);
        Assert.Equal(0, s.DroppedCount);
        Assert.Equal(1, s.EventCount);
        // 运动学: 每帧按真实媒体秒现算, 与 DanmakuMotion.RollingX 公式一致
        foreach (var t in new[] { 1.23, 2.5, 4.0, 7.0, 9.23 })
        {
            var elapsed = t - e.StartSeconds;
            var expected = DanmakuMotion.RollingX(1280, e.Width, elapsed, e.DurationSeconds);
            Assert.Equal(expected, DanmakuGpuAnimation.XAt(e, t), 6);
        }
    }

    [Fact]
    public void 相邻时刻滚动_默认能进入下一条泳道_不重叠()
    {
        var items = new List<RawDanmaku>
        {
            new(0.0, "第一条", 1),
            new(0.1, "第二条", 1),
        };
        var s = DanmakuGpuSchedule.Build(items, Options(), (t, b) => FakeWidth(t, b));
        Assert.Equal(2, s.EventCount);
        // 第 2 条不能在 0.1s 时追上第 1 条 → 必须落到另一条泳道(出现护栏).
        Assert.NotEqual(s.Entries[0].Y, s.Entries[1].Y);
    }

    [Fact]
    public void 固定顶底弹幕_槽位避开重叠_底槽从区域底向上排_末尾线性淡出()
    {
        var items = new List<RawDanmaku>
        {
            new(0.0, "顶部一", 5),
            new(0.0, "底部一", 4),
            new(0.5, "顶部二", 5),
        };
        var s = DanmakuGpuSchedule.Build(items, Options(), (t, b) => FakeWidth(t, b));
        Assert.Equal(3, s.EventCount);
        var top1 = s.Entries[0];
        var bottom1 = s.Entries[1];
        var top2 = s.Entries[2];
        Assert.True(top1.IsFixed && top1.IsTop);
        Assert.True(bottom1.IsFixed && !bottom1.IsTop);
        var laneH = DanmakuMotion.LaneHeight(24, false);
        Assert.Equal(6.0, top1.Y, 3);
        Assert.Equal(6.0 + laneH, top2.Y, 3);             // 0.5s 后第一条仍占槽, 第二条进下一槽
        var areaH = 720 * 0.25;
        Assert.Equal(areaH - 6.0 - laneH, bottom1.Y, 3);  // 底槽自下而上
        Assert.Equal((1280 - top1.Width) / 2.0, top1.X1, 3);
        Assert.Equal(top1.X1, top1.X2);
        Assert.Equal(4.0, top1.DurationSeconds, 3);       // 档位 2 固定 4 秒
        // 不淡出阶段保持用户基线; 最后 0.6s 线性淡出; 结束时 0
        Assert.Equal(0.8, DanmakuGpuAnimation.OpacityAt(top1, 0.5, 0.8), 6);
        Assert.Equal(0.8, DanmakuGpuAnimation.OpacityAt(top1, 3.4, 0.8), 6);
        Assert.Equal(0.4, DanmakuGpuAnimation.OpacityAt(top1, 3.7, 0.8), 6);
        Assert.Equal(0.0, DanmakuGpuAnimation.OpacityAt(top1, 4.0, 0.8), 6);
        Assert.Equal(0.8, DanmakuGpuAnimation.OpacityAt(s.Entries[0], 0.5, 0.8), 6);
    }

    [Fact]
    public void 固定槽位占满或滚动泳道全被占时_宁可丢弃也不叠在一起()
    {
        // 区域高度 75px, 单泳道 36px → 只有 2 条泳道。3 条同一时刻的固定弹幕只能放 2 条。
        var opts = Options(h: 300, area: 0.25);   // 75 / 36 = 2 条
        var items = Enumerable.Range(0, 3).Select(i => new RawDanmaku(0, $"顶{i}", 5)).ToList();
        var s = DanmakuGpuSchedule.Build(items, opts, (t, b) => FakeWidth(t, b));
        Assert.Equal(2, s.EventCount);
        Assert.Equal(1, s.DroppedCount);
        // 滚动同理: 只有 2 条泳道, 同一时刻 4 条 → 都进不同泳道且前两条占满时丢掉后两条
        var rolling = Enumerable.Range(0, 4).Select(i => new RawDanmaku(0, $"滚动{i}", 1)).ToList();
        var s2 = DanmakuGpuSchedule.Build(rolling, opts, (t, b) => FakeWidth(t, b));
        Assert.Equal(2, s2.EventCount);
        Assert.Equal(2, s2.DroppedCount);
        Assert.NotEqual(s2.Entries[0].Y, s2.Entries[1].Y);
    }

    [Fact]
    public void 与ASS排轨一致性_稀疏场景下泳道与时间轴一致()
    {
        var items = new List<RawDanmaku>
        {
            new(0.0, "alpha", 1),
            new(0.0, "top", 5),
            new(0.0, "bot", 4),
            new(1.5, "beta", 1),
            new(2.0, "gamma", 1),
            new(3.0, "top2", 5),
            new(4.5, "delta", 1),
        };
        var opts = Options();
        var widthPerChar = 24 * 0.5;
        var ass = DanmakuAssRenderer.Build(items, new DanmakuAssOptions
        {
            CanvasWidth = opts.CanvasWidth, CanvasHeight = opts.CanvasHeight, FontSize = opts.FontSize,
            Opacity = opts.Opacity, SpeedLevel = opts.SpeedLevel, Effect = opts.Effect, Colorful = opts.Colorful,
            AreaRatio = opts.AreaRatio, FontName = DanmakuAssRenderer.SafeFontName, TopOffset = opts.TopOffset, LaneGap = opts.LaneGap,
        }, t => t.Length * widthPerChar);
        var gpu = DanmakuGpuSchedule.Build(items, opts, (t, b) => t.Length * widthPerChar * (b ? 1.03 : 1.0));
        Assert.Equal(ass.EventCount, gpu.EventCount);
        Assert.Equal(ass.DroppedCount, gpu.DroppedCount);
        var assDialogues = Dialogues(ass);
        Assert.Equal(ass.EventCount, assDialogues.Count);
        // 每条事件的开始/时长一致(厘秒量化), 固定弹幕的槽位纵坐标一致
        for (var i = 0; i < items.Count; i++)
        {
            var e = gpu.Entries[i];
            var d = assDialogues[i];
            Assert.Contains($"{FormatAssClock(e.StartSeconds)},{FormatAssClock(e.EndSeconds)}", d);
            if (e.IsFixed && e.IsTop)
            {
                var laneH = DanmakuMotion.LaneHeight(24, false);
                var slot = (int)Math.Round((e.Y - 6.0) / laneH);
                Assert.Contains($"\\an8\\pos640,{6 + slot * laneH:0.###}", d);
            }
            if (e.IsFixed && !e.IsTop)
            {
                var areaH = 720 * 0.25;
                var laneH = DanmakuMotion.LaneHeight(24, false);
                var slot = (int)Math.Round((areaH - 6.0 - laneH - e.Y) / laneH);
                var bottom = Math.Max(6.0, areaH - 6.0 - slot * laneH);
                Assert.Contains($"\\an2\\pos640,{bottom:0.###}", d);
            }
        }
    }

    private static string FormatAssClock(double seconds)
    {
        var cs = (long)Math.Round(seconds * 100);
        var total = cs / 100;
        return $"{total / 3600}:{(total % 3600) / 60:00}:{total % 60:00}.{cs % 100:00}";
    }

    [Fact]
    public void 空文本与乱序输入_稳定排序且不改入参_空列表返回空表()
    {
        var items = new List<RawDanmaku> { new(2.0, "后", 1), new(0.5, "", 1), new(0.0, "先", 1) };
        var snapshot = items.ToArray();
        var s = DanmakuGpuSchedule.Build(items, Options(), (t, b) => FakeWidth(t, b));
        Assert.Equal(snapshot, items);
        Assert.Equal(3, s.InputCount);
        Assert.Equal(2, s.EventCount);
        Assert.Equal(1, s.DroppedCount);
        Assert.Equal("先", s.Entries[0].Text);
        Assert.Equal("后", s.Entries[1].Text);
        Assert.Empty(DanmakuGpuSchedule.Build(Array.Empty<RawDanmaku>(), Options(), (t, b) => 10).Entries);
    }

    [Fact]
    public void 颜色与分段_彩色开关_我的徽标_空降时间点金色半粗下划线()
    {
        var items = new List<RawDanmaku>
        {
            new(0.0, "普通", 1, 0xFF8000),
            new(0.0, "我发的", 1, 0x123456, isMine: true),
            new(0.0, "看这里03:45真的", 1, 0xFFFFFF),
        };
        var s = DanmakuGpuSchedule.Build(items, Options(colorful: true), (t, b) => FakeWidth(t, b));
        var plain = s.Entries[0];
        var mine = s.Entries[1];
        var ts = s.Entries[2];
        var plainRun = Assert.Single(plain.Runs);
        Assert.Equal(0xFF8000u, plainRun.Rgb);
        Assert.False(plainRun.SemiBold);
        Assert.Null(plain.TimestampMs);
        // 关闭彩色: 一律白(但「我」徽标仍是金色)
        var sMono = DanmakuGpuSchedule.Build(new[] { new RawDanmaku(0.0, "普通", 1, 0xFF8000) }, Options(colorful: false), (t, b) => FakeWidth(t, b));
        Assert.Equal(0xFFFFFFu, Assert.Single(Assert.Single(sMono.Entries).Runs).Rgb);
        // 我的弹幕: 第一段是金色半粗的「我 」徽标, 后接正文
        Assert.Equal(2, mine.Runs.Count);
        Assert.Equal("我 ", mine.Runs[0].Text);
        Assert.Equal(DanmakuGpuSchedule.AccentRgb, mine.Runs[0].Rgb);
        Assert.True(mine.Runs[0].SemiBold);
        Assert.Equal(0x123456u, mine.Runs[1].Rgb);
        // 空降时间点: 解析到 03:45 = 225000ms, 那一段单独金色半粗下划线, 前后恢复主色
        Assert.Equal(225000, ts.TimestampMs);
        Assert.Equal(3, ts.Runs.Count);
        Assert.Equal("看这里", ts.Runs[0].Text);
        Assert.Equal(0xFFFFFFu, ts.Runs[0].Rgb);
        Assert.Equal("03:45", ts.Runs[1].Text);
        Assert.Equal(DanmakuGpuSchedule.AccentRgb, ts.Runs[1].Rgb);
        Assert.True(ts.Runs[1].SemiBold);
        Assert.True(ts.Runs[1].Underline);
        Assert.Equal("真的", ts.Runs[2].Text);
        Assert.False(ts.Runs[2].SemiBold);
        // 宽度 = runs 宽度之和(半粗段按半粗测量) + 内边距
        var expectedTextW = FakeWidth("我 ", true) + FakeWidth("我发的", false);
        Assert.Equal(expectedTextW + 12.0, mine.Width, 3);
        Assert.Equal(FakeWidth("我 ", true) + FakeWidth("我发的", false), expectedTextW, 6);
    }

    [Fact]
    public void 胶囊底衬_内边距12与泳道高系数1_9()
    {
        var items = new List<RawDanmaku> { new(0.0, "abc", 1) };
        var s = DanmakuGpuSchedule.Build(items, Options(pill: true), (t, b) => FakeWidth(t, b));
        var e = Assert.Single(s.Entries);
        Assert.Equal(FakeWidth("abc", false) + 24.0, e.Width, 3);
        Assert.Equal(DanmakuMotion.LaneHeight(24, true), e.LaneHeight, 3);
    }

    [Fact]
    public void 命中测试_带时间点弹幕按真实时间算位置_后画者优先_固定淡出末段不可点()
    {
        var items = new List<RawDanmaku>
        {
            new(0.0, "滚动01:00", 1),
            new(0.0, "顶部02:00", 5),
        };
        var s = DanmakuGpuSchedule.Build(items, Options(), (t, b) => FakeWidth(t, b));
        var roll = s.Entries.First(e => !e.IsFixed);
        var fixedE = s.Entries.First(e => e.IsFixed);
        var now = 2.0;
        var x = DanmakuGpuAnimation.XAt(roll, now);
        var y = roll.Y + 10;
        Assert.Equal(60000, roll.TimestampMs);
        Assert.Equal(60000, s.HitTimestamp(now, x + 5, y));
        // 真正按当前时刻的位置命中: 起始位置(2s 之前它还在右缘外)打不中
        Assert.Null(s.HitTimestamp(0.0, x + 5, y + 1));
        Assert.Null(s.HitTimestamp(now, x - 5, y));
        // 固定弹幕在 4s 停留的最后 0.3s 内不再可点, 之前可点
        var fx = fixedE.X1 + 10;
        Assert.Equal(120000, s.HitTimestamp(1.0, fx, fixedE.Y + 10));
        Assert.Null(s.HitTimestamp(3.75, fx, fixedE.Y + 10));
        Assert.Equal(120000, s.HitTimestamp(3.6, fx, fixedE.Y + 10));
    }

    [Fact]
    public void 时钟_外推倍速暂停冻结_与WPF镜像一致()
    {
        var freq = (double)Stopwatch.Frequency;
        var t0 = 1_000_000_000L;
        var running = new DanmakuGpuClockState(12.5, t0, 1.0, true);
        Assert.Equal(14.5, running.MediaSecondsAt(t0 + (long)(freq * 2.0)), 6);
        var fast = running with { Rate = 2.0 };
        Assert.Equal(12.5 + 4.0, fast.MediaSecondsAt(t0 + (long)(freq * 2.0)), 6);
        var frozen = DanmakuGpuClockState.Frozen(15.0);
        Assert.Equal(15.0, frozen.MediaSecondsAt(t0 + (long)(freq * 100.0)), 6);
        // 从 WPF 字段镜像: base=10s, 校准点后已过 500ms, 2x → 此刻应为 11s; 再走 250ms → 11.5s
        const long wallElapsedMs = 2500;
        const long clockStampMs = 2000;
        var nowTs = t0 + (long)(freq * 10.0);
        var mirror = DanmakuGpuClockState.FromWpfMirror(10.0, wallElapsedMs, clockStampMs, 2.0, true, nowTs);
        Assert.Equal(11.0, mirror.MediaSecondsAt(nowTs), 3);
        Assert.Equal(11.5, mirror.MediaSecondsAt(nowTs + (long)(freq * 0.25)), 3);
        // 暂停镜像: 冻结在传入值, 不随时间走
        var paused = DanmakuGpuClockState.FromWpfMirror(11.0, wallElapsedMs, clockStampMs, 2.0, false, nowTs);
        Assert.Equal(11.0, paused.MediaSecondsAt(nowTs + (long)(freq * 99.0)), 6);
    }

    [Fact]
    public void 大时间轴_二分找活跃起点并零分配扫描窗口()
    {
        var items = new List<RawDanmaku>();
        for (var i = 0; i < 2000; i++) items.Add(new RawDanmaku(i * 0.5, $"弹幕{i}", i % 3 == 0 ? 5 : 1));
        var s = DanmakuGpuSchedule.Build(items, Options(), (t, b) => 80);
        var e = s.Entries;
        var now = 250.0;
        var idx = s.LastStartedIndex(now);
        Assert.True(idx >= 0 && idx < e.Count);
        Assert.True(e[idx].StartSeconds <= now);
        if (idx + 1 < e.Count) Assert.True(e[idx + 1].StartSeconds > now);
        var active = 0;
        for (var i = idx; i >= 0 && now - e[i].StartSeconds <= s.MaxDurationSeconds; i--)
            if (DanmakuGpuAnimation.IsVisibleAt(e[i], now)) active++;
        Assert.True(active >= 1);
        Assert.Equal(-1, s.LastStartedIndex(-1.0));
    }

    [Fact]
    public void 字体名解析_内嵌URI与非法字符回退安全字体_逗号栈取首项()
    {
        Assert.Equal("Microsoft YaHei UI", DanmakuGpuFont.ResolveFamilyName(null));
        Assert.Equal("Microsoft YaHei UI", DanmakuGpuFont.ResolveFamilyName(""));
        Assert.Equal("Microsoft YaHei UI", DanmakuGpuFont.ResolveFamilyName("./DouyinSans/#DouyinSans"));
        Assert.Equal("Microsoft YaHei UI", DanmakuGpuFont.ResolveFamilyName("pack://application:,,,/Assets/Fonts#HarmonyOS Sans SC"));
        Assert.Equal("Microsoft YaHei UI", DanmakuGpuFont.ResolveFamilyName("file:C:\\fonts\\x.ttf"));
        Assert.Equal("Arial", DanmakuGpuFont.ResolveFamilyName("Arial, Segoe UI"));
        Assert.Equal("Bad", DanmakuGpuFont.ResolveFamilyName("Bad,{Name"));
        Assert.Equal("Microsoft YaHei UI", DanmakuGpuFont.ResolveFamilyName("Bad{Name"));
        Assert.Equal("Microsoft YaHei UI", DanmakuGpuFont.ResolveFamilyName("Bad\\Name"));
        Assert.Equal("SimHei", DanmakuGpuFont.ResolveFamilyName("SimHei, Microsoft YaHei"));
        Assert.Equal("Arial", DanmakuGpuFont.ResolveFamilyName("  Arial  "));
    }

    [Fact]
    public void 速度档与字号越界_与DanmakuMotion同口径夹取()
    {
        var opts = new DanmakuGpuLayoutOptions { FontSize = 24, SpeedLevel = 99, CanvasWidth = 1280, CanvasHeight = 720 };
        var s = DanmakuGpuSchedule.Build(new[] { new RawDanmaku(0, "x", 1) }, opts, (t, b) => 10);
        Assert.Equal(DanmakuMotion.ScrollSeconds(DanmakuMotion.MaxSpeedLevel), Assert.Single(s.Entries).DurationSeconds, 3);
        Assert.Equal(DanmakuMotion.MaxSpeedLevel, s.Options.SpeedLevel);
        var opts2 = new DanmakuGpuLayoutOptions { FontSize = 24, AreaRatio = 5.0, CanvasWidth = 1280, CanvasHeight = 720 };
        var s2 = DanmakuGpuSchedule.Build(new[] { new RawDanmaku(0, "x", 1) }, opts2, (t, b) => 10);
        Assert.Equal(1.0, s2.Options.AreaRatio, 6);
    }
}
