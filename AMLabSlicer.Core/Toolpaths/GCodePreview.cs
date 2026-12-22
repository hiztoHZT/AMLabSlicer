using System.Globalization;
using System.IO;
using System.Numerics;

namespace AMLabSlicer.Core.Toolpaths;

public readonly record struct ToolpathPose(double X, double Y, double Z, double A, double B)
{
    public Vector3 CommandPosition => new((float)X, (float)Y, (float)Z);

    public static ToolpathPose Interpolate(ToolpathPose from, ToolpathPose to, double t) =>
        new(Mix(from.X, to.X, t), Mix(from.Y, to.Y, t), Mix(from.Z, to.Z, t),
            Mix(from.A, to.A, t), Mix(from.B, to.B, t));

    private static double Mix(double from, double to, double t) => from + (to - from) * t;
}

public enum ToolpathMoveKind { Deposit, Travel, Rewind }

public readonly record struct ToolpathMove(
    ToolpathPose From, ToolpathPose To, ToolpathMoveKind Kind, int SourceLine, int Layer)
{
    public float Extrusion { get; init; }
    public float BeadWidth { get; init; }
    public float BeadHeight { get; init; }
}

public sealed record ToolpathPreview(
    IReadOnlyList<ToolpathMove> Moves, bool HasRotaryAxes, bool HasOtherAxes,
    bool UsesAmlabCradle, bool HasUnexpandedMotion, int UnsupportedCurves, bool IsOfflinePoseFile = false,
    GCodeSource? Source = null, IReadOnlyList<GCodeSourceGroup>? PoseGroups = null, GCodeFileInfo? PoseFileInfo = null,
    float FilamentDiameter = 0)
{
    public IReadOnlyList<GCodeSourceGroup>? Groups => Source?.Groups ?? PoseGroups;
}

public static class GCodePreview
{
    private const string AxisLetters = "XYZAB";
    private const int AllAxes = 0b11111;
    private const int RotaryAxes = 0b11000;
    private const string CradleHeader = "AMLab XYZAB trial";

    public static ToolpathPreview Read(TextReader reader, bool useKlipperModes, CancellationToken token)
    {
        var moves = new List<ToolpathMove>();
        var lines = new List<string>();
        var layerStarts = new List<int>();
        var fileInfo = new GCodeFileInfoReader();
        var joints = new double[AxisLetters.Length];
        var offsets = new double[AxisLetters.Length];
        Span<double> words = stackalloc double[26];
        bool relative = false;
        bool? relativeExtrusion = null;
        bool rewind = false, rotary = false, otherAxes = false, cradle = false, unknown = false;
        bool configuredScript = false;
        double unit = 1, extrusion = 0, feedPerMinute = 0, feedSeconds = 0;
        bool feedModeSupported = true, canEstimateFeed = true;
        int known = AllAxes, layer = -1, sourceLine = 0, curves = 0;
        int previousMarkerLine = 0;
        bool previousMarkerNumbered = false;
        int modalMotion = 1;
        float beadWidth = 0, beadHeight = 0, filamentDiameter = 0;

        while (reader.ReadLine() is { } line)
        {
            if ((++sourceLine & 2047) == 0) token.ThrowIfCancellationRequested();
            lines.Add(line);
            var code = line.AsSpan().Trim();
            int commentStart = code.IndexOf(';');
            if (commentStart >= 0)
            {
                var comment = code[(commentStart + 1)..].Trim();
                fileInfo.Read(comment);
                if (!configuredScript)
                    ReadBeadComment(comment, ref beadWidth, ref beadHeight, ref filamentDiameter);
                if (comment.StartsWith(CradleHeader, StringComparison.OrdinalIgnoreCase))
                    cradle = useKlipperModes = true;
                int declaredLayer = -1;
                bool numberedLayer = comment.StartsWith("LAYER:", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(comment[6..].Trim(), out declaredLayer);
                if (!configuredScript && (numberedLayer ||
                    comment.Equals("LAYER_CHANGE", StringComparison.OrdinalIgnoreCase) ||
                    comment.Equals("CHANGE_LAYER", StringComparison.OrdinalIgnoreCase)))
                {
                    // Some exporters place both a change marker and a numbered marker together.
                    bool startsGroup = previousMarkerLine != sourceLine - 1 ||
                        previousMarkerNumbered == numberedLayer || layerStarts.Count == 0;
                    if (startsGroup) layerStarts.Add(sourceLine);
                    if (numberedLayer) layer = declaredLayer;
                    else if (startsGroup) layer++;
                    previousMarkerLine = sourceLine;
                    previousMarkerNumbered = numberedLayer;
                }
                else if (comment.StartsWith("BEGIN REWIND", StringComparison.OrdinalIgnoreCase))
                    rewind = true;
                else if (comment.StartsWith("END REWIND", StringComparison.OrdinalIgnoreCase))
                    rewind = false;
                else if (comment.StartsWith("BEGIN configured ", StringComparison.OrdinalIgnoreCase))
                {
                    configuredScript = unknown = true;
                    known = rotary ? 0 : RotaryAxes;
                    Array.Clear(offsets);
                }
                else if (comment.StartsWith("END configured ", StringComparison.OrdinalIgnoreCase))
                    configuredScript = false;
                code = code[..commentStart].Trim();
            }
            if (configuredScript || code.IsEmpty) continue;

            var command = ReadCommand(ref code, out double commandNumber);
            if (command == 'N')
                command = ReadCommand(ref code, out commandNumber);
            if (command == '?') continue;
            if (command == 'G')
            {
                switch (commandNumber)
                {
                    case 20: unit = 25.4; continue;
                    case 21: unit = 1; continue;
                    case 90:
                    case 91:
                        relative = commandNumber == 91;
                        if (!useKlipperModes) relativeExtrusion = null;
                        continue;
                    case 28:
                    case 29:
                    case 32:
                        int homeAxes = ReadWords(code, words, out _);
                        bool homeAll = (homeAxes & AxisMask) == 0 || commandNumber != 28;
                        for (int axis = 0; axis < AxisLetters.Length; axis++)
                        {
                            if ((homeAll && (axis < 3 || cradle || rotary)) || Has(homeAxes, AxisLetters[axis]))
                            {
                                known &= ~(1 << axis);
                                offsets[axis] = 0;
                            }
                        }
                        unknown = true;
                        continue;
                    case 0:
                    case 1:
                    case 2:
                    case 3:
                    case 5:
                        modalMotion = (int)commandNumber;
                        break;
                    case 92: break;
                    case 93:
                    case 94:
                    case 95:
                        feedModeSupported = commandNumber == 94;
                        continue;
                    default: continue;
                }
            }
            else if (command == 'M')
            {
                if (commandNumber is 82 or 83) relativeExtrusion = commandNumber == 83;
                continue;
            }
            else if (command == 'T')
                continue;
            else if (command != '\0')
            {
                if (IsNonMotionMacro(code)) continue;
                unknown = true;
                known = cradle || rotary ? 0 : RotaryAxes;
                Array.Clear(offsets);
                continue;
            }

            int present = ReadWords(code, words, out int numeric);
            if (Has(numeric, 'F') && (command != 'G' || commandNumber != 92))
                feedPerMinute = words['F' - 'A'] * unit;
            rotary |= (numeric & (Bit('A') | Bit('B'))) != 0;
            otherAxes |= (numeric & (Bit('C') | Bit('U') | Bit('V') | Bit('W'))) != 0;
            bool reset = command == 'G' && commandNumber == 92;
            if (reset && numeric == 0)
            {
                Array.Copy(joints, offsets, joints.Length);
                extrusion = 0;
                continue;
            }
            var before = Pose(joints);
            bool hadPosition = known == AllAxes;
            for (int axis = 0; axis < AxisLetters.Length; axis++)
            {
                char letter = AxisLetters[axis];
                if (!Has(numeric, letter)) continue;
                double value = words[letter - 'A'] * (axis < 3 ? unit : 1);
                if (reset) offsets[axis] = joints[axis] - value;
                else if (relative) joints[axis] += value;
                else
                {
                    joints[axis] = value + offsets[axis];
                    known |= 1 << axis;
                }
                if (!double.IsFinite(joints[axis]) || Math.Abs(joints[axis]) > 1e8)
                    throw new InvalidDataException($"G-code 第 {sourceLine} 行坐标超出预览范围。");
            }

            double deltaE = 0;
            if (Has(numeric, 'E'))
            {
                double value = words['E' - 'A'] * unit;
                bool relativeE = useKlipperModes
                    ? relative || relativeExtrusion == true
                    : relativeExtrusion ?? relative;
                if (reset) extrusion = value;
                else if (relativeE) { deltaE = value; extrusion += value; }
                else { deltaE = value - extrusion; extrusion = value; }
            }
            if (reset) continue;
            if (modalMotion is 2 or 3 or 5 && (present & (AxisMask | Bit('I') | Bit('J') | Bit('K'))) != 0)
            {
                curves++;
                continue; // Retain the commanded endpoint without drawing an incorrect chord.
            }
            var after = Pose(joints);
            if ((hadPosition && before != after) || deltaE != 0)
            {
                if (!feedModeSupported || feedPerMinute <= 0 || !double.IsFinite(feedPerMinute))
                    canEstimateFeed = false;
                else
                {
                    // AMLab XYZAB G-code programs the controller's numeric XYZAB distance.
                    double dx = after.X - before.X, dy = after.Y - before.Y, dz = after.Z - before.Z;
                    double da = after.A - before.A, db = after.B - before.B;
                    double distance = hadPosition ? Math.Sqrt(dx * dx + dy * dy + dz * dz + da * da + db * db) : 0;
                    feedSeconds += 60 * (distance > 0 ? distance : Math.Abs(deltaE)) / feedPerMinute;
                }
            }
            if (!hadPosition || before == after) continue;
            var kind = rewind ? ToolpathMoveKind.Rewind : deltaE > 0 ? ToolpathMoveKind.Deposit : ToolpathMoveKind.Travel;
            var move = new ToolpathMove(before, after, kind, sourceLine, layer);
            moves.Add(kind == ToolpathMoveKind.Deposit
                ? move with { Extrusion = (float)deltaE, BeadWidth = beadWidth, BeadHeight = beadHeight }
                : move);
        }
        token.ThrowIfCancellationRequested();
        var groups = new List<GCodeSourceGroup>();
        if (lines.Count > 0 && (layerStarts.Count == 0 || layerStarts[0] > 1))
            groups.Add(new(1, layerStarts.Count == 0 ? lines.Count + 1 : layerStarts[0], false));
        for (int index = 0; index < layerStarts.Count; index++)
            groups.Add(new(layerStarts[index],
                index + 1 < layerStarts.Count ? layerStarts[index + 1] : lines.Count + 1, true));
        double? feedEstimate = canEstimateFeed && (!rotary || cradle) && !otherAxes && curves == 0 &&
            feedSeconds is > 0 and < double.PositiveInfinity ? feedSeconds : null;
        return new(moves, rotary || cradle, otherAxes, cradle, unknown, curves,
            Source: new(lines, groups, fileInfo.Create(), feedEstimate), FilamentDiameter: filamentDiameter);
    }

    private static void ReadBeadComment(ReadOnlySpan<char> comment, ref float width, ref float height, ref float diameter)
    {
        int separator = comment.IndexOfAny(':', '=');
        if (separator <= 0) return;
        var key = comment[..separator].Trim();
        var value = comment[(separator + 1)..].Trim();
        if (key.Equals("WIDTH", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("LINE_WIDTH", StringComparison.OrdinalIgnoreCase))
            width = ReadPositive(value, 20);
        else if (key.Equals("HEIGHT", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("LAYER_HEIGHT", StringComparison.OrdinalIgnoreCase))
            height = ReadPositive(value, 10);
        else if (key.Equals("filament_diameter", StringComparison.OrdinalIgnoreCase) && diameter == 0)
        {
            int delimiter = value.IndexOfAny(',', ';');
            diameter = ReadPositive(delimiter < 0 ? value : value[..delimiter].Trim(), 10);
        }

        static float ReadPositive(ReadOnlySpan<char> text, float limit) =>
            float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float number) &&
            number >= .01f && number <= limit ? number : 0;
    }

    public static GCodeInstruction InspectLine(string raw, ToolpathMove? move)
    {
        var code = raw.AsSpan().Trim();
        int comment = code.IndexOf(';');
        if (comment >= 0) code = code[..comment].TrimEnd();
        if (code.IsEmpty || code[0] == '(')
            return new(string.IsNullOrWhiteSpace(raw) ? "空行" : "注释", []);

        char command = ReadCommand(ref code, out double number);
        if (command == 'N') command = ReadCommand(ref code, out number);
        Span<double> values = stackalloc double[26];
        int numeric = 0;
        if (command is 'G' or 'M' or '\0') ReadWords(code, values, out numeric);
        var words = new List<KeyValuePair<string, double>>();
        foreach (char letter in "XYZABCUVWEF")
            if (Has(numeric, letter)) words.Add(new(letter.ToString(), values[letter - 'A']));

        var description = move?.Kind switch
        {
            ToolpathMoveKind.Deposit => "沉积移动",
            ToolpathMoveKind.Travel => "空移",
            ToolpathMoveKind.Rewind => "B 轴回绕",
            _ => (command, number) switch
            {
                ('G', 20 or 21) => "单位设置",
                ('G', 28) => "回零",
                ('G', 90 or 91) or ('M', 82 or 83) => "坐标模式",
                ('G', 92) => "设置当前位置",
                ('G', 2 or 3) => "圆弧指令",
                ('G', 5) => "样条指令",
                ('G', 0 or 1) when Has(numeric, 'E') && (numeric & AxisMask) == 0 => "挤出轴指令",
                ('G', 0 or 1) or ('\0', _) => "移动参数",
                ('!', _) => "固件指令",
                _ => "控制指令"
            }
        };
        return new(description, words);
    }

    private static readonly int AxisMask = Bit('X') | Bit('Y') | Bit('Z') | Bit('A') | Bit('B');
    private static ToolpathPose Pose(double[] joints) => new(joints[0], joints[1], joints[2], joints[3], joints[4]);
    private static int Bit(char letter) => 1 << (letter - 'A');
    private static bool Has(int mask, char letter) => (mask & Bit(letter)) != 0;

    private static bool IsNonMotionMacro(ReadOnlySpan<char> code)
    {
        int end = code.IndexOfAny(' ', '\t');
        var name = end >= 0 ? code[..end] : code;
        return name.StartsWith("EXCLUDE_OBJECT", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("SET_VELOCITY_LIMIT", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("SET_PRESSURE_ADVANCE", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("SET_RETRACTION", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("SET_DISPLAY_TEXT", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("SET_FAN_SPEED", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("RESPOND", StringComparison.OrdinalIgnoreCase);
    }

    private static char ReadCommand(ref ReadOnlySpan<char> code, out double number)
    {
        number = 0;
        code = code.TrimStart();
        if (code.IsEmpty) return '?';
        char first = char.ToUpperInvariant(code[0]);
        if (first is 'G' or 'M' or 'N' or 'T')
        {
            int length = ReadNumber(code[1..].TrimStart(), out number);
            if (length > 0)
            {
                code = code[1..].TrimStart()[length..];
                return first;
            }
        }
        // Klipper named commands carry arguments such as X=... and are never modal moves.
        if (code.Length > 1 && (char.IsAsciiLetter(code[1]) || code[1] == '_')) return '!';
        return first is >= 'A' and <= 'Z' ? '\0' : '?';
    }

    private static int ReadWords(ReadOnlySpan<char> code, Span<double> words, out int numeric)
    {
        int present = 0;
        numeric = 0;
        while (!code.IsEmpty)
        {
            char letter = char.ToUpperInvariant(code[0]);
            code = code[1..];
            if (letter == '*') break;
            if (letter == '(')
            {
                int end = code.IndexOf(')');
                if (end < 0) break;
                code = code[(end + 1)..];
                continue;
            }
            if (letter is < 'A' or > 'Z') continue;
            present |= Bit(letter);
            code = code.TrimStart();
            int length = ReadNumber(code, out double value);
            if (length == 0) continue;
            numeric |= Bit(letter);
            words[letter - 'A'] = value;
            code = code[length..];
        }
        return present;
    }

    private static int ReadNumber(ReadOnlySpan<char> text, out double value)
    {
        int length = !text.IsEmpty && text[0] is '+' or '-' ? 1 : 0;
        while (length < text.Length && char.IsAsciiDigit(text[length])) length++;
        if (length < text.Length && text[length] == '.')
        {
            length++;
            while (length < text.Length && char.IsAsciiDigit(text[length])) length++;
        }
        if (double.TryParse(text[..length], NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            double.IsFinite(value))
            return length;
        return 0;
    }
}
