using AMLabSlicer.Core.Printers;
using AMLabSlicer.Core.Printers.ThreeZ;
using System.Globalization;
using System.Text.Json;

namespace ThreeZLab;

internal sealed record Input(ThreeZSample[] Samples, string Kind, int OriginalCount, int Rewinds,
    int InBeadRewinds, string BoundedTest, double AnchorError, double AnchorAxisError)
{
    private static double Number(ReadOnlySpan<char> s) =>
        double.TryParse(s,NumberStyles.Float,CultureInfo.InvariantCulture,out double x) && double.IsFinite(x)
            ? x : throw new InvalidDataException("Expected a finite number.");

    public static Input Read(string name)
    {
        if (Path.GetExtension(name).Equals(".f64",StringComparison.OrdinalIgnoreCase)) return Diagnostic(name);
        var body=new List<ThreeZSample>();
        var sampler=new CradleRelativeKinematics.Sampler();
        bool amlab=false, absolute=false, relativeE=false;
        int events=0, wraps=0, inside=0, lineNumber=0;
        double last=0, turn=0;
        foreach (var line in File.ReadLines(name))
        {
            lineNumber++;
            if (line.StartsWith(";AMLAB_ALGORITHM:",StringComparison.Ordinal)) amlab=true;
            if (line.StartsWith("; BEGIN REWIND",StringComparison.Ordinal)) events++;
            var command=line.Split(' ',2)[0];
            if (command is "G90" or "G91") absolute=command=="G90";
            if (command is "M82" or "M83") relativeE=command=="M83";
            if (!line.StartsWith("G1 X",StringComparison.Ordinal) || !line.Contains(" B",StringComparison.Ordinal)) continue;
            var words=line.Split(' ',StringSplitOptions.RemoveEmptyEntries);
            if (!amlab || !absolute || !relativeE || new string(words.Skip(1).Select(w=>w[0]).ToArray())!="XYZABEF")
                throw new InvalidDataException($"Row {lineNumber}: expected an AMLab G90/M83 XYZABEF body.");
            double Read(int i) => Number(words[i].AsSpan(1));
            double b=Read(5);
            bool extruding=Read(6)>0 && body.Count>0;
            if (body.Count>0 && Math.Abs(b-last)>180)
            {
                if (extruding && body[^1].Depositing) inside++;
                turn+=360*Math.Round((last-b)/360);
                wraps++;
            }
            var task=sampler.Forward(Read(1),Read(2),Read(3),Read(4),b);
            body.Add(new(task.Position,task.Axis,b+turn,extruding,lineNumber));
            last=b;
        }
        if (body.Count<2 || events!=wraps)
            throw new InvalidDataException($"Not a supported AMLab export. {body.Count} body points, {events} marked rewinds, {wraps} jumps.");
        return new(body.ToArray(),"AMLab XYZABEF body",body.Count,events,inside,"export",0,0);
    }

    private static Input Diagnostic(string name)
    {
        string config=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(name))!,"request.json");
        using var document=JsonDocument.Parse(File.ReadAllText(config));
        var root=document.RootElement;
        int n=root.GetProperty("count").GetInt32();
        if (!BitConverter.IsLittleEndian || n is <2 or >1_000_000 || new FileInfo(name).Length!=n*56L)
            throw new InvalidDataException("Bad .f64 diagnostic length.");
        double layer=root.GetProperty("firstLayer").GetDouble();
        var bounds=root.GetProperty("bounds").EnumerateArray().Select(e=>e.GetDouble()).ToArray();
        var tolerances=root.GetProperty("tolerances").EnumerateArray().Select(e=>e.GetDouble()).ToArray();
        if (bounds.Length!=10 || tolerances.Length!=4 || !double.IsFinite(layer) ||
            bounds.Any(x=>!double.IsFinite(x)) || tolerances.Any(x=>!(x>0 && double.IsFinite(x))))
            throw new InvalidDataException("Invalid request.");
        var points=new double[7*n];
        Buffer.BlockCopy(File.ReadAllBytes(name),0,points,0,n*56);
        double min=double.PositiveInfinity;
        for (int i=0;i<points.Length;i+=7)
        {
            if (points[i+6] is not (0 or 1)) throw new InvalidDataException("Invalid deposition flag.");
            min=Math.Min(min,points[i+2]);
        }
        if (!points.All(double.IsFinite)) throw new InvalidDataException("Non-finite point.");
        string old="bounded OK";
        try { NativePosePlanner.Refine(points,bounds,layer,tolerances); }
        catch (ArgumentException e) { old=e.Message; }
        // Model AMLab's lifted planning step locally. The original physical limits are
        // not modified. The second graph must still limit every B coordinate independently.
        bounds[8]=-360.0*n;
        bounds[9]= 360.0*n;
        var src=NativePosePlanner.Refine(points,bounds,layer,tolerances,out int[] ids);
        var sampler=new CradleRelativeKinematics.Sampler();
        var rows=new ThreeZSample[ids.Length];
        double err=0, axisErr=0;
        int count=0;
        for (int i=0;i<ids.Length;i++)
        {
            int j=i*7, k=ids[i]*7;
            var (p,axis)=sampler.Forward(src[j],src[j+1],src[j+2],src[j+3],src[j+4]);
            rows[i]=new(p,axis,src[j+4],i>0 && src[j+6]>0,ids[i]);
            if (i+1<ids.Length && ids[i+1]==ids[i]) continue;
            if (ids[i]!=count++) throw new InvalidDataException("Invalid refinement index map.");
            err=Math.Max(err,Metrics.Dist(p,new(points[k],points[k+1],points[k+2]-min+layer)));
            axisErr=Math.Max(axisErr,Metrics.Angle(axis,new(points[k+3],points[k+4],points[k+5])));
        }
        if (count!=n || err>1e-6 || axisErr>tolerances[1]+1e-7)
            throw new InvalidOperationException("Refined task does not match source anchors.");
        return new(rows,"AMLab diagnostic / native indexed refinement",n,0,0,old,err,axisErr);
    }
}
