using static AMLabSlicer.Core.Printers.ThreeZ.ThreeZCradle;

namespace AMLabSlicer.Core.Printers.ThreeZ;

/// <summary>Offline finite-graph planner. Tries exact pose-preserving roll ramps near
/// vertical. Chooses integer half turns globally. There is deliberately no tilt
/// outside selected windows, no implicit reset, and no substitute G-code.</summary>
public sealed class ThreeZPathPlanner
{
    private readonly ThreeZCradle model;
    private readonly ThreeZLimits bounds;
    private const double Eps=1e-8;
    private const int Slots=5; // At most five multiples of 180 in a 720-degree interval.

    public ThreeZPathPlanner(ThreeZCradle? model = null, ThreeZLimits? limits = null)
    {
        this.model=model ?? new();
        bounds=limits ?? new();
        bounds.Check();
    }

    private sealed record Trial(int First, int Last, int Parity, int Winding, double[] Angles,
        double PeakRoll, double Gain);

    private readonly record struct Score(int Seams, int First, int Second, int HalfTurns, double Time)
        : IComparable<Score>
    {
        public int CompareTo(Score other) =>
            (Seams, First, Second, HalfTurns, Time).CompareTo(
            (other.Seams,other.First,other.Second,other.HalfTurns,other.Time));
    }
    private struct State
    {
        public bool Reached;
        public Score Score;
        public int Previous, Entry;
        public Trial? Trial;
    }

    private ThreeZJoints Pose(ThreeZSample row, double b)
    {
        var u=Rz(row.Axis,-b*Rad);
        double roll=Math.Asin(Math.Clamp(u.Y,-1,1))/Rad;
        if (Math.Abs(roll)<1e-8) roll=0;
        return model.Place(row.Point,Math.Atan2(u.X,u.Z)/Rad,b,roll);
    }

    private bool SegmentOk(ThreeZJoints a, ThreeZJoints b, ThreeZSample p, ThreeZSample q)
    {
        if (Math.Max(Math.Abs(a.B-b.B),Math.Abs(a.A-b.A))>bounds.MaxStepDegrees+Eps) return false;
        var e=ThreeZInterpolation.Bound(model.Geometry,a,b,p.Point,q.Point,p.Axis,q.Axis);
        return e.PositionMm<=bounds.MaxPositionMm+1e-10 && e.AxisDegrees<=bounds.MaxAxisDegrees+1e-10;
    }

    // A ranking proxy only. It does not bound acceleration, torque, extrusion or execution time.
    private static double Proxy(ThreeZJoints a, ThreeZJoints b, double ds)
    {
        double xy=Math.Max(Math.Abs(a.X-b.X),Math.Abs(a.Y-b.Y));
        double z=Math.Max(Math.Abs(a.Z0-b.Z0),Math.Max(Math.Abs(a.Z1-b.Z1),Math.Abs(a.Z2-b.Z2)));
        double ab=Math.Max(Math.Abs(a.A-b.A),Math.Abs(a.B-b.B));
        return Math.Max(Math.Max(ds/10,xy/500),Math.Max(z/35,ab/30));
    }

    private Dictionary<int,List<Trial>> Alternatives(ThreeZSample[] path, CancellationToken token)
    {
        Dictionary<int,List<Trial>> result=new();
        if (bounds.RollLimit==0) return result;
        int n=path.Length;
        var progress=new double[n];
        var time=new double[n];
        var prev=Pose(path[0],path[0].LiftedB);
        for (int i=1;i<n;i++)
        {
            if ((i&4095)==0) token.ThrowIfCancellationRequested();
            var now=Pose(path[i],path[i].LiftedB);
            double ds=Math.Max(Length(Sub(path[i].Point,path[i-1].Point)),1e-8);
            progress[i]=progress[i-1]+ds;
            time[i]=time[i-1]+Math.Max(Proxy(prev,now,ds),1e-7);
            prev=now;
        }

        double[] levels=[0.1,0.2,0.3,0.4,0.5,1,2,3,4,bounds.RollLimit];
        foreach (double budget in levels.Where(x=>x<=bounds.RollLimit).Distinct())
        {
            double cosine=Math.Cos(Rad*budget);
            bool Free(int index) => path[index].Axis.Z>=cosine && path[index].Point.Z>bounds.ProtectThroughZ;
            for (int i=0;i<n;i++)
            {
                if (!Free(i)) continue;
                int start=i;
                double total=0;
                while (i+1<n && Free(i+1))
                {
                    total+=Math.Abs(path[i+1].LiftedB-path[i].LiftedB);
                    i++;
                }
                int end=i;
                if (end-start<3 || total<2) continue;
                token.ThrowIfCancellationRequested();
                double delta=path[end].LiftedB-path[start].LiftedB;
                int half=(int)Math.Round(delta/180);
                // Keep both representatives in the antipodal tie (e.g. +900
                // must be allowed to end at -180 when the end phase is fixed).
                foreach (int winding in new[]{half,half-1,half+1})
                {
                    double change=delta-180*winding;
                    if (total-Math.Abs(change)<2 || Math.Abs(change)>(end-start)*(bounds.MaxStepDegrees+Eps))
                        continue;

                    foreach (var xs in new[]{time,progress})
                    foreach (bool smooth in new[]{false,true})
                    {
                        var candidate=new double[end-start+1];
                        for (int j=start;j<=end;j++)
                        {
                            double f=(xs[j]-xs[start])/(xs[end]-xs[start]);
                            candidate[j-start]=path[start].LiftedB+(smooth ? f*f*(3-2*f) : f)*change;
                        }
                        for (int parity=0;parity<2;parity++)
                        {
                            double cost=0, peak=0;
                            bool accepted=true;
                            ThreeZJoints prior=default;
                            for (int j=start;j<=end;j++)
                            {
                                double b=candidate[j-start]+parity*180;
                                var q=Pose(path[j],b);
                                var roll=Math.Abs(model.Supports(q).Roll);
                                peak=Math.Max(peak,roll);
                                // Test XYZA here. Monotonicity lets the graph test B at both ends.
                                if (!bounds.Allows(q with { B=0 }) || roll>bounds.RollLimit+Eps ||
                                    ((j==start || j==end) && roll>Eps) ||
                                    (j>start && !SegmentOk(prior,q,path[j-1],path[j])))
                                {
                                    accepted=false;
                                    break;
                                }
                                if (j>start) cost+=Proxy(prior,q,progress[j]-progress[j-1]);
                                prior=q;
                            }
                            double span=time[end]-time[start];
                            if (!accepted || cost>span*0.95) continue;
                            if (!result.TryGetValue(start,out var set)) result[start]=set=[];
                            var trial=new Trial(start,end,parity,winding,candidate,peak,cost-span);
                            int k=set.FindIndex(t=>t.Last==end && t.Winding==winding && t.Parity==parity);
                            if (k<0) set.Add(trial);
                            else if (set[k].Gain>trial.Gain) set[k]=trial;
                        }
                    }
                }
            }
        }
        return result;
    }

    /// <summary>Input must already have been geometrically refined and carry an
    /// unwrapped B solution. Start and end use the source branch normalized to [-180,180).</summary>
    public ThreeZPlan Solve(IReadOnlyList<ThreeZSample> samples,
        ThreeZPolicy priority = ThreeZPolicy.FewTransfers, CancellationToken token = default)
    {
        if (!Enum.IsDefined(priority) || samples.Count is <2 or >1_000_000)
            throw new ArgumentException("Expected two to one million refined samples.");
        token.ThrowIfCancellationRequested();
        int count=samples.Count;
        var path=new ThreeZSample[count];
        var lo=new int[count];
        var hi=new int[count];
        for (int i=0;i<count;i++)
        {
            if ((i&4095)==0) token.ThrowIfCancellationRequested();
            var row=samples[i];
            CheckPoint(row.Point);
            var n=Unit(row.Axis);
            if (!(Math.Abs(row.LiftedB)<=360_000_000 && n.Z>=-1e-12)
                || Math.Abs(Rz(n,-row.LiftedB*Rad).Y)>1e-10)
                throw new ArgumentException($"Row {i}: B and axis do not describe a level support solution.");
            path[i]=row with { Axis=n };
            lo[i]=(int)Math.Ceiling((-bounds.BLimit-row.LiftedB-Eps)/180);
            hi[i]=(int)Math.Floor((bounds.BLimit-row.LiftedB+Eps)/180);
        }

        int Phase(int i) => -2*(int)Math.Floor((path[i].LiftedB+180)/360);
        double AngleAt(int i,int t) => path[i].LiftedB+t*180.0;
        int Key(int i,int t) => i*Slots+t-lo[i];
        int head=Phase(0), tail=Phase(count-1);
        var alternatives=Alternatives(path,token);
        var states=new State[checked(count*Slots)];
        states[Key(0,head)].Reached=true;
        bool few=priority==ThreeZPolicy.FewTransfers;
        for (int i=0;i<count-1;i++)
        {
            if ((i&4095)==0) token.ThrowIfCancellationRequested();
            bool inBead=path[i].Depositing && path[i+1].Depositing;
            alternatives.TryGetValue(i,out var trials);
            for (int t=lo[i];t<=hi[i];t++)
            {
                int parent=0;
                Score best=default;
                bool found=false;
                for (int prev=lo[i];prev<=hi[i];prev++)
                {
                    ref State from=ref states[Key(i,prev)];
                    int d=Math.Abs(t-prev);
                    if (!from.Reached || d>2 || (d!=0 && i==0) || (d==1 && (inBead || i>=count-2))) continue;
                    var cost=from.Score;
                    if (d!=0)
                        cost=new(cost.Seams+(inBead?1:0),cost.First+(few?1:0),cost.Second+(few?0:1),
                            cost.HalfTurns+d,cost.Time);
                    if (!found || cost.CompareTo(best)<0)
                    {
                        found=true;
                        best=cost;
                        parent=prev;
                    }
                }
                if (!found) continue;
                void Save(int j,int end,Trial? alternative)
                {
                    var score=alternative is null ? best :
                        new Score(best.Seams,best.First+(few?0:1),best.Second+(few?1:0),
                            best.HalfTurns,best.Time+alternative.Gain);
                    ref var target=ref states[Key(j,end)];
                    if (target.Reached && score.CompareTo(target.Score)>=0) return;
                    target=new() {Reached=true, Score=score, Previous=parent, Entry=t, Trial=alternative};
                }

                if (lo[i+1]<=t && t<=hi[i+1])
                {
                    var a=Pose(path[i],AngleAt(i,t));
                    var b=Pose(path[i+1],AngleAt(i+1,t));
                    if (bounds.Allows(a) && bounds.Allows(b) && SegmentOk(a,b,path[i],path[i+1]))
                        Save(i+1,t,null);
                }
                if (trials is null) continue;
                foreach (var trial in trials)
                {
                    int dest=t-trial.Winding;
                    if (trial.Parity==(t&1) && lo[trial.Last]<=dest && dest<=hi[trial.Last])
                        Save(trial.Last,dest,trial);
                }
            }
        }
        if (!states[Key(count-1,tail)].Reached)
        {
            int farthest=count-1;
            while (farthest>0 && !Enumerable.Range(0,Slots).Any(j=>states[farthest*Slots+j].Reached)) farthest--;
            throw new InvalidOperationException($"No admissible route to requested end phase. Farthest row {farthest}, source {path[farthest].SourceIndex}.");
        }

        var q=new ThreeZJoints[count];
        List<ThreeZBreak> cuts=[];
        List<ThreeZWindow> windows=[];
        int stop=count-1, phase=tail;
        while (stop>0)
        {
            var state=states[Key(stop,phase)];
            var trial=state.Trial;
            int start=trial?.First ?? stop-1, entry=state.Entry;
            if (trial is not null) windows.Add(new(start,stop,trial.PeakRoll,trial.Winding));
            for (int j=start+1;j<=stop;j++)
            {
                double b=trial is null ? AngleAt(j,entry) : trial.Angles[j-start]+180.0*entry;
                q[j]=Pose(path[j],b);
            }
            if (entry!=state.Previous)
                cuts.Add(new(start,Pose(path[start],AngleAt(start,state.Previous)),Pose(path[start],AngleAt(start,entry)),
                    path[start].Depositing && path[start+1].Depositing));
            phase=state.Previous;
            stop=start;
        }
        q[0]=Pose(path[0],AngleAt(0,phase));
        cuts.Reverse();
        windows.Reverse();

        // Recheck the reconstructed path, including both poses at every omitted transfer.
        int next=0;
        ThreeZJoints last=default;
        for (int i=0;i<count;i++)
        {
            if ((i&4095)==0) token.ThrowIfCancellationRequested();
            void Verify(ThreeZJoints j)
            {
                var pose=model.Forward(j);
                if (!bounds.Allows(j) || Math.Abs(model.Supports(j).Roll)>bounds.RollLimit+Eps ||
                    Length(Sub(pose.Position,path[i].Point))>1e-7 || Angle(pose.ToolAxis,path[i].Axis)>1e-7)
                    throw new InvalidOperationException($"Post-check failed at row {i}.");
            }
            Verify(q[i]);
            if (i>0 && !SegmentOk(last,q[i],path[i-1],path[i]))
                throw new InvalidOperationException($"Interpolation failed at row {i}.");
            last=q[i];
            if (next<cuts.Count && cuts[next].Index==i)
            {
                last=cuts[next].After;
                Verify(last);
                next++;
            }
        }
        return new(q,cuts,windows);
    }
}
