using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Helpers;

namespace BiliDesk.Services;

/// <summary>
/// 一条远端点播流(视频流或 input-slave 音轨)的本地 Range 缓存条目。
///
/// 目的(issue #67): libVLC 的 HTTP access 只做前向预读, 已播过的字节会被丢弃,
/// 回退时要重新向 CDN 发 Range → 3~4 秒缓冲。这里把 libVLC 实际拉过的字节顺手 tee 到本地文件,
/// 之后回退到已看过位置时直接从本地吐, 不再回源。libVLC 只看到一条普通的可 Range HTTP 流。
///
/// 工作方式(按请求读穿 / read-through): 收到 Range 请求后按目标区间顺序拼装响应 ——
/// 已缓存部分读本地文件, 缺口部分向 CDN 发新的 Range 请求(边写缓存边转发)。
///
/// 并发: 同一 token 可能同时有新旧两条请求(seek 时旧连接未断、新连接已来)。
///   - 文件读写全部在 <see cref="_fileGate"/> 短临界区内完成;
///   - 网络读写不持锁, 允许并发回源(极少数重复拉同一段, 字节相同、幂等, 无害)。
///
/// 不含任何播放语义: 只搬运字节+存盘, 不解容器、不改内容(原样转发)。
/// </summary>
internal sealed class PlaybackCacheEntry : IDisposable
{
    /// <summary>文件读/写块。</summary>
    private const int IoChunkBytes = 64 * 1024;

    private readonly string _url;
    private readonly string _referer;
    private readonly string _userAgent;
    private readonly string _cachePath;
    private readonly PlaybackCacheSession _owner;
    private readonly ByteRangeSet _ranges = new();

    private readonly object _fileGate = new();
    private FileStream? _write;
    private FileStream? _read;

    private long _total;               // 0 = 总长未知
    private bool _totalProbeFailed;
    private string? _contentType;
    private bool _cacheDisabled;       // IO 失败 / 超单流上限 → 只转发不缓存
    private volatile bool _disposed;

    private Task? _probeTask;

    public string Id { get; }
    public long CachedBytes => _ranges.CachedBytes;
    public DateTime LastAccessUtc { get; private set; } = DateTime.UtcNow;

    /// <summary>
    /// 回源建连超时。只约束 TCP+TLS 建连(正常 CDN 实测 ~200ms); 5s 足以覆盖慢网,
    /// 又不会让不可达的 PCDN 节点把 mpv 的 audio-files 从流拖到 15s 才发现打不开。
    /// </summary>
    private static readonly TimeSpan UpstreamConnectTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 上游响应头超时: 连上了却迟迟不回响应头(黑洞节点)也不能让 mpv 的 audio-files 挂几十秒。
    /// 只约束“发请求 + 读响应头”阶段; 响应头到达后立即取消定时器, 后续的长流式读取不受影响
    /// (长视频的总读取时长远大于 8s, 不能给整个 body 设总超时)。
    /// </summary>
    private static readonly TimeSpan UpstreamHeaderTimeout = TimeSpan.FromSeconds(8);

    // 注意声明顺序: CreateHttp() 会读 UpstreamConnectTimeout, 静态字段按声明顺序初始化;
    // 必须先声明超时常量再声明 Http, 否则会拿到 default(TimeSpan)=0 让 SocketsHttpHandler 抛异常。
    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var handler = new SocketsHttpHandler
        {
            // 必须不解压: 否则字节数与 Content-Length 对不上, Range 语义全乱。
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            ConnectTimeout = UpstreamConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public PlaybackCacheEntry(string id, string url, string cachePath,
        string referer, string userAgent, PlaybackCacheSession owner)
    {
        Id = id;
        _url = url;
        _cachePath = cachePath;
        _referer = referer;
        _userAgent = userAgent;
        _owner = owner;
        // 预热总长: 与 Media 创建并行; 起播时通常已经拿到, 基本不增加首帧等待。
        _ = EnsureTotalAsync();
    }

    private long Total => Interlocked.Read(ref _total);

    // ------------------------------------------------------------------ 服务一个请求

    /// <summary>处理 libVLC 的一个连接(一个 HTTP 请求), 直接写原始 HTTP 响应到 <paramref name="stream"/>。</summary>
    public async Task ServeAsync(NetworkStream stream, string method, string? rangeHeader)
    {
        if (_disposed)
        {
            await PlaybackCacheService.WriteSimpleAsync(stream, 404, "Not Found").ConfigureAwait(false);
            return;
        }
        LastAccessUtc = DateTime.UtcNow;

        try
        {
            var isHead = string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);

            var total = Total;

            if (total <= 0)
            {
                // 总长未知(预热探测尚未回来, 或探测受慢/不可达上游拖累):
                // 不再等后台探测完成 —— 否则不可达节点会让 mpv 的请求先陪探测等一个连接超时,
                // 再在转发时等第二个连接超时(实测 15s+15s≈30s 首帧)。直接一次回源、拿到响应头再转发。
                // 保留客户端请求的区间(闭区间 → 开区间; 开区间/后缀/无 Range 按到 EOF 处理),
                // 精确向上游要同一段, 不能把整文件都回给只请求了前 200KB 的播放器。
                var hasRange0 = HttpRangeHeader.TryParse(rangeHeader, 0, out var s0, out var e0, out _);
                var start0 = hasRange0 ? s0 : 0;
                long? endExclusive0 = hasRange0 && e0 >= 0 ? e0 + 1 : null;
                await ServeUnknownTotalAsync(stream, start0, endExclusive0, isHead).ConfigureAwait(false);
                return;
            }

            var hasRange = HttpRangeHeader.TryParse(rangeHeader, total, out var start, out var endInc, out _);
            if (!hasRange) { start = 0; endInc = total - 1; }

            if (start >= total || endInc < start)
            {
                await WriteHeaderAsync(stream, 416, "Range Not Satisfiable", new List<(string, string)>
                {
                    ("Content-Range", $"bytes */{total}"),
                    ("Content-Length", "0")
                }).ConfigureAwait(false);
                return;
            }

            var endEx = endInc + 1;
            var status = hasRange ? 206 : 200;
            var reason = hasRange ? "Partial Content" : "OK";
            var headers = BuildHeaders(start, endInc, total, endEx - start, hasRange);

            await WriteHeaderAsync(stream, status, reason, headers).ConfigureAwait(false);
            if (isHead) return;

            await ServeRangeAsync(start, endEx, stream).ConfigureAwait(false);
        }
        catch (IOException) { /* 客户端断开: 正常路径 */ }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("[PlayCache] serve 异常: " + ex);
        }
    }

    private List<(string, string)> BuildHeaders(long start, long endInc, long total, long length, bool partial)
    {
        var headers = new List<(string, string)>();
        if (!string.IsNullOrEmpty(_contentType)) headers.Add(("Content-Type", _contentType!));
        headers.Add(("Accept-Ranges", "bytes"));
        headers.Add(("Content-Length", length.ToString()));
        if (partial) headers.Add(("Content-Range", HttpRangeHeader.FormatContentRange(start, endInc, total)));
        return headers;
    }

    private static async Task WriteHeaderAsync(NetworkStream stream, int status, string reason,
        List<(string, string)> headers)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n");
        foreach (var (k, v) in headers)
            sb.Append(k).Append(": ").Append(v).Append("\r\n");
        sb.Append("Connection: close\r\n\r\n");
        var bytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(bytes).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    /// <summary>按 [start,endEx) 顺序拼装响应: 已缓存段读文件, 缺口段回源。</summary>
    private async Task ServeRangeAsync(long start, long endEx, Stream output)
    {
        var buf = new byte[IoChunkBytes];
        var pos = start;
        while (pos < endEx && !_disposed)
        {
            var cached = ReadCached(pos, endEx, buf);
            if (cached > 0)
            {
                await output.WriteAsync(buf.AsMemory(0, cached)).ConfigureAwait(false);
                pos += cached;
                continue;
            }

            var nextStart = _ranges.NextCachedStart(pos);
            var gapEnd = nextStart == long.MaxValue ? endEx : Math.Min(endEx, nextStart);
            if (gapEnd <= pos) gapEnd = endEx;   // 防御: 理论不会发生
            var moved = await FetchAndTeeAsync(pos, gapEnd, output).ConfigureAwait(false);
            if (moved <= 0) break;   // 回源失败/EOF: 停止(响应会被截断, 由播放器侧自愈兜底)
            pos += moved;
        }
    }

    /// <summary>
    /// 总长未知时的直接回源路径: 先向上游发一次 Range 请求([start, endExclusive) 或开区间),
    /// 拿到响应头后再决定写给客户端什么。
    ///   · 上游不可达 / 非成功状态 / 忽略 Range 返回 200 且起点 &gt; 0 → 明确回 502(或 416),
    ///     响应头尚未写给客户端, 可以干净地失败; 让 mpv 的 audio-files 从流快速失败, 而不是先收一个
    ///     200 空体(那会白等两段连接超时, 最终仍是音轨数 0);
    ///   · 上游成功 → 按上游给的 206/200 头(含 Content-Range / Content-Length)原样转发并写缓存,
    ///     206 只转发请求区间内的字节; 上游忽略 Range 返回 200 时整段透传(响应头/长度也按整段)。
    /// 对上游只发这一次请求, 不再和 ProbeTotalAsync 的探测串联。
    /// </summary>
    private async Task ServeUnknownTotalAsync(NetworkStream stream, long start, long? endExclusive, bool isHead)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _url);
            request.Headers.TryAddWithoutValidation("Referer", _referer);
            request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            // 无 Range / 后缀区间(总长未知无法定位)时不发 Range, 让上游回整段 200;
            // 有区间时发精确闭区间: bytes=start-(endExclusive-1), 开区间则不发结束位。
            if (start > 0 || endExclusive.HasValue)
                request.Headers.Range = new RangeHeaderValue(start,
                    endExclusive.HasValue ? endExclusive.Value - 1 : (long?)null);

            HttpResponseMessage resp;
            using var headerCts = new CancellationTokenSource(UpstreamHeaderTimeout);
            try
            {
                resp = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                    .ConfigureAwait(false);
                headerCts.CancelAfter(Timeout.InfiniteTimeSpan);   // 响应头已到: 流式读取不再受这个超时约束
            }
            catch
            {
                await PlaybackCacheService.WriteSimpleAsync(stream, 502, "Bad Gateway").ConfigureAwait(false);
                return;
            }

            using (resp)
            {
                if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    await PlaybackCacheService.WriteSimpleAsync(stream, 416, "Range Not Satisfiable").ConfigureAwait(false);
                    return;
                }
                if (!resp.IsSuccessStatusCode || (resp.StatusCode == HttpStatusCode.OK && start > 0))
                {
                    await PlaybackCacheService.WriteSimpleAsync(stream, 502, "Bad Gateway").ConfigureAwait(false);
                    return;
                }

                TryLearnMeta(resp);

                var isPartial = resp.StatusCode == HttpStatusCode.PartialContent;
                var status = isPartial ? 206 : 200;
                var headers = new List<(string, string)> { ("Accept-Ranges", "bytes") };
                if (!string.IsNullOrEmpty(_contentType)) headers.Add(("Content-Type", _contentType!));
                // 206 必须是上游对同一区间起点的真实分段响应: 起点不一致/缺失 Content-Range/空区间
                // 都在写响应头前判失败(502), 绝不能把偏移的字节当成客户端请求的区间转发或写缓存。
                // 200 是上游忽略 Range 返回的整段内容(只有 start==0 走到这里): 长度以整段为准。
                long? copyEnd = null;
                if (isPartial)
                {
                    var contentRange = resp.Content.Headers.ContentRange;
                    if (contentRange is not { HasRange: true, From: { } from, To: { } to }
                        || from != start || to < start)
                    {
                        await PlaybackCacheService.WriteSimpleAsync(stream, 502, "Bad Gateway").ConfigureAwait(false);
                        return;
                    }
                    // To 是闭区间末尾; 用 +1 变半开区间时防 long.MaxValue 溢出。
                    var upstreamEnd = to == long.MaxValue ? long.MaxValue : to + 1;
                    var forwardEnd = endExclusive.HasValue ? Math.Min(endExclusive.Value, upstreamEnd) : upstreamEnd;
                    if (forwardEnd <= start)
                    {
                        await PlaybackCacheService.WriteSimpleAsync(stream, 502, "Bad Gateway").ConfigureAwait(false);
                        return;
                    }
                    copyEnd = forwardEnd;
                    // 只按实际转发范围声明 Content-Range/Content-Length(上游可能多给或少给);
                    // 总长未知(Content-Range 的 total 为 *)时原样用 *, 不能拿分段长度冒充总长。
                    var totalSuffix = contentRange.HasLength && contentRange.Length is { } totalLen
                        ? totalLen.ToString(CultureInfo.InvariantCulture) : "*";
                    headers.Add(("Content-Range", $"bytes {start}-{forwardEnd - 1}/{totalSuffix}"));
                    headers.Add(("Content-Length", (forwardEnd - start).ToString(CultureInfo.InvariantCulture)));
                }
                else if (resp.Content.Headers.ContentLength is long length)
                {
                    headers.Add(("Content-Length", length.ToString(CultureInfo.InvariantCulture)));
                }

                await WriteHeaderAsync(stream, status, status == 206 ? "Partial Content" : "OK", headers)
                    .ConfigureAwait(false);
                if (isHead) return;

                await using var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                var buf = new byte[IoChunkBytes];
                var pos = start;
                while (!_disposed && (!copyEnd.HasValue || pos < copyEnd.Value))
                {
                    var want = copyEnd.HasValue
                        ? (int)Math.Min(buf.Length, copyEnd.Value - pos)
                        : buf.Length;
                    if (want <= 0) break;
                    int read;
                    try { read = await src.ReadAsync(buf.AsMemory(0, want)).ConfigureAwait(false); }
                    catch { break; }
                    if (read <= 0) break;
                    try { await stream.WriteAsync(buf.AsMemory(0, read)).ConfigureAwait(false); }
                    catch { break; }   // 客户端断开
                    TryCacheWrite(pos, buf, read);
                    pos += read;
                }
            }
        }
        catch
        {
            // 响应头已发出后上游断流等: 只能截断连接, 由播放器侧自愈兜底。
        }
    }

    // ------------------------------------------------------------------ 本地缓存 IO

    /// <summary>从本地缓存读一段(只在 [pos,endEx) 落在已缓存区间内时返回 &gt; 0)。</summary>
    private int ReadCached(long pos, long endEx, byte[] buf)
    {
        lock (_fileGate)
        {
            if (_read == null) return 0;
            var runEnd = _ranges.ContiguousEndFrom(pos);
            if (runEnd <= pos) return 0;
            var n = Math.Min(Math.Min(runEnd, endEx) - pos, buf.Length);
            if (n <= 0) return 0;
            try
            {
                _read.Position = pos;
                return _read.Read(buf, 0, (int)n);
            }
            catch
            {
                return 0;
            }
        }
    }

    private void TryCacheWrite(long pos, byte[] buf, int len)
    {
        if (_cacheDisabled || _disposed || len <= 0) return;
        if (_ranges.CachedBytes + len > PlaybackCacheService.MaxCacheBytesPerStream)
        {
            // 这条流已经缓存到上限: 后面只转发不再写盘(仍能正常播放, 只是不再"留住")
            _cacheDisabled = true;
            return;
        }

        var ok = false;
        lock (_fileGate)
        {
            try
            {
                if (_write == null) OpenFilesLocked();
                if (_write == null) { _cacheDisabled = true; return; }
                _write.Position = pos;
                _write.Write(buf, 0, len);
                _write.Flush();          // 刷到 OS(非 fsync): 让读句柄立即可见
                _ranges.Add(pos, pos + len);
                ok = true;
            }
            catch
            {
                _cacheDisabled = true;
            }
        }
        if (ok) _owner.OnEntryBytesWritten(this, len);
    }

    private void OpenFilesLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            // 先建写句柄(OpenOrCreate 会创建文件), 再开只读句柄: 只读 + OpenOrCreate 在文件不存在时会失败。
            _write = new FileStream(_cachePath, FileMode.OpenOrCreate, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None);
            _read = new FileStream(_cachePath, FileMode.OpenOrCreate, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None);
        }
        catch
        {
            try { _write?.Dispose(); } catch { /* ignore */ }
            try { _read?.Dispose(); } catch { /* ignore */ }
            _write = null;
            _read = null;
            _cacheDisabled = true;
        }
    }

    // ------------------------------------------------------------------ 回源

    /// <summary>
    /// 从 CDN 拉 <c>[pos, endExclusive)</c>, 边转发给客户端边写缓存。返回实际转发的字节数(0=失败/EOF)。
    /// <paramref name="endExclusive"/> 传 null 表示"开区间"(bytes=pos-), 一路流到 EOF。
    /// 不带 If-Range/If-None-Match(部分线路对条件 Range 敏感, 见 CdnService 注释)。
    ///
    /// 为什么一次拉整个缺口(而不是小段): 顺序播放时缺口就是"到文件末尾", 一次开区间请求
    /// 即可边播边缓存; 若按小段反复请求, 一部电影要发成千上万次 Range, 反而更慢。
    /// </summary>
    private async Task<long> FetchAndTeeAsync(long pos, long? endExclusive, Stream output)
    {
        if (endExclusive.HasValue && endExclusive.Value <= pos) return 0;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _url);
            request.Headers.TryAddWithoutValidation("Referer", _referer);
            request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            request.Headers.Range = new RangeHeaderValue(
                pos, endExclusive.HasValue ? endExclusive.Value - 1 : (long?)null);

            using var headerCts = new CancellationTokenSource(UpstreamHeaderTimeout);
            using var resp = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                .ConfigureAwait(false);
            headerCts.CancelAfter(Timeout.InfiniteTimeSpan);   // 响应头已到: 流式读取不再受这个超时约束
            if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) return 0;
            if (!resp.IsSuccessStatusCode) return 0;
            // 服务器忽略 Range 回了整段(200)且我们要的不是开头 ⇒ 字节对不上, 放弃。
            if (resp.StatusCode == HttpStatusCode.OK && pos > 0) return 0;

            TryLearnMeta(resp);

            await using var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            var buf = new byte[IoChunkBytes];
            var p = pos;
            while ((!endExclusive.HasValue || p < endExclusive.Value) && !_disposed)
            {
                var want = endExclusive.HasValue
                    ? (int)Math.Min(buf.Length, endExclusive.Value - p)
                    : buf.Length;
                int read;
                try { read = await src.ReadAsync(buf.AsMemory(0, want)).ConfigureAwait(false); }
                catch { break; }
                if (read <= 0) break;
                try { await output.WriteAsync(buf.AsMemory(0, read)).ConfigureAwait(false); }
                catch { break; }   // 客户端断开
                TryCacheWrite(p, buf, read);
                p += read;
            }
            return p - pos;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>从一次响应里学总长/类型(只在还未知时学)。</summary>
    private void TryLearnMeta(HttpResponseMessage resp)
    {
        if (Total <= 0)
        {
            long t = 0;
            var cr = resp.Content.Headers.ContentRange;
            if (resp.StatusCode == HttpStatusCode.PartialContent)
            {
                // 206 的 Content-Length 只是这一段分片的长度, 不能拿来当总长;
                // 只有 Content-Range 明确给出总长(bytes a-b/total)时才能学。
                if (cr is { HasLength: true, Length: { } len }) t = len;
            }
            else if (resp.StatusCode == HttpStatusCode.OK)
            {
                // 仅完整的 200 整段响应, Content-Length 才是总长。
                if (resp.Content.Headers.ContentLength is { } cl) t = cl;
            }
            else if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                if (cr is { HasLength: true, Length: { } len }) t = len;
            }
            if (t > 0) Interlocked.Exchange(ref _total, t);
        }
        _contentType ??= resp.Content.Headers.ContentType?.ToString();
    }

    /// <summary>首次(或长未知时)探测总长: 用 1 字节 Range 读响应头即得 total。</summary>
    private Task EnsureTotalAsync()
        => Total > 0 || _totalProbeFailed
            ? Task.CompletedTask
            : LazyInitializer.EnsureInitialized(ref _probeTask, ProbeTotalAsync);

    private async Task ProbeTotalAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(UpstreamHeaderTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, _url);
            request.Headers.TryAddWithoutValidation("Referer", _referer);
            request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            request.Headers.Range = new RangeHeaderValue(0, 0);

            using var resp = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) { _totalProbeFailed = true; return; }
            TryLearnMeta(resp);
            if (Total <= 0) _totalProbeFailed = true;
        }
        catch
        {
            _totalProbeFailed = true;
        }
    }

    // ------------------------------------------------------------------ 清理

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_fileGate)
        {
            try { _write?.Dispose(); } catch { /* ignore */ }
            try { _read?.Dispose(); } catch { /* ignore */ }
            _write = null;
            _read = null;
            _ranges.Clear();
        }
        try { if (File.Exists(_cachePath)) File.Delete(_cachePath); } catch { /* 下次启动 Prune 收拾 */ }
    }
}
