namespace AMLabSlicer.Core.Printers.ThreeZ;

/// <summary>Prototype mount: datum is laterally fixed, Q can translate along Y,
/// the remaining support floats in XY. P=Z0, R=Z1, Q=Z2. No firmware mapping is implied.</summary>
public enum ThreeZDatum { R, P }

/// <summary>Lengths in mm. Defaults from the original assembly, not a machine calibration.</summary>
public sealed record ThreeZGeometry(
    double SpanPQ = 440.50252532, double Width = 300.25126266,
    double XOfP = 150.2, double Height = 59.5, ThreeZDatum Datum = ThreeZDatum.R);

/// <summary>Machine coordinates: Z positive bed down, rotary angles in degrees.</summary>
public readonly record struct ThreeZJoints(
    double X, double Y, double Z0, double Z1, double Z2, double A, double B)
{
    public static ThreeZJoints Blend(ThreeZJoints a, ThreeZJoints b, double t)
    {
        static double Mix(double x, double y, double t) => x + t * (y - x);
        return new(Mix(a.X,b.X,t), Mix(a.Y,b.Y,t), Mix(a.Z0,b.Z0,t), Mix(a.Z1,b.Z1,t),
                   Mix(a.Z2,b.Z2,t), Mix(a.A,b.A,t), Mix(a.B,b.B,t));
    }
}

public readonly record struct ThreeZState(double Roll, double Pitch, double Yaw,
    double QSlideY, double FloatSlideX, double FloatSlideY);

/// <summary>Exact rigid-body kinematics on the small-tilt, positive-cosine branch.
/// Keeps the same workpiece frame as CradleRelativeKinematics. Does not implement the
/// production printer interface, send motion, or establish clearance or joint limits.</summary>
public sealed class ThreeZCradle
{
    internal const double Rad = Math.PI / 180;
    public ThreeZGeometry Geometry { get; }
    private readonly MachineVector datum;
    private readonly double half;
    private bool FixedR => Geometry.Datum == ThreeZDatum.R;

    public ThreeZCradle(ThreeZGeometry? geometry = null)
    {
        Geometry = geometry ?? new();
        var g = Geometry;
        if (!(g.SpanPQ > 0 && g.Width > 0 && g.Height >= 0)
            || !double.IsFinite(g.SpanPQ + g.Width + g.Height + Math.Abs(g.XOfP))
            || !Enum.IsDefined(g.Datum)) throw new ArgumentOutOfRangeException(nameof(geometry));
        half = g.SpanPQ / 2;
        datum = new(g.XOfP - (FixedR ? g.Width : 0), FixedR ? 0 : -half, -g.Height);
    }

    internal static MachineVector Add(MachineVector a, MachineVector b) => new(a.X+b.X,a.Y+b.Y,a.Z+b.Z);
    internal static MachineVector Sub(MachineVector a, MachineVector b) => new(a.X-b.X,a.Y-b.Y,a.Z-b.Z);
    internal static double Length(MachineVector a) => Math.Sqrt(a.X*a.X + a.Y*a.Y + a.Z*a.Z);
    internal static MachineVector Unit(MachineVector a)
    {
        var m = Length(a);
        if (!(m > 1e-12 && double.IsFinite(m))) throw new ArgumentException("Invalid axis.");
        return new(a.X/m,a.Y/m,a.Z/m);
    }
    internal static void CheckPoint(MachineVector p)
    {
        if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Z))
            throw new ArgumentException("Non-finite point.");
    }
    internal static double Angle(MachineVector a, MachineVector b)
    {
        var cross = new MachineVector(a.Y*b.Z-a.Z*b.Y, a.Z*b.X-a.X*b.Z, a.X*b.Y-a.Y*b.X);
        return Math.Atan2(Length(cross), a.X*b.X+a.Y*b.Y+a.Z*b.Z)/Rad;
    }

    private static MachineVector Rx(MachineVector p, double a)
    {
        var (s,c) = Math.SinCos(a);
        return new(p.X, c*p.Y-s*p.Z, s*p.Y+c*p.Z);
    }
    private static MachineVector Ry(MachineVector p, double a)
    {
        var (s,c) = Math.SinCos(a);
        return new(c*p.X+s*p.Z, p.Y, -s*p.X+c*p.Z);
    }
    internal static MachineVector Rz(MachineVector p, double a)
    {
        var (s,c) = Math.SinCos(a);
        return new(c*p.X-s*p.Y, s*p.X+c*p.Y, p.Z);
    }

    // S=Rz(yaw) Rx(roll) Ry(pitch). For a fixed R, the X coordinate of Q-R
    // must remain Width. Solve its circle/line intersection on the Q.Y>0 branch.
    private double Yaw(double roll, double pitch)
    {
        if (!FixedR || pitch == 0) return 0;
        double w = Geometry.Width;
        double x = w*Math.Cos(pitch);
        double y = half*Math.Cos(roll) + w*Math.Sin(roll)*Math.Sin(pitch);
        double y2 = y*y - Math.Pow(w*Math.Sin(pitch),2);
        if (y2 <= 0) throw new ArgumentOutOfRangeException(nameof(pitch), "Q guide cannot close.");
        return Math.Atan2(Math.Sqrt(y2),w) - Math.Atan2(y,x);
    }

    private (double r, double s, double g) Angles(ThreeZJoints q)
    {
        if (!double.IsFinite(Math.Abs(q.X)+Math.Abs(q.Y)+Math.Abs(q.A)+Math.Abs(q.B)))
            throw new ArgumentException("Invalid joint coordinate.");
        double r = Math.Asin((q.Z0-q.Z2)/Geometry.SpanPQ);
        double s = Math.Asin(((q.Z0+q.Z2)*0.5-q.Z1)/(Geometry.Width*Math.Cos(r)));
        if (!(Math.Abs(r) < Math.PI/2 && Math.Abs(s) < Math.PI/2))
            throw new ArgumentOutOfRangeException(nameof(q),"Impossible or singular support heights.");
        return (r,s,Yaw(r,s));
    }

    public ThreeZState Supports(ThreeZJoints q)
    {
        var (r,s,g) = Angles(q);
        MachineVector Delta(MachineVector v) => Sub(Rz(Rx(Ry(v,s),r),g),v);
        var guide = Delta(FixedR ? new(Geometry.Width,half,0) : new(0,2*half,0));
        var free = Delta(FixedR ? new(Geometry.Width,-half,0) : new(-Geometry.Width,half,0));
        if (Math.Abs(guide.X) > 1e-8) throw new InvalidOperationException("Guide closure error.");
        return new(r/Rad,s/Rad,g/Rad,guide.Y,free.X,free.Y);
    }

    public ToolPose Forward(ThreeZJoints q)
    {
        var (r,s,g) = Angles(q);
        var p = Sub(new(q.X,q.Y,FixedR ? q.Z1 : q.Z0),datum);
        var cradle = Add(datum,Ry(Rx(Rz(p,-g),-r),-s));
        var n = Ry(new(0,Math.Sin(r),Math.Cos(r)),(q.A*Rad)-s);
        return new(Rz(Ry(cradle,q.A*Rad),q.B*Rad),Rz(n,q.B*Rad));
    }

    /// <summary>Inverse for a chosen B and support pitch. Select a reachable B first.
    /// An upper-hemisphere axis is required. An excessive roll is rejected, never clipped.</summary>
    public ThreeZJoints Inverse(ToolPose target, double b, double maxRoll, double pitch = 0)
    {
        var p = target.Position;
        CheckPoint(p);
        var n = Unit(target.ToolAxis);
        if (!(n.Z >= -1e-12 && double.IsFinite(b) && Math.Abs(pitch) < 90 && maxRoll >= 0 && maxRoll < 90))
            throw new ArgumentOutOfRangeException(nameof(target),"Invalid redundant angles or lower hemisphere.");
        var u = Rz(n,-b*Rad);
        double r = Math.Asin(Math.Clamp(u.Y,-1.0,1.0))/Rad;
        if (Math.Abs(r) > maxRoll+1e-9) throw new ArgumentOutOfRangeException(nameof(b),"Roll budget exceeded.");
        double a = pitch + Math.Atan2(u.X,u.Z)/Rad;
        return Place(p,a,b,Math.Clamp(r,-maxRoll,maxRoll),pitch);
    }

    /// <summary>Match a task point at prescribed orientation coordinates.
    /// Caller must check the resulting tool direction separately.</summary>
    public ThreeZJoints Place(MachineVector p, double a, double b, double roll, double pitch = 0)
    {
        CheckPoint(p);
        if (!(Math.Abs(roll)<90 && Math.Abs(pitch)<90 && double.IsFinite(a) && double.IsFinite(b)))
            throw new ArgumentOutOfRangeException(nameof(roll));
        double r=roll*Rad, s=pitch*Rad, g=Yaw(r,s);
        var v = Sub(Ry(Rz(p,-b*Rad),-a*Rad),datum);
        var w = Add(datum,Rz(Rx(Ry(v,s),r),g));
        double h = half*Math.Sin(r), k = Geometry.Width*Math.Cos(r)*Math.Sin(s);
        double middle = FixedR ? w.Z+k : w.Z-h;
        return new(w.X,w.Y,middle+h,middle-k,middle-h,a,b);
    }
}
