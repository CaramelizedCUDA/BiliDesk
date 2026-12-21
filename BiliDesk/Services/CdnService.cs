using System;
using System.Collections.Generic;
using System.Linq;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>
/// CDN(线路)选择。只剩两件事: 跟随服务端(默认, 不换 host)与手动指定 CDN, 两者都能屏蔽 PCDN。
/// <see cref="CdnSelectMode.Auto"/> 成员仍保留, 但只是 settings.json 的反序列化兼容。
///
/// 自动测速策略已移除: 换 host 后部分线路的持续吞吐/抖动反而更差(卡顿变多),
/// 且它引入的缓存/预热/测速报告与"能否正常播放、能否拖进度条"无关。
///
/// 换 host 的边界: 同一份视频的 baseUrl/backupUrl 只有 host 不同, path 与 query(含签名)一致,
/// 所以换 host 通常有效; 但模板 host 为 `*.mcdn.bilivideo.cn` 时签名与该 host 绑死,
/// 换成任何标准 CDN 一律 403, 因此本类永远不会拿 mcdn 主机当模板(见 IsSwappableTemplate)。
/// 其它 host(`upos-sz-mirror*` / `estgoss` / `bcache`)可替换；伪装域 `*.edge.mountaintoys.cn`
/// 实测同样与签名 host 绑定(换标准 CDN 403)，不能当模板。
///
/// PCDN 有两种写法(也见 CdnOption): 域名带 `mcdn.` / `pcdn.`, 或伪装域名
/// `*.edge.mountaintoys.cn` —— 伪装域的 os 参数可以是 mcdn / coso1bv / bcache 等,
/// 所以该域整域按 PCDN 处理(其它域再靠 query 里的 os=mcdn 认)。
///
/// 伪装域名不能只认 `os=mcdn`: 实测同一域 `*.edge.mountaintoys.cn` 下还有
/// `os=coso1bv` / `os=bcache` 的音频地址(伪装成 COS/bcache 标签, 域名本身就是 PCDN 边缘节点)。
/// 这类节点可能直接连不上; 而它的签名与 host 绑定 —— 实测把它的 URL 换到
/// `cn-gddg-cm-01-0x.bilivideo.com` / `upos-sz-mirror*.bilivideo.com` 全部 403,
/// 所以屏蔽 PCDN 的安全兜底只能是选接口同时给的正常 backupUrl 或重新取流，绝不能盲目换 host。
///
/// 不要按 host 名给线路打"不能 seek"的黑名单: 同一份签名换到任何 host, 条件 Range 全部 206,
/// 复现不出 412。真正的缺陷在重建定位上(见 PlayerWindow 的 :start-time 兜底), 与线路无关,
/// 所以本类不参与"能不能 seek"的判断。
/// </summary>
public sealed class CdnService
{
    public static CdnService Instance { get; } = new();

    private CdnService() { }

    /// <summary>
    /// 给一条媒体 URL 选线路。
    ///
    /// 返回的 URL 只换了 host(scheme/path/query 原样保留)。
    /// 保留 Task 返回值以免改动调用点签名(它从来不会真的异步等待)。
    /// </summary>
    /// <param name="url">服务端给的一条 baseUrl(作为原样回退用)</param>
    /// <param name="allCandidates">该流的全部候选(含 baseUrl 与所有 backupUrl)</param>
    public Task<string> SelectUrlAsync(string url, IReadOnlyList<string> allCandidates)
    {
        var pool = BuildPool(url, allCandidates);

        var settings = SettingsStore.Instance;
        if (settings.CdnMode == CdnSelectMode.Manual &&
            CdnOption.ById(settings.CdnManualId) is { } target &&
            TryBuildSwapped(pool, target.Host) is { } manualUrl)
        {
            return Task.FromResult(manualUrl);
        }

        // 跟随服务端(默认), 以及"手动指定但拿不到目标"时的回落。
        return Task.FromResult(pool[0]);
    }

    /// <summary>
    /// 音轨等**次要流**用的线路选择: 与视频同一条路, 不单独测速。
    ///
    /// 为什么音轨不单独挑: 它只有 0.1~0.2Mbps, 单独挑一条纯属浪费; 而且它与视频
    /// 属于同一个 input(DASH 靠 input-slave 挂进来), 用同一家 CDN 反而更稳。
    /// 音轨不需要绕开任何线路: 拖垮定位的是视频那条流的 host 替换, 不是音轨。
    /// </summary>
    public string SelectSecondaryUrl(string url, IReadOnlyList<string> allCandidates)
    {
        var pool = BuildPool(url, allCandidates);

        var settings = SettingsStore.Instance;
        if (settings.CdnMode == CdnSelectMode.Manual &&
            CdnOption.ById(settings.CdnManualId) is { } target &&
            TryBuildSwapped(pool, target.Host) is { } manualUrl)
        {
            return manualUrl;
        }

        return pool[0];
    }

    /// <summary>
    /// 组出可用的候选池: 先按「屏蔽 PCDN」过滤, 再兜底到不过滤。
    ///
    /// 过滤后一条不剩(整条流全是 PCDN)时的兜底:
    ///   · 不盲目换 host —— 伪装域 `*.edge.mountaintoys.cn` 的签名与 host 绑定, 实测换标准 CDN 全部 403;
    ///   · 只把候选排个优先级再原样使用: 可达概率较高的 `mcdn.bilivideo.cn` 等排前,
    ///     连不上的伪装域 `*.edge.mountaintoys.cn` 排最后(实测前者 206/后者连接超时);
    ///   · 真正的重取 playurl / 换音质档由上层(取流与播放自愈)负责, 本类不凭空造地址。
    /// </summary>
    private static List<string> BuildPool(string url, IReadOnlyList<string> allCandidates)
    {
        var blockPcdn = SettingsStore.Instance.BlockPcdn;
        var pool = blockPcdn
            ? allCandidates.Where(u => !IsPcdn(u)).ToList()
            : new List<string>(allCandidates);
        if (pool.Count == 0 && blockPcdn && allCandidates.Count > 0)
        {
            // 全 PCDN: 稳定保留原顺序的前提下, 把伪装域排到最后(OrderBy 是稳定排序)。
            pool = allCandidates.Where(u => !string.IsNullOrWhiteSpace(u))
                .OrderBy(PcdnFallbackRank).ToList();
        }
        if (pool.Count == 0) pool = new List<string> { url };
        return pool;
    }

    /// <summary>全 PCDN 兜底时的排序键: 普通 PCDN(如 mcdn.bilivideo.cn)=1, 伪装域(*.edge.mountaintoys.cn)=2。</summary>
    private static int PcdnFallbackRank(string url)
        => IsMountaintoysHost(SafeHost(url)) ? 2 : 1;

    /// <summary>
    /// 从池子里挑一个**可换模板**, 换成指定 host。
    /// 找不到可换模板(全是 mcdn/伪装域)时返回 null —— 那种情况换 host 必 403(见类注释)。
    /// BlockPcdn=true 且池中只有 PCDN 候选时绝不换 host(由调用方回落 pool[0])。
    /// </summary>
    private static string? TryBuildSwapped(List<string> pool, string targetHost)
    {
        // 优先拿非 PCDN 的候选当模板: 伪装域(`*.edge.mountaintoys.cn`)/mcdn 的签名与 host 绑定,
        // 拿它换 host 会 403。BlockPcdn=true 时池里若有 PCDN 只是因为全都是 PCDN(兜底排序),
        // 此时不能把 PCDN 模板换到手动目标 host —— 直接不换, 由调用方回落到 pool[0]。
        var template = pool.FirstOrDefault(u => IsSwappableTemplate(u) && !IsPcdn(u));
        if (template == null && !SettingsStore.Instance.BlockPcdn)
            template = pool.FirstOrDefault(IsSwappableTemplate);
        return template == null ? null : ReplaceHost(template, targetHost);
    }

    /// <summary>
    /// 这条线路能不能当"换 host 的模板"。
    ///
    /// `*.mcdn.bilivideo.cn` 的签名与该 host 绑死, 换成任何标准 CDN 都 403,
    /// 所以它不能当模板。伪装域 `*.edge.mountaintoys.cn` 实测同样 403 (os=coso1bv/bcache),
    /// 也不能当模板。其它 host(upos-* / estgoss / bcache)都可以。
    /// </summary>
    private static bool IsSwappableTemplate(string url)
    {
        var host = SafeHost(url);
        return host.Length > 0 &&
               !host.Contains("mcdn.", StringComparison.OrdinalIgnoreCase) &&
               !IsMountaintoysHost(host);
    }

    private static string SafeHost(string url)
    {
        try { return new Uri(url).Host; } catch { return ""; }
    }

    /// <summary>把 URL 的 host 换成目标 CDN(路径/查询串全部保留; 统一走 https)</summary>
    public static string ReplaceHost(string url, string host)
    {
        try
        {
            return new UriBuilder(url) { Host = host, Port = -1, Scheme = "https" }.Uri.ToString();
        }
        catch
        {
            // URL 结构异常(理论上不会): 原样返回, 至少不破坏播放
            return url;
        }
    }

    /// <summary>
    /// 这条线路是不是 PCDN(点对点分发)。
    ///
    /// 两个来源都要认:
    ///   1. 域名带 `mcdn.` / `pcdn.`;
    ///   2. 伪装域名: 实测 B 站给过 `mv0bz14m.edge.mountaintoys.cn` /
    ///      `b-baacc8r65...edge.mountaintoys.cn`, 域名完全看不出 PCDN 特征,
    ///      但 query 里带 `os=mcdn`。只看域名会漏掉它们。
    ///      同一域下还见过 `os=coso1bv` / `os=bcache` 的变体(伪装成 COS/bcache 标签),
    ///      所以 `*.edge.mountaintoys.cn` 整域都按 PCDN 处理, 不再依赖 os 参数的值。
    /// </summary>
    public static bool IsPcdn(string url)
    {
        try
        {
            var uri = new Uri(url);
            var host = uri.Host;

            if (host.Contains("mcdn.", StringComparison.OrdinalIgnoreCase) ||
                host.Contains("pcdn.", StringComparison.OrdinalIgnoreCase))
                return true;
            if (IsMountaintoysHost(host)) return true;

            var query = uri.Query;
            if (query.Length == 0) return false;

            foreach (var kv in query.TrimStart('?').Split('&'))
            {
                var eq = kv.IndexOf('=');
                if (eq <= 0) continue;
                if (!kv[..eq].Equals("os", StringComparison.OrdinalIgnoreCase)) continue;
                if (kv[(eq + 1)..].StartsWith("mcdn", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        catch { return false; }
    }

    /// <summary>
    /// 是不是 B 站 PCDN 的伪装边缘域 `*.edge.mountaintoys.cn`(含裸域)。
    /// 不按 os 参数判断: 实测同一域下 os 可以是 mcdn / coso1bv / bcache。
    /// </summary>
    private static bool IsMountaintoysHost(string host)
    {
        var h = host.TrimEnd('.');
        return h.Equals("edge.mountaintoys.cn", StringComparison.OrdinalIgnoreCase) ||
               h.EndsWith(".edge.mountaintoys.cn", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 候选里(含备用线路)是否至少有一条非 PCDN 地址。供选音轨时避开
    /// “整档候选全是 PCDN”的音质档(有正常 backup 的其它档优先, 避免选定后从流不可达)。
    /// </summary>
    public static bool HasNonPcdnCandidate(IReadOnlyList<string>? candidates)
    {
        if (candidates == null || candidates.Count == 0) return false;
        foreach (var u in candidates)
            if (!string.IsNullOrWhiteSpace(u) && !IsPcdn(u)) return true;
        return false;
    }
}
