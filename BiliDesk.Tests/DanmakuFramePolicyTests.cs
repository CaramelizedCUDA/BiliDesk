using System;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 弹幕逐帧"要不要写"的纯逻辑断言。
/// 被测对象是不依赖 WPF 的纯函数(Helpers/DanmakuFramePolicy)。
/// </summary>
public class DanmakuFramePolicyTests
{
    [Fact]
    public void 位置变了就要写()
    {
        Assert.True(DanmakuFramePolicy.ShouldWritePosition(100, 100.5));
    }

    [Fact]
    public void 位置没变就不写()
    {
        Assert.False(DanmakuFramePolicy.ShouldWritePosition(100, 100));
    }

    [Fact]
    public void 亚像素抖动不写_但一像素的位移要写()
    {
        // 阈值 0.01px: 浮点噪声跳过, 真实位移照写。
        Assert.False(DanmakuFramePolicy.ShouldWritePosition(100, 100 + DanmakuFramePolicy.PositionEpsilon / 2));
        Assert.True(DanmakuFramePolicy.ShouldWritePosition(100, 101));
    }

    [Fact]
    public void 不透明度没变就不写_固定弹幕淡出前就是这样()
    {
        // 固定弹幕在淡出之前 FixedOpacity 恒为 1.0 ⇒ 乘完用户基线是常数 ⇒ 每帧白写。
        var baseline = 0.8;
        var before = DanmakuFramePolicy.FixedOpacity(1.0, 6.0, baseline);
        var after = DanmakuFramePolicy.FixedOpacity(1.5, 6.0, baseline);
        Assert.Equal(before, after, 6);
        Assert.False(DanmakuFramePolicy.ShouldWriteOpacity(before, after));
    }

    [Fact]
    public void 淡出阶段的不透明度要写()
    {
        var baseline = 1.0;
        var before = DanmakuFramePolicy.FixedOpacity(5.0, 6.0, baseline);
        var after = DanmakuFramePolicy.FixedOpacity(5.6, 6.0, baseline);
        Assert.True(DanmakuFramePolicy.ShouldWriteOpacity(before, after));
    }

    [Fact]
    public void 固定弹幕的不透明度必须乘用户基线()
    {
        // 与"用户不透明度"设置叠加: 基线 0.8 时全不透明阶段就是 0.8, 不是 1.0。
        Assert.Equal(0.8, DanmakuFramePolicy.FixedOpacity(1.0, 6.0, 0.8), 6);
    }

    [Fact]
    public void 到寿命终点就是Finished()
    {
        var action = DanmakuFramePolicy.Decide(6.0, 6.0, isFixed: false, current: 0, next: 0);
        Assert.Equal(DanmakuFramePolicy.FrameAction.Finished, action);
    }

    [Fact]
    public void 滚动弹幕位置变了就写()
    {
        var action = DanmakuFramePolicy.Decide(1.0, 6.0, isFixed: false, current: 100, next: 90);
        Assert.Equal(DanmakuFramePolicy.FrameAction.WritePosition, action);
    }

    [Fact]
    public void 滚动弹幕位置没变就什么都不写()
    {
        var action = DanmakuFramePolicy.Decide(1.0, 6.0, isFixed: false, current: 100, next: 100);
        Assert.Equal(DanmakuFramePolicy.FrameAction.NoChange, action);
    }

    [Fact]
    public void 固定弹幕只看不透明度_不看位置()
    {
        var action = DanmakuFramePolicy.Decide(1.0, 6.0, isFixed: true, current: 0.8, next: 0.8);
        Assert.Equal(DanmakuFramePolicy.FrameAction.NoChange, action);
    }

    [Fact]
    public void 阈值必须小到肉眼不可见()
    {
        // 位置阈值 < 0.1px, 不透明度阈值 < 0.01 —— 跳过写入不可能被察觉。
        Assert.True(DanmakuFramePolicy.PositionEpsilon < 0.1);
        Assert.True(DanmakuFramePolicy.OpacityEpsilon < 0.01);
    }

    [Fact]
    public void 物理像素对齐_DPI100_就是四舍五入到整像素()
    {
        Assert.Equal(100, DanmakuFramePolicy.SnapToPhysicalPixel(100.4, 1.0), 9);
        Assert.Equal(101, DanmakuFramePolicy.SnapToPhysicalPixel(100.6, 1.0), 9);
        Assert.Equal(-2, DanmakuFramePolicy.SnapToPhysicalPixel(-2.4, 1.0), 9);
        // 负半值远离零取整, 与正半值对称。
        Assert.Equal(-3, DanmakuFramePolicy.SnapToPhysicalPixel(-2.5, 1.0), 9);
    }

    [Fact]
    public void 物理像素对齐_DPI150_落点是整数物理像素且误差不超过半个()
    {
        // 150% 缩放屏: 1 DIP = 1.5 物理像素, 只对 DIP 取整仍会有一半的帧落在半像素上。
        const double scale = 1.5;
        foreach (var raw in new[] { 0.0, 13.37, 99.71, 333.333, 1279.999, -0.25, -17.8 })
        {
            var snapped = DanmakuFramePolicy.SnapToPhysicalPixel(raw, scale);
            var physical = snapped * scale;
            Assert.True(Math.Abs(physical - Math.Round(physical)) < 1e-9, $"{raw} → {snapped} 未落在物理整像素上");
            Assert.True(Math.Abs(snapped - raw) <= 0.5 / scale + 1e-9, $"{raw} → {snapped} 偏离超过半个物理像素");
        }
    }

    [Fact]
    public void 物理像素对齐_非法DPI原样返回()
    {
        Assert.Equal(42.25, DanmakuFramePolicy.SnapToPhysicalPixel(42.25, 0));
        Assert.Equal(42.25, DanmakuFramePolicy.SnapToPhysicalPixel(42.25, -1.5));
        Assert.Equal(42.25, DanmakuFramePolicy.SnapToPhysicalPixel(42.25, double.NaN));
        Assert.Equal(42.25, DanmakuFramePolicy.SnapToPhysicalPixel(42.25, double.PositiveInfinity));
    }

    [Fact]
    public void 物理像素对齐后_前进一个物理像素仍会被写入()
    {
        // 对齐只是取整, 不能让 ShouldWritePosition 把真实位移吃掉:
        // DPI150 下相邻两个落点差 1/1.5 ≈ 0.667px, 远大于 0.01px 阈值。
        const double scale = 1.5;
        var a = DanmakuFramePolicy.SnapToPhysicalPixel(200.0, scale);
        var b = DanmakuFramePolicy.SnapToPhysicalPixel(200.0 - 1.0 / scale, scale);
        Assert.True(DanmakuFramePolicy.ShouldWritePosition(a, b));
    }

    [Fact]
    public void 暂停时逐帧推进器应解绑_恢复且有弹幕时再挂()
    {
        // 暂停/缓冲冻结时不再每帧空跑; 全部离场或窗口关闭时同样不挂。
        Assert.False(DanmakuFramePolicy.ShouldRunRenderLoop(hasFlying: true, clockRunning: false, closing: false));
        Assert.True(DanmakuFramePolicy.ShouldRunRenderLoop(hasFlying: true, clockRunning: true, closing: false));
        Assert.False(DanmakuFramePolicy.ShouldRunRenderLoop(hasFlying: false, clockRunning: true, closing: false));
        Assert.False(DanmakuFramePolicy.ShouldRunRenderLoop(hasFlying: true, clockRunning: true, closing: true));
    }
}