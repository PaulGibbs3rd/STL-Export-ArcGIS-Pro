using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NetTopologySuite.Algorithm;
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
    internal static PrintModel Create(Geometry plate, double thickness, int baseSlot, IReadOnlyList<Relief> reliefs,
        Func<Vertex, double> terrain = null, IReadOnlyList<Geometry> surfaceRegions = null)
    {
        Func<Vertex, double> bottom = _ => 0;
        Func<Vertex, double> ground = terrain == null ? _ => thickness : v => thickness + terrain(v);
        double maxEdge = terrain == null ? double.PositiveInfinity : 6;
        var regions = surfaceRegions ?? new[] { plate };
        var baseCap = Cap.Triangulate(regions, maxEdge);
        var baseMesh = new PrintMesh();
        var parts = new List<PrintPart> { new("Base", baseSlot, baseMesh) };
        var topCovers = UnaryUnionOp.Union(reliefs.Select(p => p.Footprint).ToList());
        var visiblePlate = regions.Select(region => TactilePlan.SnapPolygon(region.Difference(topCovers)));
        var topCap = Cap.Triangulate(visiblePlate, maxEdge);
        var exterior = new PrintMesh();
        foreach (var mesh in new[] { baseMesh, exterior })
        {
            baseCap.AddFaces(mesh, bottom, upward: false);
            baseCap.AddWalls(mesh, bottom, ground);
            topCap.AddFaces(mesh, ground, upward: true);
        }
        foreach (var r in reliefs)
        {
            var cap = Cap.Triangulate(r.Footprint, maxEdge);
            double Top(Vertex v) => ground(v) + r.Height;
            // Reuse the interface triangles for both solids so the filament parts share the same surface.
            cap.AddFaces(baseMesh, ground, upward: true);
            var part = new PrintMesh();
            cap.AddFaces(part, ground, upward: false);
            if (r.Domed)
            {
                part.AddDomes(r.Footprint, ground, r.Height);
                exterior.AddDomes(r.Footprint, ground, r.Height);
            }
            else
            {
                var shoulder = r.Texture == null ? cap : Cap.Triangulate(
                    TactilePlan.SnapPolygon(r.Footprint.Difference(r.Texture.Footprint)), maxEdge);
                var texture = r.Texture == null ? null : Cap.Triangulate(r.Texture.Footprint, maxEdge);
                double TextureTop(Vertex v) => Top(v) + r.Texture.Height;
                foreach (var mesh in new[] { part, exterior })
                {
                    cap.AddWalls(mesh, ground, Top);
                    shoulder.AddFaces(mesh, Top, upward: true);
                    if (texture == null) continue;
                    texture.AddWalls(mesh, Top, TextureTop);
                    texture.AddFaces(mesh, TextureTop, upward: true);
                }
            }
            part.Validate(r.Name);
            parts.Add(new(r.Name, r.Slot, part));
        }
        baseMesh.Validate("base");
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

    internal void AddDomes(Geometry footprints, Func<Vertex, double> ground, double height)
    {
        const int bands = 5;
        foreach (var dot in TactilePlan.Polygons(footprints))
        {
            var coordinates = dot.ExteriorRing.Coordinates;
            var rim = coordinates.Take(coordinates.Length - 1)
                .Select(p => new Vertex(Math.Round(p.X, 3), Math.Round(p.Y, 3), 0)).ToArray();
            if (!Orientation.IsCCW(coordinates)) Array.Reverse(rim);
            var center = dot.Centroid.Coordinate;
            // The bottom ring shares the footprint edge with the plate and the dot's contact cap.
            var previous = rim.Select(p => p with { Z = ground(p) }).ToArray();
            for (int band = 1; band < bands; band++)
            {
                var angle = band * Math.PI / (2 * bands);
                double radius = Math.Cos(angle);
                double lift = height * Math.Sin(angle);
                var ring = rim.Select(p =>
                {
                    var vertex = new Vertex(center.X + (p.X - center.X) * radius,
                        center.Y + (p.Y - center.Y) * radius, 0);
                    return vertex with { Z = ground(vertex) + lift };
                }).ToArray();
                for (int i = 0; i < ring.Length; i++)
                {
                    int next = (i + 1) % ring.Length;
                    AddTriangle(previous[i], previous[next], ring[i]);
                    AddTriangle(previous[next], ring[next], ring[i]);
                }
                previous = ring;
            }
            var apex = new Vertex(center.X, center.Y, 0);
            apex = apex with { Z = ground(apex) + height };
            for (int i = 0; i < previous.Length; i++)
                AddTriangle(previous[i], previous[(i + 1) % previous.Length], apex);
        }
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

    internal static Cap Triangulate(Geometry polygons, double maxEdge) => Triangulate(new[] { polygons }, maxEdge);

    internal static Cap Triangulate(IEnumerable<Geometry> polygons, double maxEdge)
    {
        var cap = new Cap();
        foreach (var region in polygons.SelectMany(TactilePlan.Polygons))
        {
            var triangles = ConstrainedDelaunayTriangulator.Triangulate(region);
            foreach (var triangle in TactilePlan.Polygons(triangles))
            {
                var ring = triangle.ExteriorRing.Coordinates;
                var a = Point(ring[0]); var b = Point(ring[1]); var c = Point(ring[2]);
                var orientation = (b - a).Cross(c - a).Z;
                if (Math.Abs(orientation) < 1e-10) continue;
                if (orientation < 0) (b, c) = (c, b);
                cap.AddFace(a, b, c, maxEdge * maxEdge);
            }
        }
        return cap;
    }

    private void AddFace(Vertex a, Vertex b, Vertex c, double maxEdgeSquared)
    {
        var ab = b - a;
        var bc = c - b;
        var ca = a - c;
        var longest = Math.Max(ab.Dot(ab), Math.Max(bc.Dot(bc), ca.Dot(ca)));
        if (longest > maxEdgeSquared)
        {
            // Bisect the longest edge. The same segment on a neighboring cap is bisected at the same points.
            if (longest == bc.Dot(bc)) (a, b, c) = (b, c, a);
            else if (longest == ca.Dot(ca)) (a, b, c) = (c, a, b);
            var middle = new Vertex((a.X + b.X) / 2, (a.Y + b.Y) / 2, 0);
            AddFace(a, middle, c, maxEdgeSquared);
            AddFace(middle, b, c, maxEdgeSquared);
            return;
        }

        _faces.Add((a, b, c));
        AddBoundaryEdge(a, b);
        AddBoundaryEdge(b, c);
        AddBoundaryEdge(c, a);
    }

    private static Vertex Point(Coordinate c) => new(Math.Round(c.X, 3), Math.Round(c.Y, 3), 0);

    private void AddBoundaryEdge(Vertex a, Vertex b)
    {
        if (!_edgeDirections.Remove((b, a))) _edgeDirections.Add((a, b), 0);
    }

    internal void AddFaces(PrintMesh mesh, Func<Vertex, double> height, bool upward)
    {
        foreach (var (a, b, c) in _faces)
        {
            var liftedA = a with { Z = height(a) };
            var liftedB = b with { Z = height(b) };
            var liftedC = c with { Z = height(c) };
            if (upward) mesh.AddTriangle(liftedA, liftedB, liftedC);
            else mesh.AddTriangle(liftedA, liftedC, liftedB);
        }
    }

    internal void AddWalls(PrintMesh mesh, Func<Vertex, double> lower, Func<Vertex, double> upper)
    {
        foreach (var (a, b) in _edgeDirections.Keys)
        {
            var topA = a with { Z = upper(a) };
            var topB = b with { Z = upper(b) };
            var bottomA = a with { Z = lower(a) };
            var bottomB = b with { Z = lower(b) };
            mesh.AddTriangle(topB, topA, bottomA);
            mesh.AddTriangle(topB, bottomA, bottomB);
        }
    }
}
