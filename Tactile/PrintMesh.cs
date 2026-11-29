using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Union;
using NetTopologySuite.Triangulate.Polygon;

namespace STL_Export_Tool.Tactile;

internal readonly record struct Vertex(double X, double Y, double Z)
{
    public static Vertex operator -(Vertex a, Vertex b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    internal Vertex Cross(Vertex b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
    internal double Dot(Vertex b) => X * b.X + Y * b.Y + Z * b.Z;
}
internal readonly record struct Triangle(int A, int B, int C);
internal record PrintPart(string Name, int Slot, PrintMesh Mesh);
internal record PrintModel(PrintPart[] Parts, PrintMesh Exterior)
{
    internal static PrintModel Create(Geometry plate, double thickness, int baseSlot, IReadOnlyList<Relief> reliefs)
    {
        var baseCap = Cap.Triangulate(plate);
        var parts = new List<PrintPart> { new("Base", baseSlot, baseCap.Solid(0, thickness)) };
        var topCovers = reliefs.Select(p => p.Footprint).ToList();
        var visiblePlate = TactilePlan.SnapPolygon(plate.Difference(UnaryUnionOp.Union(topCovers)));
        var topCap = Cap.Triangulate(visiblePlate);
        var exterior = new PrintMesh();
        baseCap.AddFaces(exterior, 0, upward: false);
        baseCap.AddWalls(exterior, 0, thickness);
        topCap.AddFaces(exterior, thickness, upward: true);
        foreach (var r in reliefs)
        {
            var cap = Cap.Triangulate(r.Footprint);
            var top = thickness + r.Height;
            parts.Add(new(r.Name, r.Slot, cap.Solid(thickness, top, r.Name)));
            cap.AddFaces(exterior, top, upward: true);
            cap.AddWalls(exterior, thickness, top);
        }
        exterior.Validate("unified STL");
        return new(parts.ToArray(), exterior);
    }
}

internal sealed class PrintMesh
{
    private readonly Dictionary<Vertex, int> _indices = new();
    internal List<Vertex> Vertices { get; } = new();
    internal List<Triangle> Triangles { get; } = new();

    private int AddVertex(Vertex v)
    {
        if (_indices.TryGetValue(v, out var index)) return index;
        index = Vertices.Count;
        _indices.Add(v, index);
        Vertices.Add(v);
        return index;
    }

    internal void AddTriangle(Vertex a, Vertex b, Vertex c)
    {
        var normal = (b - a).Cross(c - a);
        if (normal.Dot(normal) < 1e-16) return;
        Triangles.Add(new(AddVertex(a), AddVertex(b), AddVertex(c)));
    }

    internal void Validate(string name)
    {
        var edges = new Dictionary<(int, int), (int Count, int Direction)>();
        void AddEdge(int a, int b)
        {
            var key = a < b ? (a, b) : (b, a);
            var edge = edges.GetValueOrDefault(key);
            edges[key] = (edge.Count + 1, edge.Direction + (a < b ? 1 : -1));
        }
        double volume = 0;
        foreach (var t in Triangles)
        {
            AddEdge(t.A, t.B);
            AddEdge(t.B, t.C);
            AddEdge(t.C, t.A);
            volume += Vertices[t.A].Dot(Vertices[t.B].Cross(Vertices[t.C])) / 6;
        }
        var bad = edges.Count(e => e.Value.Count != 2 || e.Value.Direction != 0);
        if (Triangles.Count == 0 || Triangles.Count > 500000 || bad != 0 || !(volume > 0))
            throw new InvalidOperationException($"The {name} mesh failed validation ({bad} open or misoriented edges). Change the extent or simplify the features.");
    }

    internal void WriteStl(string file)
    {
        using var stream = File.Create(file);
        using var writer = new BinaryWriter(stream);
        writer.Write(new byte[80]);
        writer.Write((uint)Triangles.Count);
        foreach (var t in Triangles)
        {
            var a = Vertices[t.A]; var b = Vertices[t.B]; var c = Vertices[t.C];
            var n = (b - a).Cross(c - a);
            var length = Math.Sqrt(n.Dot(n));
            WriteVertex(new(n.X / length, n.Y / length, n.Z / length));
            WriteVertex(a);
            WriteVertex(b);
            WriteVertex(c);
            writer.Write((ushort)0);
        }

        void WriteVertex(Vertex v)
        {
            writer.Write((float)v.X); writer.Write((float)v.Y); writer.Write((float)v.Z);
        }
    }
}

internal sealed class Cap
{
    private readonly List<(Vertex A, Vertex B, Vertex C)> _faces = new();
    private readonly Dictionary<(Vertex A, Vertex B), byte> _edgeDirections = new();

    internal static Cap Triangulate(Geometry polygons)
    {
        var cap = new Cap();
        foreach (var region in TactilePlan.Polygons(polygons))
        {
            var triangles = ConstrainedDelaunayTriangulator.Triangulate(region);
            foreach (var triangle in TactilePlan.Polygons(triangles))
            {
                var ring = triangle.ExteriorRing.Coordinates;
                var a = Point(ring[0]); var b = Point(ring[1]); var c = Point(ring[2]);
                var orientation = (b - a).Cross(c - a).Z;
                if (Math.Abs(orientation) < 1e-10) continue;
                if (orientation < 0) (b, c) = (c, b);
                cap._faces.Add((a, b, c));
                cap.AddBoundaryEdge(a, b);
                cap.AddBoundaryEdge(b, c);
                cap.AddBoundaryEdge(c, a);
            }
        }
        return cap;
    }

    private static Vertex Point(Coordinate c) => new(Math.Round(c.X, 3), Math.Round(c.Y, 3), 0);

    private void AddBoundaryEdge(Vertex a, Vertex b)
    {
        if (!_edgeDirections.Remove((b, a))) _edgeDirections.Add((a, b), 0);
    }

    internal PrintMesh Solid(double lower, double upper, string name = "base")
    {
        var mesh = new PrintMesh();
        AddFaces(mesh, lower, upward: false);
        AddFaces(mesh, upper, upward: true);
        AddWalls(mesh, lower, upper);
        mesh.Validate(name);
        return mesh;
    }

    internal void AddFaces(PrintMesh mesh, double z, bool upward)
    {
        foreach (var (a, b, c) in _faces)
        {
            if (upward) mesh.AddTriangle(a with { Z = z }, b with { Z = z }, c with { Z = z });
            else mesh.AddTriangle(a with { Z = z }, c with { Z = z }, b with { Z = z });
        }
    }

    internal void AddWalls(PrintMesh mesh, double lower, double upper)
    {
        foreach (var (a, b) in _edgeDirections.Keys)
        {
            mesh.AddTriangle(b with { Z = upper }, a with { Z = upper }, a with { Z = lower });
            mesh.AddTriangle(b with { Z = upper }, a with { Z = lower }, b with { Z = lower });
        }
    }
}
