/**
 * 图像视口几何计算模块。
 * 职责：提供锚点缩放平移、边界钳制与弹簧插值算法，供查看器页面复用。
 * 复用约定：页面只负责采集输入（锚点、视口尺寸、内容尺寸）并应用结果，不在 code-behind 内联几何运算；
 *          输入均为屏幕空间坐标，与 TransformGroup 中「先平移、后旋转、再缩放」的声明顺序对应。
 * 关键约束：缩放公式必须计入 RenderTransformOrigin(0.5,0.5) 的视口中心项，否则逐次缩放会漂移；
 *          PanTransform 位于缩放之前，屏幕实际位移等于 pan×zoom，边界上限必须除以 zoom；
 *          弹簧按对数缩放积分，连滚改目标时保留速度；旋转 90°/270° 时钳制边界交换宽高；
 *          溢出为 0 时钳制到 0，未放大的图像不得出现平移余地。
 */

using Windows.Foundation;

namespace ZhaiPhotos.Services;

/// <summary>缩放后的平移变换结果。</summary>
/// <param name="X">水平平移量。</param>
/// <param name="Y">垂直平移量。</param>
public sealed record ViewportPan(double X, double Y);

/// <summary>一维弹簧的当前位置与速度。</summary>
/// <param name="Position">当前位置。</param>
/// <param name="Velocity">当前速度。</param>
public sealed record ViewportSpringState(double Position, double Velocity);

/// <summary>用于缩放与平移的阻尼弹簧；位置按秒积分，适合逐帧调用。</summary>
public static class ViewportSpring
{
    /// <summary>弹簧刚度：越大越快逼近目标；降低以放慢整体速度。</summary>
    public const double Stiffness = 65;

    /// <summary>阻尼：略低于临界阻尼，允许极轻微回弹并减少黏滞感。</summary>
    public const double Damping = 14;

    /// <summary>单帧最大积分步长，避免长时间卡顿后弹簧被一次性拉飞。</summary>
    public const double MaxDeltaSeconds = 1.0 / 30.0;

    /// <summary>位置与速度的收敛阈值。</summary>
    public const double PositionEpsilon = 0.0005;
    public const double VelocityEpsilon = 0.002;

    /// <summary>以静止状态创建弹簧。</summary>
    public static ViewportSpringState Start(double position) => new(position, 0);

    /// <summary>按目标位置推进一帧弹簧。</summary>
    public static ViewportSpringState Step(ViewportSpringState state, double target, double deltaSeconds)
    {
        var delta = Math.Clamp(deltaSeconds, 0, MaxDeltaSeconds);
        if (delta <= 0)
        {
            return state;
        }

        var acceleration = ((target - state.Position) * Stiffness) - (state.Velocity * Damping);
        var velocity = state.Velocity + (acceleration * delta);
        var position = state.Position + (velocity * delta);
        return new ViewportSpringState(position, velocity);
    }

    /// <summary>判断是否已到达目标并停止。</summary>
    public static bool IsSettled(ViewportSpringState state, double target) =>
        Math.Abs(target - state.Position) < PositionEpsilon
        && Math.Abs(state.Velocity) < VelocityEpsilon;
}

/// <summary>图像视口的纯几何计算工具。</summary>
public static class ImageViewportMath
{
    /// <summary>按锚点缩放计算新的平移量；缩放比近似 1 时原样返回。</summary>
    public static ViewportPan ComputeZoomedPan(
        ViewportPan current,
        Point anchor,
        double oldZoom,
        double targetZoom,
        Size viewport)
    {
        if (oldZoom <= 0)
        {
            return current;
        }

        var ratio = targetZoom / oldZoom;

        if (Math.Abs(ratio - 1) < 0.0001)
        {
            return current;
        }

        var centerX = viewport.Width / 2;
        var centerY = viewport.Height / 2;

        return new ViewportPan(
            (ratio * current.X) + ((1 - ratio) * (anchor.X - centerX)),
            (ratio * current.Y) + ((1 - ratio) * (anchor.Y - centerY)));
    }

    /// <summary>把平移量钳制在内容溢出视口形成的边界内。</summary>
    public static ViewportPan ClampPan(
        ViewportPan pan,
        Size contentSize,
        Size viewport,
        int rotationDegrees,
        double zoom)
    {
        if (contentSize.Width <= 0 || contentSize.Height <= 0 || zoom <= 0)
        {
            return new ViewportPan(0, 0);
        }

        var swapped = rotationDegrees % 180 != 0;
        var contentWidth = swapped ? contentSize.Height : contentSize.Width;
        var contentHeight = swapped ? contentSize.Width : contentSize.Height;
        var scaledWidth = contentWidth * zoom;
        var scaledHeight = contentHeight * zoom;
        // TransformGroup 中平移在缩放之前，屏幕实际位移为 pan×zoom；
        // 先把屏幕边界换算回 PanTransform 的坐标系，避免大缩放时整图被拖出视口。
        var maxX = Math.Max(0, (scaledWidth - viewport.Width) / (2 * zoom));
        var maxY = Math.Max(0, (scaledHeight - viewport.Height) / (2 * zoom));

        return new ViewportPan(
            Math.Clamp(pan.X, -maxX, maxX),
            Math.Clamp(pan.Y, -maxY, maxY));
    }
}
