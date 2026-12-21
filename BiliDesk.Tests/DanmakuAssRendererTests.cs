using System;
using System.Collections.Generic;
using System.Linq;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// VOD 弹幕 ASS 生成器的纯逻辑断言(渲染/排轨/转义/参数映射)。不启动 mpv、不依赖 WPF。
/// </summary>
public class DanmakuAssRendererTests
{
    private static DanmakuAssOptions Options(double w = 1280, double h = 720, double fontSize = 24,
        double opacity = 0.45, int speed = 2, DanmakuTextEffect effect = DanmakuTextEffect.Off,
        bool colorful = true, double area = 0.25, double top = 6, double gap = 12) => new()
    {
        CanvasWidth = w,
        CanvasHeight = h,
        FontSize = fontSize,
        Opacity = opacity,
        SpeedLevel = speed,
        Effect = effect,
        Colorful = colorful,
        AreaRatio = area,
        FontName = DanmakuAssRenderer.SafeFontName,
        TopOffset = top,
        LaneGap = gap,
    };

    private static List<string> Dialogues(DanmakuAssResult r)
        => r.Text.Split('\n').Where(l => l.StartsWith("Dialogue:", StringComparison.Ordinal)).ToList();

    /// <summary>数出未被反斜杠转义的 '{'(真正的 ASS override 块开头)。</summary>
    private static int RawOpenBraces(string s)
    {
        var n = 0;
        for (var i = 0; i < s.Length; i++)
            if (s[i] == '{' && (i == 0 || s[i - 1] != '\\')) n++;
        return n;
    }

    [Fact]
    public void 滚动弹幕_使用an7与move从右缘外到左缘外_时长取速度档()
    {
        var items = new List<RawDanmaku> { new(1.234, "弹幕", 1, 0xFFFFFF) };
        var r = DanmakuAssRenderer.Build(items, Options(effect: DanmakuTextEffect.Off), _ => 100);
        Assert.Equal(1, r.EventCount);
        Assert.Contains("PlayResX: 1280", r.Text);
        Assert.Contains("PlayResY: 720", r.Text);
        Assert.Contains("[V4+ Styles]", r.Text);
        Assert.Contains("[Events]", r.Text);
        var d = Assert.Single(Dialogues(r));
        // Time=1.234 取整到厘秒 1.23; 速度档 2 = 横穿 8 秒 → End 9.23。
        Assert.StartsWith("Dialogue: 0,0:00:01.23,0:00:09.23,Dm,,0,0,0,,", d);
        // 左上对齐, 从右缘外(x=1280)匀速移到左缘外(x=-文本宽 100), 动画时长 8000ms。
        Assert.Contains("\\an7\\move(1280,6,-100,6,0,8000)", d);
        Assert.Contains("\\fs24", d);
        Assert.Contains("\\c&HFFFFFF&", d);
        Assert.Equal("", r.DroppedCount == 0 ? "" : "unexpected-drop");
    }

    [Fact]
    public void 颜色_B站RRGGBB转ASS的BGR_关闭彩色一律白()
    {
        Assert.Equal("0080FF", DanmakuAssRenderer.ToAssColor(0xFF8000));
        Assert.Equal("66D5FF", DanmakuAssRenderer.ToAssColor(0xFFD566));
        Assert.Equal("FFFFFF", DanmakuAssRenderer.ToAssColor(0xFFFFFF));
        var items = new List<RawDanmaku> { new(1, "彩色", 1, 0xFF8000) };
        var on = Assert.Single(Dialogues(DanmakuAssRenderer.Build(items, Options(colorful: true), _ => 100)));
        Assert.Contains("\\c&H0080FF&}", on);
        // 关彩色: 虽然条目本身是彩色的, 也要按白渲染(与 WPF 的 DanmakuBrush 同口径)。
        var off = Assert.Single(Dialogues(DanmakuAssRenderer.Build(items, Options(colorful: false), _ => 100)));
        Assert.Contains("\\c&HFFFFFF&}", off);
        Assert.DoesNotContain("0080FF", off);
    }

    [Fact]
    public void 不透明度映射为ASS的alpha_越界值被夹取()
    {
        var items = new List<RawDanmaku> { new(1, "透明度", 1) };
        // 0.45 → alpha = 255 - round(0.45×255) = 255-115 = 140 = 0x8C(与用户设置一致)。
        var d = Assert.Single(Dialogues(DanmakuAssRenderer.Build(items, Options(opacity: 0.45), _ => 100)));
        Assert.Contains("\\alpha&H8C&", d);
        var clear = Assert.Single(Dialogues(DanmakuAssRenderer.Build(items, Options(opacity: 1.0), _ => 100)));
        Assert.Contains("\\alpha&H00&", clear);
        var clampedLow = Assert.Single(Dialogues(DanmakuAssRenderer.Build(items, Options(opacity: -1), _ => 100)));
        Assert.Contains("\\alpha&HFF&", clampedLow);
        var clampedHigh = Assert.Single(Dialogues(DanmakuAssRenderer.Build(items, Options(opacity: 5), _ => 100)));
        Assert.Contains("\\alpha&H00&", clampedHigh);
    }

    [Fact]
    public void 四档文字效果_映射为bord与shad语义()
    {
        var items = new List<RawDanmaku> { new(1, "效果", 1) };
        // 重墨: 外扩厚度 max(1.8, 24×0.09)=2.16; 无投影。
        var heavy = Assert.Single(Dialogues(DanmakuAssRenderer.Build(items, Options(effect: DanmakuTextEffect.HeavyInk), _ => 100)));
        Assert.Contains("\\bord2.16\\shad0", heavy);
        Assert.Contains("\\3c&H000000&", heavy);
        // 描边: max(1.0, 24×0.05)=1.2。
        var outline = Assert.Single(Dialogues(DanmakuAssRenderer.Build(items, Options(effect: DanmakuTextEffect.Outline), _ => 100)));
        Assert.Contains("\\bord1.2\\shad0", outline);
        // 45°投影: bord0, shad = max(1.2, 24×0.075)=1.8, 阴影 alpha 叠加用户不透明度。
        var shadow = Assert.Single(Dialogues(DanmakuAssRenderer.Build(items, Options(effect: DanmakuTextEffect.Shadow45, opacity: 0.45), _ => 100)));
        Assert.Contains("\\bord0\\shad1.8", shadow);
        // 合成阴影 alpha = 255 - round(0.45×180) = 255-81 = 174 = 0xAE。
        Assert.Contains("\\4a&HAE&", shadow);
        var off = Assert.Single(Dialogues(DanmakuAssRenderer.Build(items, Options(effect: DanmakuTextEffect.Off), _ => 100)));
        Assert.Contains("\\bord0\\shad0", off);
    }

    [Fact]
    public void 顶部与底部固定弹幕_用an8与an2定位并淡出_时长取固定档()
    {
        var items = new List<RawDanmaku>
        {
            new(2.0, "顶部", 5),
            new(2.0, "底部", 4),
        };
        var r = DanmakuAssRenderer.Build(items, Options(fontSize: 24, effect: DanmakuTextEffect.Off), _ => 100);
        Assert.Equal(2, r.EventCount);
        var lines = Dialogues(r);
        var top = lines.Single(l => l.Contains("顶部"));
        var bottom = lines.Single(l => l.Contains("底部"));
        // 固定档 2 = 停留 4 秒 → End 6.0。
        Assert.StartsWith("Dialogue: 0,0:00:02.00,0:00:06.00,Dm,,0,0,0,,", top);
        // 顶部槽位 0: y = TopOffset 6; 水平居中 x = 1280/2 = 640; 最后 0.6s 淡出。
        Assert.Contains("\\an8\\pos640,6", top);
        Assert.Contains("\\fad(0,600)", top);
        // 底部槽位 0: y = areaHeight(180) - TopOffset(6) = 174(底部锚点)。
        Assert.Contains("\\an2\\pos640,174", bottom);
        Assert.Contains("\\fad(0,600)", bottom);
        Assert.DoesNotContain("\\move", top);
        Assert.DoesNotContain("\\move", bottom);
    }

    [Fact]
    public void 文本转义_大括号与换行与反斜杠都不能注入ASS控制符()
    {
        Assert.Equal("a\\{b\\}c", DanmakuAssRenderer.EscapeText("a{b}c"));
        Assert.Equal("第一行\\N第二行", DanmakuAssRenderer.EscapeText("第一行\n第二行"));
        Assert.Equal("第一行\\N第二行", DanmakuAssRenderer.EscapeText("第一行\r\n第二行"));
        // 字面反斜杠后插入 U+2060 WORD JOINER, 打断 \N / \h / \{ 等控制序列。
        var literal = DanmakuAssRenderer.EscapeText("a\\Nb");
        Assert.Contains("\\\u2060N", literal);
        // 逗号在 Dialogue 的 Text 字段里是普通字符, 不需要转义(避免把正常弹幕改坏)。
        Assert.Equal("你好,世界", DanmakuAssRenderer.EscapeText("你好,世界"));
        // 注入样本: 输出的 override 块只会有生成器自己写的那一段, 不会多出恶意 \fs999。
        var items = new List<RawDanmaku> { new(1, "{\\fs999\\c&H0000FF&}伪造", 1) };
        var d = Assert.Single(Dialogues(DanmakuAssRenderer.Build(items, Options(effect: DanmakuTextEffect.Off), _ => 100)));
        // 正文里的 '{' 已被转义为 '\{'; 整条 Dialogue 只剩生成器自己的 1 个 override 块开头。
        Assert.Equal(1, RawOpenBraces(d));
        var escaped = DanmakuAssRenderer.EscapeText("{\\fs999\\c&H0000FF&}伪造");
        Assert.StartsWith("\\{\\\u2060fs999\\\u2060c&H0000FF&\\}伪造", escaped);
    }

    [Fact]
    public void 排轨_同时刻滚动弹幕分配到不同泳道_无可用泳道则丢弃()
    {
        // 5 条同时刻应分别落到 5 条泳道: y = 6 + lane×36(fontSize 24 × 1.5)。
        var five = Enumerable.Range(0, 5).Select(i => new RawDanmaku(1.0, "弹幕" + i, 1)).ToList();
        var r = DanmakuAssRenderer.Build(five, Options(fontSize: 24, effect: DanmakuTextEffect.Off), _ => 100);
        Assert.Equal(5, r.EventCount);
        Assert.Equal(0, r.DroppedCount);
        var lines = Dialogues(r);
        foreach (var (y, lane) in new[] { (6.0, 0), (42.0, 1), (78.0, 2), (114.0, 3), (150.0, 4) })
            Assert.Contains(lines, l => l.Contains($"\\move(1280,{y:0.###},-100,{y:0.###},0,8000)"));
        // 8 条同时刻: 只有 5 条泳道可用, 其余 3 条丢弃(宁缺勿叠)。
        var eight = Enumerable.Range(0, 8).Select(i => new RawDanmaku(1.0, "弹幕" + i, 1)).ToList();
        var r8 = DanmakuAssRenderer.Build(eight, Options(fontSize: 24, effect: DanmakuTextEffect.Off), _ => 100);
        Assert.Equal(5, r8.EventCount);
        Assert.Equal(3, r8.DroppedCount);
        Assert.Equal(8, r8.InputCount);
    }

    [Fact]
    public void 排轨_同泳道在横穿时长结束后可复用_固定槽位过期后也可复用()
    {
        var rolling = new List<RawDanmaku>
        {
            new(1.0, "第一条", 1),
            new(9.5, "第二条", 1), // 第一条 Start=1.0 横穿 8s → 9.0 结束, 9.5 时泳道 0 已空
        };
        var r = DanmakuAssRenderer.Build(rolling, Options(fontSize: 24, effect: DanmakuTextEffect.Off), _ => 100);
        var lines = Dialogues(r);
        Assert.Equal(2, r.EventCount);
        // 两条都回到第一条泳道 y=6。
        Assert.All(lines, l => Assert.Contains("\\move(1280,6,-100,6,0,8000)", l));

        var fixedItems = new List<RawDanmaku> { new(1.0, "顶一", 5) };
        // 槽位占用固定 4 秒: 5.5s 时槽位 0 已过期, 应再次拿到 y=6。
        fixedItems.Add(new RawDanmaku(5.5, "顶二", 5));
        var rf = DanmakuAssRenderer.Build(fixedItems, Options(fontSize: 24, effect: DanmakuTextEffect.Off), _ => 100);
        Assert.Equal(2, rf.EventCount);
        Assert.All(Dialogues(rf), l => Assert.Contains("\\an8\\pos640,6", l));
    }

    [Fact]
    public void 固定弹幕槽位用满后丢弃_不重叠()
    {
        var six = Enumerable.Range(0, 6).Select(i => new RawDanmaku(1.0, "顶" + i, 5)).ToList();
        var r = DanmakuAssRenderer.Build(six, Options(fontSize: 24, effect: DanmakuTextEffect.Off), _ => 100);
        Assert.Equal(5, r.EventCount);
        Assert.Equal(1, r.DroppedCount);
        var lines = Dialogues(r);
        // 五条分别落在 5 个不同槽位: y = 6 + slot×36。
        foreach (var y in new[] { 6, 42, 78, 114, 150 })
            Assert.Contains(lines, l => l.Contains("\\an8\\pos640," + y));
    }

    [Fact]
    public void 空列表_不产生事件_仍带完整ASS头()
    {
        var r = DanmakuAssRenderer.Build(Array.Empty<RawDanmaku>(), Options());
        Assert.Equal(0, r.EventCount);
        Assert.Equal(0, r.InputCount);
        Assert.Equal(0, r.DroppedCount);
        Assert.Contains("[Script Info]", r.Text);
        Assert.Contains("[Events]", r.Text);
        Assert.DoesNotContain("Dialogue:", r.Text);
    }

    [Fact]
    public void 参数变化生成不同脚本_字号透明度速度效果区域颜色与字体都生效()
    {
        var items = new List<RawDanmaku> { new(1.0, "参数", 1) };
        string One(DanmakuAssOptions o) => Assert.Single(Dialogues(DanmakuAssRenderer.Build(items, o, _ => 100)));
        var baseline = One(Options(effect: DanmakuTextEffect.HeavyInk));
        Assert.NotEqual(baseline, One(Options(fontSize: 32, effect: DanmakuTextEffect.HeavyInk)));
        Assert.NotEqual(baseline, One(Options(opacity: 0.9, effect: DanmakuTextEffect.HeavyInk)));
        // 速度档 4 = 5 秒横穿(213 是固定档的细节, 滚动只变动画时长/End)。
        var fast = One(Options(speed: 4, effect: DanmakuTextEffect.HeavyInk));
        Assert.NotEqual(baseline, fast);
        Assert.Contains("0,5000)", fast);
        Assert.NotEqual(baseline, One(Options(effect: DanmakuTextEffect.Shadow45)));
        // 彩色开关: 同一条彩色弹幕在开/关彩色时生成的脚本不同。
        var colored = new List<RawDanmaku> { new(1.0, "彩色", 1, 0x00FF00) };
        Assert.NotEqual(
            DanmakuAssRenderer.Build(colored, Options(colorful: true, effect: DanmakuTextEffect.Off), _ => 100).Text,
            DanmakuAssRenderer.Build(colored, Options(colorful: false, effect: DanmakuTextEffect.Off), _ => 100).Text);
        // 字体名进 \fn 与样式。
        var otherFont = One(Options(effect: DanmakuTextEffect.HeavyInk) with { FontName = "SimHei" });
        Assert.Contains("\\fnSimHei", otherFont);
        // 显示区域 25% → 50%: 同刻 8 条时可用泳道 5 → 10, 丢弃数变化。
        var eight = Enumerable.Range(0, 8).Select(i => new RawDanmaku(1.0, "区" + i, 1)).ToList();
        var r25 = DanmakuAssRenderer.Build(eight, Options(area: 0.25, effect: DanmakuTextEffect.Off), _ => 100);
        var r50 = DanmakuAssRenderer.Build(eight, Options(area: 0.50, effect: DanmakuTextEffect.Off), _ => 100);
        Assert.Equal(5, r25.EventCount);
        Assert.Equal(8, r50.EventCount);
        // 不透明度不同的脚本文本必须不同。
        Assert.NotEqual(
            DanmakuAssRenderer.Build(items, Options(opacity: 0.2, effect: DanmakuTextEffect.Off), _ => 100).Text,
            DanmakuAssRenderer.Build(items, Options(opacity: 0.8, effect: DanmakuTextEffect.Off), _ => 100).Text);
    }

    [Fact]
    public void 自己的弹幕带金色我徽标_空降时间点用金色粗体下划线分段()
    {
        var mine = Assert.Single(Dialogues(DanmakuAssRenderer.Build(
            new List<RawDanmaku> { new(1, "测试", 1, 0xFFFFFF, isMine: true) }, Options(effect: DanmakuTextEffect.Off), _ => 100)));
        Assert.Contains("{\\c&H66D5FF&\\b1}我 {", mine);
        Assert.EndsWith("}测试", mine);

        var jump = Assert.Single(Dialogues(DanmakuAssRenderer.Build(
            new List<RawDanmaku> { new(1, "空降 03:45 好看", 1) }, Options(colorful: false, effect: DanmakuTextEffect.Off), _ => 100)));
        Assert.Contains("{\\c&H66D5FF&\\b1\\u1}03:45", jump);
        Assert.Contains("{\\b0\\u0\\c&HFFFFFF&}", jump);
        Assert.Contains("空降 ", jump);
        Assert.EndsWith("} 好看", jump);
    }

    [Fact]
    public void 字体会解析_内置或URI字体回退系统雅黑_系统回退栈只取主字体()
    {
        Assert.Equal(DanmakuAssRenderer.SafeFontName, DanmakuAssRenderer.ResolveFontName(null));
        Assert.Equal(DanmakuAssRenderer.SafeFontName, DanmakuAssRenderer.ResolveFontName(""));
        Assert.Equal(DanmakuAssRenderer.SafeFontName, DanmakuAssRenderer.ResolveFontName("./DouyinSans/#DouyinSans, ./HarmonyOS/#HarmonyOS Sans SC, Microsoft YaHei UI"));
        Assert.Equal(DanmakuAssRenderer.SafeFontName, DanmakuAssRenderer.ResolveFontName("file:abc"));
        Assert.Equal("Microsoft YaHei UI", DanmakuAssRenderer.ResolveFontName("Microsoft YaHei UI, Microsoft YaHei, Tahoma"));
        Assert.Equal("Arial", DanmakuAssRenderer.ResolveFontName(" Arial , Microsoft YaHei UI"));
        Assert.Equal(DanmakuAssRenderer.SafeFontName, DanmakuAssRenderer.ResolveFontName("bad{font"));
        Assert.Equal(DanmakuAssRenderer.SafeFontName, DanmakuAssRenderer.ResolveFontName("bad\\font"));
    }

    [Fact]
    public void osd尺寸解析_取画面矩形扣除黑边_非法输入回退false()
    {
        var json = "{\"w\":1280,\"h\":800,\"par\":1.000000,\"aspect\":1.600000,\"mt\":40,\"mb\":40,\"ml\":0,\"mr\":0}";
        Assert.True(DanmakuAssViewport.TryParseOsdDimensions(json, out var w, out var h, out var ml, out var mr, out var mt, out var mb));
        Assert.Equal(1280, w);
        Assert.Equal(800, h);
        Assert.Equal(0, ml);
        Assert.Equal(0, mr);
        Assert.Equal(40, mt);
        Assert.Equal(40, mb);
        Assert.False(DanmakuAssViewport.TryParseOsdDimensions(null, out _, out _, out _, out _, out _, out _));
        Assert.False(DanmakuAssViewport.TryParseOsdDimensions("not json", out _, out _, out _, out _, out _, out _));
        Assert.False(DanmakuAssViewport.TryParseOsdDimensions("{\"w\":1280,\"h\":720,\"mt\":400,\"mb\":400}", out _, out _, out _, out _, out _, out _));
    }

    [Fact]
    public void 大量弹幕_生成不抛异常且排轨有上限()
    {
        // 不做耗时断言(避免脆); 只确认 5000 条在纯逻辑+估算宽度下可正常生成, 且同刻不会无限叠加。
        var items = new List<RawDanmaku>(5000);
        for (var i = 0; i < 5000; i++) items.Add(new RawDanmaku(i * 0.05, "弹幕" + i, i % 13 == 0 ? 5 : 1));
        var r = DanmakuAssRenderer.Build(items, Options(effect: DanmakuTextEffect.HeavyInk));
        Assert.True(r.EventCount > 1000);
        Assert.Equal(items.Count, r.InputCount);
        Assert.Equal(items.Count, r.EventCount + r.DroppedCount);
        Assert.Equal(r.EventCount, Dialogues(r).Count);
    }

    [Fact]
    public void 时间点命中元数据_滚动与固定弹幕都给出脚本几何()
    {
        var items = new List<RawDanmaku>
        {
            new(1.0, "空降 03:45 好看", 1),
            new(2.0, "顶部 01:02", 5),
            new(2.0, "没有时间点的弹幕", 1),
        };
        var r = DanmakuAssRenderer.Build(items, Options(fontSize: 24, effect: DanmakuTextEffect.Off), _ => 100);
        Assert.Equal(3, r.EventCount);
        // 只有带时间点的两条产生命中框(03:45 = 225000ms, 01:02 = 62000ms)。
        Assert.Equal(2, r.Hits.Count);
        var roll = r.Hits[0];
        Assert.Equal(225000, roll.TimestampMs);
        Assert.False(roll.IsFixed);
        Assert.Equal(1.0, roll.StartSeconds, 6);
        Assert.Equal(8.0, roll.DurationSeconds, 6);
        Assert.Equal(1280.0, roll.X1, 6);
        Assert.Equal(-100.0, roll.X2, 6);
        Assert.Equal(6.0, roll.Y, 6);
        Assert.Equal(100.0, roll.Width, 6);
        Assert.Equal(36.0, roll.LaneHeight, 6);
        var top = r.Hits[1];
        Assert.Equal(62000, top.TimestampMs);
        Assert.True(top.IsFixed);
        Assert.Equal(2.0, top.StartSeconds, 6);
        Assert.Equal(4.0, top.DurationSeconds, 6);
        // 顶部固定弹幕水平居中: x = (1280-100)/2 = 590, y = 槽位 0 顶部 = 6。
        Assert.Equal(590.0, top.X1, 6);
        Assert.Equal(590.0, top.X2, 6);
        Assert.Equal(6.0, top.Y, 6);
        Assert.Equal(100.0, top.Width, 6);
        // 没有时间点的不产生命中(保持 Hits 只含可点条目)。
        Assert.DoesNotContain(r.Hits, h => h.TimestampMs == 0);
    }

    [Fact]
    public void 非法字体名_生成器回退系统安全字体而不是破坏ASS字段()
    {
        var items = new List<RawDanmaku> { new(1.0, "字体", 1) };
        var r = DanmakuAssRenderer.Build(items, Options(effect: DanmakuTextEffect.Off) with { FontName = "bad,font{x}" }, _ => 100);
        Assert.DoesNotContain("bad,font", r.Text);
        Assert.Contains("\\fn" + DanmakuAssRenderer.SafeFontName, r.Text);
        var ok = DanmakuAssRenderer.Build(items, Options(effect: DanmakuTextEffect.Off) with { FontName = "SimHei" }, _ => 100);
        Assert.Contains("\\fnSimHei", ok.Text);
    }
}
