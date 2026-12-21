using BiliDesk.Models;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 线路选择的两条不变量。
///
/// ① 不参与"能不能 seek"的判断(详见 CdnService 里的 seek 兼容性说明)。
///   同一份签名换到任何 host, 条件 Range 在 5M~350M 偏移上全部 206;
///   选路必须忠实返回服务端给的那条, 不许因为 host 名字做取舍。
///   真正的修复在播放器重建路径(见 PlayerWindow 的 _startTimeRebuildRetried)。
///
/// ② 只剩两种策略: 跟随服务端 = 原样返回首选; 手动指定 = 换成那一家;
///   其余一切(含旧配置残留的 Auto)都按跟随服务端处理。
///   Auto 枚举成员保留只为反序列化不炸, 绝不能再驱动行为。
/// </summary>
public class CdnSelectionTests
{
    [Theory]
    [InlineData("https://upos-sz-mirrorhw.bilivideo.com/upgcxcode/1/2/3.m4s?e=x")]
    [InlineData("https://upos-sz-mirroraliov.bilivideo.com/upgcxcode/1/2/3.m4s?e=x")]
    [InlineData("https://upos-sz-estgoss.bilivideo.com/upgcxcode/1/2/3.m4s?e=x")]
    public async Task 跟随服务端时原样返回首选线路(string url)
    {
        var old = SettingsStore.Instance.CdnMode;
        var oldPcdn = SettingsStore.Instance.BlockPcdn;
        SettingsStore.Instance.CdnMode = CdnSelectMode.ServerDefault;
        SettingsStore.Instance.BlockPcdn = false;
        try
        {
            var picked = await CdnService.Instance.SelectUrlAsync(url, new[] { url });
            Assert.Equal(url, picked);
        }
        finally
        {
            SettingsStore.Instance.CdnMode = old;
            SettingsStore.Instance.BlockPcdn = oldPcdn;
        }
    }

    [Fact]
    public async Task 跟随服务端时不会把首选换成其它候选()
    {
        var old = SettingsStore.Instance.CdnMode;
        var oldPcdn = SettingsStore.Instance.BlockPcdn;
        SettingsStore.Instance.CdnMode = CdnSelectMode.ServerDefault;
        SettingsStore.Instance.BlockPcdn = false;
        try
        {
            var first = "https://upos-sz-mirrorhwo1.bilivideo.com/upgcxcode/66/44/1/1-1-30077.m4s?e=x";
            var second = "https://cn-hnzz-cm-01-02.bilivideo.com/upgcxcode/66/44/1/1-1-30077.m4s?e=x";
            var picked = await CdnService.Instance.SelectUrlAsync(first, new[] { first, second });
            Assert.Equal(first, picked);
        }
        finally
        {
            SettingsStore.Instance.CdnMode = old;
            SettingsStore.Instance.BlockPcdn = oldPcdn;
        }
    }

    /// <summary>
    /// 音轨那条路(SelectSecondaryUrl)同样不该按 host 挑三拣四 ——
    /// 实测"只换音轨 host"时 :start-time 是 12/12 成功, 音轨从来不是问题所在。
    /// </summary>
    [Fact]
    public void 音轨跟随服务端时原样返回首选()
    {
        var old = SettingsStore.Instance.CdnMode;
        var oldPcdn = SettingsStore.Instance.BlockPcdn;
        SettingsStore.Instance.CdnMode = CdnSelectMode.ServerDefault;
        SettingsStore.Instance.BlockPcdn = false;
        try
        {
            var first = "https://upos-sz-mirrorhw.bilivideo.com/upgcxcode/1/2/3-30280.m4s?e=x";
            var second = "https://upos-sz-mirrorali.bilivideo.com/upgcxcode/1/2/3-30280.m4s?e=x";
            Assert.Equal(first, CdnService.Instance.SelectSecondaryUrl(first, new[] { first, second }));
        }
        finally
        {
            SettingsStore.Instance.CdnMode = old;
            SettingsStore.Instance.BlockPcdn = oldPcdn;
        }
    }

    /// <summary>
    /// 旧配置里写着 `"CdnMode": "Auto"` 时必须按跟随服务端处理。
    /// 枚举成员保留只是为了让 JsonStringEnumConverter 还能解析那份配置 ——
    /// 它一旦漏进选择逻辑, 就会出现"设置页没有这一项, 行为却按它走"。
    /// </summary>
    [Fact]
    public async Task 旧配置残留的Auto按跟随服务端处理()
    {
        var old = SettingsStore.Instance.CdnMode;
        var oldPcdn = SettingsStore.Instance.BlockPcdn;
        SettingsStore.Instance.CdnMode = CdnSelectMode.Auto;
        SettingsStore.Instance.BlockPcdn = false;
        try
        {
            var first = "https://upos-sz-mirrorhwo1.bilivideo.com/upgcxcode/66/44/1/1-1-30077.m4s?e=x";
            var second = "https://upos-sz-mirrorali.bilivideo.com/upgcxcode/66/44/1/1-1-30077.m4s?e=x";
            Assert.Equal(first, await CdnService.Instance.SelectUrlAsync(first, new[] { first, second }));
            Assert.Equal(first, CdnService.Instance.SelectSecondaryUrl(first, new[] { first, second }));
        }
        finally
        {
            SettingsStore.Instance.CdnMode = old;
            SettingsStore.Instance.BlockPcdn = oldPcdn;
        }
    }

    /// <summary>手动指定: 换成用户选定的那一家, path/query 原样保留(签名在里面)。</summary>
    [Fact]
    public async Task 手动指定时换成选定的那一家()
    {
        var old = SettingsStore.Instance.CdnMode;
        var oldId = SettingsStore.Instance.CdnManualId;
        var oldPcdn = SettingsStore.Instance.BlockPcdn;
        SettingsStore.Instance.CdnMode = CdnSelectMode.Manual;
        SettingsStore.Instance.CdnManualId = "cos";
        SettingsStore.Instance.BlockPcdn = false;
        try
        {
            const string tail = "upgcxcode/66/44/1/1-1-30077.m4s?e=x&deadline=1";
            var first = "https://upos-sz-mirrorali.bilivideo.com/" + tail;
            var picked = await CdnService.Instance.SelectUrlAsync(first, new[] { first });
            Assert.Equal("upos-sz-mirrorcos.bilivideo.com", new Uri(picked).Host);
            Assert.Equal(tail, new Uri(picked).PathAndQuery.TrimStart('/'));
        }
        finally
        {
            SettingsStore.Instance.CdnMode = old;
            SettingsStore.Instance.CdnManualId = oldId;
            SettingsStore.Instance.BlockPcdn = oldPcdn;
        }
    }

    /// <summary>
    /// 屏蔽 PCDN 与"选哪家"是两件独立的事: 开启时跳过 PCDN 候选;
    /// 但**过滤后一条不剩**时必须回退到不过滤 —— 宁可走 PCDN, 也不能让视频播不了。
    /// </summary>
    [Fact]
    public async Task 屏蔽PCDN时跳过它但不会让视频播不了()
    {
        var old = SettingsStore.Instance.CdnMode;
        var oldPcdn = SettingsStore.Instance.BlockPcdn;
        SettingsStore.Instance.CdnMode = CdnSelectMode.ServerDefault;
        SettingsStore.Instance.BlockPcdn = true;
        try
        {
            var pcdn = "https://x.mcdn.bilivideo.cn/upgcxcode/1/2/3.m4s?e=x";
            var normal = "https://upos-sz-mirrorali.bilivideo.com/upgcxcode/1/2/3.m4s?e=x";
            Assert.Equal(normal, await CdnService.Instance.SelectUrlAsync(pcdn, new[] { pcdn, normal }));

            // 全是 PCDN: 过滤会清空候选池, 此时必须退回原样(能播 > 洁癖)
            Assert.Equal(pcdn, await CdnService.Instance.SelectUrlAsync(pcdn, new[] { pcdn }));
        }
        finally
        {
            SettingsStore.Instance.CdnMode = old;
            SettingsStore.Instance.BlockPcdn = oldPcdn;
        }
    }

    /// <summary>
    /// 伪装 PCDN 域 `*.edge.mountaintoys.cn` 必须整域识别, 不能只看 os=mcdn:
    /// 现场故障片(qn=80)的音频 baseUrl 正是该域 os=coso1bv / os=bcache 的地址(实测连接超时),
    /// 而同候选 backupUrl(cn-gddg-cm-01-0x.bilivideo.com) 实测 206 正常。
    /// </summary>
    [Theory]
    [InlineData("https://xy113x207x85x195xy.edge.mountaintoys.cn/upgcxcode/a.m4s?os=coso1bv")]
    [InlineData("https://xy113x207x85x195xy.edge.mountaintoys.cn/upgcxcode/a.m4s?os=bcache")]
    [InlineData("https://xy113x207x85x195xy.edge.mountaintoys.cn/upgcxcode/a.m4s?os=mcdn")]
    [InlineData("https://xy113x207x85x195xy.edge.mountaintoys.cn/upgcxcode/a.m4s")]
    [InlineData("https://edge.mountaintoys.cn/a.m4s")]
    [InlineData("https://XY113.EDGE.MOUNTAINTOYS.CN/a.m4s")]
    [InlineData("https://x.mcdn.bilivideo.cn/a.m4s?os=cosbv")]
    [InlineData("https://x.pcdn.example.com/a.m4s")]
    [InlineData("https://upos-sz-mirrorcos.bilivideo.com/a.m4s?os=mcdn-x")]
    public void 伪装边缘域与os_mcdn都识别为PCDN(string url)
        => Assert.True(CdnService.IsPcdn(url));

    [Theory]
    [InlineData("https://cn-gddg-cm-01-02.bilivideo.com/upgcxcode/a.m4s?os=bcache")]
    [InlineData("https://upos-sz-mirrorcos.bilivideo.com/a.m4s?os=cosbv")]
    [InlineData("https://notmountaintoys.cn/a.m4s")]
    [InlineData("https://edge.mountaintoys.cn.evil.example/a.m4s")]
    [InlineData("https://upos-sz-mirrorali.bilivideo.com/a.m4s")]
    public void 普通CDN与相似域名不误判为PCDN(string url)
        => Assert.False(CdnService.IsPcdn(url));

    [Fact]
    public void 屏蔽PCDN时伪装域音频改选正常备份线路()
    {
        var oldMode = SettingsStore.Instance.CdnMode;
        var oldPcdn = SettingsStore.Instance.BlockPcdn;
        SettingsStore.Instance.CdnMode = CdnSelectMode.ServerDefault;
        SettingsStore.Instance.BlockPcdn = true;
        try
        {
            const string tail = "/upgcxcode/17/98/1/1-1-30280.m4s?e=x&os=coso1bv";
            var pcdn = "https://xy113x207x85x195xy.edge.mountaintoys.cn" + tail;
            var backup1 = "https://cn-gddg-cm-01-02.bilivideo.com" + tail;
            var backup2 = "https://cn-gddg-cm-01-04.bilivideo.com" + tail;

            Assert.Equal(backup1, CdnService.Instance.SelectSecondaryUrl(pcdn, new[] { pcdn, backup1, backup2 }));
            Assert.Equal(backup1, CdnService.Instance.SelectSecondaryUrl(backup1, new[] { backup1, backup2 }));
            Assert.True(CdnService.HasNonPcdnCandidate(new[] { pcdn, backup1 }));
            Assert.False(CdnService.HasNonPcdnCandidate(new[] { pcdn }));
        }
        finally
        {
            SettingsStore.Instance.CdnMode = oldMode;
            SettingsStore.Instance.BlockPcdn = oldPcdn;
        }
    }

    /// <summary>
    /// 整条流全是 PCDN 时的兜底: 不盲目换 host(伪装域签名换标准 CDN 实测 403),
    /// 只在原候选内把可达概率较高的 mcdn.bilivideo.cn 排到伪装域前面; 只有伪装域时仍原样给出。
    /// </summary>
    [Fact]
    public void 全PCDN时优先mcdn而不是连不上的伪装域()
    {
        var oldMode = SettingsStore.Instance.CdnMode;
        var oldPcdn = SettingsStore.Instance.BlockPcdn;
        SettingsStore.Instance.CdnMode = CdnSelectMode.ServerDefault;
        SettingsStore.Instance.BlockPcdn = true;
        try
        {
            const string tail = "/upgcxcode/17/98/1/1-1-30280.m4s?e=x&os=bcache";
            var pretend = "https://xy113x207x85x195xy.edge.mountaintoys.cn" + tail;
            var mcdn = "https://xy223x109x234x76xy.mcdn.bilivideo.cn" + tail;

            Assert.Equal(mcdn, CdnService.Instance.SelectSecondaryUrl(pretend, new[] { pretend, mcdn }));
            Assert.Equal(pretend, CdnService.Instance.SelectSecondaryUrl(pretend, new[] { pretend }));
        }
        finally
        {
            SettingsStore.Instance.CdnMode = oldMode;
            SettingsStore.Instance.BlockPcdn = oldPcdn;
        }
    }

    /// <summary>
    /// 手动指定 CDN 换 host 时不能拿伪装域当模板(签名与 host 绑定, 换标准 CDN 实测 403);
    /// 候选里同时有正常模板时应优先拿正常那条换 host。
    /// </summary>
    [Fact]
    public void 手动指定CDN时不拿伪装域当换host模板()
    {
        var oldMode = SettingsStore.Instance.CdnMode;
        var oldId = SettingsStore.Instance.CdnManualId;
        var oldPcdn = SettingsStore.Instance.BlockPcdn;
        SettingsStore.Instance.CdnMode = CdnSelectMode.Manual;
        SettingsStore.Instance.CdnManualId = "cos";
        SettingsStore.Instance.BlockPcdn = false;
        try
        {
            const string tail = "/upgcxcode/17/98/1/1-1-30280.m4s?e=x&os=coso1bv";
            var pretend = "https://xy113x207x85x195xy.edge.mountaintoys.cn" + tail;
            var normal = "https://upos-sz-mirrorali.bilivideo.com" + tail;
            var picked = CdnService.Instance.SelectSecondaryUrl(pretend, new[] { pretend, normal });
            Assert.Equal("https://upos-sz-mirrorcos.bilivideo.com" + tail, picked);
        }
        finally
        {
            SettingsStore.Instance.CdnMode = oldMode;
            SettingsStore.Instance.CdnManualId = oldId;
            SettingsStore.Instance.BlockPcdn = oldPcdn;
        }
    }

    /// <summary>
    /// BlockPcdn=true + 手动指定: 整条流只有 PCDN 候选时也不能把 PCDN 模板换到手动目标 host
    /// (签名与 host 绑定会 403); 应回落排序后的 PCDN 原候选, 与“全 PCDN 不盲目换 host”契约一致。
    /// </summary>
    [Fact]
    public async Task 手动指定且屏蔽PCDN时全PCDN候选不换host()
    {
        var oldMode = SettingsStore.Instance.CdnMode;
        var oldId = SettingsStore.Instance.CdnManualId;
        var oldPcdn = SettingsStore.Instance.BlockPcdn;
        SettingsStore.Instance.CdnMode = CdnSelectMode.Manual;
        SettingsStore.Instance.CdnManualId = "cos";
        SettingsStore.Instance.BlockPcdn = true;
        try
        {
            const string tail = "/upgcxcode/17/98/1/1-1-30280.m4s?os=mcdn-x";
            var first = "https://upos-sz-mirrorali.bilivideo.com" + tail;
            var second = "https://upos-sz-mirrorcos.bilivideo.com" + tail;
            // 两条都被 os=mcdn 识别为 PCDN → 无安全模板可换 host, 稳定排序后返回首条原候选。
            Assert.Equal(first, await CdnService.Instance.SelectUrlAsync(first, new[] { first, second }));
            Assert.Equal(first, CdnService.Instance.SelectSecondaryUrl(first, new[] { first, second }));

            // 同理: 只有伪装域 + pcdn. 主机时也不换 host。
            var pretend = "https://xy113x207x85x195xy.edge.mountaintoys.cn/upgcxcode/a.m4s?os=bcache";
            var pcdn = "https://x.pcdn.example.com/upgcxcode/a.m4s?os=bcache";
            Assert.Equal(pcdn, CdnService.Instance.SelectSecondaryUrl(pcdn, new[] { pcdn, pretend }));
        }
        finally
        {
            SettingsStore.Instance.CdnMode = oldMode;
            SettingsStore.Instance.CdnManualId = oldId;
            SettingsStore.Instance.BlockPcdn = oldPcdn;
        }
    }
}