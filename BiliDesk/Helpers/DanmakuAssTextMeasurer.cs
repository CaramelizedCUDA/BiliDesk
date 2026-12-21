using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace BiliDesk.Helpers;

/// <summary>
/// ASS 弹幕排轨用的文本宽度测量。
///
/// 为什么不在生成器里直接量: 生成器保持纯逻辑(可脱离 WPF 单测), 宽度通过委托注入。
/// 这里的测量分两档:
///   ① 快路径: 直接用字体的 GlyphTypeface.AdvanceWidths 累加每个字符的 advance(不排版、不建 FormattedText);
///      中文/拉丁在微软雅黑里都有字形, 2 万条冷生成可压到 1 秒级;
///   ② 慢路径(回退): 字体拿不到 / 缺字(生僻字、emoji 代理对)时, 用 FormattedText 实测宽度与字体回退。
/// 结果按(字体,字号,文本)缓存; 只在后台生成线程调用, 不跨线程共享可变对象。
/// </summary>
public static class DanmakuAssTextMeasurer
{
    private const int MaxCacheEntries = 8192;
    private static readonly ConcurrentDictionary<(string Font, double Size, string Text), double> Cache = new();
    private static readonly ConcurrentDictionary<string, GlyphTypeface?> Typefaces = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>测量文本宽度(脚本像素)。任何异常回退到生成器的估算宽度, 不抛。</summary>
    public static double Measure(string text, string fontName, double fontSize)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        if (fontSize <= 0) fontSize = 24;
        var font = string.IsNullOrWhiteSpace(fontName) ? DanmakuAssRenderer.SafeFontName : fontName;
        var key = (font, fontSize, text);
        if (Cache.TryGetValue(key, out var cached)) return cached;
        double width;
        if (!TryMeasureFast(text, font, fontSize, out width))
            width = MeasureFormattedText(text, font, fontSize);
        if (Cache.Count < MaxCacheEntries) Cache[key] = width;
        return width;
    }

    /// <summary>快路径: 按字体的字形 advance 累加宽度。字符缺失/代理对/异常返回 false, 由调用方回退 FormattedText。</summary>
    private static bool TryMeasureFast(string text, string font, double fontSize, out double width)
    {
        width = 0;
        try
        {
            var glyphTypeface = Typefaces.GetOrAdd(font, static f =>
            {
                try
                {
                    var typeface = new Typeface(new FontFamily(f), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                    return typeface.TryGetGlyphTypeface(out var gt) ? gt : null;
                }
                catch { return null; }
            });
            if (glyphTypeface == null) return false;
            var map = glyphTypeface.CharacterToGlyphMap;
            var advance = glyphTypeface.AdvanceWidths;
            double w = 0;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (char.IsSurrogate(c)) return false;
                if (!map.TryGetValue(c, out var glyph)) return false;
                if (!advance.TryGetValue(glyph, out var a)) return false;
                w += a * fontSize;
            }
            if (double.IsNaN(w) || double.IsInfinity(w) || w < 0) return false;
            width = w;
            return true;
        }
        catch { return false; }
    }

    private static double MeasureFormattedText(string text, string font, double fontSize)
    {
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
            var width = formatted.WidthIncludingTrailingWhitespace;
            if (double.IsNaN(width) || double.IsInfinity(width) || width < 0) width = DanmakuAssRenderer.EstimateWidth(text, fontSize);
            return width;
        }
        catch
        {
            return DanmakuAssRenderer.EstimateWidth(text, fontSize);
        }
    }

    /// <summary>清空字体/宽度缓存(键里已含字体与字号, 正常使用无需调用)。</summary>
    public static void ClearCache()
    {
        Cache.Clear();
        Typefaces.Clear();
    }
}