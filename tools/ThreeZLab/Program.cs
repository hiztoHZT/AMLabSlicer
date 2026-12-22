using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AMLabSlicer.Core.Printers.ThreeZ;
using ThreeZLab;

CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
var json=new JsonSerializerOptions { WriteIndented=true, Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
try
{
    if (args is ["--self-test"]) { Checks.Run(); return 0; }
    if (args.Length is <2 or >6)
    {
        Console.WriteLine("ThreeZLab --self-test | <points.f64 | AMLab XYZABEF export> <new report directory> [rollDeg=0.5] [maxB=350] [R|P] [sparse|events]");
        return args.Length==0 ? 0 : 1;
    }
    double roll=args.Length>2 ? double.Parse(args[2]) : 0.5;
    double limit=args.Length>3 ? double.Parse(args[3]) : 350;
    var datum=args.Length>4 ? Enum.Parse<ThreeZDatum>(args[4],true) : ThreeZDatum.R;
    var policy=(args.Length>5 ? args[5] : "sparse") switch {
        "sparse"=>ThreeZPolicy.FewTiltWindows, "events"=>ThreeZPolicy.FewTransfers,
        _ => throw new ArgumentException("Choose sparse or events.") };
    string folder=Path.GetFullPath(args[1]);
    if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
        throw new IOException("Use a new or empty output folder.");
    var model=new ThreeZCradle(new(Datum:datum));
    var limits=new ThreeZLimits(BLimit:limit,RollLimit:roll);
    var planner=new ThreeZPathPlanner(model,limits);
    var initial=Input.Read(args[0]);
    Console.WriteLine($"{initial.BoundedTest} | {initial.Kind} | {initial.Samples.Length} rows");
    var source=initial.Samples;
    var plan=planner.Solve(source,policy);
    var metrics=Metrics.Inspect(model,source,plan);
    using var inputFile=File.OpenRead(args[0]);
    var note=new
    {
        OfflineOnly=true, Coordinates="mm, degrees, Z positive bed down. P=Z0, R=Z1, Q=Z2.",
        Restrictions="No swept collision test, acceleration, extrusion, parking or recovery. Never connect gaps. No machine commands.",
        Input=Path.GetFileName(args[0]), SHA256=Convert.ToHexString(SHA256.HashData(inputFile)),
        initial.Kind,initial.OriginalCount,initial.Rewinds,initial.InBeadRewinds,initial.BoundedTest,
        initial.AnchorError,initial.AnchorAxisError, Limits=limits, Datum=datum.ToString(),
        model.Geometry,Policy=policy.ToString(), Metrics=metrics
    };
    Directory.CreateDirectory(folder);
    StreamWriter Output(string name) => new(new FileStream(Path.Combine(folder,name), FileMode.CreateNew),new UTF8Encoding(false));
    using(var fp=Output("summary.json")) fp.WriteLine(JsonSerializer.Serialize(note,json));
    using(var fp=Output("gaps.csv"))
    {
        fp.WriteLine("point_0,source_index_or_line,b_before_deg,b_after_deg,inside_deposition");
        foreach(var gap in plan.Breaks)
            fp.WriteLine($"{gap.Index},{source[gap.Index].SourceIndex},{gap.Before.B:R},{gap.After.B:R},{gap.InBead}");
    }
    using(var fp=Output("windows.csv"))
    {
        fp.WriteLine("first_0,last_0,source_start,source_end,peak_roll_deg,half_turns_removed");
        foreach(var w in plan.Windows)
            fp.WriteLine($"{w.First},{w.Last},{source[w.First].SourceIndex},{source[w.Last].SourceIndex},{w.PeakRoll:R},{w.HalfTurnsRemoved}");
    }
    using(var fp=Output("support.csv"))
    {
        fp.WriteLine("point_0,window_start,roll_deg,z0_minus_z1_mm,z2_minus_z1_mm,q_slide_y_mm,float_slide_x_mm,float_slide_y_mm");
        foreach(var w in plan.Windows)
        for (int i=w.First;i<=w.Last;i++)
        {
            var q=plan.Arrivals[i]; var u=model.Supports(q);
            fp.WriteLine($"{i},{w.First},{u.Roll:R},{q.Z0-q.Z1:R},{q.Z2-q.Z1:R},{u.QSlideY:R},{u.FloatSlideX:R},{u.FloatSlideY:R}");
        }
    }
    Console.WriteLine(JsonSerializer.Serialize(metrics,json));
    return 0;
}
catch(Exception ex)
{
    Console.Error.WriteLine($"Offline evaluation rejected: {ex.Message}");
    return 1;
}
