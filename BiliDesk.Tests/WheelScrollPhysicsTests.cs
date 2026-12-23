using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 滚轮弹簧平滑的纯逻辑测试。
/// 只覆盖不碰 WPF 的数学: 弹簧解析解(收敛/单调/无回弹/帧率无关)与一次输入的
/// 目标/速度决策(累加/反向/边界夹取)。真实滚动区的接线由 UI 层覆盖。
/// </summary>
public class WheelScrollPhysicsTests
{
    // ---------------- 参数常量: 与目标手感绑定 ----------------

    [Fact]
    public void 弹簧参数与第四轮手感绑定()
    {
        Assert.Equal(1.0, WheelScrollPhysics.Mass);
        Assert.Equal(2200.0, WheelScrollPhysics.Stiffness);
        Assert.Equal(1.05, WheelScrollPhysics.DampingRatio);
        // 第四轮: c = ratio · 2·√(m·k) = 1.05 · 2 · √2200 ≈ 98.498731 (仍为过阻尼 ζ>1)
        Assert.Equal(98.498731, WheelScrollPhysics.Damping, 6);
        Assert.True(WheelScrollPhysics.DampingRatio > 1.0, "必须保持过阻尼: 无回弹/不过冲");
    }

    [Theory]
    [InlineData(0, 250)]     // 老配置缺字段(反序列化成 0) => 回落默认
    [InlineData(50, 100)]    // 低于下限 => 夹到下限(只有 ≤0 才回落默认)
    [InlineData(100, 100)]
    [InlineData(250, 250)]
    [InlineData(500, 500)]
    [InlineData(900, 500)]
    public void 每格距离百分比夹取(int input, int expected)
    {
        Assert.Equal(expected, WheelScroll.ClampPercent(input));
    }

    [Fact]
    public void 距离范围常量绑定设置页滑杆()
    {
        // 滑杆 Minimum/Maximum 直接绑这两个常量, 改动等于悄悄改可调范围 —— 用测试钉住。
        Assert.Equal(100, WheelScroll.MinPercent);
        Assert.Equal(500, WheelScroll.MaxPercent);
        Assert.Equal(250, WheelScroll.DefaultPercent);
    }

    // ---------------- 弹簧解析解 ----------------

    [Fact]
    public void 过阻尼从静止出发_单调逼近且不越过目标()
    {
        // 误差 -120(当前比目标小 120px), 速度 0, 过阻尼弹簧应单调把误差拉回 0。
        double error = -120, velocity = 0;
        var previousAbs = Math.Abs(error);
        const double dt = 1.0 / 60.0;

        for (var i = 0; i < 60; i++)   // 1 秒足够收敛
        {
            WheelScrollPhysics.Step(error, velocity, dt, out error, out velocity);
            var abs = Math.Abs(error);
            Assert.True(abs <= previousAbs + 1e-9,
                $"第 {i} 帧误差没有单调收敛: {previousAbs} -> {abs}");
            previousAbs = abs;
            // 过阻尼(无回弹): 误差绝不会越过目标跑到正侧。
            Assert.True(error <= 1e-6, $"过阻尼越过目标: error={error}");
        }

        Assert.True(Math.Abs(error) < 0.5, $"1 秒后仍未落位: {error}");
    }

    [Fact]
    public void 过阻尼半程时间落在合理区间()
    {
        // 第四轮参数(k=2200, ζ=1.05): dt=0.05s 时约走完 74%。框 60%~85% 钉住"柔和但跟手"。
        WheelScrollPhysics.Step(-120, 0, 0.05, out var error, out _);
        var covered = (120.0 - Math.Abs(error)) / 120.0;
        Assert.InRange(covered, 0.60, 0.85);
    }

    [Fact]
    public void 解析解与帧率无关()
    {
        // 同样 0.2 秒, 一大步 vs 200 个 1ms 小步, 结果应几乎一致(线性系统的流性质)。
        WheelScrollPhysics.Step(-120, 0, 0.2, out var bigError, out var bigVelocity);

        double error = -120, velocity = 0;
        for (var i = 0; i < 200; i++)
            WheelScrollPhysics.Step(error, velocity, 0.001, out error, out velocity);

        Assert.Equal(bigError, error, 6);
        Assert.Equal(bigVelocity, velocity, 6);
    }

    [Fact]
    public void 零时间步不改变状态()
    {
        WheelScrollPhysics.Step(-50, 120, 0, out var error, out var velocity);
        Assert.Equal(-50, error);
        Assert.Equal(120, velocity);
    }

    [Fact]
    public void 从目标上静止出发保持不动()
    {
        WheelScrollPhysics.Step(0, 0, 1.0 / 60.0, out var error, out var velocity);
        Assert.Equal(0, error, 9);
        Assert.Equal(0, velocity, 9);
    }

    // ---------------- 一次输入的 目标/速度 决策 ----------------

    [Fact]
    public void 同向连滚_在旧目标上累加并保留速度()
    {
        // 当前 50, 已朝下滚到目标 240(还剩 190), 速度 300; 再来一格 +120。
        WheelScrollPhysics.Retarget(50, 240, 300, 120, 0, 5000,
            out var target, out var velocity);
        Assert.Equal(360, target);      // 240 + 120
        Assert.Equal(300, velocity);    // 速度保留 => 弹簧带着惯性继续追
    }

    [Fact]
    public void 反向滚动_丢弃余量并把速度清零()
    {
        // 正在向下滚(剩余 +190, 速度 +300), 突然向上(-120): 立即换向, 不走回弹。
        WheelScrollPhysics.Retarget(50, 240, 300, -120, 0, 5000,
            out var target, out var velocity);
        Assert.Equal(0, velocity);          // 速度清零
        Assert.Equal(0, target);            // 50 - 120 = -70 夹到 0
    }

    [Fact]
    public void 速度方向与输入相反_视为反向()
    {
        // 当前没有剩余距离, 但速度是向上(-500), 新输入向下(+120) => 反向。
        WheelScrollPhysics.Retarget(100, 100, -500, 120, 0, 5000,
            out var target, out var velocity);
        Assert.Equal(0, velocity);
        Assert.Equal(220, target);
    }

    [Fact]
    public void 目标夹在可滚范围内()
    {
        WheelScrollPhysics.Retarget(900, 900, 0, 200, 0, 1000,
            out var target, out var velocity);
        Assert.Equal(1000, target);   // 1100 被夹到 max
        Assert.Equal(0, velocity);

        WheelScrollPhysics.Retarget(10, 10, 0, -200, 0, 1000,
            out var target2, out _);
        Assert.Equal(0, target2);     // -190 被夹到 min
    }

    // ---------------- 第四轮: 刷新率/真实 dt/慢帧/停止收敛 ----------------

    [Theory]
    [InlineData(60)]
    [InlineData(90)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(165)]
    public void 不同刷新率单格_单调逼近且总位移保持(int hz)
    {
        double error = -120, velocity = 0;
        var dt = 1.0 / hz;
        var previousAbs = Math.Abs(error);
        for (var i = 0; i < hz; i++)   // 最多 1 秒
        {
            WheelScrollPhysics.Step(error, velocity, dt, out error, out velocity);
            Assert.True(Math.Abs(error) <= previousAbs + 1e-9, $"{hz}Hz 第 {i} 帧误差未单调收敛");
            Assert.True(error <= 1e-6, $"{hz}Hz 过阻尼越过目标");
            previousAbs = Math.Abs(error);
        }
        Assert.True(previousAbs < 0.5, $"{hz}Hz 在 1 秒内没有收敛到 <0.5px: {previousAbs}");
        Assert.InRange(120.0 - Math.Abs(error), 119.4, 120.0);   // 总位移 120px 保持
    }

    [Fact]
    public void 第四轮单格在约一百八十毫秒内收敛到半像素内()
    {
        // 与实测内部 snap(tail≈180ms)对应的数学下界: 165Hz 逐帧推进。
        double error = -120, velocity = 0;
        double elapsed = 0;
        var steps = 0;
        while (Math.Abs(error) > 0.5 && steps < 1000)
        {
            WheelScrollPhysics.Step(error, velocity, 1.0 / 165.0, out error, out velocity);
            elapsed += 1.0 / 165.0;
            steps++;
        }
        Assert.InRange(elapsed * 1000.0, 145.0, 205.0);
        Assert.True(error <= 1e-6);
    }

    [Fact]
    public void 突发慢帧不越过目标且之后仍可收敛()
    {
        // 单帧 33ms(模拟一次掉帧): 依旧单调逼近、不越过目标。
        double error = -120, velocity = 0;
        WheelScrollPhysics.Step(error, velocity, 0.033, out error, out velocity);
        Assert.True(error < 0 && error > -120);
        var prevAbs = Math.Abs(error);
        for (var i = 0; i < 60; i++)
        {
            WheelScrollPhysics.Step(error, velocity, 1.0 / 165.0, out error, out velocity);
            Assert.True(Math.Abs(error) <= prevAbs + 1e-9);
            Assert.True(error <= 1e-6);
            prevAbs = Math.Abs(error);
        }
        Assert.True(prevAbs < 0.5);
    }

    [Fact]
    public void 同向连续输入累加目标并保留速度()
    {
        // 两次同向一格: 目标 120 → 240; 第二次输入后仍带当前速度继续逼近 240。
        double error = -120, velocity = 0;
        for (var i = 0; i < 6; i++)
            WheelScrollPhysics.Step(error, velocity, 1.0 / 165.0, out error, out velocity);
        var current = 120 + error;
        Assert.True(velocity > 0);
        WheelScrollPhysics.Retarget(current, 120, velocity, 120, 0, 5000,
            out var target, out var newVelocity);
        Assert.Equal(240, target);
        Assert.Equal(velocity, newVelocity);
        // 从 (当前位置, 保留速度) 继续朝新目标: 总位移最终达到 240 的增量, 不越过。
        var remaining = current - 240;
        for (var i = 0; i < 200; i++)
            WheelScrollPhysics.Step(remaining, newVelocity, 1.0 / 165.0, out remaining, out newVelocity);
        Assert.True(Math.Abs(remaining) < 0.5);
        Assert.True(remaining <= 1e-6);
    }

    [Fact]
    public void 反向输入_位置连续且新方向立即由零速度起步()
    {
        // 当前 80 目标 240(向下)、速度 2000；向上反悔 -120 => 目标 80-120 夹到 0，速度 0。
        WheelScrollPhysics.Retarget(80, 240, 2000, -120, 0, 5000,
            out var target, out var velocity);
        Assert.Equal(0, target);
        Assert.Equal(0, velocity);
        // 从当前位置 80 起步、v=0 朝目标 0: 第一小步不应到达 0(不瞬跳)，但方向必须已向上。
        WheelScrollPhysics.Step(80, velocity, 1.0 / 165.0, out var error, out var v1);
        var next = 0 + error;
        Assert.True(next < 80 && next > 0);
        Assert.True(v1 < 0);
    }
}
