using AMLabSlicer.Core.Printers;
using AMLabSlicer.Core.Printers.ThreeZ;

namespace ThreeZLab;

internal static class Checks
{
    static void Test(bool ok,string condition)
    {
        if (!ok) throw new InvalidOperationException($"Failed: {condition}");
    }
    static void Throws<T>(Action action) where T:Exception
    {
        try { action(); }
        catch(T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }
    public static void Run()
    {
        var rng=new Random(23100);
        var sampler=new CradleRelativeKinematics.Sampler();
        double V(double width) => width*(rng.NextDouble()*2-1);
        double pos=0,angle=0;
        foreach (var kind in new[]{ThreeZDatum.P,ThreeZDatum.R})
        {
            var m=new ThreeZCradle(new(Datum:kind));
            for (int i=0;i<6000;i++)
            {
                double x=V(115), y=V(110), z=V(95)+65, a=V(82), b=V(360);
                var fk=sampler.Forward(x,y,z,a,b);
                var p=m.Forward(new(x,y,z,z,z,a,b));
                Test(Metrics.Dist(fk.Position,p.Position)<1e-10 && Metrics.Angle(fk.Axis,p.ToolAxis)<1e-10,"native zero tilt");
                var target=new MachineVector(V(75),V(75),V(45)+50);
                double r=V(3), s=V(2);
                var q=m.Place(target,a,b,r,s);
                var state=m.Supports(q);
                Test(Math.Abs(state.Roll-r)<1e-10 && Math.Abs(state.Pitch-s)<1e-10,"support angles");
                var t=m.Forward(q);
                var inv=m.Inverse(t,b,3,s);
                pos=Math.Max(pos,Metrics.Dist(target,t.Position));
                angle=Math.Max(angle,Math.Max(Math.Abs(a-inv.A),Math.Abs(r-m.Supports(inv).Roll)));
                Test(Math.Abs(q.X-inv.X)+Math.Abs(q.Y-inv.Y)+Math.Abs(q.Z1-inv.Z1)<1e-8,"pose closure");
                var q0=m.Place(target,a,b,r);
                var q1=m.Place(new(target.X+V(1),target.Y+V(1),target.Z+V(1)),a+V(1),b+V(1),r+V(0.5));
                var u=m.Forward(q0); var v=m.Forward(q1);
                var bound=ThreeZInterpolation.Bound(m,q0,q1);
                for(int k=1;k<10;k++)
                {
                    double f=k/10.0;
                    MachineVector Blend(MachineVector l,MachineVector h) =>
                        new(l.X+f*(h.X-l.X),l.Y+f*(h.Y-l.Y),l.Z+f*(h.Z-l.Z));
                    var mid=m.Forward(ThreeZJoints.Blend(q0,q1,f));
                    Test(Metrics.Dist(mid.Position,Blend(u.Position,v.Position))<=bound.PositionMm+1e-9 &&
                         Metrics.Angle(mid.ToolAxis,Blend(u.ToolAxis,v.ToolAxis))<=bound.AxisDegrees+1e-9,"continuous enclosure");
                }
            }
        }
        Test(pos<1e-9 && angle<1e-9,"round trip tolerance");
        Console.WriteLine($"PASS 12000 native baselines, dual-tilt closures, 108000 interior samples. Max {pos:G5} mm / {angle:G5} deg.");
        var model=new ThreeZCradle();
        var result=model.Supports(model.Place(new(0,0,0),0,0,2,1));
        Test(Math.Abs(result.Yaw+0.011895)<0.00001 && Math.Abs(result.FloatSlideX+0.0914)<0.0001,"R datum yaw");
        var trial=model.Place(new(0,0,0),0,0,0.5);
        Test(Math.Abs(trial.Z0-trial.Z2-3.84406)<1e-5 && Math.Abs(model.Supports(trial).QSlideY+0.008386)<1e-6,"half degree");
        Throws<ArgumentException>(()=>model.Inverse(new(default,default),1,2));
        Throws<ArgumentException>(()=>model.Inverse(new(default,new(0,1,0)),0,0.5));
        Throws<ArgumentException>(()=>model.Forward(new(0,0,500,0,0,0,0)));
        Throws<ArgumentException>(()=>ThreeZInterpolation.Bound(model,trial,model.Place(new(0,0,0),0,0,0.5,0.2)));
        var planner=new ThreeZPathPlanner(model);
        var samples=Enumerable.Range(0,901).Select(i=>{
            var t=model.Forward(new(0,0,10,10,10,0.3,i));
            return new ThreeZSample(t.Position,t.ToolAxis,i,i>0,i);
        }).ToArray();
        var p0=new ThreeZPathPlanner(model,new(RollLimit:0)).Solve(samples);
        var p1=planner.Solve(samples);
        Test(p0.Breaks.Count>0 && p0.Breaks.All(k=>k.InBead) && p1.Breaks.Count==0 && p1.Windows.Count==1,"singularity bypass");
        var low=samples.Select(t=>t with {Point=new(t.Point.X,t.Point.Y,0.2)}).ToArray();
        Test(planner.Solve(low).Windows.Count==0,"first layers");
        Throws<ArgumentException>(()=>planner.Solve([samples[0],samples[1] with {LiftedB=double.NaN}]));
        Throws<InvalidOperationException>(()=>planner.Solve([samples[0],samples[1] with {Point=new(1000,0,0)}]));
        Throws<OperationCanceledException>(()=>planner.Solve(samples,token:new(true)));
        Console.WriteLine("PASS datum Y-slide closure, protected layers, winding loop, invalid input, rejected trajectory, cancellation.");
    }
}
