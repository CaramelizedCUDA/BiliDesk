using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Media;

namespace BiliDesk.Helpers;

/// <summary>
/// 滚动诊断时序记录（仅 BILIDESK_SCROLL_DIAG=1 时启用，默认零开销）。
/// 记录同一 QPC 时钟下的 render（WPF Rendering 回调）、push（WheelScroll 决定的新偏移）、
/// applied（ScrollViewer 实际发出的纵向 ScrollChanged）事件，用于区分「推偏移 → 布局生效 → 呈现」各环节。
/// 只做时间戳入队，文件写入在后台线程。
/// </summary>
public static class ScrollDiag
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("BILIDESK_SCROLL_DIAG") == "1";
    private static readonly ConcurrentQueue<string> Q = new();
    private static readonly AutoResetEvent Wake = new(false);
    private static Thread? _writer;
    private static string? _path;
    private static int _installed;

    public static string? FilePath => _path;

    public static void Install()
    {
        if (!Enabled || Interlocked.Exchange(ref _installed, 1) != 0) return;
        _path = Environment.GetEnvironmentVariable("BILIDESK_SCROLL_DIAG_FILE");
        if (string.IsNullOrEmpty(_path))
            _path = Path.Combine(Path.GetTempPath(), "bilidesk-scroll-diag-" + Environment.ProcessId + ".csv");
        _writer = new Thread(WriterLoop) { IsBackground = true, Name = "BiliDesk.ScrollDiag" };
        _writer.Start();
        CompositionTarget.Rendering += (_, _) => Note("render", 0, 0);
        Q.Enqueue("qpc,kind,a,b");
        Wake.Set();
    }

    private static long Ts() => Stopwatch.GetTimestamp();

    public static void Note(string kind, double a = 0, double b = 0)
    {
        if (!Enabled) return;
        Q.Enqueue(Ts().ToString() + "," + kind + "," + a.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) + "," + b.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
        if ((Q.Count & 63) == 0) { try { Wake.Set(); } catch { } }
    }

    private static void WriterLoop()
    {
        try
        {
            using var sw = new StreamWriter(_path!, false) { AutoFlush = false };
            while (true)
            {
                while (Q.TryDequeue(out var line)) sw.WriteLine(line);
                sw.Flush();
                Wake.WaitOne(200);
            }
        }
        catch { }
    }
}
