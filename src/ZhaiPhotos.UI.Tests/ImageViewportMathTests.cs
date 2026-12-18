/**
 * 图像视口几何工具的单元测试。
 * 职责：覆盖锚点缩放公式与旋转感知的边界钳制，防止查看器出现逐次缩放漂移或拖动归位。
 * 复用约定：纯逻辑测试，只依赖 Windows.Foundation 的值类型，不实例化任何 XAML 控件；
 *          xunit 命名沿用「方法_场景_预期」。
 * 关键约束：中心锚点缩放不得引入平移；ratio≈1 与无效旧缩放必须原样返回；
 *          弹簧必须平滑收敛且不发散；旋转 90°/270° 时宽高互换，钳制边界必须按交换后的尺寸计算。
 */

using System;
using ZhaiPhotos.Services;
using Windows.Foundation;
using Xunit;

namespace ZhaiPhotos.UI.Tests;

/// <summary>ImageViewportMath 测试。</summary>
public sealed class ImageViewportMathTests
{
    [Fact]
    public void ComputeZoomedPan_锚点为视口中心_平移不变()
    {
        var viewport = new Size(800, 600);
        var center = new Point(400, 300);

        var result = ImageViewportMath.ComputeZoomedPan(
            new ViewportPan(0, 0), center, 1.0, 2.0, viewport);

        Assert.Equal(0, result.X);
        Assert.Equal(0, result.Y);
    }

    [Fact]
    public void ComputeZoomedPan_锚点偏离中心_按缩放比反向补偿()
    {
        var viewport = new Size(800, 600);
        var anchor = new Point(500, 300);

        var result = ImageViewportMath.ComputeZoomedPan(
            new ViewportPan(0, 0), anchor, 1.0, 2.0, viewport);

        Assert.Equal(-100, result.X);
        Assert.Equal(0, result.Y);
    }

    [Fact]
    public void ComputeZoomedPan_缩放比近似一_原样返回()
    {
        var current = new ViewportPan(12, -8);

        var result = ImageViewportMath.ComputeZoomedPan(
            current, new Point(100, 100), 2.0, 2.00001, new Size(800, 600));

        Assert.Equal(current, result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ComputeZoomedPan_旧缩放非正数_原样返回(double oldZoom)
    {
        var current = new ViewportPan(30, 40);

        var result = ImageViewportMath.ComputeZoomedPan(
            current, new Point(100, 100), oldZoom, 2.0, new Size(800, 600));

        Assert.Equal(current, result);
    }

    [Fact]
    public void ClampPan_内容溢出视口_钳制到边界()
    {
        var result = ImageViewportMath.ClampPan(
            new ViewportPan(500, -500),
            new Size(1000, 800),
            new Size(800, 600),
            0,
            1.0);

        Assert.Equal(100, result.X);
        Assert.Equal(-100, result.Y);
    }

    [Fact]
    public void ClampPan_放大后按缩放前坐标系钳制()
    {
        var result = ImageViewportMath.ClampPan(
            new ViewportPan(1000, -1000),
            new Size(1000, 800),
            new Size(800, 600),
            0,
            2.0);

        // 屏幕边界为 ±600/±500，换算回缩放前坐标系为 ±300/±250。
        Assert.Equal(300, result.X);
        Assert.Equal(-250, result.Y);
    }

    [Fact]
    public void ClampPan_内容不溢出_归零()
    {
        var result = ImageViewportMath.ClampPan(
            new ViewportPan(50, 50),
            new Size(1000, 800),
            new Size(800, 600),
            0,
            0.5);

        Assert.Equal(0, result.X);
        Assert.Equal(0, result.Y);
    }

    [Fact]
    public void ClampPan_旋转九十度_按交换后尺寸计算边界()
    {
        var content = new Size(1000, 800);

        var result = ImageViewportMath.ClampPan(
            new ViewportPan(500, 500),
            content,
            new Size(800, 600),
            90,
            1.0);

        // 交换后 800×1000：水平方向不溢出（X=0），垂直方向溢出 400（Y=±200）。
        Assert.Equal(0, result.X);
        Assert.Equal(200, result.Y);
    }

    [Fact]
    public void ClampPan_无效内容尺寸_归零()
    {
        var result = ImageViewportMath.ClampPan(
            new ViewportPan(25, -25), new Size(0, 800), new Size(800, 600), 0, 1.0);

        Assert.Equal(new ViewportPan(0, 0), result);
    }

    [Fact]
    public void ViewportSpring_Step_平滑收敛到目标()
    {
        var state = ViewportSpring.Start(Math.Log(1.0));
        var target = Math.Log(2.0);
        var maxOvershoot = 0.0;

        for (var i = 0; i < 400; i++)
        {
            state = ViewportSpring.Step(state, target, 1.0 / 60.0);
            maxOvershoot = Math.Max(maxOvershoot, state.Position - target);
        }

        // 阻尼略低于临界，允许极小回弹，但不能发散或大幅越过目标。
        Assert.InRange(maxOvershoot, 0.0, 0.01);
        Assert.True(ViewportSpring.IsSettled(state, target));
        Assert.Equal(2.0, Math.Exp(state.Position), 3);
    }

    [Fact]
    public void ViewportSpring_Step_重定目标保留速度()
    {
        var state = ViewportSpring.Start(Math.Log(1.0));
        var firstTarget = Math.Log(4.0);

        for (var i = 0; i < 5; i++)
        {
            state = ViewportSpring.Step(state, firstTarget, 1.0 / 60.0);
        }

        Assert.True(state.Velocity > 0);

        var retargeted = ViewportSpring.Step(state, Math.Log(2.0), 1.0 / 60.0);

        Assert.True(retargeted.Velocity > 0);
        Assert.InRange(retargeted.Position, state.Position, Math.Log(4.0));
    }
}
