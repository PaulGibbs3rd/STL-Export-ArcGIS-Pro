using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NetTopologySuite;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.IO;
using NetTopologySuite.Operation.Buffer;
using NetTopologySuite.Operation.Union;
using NetTopologySuite.Precision;
using NetTopologySuite.Simplify;

namespace STL_Export_Tool.Tactile;

internal enum Role { Base, Roads, Sidewalks, Buildings, Crossings }
internal enum PlateShape { Hexagon, Rectangle }
internal record SourceFeature(string Id, string Name, Role Role, string Wkt);
internal record SourceMap(string Title, string Credits, double XMin, double YMin,
    double XMax, double YMax, SourceFeature[] Features);
internal record MarkStyle(Role Role, double Width, double Relief, int Slot);
internal record FeatureEdit(bool Omitted = false, double OffsetX = 0, double OffsetY = 0, double Trim = 0);
internal record PlateDesign(PlateShape Shape, double Width, double Height, double Thickness,
    double Margin, double Clearance, string[] Swatches, MarkStyle[] Styles)
{
    internal static PlateDesign Default => new(PlateShape.Hexagon, 180, 150, 2.4, 4, 2.4,
        new[] { "#F7F3E8", "#262936", "#185C9F", "#AF4B16" },
        new[] { new MarkStyle(Role.Base, 0, 0, 1), new MarkStyle(Role.Roads, 2.4, .8, 2),
            new MarkStyle(Role.Sidewalks, 1.2, 1.2, 3), new MarkStyle(Role.Buildings, 0, 2, 4),
            new MarkStyle(Role.Crossings, 1.2, 1.6, 3) });
}
internal record TactileRecipe(SourceMap Source, PlateDesign Design, Dictionary<string, FeatureEdit> Edits);
internal record Relief(int Slot, string Name, double Height, Geometry Footprint);
internal record FeatureFootprint(string Id, Role Role, Geometry Footprint);
internal record TactileModel(TactileRecipe Recipe, PrintModel Map, PrintModel Legend,
    FeatureFootprint[] Footprints, string[] Notes, double Scale);

internal static class TactilePlan
{
    internal static GeometryFactory Factory { get; } =
        NtsGeometryServices.Instance.CreateGeometryFactory(new PrecisionModel(1000));
    private static readonly Role[] Priority = { Role.Crossings, Role.Sidewalks, Role.Roads, Role.Buildings };

    internal static TactileModel Build(TactileRecipe recipe)
    {
        Validate(recipe);
        var d = recipe.Design;
        var s = recipe.Source;
        var plate = d.Shape == PlateShape.Hexagon ? Hexagon(d.Width) : Plate(d.Width, d.Height);
        var interior = SnapPolygon(plate.Buffer(-d.Margin));
        if (interior.IsEmpty) throw new InvalidOperationException("The margins consume the entire plate.");
        var bounds = interior.EnvelopeInternal;
        var mmPerMeter = Math.Min(bounds.Width / (s.XMax - s.XMin), bounds.Height / (s.YMax - s.YMin));
        var transform = new AffineTransformation(mmPerMeter, 0,
            (bounds.MinX + bounds.MaxX - (s.XMin + s.XMax) * mmPerMeter) / 2,
            0, mmPerMeter, (bounds.MinY + bounds.MaxY - (s.YMin + s.YMax) * mmPerMeter) / 2);
        var reader = new WKTReader();
        var notes = new List<string>();
        var footprints = new List<FeatureFootprint>();
        Geometry occupied = Factory.CreatePolygon();
        var roleGeometries = new List<Geometry>();
        var reliefs = new List<Relief>();
        foreach (var role in Priority)
        {
            var style = d.Styles.Single(x => x.Role == role);
            var exclusion = occupied.IsEmpty ? occupied : SnapPolygon(occupied.Buffer(d.Clearance + .01));
            int clipped = 0, omitted = 0;
            var candidates = new List<Geometry>();
            foreach (var f in s.Features.Where(x => x.Role == role))
            {
                var edit = recipe.Edits.GetValueOrDefault(f.Id, new FeatureEdit());
                if (edit.Omitted) continue;
                var g = transform.Transform(reader.Read(f.Wkt));
                if (edit.OffsetX != 0 || edit.OffsetY != 0)
                    g = AffineTransformation.TranslationInstance(edit.OffsetX, edit.OffsetY).Transform(g);
                var symbol = Symbol(role, g, style.Width);
                if (edit.Trim > 0) symbol = SnapPolygon(symbol.Buffer(-edit.Trim));
                if (symbol.IsEmpty || !interior.EnvelopeInternal.Intersects(symbol.EnvelopeInternal)) continue;
                symbol = Clip(symbol, interior);
                if (symbol.IsEmpty) continue;
                if (!exclusion.IsEmpty && symbol.Intersects(exclusion))
                {
                    symbol = Clip(symbol, exclusion, subtract: true);
                    clipped++;
                }
                symbol = KeepPrintable(symbol, role);
                if (symbol.IsEmpty) { omitted++; continue; }
                candidates.Add(symbol);
                footprints.Add(new(f.Id, role, symbol));
            }
            if (clipped > 0 || omitted > 0)
                notes.Add($"{role}: {clipped} footprints adjusted for clearance; {omitted} below printable size.");
            if (candidates.Count == 0) continue;
            // Break corner-only contacts that would share a vertical edge after extrusion.
            var layer = KeepPrintable(SnapPolygon(UnaryUnionOp.Union(candidates).Buffer(-.018, 2)), role);
            if (layer.IsEmpty) continue;
            reliefs.Add(new(style.Slot, role.ToString(), style.Relief, layer));
            roleGeometries.Add(layer);
            occupied = SnapPolygon(UnaryUnionOp.Union(roleGeometries));
        }
        if (reliefs.Count == 0) throw new InvalidOperationException("The tile contains no printable features.");
        var baseSlot = d.Styles.Single(x => x.Role == Role.Base).Slot;
        var markSlot = d.Styles.Single(x => x.Role == Role.Roads).Slot;
        var edge = plate.EnvelopeInternal.MaxY;
        var center = d.Width / 2;
        reliefs.Add(new(markSlot, "North edge marker", .8, Rect(center - 5.5, edge - 2.8, center + 5.5, edge - 1.25)));
        var map = PrintModel.Create(plate, d.Thickness, baseSlot, reliefs);
        var legend = BuildLegend(d, reliefs);
        return new(recipe, map, legend, footprints.ToArray(), notes.ToArray(), 1000 / mmPerMeter);
    }

    private static void Validate(TactileRecipe recipe)
    {
        var d = recipe.Design;
        var s = recipe.Source;
        static bool Between(double x, double low, double high) => double.IsFinite(x) && x >= low && x <= high;
        if (!Between(d.Width, 40, 260) || !Between(d.Height, 40, 260)
            || !Between(d.Thickness, 1.4, 10) || !Between(d.Margin, 3, 20)
            || !Between(d.Clearance, .8, 8))
            throw new InvalidOperationException("Check plate dimensions, base thickness, margins and clearance.");
        if (!(s.XMin < s.XMax) || !(s.YMin < s.YMax) ||
            !new[] { s.XMin, s.YMin, s.XMax, s.YMax }.All(double.IsFinite) || s.Features.Length > 5000)
            throw new InvalidOperationException("Choose a finite, smaller print extent with at most 5,000 source features.");
        if (d.Swatches.Length != 4 || d.Swatches.Any(x => x == null || x.Length != 7
            || x[0] != '#' || !int.TryParse(x.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _)))
            throw new InvalidOperationException("Enter four colors in #RRGGBB format.");
        if (d.Styles.Length != 5 || d.Styles.Select(x => x.Role).Distinct().Count() != 5 ||
            d.Styles.Any(x => x.Slot is < 1 or > 4 ||
                x.Role != Role.Base && !Between(x.Relief, .4, 8) ||
                x.Role is Role.Roads or Role.Sidewalks or Role.Crossings && !Between(x.Width, .8, 8)))
            throw new InvalidOperationException("Each role needs a valid width, relief and a filament slot from 1 to 4.");
        if (recipe.Edits.Values.Any(x => !Between(x.OffsetX, -100, 100) ||
            !Between(x.OffsetY, -100, 100) || !Between(x.Trim, 0, 10)))
            throw new InvalidOperationException("Check object offsets and edge trim.");
    }

    internal static Geometry Symbol(Role role, Geometry input, double width)
    {
        if (role == Role.Buildings)
            return SnapPolygon(TopologyPreservingSimplifier.Simplify(input, .22));
        if (role == Role.Crossings)
        {
            var marks = new List<Geometry>();
            foreach (var geometry in Parts(input))
            {
                var point = geometry.Centroid.Coordinate;
                double rotation = 0;
                if (geometry is LineString line)
                {
                    var a = line.StartPoint.Coordinate;
                    var b = line.EndPoint.Coordinate;
                    rotation = Math.Atan2(b.Y - a.Y, b.X - a.X);
                }
                var transform = AffineTransformation.RotationInstance(rotation);
                transform.Translate(point.X, point.Y);
                for (int i = -1; i <= 1; i++)
                    marks.Add(transform.Transform(Rect(-2.2, i * 2.4 - width / 2, 2.2, i * 2.4 + width / 2)));
            }
            return marks.Count == 0 ? Factory.CreatePolygon() : SnapPolygon(UnaryUnionOp.Union(marks));
        }
        var linework = TopologyPreservingSimplifier.Simplify(input, .16);
        return SnapPolygon(BufferOp.Buffer(linework, width / 2,
            new BufferParameters(4, EndCapStyle.Round)));
    }

    private static Geometry KeepPrintable(Geometry geometry, Role role)
    {
        var parts = Polygons(geometry).Where(p => p.Area >= (role == Role.Buildings ? 9 : 1.1)
            && !p.Buffer(role == Role.Buildings ? -1.35 : -.35).IsEmpty).ToArray();
        return Factory.BuildGeometry(parts);
    }

    internal static IEnumerable<Polygon> Polygons(Geometry g) => Parts(g).OfType<Polygon>().Where(p => !p.IsEmpty);

    private static IEnumerable<Geometry> Parts(Geometry g)
    {
        if (g is GeometryCollection collection)
        {
            for (int i = 0; i < collection.NumGeometries; i++)
                foreach (var part in Parts(collection.GetGeometryN(i))) yield return part;
        }
        else if (!g.IsEmpty) yield return g;
    }

    private static Geometry Clip(Geometry a, Geometry b, bool subtract = false)
    {
        var result = subtract ? a.Difference(b) : a.Intersection(b);
        return SnapPolygon(result);
    }

    internal static Geometry SnapPolygon(Geometry geometry)
    {
        var reduced = GeometryPrecisionReducer.Reduce(GeometryFixer.Fix(geometry), Factory.PrecisionModel);
        return Factory.BuildGeometry(Polygons(reduced).Select(p => (Geometry)Factory.CreateGeometry(p)).ToArray());
    }

    private static Polygon Hexagon(double width)
    {
        var r = width / 2;
        var h = r * Math.Sqrt(3) / 2;
        return Polygon((width, h), (r * 1.5, h * 2), (r * .5, h * 2), (0, h), (r * .5, 0), (r * 1.5, 0));
    }

    private static Polygon Plate(double width, double height) =>
        Polygon((0, 0), (width, 0), (width, height), (5, height), (0, height - 5));

    internal static Polygon Rect(double x0, double y0, double x1, double y1) =>
        Polygon((x0, y0), (x1, y0), (x1, y1), (x0, y1));

    private static Polygon Polygon(params (double X, double Y)[] points)
    {
        var coords = points.Concat(points.Take(1)).Select(p =>
            new Coordinate(Factory.PrecisionModel.MakePrecise(p.X), Factory.PrecisionModel.MakePrecise(p.Y))).ToArray();
        return Factory.CreatePolygon(coords);
    }

    private static PrintModel BuildLegend(PlateDesign d, IReadOnlyList<Relief> mapReliefs)
    {
        var rows = new[] { Role.Roads, Role.Sidewalks, Role.Buildings, Role.Crossings }
            .Where(r => mapReliefs.Any(x => x.Name == r.ToString())).ToArray();
        var pieces = new List<Relief>();
        var textSlot = d.Styles.Single(x => x.Role == Role.Roads).Slot;
        for (int i = 0; i < rows.Length; i++)
        {
            var style = d.Styles.Single(x => x.Role == rows[i]);
            var y = (rows.Length - i) * 14d - 3;
            Geometry shape = style.Role switch
            {
                Role.Crossings => Factory.CreatePoint(new Coordinate(14, y)),
                Role.Buildings => Rect(9, y - 3.5, 19, y + 3.5),
                _ => Factory.CreateLineString(new[] { new Coordinate(7, y), new Coordinate(21, y) })
            };
            pieces.Add(new(style.Slot, style.Role.ToString(), style.Relief, Symbol(style.Role, shape, style.Width)));
            var text = style.Role switch { Role.Roads => "ROAD", Role.Sidewalks => "SIDEWALK",
                Role.Buildings => "BUILDING", _ => "CROSSING" };
            pieces.Add(new(textSlot, $"Label {text}", .8, LegendLetters.Render(text, 29, y - 2.6)));
        }
        pieces.Add(new(textSlot, "Title KEY", .8, LegendLetters.Render("KEY", 7, (rows.Length + 1) * 14 - 5.5)));
        return PrintModel.Create(Plate(80, (rows.Length + 1) * 14 + 3), d.Thickness,
            d.Styles.Single(x => x.Role == Role.Base).Slot, pieces);
    }
}

internal static class LegendLetters
{
    private static readonly Dictionary<char, string> Glyphs = new()
    {
        ['A']="01110 11011 11011 11111 11011 11011 11011", ['B']="11110 11011 11011 11110 11011 11011 11110",
        ['C']="01111 11000 11000 11000 11000 11000 01111", ['D']="11110 11011 11011 11011 11011 11011 11110",
        ['E']="11111 11000 11000 11110 11000 11000 11111", ['G']="01111 11000 11000 11011 11011 11011 01111",
        ['I']="11111 00100 00100 00100 00100 00100 11111", ['K']="11011 11010 11100 11000 11100 11010 11011",
        ['L']="11000 11000 11000 11000 11000 11000 11111", ['N']="11011 11011 11111 11111 11111 11011 11011",
        ['O']="01110 11011 11011 11011 11011 11011 01110", ['R']="11110 11011 11011 11110 11100 11010 11011",
        ['S']="01111 11000 11000 01110 00011 00011 11110", ['U']="11011 11011 11011 11011 11011 11011 01110",
        ['W']="10001 10001 10001 10101 10101 10101 01110", ['Y']="11011 11011 01110 00100 00100 00100 00100"
    };

    internal static Geometry Render(string text, double x, double y)
    {
        const double step = .76;
        const double overlap = .08;
        var pixels = new List<Geometry>();
        foreach (var character in text)
        {
            var rows = Glyphs[character].Split(' ');
            for (int row = 0; row < 7; row++)
                for (int col = 0; col < 5; col++)
                    if (rows[row][col] == '1')
                        pixels.Add(TactilePlan.Rect(x + col * step, y + (6 - row) * step,
                            x + (col + 1) * step + overlap, y + (7 - row) * step + overlap));
            x += 7 * step;
        }
        return TactilePlan.SnapPolygon(UnaryUnionOp.Union(pixels));
    }
}
