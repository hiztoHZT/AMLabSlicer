namespace AMLabSlicer.Core.Toolpaths;

// Nominal rectangular bead cross section. Material travel is measured on the workpiece.
public readonly record struct DepositionProfile(double Width, double Height, double FlowPercent)
{
    public double FilamentPerMillimeter(double filamentDiameter)
    {
        if (!double.IsFinite(filamentDiameter) || filamentDiameter <= 0 ||
            !double.IsFinite(Width + Height + FlowPercent) || Width <= 0 || Height <= 0 || FlowPercent <= 0)
            throw new ArgumentException("线宽、层高、流量和耗材直径必须为有限正数。");
        return Width * Height * (FlowPercent / 100) / (Math.PI * filamentDiameter * filamentDiameter / 4);
    }

    public string Comments => FormattableString.Invariant(
        $";WIDTH:{Width:G}\n;HEIGHT:{Height:G}\n;FLOW_PERCENT:{FlowPercent:G}");
}

public sealed class ExtrusionPlan
{
    public DepositionProfile Normal { get; }
    public DepositionProfile Initial { get; }
    private readonly double normalRate, initialRate;

    public ExtrusionPlan(DepositionProfile normal, DepositionProfile initial, double filamentDiameter)
    {
        Normal = normal;
        Initial = initial;
        normalRate = normal.FilamentPerMillimeter(filamentDiameter);
        initialRate = initial.FilamentPerMillimeter(filamentDiameter);
    }

    // Older unnumbered waypoints have no reliable layer identity. Only use the
    // contact plane as a fallback, never the machine's tilted Z coordinate.
    public bool IsInitial(int layer, double workZ) =>
        layer >= 0 ? layer == 0 : workZ <= Initial.Height + 1e-6;

    public double Filament(double distance, bool initial) =>
        distance * (initial ? initialRate : normalRate);
}
