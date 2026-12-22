using System.Globalization;
using AMLabSlicer.Core.Printers;
using AMLabSlicer.Core.Toolpaths;

namespace AMLabSlicer.Core.Parameters;

// Shared by gRPC templates, old project imports and saved presets.
public static class AtomProcessParameters
{
    public const string Category = "层与填充";
    public sealed record Field(string Key, string Label, string Group, double Default, double Min,
        double Max, double Step, string Unit, string Help);

    public static readonly Field[] Fields =
    [
        new("atom.layer_height", "层高", "常规", 0.2, 0.005, 5, 0.01, "mm", "普通层名义层高。由 AMLab 换算为原生层高比例。"),
        new("atom.line_width", "线宽", "常规", 0.4, 0.1, 5, 0.01, "mm", "整件排线宽度及普通层挤出宽度。默认取设备喷嘴直径，作者原机导出沿用其原始规则。"),
        new("atom.flow_percent", "流量", "常规", 100, 1, 200, 1, "%", "本机普通层挤出体积百分比。100% 按线宽 × 层高计算。"),
        new("atom.first_layer_height", "首层高度", "首层", 0.2, 0.05, 5, 0.01, "mm", "本机首层挤出厚度及路径最低点高度。整体沿工件 Z 平移，后续层间距不变。"),
        new("atom.first_layer_line_width", "首层线宽", "首层", 0.4, 0.1, 5, 0.01, "mm", "本机首层挤出宽度。Atom 全部层共用普通线宽排线，此项只调首层供料。"),
        new("atom.first_layer_flow_percent", "首层流量", "首层", 100, 1, 200, 1, "%", "本机第 0 层独立流量，直接使用此百分比，不再叠加普通层流量。")
    ];

    public static double Nozzle(PrinterProfile printer) =>
        double.Parse(printer.Extruders[printer.ActiveExtruder].Settings["machine_nozzle_size"], CultureInfo.InvariantCulture);

    public static void Upgrade(Dictionary<string,string> values, double nozzle)
    {
        var culture = CultureInfo.InvariantCulture;
        double Legacy(string key, double fallback, double min, double max)
        {
            if (!values.Remove(key, out var text)) return fallback;
            if (!double.TryParse(text, NumberStyles.Float, culture, out var n) || !double.IsFinite(n) || n < min || n > max)
                throw new ArgumentException($"旧配置 {key} 超出范围。");
            return n;
        }
        var ratio = Legacy("atom.layer_height_ratio", 0.5, 0.05, 1);
        var flow = Legacy("atom.flow_ratio", 1, 0.5, 1.5);
        values.TryAdd("atom.layer_height", (nozzle * ratio).ToString("G15", culture));
        values.TryAdd("atom.line_width", nozzle.ToString("R", culture));
        values.TryAdd("atom.first_layer_line_width", nozzle.ToString("R", culture));
        var firstHeight = Fields.Single(field => field.Key == "atom.first_layer_height");
        values.TryAdd(firstHeight.Key, firstHeight.Default.ToString("R", culture));
        values.TryAdd("atom.flow_percent", (flow * 100).ToString("G15", culture));
        values.TryAdd("atom.first_layer_flow_percent", (flow * 100).ToString("G15", culture));
    }

    public static ExtrusionPlan Plan(IReadOnlyDictionary<string,string> values, double filament)
    {
        double V(string key) => double.Parse(values[key], CultureInfo.InvariantCulture);
        return new(new(V("atom.line_width"), V("atom.layer_height"), V("atom.flow_percent")),
            new(V("atom.first_layer_line_width"), V("atom.first_layer_height"), V("atom.first_layer_flow_percent")), filament);
    }
}
