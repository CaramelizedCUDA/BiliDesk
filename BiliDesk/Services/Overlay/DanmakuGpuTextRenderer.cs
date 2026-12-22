using System;

namespace BiliDesk.Services.Overlay;

/// <summary>
/// GPU 弹幕的字体名解析(DirectWrite 与 WPF 测量共用的字体名口径)。
/// 与 <see cref="DanmakuAssRenderer.ResolveFontName"/> 同口径: WPF 的内嵌字体 URI("./#")
/// DirectWrite 找不到, 回退系统自带的微软雅黑 UI; 普通字体名取逗号前第一段。
/// </summary>
public static class DanmakuGpuFont
{
    public const string SafeFontName = "Microsoft YaHei UI";

    public static string ResolveFamilyName(string? wpfFontSource)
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
        return s;
    }
}

/// <summary>
/// 后台生成 GPU 弹幕排轨时的文本宽度测量器(DIP)。
///
/// 为什么复用 WPF 的 <see cref="Helpers.DanmakuAssTextMeasurer"/> 而不是直接建 DirectWrite TextLayout:
///   · 排轨在 UI 线程之外生成, 一条视频几万条弹幕 × 每个 run 建一次 DWrite 排版要秒级;
///   · DanmakuAssTextMeasurer 用 GlyphTypeface 的字形 advance 累加 + 并发缓存, 2 万条是百毫秒级;
///   · 半粗段按 1.03 倍近似(WPF SemiBold 与 Normal 的宽度差); 烘焙位图时 DirectWrite 会按真实排版宽度
///     重新计算位图宽度并保证不裁切(见 DanmakuGpuRenderer.BakeEntry), 所以测量近似不会截字。
/// 无状态, Dispose 无操作(保留 IDisposable 以便调用方统一 using)。
/// </summary>
public sealed class DanmakuGpuTextMeasurer : IDisposable
{
    private const double SemiBoldWidthFactor = 1.03;
    private readonly string _family;
    private readonly double _fontSize;

    public DanmakuGpuTextMeasurer(string fontFamily, double fontSize)
    {
        _family = DanmakuGpuFont.ResolveFamilyName(fontFamily);
        _fontSize = fontSize > 0 ? fontSize : 24.0;
    }

    /// <summary>测量一个文本 run 的宽度(DIP)。异常/非法结果回退到估算宽度, 不抛。</summary>
    public double Measure(string text, bool semiBold)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        double width;
        try
        {
            width = Helpers.DanmakuAssTextMeasurer.Measure(text, _family, _fontSize);
            if (double.IsNaN(width) || double.IsInfinity(width) || width < 0)
                width = Helpers.DanmakuAssRenderer.EstimateWidth(text, _fontSize);
        }
        catch
        {
            width = Helpers.DanmakuAssRenderer.EstimateWidth(text, _fontSize);
        }
        return semiBold ? width * SemiBoldWidthFactor : width;
    }

    public void Dispose() { }
}
