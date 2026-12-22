using AMLabSlicer.Core.Printers;
using AMLabSlicer.Core.Printers.ThreeZ;

namespace ThreeZLab;

internal static class Metrics
{
    private static double Norm(double x,double y,double z) => Math.Sqrt(x*x+y*y+z*z);
    internal static double Dist(MachineVector a,MachineVector b) => Norm(a.X-b.X,a.Y-b.Y,a.Z-b.Z);
    internal static double Angle(MachineVector a,MachineVector b) =>
        Math.Atan2(Norm(a.Y*b.Z-a.Z*b.Y,a.Z*b.X-a.X*b.Z,a.X*b.Y-a.Y*b.X),a.X*b.X+a.Y*b.Y+a.Z*b.Z)*180/Math.PI;

    private static ThreeZJoints Round(ThreeZJoints q)
    {
        static double Step(double a,double pitch) => Math.Round(a/pitch)*pitch;
        var x=Step(q.X+q.Y,40.0/3200);
        var y=Step(q.X-q.Y,40.0/3200);
        return new((x+y)/2,(x-y)/2,Step(q.Z0,8.0/3200),Step(q.Z1,8.0/3200),
                   Step(q.Z2,8.0/3200),Step(q.A,120.0/3200),Step(q.B,120.0/3200));
    }

    internal static object Inspect(ThreeZCradle machine, ThreeZSample[] rows, ThreeZPlan plan)
    {
        int n=rows.Length;
        double angle=0,position=0,midN=0,midP=0,bP=0,bN=0,r=0,maxPQ=0,side=0,dx=0,dy=0;
        double z0=double.PositiveInfinity,z1=double.NegativeInfinity,peakB=0,stepB=0,rot=0;
        double roundPos=0, roundN=0;
        int fail=0;
        var cuts=plan.Breaks.ToDictionary(e=>e.Index);
        void Endpoint(ThreeZJoints q,int i)
        {
            var u=machine.Forward(q);
            position=Math.Max(position,Dist(u.Position,rows[i].Point));
            angle=Math.Max(angle,Angle(u.ToolAxis,rows[i].Axis));
            var h=machine.Supports(q);
            r=Math.Max(r,Math.Abs(h.Roll));
            maxPQ=Math.Max(maxPQ,Math.Abs(q.Z0-q.Z2));
            side=Math.Max(side,Math.Abs(h.QSlideY));
            dx=Math.Max(dx,Math.Abs(h.FloatSlideX));
            dy=Math.Max(dy,Math.Abs(h.FloatSlideY));
            z0=Math.Min(z0,Math.Min(q.Z0,Math.Min(q.Z1,q.Z2)));
            z1=Math.Max(z1,Math.Max(q.Z0,Math.Max(q.Z1,q.Z2)));
            peakB=Math.Max(peakB,Math.Abs(q.B));
            var v=machine.Forward(Round(q));
            double d=Dist(v.Position,rows[i].Point);
            roundPos=Math.Max(roundPos,d);
            roundN=Math.Max(roundN,Angle(v.ToolAxis,rows[i].Axis));
            if(d>0.01) fail++;
        }
        static MachineVector Mid(MachineVector a,MachineVector b) =>
            new((a.X+b.X)/2,(a.Y+b.Y)/2,(a.Z+b.Z)/2);
        var previous=plan.Arrivals[0];
        for (int i=0;i<n;i++)
        {
            var curr=plan.Arrivals[i];
            Endpoint(curr,i);
            if (i>0)
            {
                var e=ThreeZInterpolation.Bound(machine,previous,curr);
                var mid=machine.Forward(ThreeZJoints.Blend(previous,curr,0.5));
                var p=Dist(mid.Position,Mid(rows[i-1].Point,rows[i].Point));
                var a=Angle(mid.ToolAxis,Mid(rows[i-1].Axis,rows[i].Axis));
                if (p>e.PositionMm+1e-7 || a>e.AxisDegrees+1e-7) throw new Exception($"Bad bound at {i}");
                midP=Math.Max(midP,p);
                midN=Math.Max(midN,a);
                bP=Math.Max(bP,e.PositionMm);
                bN=Math.Max(bN,e.AxisDegrees);
                double step=Math.Abs(curr.B-previous.B);
                stepB=Math.Max(stepB,step);
                rot+=step;
            }
            previous=curr;
            if (cuts.TryGetValue(i,out var cut))
            {
                if (Math.Abs(cut.Before.B-curr.B)>1e-7) throw new Exception("Transfer mismatch.");
                Endpoint(cut.After,i);
                previous=cut.After;
            }
        }
        return new {
            Points=n, Transfers=cuts.Count, Interruptions=plan.Breaks.Count(c=>c.InBead),
            HalfTurnTransfers=plan.Breaks.Count(c=>Math.Abs(c.Before.B-c.After.B)<270),
            TiltWindows=plan.Windows.Count, RollPeakDegrees=r, PQDifferenceMm=maxPQ,
            QSlideMm=side, FloatSlideXMm=dx, FloatSlideYMm=dy,
            ZMinMm=z0,ZMaxMm=z1, PeakBDegrees=peakB, MaxBStepDegrees=stepB, TotalBExcludingTransfers=rot,
            ClosureMm=position,ClosureDegrees=angle, MidpointMm=midP,MidpointDegrees=midN,
            PositionBoundMm=bP,AxisBoundDegrees=bN, IdealRoundingPeakMm=roundPos,
            IdealRoundingPeakDegrees=roundN, IdealRoundingOver10um=fail, RoundingSamples=n+cuts.Count
        };
    }
}
