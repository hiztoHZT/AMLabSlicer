using AMLabSlicer.Core.Printers;

namespace AMLabSlicer.Engine.Atom;

/// <summary>Chooses continuous A/B poses before the unwrapped path is fitted to the B limits.</summary>
public static class RotaryPoseSmoothing
{
    private const double Radians = Math.PI / 180;
    private const int Stride = 7; // X, Y, Z, A, B, material length, deposit flag.

    public static double[] Optimize(double[] reference, double[] limits, double[] interpolation,
        double tolerance, double aPerMillimeter, double bPerMillimeter,
        CancellationToken cancellationToken = default)
    {
        if (tolerance <= 0) return reference;
        int count = reference.Length / Stride;
        var a = new double[count];
        var b = new double[count];
        var low = new double[count];
        var high = new double[count];
        for (int i = 0; i < count; i++)
        {
            int row = i * Stride;
            a[i] = reference[row + 3];
            b[i] = reference[row + 4];
        }

        // Reserve angular headroom for the full segment check. Prefer keeping A
        // constant and use a smaller share of the error to move towards level.
        double budget = .9 * tolerance;
        double tiltTolerance = budget / 3;
        for (int i = 0; i < count; i++)
        {
            low[i] = Math.Max(limits[6], a[i] - tiltTolerance);
            high[i] = Math.Min(limits[7], a[i] + tiltTolerance);
        }
        var newA = HoldWithLookAhead(low, high, Steps(a, aPerMillimeter), 0, 0, cancellationToken);

        double budgetSin = Math.Sin(budget * Radians / 2);
        for (int i = 0; i < count; i++)
        {
            double oldTilt = a[i] * Radians;
            double newTilt = newA[i] * Radians;
            double tiltError = Math.Sin((newTilt - oldTilt) / 2);
            double azimuthWeight = Math.Sin(oldTilt) * Math.Sin(newTilt);
            double remaining = Math.Max(0, budgetSin * budgetSin - tiltError * tiltError);
            // sin²(axis angle error / 2) = tiltError² +
            // sin(Aold) sin(Anew) sin²((Bnew - Bold) / 2).
            double width = azimuthWeight <= remaining
                ? double.PositiveInfinity
                : 2 * Math.Asin(Math.Sqrt(remaining / azimuthWeight)) / Radians;
            low[i] = Math.Max(limits[8], b[i] - width);
            high[i] = Math.Min(limits[9], b[i] + width);
        }
        var newB = HoldWithLookAhead(low, high, Steps(b, bPerMillimeter), b[0], b[^1], cancellationToken);
        var sampler = new CradleRelativeKinematics.Sampler();
        var position = new MachineVector[count];
        for (int i = 0; i < count; i++)
        {
            int row = i * Stride;
            position[i] = sampler.Forward(reference[row], reference[row + 1], reference[row + 2], a[i], b[i]).Position;
        }

        // If the full adjustment is unsuitable for a particular model, try
        // smaller changes against the original path before retaining it.
        foreach (double strength in new[] { 1.0, .5, .25 })
        {
            var estimate = (double[])reference.Clone();
            bool withinLimits = true;
            for (int i = 0; i < count; i++)
            {
                if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                int row = i * Stride;
                double tilt = a[i] + strength * (newA[i] - a[i]);
                double turn = b[i] + strength * (newB[i] - b[i]);
                var p = position[i];
                var xyz = CradleTransform.Rotate(new(p.X, p.Y, -p.Z), tilt, turn);
                (estimate[row], estimate[row + 1], estimate[row + 2], estimate[row + 3], estimate[row + 4]) =
                    (xyz.X, xyz.Y, -xyz.Z, tilt, turn);
                for (int axis = 0; axis < 5; axis++)
                    withinLimits &= estimate[row + axis] >= limits[2 * axis] && estimate[row + axis] <= limits[2 * axis + 1];
                if (!withinLimits) break;
            }
            if (withinLimits && ImprovesRotation(reference, estimate) &&
                WithinInterpolation(reference, estimate, interpolation, tolerance, cancellationToken))
                return estimate;
        }
        return reference;

        double[] Steps(double[] axis, double degreesPerMillimeter)
        {
            var steps = new double[count - 1];
            for (int i = 1; i < count; i++)
            {
                int row = i * Stride;
                // Don't create new rotary-limited deposition. Loosen the
                // target only where the original move already exceeds it.
                steps[i - 1] = reference[row + 6] == 1
                    ? Math.Min(interpolation[3], Math.Max(Math.Abs(axis[i] - axis[i - 1]),
                        reference[row + 5] * degreesPerMillimeter))
                    : interpolation[3];
            }
            return steps;
        }
    }

    private static double[] HoldWithLookAhead(double[] low, double[] high, double[] steps, double first, double last,
        CancellationToken cancellationToken)
    {
        double[] Pass(bool reverse, double start)
        {
            int count = low.Length;
            var minimum = new double[count];
            var maximum = new double[count];
            var output = new double[count];
            for (int i = 0; i < count; i++)
            {
                if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                int source = reverse ? count - 1 - i : i;
                minimum[i] = low[source];
                maximum[i] = high[source];
            }
            for (int i = count - 2; i >= 0; i--)
            {
                double step = steps[reverse ? count - 2 - i : i];
                minimum[i] = Math.Max(minimum[i], minimum[i + 1] - step);
                maximum[i] = Math.Min(maximum[i], maximum[i + 1] + step);
            }
            for (int i = 0; i < count; i++)
            {
                // Swallow only floating-point noise at an exactly tight interval.
                start = Math.Clamp(start, minimum[i], Math.Max(minimum[i], maximum[i]));
                output[reverse ? count - 1 - i : i] = start;
            }
            return output;
        }

        var forward = Pass(false, first);
        var backward = Pass(true, last);
        for (int i = 0; i < forward.Length; i++) forward[i] = (forward[i] + backward[i]) / 2;
        return forward;
    }

    private static bool ImprovesRotation(double[] reference, double[] estimate)
    {
        static double Travel(double[] poses, int axis)
        {
            double sum = 0;
            for (int i = Stride + axis; i < poses.Length; i += Stride)
                sum += Math.Abs(poses[i] - poses[i - Stride]);
            return sum;
        }

        double oldA = Travel(reference, 3), oldB = Travel(reference, 4);
        double newA = Travel(estimate, 3), newB = Travel(estimate, 4);
        return newA <= oldA + 1e-7 && newB <= oldB + 1e-7 && newA + newB < oldA + oldB - 1e-6;
    }

    private static bool WithinInterpolation(double[] reference, double[] estimate, double[] interpolation,
        double tolerance, CancellationToken cancellationToken)
    {
        var from = new double[5];
        var to = new double[5];
        Array.Copy(estimate, from, 5);
        double allowedChord = 2 * Math.Sin(tolerance * Radians / 2);
        double Chord(int row)
        {
            double a = reference[row + 3] * Radians, b = reference[row + 4] * Radians;
            double p = estimate[row + 3] * Radians, q = estimate[row + 4] * Radians;
            double x = Math.Sin(a) * Math.Cos(b) - Math.Sin(p) * Math.Cos(q);
            double y = Math.Sin(a) * Math.Sin(b) - Math.Sin(p) * Math.Sin(q);
            double z = Math.Cos(a) - Math.Cos(p);
            return Math.Sqrt(x * x + y * y + z * z);
        }

        double previousError = Chord(0);
        for (int row = Stride; row < estimate.Length; row += Stride)
        {
            if (row % (Stride * 4096) == 0) cancellationToken.ThrowIfCancellationRequested();
            Array.Copy(estimate, row, to, 0, 5);
            double aStep = Math.Abs(to[3] - from[3]), bStep = Math.Abs(to[4] - from[4]);
            if (Math.Max(aStep, bStep) > interpolation[3] + 1e-8) return false;
            var bounds = NativePosePlanner.SegmentBounds(from, to);
            if (bounds[0] > interpolation[0] + 1e-9 || bounds[1] > interpolation[1] + 1e-9) return false;

            // Bound the error between the two continuous axes, not just the
            // sampled endpoints. A unit axis in joint-linear interpolation has
            // second derivative norm at most (|delta A| + |delta B|)^2.
            double currentError = Chord(row);
            double oldRate = (Math.Abs(reference[row + 3] - reference[row + 3 - Stride])
                + Math.Abs(reference[row + 4] - reference[row + 4 - Stride])) * Radians;
            double newRate = (aStep + bStep) * Radians;
            double curvature = (oldRate * oldRate + newRate * newRate) / 8;
            if (Math.Max(previousError, currentError) + curvature > allowedChord + 1e-10) return false;
            previousError = currentError;
            (from, to) = (to, from);
        }
        return true;
    }
}
