using System;

namespace BiliDesk.Helpers;

/// <summary>
/// 弹幕逐帧推进的纯计算部分(不依赖 WPF, 可单测)。
///
/// 背景: 播放时 <c>OnDanmakuRendering</c> 每渲染帧都遍历在飞的弹幕, 逐条写
/// <c>TranslateTransform.X</c>(滚动弹幕)或 <c>UIElement.Opacity</c>(固定弹幕)。
/// 一次依赖属性写入会让渲染线程重画那个元素 ⇒ 写"没变的值"就是白付一次重绘。
///
/// 本类只回答一个问题: 这次要不要写。
///   · 滚动弹幕: X 每帧都在变 ⇒ 通常要写;
///   · 固定弹幕: 淡出前 <c>FixedOpacity</c> 恒为 1.0 ⇒ 乘上用户基线后是常数 ⇒ 不用写。
///     这是本项优化唯一的实质收益点(固定弹幕占屏时长比滚动弹幕长得多)。
///
/// 判据用"差值小于阈值就不写", 而不是"完全相等才不写":
/// 亚像素级的微小抖动不值得为它触发一次重绘, 但阈值也不能大到影响观感。
/// </summary>
public static class DanmakuFramePolicy
{
    /// <summary>
    /// 位移写入的阈值(像素)。小于它就不写。
    /// 取 0.01px: 比"完全相等"宽松一点点(能吃掉浮点噪声),
    /// 又远小于一个物理像素, 肉眼不可能察觉 ⇒ 不会因为跳过写入而让弹幕"卡住"。
    /// </summary>
    public const double PositionEpsilon = 0.01;

    /// <summary>
    /// 不透明度写入的阈值(0~1)。小于它就不写。
    /// 取 0.002: 相当于 0.2% 的透明度差, 肉眼不可见, 但足以吃掉"恒为 1.0"的重复写。
    /// </summary>
    public const double OpacityEpsilon = 0.002;

    /// <summary>这次要不要写新的位移。</summary>
    public static bool ShouldWritePosition(double current, double next)
        => Math.Abs(next - current) > PositionEpsilon;

    /// <summary>这次要不要写新的不透明度。</summary>
    public static bool ShouldWriteOpacity(double current, double next)
        => Math.Abs(next - current) > OpacityEpsilon;

    /// <summary>
    /// 把滚动弹幕的横坐标对齐到**物理整像素**(DIP 坐标 ÷ 1/DPI 缩放)。
    ///
    /// 为什么逐帧要花这一步: 每条弹幕挂着 <c>BitmapCache</c>, 缓存位图是按物理像素 1:1
    /// 烘焙的。位置落在半像素上时, 分层浮层窗口的软件合成器每帧都要对整张缓存位图做
    /// 双线性重采样(既费 CPU, 又把描边字重新插值得发虚)。对齐后平移量是整数物理像素,
    /// 配合 <c>NearestNeighbor</c> 直接走整像素拷贝, 不再逐帧插值。
    ///
    /// 对齐粒度必须按 DPI 算: 150% 缩放屏上 1 DIP = 1.5 物理像素, 只对 DIP 取整仍有一半
    /// 的帧落在半像素上。误差上限是半个物理像素(肉眼不可见), 且速度不变 —— 只是把
    /// 连续位移取整成等距的整像素步进。
    /// </summary>
    /// <param name="dip">要写入的横坐标(DIP)。</param>
    /// <param name="dpiScale">屏幕 DPI 缩放(物理像素/DIP), 必须 &gt; 0; 非法值原样返回。</param>
    public static double SnapToPhysicalPixel(double dip, double dpiScale)
    {
        if (dpiScale <= 0 || double.IsNaN(dpiScale) || double.IsInfinity(dpiScale)) return dip;
        if (double.IsNaN(dip) || double.IsInfinity(dip)) return dip;
        return Math.Round(dip * dpiScale, MidpointRounding.AwayFromZero) / dpiScale;
    }

    /// <summary>
    /// 逐帧推进器(CompositionTarget.Rendering)此刻该不该挂着。
    ///
    /// 只在“有弹幕在飞 且 弹幕时钟在走 且 窗口没在关闭”时才需要每帧回调:
    ///   · 暂停/缓冲时时钟冻结, 位置不会变, 挂着只是每帧白跑一趟;
    ///   · 全部弹幕都已离场时同理;
    /// 不该挂的时候解绑, 条件恢复时由时钟恢复/新弹幕上屏的路径重新挂上(见 StartDanmakuClock)。
    /// 这是纯函数, 可单测。
    /// </summary>
    public static bool ShouldRunRenderLoop(bool hasFlying, bool clockRunning, bool closing)
        => hasFlying && clockRunning && !closing;

    /// <summary>
    /// 一条在飞弹幕这一帧要做什么(纯函数: 不碰实例状态)。
    /// </summary>
    public enum FrameAction
    {
        /// <summary>已到寿命终点: 从画布上摘掉。</summary>
        Finished,

        /// <summary>要写位移(滚动弹幕)。</summary>
        WritePosition,

        /// <summary>要写不透明度(固定弹幕)。</summary>
        WriteOpacity,

        /// <summary>值没变: 什么都不写。</summary>
        NoChange,
    }

    /// <summary>
    /// 决定一条在飞弹幕这一帧的动作。
    /// </summary>
    /// <param name="elapsed">已经过去的时间(秒)。</param>
    /// <param name="totalSeconds">总时长(秒)。</param>
    /// <param name="isFixed">true = 固定弹幕(只改不透明度), false = 滚动弹幕(只改位移)。</param>
    /// <param name="current">当前已写入的值(位移或不透明度)。</param>
    /// <param name="next">这一帧算出来的新值。</param>
    public static FrameAction Decide(double elapsed, double totalSeconds, bool isFixed,
        double current, double next)
    {
        if (Helpers.DanmakuMotion.IsFinished(elapsed, totalSeconds)) return FrameAction.Finished;
        if (isFixed)
            return ShouldWriteOpacity(current, next) ? FrameAction.WriteOpacity : FrameAction.NoChange;
        return ShouldWritePosition(current, next) ? FrameAction.WritePosition : FrameAction.NoChange;
    }

    /// <summary>
    /// 固定弹幕这一帧的不透明度(用户基线 × 淡出系数)。
    /// 与 <see cref="DanmakuMotion.FixedOpacity"/> 语义一致, 只是多乘了用户基线。
    /// </summary>
    public static double FixedOpacity(double elapsed, double totalSeconds, double userBaseline)
        => userBaseline * DanmakuMotion.FixedOpacity(elapsed, totalSeconds);
}