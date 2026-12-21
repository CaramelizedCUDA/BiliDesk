namespace BiliDesk.Helpers;

/// <summary>
/// 播放期间的内存回收闸门。
///
/// 为什么需要它: <c>MainWindow</c> 的两条空闲回收路径若在 <c>VlcCore.HasLivePlayers</c> 时
///   直接返回, 连续看几小时视频/直播时内存就只涨不落(封面位图、弹幕列表、评论树、解码缓冲
///   全靠终结器, 不主动收就一直躺着)。
///
/// 为什么播放期只能走"温和"路径: 阻塞式 GC + 压缩 LOH + 交还工作集会停住 UI 上百毫秒,
///   播放中就是一次可见卡顿; 而 <see cref="MemoryTrim.RequestTrim"/> 那条是后台并发回收,
///   UI 线程不参与, 代价只是 LOH 碎片留到下次关窗再收拾。
///
/// 闸门比切页那条(96MB)更保守: 256MB + 5 分钟冷却 —— 长时间播放里"回收太勤"比
///   "晚一点收"伤害更大(每次 gen2 都要跟解码/渲染抢 CPU)。
///
/// 纯逻辑: 单测喂(当前 tick, 上次回收 tick, 私有内存, 基线)四元组断言。
/// </summary>
public static class MemoryTrimPolicy
{
    /// <summary>距上次回收之后私有内存又涨了这么多, 播放期才值得再收一次。</summary>
    public const long PlaybackThresholdBytes = 256L * 1024 * 1024;

    /// <summary>两次播放期回收之间至少隔这么久(毫秒)。</summary>
    public const int PlaybackCooldownMs = 5 * 60_000;

    /// <summary>
    /// 温和回收(后台并发 GC)的内存涨幅闸门: 距上次真回收私有内存又涨了这么多才值得再收一次。
    /// 96MB 取自原 MemoryTrim.TrimThresholdBytes 的调优结论(见那里的说明), 移到这里便于单测。
    /// </summary>
    public const long BackgroundThresholdBytes = 96L * 1024 * 1024;

    /// <summary>
    /// 现在该不该做一次后台并发回收(不阻塞 UI、不压缩 LOH、不交还工作集)。
    ///
    /// 默认有 96MB 涨幅闸门: <see cref="MemoryTrim.RequestTrim"/> 挂在每次切页/切 tab 上,
    /// 涨得不够多就跳过, 免得来回点几下就连续做 gen2 回收、跟 UI 线程抢 CPU。
    /// <paramref name="releasedHeavyContent"/> = true 用于"刚关掉一个占内存的大窗口"的时刻:
    /// 调用方明确知道刚释放了一大批视觉对象/位图, 不管账面涨幅是否到 96MB 都立刻收一次 ——
    /// 仍然是后台并发回收(不阻塞主界面), 只是绕开闸门; 交还工作集留给不可见的空闲路径。
    /// 内存读数拿不到(返回 0)时按"不知道"放行。
    /// </summary>
    public static bool ShouldBackgroundCollect(long privateBytes, long baselineBytes, bool releasedHeavyContent)
    {
        if (releasedHeavyContent) return true;
        if (privateBytes <= 0 || baselineBytes <= 0) return true;
        return privateBytes - baselineBytes >= BackgroundThresholdBytes;
    }

    /// <summary>
    /// 现在该不该做一次播放期温和回收。
    /// </summary>
    /// <param name="nowTick">当前 <c>Environment.TickCount64</c></param>
    /// <param name="lastTrimTick">上一次播放期回收的时刻(0 = 从没回收过)</param>
    /// <param name="privateBytes">当前进程私有内存(0 = 拿不到, 按放行处理)</param>
    /// <param name="baselineBytes">上一次真正回收完成时的私有内存(0 = 没有基线, 按放行处理)</param>
    public static bool ShouldPlaybackTrim(long nowTick, long lastTrimTick, long privateBytes, long baselineBytes)
    {
        // 冷却: 防止长时播放里反复触发 gen2。
        if (lastTrimTick != 0 && nowTick - lastTrimTick < PlaybackCooldownMs) return false;

        // 内存闸门: 涨得不够多就不值得收(拿不到数字时放行, 与温和路径的约定一致)。
        if (privateBytes > 0 && baselineBytes > 0 &&
            privateBytes - baselineBytes < PlaybackThresholdBytes) return false;

        return true;
    }
}
