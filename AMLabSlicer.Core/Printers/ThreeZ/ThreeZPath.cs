using static AMLabSlicer.Core.Printers.ThreeZ.ThreeZCradle;

namespace AMLabSlicer.Core.Printers.ThreeZ;

/// <summary>One task sample. Depositing describes the segment arriving here.
/// LiftedB is the continuous, unwrapped 5-axis solution before imposing cable limits.</summary>
public readonly record struct ThreeZSample(MachineVector Point, MachineVector Axis, double LiftedB,
    bool Depositing, int SourceIndex);

public sealed record ThreeZLimits(double XMin = -122, double XMax = 120,
    double YMin = -122, double YMax = 125, double ZMin = -35, double ZMax = 200,
    double ALimit = 90, double BLimit = 350, double RollLimit = 0.5, double ProtectThroughZ = 0.6,
    double MaxStepDegrees = 1.0, double MaxPositionMm = 0.01, double MaxAxisDegrees = 0.1)
{
    internal void Check()
    {
        if (!(XMax>XMin && YMax>YMin && ZMax>ZMin && ALimit>0 && ALimit<=90 && BLimit>=180 && BLimit<=360
            && RollLimit>=0 && RollLimit<=5 && MaxStepDegrees>0 && MaxStepDegrees<=10 && MaxAxisDegrees>0
            && MaxAxisDegrees<=5 && MaxPositionMm>0 && MaxPositionMm<=1 && double.IsFinite(ProtectThroughZ)
            && double.IsFinite(XMax-XMin+YMax-YMin+ZMax-ZMin)))
            throw new ArgumentException("Invalid research limits.");
    }

    internal bool Allows(ThreeZJoints q) =>
        q.X>=XMin && q.X<=XMax && q.Y>=YMin && q.Y<=YMax && Math.Abs(q.A)<=ALimit+1e-9 &&
        Math.Min(q.Z0,Math.Min(q.Z1,q.Z2))>=ZMin && Math.Max(q.Z0,Math.Max(q.Z1,q.Z2))<=ZMax &&
        Math.Abs(q.B)<=BLimit+1e-8;
}

public readonly record struct ThreeZErrorBound(double PositionMm, double AxisDegrees);

/// <summary>Applies only to simultaneous, linear joint interpolation, roll only.
/// Bounds distance to the position chord and angle to the normalized direction chord.
/// Not valid across a transfer, or for asynchronously executed motor commands.</summary>
public static class ThreeZInterpolation
{
    public static ThreeZErrorBound Bound(ThreeZCradle model, ThreeZJoints first, ThreeZJoints last)
    {
        var u = model.Forward(first);
        var v = model.Forward(last);
        return Bound(model.Geometry,first,last,u.Position,v.Position,u.ToolAxis,v.ToolAxis);
    }

    internal static ThreeZErrorBound Bound(ThreeZGeometry geo, ThreeZJoints a, ThreeZJoints b,
        MachineVector p, MachineVector q, MachineVector n, MachineVector m)
    {
        static bool Pure(ThreeZJoints j) => Math.Abs(j.Z1-(j.Z0+j.Z2)/2)<1e-9;
        if (!Pure(a) || !Pure(b)) throw new ArgumentException("Pitch must be zero.");
        double u=(a.Z0-a.Z2)/geo.SpanPQ, v=(b.Z0-b.Z2)/geo.SpanPQ;
        double t=Math.Max(Math.Abs(u),Math.Abs(v)), c=Math.Sqrt(1-t*t);
        if (!(t<1)) throw new ArgumentException("Invalid support interval.");
        double dr=Math.Abs(v-u)/c, ddr=t*dr*dr/c;
        // For pure roll we can take a virtual pivot at the same Y and X=0.
        bool fixedR=geo.Datum==ThreeZDatum.R;
        MachineVector Relative(ThreeZJoints j) =>
            new(j.X,j.Y+(fixedR ? 0 : geo.SpanPQ/2),(fixedR ? j.Z1 : j.Z0)+geo.Height);
        var f=Relative(a); var g=Relative(b);
        double radius=Math.Max(Length(f),Length(g)), velocity=Length(Sub(g,f));
        double d1=velocity+dr*radius, d2=2*dr*velocity+(dr*dr+ddr)*radius;
        double w=(Math.Abs(b.A-a.A)+Math.Abs(b.B-a.B))*Rad;
        // Linear interpolation remainder <= max ||f''||/8 for a unit interval.
        double reach=Math.Max(Length(p),Length(q))+d2/8;
        double position=(d2+2*w*d1+w*w*reach)/8;
        double chord=((w+dr)*(w+dr)+ddr)/8 + Math.Max(0,1-Length(Add(n,m))/2);
        if (!double.IsFinite(position+chord) || Length(Add(n,m))<1e-10)
            throw new ArgumentException("Degenerate or invalid interpolation.");
        return new(position,2*Math.Asin(Math.Min(1,chord/2))/Rad);
    }
}

public enum ThreeZPolicy { FewTransfers, FewTiltWindows }

/// <summary>A B-branch change at a workpiece point. There is no connecting motion.</summary>
public readonly record struct ThreeZBreak(int Index, ThreeZJoints Before, ThreeZJoints After, bool InBead);
public readonly record struct ThreeZWindow(int First, int Last, double PeakRoll, int HalfTurnsRemoved);

/// <summary>Arrivals[i] is the end of segment i-1 to i. Start the next segment
/// at Breaks.After instead when a break is listed. No permission to execute a break.</summary>
public sealed record ThreeZPlan(IReadOnlyList<ThreeZJoints> Arrivals,
    IReadOnlyList<ThreeZBreak> Breaks, IReadOnlyList<ThreeZWindow> Windows);
