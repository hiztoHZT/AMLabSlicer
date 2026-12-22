using System.Text;
using AMLabSlicer.Core.Printers;

namespace AMLabSlicer.Engine.Atom;

// Final, machine-specific reduction after interpolation, pose fitting and all
// limit checks. No source point is dropped from collision/park calculations.
internal sealed class FiveAxisPathWriter
{
    private const int BatchSize = 8, MaxRun = 128;
    private const double Rad = Math.PI / 180;
    private readonly StringBuilder output;
    private readonly double position, direction, maxLength, maxAngle, rate;
    private readonly record struct Move(double[] End, double Length, double E, double Seconds,
        double Feed, double Speed, bool Deposit);
    private readonly List<Move> run = new(MaxRun);
    private readonly List<Move> batch = new(BatchSize);
    private double[] start = [];
    private double seconds, length, extrusion, credit = BatchSize;
    public int InputCount { get; private set; }
    public int OutputCount { get; private set; }
    public int LimitedCount { get; private set; }

    public FiveAxisPathWriter(StringBuilder output, double rate, double position, double direction,
        double maxLength, double maxAngle)
    {
        this.output = output;
        if (!double.IsFinite(rate + position + direction + maxLength + maxAngle) ||
            rate < 0 || position <= 0 || direction <= 0 || maxLength <= 0 || maxAngle <= 0)
            throw new ArgumentException("五轴短线段合并参数无效。");
        this.rate = rate;
        this.position = position;
        this.direction = direction;
        this.maxLength = Math.Min(.5, maxLength);
        this.maxAngle = maxAngle;
    }

    private static double Norm(double x, double y, double z) => Math.Sqrt(x*x + y*y + z*z);
    private static double Distance(double[] a, double[] b)
    {
        double sum = 0;
        for (int k = 0; k < 5; k++) sum += (b[k]-a[k])*(b[k]-a[k]);
        return Math.Sqrt(sum);
    }

    public void Add(double[] from, double[] to, double materialLength, double e, double feed,
        double requestedSpeed, bool deposit)
    {
        InputCount++;
        double time = 60 * Distance(from, to) / feed;
        if (!double.IsFinite(time) || time <= 0) throw new ArgumentException("五轴指令时长无效。");
        // Accumulate relative E at the same precision as the G-code.
        var next = new Move(to, materialLength, rate == 0 ? e : Math.Round(e, 9), time, feed, requestedSpeed, deposit);
        if (run.Count > 0 && !CanExtend(from, next)) FinishRun();
        if (run.Count == 0) start = from;
        seconds += time;
        length += materialLength;
        extrusion += next.E;
        run.Add(next);
    }

    private bool CanExtend(double[] from, Move next)
    {
        if (rate == 0 || run.Count >= MaxRun || next.Deposit != run[0].Deposit ||
            next.Speed != run[0].Speed || seconds + next.Seconds > .05 ||
            length + next.Length > maxLength) return false;
        var end = next.End;
        var before = run.Count == 1 ? start : run[^2].End;
        double dot = 0, left = 0, right = 0;
        for (int k = 0; k < 5; k++)
        {
            if (k >= 3 && Math.Abs(end[k] - start[k]) > maxAngle) return false;
            if ((from[k]-start[k])*(end[k]-from[k]) < 0) return false;
            if (k >= 3) continue;
            double u = from[k]-before[k], v = end[k]-from[k];
            dot += u*v;
            left += u*u;
            right += v*v;
        }
        if (dot < Math.Cos(3 * Rad) * Math.Sqrt(left * right)) return false;
        // Compare the candidate with EVERY original vertex at its nominal
        // time. Differences of linear joint motions attain their maximum
        // at a vertex. Rotation adds at most radius * angular error to XYZ.
        double radius = Math.Max(Norm(start[0], start[1], start[2]), Norm(end[0], end[1], end[2]));
        if (!next.Deposit && length + next.Length + radius * Rad *
            (Math.Abs(end[3]-start[3]) + Math.Abs(end[4]-start[4])) > maxLength) return false;
        double elapsed = 0, amount = 0, maxError = 0, maxTurn = 0;
        foreach (var move in run)
        {
            elapsed += move.Seconds;
            amount += move.E;
            double t = elapsed / (seconds + next.Seconds);
            double Error(int k) => move.End[k] - (start[k] + t * (end[k] - start[k]));
            double turn = Math.Abs(Error(3)) + Math.Abs(Error(4));
            double error = Norm(Error(0), Error(1), Error(2)) + radius * turn * Rad;
            if (turn > Math.Min(.001, direction * .05) || error > Math.Min(.0005, position * .05) ||
                Math.Abs(amount - t * (extrusion + next.E)) > .00001) return false;
            maxError = Math.Max(maxError, error);
            maxTurn = Math.Max(maxTurn, turn);
        }
        if (Distance(start, end) < 1e-9) return false;
        var bounds = NativePosePlanner.SegmentBounds(start, end);
        return bounds[0] + maxError <= position && bounds[1] + maxTurn <= direction;
    }

    private void FinishRun()
    {
        if (run.Count == 0) return;
        var last = run[^1];
        // Keeping the sum of original durations bounds each merged joint
        // velocity by the maximum of its component moves.
        batch.Add(run.Count == 1 ? last : last with {
            Feed = 60 * Distance(start, last.End) / seconds, E = extrusion, Seconds = seconds });
        run.Clear();
        seconds = length = extrusion = 0;
        if (batch.Count == BatchSize) WriteBatch();
    }

    private void WriteBatch()
    {
        if (batch.Count == 0) return;
        // Spend at most one batch of burst credit. Dilate an entire dense
        // group uniformly instead of stalling at each microscopic move.
        double duration = batch.Sum(m => m.Seconds);
        double scheduled = rate == 0 ? duration : Math.Max(duration, (batch.Count - credit) / rate);
        credit = Math.Clamp(credit + scheduled * rate - batch.Count, 0, BatchSize);
        foreach (var m in batch)
        {
            double f = m.Feed;
            if (scheduled > duration) { f *= duration / scheduled; LimitedCount++; }
            if (!double.IsFinite(f) || f < 1e-6) throw new ArgumentException("五轴短线段进给过低。");
            var q = m.End;
            output.AppendLine(FormattableString.Invariant(
                $"G1 X{q[0]:F8} Y{q[1]:F8} Z{q[2]:F8} A{q[3]:F8} B{q[4]:F8} E{m.E:F9} F{f:F6}"));
        }
        OutputCount += batch.Count;
        batch.Clear();
    }

    // Flush before any non-path command. Credit carries across boundaries.
    public void Flush()
    {
        FinishRun();
        WriteBatch();
    }
}
