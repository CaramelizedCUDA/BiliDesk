using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace BiliDesk.Helpers;

/// <summary>
/// ASS 弹幕排轨用的文本宽度测量(WPF FormattedText)。
///
/// 为什么不在生成器里直接 new FormattedText: 生成器保持纯逻辑(可脱离 WPF 单测),
/// 宽度通过委托注入; 这里是与 ASS 实际字体(系统字体名)一致的测量实现。
/// 只在后台生成线程调用, 每次新建 FormattedText 不跨线程共享; 结果按(字体,字号,文本)
/// 缓存以省掉重复弹幕的重复排版。
/// </summary>
public static class DanmakuAssTextMeasurer
{
    private const int MaxCacheEntries = 8192;
    private static readonly ConcurrentDictionary<(string Font, double Size, string Text), double> Cache = new();

    /// <summary>测量文本宽度(脚本像素)。任何异常回退到生成器的估算宽度, 不抛。</summary>
    public static double Measure(string text, string fontName, double fontSize)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        if (fontSize <= 0) fontSize = 24;
        var font = string.IsNullOrWhiteSpace(fontName) ? DanmakuAssRenderer.SafeFontName : fontName;
        var key = (font, fontSize, text);
        if (Cache.TryGetValue(key, out var cached)) return cached;
        double width;
        try
        {
            var formatted = new FormattedText(
                text,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily(font), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                fontSize,
                Brushes.White,
                1.0);
            width = formatted.WidthIncludingTrailingWhitespace;
            if (double.IsNaN(width) || double.IsInfinity(width) || width < 0) width = DanmakuAssRenderer.EstimateWidth(text, fontSize);
        }
        catch
        {
            width = DanmakuAssRenderer.EstimateWidth(text, fontSize);
        }
        if (Cache.Count < MaxCacheEntries) Cache[key] = width;
        return width;
    }

    /// <summary>主题/字体/字号切换后可调用; 非必须(键里已含字体与字号)。</summary>
    public static void ClearCache() => Cache.Clear();
}