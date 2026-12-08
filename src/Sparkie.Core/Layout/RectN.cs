namespace Sparkie.Core.Layout;

/// <summary>A rectangle in normalised screen coordinates: (0,0) is the top-left corner, (1,1) the bottom-right.</summary>
public readonly record struct RectN(double X, double Y, double W, double H)
{
    public static RectN Full => new(0, 0, 1, 1);

    public double Right => X + W;

    public double Bottom => Y + H;

    /// <summary>Maps this rectangle (relative to <paramref name="outer"/>) into the coordinate space of outer.</summary>
    public RectN Within(RectN outer) => new(outer.X + (X * outer.W), outer.Y + (Y * outer.H), W * outer.W, H * outer.H);

    public RectN Clamped()
    {
        var x = Math.Clamp(X, 0, 1);
        var y = Math.Clamp(Y, 0, 1);
        return new RectN(x, y, Math.Clamp(W, 0, 1 - x), Math.Clamp(H, 0, 1 - y));
    }
}
