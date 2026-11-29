using System;
using System.Collections.Generic;
using System.Linq;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.LinearReferencing;
using NetTopologySuite.Geometries.Prepared;

namespace STL_Export_Tool.Tactile;

internal record SurfaceTexture(Geometry Footprint, double Height);

internal static class SurfaceTextures
{
    internal const double Rise = .6;

    internal static SurfaceTexture Build(MarkStyle style, Geometry footprint, IEnumerable<Geometry> centerlines)
    {
        var mask = style.Role switch
        {
            Role.Roads => footprint.Buffer(-Math.Clamp(style.Width * .27, .17, .68), 2),
            Role.Sidewalks => Dots(footprint, centerlines, style.Width),
            Role.Buildings => Ribs(footprint),
            _ => null
        };
        if (mask == null || mask.IsEmpty) return null;

        var clean = TactilePlan.SnapPolygon(mask);
        var printable = TactilePlan.Factory.BuildGeometry(TactilePlan.Polygons(clean)
            .Where(p => p.Area >= .32 && !p.Buffer(-.19).IsEmpty).ToArray());
        return printable.IsEmpty ? null : new(printable, Rise);
    }

    private static Geometry Dots(Geometry footprint, IEnumerable<Geometry> centerlines, double width)
    {
        const double pitch = 3.5;
        const double cellSize = 2.4;
        var radius = Math.Clamp(width * .35, .28, .7);
        var centerArea = PreparedGeometryFactory.Prepare(
            TactilePlan.SnapPolygon(footprint.Buffer(-(radius + .12), 2)));
        var dots = new List<Geometry>();
        // A shared grid prevents overlapping dots where source sidewalk segments meet.
        var used = new Dictionary<(int X, int Y), Coordinate>();
        foreach (var line in centerlines.SelectMany(TactilePlan.Parts).OfType<LineString>())
        {
            var station = new LengthIndexedLine(line);
            var count = (int)(line.Length / pitch);
            var first = (line.Length - count * pitch) / 2;
            for (int i = 0; i <= count; i++)
            {
                var center = station.ExtractPoint(first + i * pitch);
                var point = TactilePlan.Factory.CreatePoint(center);
                if (!centerArea.Covers(point)) continue;
                var x = (int)Math.Floor(center.X / cellSize);
                var y = (int)Math.Floor(center.Y / cellSize);
                bool tooClose = false;
                for (int dy = -2; dy <= 2 && !tooClose; dy++)
                    for (int dx = -2; dx <= 2 && !tooClose; dx++)
                        if (used.TryGetValue((x + dx, y + dy), out var existing))
                            tooClose = existing.Distance(center) < pitch;
                if (tooClose) continue;
                used[(x, y)] = center;
                dots.Add(point.Buffer(radius, 3));
            }
        }
        return TactilePlan.Factory.BuildGeometry(dots);
    }

    private static Geometry Ribs(Geometry footprint)
    {
        const double pitch = 3.8;
        const double halfWidth = .48;
        var interior = TactilePlan.SnapPolygon(footprint.Buffer(-.38, 2));
        if (interior.IsEmpty) return interior;

        var toGrid = AffineTransformation.RotationInstance(-Math.PI / 4);
        var fromGrid = AffineTransformation.RotationInstance(Math.PI / 4);
        var bounds = toGrid.Transform(interior).EnvelopeInternal;
        var bands = new List<Geometry>();
        for (double y = Math.Floor(bounds.MinY / pitch) * pitch; y < bounds.MaxY + halfWidth; y += pitch)
            bands.Add(fromGrid.Transform(TactilePlan.Rect(bounds.MinX - 1, y - halfWidth,
                bounds.MaxX + 1, y + halfWidth)));
        return interior.Intersection(TactilePlan.SnapPolygon(TactilePlan.Factory.BuildGeometry(bands)));
    }
}
