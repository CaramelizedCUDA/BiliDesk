using System;
using System.Windows.Media;

namespace BiliDesk.Helpers;

/// <summary>
/// UI 渲染路径诊断(只读观测, 不改变任何渲染行为)。
///
/// 目的: 实机确认某个窗口到底走的硬件还是软件渲染。进程级 RenderCapability.Tier 只说明
/// 整机可用的 WPF 档位, 不能说明某一扇窗口走的路径 —— WPF 对 AllowsTransparency=true 的
/// 顶层窗口(Win32 分层窗口 WS_EX_LAYERED)一律以软件路径呈现: 不建立硬件渲染目标，
/// 内容由 CPU 光栅化后再提交, 进程档位再高也救不了这一扇窗。
///
/// 用法(实机验证): 设环境变量 BILIDESK_UI_PROBE=1 后启动 BiliDesk 并打开播放器,
/// 诊断日志(errors.txt)里会多出一行 [UI探针] 记录浮层的实际样式位与判定结果;
/// 不设时只更新 DiagnosticsState 的内存状态(可随"导出诊断报告"带出), 不写盘、不改渲染。
/// </summary>
public static class UiRenderDiagnostics
{
    /// <summary>Win32 窗口扩展样式位: 窗口是分层窗口(逐像素透明)。</summary>
    public const int WS_EX_LAYERED = 0x00080000;

    /// <summary>是否启用 UI 渲染探针(环境变量开关; 默认关闭, 零开销)。</summary>
    public static bool Enabled { get; } =
        Environment.GetEnvironmentVariable("BILIDESK_UI_PROBE") == "1";

    /// <summary>进程的 WPF 渲染档位(0=软件, 1=部分硬件, 2=完整硬件)。</summary>
    public static int ProcessTier => RenderCapability.Tier >> 16;

    /// <summary>
    /// 纯函数: 把窗口的分层样式与进程档位格式化成一行可读诊断。
    /// 只要 AllowsTransparency=true 或扩展样式含 WS_EX_LAYERED 之一, 该窗口就是软件渲染路径。
    /// </summary>
    public static string DescribeOverlay(string name, bool allowsTransparency, long exStyle, int processTier)
    {
        var layered = (exStyle & WS_EX_LAYERED) != 0;
        var software = allowsTransparency || layered;
        return $"{name}: 进程档位=Tier{Math.Clamp(processTier, 0, 2)} 分层={(layered ? "是" : "否")} " +
               $"AllowsTransparency={(allowsTransparency ? "是" : "否")} → {(software ? "软件渲染(分层窗口)" : "硬件加速(普通窗口)")}";
    }

    /// <summary>记录视频浮层的实际渲染路径(PlayerWindow 集成完成后调用)。</summary>
    public static void ReportOverlay(string name, bool allowsTransparency, long exStyle)
    {
        var line = DescribeOverlay(name, allowsTransparency, exStyle, ProcessTier);
        Services.DiagnosticsState.Set("UI 渲染路径", line);
        if (!Enabled) return;
        try { App.ReportNote("[UI探针] " + line); } catch { /* 诊断失败不影响播放 */ }
    }
}
