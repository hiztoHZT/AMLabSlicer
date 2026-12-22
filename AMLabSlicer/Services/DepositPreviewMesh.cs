using System.Numerics;
using HelixToolkit;
using HelixToolkit.SharpDX;

namespace AMLabSlicer.Services;

internal sealed record DepositPreviewMesh(MeshGeometry3D Geometry, int[] IndexEnds)
{
    public MeshGeometry3D Slice(int start, int end)
    {
        var source = Geometry.Indices!;
        if (start == 0 && end == source.Count) return Geometry;

        var indices = new IntCollection(end - start);
        for (int i = start; i < end; i++) indices.Add(source[i]);
        return new MeshGeometry3D { Positions = Geometry.Positions, Normals = Geometry.Normals, Indices = indices };
    }
}

internal sealed class DepositMeshBuilder
{
    private const int Sides = 8;
    private static readonly Vector2[] Profile = Enumerable.Range(0, Sides).Select(index =>
    {
        float angle = index * MathF.Tau / Sides;
        return new Vector2(MathF.Cos(angle), MathF.Sin(angle));
    }).ToArray();

    private readonly Vector3Collection _positions = new();
    private readonly Vector3Collection _normals = new();
    private readonly IntCollection _indices = new();
    private int _lastRing = -1;
    private Vector3 _lastPoint, _lastTangent;
    private Vector2 _lastSection;

    public int IndexCount => _indices.Count;

    public void AddSegment((Vector3 Position, Vector3 Axis) from, (Vector3 Position, Vector3 Axis) to, Vector2 section)
    {
        var delta = to.Position - from.Position;
        if (delta.LengthSquared() <= 1e-12f) return;
        var tangent = Vector3.Normalize(delta);
        int start;
        if (_lastRing >= 0 && Vector3.DistanceSquared(_lastPoint, from.Position) < 1e-10f &&
            Vector3.Dot(_lastTangent, tangent) > -.5f)
        {
            start = _lastRing;
            WriteRing(start, from, Vector3.Normalize(_lastTangent + tangent), (_lastSection + section) / 2);
        }
        else
        {
            FinishStroke();
            start = AddRing(from, tangent, section);
            AddCap(start, reverse: true);
        }

        int end = AddRing(to, tangent, section);
        for (int i = 0; i < Sides; i++)
        {
            int next = (i + 1) % Sides;
            AddTriangle(start + i, start + next, end + i);
            AddTriangle(start + next, end + next, end + i);
        }
        _lastRing = end;
        _lastPoint = to.Position;
        _lastTangent = tangent;
        _lastSection = section;
    }

    public void FinishStroke()
    {
        if (_lastRing < 0) return;
        AddCap(_lastRing, reverse: false);
        _lastRing = -1;
    }

    public DepositPreviewMesh? ToMesh(int[] indexEnds) => _indices.Count == 0 ? null :
        new(new MeshGeometry3D { Positions = _positions, Indices = _indices, Normals = _normals }, indexEnds);

    private int AddRing((Vector3 Position, Vector3 Axis) pose, Vector3 tangent, Vector2 section)
    {
        int start = _positions.Count;
        for (int i = 0; i < Sides; i++)
        {
            _positions.Add(Vector3.Zero);
            _normals.Add(Vector3.Zero);
        }
        WriteRing(start, pose, tangent, section);
        return start;
    }

    private void WriteRing(int start, (Vector3 Position, Vector3 Axis) pose, Vector3 tangent, Vector2 section)
    {
        var axis = pose.Axis;
        var side = Vector3.Cross(axis, tangent);
        if (side.LengthSquared() < 1e-8f)
        {
            var reference = Math.Abs(tangent.Z) > .8f ? Vector3.UnitY : Vector3.UnitZ;
            side = Vector3.Cross(reference, tangent);
        }
        side = Vector3.Normalize(side);
        var up = Vector3.Cross(tangent, side);
        var center = pose.Position - up * (section.Y / 2);
        for (int i = 0; i < Sides; i++)
        {
            var (x, y) = (Profile[i].X, Profile[i].Y);
            _positions[start + i] = center + side * (x * section.X / 2) + up * (y * section.Y / 2);
            _normals[start + i] = Vector3.Normalize(side * (x / section.X) + up * (y / section.Y));
        }
    }

    private void AddCap(int start, bool reverse)
    {
        for (int i = 1; i < Sides - 1; i++)
        {
            if (reverse) AddTriangle(start, start + i + 1, start + i);
            else AddTriangle(start, start + i, start + i + 1);
        }
    }

    private void AddTriangle(int a, int b, int c)
    {
        _indices.Add(a);
        _indices.Add(b);
        _indices.Add(c);
    }
}
