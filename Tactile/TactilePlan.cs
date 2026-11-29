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
internal enum PlateShape { Hexagon, Rectangle, Square }
internal record SourceFeature(string Id, string Name, Role Role, string Wkt, string CrossedStreet = null);
internal record SourceMap(string Title, string Credits, double XMin, double YMin,
    double XMax, double YMax, SourceFeature[] Features, TerrainGrid Terrain = null,
    int CoordinateWkid = 0, LocalGeographicFrame LocalFrame = null);
internal record MarkStyle(Role Role, double Width, double Relief, int Slot);
internal record FeatureEdit(bool Omitted = false, double OffsetX = 0, double OffsetY = 0,
    double Trim = 0, double? WalkingBearing = null);
internal record PlateDesign(PlateShape Shape, double Width, double Height, double Thickness,
    double Margin, double Clearance, string[] Swatches, MarkStyle[] Styles, double TerrainExaggeration = 1)
{
    internal static PlateDesign Default => new(PlateShape.Hexagon, 180, 150, 2.4, 4, 2.4,
        new[] { "#F7F3E8", "#262936", "#185C9F", "#AF4B16" },
        new[] { new MarkStyle(Role.Base, 0, 0, 1), new MarkStyle(Role.Roads, 2.4, .8, 2),
            new MarkStyle(Role.Sidewalks, 1.2, 1.2, 3), new MarkStyle(Role.Buildings, 0, 2, 4),
            new MarkStyle(Role.Crossings, 1.2, 1.6, 3) });
}
internal record GeographicCoordinate(double Longitude, double Latitude);
internal record LocalGeographicFrame(GeographicCoordinate Origin, double MetersPerLongitudeDegree,
    double MetersPerLatitudeDegree)
{
    internal GeographicCoordinate ToGeographic(double x, double y) =>
        new(Origin.Longitude + x / MetersPerLongitudeDegree, Origin.Latitude + y / MetersPerLatitudeDegree);
}

internal record ReferencePoint(double X, double Y, string Name = null, GeographicCoordinate Geographic = null);
internal record TactileRecipe(SourceMap Source, PlateDesign Design, Dictionary<string, FeatureEdit> Edits,
    ReferencePoint Reference = null);
internal record Relief(int Slot, string Name, double Height, Geometry Footprint,
    SurfaceTexture Texture = null, bool Domed = false);
internal record FeatureFootprint(string Id, Role Role, Geometry Footprint);
internal record TactileModel(TactileRecipe Recipe, PrintModel Map, PrintModel Legend,
    FeatureFootprint[] Footprints, string[] Notes, double Scale, Func<Vertex, double> TerrainHeight);

internal static class TactilePlan
{
    internal static GeometryFactory Factory { get; } =
        NtsGeometryServices.Instance.CreateGeometryFactory(new PrecisionModel(1000));
    internal const string ReferencePart = "Reference star";
    private const double ReferenceHeight = 2.8;
    private static readonly Role[] Priority = { Role.Sidewalks, Role.Roads, Role.Buildings };

    internal static TactileModel Build(TactileRecipe recipe)
    {
        Validate(recipe);
        var d = recipe.Design;
        var s = recipe.Source;
        var (plate, mapArea, interior, mmPerMeter, offsetX, offsetY, square) = Frame(s, d);
        var transform = new AffineTransformation(mmPerMeter, 0, offsetX, 0, mmPerMeter, offsetY);
        var reader = new WKTReader();
        var roadShapes = s.Features.Where(f => f.Role == Role.Roads)
            .ToDictionary(f => f.Id, f => transform.Transform(reader.Read(f.Wkt)));
        var crossings = new CrossingSymbols(
            s.Features.Where(f => f.Role == Role.Roads).Select(f => (f.Name, roadShapes[f.Id])), mmPerMeter);
        var notes = new List<string>();
        var footprints = new List<FeatureFootprint>();
        Geometry occupied = Factory.CreatePolygon();
        var roleGeometries = new List<Geometry>();
        var reliefs = new List<Relief>();
        var markSlot = d.Styles.Single(x => x.Role == Role.Roads).Slot;
        var edge = plate.EnvelopeInternal.MaxY;
        var center = d.Width / 2;
        var north = square == null ? Rect(center - 5.5, edge - 2.8, center + 5.5, edge - 1.25) : null;
        Geometry star = null;
        if (recipe.Reference is { } reference)
        {
            var x = reference.X * mmPerMeter + offsetX;
            var y = reference.Y * mmPerMeter + offsetY;
            var location = Factory.CreatePoint(new Coordinate(x, y));
            if (!mapArea.Covers(location))
            {
                notes.Add("The saved reference point is outside this tile.");
            }
            else
            {
                var symbol = ReferenceStar(x, y);
                if (interior.Covers(symbol))
                {
                    star = symbol;
                    reliefs.Add(new(markSlot, ReferencePart, ReferenceHeight, star));
                    roleGeometries.Add(star);
                    occupied = star;
                    notes.Add(string.IsNullOrWhiteSpace(reference.Name)
                        ? "The raised star marks the reference point."
                        : $"The raised star marks {reference.Name}.");
                }
                else
                {
                    notes.Add("The reference star needs more space at the tile edge. Draw a wider area around it.");
                }
            }
        }
        var crossingStyle = d.Styles.Single(x => x.Role == Role.Crossings);
        var crossingInputs = from feature in s.Features
                             where feature.Role == Role.Crossings
                             let edit = recipe.Edits.GetValueOrDefault(feature.Id, new FeatureEdit())
                             where !edit.Omitted
                             select (feature, ApplyOffset(transform.Transform(reader.Read(feature.Wkt)), edit), edit.WalkingBearing);
        // Crossings may use part of the margin, with space reserved for the plate edge and orientation marks.
        var crossingInterior = SnapPolygon(mapArea.Buffer(-1.6));
        var crossingLayout = crossings.Arrange(crossingInputs, mapArea, crossingInterior, new[] { star, north },
            crossingStyle.Width, d.Clearance);
        if (!crossingLayout.Symbols.IsEmpty)
        {
            reliefs.Add(new(crossingStyle.Slot, nameof(Role.Crossings), CrossingHeight(d), crossingLayout.Symbols));
            roleGeometries.Add(crossingLayout.Reserved);
            occupied = SnapPolygon(UnaryUnionOp.Union(roleGeometries));
            footprints.AddRange(crossingLayout.Footprints);
            if (crossingLayout.Shifted > 0)
                notes.Add($"{crossingLayout.Shifted} crossing symbols shifted by up to {crossingLayout.MaxShift:F1} mm to stay intact.");
        }
        foreach (var role in Priority)
        {
            var style = d.Styles.Single(x => x.Role == role);
            var exclusion = occupied.IsEmpty ? occupied : SnapPolygon(occupied.Buffer(d.Clearance + .01));
            int clipped = 0, omitted = 0;
            var candidates = new List<Geometry>();
            var sidewalkCenters = new List<Geometry>();
            foreach (var f in s.Features.Where(x => x.Role == role))
            {
                var edit = recipe.Edits.GetValueOrDefault(f.Id, new FeatureEdit());
                if (edit.Omitted) continue;
                var g = role == Role.Roads ? roadShapes[f.Id] : transform.Transform(reader.Read(f.Wkt));
                g = ApplyOffset(g, edit);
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
                if (role == Role.Sidewalks)
                    sidewalkCenters.Add(TopologyPreservingSimplifier.Simplify(g, .16).Intersection(interior));
                footprints.Add(new(f.Id, role, symbol));
            }
            if (clipped > 0 || omitted > 0)
                notes.Add($"{role}: {clipped} footprints adjusted for clearance; {omitted} below printable size.");
            if (candidates.Count == 0) continue;
            // Break corner-only contacts that would share a vertical edge after extrusion.
            var layer = KeepPrintable(SnapPolygon(UnaryUnionOp.Union(candidates).Buffer(-.018, 2)), role);
            if (layer.IsEmpty) continue;
            var texture = SurfaceTextures.Build(style, layer, sidewalkCenters);
            if (texture == null && role is Role.Roads or Role.Sidewalks or Role.Buildings)
                notes.Add($"{role}: the printable footprints have no room for the top texture.");
            reliefs.Add(new(style.Slot, role.ToString(), style.Relief, layer, texture));
            roleGeometries.Add(layer);
            occupied = SnapPolygon(UnaryUnionOp.Union(roleGeometries));
        }
        if (reliefs.Count == 0)
        {
            if (s.Terrain == null || d.TerrainExaggeration <= 0)
                throw new InvalidOperationException("The tile contains no printable features.");
            notes.Add("This area has terrain but no printable street features.");
        }
        var baseSlot = d.Styles.Single(x => x.Role == Role.Base).Slot;
        if (north != null)
            reliefs.Add(new(markSlot, "North edge marker", .8, north));
        var rows = LegendRows(reliefs, crossingLayout.Bars > 0, crossingLayout.Round > 0);
        if (square != null)
        {
            reliefs.AddRange(square.Header(markSlot));
            for (int i = 0; i < rows.Count; i++)
                reliefs.AddRange(LegendEntry(d, rows[i], d.Width / 2 * (i / 3), 44 - 19.5 * (i % 3), compact: true));
        }
        Func<Vertex, double> ground = null;
        if (s.Terrain is { } terrain && d.TerrainExaggeration > 0)
        {
            var low = terrain.Elevations.Min();
            var verticalScale = mmPerMeter * d.TerrainExaggeration;
            ground = v => (terrain.Height((v.X - offsetX) / mmPerMeter, (v.Y - offsetY) / mmPerMeter) - low)
                * verticalScale * (square?.TerrainWeight(v.Y) ?? 1);
            var required = TerrainBounds(s, d);
            if (!new Envelope(terrain.XMin, terrain.XMax, terrain.YMin, terrain.YMax).Contains(required))
                throw new InvalidOperationException("The tile extends beyond the saved elevation grid. Rebuild from the map at the new dimensions.");
        }
        var surfaceRegions = square == null ? null : new[]
        {
            Rect(0, 0, d.Width, SquareMapLayout.MapBottom),
            mapArea,
            Rect(0, square.MapTop, d.Width, d.Width)
        };
        var map = PrintModel.Create(plate, d.Thickness, baseSlot, reliefs, ground, surfaceRegions);
        if (ground != null)
        {
            var surface = map.Parts[0].Mesh.Vertices
                .Where(v => v.Z > 0 && (square == null || square.TerrainWeight(v.Y) >= 1))
                .Select(v => v.Z).ToArray();
            notes.Insert(0, $"Terrain: {s.Terrain.Source}. {surface.Max() - surface.Min():F1} mm relief at {d.TerrainExaggeration:0.##}×.");
        }
        if (crossingLayout.Round > 0)
            notes.Add($"Crossings: {crossingLayout.Round} with uncertain directions use round markers. Select one and set its walking bearing to align the bars.");
        var legend = BuildLegend(d, rows, crossingLayout.Bars > 0);
        return new(recipe, map, legend, footprints.ToArray(), notes.ToArray(), 1000 / mmPerMeter, ground);
    }

    internal static double CrossingHeight(PlateDesign design)
    {
        var travelSurfaces = design.Styles.Where(s => s.Role is Role.Roads or Role.Sidewalks).Max(s => s.Relief);
        return Math.Max(design.Styles.Single(s => s.Role == Role.Crossings).Relief,
            travelSurfaces + SurfaceTextures.Rise + .45);
    }

    private static Geometry ApplyOffset(Geometry geometry, FeatureEdit edit) =>
        edit.OffsetX == 0 && edit.OffsetY == 0 ? geometry :
            AffineTransformation.TranslationInstance(edit.OffsetX, edit.OffsetY).Transform(geometry);

    private static (Polygon Plate, Polygon MapArea, Geometry Interior, double Scale, double X, double Y,
        SquareMapLayout Square) Frame(SourceMap source, PlateDesign design)
    {
        var square = design.Shape == PlateShape.Square ? SquareMapLayout.Create(design.Width, source.Title) : null;
        var plate = design.Shape switch
        {
            PlateShape.Square => Rect(0, 0, design.Width, design.Width),
            PlateShape.Rectangle => Plate(design.Width, design.Height),
            _ => Hexagon(design.Width)
        };
        var mapArea = square == null ? plate : Rect(0, SquareMapLayout.MapBottom, design.Width, square.MapTop);
        var interior = SnapPolygon(mapArea.Buffer(-design.Margin));
        if (interior.IsEmpty) throw new InvalidOperationException("The margins consume the entire plate.");
        var bounds = interior.EnvelopeInternal;
        var scale = Math.Min(bounds.Width / (source.XMax - source.XMin), bounds.Height / (source.YMax - source.YMin));
        return (plate, mapArea, interior, scale,
            (bounds.MinX + bounds.MaxX - (source.XMin + source.XMax) * scale) / 2,
            (bounds.MinY + bounds.MaxY - (source.YMin + source.YMax) * scale) / 2, square);
    }

    internal static ReferencePoint ReferenceAt(TactileRecipe recipe, double x, double y)
    {
        var (_, _, interior, scale, offsetX, offsetY, _) = Frame(recipe.Source, recipe.Design);
        if (!interior.Covers(ReferenceStar(x, y)))
            throw new InvalidOperationException("Set the reference point farther from the tile edge so the full star fits.");
        double sourceX = (x - offsetX) / scale;
        double sourceY = (y - offsetY) / scale;
        return new(sourceX, sourceY, Geographic: recipe.Source.LocalFrame?.ToGeographic(sourceX, sourceY));
    }

    internal static Envelope TerrainBounds(SourceMap source, PlateDesign design)
    {
        var (_, mapArea, _, scale, x, y, _) = Frame(source, design);
        var bounds = mapArea.EnvelopeInternal;
        return new((bounds.MinX - x) / scale, (bounds.MaxX - x) / scale,
            (bounds.MinY - y) / scale, (bounds.MaxY - y) / scale);
    }

    private static void Validate(TactileRecipe recipe)
    {
        var d = recipe.Design;
        var s = recipe.Source;
        static bool Between(double x, double low, double high) => double.IsFinite(x) && x >= low && x <= high;
        s.Terrain?.Validate();
        if (recipe.Reference is { } point && (!double.IsFinite(point.X) || !double.IsFinite(point.Y)))
            throw new InvalidOperationException("The reference point needs finite coordinates.");
        if (!Between(d.TerrainExaggeration, 0, 8))
            throw new InvalidOperationException("Terrain exaggeration must be 0 to 8× (0 gives a flat surface).");
        if (d.Shape == PlateShape.Square && !Between(d.Width, SquareMapLayout.MinimumWidth, 260))
            throw new InvalidOperationException("Use a square side of 236 to 260 mm to fit the terrain, title and touch key.");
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
            !Between(x.OffsetY, -100, 100) || !Between(x.Trim, 0, 10) ||
            x.WalkingBearing is { } bearing && !Between(bearing, 0, 360)))
            throw new InvalidOperationException("Check object offsets, edge trim and crossing walking bearings (0 to 360 degrees).");
    }

    private static Geometry Symbol(Role role, Geometry input, double width)
    {
        if (role == Role.Buildings)
            return SnapPolygon(TopologyPreservingSimplifier.Simplify(input, .22));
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

    internal static IEnumerable<Geometry> Parts(Geometry g)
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

    internal static Polygon Polygon(params (double X, double Y)[] points)
    {
        var coords = points.Concat(points.Take(1)).Select(p =>
            new Coordinate(Factory.PrecisionModel.MakePrecise(p.X), Factory.PrecisionModel.MakePrecise(p.Y))).ToArray();
        return Factory.CreatePolygon(coords);
    }

    private static Geometry ReferenceStar(double x, double y)
    {
        var tips = Enumerable.Range(0, 10).Select(i =>
        {
            double angle = Math.PI / 2 + i * Math.PI / 5;
            double radius = i % 2 == 0 ? 5 : 2.25;
            return (x + radius * Math.Cos(angle), y + radius * Math.Sin(angle));
        }).ToArray();
        return SnapPolygon(Polygon(tips).Buffer(-.23, 4).Buffer(.23, 4));
    }

    private record KeyRow(Role? Role, string Label, bool Unoriented = false, bool Textured = false);

    private static List<KeyRow> LegendRows(IReadOnlyList<Relief> mapReliefs,
        bool hasCrossingBars, bool hasUnorientedCrossings)
    {
        var rows = new List<KeyRow>();
        if (mapReliefs.Any(r => r.Name == ReferencePart))
            rows.Add(new(null, "You are here"));
        foreach (var (role, text) in new[] { (Role.Roads, "ROAD"), (Role.Sidewalks, "SIDEWALK"),
                     (Role.Buildings, "BUILDING"), (Role.Crossings, "CROSSING") })
        {
            var relief = mapReliefs.FirstOrDefault(x => x.Name == role.ToString());
            if (relief != null && (role != Role.Crossings || hasCrossingBars))
                rows.Add(new(role, text, Textured: relief.Texture != null));
        }
        if (hasUnorientedCrossings && mapReliefs.Any(x => x.Name == nameof(Role.Crossings)))
            rows.Add(new(Role.Crossings, "POINT", Unoriented: true));
        return rows;
    }

    private static PrintModel BuildLegend(PlateDesign d, IReadOnlyList<KeyRow> rows, bool hasCrossingBars)
    {
        var pieces = new List<Relief>();
        var textSlot = d.Styles.Single(x => x.Role == Role.Roads).Slot;
        var crossingWidth = d.Styles.Single(x => x.Role == Role.Crossings).Width;
        var crossingDepth = hasCrossingBars ? 2 * CrossingSymbols.Pitch(crossingWidth) + crossingWidth : 0;
        var rowPitch = Math.Max(23, crossingDepth + 5);
        for (int i = 0; i < rows.Count; i++)
            pieces.AddRange(LegendEntry(d, rows[i], 0, (rows.Count - i - .5) * rowPitch + 4, compact: false));
        var titleY = (rows.Count + .5) * rowPitch + 4;
        pieces.Add(new(textSlot, "Title KEY", .8, LegendLetters.Render("KEY", 8, titleY + 7.2)));
        pieces.Add(LegendBraille.Label(textSlot, "KEY", 8, titleY));
        var width = rows.Any(row => row.Role == null) ? 134 : 112;
        return PrintModel.Create(Plate(width, titleY + 18), d.Thickness,
            d.Styles.Single(x => x.Role == Role.Base).Slot, pieces);
    }

    private static IEnumerable<Relief> LegendEntry(PlateDesign design, KeyRow row, double x, double y, bool compact)
    {
        var textSlot = design.Styles.Single(style => style.Role == Role.Roads).Slot;
        string prefix = compact ? "Key " : "";
        if (row.Role is { } role)
        {
            var style = design.Styles.Single(s => s.Role == role);
            Geometry shape = role == Role.Buildings ? Rect(x + 8, y - 4.5, x + 34, y + 4.5)
                : Factory.CreateLineString(new[] { new Coordinate(x + 8, y), new Coordinate(x + 34, y) });
            var angle = compact ? Math.PI / 2 : 0;
            var symbol = role == Role.Crossings
                ? CrossingSymbols.Mark(new Coordinate(x + 21, y), style.Width, row.Unoriented ? null : angle)
                : Symbol(role, shape, style.Width);
            var texture = row.Textured ? SurfaceTextures.Build(style, symbol, new[] { shape }) : null;
            var height = role == Role.Crossings ? CrossingHeight(design) : style.Relief;
            yield return new(style.Slot, prefix + (row.Unoriented ? "Crossing point" : role.ToString()), height, symbol, texture);
        }
        else
        {
            yield return new(textSlot, prefix + ReferencePart, ReferenceHeight, ReferenceStar(x + 21, y));
        }
        yield return new(textSlot, $"{prefix}Label {row.Label}", .8, LegendLetters.Render(row.Label, x + 42, y + 7.2));
        yield return LegendBraille.Label(textSlot, row.Label, x + 42, y, $"{prefix}Braille {row.Label}");
    }
}

internal static class LegendLetters
{
    private static readonly Dictionary<char, string> Glyphs = new()
    {
        ['F']="11111 11000 11000 11110 11000 11000 11000", ['H']="11011 11011 11011 11111 11011 11011 11011",
        ['J']="00111 00011 00011 00011 00011 11011 01110", ['M']="10001 11011 11111 10101 10001 10001 10001",
        ['Q']="01110 11011 11011 11011 11111 01110 00011", ['V']="11011 11011 11011 11011 01010 01110 00100",
        ['X']="11011 11011 01110 00100 01110 11011 11011", ['Z']="11111 00011 00110 01100 11000 11000 11111",
        ['0']="01110 11011 11011 11011 11011 11011 01110", ['1']="00100 01100 00100 00100 00100 00100 01110",
        ['2']="01110 11011 00011 00110 01100 11000 11111", ['3']="11110 00011 00011 01110 00011 00011 11110",
        ['4']="11011 11011 11011 11111 00011 00011 00011", ['5']="11111 11000 11000 11110 00011 00011 11110",
        ['6']="01111 11000 11000 11110 11011 11011 01110", ['7']="11111 00011 00011 00110 01100 01100 01100",
        ['8']="01110 11011 11011 01110 11011 11011 01110", ['9']="01110 11011 11011 01111 00011 00011 11110",
        [',']="00000 00000 00000 00000 00000 00110 00100", ['.']="00000 00000 00000 00000 00000 00110 00110",
        ['-']="00000 00000 00000 11111 11111 00000 00000", ['\'']="00110 00100 00000 00000 00000 00000 00000",
        ['A']="01110 11011 11011 11111 11011 11011 11011", ['B']="11110 11011 11011 11110 11011 11011 11110",
        ['C']="01111 11000 11000 11000 11000 11000 01111", ['D']="11110 11011 11011 11011 11011 11011 11110",
        ['E']="11111 11000 11000 11110 11000 11000 11111", ['G']="01111 11000 11000 11011 11011 11011 01111",
        ['I']="11111 00100 00100 00100 00100 00100 11111", ['K']="11011 11010 11100 11000 11100 11010 11011",
        ['L']="11000 11000 11000 11000 11000 11000 11111", ['N']="11011 11011 11111 11111 11111 11011 11011",
        ['O']="01110 11011 11011 11011 11011 11011 01110", ['P']="11110 11011 11011 11110 11000 11000 11000",
        ['R']="11110 11011 11011 11110 11100 11010 11011",
        ['S']="01111 11000 11000 01110 00011 00011 11110", ['T']="11111 11111 00100 00100 00100 00100 00100",
        ['U']="11011 11011 11011 11011 11011 11011 01110",
        ['W']="10001 10001 10001 10101 10101 10101 01110", ['Y']="11011 11011 01110 00100 00100 00100 00100"
    };

    internal static Geometry Render(string text, double x, double y, double step = .76)
    {
        const double overlap = .08;
        var pixels = new List<Geometry>();
        foreach (var character in text.ToUpperInvariant())
        {
            if (!Glyphs.TryGetValue(character, out var glyph))
            {
                x += 7 * step;
                continue;
            }
            var rows = glyph.Split(' ');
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
