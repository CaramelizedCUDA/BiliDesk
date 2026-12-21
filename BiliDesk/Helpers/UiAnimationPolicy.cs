namespace BiliDesk.Helpers;

/// <summary>
/// 装饰/过渡类 WPF 动画的采样与降负策略(纯常量, 便于单测钉住取值范围)。
///
/// 背景: WPF 动画默认跟随显示器刷新率(用户本机 2560×1600@165Hz)。播放器的弹幕层、控制栏、
/// 底部进度线所在的浮层是一个 AllowsTransparency=true 的分层窗口 —— WPF 对它走软件渲染路径,
/// 每一帧都要 CPU 光栅化再提交。装饰性动画没有必要按 165Hz 采样: 用 Timeline.DesiredFrameRate
/// 给动画时钟设上限, 就能把稳态/过渡期间的重绘频率降下来, 而画面在这类小位移上肉眼无差别。
/// </summary>
public static class UiAnimationPolicy
{
    /// <summary>
    /// 控制栏收起后底部进度线补间动画的采样上限(fps)。
    /// 进度值来自 500ms 心跳, 每次只前进几个像素; 30fps 下每步远小于 0.1px, 观感与高刷采样一致。
    /// 这是稳态播放时分层浮层里唯一常驻的动画: 不设上限就按屏幕刷新率(165Hz)每帧软件重绘整条线。
    /// </summary>
    public const int MiniProgressTweenFps = 30;

    /// <summary>加载/缓冲转圈动画的采样上限(fps): 1 秒一圈, 30 步/圈已足够平滑。</summary>
    public const int SpinnerFps = 30;

    /// <summary>控制栏显隐过渡动画时长(毫秒), 与 HideControls/ShowControls 里的 180ms 对应。</summary>
    public const int ControlBarTransitionMs = 180;

    /// <summary>
    /// 控制栏过渡期间临时位图缓存的保留时长(毫秒): 过渡 180ms + 40ms 余量。
    /// 余量给渲染线程留出最后一帧, 到期即撤缓存, 静止时不再缓存(保证文字/图标清晰与悬停实时)。
    /// </summary>
    public const int ControlBarCacheHoldMs = ControlBarTransitionMs + 40;
}
