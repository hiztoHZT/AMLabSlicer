using System.Text.Json;

namespace AMLabSlicer.Core.Toolpaths;

public static class XyzabPosePreview
{
    public static ToolpathPreview Read(Stream input, CancellationToken token)
    {
        using var json = JsonDocument.Parse(input);
        var root = json.RootElement;
        var moves = new List<ToolpathMove>();
        var groups = new List<GCodeSourceGroup>();
        int groupStart = 1, groupLayer = -1;
        int poseIndex = 0;

        void AddSection(JsonElement poses)
        {
            ToolpathPose? previous = null;
            foreach (var value in poses.EnumerateArray())
            {
                if ((++poseIndex & 2047) == 0) token.ThrowIfCancellationRequested();
                var pose = new ToolpathPose(
                    Coordinate(value, "X"), Coordinate(value, "Y"), Coordinate(value, "Z"),
                    Coordinate(value, "A"), Coordinate(value, "B"));
                if (previous is { } from && from != pose)
                {
                    int layer = value.TryGetProperty("Layer", out var id) ? id.GetInt32() : -1;
                    if (layer != groupLayer)
                    {
                        if (groupStart <= moves.Count) groups.Add(new(groupStart, moves.Count + 1, groupLayer >= 0));
                        groupStart = moves.Count + 1;
                        groupLayer = layer;
                    }
                    moves.Add(new(from, pose,
                        value.GetProperty("Deposit").GetBoolean() ? ToolpathMoveKind.Deposit : ToolpathMoveKind.Travel,
                        poseIndex, layer));
                }
                previous = pose;
            }
        }

        switch (root.GetProperty("schema").GetString())
        {
            case "amlab.xyzab.pose-preview.v1":
                AddSection(root.GetProperty("poses"));
                break;
            case "amlab.xyzab.segmented-pose-preview.v2":
                // Adjacent sections have equivalent poses. The file does not contain clearance moves.
                foreach (var section in root.GetProperty("sections").EnumerateArray())
                    AddSection(section.GetProperty("poses"));
                break;
            default:
                throw new InvalidDataException("不支持的 XYZAB 位姿文件格式。");
        }
        token.ThrowIfCancellationRequested();
        if (groups.Count > 0 || groupLayer >= 0)
            groups.Add(new(groupStart, moves.Count + 1, groupLayer >= 0));
        var info = root.TryGetProperty("fileInfo", out var metadata) ? metadata.Deserialize<GCodeFileInfo>() : null;
        return new(moves, true, false, true, false, 0, IsOfflinePoseFile: true,
            PoseGroups: groupLayer >= 0 && groups.Skip(1).All(group => group.IsLayer) ? groups : null, PoseFileInfo: info);
    }

    private static double Coordinate(JsonElement pose, string axis)
    {
        double value = pose.GetProperty(axis).GetDouble();
        if (!double.IsFinite(value) || Math.Abs(value) > 1e8)
            throw new InvalidDataException($"XYZAB 位姿的 {axis} 坐标超出预览范围。");
        return value;
    }
}
