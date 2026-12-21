using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace BiliDesk.Helpers;

/// <summary>
/// 生成 ASS 弹幕字幕轨所需的全部外观/排轨参数。
///
/// 坐标体系: 全部是**脚本像素**(= 视频画面上的物理像素)。调用方负责把 DIP 值乘上 DPI 缩放:
/// PlayResX/PlayResY 取视频画面矩形的物理像素尺寸(mpv 字幕坐标映射到视频画面, 不含黑边),
/// 字号 = WPF 的 DIP 字号 × DPI 缩放, 这样 ASS 里的字与滑杆设置的观感大小一致。
/// </summary>
public sealed record DanmakuAssOptions
{
    /// <summary>脚本宽(PlayResX, 视频画面物理像素)。</summary>
    public double CanvasWidth { get; init; } = 1280;
    /// <summary>脚本高(PlayResY, 视频画面物理像素)。</summary>
    public double CanvasHeight { get; init; } = 720;
    /// <summary>字号(脚本像素)。</summary>
    public double FontSize { get; init; } = 24;
    /// <summary>用户基线不透明度 0~1(对应 WPF 的 Border.Opacity)。</summary>
    public double Opacity { get; init; } = 0.8;
    /// <summary>速度档位 0~4, 与 DanmakuMotion.ScrollSeconds/FixedSeconds 同一口径。</summary>
    public int SpeedLevel { get; init; } = 2;
    /// <summary>文字效果(重墨/描边/45°投影/关), 对应 DanmakuTextEffect。</summary>
    public DanmakuTextEffect Effect { get; init; } = DanmakuTextEffects.Default;
    /// <summary>是否按弹幕原色显示(关 = 一律白, 与 WPF 的 DanmakuColorful 一致)。</summary>
    public bool Colorful { get; init; } = true;
    /// <summary>弹幕显示区域占画面高度的比例(0~1)。</summary>
    public double AreaRatio { get; init; } = 0.25;
    /// <summary>ASS 字体名(必须是 libass 能找到的系统字体名; 见 ResolveFontName)。</summary>
    public string FontName { get; init; } = DanmakuAssRenderer.SafeFontName;
    /// <summary>顶部/底部留白(脚本像素; WPF 里是 6 DIP, 调用方乘 DPI 缩放)。</summary>
    public double TopOffset { get; init; } = 6;
    /// <summary>同泳道前后两条弹幕的最小安全间距(脚本像素; WPF 里是 12 DIP)。</summary>
    public double LaneGap { get; init; } = 12;
}

/// <summary>
/// 带空降时间点的弹幕的命中几何(脚本像素): 供 ASS 模式下复刻 WPF 的“点弹幕时间点跳转”手势。
/// ASS 后端不创建 WPF 元素, _flying 为空; 命中改用这里的排轨结果按当前媒体时间现算。
/// </summary>
public readonly record struct DanmakuAssHit(
    long TimestampMs,
    double StartSeconds,
    double DurationSeconds,
    bool IsFixed,
    double X1,
    double X2,
    double Y,
    double Width,
    double LaneHeight);

/// <summary>一次 ASS 生成的结果(供调用方记安全日志, 不含弹幕原文)。</summary>
public sealed class DanmakuAssResult
{
    /// <summary>完整 ASS 文本。</summary>
    public string Text { get; init; } = "";
    /// <summary>实际写入的 Dialogue 条数。</summary>
    public int EventCount { get; init; }
    /// <summary>输入条数。</summary>
    public int InputCount { get; init; }
    /// <summary>排轨时被丢弃的条数(没有可用泳道/槽位, 与 WPF 实时排轨同一规则)。</summary>
    public int DroppedCount { get; init; }
    /// <summary>带空降时间点且成功排入脚本的弹幕命中框(没有则为空表)。</summary>
    public IReadOnlyList<DanmakuAssHit> Hits { get; init; } = Array.Empty<DanmakuAssHit>();
}

/// <summary>
/// 纯逻辑的 VOD 弹幕 ASS 生成器: 把过滤后的弹幕列表一次性排轨, 输出常规 ASS 字幕文件内容。
///
/// 为什么走常规 ASS 字幕轨而不是 WPF 逐帧推进:
///   WPF 弹幕层住在 AllowsTransparency 的分层浮层窗口里, 走软件合成 —— 只要有弹幕在动,
///   每帧都要软件重合成整片脏区; 而常规 ASS 字幕轨由 mpv/libass 按播放时间渲染、走视频输出
///   (gpu-next)的 GPU 合成: 事件一次生成, \move / \fad 由播放时钟推进, 暂停冻结、seek 重定位、
///   倍速同步全部由 mpv 原生处理, UI 线程零逐帧工作。
///
/// 排轨规则逐条复刻 WPF 版本(见 PlayerWindow.Danmaku.AllocateRollingLane / AllocateFixedSlot):
///   · 滚动: 按时间顺序找空泳道, 或虽被占用但前一条的右缘已留出足够间距(不会追尾)的泳道;
///   · 固定(顶/底): 每条泳道同时只放一条, 占用 fixedSeconds 秒;
///   · 都没有位置就丢弃(宁可少一条也不叠在一起)。
/// 与 WPF 的差异: 离线一次性排完整条时间轴(不再有 80 条同屏的实时上限), 弹幕在媒体时间 Time
/// 准时上屏(不再受约 180ms 心跳延迟影响)。
///
/// 纯逻辑: 不依赖 WPF, 文本宽度通过 measureWidth 委托注入(生产用 DanmakuAssTextMeasurer)。
/// </summary>
public static class DanmakuAssRenderer
{
    /// <summary>弹幕字幕轨的固定 title, 用来在 mpv 的 track-list 里认出自己那条轨(不依赖 sid 猜测)。</summary>
    public const string TrackTitle = "bilidesk-danmaku";
    /// <summary>弹幕字幕轨的语言标记(仅用于识别, 不参与渲染)。</summary>
    public const string TrackLang = "zh";
    /// <summary>默认 ASS 字体: Windows 自带的微软雅黑 UI。内嵌在 WPF 里的自定义字体 libass 找不到, 不能直接用。</summary>
    public const string SafeFontName = "Microsoft YaHei UI";
    /// <summary>金色(自己的弹幕徽标 / 空降时间点), 与 WPF 的 DanmakuMineAccentBrush / DanmakuTimestampBrush 同值 #FFD566。</summary>
    public const string AccentColor = "66D5FF";
    /// <summary>固定弹幕淡出时长(秒), 与 DanmakuMotion.FixedOpacity 的 fadeSeconds 默认值一致。</summary>
    public const double FixedFadeSeconds = 0.6;

    /// <summary>
    /// 把 WPF 的 FontFamily.Source 解析成 libass 能查找的单个系统字体名。
    ///
    /// WPF 的 Source 可能是带回退栈的逗号列表, 也可能是内置/导入字体的相对 URI 写法
    /// ("./DouyinSans/#DouyinSans", "file:..."): 这些不是系统已安装字体, libass 找不到,
    /// 直接写进 ASS 会触发不可控的字体回退(甚至方块)。所以:
    ///   · 含 URI 特征("./"、"#"、"pack:"、"file:")或为空 → 回退到系统自带的微软雅黑 UI;
    ///   · 普通系统字体名 → 取逗号前第一段(回退栈 ASS 不认, 取主字体即可)。
    /// 同时清掉会破坏 ASS 样式字段的分隔符/换行, 任何异常都回退 SafeFontName。
    /// </summary>
    public static string ResolveFontName(string? wpfFontSource)
    {
        var s = (wpfFontSource ?? "").Trim();
        if (s.Length == 0) return SafeFontName;
        if (s.Contains("./", StringComparison.Ordinal) || s.Contains('#')
            || s.StartsWith("pack:", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return SafeFontName;
        var comma = s.IndexOf(',');
        if (comma >= 0) s = s[..comma].Trim();
        if (s.Length == 0 || s.Length > 64) return SafeFontName;
        foreach (var c in s)
        {
            if (c == '{' || c == '}' || c == '\\' || c == '\r' || c == '\n' || char.IsControl(c))
                return SafeFontName;
        }
        // 样式字段里逗号是分隔符, 上面已截断; 冒号/括号等不影响字段解析。
        return s;
    }

    /// <summary>
    /// 转义弹幕正文里会被 libass 当成控制符的字符, 防止 ASS 注入/意外换行:
    ///   · '{' / '}' → '\{' / '\}' (libass 的字面括号转义, 否则整段被当成 override 标签);
    ///   · 换行(\r\n / \r / \n) → '\N' (硬换行, 与原弹幕的多行观感一致, 且不会破坏 Dialogue 行);
    ///   · '\' → 反斜杠后插入 U+2060 WORD JOINER, 打断 \N/\h/\{ 等序列, 显示层零宽不可见。
    /// 逗号无需转义: Dialogue 的 Text 是第 10 个字段, 其后所有逗号都属于正文。
    /// </summary>
    public static string EscapeText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length + 8);
        AppendEscaped(sb, text);
        return sb.ToString();
    }

    private static void AppendEscaped(StringBuilder sb, string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '{': sb.Append("\\{"); break;
                case '}': sb.Append("\\}"); break;
                case '\\': sb.Append('\\').Append('\u2060'); break;
                case '\r':
                    if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                    sb.Append("\\N");
                    break;
                case '\n': sb.Append("\\N"); break;
                default: sb.Append(c); break;
            }
        }
    }

    /// <summary>0xRRGGBB → ASS 的 BGR 十六进制(不含 &H 前缀与 & 后缀, 例如 0xFF8000 → "0080FF")。</summary>
    public static string ToAssColor(uint rgb)
        => string.Create(CultureInfo.InvariantCulture, $"{(rgb >> 0) & 0xFF:X2}{(rgb >> 8) & 0xFF:X2}{(rgb >> 16) & 0xFF:X2}");

    private static string FormatClock(long centiseconds)
    {
        if (centiseconds < 0) centiseconds = 0;
        var totalSec = centiseconds / 100;
        var cs = centiseconds % 100;
        var h = totalSec / 3600;
        var m = (totalSec % 3600) / 60;
        var s = totalSec % 60;
        return string.Create(CultureInfo.InvariantCulture, $"{h}:{m:00}:{s:00}.{cs:00}");
    }

    private static string Num(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>
    /// 生成完整 ASS 文本。
    /// </summary>
    /// <param name="items">过滤后的弹幕(按 Time 升序; 若乱序会先稳定排序, 不修改入参)。</param>
    /// <param name="options">外观与排轨参数。</param>
    /// <param name="measureWidth">文本宽度测量(脚本像素); null = 用内置的纯估算(仅兜底/单测用)。</param>
    public static DanmakuAssResult Build(IReadOnlyList<RawDanmaku> items, DanmakuAssOptions options,
        Func<string, double>? measureWidth = null)
    {
        if (items == null) throw new ArgumentNullException(nameof(items));
        if (options == null) throw new ArgumentNullException(nameof(options));

        var w = options.CanvasWidth > 0 ? options.CanvasWidth : 1280;
        var h = options.CanvasHeight > 0 ? options.CanvasHeight : 720;
        var fontSize = options.FontSize > 0 ? options.FontSize : 24;
        var areaRatio = Math.Clamp(options.AreaRatio, 0.05, 1.0);
        var opacity = Math.Clamp(options.Opacity, 0.0, 1.0);
        var level = Math.Clamp(options.SpeedLevel, DanmakuMotion.MinSpeedLevel, DanmakuMotion.MaxSpeedLevel);
        var effect = DanmakuTextEffects.Normalize(options.Effect);
        var rawFont = string.IsNullOrWhiteSpace(options.FontName) ? SafeFontName : options.FontName.Trim();
        // 样式行里逗号是字段分隔符、反斜杠/大括号会破坏 override 标签: 调用方传了非法字体名就回退系统安全字体。
        var font = IsSafeAssFontName(rawFont) ? rawFont : SafeFontName;
        var scrollSeconds = DanmakuMotion.ScrollSeconds(level);
        var fixedSeconds = DanmakuMotion.FixedSeconds(level);
        var scrollCs = (long)Math.Round(scrollSeconds * 100.0);
        var fixedCs = (long)Math.Round(fixedSeconds * 100.0);
        var laneHeight = DanmakuMotion.LaneHeight(fontSize, pill: false);
        var laneCount = Math.Max(1, (int)(h * areaRatio / laneHeight));
        var topOffset = options.TopOffset;
        var laneGap = options.LaneGap > 0 ? options.LaneGap : 12;
        var areaHeight = h * areaRatio;
        Func<string, double> measure = measureWidth ?? (t => EstimateWidth(t, fontSize));

        // 不透明度 → ASS alpha(0 = 全不透明, 255 = 全透明)。
        var alphaByte = (int)Math.Clamp(Math.Round((1.0 - opacity) * 255.0), 0, 255);
        var alphaTag = string.Create(CultureInfo.InvariantCulture, $"\\alpha&H{alphaByte:X2}&");
        // 45°投影: WPF 的 ShadowBrush 是 70.6% 不透明(alpha=0xB4=180), 再乘 Border.Opacity;
        // ASS 的 \4a 是“额外的透明量”, 要的是合成后的 alpha: 255 - round(opacity × 180)。
        var shadowAlphaByte = (int)Math.Clamp(255 - Math.Round(opacity * 180.0), 0, 255);
        var shadowAlphaTag = string.Create(CultureInfo.InvariantCulture, $"\\4a&H{shadowAlphaByte:X2}&");
        var outlineThickness = DanmakuTextEffects.OutlineThickness(effect, fontSize);
        var shadowOffset = DanmakuTextEffects.ShadowOffset(effect, fontSize);
        var hasOutline = effect is DanmakuTextEffect.HeavyInk or DanmakuTextEffect.Outline && outlineThickness > 0;
        var hasShadow = effect == DanmakuTextEffect.Shadow45 && shadowOffset > 0;

        // 乱序兜底(稳定排序, 不修改调用方列表)。正常路径(已按时间有序)一次额外分配都没有。
        IReadOnlyList<RawDanmaku> list = items;
        var sorted = true;
        for (var i = 1; i < items.Count; i++)
        {
            if (items[i].Time < items[i - 1].Time) { sorted = false; break; }
        }
        if (!sorted) list = items.OrderBy(x => x.Time).ToList();

        var sb = new StringBuilder(list.Count * 170 + 640);
        sb.Append("[Script Info]\n");
        sb.Append("ScriptType: v4.00+\n");
        sb.Append("PlayResX: ").Append(Num(w)).Append('\n');
        sb.Append("PlayResY: ").Append(Num(h)).Append('\n');
        sb.Append("WrapStyle: 2\n");
        sb.Append("ScaledBorderAndShadow: yes\n");
        sb.Append("YCbCr Matrix: TV.709\n");
        sb.Append("Collisions: Normal\n\n");
        sb.Append("[V4+ Styles]\n");
        sb.Append("Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n");
        // 样式只兜底; 每条事件都带完整覆盖标签(\\fn \\fs \\bord \\shad \\c \\alpha), 不受 --sub-ass-override 影响。
        sb.Append("Style: Dm,").Append(font).Append(',').Append(Num(fontSize))
          .Append(",&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,")
          .Append(Num(hasOutline ? outlineThickness : 0)).Append(',')
          .Append(Num(hasShadow ? shadowOffset : 0)).Append(",7,0,0,0,1\n\n");
        sb.Append("[Events]\n");
        sb.Append("Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n");

        // 滚动泳道占用表(与 WPF AllocateRollingLane 同一套状态)。
        var laneFreeAt = new double[laneCount];
        var laneLastWidth = new double[laneCount];
        // 顶部/底部固定槽位占用表(与 WPF AllocateFixedSlot 同一语义)。
        var topSlots = new List<(double until, int slot)>(laneCount);
        var bottomSlots = new List<(double until, int slot)>(laneCount);
        var eventCount = 0;
        var dropped = 0;
        List<DanmakuAssHit>? hits = null;

        // 每条事件共用的外观标签(不含颜色/位置/文本), 预先拼好减少每条的重复格式化。
        var baseTags = string.Create(CultureInfo.InvariantCulture,
            $"\\fn{font}\\fs{Num(fontSize)}\\b0\\i0\\u0\\bord{(hasOutline ? Num(outlineThickness) : "0")}\\shad{(hasShadow ? Num(shadowOffset) : "0")}\\3c&H000000&\\4c&H000000&");

        foreach (var item in list)
        {
            var text = item.Text;
            if (string.IsNullOrEmpty(text)) { dropped++; continue; }
            // 时间点只解析一次: 既用于命中元数据/宽度(固定弹幕带时间点也要量宽), 也用于下面的分段着色。
            var hasTimestamp = TimestampParser.TryFindFirst(text, out var tsSpan) && tsSpan.Milliseconds > 0;

            // 时间轴: ASS 精度 10ms(厘秒), 起点/时长都取整到厘秒, 动画时长与事件时长一致。
            var startCs = Math.Max(0L, (long)Math.Round(item.Time * 100.0));
            var mode = item.Mode;
            var fixedTop = mode == 5;
            var fixedBottom = mode == 4;
            var isFixed = fixedTop || fixedBottom;
            var durCs = isFixed ? fixedCs : scrollCs;
            var endCs = startCs + durCs;
            var startClock = FormatClock(startCs);
            var endClock = FormatClock(endCs);

            // 主色: 彩色开关关闭/白/0 → 白; 否则按原色 BGR。
            var useColor = options.Colorful && item.Color != 0 && item.Color != 0xFFFFFF;
            var rgbHex = useColor ? ToAssColor(item.Color) : "FFFFFF";

            string posTags;
            var fadeTag = "";
            if (isFixed)
            {
                var table = fixedTop ? topSlots : bottomSlots;
                for (var i = table.Count - 1; i >= 0; i--)
                    if (table[i].until <= startCs / 100.0) table.RemoveAt(i);
                var slot = -1;
                for (var s = 0; s < laneCount; s++)
                {
                    var used = false;
                    for (var k = 0; k < table.Count; k++) if (table[k].slot == s) { used = true; break; }
                    if (!used) { slot = s; break; }
                }
                if (slot < 0) { dropped++; continue; }
                table.Add((startCs / 100.0 + fixedSeconds, slot));
                double slotTop;
                if (fixedTop)
                {
                    var top = topOffset + slot * laneHeight;
                    slotTop = top;
                    posTags = string.Create(CultureInfo.InvariantCulture, $"\\an8\\pos{Num(w / 2.0)},{Num(top)}");
                }
                else
                {
                    var bottom = Math.Max(topOffset, areaHeight - topOffset - slot * laneHeight);
                    slotTop = Math.Max(topOffset, areaHeight - topOffset - (slot + 1) * laneHeight);
                    posTags = string.Create(CultureInfo.InvariantCulture, $"\\an2\\pos{Num(w / 2.0)},{Num(bottom)}");
                }
                if (hasTimestamp)
                {
                    // 固定弹幕只有带时间点时才测宽(命中框要水平居中宽度); 其余固定弹幕不付测量成本。
                    var hitWidth = MeasureWidthSafe(measure, text, fontSize);
                    (hits ??= new List<DanmakuAssHit>()).Add(new DanmakuAssHit(
                        tsSpan.Milliseconds, startCs / 100.0, fixedSeconds, IsFixed: true,
                        (w - hitWidth) / 2.0, (w - hitWidth) / 2.0, slotTop, hitWidth, laneHeight));
                }
                // 顶/底固定弹幕最后 0.6s 线性淡出(与 DanmakuMotion.FixedOpacity 一致)。
                fadeTag = "\\fad(0," + ((long)Math.Round(FixedFadeSeconds * 1000.0)).ToString(CultureInfo.InvariantCulture) + ")";
            }
            else
            {
                // 文本宽度: 与 WPF 一样按整条弹幕的可见文本测量(徽标/时间点分段不改变总量)。
                var width = MeasureWidthSafe(measure, text, fontSize);

                // ---- 泳道分配(与 PlayerWindow.AllocateRollingLane 相同) ----
                var bestLane = -1;
                var bestFreeAt = double.MaxValue;
                for (var i = 0; i < laneCount; i++)
                {
                    var freeAt = laneFreeAt[i];
                    if (freeAt <= startCs / 100.0)
                    {
                        bestLane = i;
                        bestFreeAt = freeAt;
                        break;
                    }
                    if (freeAt >= bestFreeAt) continue;
                    var remaining = freeAt - startCs / 100.0;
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
                laneFreeAt[bestLane] = startCs / 100.0 + scrollSeconds;
                laneLastWidth[bestLane] = width;
                var y = topOffset + bestLane * laneHeight;
                // 左上对齐: 从画面右缘外(w) 匀速移到左缘外(-width), 时长 scrollSeconds。
                posTags = string.Create(CultureInfo.InvariantCulture, $"\\an7\\move({Num(w)},{Num(y)},{Num(-width)},{Num(y)},0,{durCs * 10})");
                if (hasTimestamp)
                {
                    (hits ??= new List<DanmakuAssHit>()).Add(new DanmakuAssHit(
                        tsSpan.Milliseconds, startCs / 100.0, scrollSeconds, IsFixed: false,
                        w, -width, y, width, laneHeight));
                }
            }

            // ---- 文本组装(与 WPF AddDanmaku 的 runs 同一套语义) ----
            sb.Append("Dialogue: 0,").Append(startClock).Append(',').Append(endClock).Append(",Dm,,0,0,0,,{").Append(baseTags).Append(posTags).Append(fadeTag).Append(alphaTag);
            if (hasShadow) sb.Append(shadowAlphaTag);
            sb.Append("\\c&H").Append(rgbHex).Append("&}");
            var mainColorTag = "\\c&H" + rgbHex + "&";
            if (item.IsMine)
            {
                // “我”徽标: 金色 + 半粗(近似 WPF 的 SemiBold), 后接空格与主色正文。
                sb.Append("{\\c&H").Append(AccentColor).Append("&\\b1}我 {\\b0").Append(mainColorTag).Append('}');
            }
            // 空降时间点: 与 WPF 的 runs 同语义 —— 时间点那段单独金色 + 半粗 + 下划线, 其余恢复主色/正常字重。
            if (hasTimestamp)
            {
                if (tsSpan.Start > 0) AppendEscaped(sb, text[..tsSpan.Start]);
                sb.Append("{\\c&H").Append(AccentColor).Append("&\\b1\\u1}");
                AppendEscaped(sb, text.Substring(tsSpan.Start, tsSpan.Length));
                sb.Append("{\\b0\\u0").Append(mainColorTag).Append('}');
                var tail = tsSpan.Start + tsSpan.Length;
                if (tail < text.Length) AppendEscaped(sb, text[tail..]);
            }
            else
            {
                AppendEscaped(sb, text);
            }
            sb.Append('\n');
            eventCount++;
        }

        return new DanmakuAssResult
        {
            Text = sb.ToString(),
            EventCount = eventCount,
            InputCount = list.Count,
            DroppedCount = dropped,
            Hits = (IReadOnlyList<DanmakuAssHit>?)hits ?? Array.Empty<DanmakuAssHit>(),
        };
    }

    private static bool IsSafeAssFontName(string s)
    {
        if (s.Length == 0 || s.Length > 64) return false;
        foreach (var c in s)
        {
            if (c == ',' || c == '{' || c == '}' || c == '\\' || c == '\r' || c == '\n' || char.IsControl(c)) return false;
        }
        return true;
    }

    private static double MeasureWidthSafe(Func<string, double> measure, string text, double fontSize)
    {
        double measured;
        try { measured = measure(text); } catch { measured = EstimateWidth(text, fontSize); }
        if (double.IsNaN(measured) || double.IsInfinity(measured) || measured < 0) measured = EstimateWidth(text, fontSize);
        return Math.Max(1.0, measured);
    }

    /// <summary>兜底宽度估算(脚本像素): 中日韩/全角按 1em, 其它按 0.56em。仅供单测和测量委托异常时使用。</summary>
    public static double EstimateWidth(string? text, double fontSize = 24)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        double em = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            em += c >= 0x2E80 || (c >= 0xFF00 && c <= 0xFFEF) ? 1.0 : (char.IsWhiteSpace(c) ? 0.33 : 0.56);
        }
        return em * fontSize;
    }
}

/// <summary>
/// 从 mpv 的 <c>osd-dimensions</c> 属性(JSON 文本)解析字幕/画面布局:
/// w/h 是窗口 OSD 物理像素尺寸, mt/mb/ml/mr 是视频画面四周的黑边(物理像素)。
/// 常规 ASS 字幕轨的坐标映射到视频画面矩形(w-ml-mr, h-mt-mb), 弹幕脚本的 PlayRes 要用这个尺寸。
/// 纯逻辑, 可脱离 mpv 单测。
/// </summary>
public static class DanmakuAssViewport
{
    /// <summary>解析成功且宽高有效返回 true; 任何字段缺失/非法返回 false(调用方回退用视频区尺寸)。</summary>
    public static bool TryParseOsdDimensions(string? json, out double width, out double height,
        out double marginLeft, out double marginRight, out double marginTop, out double marginBottom)
    {
        width = height = 0; marginLeft = marginRight = marginTop = marginBottom = 0;
        if (string.IsNullOrEmpty(json)) return false;
        if (!TryRead(json!, "\"w\":", out width) || !TryRead(json!, "\"h\":", out height)) return false;
        if (width <= 0 || height <= 0) return false;
        TryRead(json!, "\"mt\":", out marginTop);
        TryRead(json!, "\"mb\":", out marginBottom);
        TryRead(json!, "\"ml\":", out marginLeft);
        TryRead(json!, "\"mr\":", out marginRight);
        if (marginTop < 0) marginTop = 0;
        if (marginBottom < 0) marginBottom = 0;
        if (marginLeft < 0) marginLeft = 0;
        if (marginRight < 0) marginRight = 0;
        if (marginLeft + marginRight >= width || marginTop + marginBottom >= height) { width = height = 0; return false; }
        return true;
    }

    private static bool TryRead(string json, string key, out double value)
    {
        value = 0;
        var i = json.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return false;
        i += key.Length;
        while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
        var start = i;
        if (i < json.Length && (json[i] == '-' || json[i] == '+')) i++;
        while (i < json.Length && (char.IsAsciiDigit(json[i]) || json[i] == '.')) i++;
        if (i == start) return false;
        return double.TryParse(json.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
