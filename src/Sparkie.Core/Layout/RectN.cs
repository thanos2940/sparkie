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
        var x = Clamp01(X);
        var y = Clamp01(Y);
        var w = Clamp01(W);
        var h = Clamp01(H);
        return new RectN(x, y, Math.Min(w, 1.0 - x), Math.Min(h, 1.0 - y));
    }

    private static double Clamp01(double value) =>
        !double.IsFinite(value)
            ? (double.IsPositiveInfinity(value) ? 1.0 : 0.0)
            : Math.Clamp(value, 0.0, 1.0);
}
