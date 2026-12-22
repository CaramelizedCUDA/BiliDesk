using System;
using System.Collections.Generic;
using BiliDesk.Helpers;

namespace BiliDesk.Services.Overlay;

/// <summary>
/// 发布给 GPU 弹幕渲染线程的一帧不可变场景快照: 排轨结果 + 渲染参数 + 覆盖层物理像素尺寸。
/// UI 线程整体替换引用(volatile 写), 渲染线程只读; 不共享可变集合。
/// </summary>
public sealed record DanmakuGpuScene
{
    /// <summary>排轨结果(含 DIP 画布宽高与外观选项)。</summary>
    public DanmakuGpuSchedule Schedule { get; init; } = EmptySchedule;
    /// <summary>DirectWrite 字体族名(已解析为系统字体名)。</summary>
    public string FontFamily { get; init; } = DanmakuGpuFont.SafeFontName;
    /// <summary>覆盖层客户区物理像素宽(= swapchain 宽)。</summary>
    public int PixelWidth { get; init; }
    /// <summary>覆盖层客户区物理像素高(= swapchain 高)。</summary>
    public int PixelHeight { get; init; }
    /// <summary>场景版本(每次发布递增), 用于渲染线程识别冻结重绘。</summary>
    public long Version { get; init; }

    public double CanvasWidth => Schedule.Options.CanvasWidth;
    public double CanvasHeight => Schedule.Options.CanvasHeight;

    public static readonly DanmakuGpuSchedule EmptySchedule =
        DanmakuGpuSchedule.Build(Array.Empty<RawDanmaku>(), new DanmakuGpuLayoutOptions());

    public static DanmakuGpuScene Empty(long version) => new()
    {
        Schedule = EmptySchedule,
        FontFamily = DanmakuGpuFont.SafeFontName,
        PixelWidth = 0,
        PixelHeight = 0,
        Version = version,
    };
}

/// <summary>渲染线程只读的实时统计(由渲染线程每秒发布一次新快照), 供安全诊断日志使用。</summary>
public sealed record DanmakuGpuStats(
    long Frames,
    long ContentFrames,
    long BakedTotal,
    int ActiveEntries,
    int BakedEntries,
    int PixelWidth,
    int PixelHeight,
    double Fps,
    double ContentFps,
    double AvgDrawMs,
    double AvgPresentMs,
    string LastResult,
    long PublishedTickMs)
{
    public static readonly DanmakuGpuStats Empty = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, "", 0);
}
