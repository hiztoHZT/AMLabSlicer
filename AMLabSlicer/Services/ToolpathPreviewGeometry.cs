using System.Numerics;
using AMLabSlicer.Core.Printers;
using AMLabSlicer.Core.Toolpaths;
using AMLabSlicer.Grpc;
using HelixToolkit.SharpDX;

namespace AMLabSlicer.Services;

internal sealed record PreviewPlatform(float Width, float Depth, bool Centered, bool Elliptic)
{
    public static PreviewPlatform? From(PrinterConfiguration? printer)
    {
        if (printer is null) return null;
        var machine = printer.MachineParameters;
        float width = ReadSize(machine.GetValueOrDefault("machine_width"));
        float depth = ReadSize(machine.GetValueOrDefault("machine_depth"));
        return width > 0 && depth > 0
            ? new(width, depth, machine.GetValueOrDefault("machine_center_is_zero")?.BoolValue == true,
                  machine.GetValueOrDefault("machine_shape")?.StringValue == "elliptic")
            : null;
    }

    internal static float ReadSize(ParameterValue? value) => value?.ValueCase switch
    {
        ParameterValue.ValueOneofCase.DoubleValue => (float)value.DoubleValue,
        ParameterValue.ValueOneofCase.IntValue => value.IntValue,
        _ => 0
    };
}

internal sealed record PreviewBatch(int Start, int End, DepositPreviewMesh? Deposit, LineGeometry3D? Travel,
    LineGeometry3D? Rewind, int GroupIndex = 0);
internal readonly record struct PreviewBounds(Vector3 Minimum, Vector3 Maximum)
{
    public PreviewBounds Union(PreviewBounds other) =>
        new(Vector3.Min(Minimum, other.Minimum), Vector3.Max(Maximum, other.Maximum));
}

internal sealed record PreviewScene(ToolpathPreview Path, bool Workpiece, double AngleStep,
    IReadOnlyList<PreviewBatch> Batches, LineGeometry3D? Platform,
    PreviewBounds? Deposit, PreviewBounds? Travel, PreviewBounds? Rewind)
{
    public PreviewBounds FitBounds(bool showTravel, bool showRewind)
    {
        var bounds = Deposit;
        if (showTravel && Travel is { } travel) bounds = bounds?.Union(travel) ?? travel;
        if (showRewind && Rewind is { } rewind) bounds = bounds?.Union(rewind) ?? rewind;
        return bounds ?? Travel ?? Rewind ?? new PreviewBounds(Vector3.Zero, Vector3.One);
    }
}

internal static class ToolpathPreviewGeometry
{
    public const int MovesPerBatch = 2048;

    public static PreviewScene Build(ToolpathPreview path, bool workpiece, PrinterConfiguration? printer,
        bool showConfiguredPlatform, CancellationToken token)
    {
        var maxAngle = printer?.KinematicsParameters.GetValueOrDefault("maximum_angular_step");
        double angleStep = maxAngle?.ValueCase == ParameterValue.ValueOneofCase.DoubleValue
            ? Math.Clamp(maxAngle.DoubleValue, 0.25, 2)
            : 1;
        if (!double.IsFinite(angleStep)) angleStep = 1;
        var bead = BeadSizing.From(path, printer);
        var batches = new List<PreviewBatch>();
        var deposit = new Bounds();
        var travel = new Bounds();
        var rewind = new Bounds();
        int start = 0;
        int groupCount = path.Groups?.Count ?? 1;
        for (int group = 0; group < groupCount; group++)
        {
            int groupEnd = path.Groups?[group].EndLine ?? int.MaxValue;
            bool InGroup(int index) => path.IsOfflinePoseFile ? index + 1 < groupEnd : path.Moves[index].SourceLine < groupEnd;
            while (start < path.Moves.Count && InGroup(start))
            {
                int end = start;
                while (end < path.Moves.Count && end - start < MovesPerBatch && InGroup(end))
                    end++;
                var batch = TryBuildBatch(path, workpiece, angleStep, start, end, token, bead)
                    ?? throw new OperationCanceledException(token);
                batches.Add(batch with { GroupIndex = group });
                deposit.Include(batch.Deposit?.Geometry);
                travel.Include(batch.Travel);
                rewind.Include(batch.Rewind);
                start = end;
            }
        }
        return new(path, workpiece, angleStep, batches,
            showConfiguredPlatform ? BuildPlatform(PreviewPlatform.From(printer)) : null,
            deposit.Value, travel.Value, rewind.Value);
    }

    public static PreviewBatch? TryBuildBatch(ToolpathPreview path, bool workpiece, double angleStep, int start, int end,
        CancellationToken token, BeadSizing? bead = null)
    {
        var deposit = bead is null ? null : new DepositMeshBuilder();
        int[] indexEnds = deposit is null ? [] : new int[end - start + 1];
        (Vector3 Position, Vector3 Axis)[]? samples = null;
        var travel = new LineBuilder();
        var rewind = new LineBuilder();
        var sampler = workpiece ? new CradleRelativeKinematics.Sampler() : null;
        for (int index = start; index < end; index++)
        {
            if ((index & 63) == 0 && token.IsCancellationRequested) return null;
            var move = path.Moves[index];
            if (move.Kind != ToolpathMoveKind.Deposit || deposit is not null)
            {
                double angularTravel = Math.Abs(move.To.A - move.From.A) + Math.Abs(move.To.B - move.From.B);
                int steps = workpiece ? (int)Math.Clamp(Math.Ceiling(angularTravel / angleStep), 1, 2048) : 1;
                if (move.Kind == ToolpathMoveKind.Deposit)
                {
                    if (samples is null || samples.Length <= steps) samples = new (Vector3, Vector3)[steps + 1];
                    samples[0] = Project(move.From, sampler);
                    float length = 0;
                    for (int step = 1; step <= steps; step++)
                    {
                        samples[step] = Project(PoseAt(move, step, steps), sampler);
                        length += Vector3.Distance(samples[step - 1].Position, samples[step].Position);
                    }
                    var section = bead!.Section(move, length);
                    for (int step = 1; step <= steps; step++) deposit!.AddSegment(samples[step - 1], samples[step], section);
                    if (index + 1 == end || path.Moves[index + 1].Kind != ToolpathMoveKind.Deposit)
                        deposit!.FinishStroke();
                }
                else
                {
                    var lines = move.Kind == ToolpathMoveKind.Rewind ? rewind : travel;
                    var previous = Project(move.From, sampler).Position;
                    for (int step = 1; step <= steps; step++)
                    {
                        var point = Project(PoseAt(move, step, steps), sampler).Position;
                        if (point != previous) lines.AddLine(previous, point);
                        previous = point;
                    }
                }
            }
            if (deposit is not null) indexEnds[index - start + 1] = deposit.IndexCount;
        }
        return token.IsCancellationRequested ? null :
            new(start, end, deposit?.ToMesh(indexEnds), ToGeometry(travel), ToGeometry(rewind));
    }

    private static ToolpathPose PoseAt(ToolpathMove move, int step, int steps) =>
        step == steps ? move.To : ToolpathPose.Interpolate(move.From, move.To, (double)step / steps);

    internal sealed class BeadSizing(float nozzle, float filamentArea, Dictionary<int, float> layerHeights)
    {
        public static BeadSizing From(ToolpathPreview path, PrinterConfiguration? printer)
        {
            var extruder = printer?.Extruders.ElementAtOrDefault(printer.ActiveExtruder)?.Parameters;
            float nozzle = PreviewPlatform.ReadSize(extruder?.GetValueOrDefault("machine_nozzle_size"));
            if (!float.IsFinite(nozzle) || nozzle is < .05f or > 10) nozzle = .4f;
            float diameter = path.FilamentDiameter > 0
                ? path.FilamentDiameter
                : PreviewPlatform.ReadSize(extruder?.GetValueOrDefault("material_diameter"));
            if (!float.IsFinite(diameter) || diameter is < .1f or > 10) diameter = 1.75f;

            var heights = new Dictionary<int, float>();
            if (!path.HasRotaryAxes && !path.HasOtherAxes)
            {
                double previousZ = 0;
                int lastLayer = -1;
                foreach (var move in path.Moves)
                {
                    if (move.Kind != ToolpathMoveKind.Deposit || move.Layer < 0 || move.Layer == lastLayer) continue;
                    double step = move.To.Z - previousZ;
                    if (step >= .02 && step <= nozzle) heights.TryAdd(move.Layer, (float)step);
                    lastLayer = move.Layer;
                    previousZ = move.To.Z;
                }
            }
            return new BeadSizing(nozzle, MathF.PI * diameter * diameter / 4, heights);
        }

        public Vector2 Section(ToolpathMove move, float length)
        {
            float height = move.BeadHeight > 0 ? move.BeadHeight : layerHeights.GetValueOrDefault(move.Layer, nozzle / 2);
            float width = move.BeadWidth;
            if (width <= 0)
            {
                // Convert filament length and path length into the width of a rounded bead.
                width = move.Extrusion > 0 && float.IsFinite(move.Extrusion) && length > .0001f
                    ? move.Extrusion * filamentArea / (length * height) + height * (1 - MathF.PI / 4)
                    : nozzle * 1.1f;
                width = Math.Clamp(width, Math.Max(nozzle * .25f, height * .35f), Math.Max(nozzle * 4, height * 4));
            }
            return new Vector2(width, height);
        }
    }

    public static (Vector3 Position, Vector3 Axis) Project(ToolpathPose pose, CradleRelativeKinematics.Sampler? sampler)
    {
        if (sampler is null) return (pose.CommandPosition, Vector3.UnitZ);
        var (p, axis) = sampler.Forward(pose.X, pose.Y, pose.Z, pose.A, pose.B);
        return (new((float)p.X, (float)p.Y, (float)p.Z), new((float)axis.X, (float)axis.Y, (float)axis.Z));
    }

    private static LineGeometry3D? ToGeometry(LineBuilder builder)
    {
        var geometry = builder.ToLineGeometry3D();
        return geometry.Positions is { Count: > 0 } ? geometry : null;
    }

    private static LineGeometry3D? BuildPlatform(PreviewPlatform? platform)
    {
        if (platform is null) return null;
        float x = platform.Width / 2, y = platform.Depth / 2;
        var center = platform.Centered ? Vector3.Zero : new Vector3(x, y, 0);
        var builder = new LineBuilder();
        var outline = platform.Elliptic
            ? Enumerable.Range(0, 96).Select(i => new Vector3(x * MathF.Cos(i * MathF.Tau / 96),
                y * MathF.Sin(i * MathF.Tau / 96), 0)).ToArray()
            : [new(-x, -y, 0), new(x, -y, 0), new(x, y, 0), new(-x, y, 0)];
        for (int i = 0; i < outline.Length; i++)
            builder.AddLine(center + outline[i], center + outline[(i + 1) % outline.Length]);
        float spacing = Math.Max(10, MathF.Ceiling(Math.Max(platform.Width, platform.Depth) / 60));
        for (float offset = -x + spacing; offset < x; offset += spacing)
        {
            float half = platform.Elliptic ? y * MathF.Sqrt(1 - MathF.Pow(offset / x, 2)) : y;
            builder.AddLine(center + new Vector3(offset, -half, 0), center + new Vector3(offset, half, 0));
        }
        for (float offset = -y + spacing; offset < y; offset += spacing)
        {
            float half = platform.Elliptic ? x * MathF.Sqrt(1 - MathF.Pow(offset / y, 2)) : x;
            builder.AddLine(center + new Vector3(-half, offset, 0), center + new Vector3(half, offset, 0));
        }
        return builder.ToLineGeometry3D();
    }

    private sealed class Bounds
    {
        public PreviewBounds? Value { get; private set; }

        public void Include(Geometry3D? geometry)
        {
            if (geometry?.Positions is not { } positions) return;
            var local = Value;
            foreach (var point in positions)
            {
                var endpoint = new PreviewBounds(point, point);
                local = local?.Union(endpoint) ?? endpoint;
            }
            Value = local;
        }
    }
}
