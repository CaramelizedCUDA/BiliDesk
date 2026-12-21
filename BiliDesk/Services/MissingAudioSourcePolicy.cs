using System;

namespace BiliDesk.Services;

/// <summary>“DASH 双流起播后始终没有音轨”此刻该做什么(见 <see cref="MissingAudioSourcePolicy"/>)。</summary>
public enum MissingAudioAction
{
    /// <summary>什么都不用做(有音轨 / 不是双流 / 过渡期 / 还在宽限期 / 已经放弃)。</summary>
    None,

    /// <summary>确认音轨始终没起来: 重新取一次 playurl(换掉坏的从流地址)并重建 input。</summary>
    RefreshSource,

    /// <summary>已经重取重建过仍无音轨: 收手, 只提示一次, 不再循环重建。</summary>
    GiveUp,
}

/// <summary>
/// “本片明明是 DASH 双流(有独立音轨地址), 起播后却始终没有音轨”的兜底判定。
///
/// 与 <see cref="AudioOutagePolicy"/> 的分工: 那个只管“曾有过音频、后来掉线”(依赖曾经出现过 aout/音轨);
/// 本策略管“从一开始就没有音轨” —— mpv 的 track-list 里没有音频 ES(track-list/count 只剩视频, aid=-1)。
/// 典型根因是 audio-files 从流地址不可达(例如 API 把音频首选指到伪装 PCDN 域), 代理/解复用器打不开,
/// mpv 于是只保留视频轨, 画面照常播但一直无声。此时重新取一次 playurl(拿到正常 CDN 的 backup)
/// 再重建 input 可以恢复; 若重取后地址没变或重建过仍没有音轨, 绝不无限重试。
///
/// 误伤防护(宁可漏救, 也不要在正常播放里反复打断画面):
///   · 只对 hasSeparateAudio=true(DASH 双流 / 聆听音轨单流)的片生效; 纯视频、直播、本地文件不判;
///   · 要求处于“正在播放”且不在拖动/seek/其它自愈中(eligible) —— 起播、缓冲、跳转过渡期音轨尚未就绪, 不判;
///   · 即使 eligible, 也要连续 <see cref="GraceMs"/> 仍无音轨才动作(起播瞬间 track-list 可能还没枚举完);
///   · 一轮片源只给一次自动重取/重建预算; 重建后 <see cref="RebuildGraceMs"/> 内不判, 等新 input 把音轨列出来;
///   · 重建后再确认缺失则 GiveUp(只返回一次), 不循环。
///
/// 纯逻辑: 不碰 WPF / 不碰 libmpv, 单测直接喂 (nowMs, eligible, hasSeparateAudio, trackCount, audioTrack) 断言。
/// </summary>
public sealed class MissingAudioSourcePolicy
{
    /// <summary>“正在播放却持续没有音轨”要持续这么久(毫秒)才动作, 过滤起播/seek 的轨道枚举抖动。</summary>
    public const long GraceMs = 2_500;

    /// <summary>重建 input 后的观察宽限期(毫秒): 新从流打开、轨道枚举都需要时间, 期间不判。</summary>
    public const long RebuildGraceMs = 6_000;

    /// <summary>同一片源最多自动重取地址并重建几次。</summary>
    public const int MaxRecoveries = 1;

    private long _missingSince = -1;
    private long _rebuildUntil = -1;
    private int _recoveries;
    private bool _gaveUp;

    /// <summary>本片已经做过几次自动重取/重建(诊断用)</summary>
    public int Recoveries => _recoveries;

    /// <summary>是否已经放弃(预算用完 / 重取无效)</summary>
    public bool GaveUp => _gaveUp;

    /// <summary>彻底归零(换片 / 重新打开视频 / 进直播或本地文件)。</summary>
    public void Reset()
    {
        _missingSince = -1;
        _rebuildUntil = -1;
        _recoveries = 0;
        _gaveUp = false;
    }

    /// <summary>
    /// 已经为“音轨缺失”重建了一条新 input: 进入观察宽限期并清掉缺失计时(保留预算)。
    /// 由调用方在真正发起重建前调用。
    /// </summary>
    public void NoteRebuilt(long nowMs)
    {
        _rebuildUntil = nowMs + RebuildGraceMs;
        _missingSince = -1;
    }

    /// <summary>
    /// 重取地址失败、或新地址与原地址实质相同(host+path 没变): 重建同一条坏从流只会再无声,
    /// 直接放弃, 不再给 GiveUp 以外的动作。
    /// </summary>
    public void NoteRefreshIneffective()
    {
        _gaveUp = true;
        _missingSince = -1;
    }

    /// <summary>
    /// 心跳调用一次(与音频健康采样同频, 约每秒一次)。
    /// </summary>
    /// <param name="nowMs">当前时刻(Environment.TickCount64)</param>
    /// <param name="eligible">
    /// 此刻是否允许判定: 正在播放且非直播/本地文件、不在拖动/等待 seek/换清晰度/其它自愈里。
    /// false 时此拍不计时(过渡期), 但也不动预算与已放弃标记。
    /// </param>
    /// <param name="hasSeparateAudio">本片是否有独立音轨地址(DASH 双流 / 聆听音轨; 纯视频/单流为 false)</param>
    /// <param name="trackCount">音轨数(EngineAudioTrackCount: 0 = 没有音轨)</param>
    /// <param name="audioTrack">当前音轨(EngineAudioTrack; -1 = 没选/没有)</param>
    public MissingAudioAction Tick(long nowMs, bool eligible, bool hasSeparateAudio, int trackCount, int audioTrack)
    {
        if (_gaveUp) return MissingAudioAction.None;

        // 有音轨(即使尚未选中): 音频 ES 已经在了, 不属于本策略; 清掉缺失窗口。
        if (trackCount > 0 || audioTrack >= 0)
        {
            _missingSince = -1;
            return MissingAudioAction.None;
        }

        // 过渡期 / 非双流片源: 不计时。
        if (!eligible || !hasSeparateAudio)
        {
            _missingSince = -1;
            return MissingAudioAction.None;
        }

        // 刚刚重建过: 给新 input 留出打开从流/枚举音轨的时间。
        if (_rebuildUntil > 0)
        {
            if (nowMs < _rebuildUntil)
            {
                _missingSince = -1;
                return MissingAudioAction.None;
            }
            _rebuildUntil = -1;
        }

        if (_missingSince < 0)
        {
            _missingSince = nowMs;
            return MissingAudioAction.None;
        }
        if (nowMs - _missingSince < GraceMs) return MissingAudioAction.None;

        if (_recoveries < MaxRecoveries)
        {
            _recoveries++;
            _missingSince = -1;
            return MissingAudioAction.RefreshSource;
        }

        _gaveUp = true;
        _missingSince = -1;
        return MissingAudioAction.GiveUp;
    }
}
