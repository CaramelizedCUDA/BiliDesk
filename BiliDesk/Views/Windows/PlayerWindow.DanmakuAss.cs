using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using BiliDesk.Helpers;
using BiliDesk.Services;

namespace BiliDesk.Views;

/// <summary>
/// VOD 弹幕的 ASS 字幕轨后端(mpv sub-add): 把过滤后的弹幕一次性排轨、生成常规 ASS 文件,
/// 交给 mpv/libass 在 GPU 视频输出管线上渲染 —— 彻底绕开 WPF AllowsTransparency 分层窗口的
/// 每帧软件合成; UI 线程不再有逐帧弹幕回调(WPF 的 CompositionTarget.Rendering 不挂、
/// DanmakuCanvas 保持为空)。
///
/// 生效条件(CanUseDanmakuAss): 点播/本地视频、弹幕开启、非直播、非聆听态、非胶囊底衬、
/// 未被环境变量 BILIDESK_DANMAKU_WPF=1 强制回退、且本次会话未确认过 mpv 字幕轨不可用。
/// 任一条件不满足 → 移除弹幕字幕轨并回退原 WPF 路径(直播弹幕始终走 WPF, 不受影响)。
///
/// 线程模型: 生成/写文件在后台线程(Task.Run); 状态字段只在 UI 线程读写; 代次(Gen)+媒体代次(Epoch)
/// 用来丢弃换片/设置连续变化期间过期的生成结果。
/// </summary>
public partial class PlayerWindow
{
    /// <summary>ASS 后端的状态集合(引用类型整体作为一个字段, 避免散落一堆值类型状态)。</summary>
    private sealed class DanmakuAssState
    {
        /// <summary>当前弹幕由 ASS 字幕轨接管(WPF 弹幕路径休眠)。</summary>
        public bool Active;
        /// <summary>本片/本会话已确认 mpv 字幕轨不可用(命令失败/写文件失败), 回退 WPF。</summary>
        public bool Unavailable;
        /// <summary>失败原因只记一次日志, 避免每次设置变化都刷。</summary>
        public bool UnavailableLogged;
        /// <summary>数据/参数变了, 需要重新生成。</summary>
        public bool Dirty;
        /// <summary>当前代次的后台生成在途。</summary>
        public bool Generating;
        /// <summary>代次: 每次请求/换片自增, 后台结果回来时对不上就丢弃。</summary>
        public int Gen;
        /// <summary>当前弹幕字幕轨的 mpv track id(-1 = 没有挂载)。</summary>
        public int TrackId = -1;
        /// <summary>当前轨道对应的 ASS 文件路径(空 = 没有)。</summary>
        public string FilePath = "";
        /// <summary>挂载轨道时的媒体代次: 换片/换清晰度后旧 id 不能拿去 sub-remove(新文件可能复用同一个 id)。</summary>
        public int Epoch = -1;
        /// <summary>防抖定时器(滑杆拖动/窗口缩放时合并连续请求)。</summary>
        public DispatcherTimer? Debounce;
        /// <summary>带空降时间点的弹幕命中框(脚本像素; 由最近一次成功应用的生成结果给出)。</summary>
        public IReadOnlyList<DanmakuAssHit> Hits = Array.Empty<DanmakuAssHit>();
        /// <summary>命中换算: 脚本像素 / DIP(= osd 宽 / 视频区 DIP 宽), 以及画面矩形在视频区里的 DIP 偏移(黑边)。</summary>
        public double HitScale = 1.0;
        public double HitOffsetX;
        public double HitOffsetY;
        /// <summary>上次核对轨道存活的时刻(TickCount64): seek/恢复会频繁触发 PLAYBACK_RESTART, 1.5s 内不重复读 track-list。</summary>
        public long LastTrackCheckTick;
    }

    private DanmakuAssState _danmakuAss = new();

    /// <summary>环境变量强制 WPF 弹幕(用于 A/B 对比或故障回退): BILIDESK_DANMAKU_WPF=1(非 0/false)。进程级只读一次。</summary>
    private static readonly bool DanmakuAssEnvOff = ComputeDanmakuAssEnvOff();

    private static bool ComputeDanmakuAssEnvOff()
    {
        var v = Environment.GetEnvironmentVariable("BILIDESK_DANMAKU_WPF");
        if (string.IsNullOrWhiteSpace(v)) return false;
        v = v!.Trim();
        return v != "0" && !string.Equals(v, "false", StringComparison.OrdinalIgnoreCase);
    }

    private static bool DanmakuAssDisabledByEnv() => DanmakuAssEnvOff;

    /// <summary>当前是否满足走 ASS 弹幕轨的条件(纯状态判断, 不发起生成)。</summary>
    private bool CanUseDanmakuAss(out string reason)
    {
        reason = "";
        if (_closing) { reason = "closing"; return false; }
        if (_danmakuAss.Unavailable) { reason = "unavailable"; return false; }
        if (DanmakuAssDisabledByEnv()) { reason = "env-wpf"; return false; }
        if (!_danmakuOn) { reason = "disabled"; return false; }
        if (_isLive) { reason = "live"; return false; }
        if (_isListenMode) { reason = "listen"; return false; }
        // 胶囊底衬(半透明圆角底 + 内边距变化)在 ASS 里无法精确还原, 按约定自动回退 WPF。
        if (_danmakuPill) { reason = "pill"; return false; }
        if (_mpv == null) { reason = "no-mpv"; return false; }
        return true;
    }

    /// <summary>ASS 后端是否处于优选状态(DispatchDanmaku / 发送弹幕用它决定不创建 WPF 元素)。</summary>
    private bool PreferDanmakuAssBackend() => _danmakuOn && CanUseDanmakuAss(out _);

    private void LogDanmakuAss(int events, int chars, long generatedMs, bool applied, string reason)
    {
        try
        {
            var bvid = string.IsNullOrEmpty(_currentBvid) ? "-" : _currentBvid;
            // 只写安全字段: bvid/条数/字符数/耗时/结果/原因; 不写弹幕原文、不写文件路径或任何 URL。
            WritePlayerDebug($"[DanmakuAss] bvid={bvid} events={events} chars={chars} generatedMs={generatedMs} applied={(applied ? "true" : "false")} reason={reason}\n");
        }
        catch { /* 诊断日志失败不影响播放 */ }
    }

    private static string DanmakuAssDirectory()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BiliDesk", "danmaku-ass");

    /// <summary>写 ASS 到独立缓存目录(先写 .tmp 再原子替换); 文件名单调递增, 不与 mpv 已打开的文件冲突。失败返回空串。</summary>
    private static string TryWriteDanmakuAssFile(string assText, int gen)
    {
        try
        {
            var dir = DanmakuAssDirectory();
            Directory.CreateDirectory(dir);
            var pid = Environment.ProcessId;
            var stamp = Environment.TickCount64;
            var name = $"dm_{pid}_{gen}_{stamp}.ass";
            var path = Path.Combine(dir, name);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, assText, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
            return path;
        }
        catch { return ""; }
    }

    private static void TryDeleteDanmakuAssFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { /* mpv 可能还握着句柄, 留给下次清理 */ }
    }

    /// <summary>清理本进程遗留的旧弹幕 ASS(挂载失败/中途退出留下的), 以及超过一天的陈旧文件。</summary>
    private static void CleanupStaleDanmakuAssFiles()
    {
        try
        {
            var dir = DanmakuAssDirectory();
            if (!Directory.Exists(dir)) return;
            var pidTag = $"dm_{Environment.ProcessId}_";
            var now = DateTime.UtcNow;
            var staleOurs = now.AddMinutes(-10);
            var staleAny = now.AddDays(-1);
            foreach (var file in Directory.EnumerateFiles(dir, "dm_*.ass"))
            {
                try
                {
                    var name = Path.GetFileName(file);
                    // 本进程超过 10 分钟的(已换轨/失败遗留; 不碰可能仍被另一个播放器窗口挂着的近期文件), 或任何进程一天前的。
                    var isOursOld = name.StartsWith(pidTag, StringComparison.Ordinal) && File.GetLastWriteTimeUtc(file) < staleOurs;
                    if (isOursOld || File.GetLastWriteTimeUtc(file) < staleAny)
                        File.Delete(file);
                }
                catch { /* 单文件失败忽略 */ }
            }
        }
        catch { }
    }

    /// <summary>弹幕开关/设置/过滤/发送/加载变化后统一入口: 决定重建 ASS 还是回退 WPF。</summary>
    private void RequestDanmakuAssRefresh(bool immediate = false)
    {
        if (_closing) return;
        if (!CanUseDanmakuAss(out _))
        {
            DisarmDanmakuAss();
            return;
        }
        _danmakuAss.Dirty = true;
        if (immediate)
        {
            StopDanmakuAssDebounce();
            _ = GenerateAndApplyDanmakuAssAsync();
        }
        else
        {
            StartDanmakuAssDebounce();
        }
    }

    private void StartDanmakuAssDebounce()
    {
        if (_danmakuAss.Debounce == null)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                _ = GenerateAndApplyDanmakuAssAsync();
            };
            _danmakuAss.Debounce = timer;
        }
        _danmakuAss.Debounce.Stop();
        _danmakuAss.Debounce.Start();
    }

    private void StopDanmakuAssDebounce() => _danmakuAss.Debounce?.Stop();

    /// <summary>
    /// 不再满足 ASS 条件(关闭弹幕/直播/胶囊/环境变量强制 WPF/不可用)时:, 
    /// 作废在途生成、移除弹幕字幕轨、删除缓存文件; 若之前由 ASS 接管则把 WPF 路径从当前位置接续起来。
    /// </summary>
    private void DisarmDanmakuAss()
    {
        PerfProbe.NotePlayerDanmaku(false);
        _danmakuAss.Gen++;
        _danmakuAss.Dirty = false;
        StopDanmakuAssDebounce();
        var wasActive = _danmakuAss.Active;
        if (_danmakuAss.TrackId >= 0 || _danmakuAss.FilePath.Length > 0)
            RemoveDanmakuAssTrackCore();
        _danmakuAss.Active = false;
        if (wasActive && !_closing && _mpv != null)
            ActivateWpfDanmakuFallback();
    }

    /// <summary>移除已挂载的弹幕字幕轨(只删自己这一条; 若媒体已切换则只清字段, 不拿旧 id 去删新文件的轨)。</summary>
    private void RemoveDanmakuAssTrackCore()
    {
        var id = _danmakuAss.TrackId;
        var sameMedia = _danmakuAss.Epoch == _mediaEpoch;
        _danmakuAss.TrackId = -1;
        var path = _danmakuAss.FilePath;
        _danmakuAss.FilePath = "";
        _danmakuAss.Hits = Array.Empty<DanmakuAssHit>();
        if (id >= 0 && sameMedia && _mpv != null)
        {
            try { _mpv.RemoveExternalSubtitle(id); } catch { }
        }
        if (path.Length > 0) TryDeleteDanmakuAssFile(path);
    }

    /// <summary>把 WPF 弹幕路径从当前位置接续起来(ASS 不可用/被禁用/胶囊开启时)。</summary>
    private void ActivateWpfDanmakuFallback()
    {
        _danmakuAss.Active = false;
        try { StopDanmakuClock(); } catch { }
        try { DanmakuCanvas?.Children.Clear(); } catch { }
        ResetLanes();
        if (_closing || _mpv == null) return;
        try { _indexInLib = LowerBound(_danmaku, Math.Max(0.0, EngineTimeMs / 1000.0)); } catch { _indexInLib = 0; }
        // 若此刻已起播且弹幕开着, 立刻补发当前位置的弹幕; CanUse=false 时 DispatchDanmaku 不会被 ASS 早退挡掉。
        try { if (_danmakuOn && EngineLengthMs > 0) DispatchDanmaku(); } catch { }
    }

    /// <summary>换片/重置时调用(ResetForNewMedia): mpv 会随文件卸载旧字幕轨, 这里不发 sub-remove, 只清状态/删文件/作废在途生成。</summary>
    private void ResetDanmakuAssForNewMedia()
    {
        PerfProbe.NotePlayerDanmaku(false);
        _danmakuAss.Gen++;
        _danmakuAss.Dirty = false;
        _danmakuAss.Generating = false;
        _danmakuAss.Active = false;
        _danmakuAss.TrackId = -1;
        _danmakuAss.Epoch = -1;
        _danmakuAss.Unavailable = false;
        StopDanmakuAssDebounce();
        var old = _danmakuAss.FilePath;
        _danmakuAss.FilePath = "";
        _danmakuAss.Hits = Array.Empty<DanmakuAssHit>();
        if (old.Length > 0) TryDeleteDanmakuAssFile(old);
    }

    /// <summary>关窗时调用: 移除弹幕字幕轨、停防抖、作废生成、删缓存文件。</summary>
    private void DisposeDanmakuAssOnClose()
    {
        _danmakuAss.Gen++;
        _danmakuAss.Dirty = false;
        _danmakuAss.Active = false;
        StopDanmakuAssDebounce();
        _danmakuAss.Debounce = null;
        var id = _danmakuAss.TrackId;
        var sameMedia = _danmakuAss.Epoch == _mediaEpoch;
        _danmakuAss.TrackId = -1;
        var path = _danmakuAss.FilePath;
        _danmakuAss.FilePath = "";
        _danmakuAss.Hits = Array.Empty<DanmakuAssHit>();
        if (id >= 0 && sameMedia && _mpv != null)
        {
            try { _mpv.RemoveExternalSubtitle(id); } catch { }
        }
        if (path.Length > 0) TryDeleteDanmakuAssFile(path);
    }

    /// <summary>核对当前记录的弹幕字幕轨是否仍真实存在于 mpv 的 track-list 里(媒体重载/聆听切换会卸载旧轨, 字段却来不及清)。</summary>
    private bool IsDanmakuAssTrackAlive()
    {
        if (_danmakuAss.TrackId < 0 || _mpv == null) return false;
        try
        {
            foreach (var t in _mpv.GetTracks())
            {
                if (t.Id == _danmakuAss.TrackId
                    && string.Equals(t.Type, "sub", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(t.Title, DanmakuAssRenderer.TrackTitle, StringComparison.Ordinal))
                    return true;
            }
        }
        catch { /* 刚失效的引擎: 当作轨不在了, 下面重建会走失败回退 */ }
        return false;
    }

    /// <summary>
    /// ASS 弹幕后端下的空降时间点命中(与 WPF 版 HitDanmakuTimestamp 同一手势语义):
    /// 按当前媒体时间 + 排轨结果(脚本像素)现算每条带时间点弹幕的矩形, 再换算到 VideoAreaRoot 的 DIP 坐标。
    /// 命中范围取整条弹幕; 固定弹幕淡出到很淡后不再可点; 倒序遍历 = 后画在上。
    /// </summary>
    private long? HitDanmakuAssTimestamp(Point pointInVideoArea)
    {
        if (_closing || _isLive || _mpv == null || !_danmakuAss.Active || _danmakuAss.Hits.Count == 0) return null;
        double now;
        try { now = EngineTimeMs / 1000.0; } catch { return null; }
        if (now < 0) return null;
        var scale = _danmakuAss.HitScale > 0 ? _danmakuAss.HitScale : 1.0;
        var ox = _danmakuAss.HitOffsetX;
        var oy = _danmakuAss.HitOffsetY;
        var hits = _danmakuAss.Hits;
        for (var i = hits.Count - 1; i >= 0; i--)
        {
            var h = hits[i];
            var end = h.StartSeconds + h.DurationSeconds;
            if (now < h.StartSeconds || now > end) continue;
            if (h.IsFixed && end - now < 0.3) continue; // 淡出到几乎不可见时不再可点(近似 WPF 的 Opacity<0.25)
            double x = h.X1;
            if (!h.IsFixed && h.DurationSeconds > 0)
            {
                var p = Math.Clamp((now - h.StartSeconds) / h.DurationSeconds, 0.0, 1.0);
                x = h.X1 + (h.X2 - h.X1) * p;
            }
            var left = ox + x / scale;
            var top = oy + h.Y / scale;
            var width = h.Width / scale;
            var height = h.LaneHeight / scale;
            if (pointInVideoArea.X < left || pointInVideoArea.X > left + width) continue;
            if (pointInVideoArea.Y < top || pointInVideoArea.Y > top + height) continue;
            return h.TimestampMs;
        }
        return null;
    }
    /// <summary>起播/恢复(MediaPlayer 的 PLAYBACK_RESTART)时调用: 首次挂载/换清晰度/聆听切换/媒体重载后重挂或自愈弹幕字幕轨。</summary>
    private void OnDanmakuAssPlaybackReady()
    {
        if (_closing || _isLive || _isListenMode) return;
        if (!CanUseDanmakuAss(out _)) return;
        // 已挂且同片: 再核对轨道真的还在(同片重载媒体/退出聆听后旧轨已被 mpv 卸载, 必须重建)。
        // 节流: PLAYBACK_RESTART 在每次 seek/解除暂停后都会来, 1.5s 内不重复读 track-list(20+ 次原生属性读)。
        if (_danmakuAss.Active && _danmakuAss.Epoch == _mediaEpoch)
        {
            var now = Environment.TickCount64;
            if (now - _danmakuAss.LastTrackCheckTick < 1500) return;
            _danmakuAss.LastTrackCheckTick = now;
            if (IsDanmakuAssTrackAlive()) return;
        }
        RequestDanmakuAssRefresh(immediate: true);
    }

    /// <summary>视频区尺寸变化时调用(窗口缩放/全屏/铺满): 防抖重建, 让 PlayRes 与画面矩形匹配。</summary>
    private void OnDanmakuAssViewportChanged()
    {
        if (_closing) return;
        if (!CanUseDanmakuAss(out _)) return;
        if (!_danmakuAss.Active && !_danmakuAss.Generating && !_danmakuAss.Dirty) return;
        RequestDanmakuAssRefresh(immediate: false);
    }

    /// <summary>
    /// 读取当前渲染参数快照(必须在 UI 线程调用):
    ///   · 脚本像素 = mpv 的 OSD 像素。osd-dimensions 给出窗口 OSD 尺寸与视频画面四周黑边(mt/mb/ml/mr),
    ///     常规 ASS 字幕坐标映射到视频画面矩形 → PlayRes = (osd.w-ml-mr, osd.h-mt-mb);
    ///     osd-dimensions 暂时拿不到时退回视频区的物理像素尺寸(按 DPI 缩放换算), 等起播/尺寸回调再重建。
    ///   · scale = osd.w / 视频区 DIP 宽(通常等于 DPI 缩放): 字号/边距/间距都乘它换算成 OSD 像素。
    /// </summary>
    private DanmakuAssOptions SnapshotDanmakuAssOptions(out double hitScale, out double hitOffsetX, out double hitOffsetY)
    {
        hitScale = 1.0; hitOffsetX = 0; hitOffsetY = 0;
        var dpi = 1.0;
        try { dpi = VisualTreeHelper.GetDpi(this).DpiScaleX; } catch { }
        if (dpi <= 0 || double.IsNaN(dpi) || double.IsInfinity(dpi)) dpi = 1.0;
        var areaW = DanmakuCanvas?.ActualWidth ?? 0;
        var areaH = DanmakuCanvas?.ActualHeight ?? 0;
        if (areaW <= 0) areaW = VideoAreaRoot?.ActualWidth ?? 0;
        if (areaH <= 0) areaH = VideoAreaRoot?.ActualHeight ?? 0;
        var osdW = 0.0; var osdH = 0.0; var ml = 0.0; var mr = 0.0; var mt = 0.0; var mb = 0.0;
        string? dims = null;
        try { dims = _mpv?.GetPropertyString("osd-dimensions"); } catch { }
        var hasOsd = DanmakuAssViewport.TryParseOsdDimensions(dims, out osdW, out osdH, out ml, out mr, out mt, out mb);
        var scale = dpi;
        double scriptW, scriptH;
        var ratioOk = hasOsd && areaW > 0 && osdW / areaW > 0.1 && osdW / areaW < 16.0;
        if (ratioOk)
        {
            scale = osdW / areaW;
            scriptW = Math.Max(1.0, osdW - ml - mr);
            scriptH = Math.Max(1.0, osdH - mt - mb);
            // 命中换算: 画面矩形左上角相对视频区的 DIP 偏移就是左/上黑边; 脚本像素 ÷ scale = DIP。
            hitScale = scale;
            hitOffsetX = ml / scale;
            hitOffsetY = mt / scale;
        }
        else
        {
            scriptW = Math.Max(1.0, areaW * scale);
            scriptH = Math.Max(1.0, areaH * scale);
            hitScale = scale;
        }
        var fontName = DanmakuAssRenderer.ResolveFontName(UiFont.Current.Source);
        return new DanmakuAssOptions
        {
            CanvasWidth = scriptW,
            CanvasHeight = scriptH,
            FontSize = _danmakuFontSize * scale,
            Opacity = _danmakuOpacity,
            SpeedLevel = _danmakuSpeedLevel,
            Effect = _danmakuTextEffect,
            Colorful = _danmakuColorful,
            AreaRatio = _danmakuAreaRatio,
            FontName = fontName,
            TopOffset = 6.0 * scale,
            LaneGap = 12.0 * scale,
        };
    }

    /// <summary>后台生成 ASS → 写文件 → UI 线程挂到 mpv 字幕轨(失败自动回退 WPF 并记一次安全日志)。</summary>
    private async Task GenerateAndApplyDanmakuAssAsync()
    {
        if (_closing) return;
        if (!CanUseDanmakuAss(out _)) { DisarmDanmakuAss(); return; }
        if (_danmakuAss.Generating) { _danmakuAss.Dirty = true; return; }
        if (_mpv == null) return;
        var lengthMs = 0L;
        try { lengthMs = EngineLengthMs; } catch { }
        if (lengthMs <= 0) return; // 还没起播/时长未知: 等 OnDanmakuAssPlaybackReady 再触发
        if (_danmaku.Count == 0) { DisarmDanmakuAss(); return; }

        var gen = ++_danmakuAss.Gen;
        var epoch = _mediaEpoch;
        var opts = SnapshotDanmakuAssOptions(out var hitScale, out var hitOffsetX, out var hitOffsetY);
        var items = _danmaku.ToArray(); // 后台线程只读副本, 不碰 UI 线程的 List
        var sw = Stopwatch.StartNew();
        _danmakuAss.Generating = true;
        _danmakuAss.Dirty = false;
        DanmakuAssResult? result = null;
        var filePath = "";
        var failed = "";
        try
        {
            var built = await Task.Run(() =>
            {
                var r = DanmakuAssRenderer.Build(items, opts,
                    text => DanmakuAssTextMeasurer.Measure(text, opts.FontName, opts.FontSize));
                var p = r.EventCount > 0 ? TryWriteDanmakuAssFile(r.Text, gen) : "";
                return (Result: r, Path: p);
            });
            result = built.Result;
            filePath = built.Path;
        }
        catch (Exception ex)
        {
            failed = ex.GetType().Name;
        }
        var generatedMs = sw.ElapsedMilliseconds;
        // 过期(换片/更新一代生成已启动/窗口关闭): 丢弃结果并删掉本代临时文件。
        if (_closing || gen != _danmakuAss.Gen || epoch != _mediaEpoch)
        {
            if (filePath.Length > 0) TryDeleteDanmakuAssFile(filePath);
            return;
        }
        _danmakuAss.Generating = false;
        if (result == null)
        {
            MarkDanmakuAssUnavailable(resultEvents: 0, chars: 0, generatedMs, reason: "generate-failed:" + failed, wasActive: _danmakuAss.Active);
            return;
        }
        if (result.EventCount == 0)
        {
            // 没有任何事件(空列表或全部被排轨丢弃): 移除旧轨即可, 不标 Unavailable, 后续新弹幕还会再触发生成。
            RemoveDanmakuAssTrackCore();
            _danmakuAss.Active = false;
            LogDanmakuAss(0, result.Text.Length, generatedMs, applied: false, reason: "empty");
            return;
        }
        if (filePath.Length == 0)
        {
            MarkDanmakuAssUnavailable(result.EventCount, result.Text.Length, generatedMs, "write-failed", _danmakuAss.Active);
            return;
        }

        // ---- UI 线程: 换轨。先移除同片的旧弹幕轨(不碰其它字幕轨), 再 sub-add ... select 新文件。
        var previousPath = _danmakuAss.FilePath;
        if (_danmakuAss.TrackId >= 0) RemoveDanmakuAssTrackCore();
        var err = "";
        var trackId = _mpv != null
            ? _mpv.AddExternalSubtitle(filePath, DanmakuAssRenderer.TrackTitle, DanmakuAssRenderer.TrackLang, out err)
            : -1;
        if (trackId < 0)
        {
            TryDeleteDanmakuAssFile(filePath);
            MarkDanmakuAssUnavailable(result.EventCount, result.Text.Length, generatedMs, "sub-add:" + err, _danmakuAss.Active);
            return;
        }
        _danmakuAss.TrackId = trackId;
        _danmakuAss.FilePath = filePath;
        _danmakuAss.Epoch = epoch;
        _danmakuAss.Active = true;
        PerfProbe.NotePlayerDanmaku(true);
        // 空降时间点命中框随轨道一起生效(ASS 模式没有 WPF 元素, HitDanmakuTimestamp 改用这份元数据)。
        _danmakuAss.Hits = result.Hits;
        _danmakuAss.HitScale = hitScale;
        _danmakuAss.HitOffsetX = hitOffsetX;
        _danmakuAss.HitOffsetY = hitOffsetY;
        _danmakuAss.Unavailable = false;
        _danmakuAss.UnavailableLogged = false;
        _danmakuAss.LastTrackCheckTick = Environment.TickCount64;
        if (previousPath.Length > 0 && !string.Equals(previousPath, filePath, StringComparison.Ordinal))
            TryDeleteDanmakuAssFile(previousPath);
        CleanupStaleDanmakuAssFiles();
        // 确保 WPF 弹幕层彻底休眠: 清掉残留元素、解绑逐帧推进器(不会再有每帧软件合成)。
        try { StopDanmakuClock(); } catch { }
        try { DanmakuCanvas?.Children.Clear(); } catch { }
        ResetLanes();
        LogDanmakuAss(result.EventCount, result.Text.Length, generatedMs, applied: true, reason: "ok");
        // 生成期间又有新请求(例如设置又变了): 立刻按最新状态再生成一轮。
        if (_danmakuAss.Dirty && !_closing) _ = GenerateAndApplyDanmakuAssAsync();
    }

    /// <summary>生成/写文件/sub-add 失败: 本片标记不可用, 回退 WPF 并只记一次安全日志(不弹 Toast 打扰)。</summary>
    private void MarkDanmakuAssUnavailable(int resultEvents, int chars, long generatedMs, string reason, bool wasActive)
    {
        // 失败前若已有旧弹幕轨在显示(重建失败场景), 必须先摘掉它: 否则旧 ASS 轨与回退后的 WPF 弹幕会两套同时显示。
        if (_danmakuAss.TrackId >= 0 || _danmakuAss.FilePath.Length > 0) RemoveDanmakuAssTrackCore();
        _danmakuAss.Unavailable = true;
        PerfProbe.NotePlayerDanmaku(false);
        if (!_danmakuAss.UnavailableLogged)
        {
            _danmakuAss.UnavailableLogged = true;
            LogDanmakuAss(resultEvents, chars, generatedMs, applied: false, reason: reason.Length > 80 ? reason[..80] : reason);
        }
        _danmakuAss.Active = false;
        if (!_closing && _mpv != null && (wasActive || _danmakuOn))
            ActivateWpfDanmakuFallback();
    }
}
