using System;
using System.Collections.Generic;
using System.Linq;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Index.Quadtree;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.LinearReferencing;
using NetTopologySuite.Operation.Union;

namespace STL_Export_Tool.Tactile;

internal readonly record struct CrossingMark(Coordinate Center, double? StripeAngle);
internal record CrossingLayout(Geometry Symbols, Geometry Reserved, FeatureFootprint[] Footprints,
    int Bars, int Round, int Shifted, double MaxShift);

internal sealed class CrossingSymbols
{
    private record RoadSegment(LineSegment Line, string Street);
    private record CrossingCandidate(SourceFeature Feature, CrossingMark Mark, Geometry Shape, Geometry Boundary);
    private record CrossingPlacement(CrossingCandidate Candidate, Geometry Shape, Geometry Boundary);
    private const double PlacementStep = .5;
    private const double LocalSearch = 12;
    private readonly STRtree<RoadSegment> _roads = new();
    private readonly double _mmPerMeter;

    internal CrossingSymbols(IEnumerable<(string Name, Geometry Shape)> roads, double mmPerMeter)
    {
        _mmPerMeter = mmPerMeter;
        foreach (var (name, shape) in roads)
        {
            var street = NormalizeStreet(name);
            foreach (var line in TactilePlan.Parts(shape).OfType<LineString>())
            {
                var points = line.Coordinates;
                for (int i = 1; i < points.Length; i++)
                {
                    if (points[i - 1].Equals2D(points[i])) continue;
                    var segment = new LineSegment(points[i - 1], points[i]);
                    _roads.Insert(new Envelope(segment.P0, segment.P1), new(segment, street));
                }
            }
        }
    }

    internal IEnumerable<CrossingMark> Locate(Geometry input, string crossedStreet, double? walkingBearing)
    {
        var street = NormalizeStreet(crossedStreet);
        foreach (var part in TactilePlan.Parts(input))
        {
            var center = part.Centroid.Coordinate;
            double? stripeAngle = walkingBearing.HasValue ? -walkingBearing.Value * Math.PI / 180 : null;
            if (part is LineString line && line.Length > .001)
            {
                var station = new LengthIndexedLine(line);
                var middle = line.Length / 2;
                center = station.ExtractPoint(middle);
                if (!stripeAngle.HasValue)
                {
                    var halfSpan = Math.Min(middle, 2 * _mmPerMeter);
                    var start = station.ExtractPoint(middle - halfSpan);
                    var end = station.ExtractPoint(middle + halfSpan);
                    if (!start.Equals2D(end))
                        stripeAngle = Math.Atan2(end.Y - start.Y, end.X - start.X) - Math.PI / 2;
                }
            }

            stripeAngle ??= FindRoadAngle(center, street);
            yield return new(center, stripeAngle);
        }
    }

    internal CrossingLayout Arrange(IEnumerable<(SourceFeature Feature, Geometry Shape, double? Bearing)> inputs,
        Geometry plate, Geometry interior, IEnumerable<Geometry> landmarks, double width, double clearance)
    {
        var plateArea = PreparedGeometryFactory.Prepare(plate);
        var allowed = PreparedGeometryFactory.Prepare(interior);
        var occupied = new Quadtree<Geometry>();
        foreach (var landmark in landmarks.Where(shape => shape != null))
        {
            var boundary = landmark.ConvexHull();
            occupied.Insert(boundary.EnvelopeInternal, boundary);
        }
        var placed = new List<CrossingPlacement>();
        var conflicts = new List<CrossingCandidate>();
        double gap = Math.Min(clearance, 1.2) + .02;

        foreach (var (feature, input, bearing) in inputs.OrderBy(item => item.Feature.Id, StringComparer.Ordinal))
        {
            // Use the on-plate portion of a line and ignore point locations outside the tile.
            foreach (var part in TactilePlan.Parts(input))
            {
                var geometry = part is LineString ? part.Intersection(plate) : part;
                foreach (var mark in Locate(geometry, feature.CrossedStreet, bearing))
                {
                    if (!plateArea.Covers(TactilePlan.Factory.CreatePoint(mark.Center))) continue;
                    var symbol = Mark(mark.Center, width, mark.StripeAngle);
                    var candidate = new CrossingCandidate(feature, mark, symbol, symbol.ConvexHull());
                    if (Fits(candidate.Boundary))
                        Commit(candidate, symbol, candidate.Boundary);
                    else
                        conflicts.Add(candidate);
                }
            }
        }

        double maxShift = 0;
        foreach (var candidate in conflicts)
        {
            var anchor = TactilePlan.Factory.CreatePoint(candidate.Mark.Center);
            var search = LocalSearch + interior.Distance(anchor);
            bool found = false;
            foreach (var (x, y, distance) in Offsets(search))
            {
                var move = AffineTransformation.TranslationInstance(x, y);
                var boundary = move.Transform(candidate.Boundary);
                if (!Fits(boundary)) continue;
                Commit(candidate, move.Transform(candidate.Shape), boundary);
                maxShift = Math.Max(maxShift, distance);
                found = true;
                break;
            }

            if (!found)
                throw new InvalidOperationException(
                    $"Crossing {candidate.Feature.Name} cannot fit in its local area. Enlarge the tile, reduce the map extent or use narrower crossing bars.");
        }

        var marks = placed.GroupBy(p => p.Candidate.Feature.Id).Select(group =>
            new FeatureFootprint(group.Key, Role.Crossings, Union(group.Select(p => p.Shape)))).ToArray();
        int bars = placed.Count(p => p.Candidate.Mark.StripeAngle.HasValue);
        return new(Union(marks.Select(mark => mark.Footprint)), Union(placed.Select(p => p.Boundary)),
            marks, bars, placed.Count - bars, conflicts.Count, maxShift);

        bool Fits(Geometry boundary)
        {
            if (!allowed.Covers(boundary)) return false;
            var search = new Envelope(boundary.EnvelopeInternal);
            search.ExpandBy(gap);
            return !occupied.Query(search).Any(other => boundary.IsWithinDistance(other, gap));
        }

        void Commit(CrossingCandidate candidate, Geometry shape, Geometry boundary)
        {
            placed.Add(new(candidate, shape, boundary));
            occupied.Insert(boundary.EnvelopeInternal, boundary);
        }

        static Geometry Union(IEnumerable<Geometry> shapes)
        {
            var list = shapes.ToArray();
            return list.Length == 0 ? TactilePlan.Factory.CreatePolygon()
                : TactilePlan.SnapPolygon(UnaryUnionOp.Union(list));
        }
    }

    private static IEnumerable<(double X, double Y, double Distance)> Offsets(double radius)
    {
        int limit = (int)Math.Ceiling(radius / PlacementStep);
        var steps = Enumerable.Range(-limit, 2 * limit + 1);
        return from ix in steps
               from iy in steps
               let x = ix * PlacementStep
               let y = iy * PlacementStep
               let distance = Math.Sqrt(x * x + y * y)
               where distance > 0 && distance <= radius
               orderby distance
               select (x, y, distance);
    }

    private double? FindRoadAngle(Coordinate center, string street)
    {
        var radius = 20 * _mmPerMeter;
        var search = new Envelope(center);
        search.ExpandBy(radius);
        var nearby = _roads.Query(search).Select(road =>
        {
            var distance = road.Line.Distance(center);
            var projection = road.Line.ProjectionFactor(center);
            var gapPastEnd = projection is < 0 or > 1;
            var score = distance + (gapPastEnd ? _mmPerMeter : 0);
            return (road, distance, score);
        }).Where(candidate => candidate.distance <= radius).OrderBy(candidate => candidate.score).ToArray();

        if (street.Length > 0 && nearby.Any(candidate => candidate.road.Street == street))
            nearby = nearby.Where(candidate => candidate.road.Street == street).ToArray();
        if (nearby.Length == 0) return null;

        var best = nearby[0];
        var axis = best.road.Line.Angle;
        // A point near a junction can be equally close to two different streets.
        if (nearby.Skip(1).TakeWhile(candidate => candidate.score - best.score <= .8 * _mmPerMeter)
            .Any(candidate => Math.Abs(Math.Cos(candidate.road.Line.Angle - axis)) < .82))
            return null;
        return axis;
    }

    internal static double Pitch(double width) => Math.Max(2.4, width + 1.2);

    internal static Geometry Mark(Coordinate center, double width, double? stripeAngle)
    {
        if (!stripeAngle.HasValue)
            return TactilePlan.SnapPolygon(TactilePlan.Factory.CreatePoint(center).Buffer(2.1, 4));

        var placement = AffineTransformation.RotationInstance(stripeAngle.Value);
        placement.Translate(center.X, center.Y);
        var bars = Enumerable.Range(-1, 3).Select(i =>
        {
            var y = i * Pitch(width);
            return placement.Transform(TactilePlan.Rect(-2.2, y - width / 2, 2.2, y + width / 2));
        });
        return TactilePlan.SnapPolygon(TactilePlan.Factory.BuildGeometry(bars.ToArray()));
    }

    private static string NormalizeStreet(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        return string.Join(" ", value.ToUpperInvariant().Replace(".", "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word switch
            {
                "STREET" => "ST", "AVENUE" => "AVE", "BOULEVARD" => "BLVD",
                "ROAD" => "RD", "DRIVE" => "DR", "PLACE" => "PL", "COURT" => "CT",
                "NORTH" => "N", "SOUTH" => "S", "EAST" => "E", "WEST" => "W",
                "NORTHWEST" => "NW", "NORTHEAST" => "NE", "SOUTHWEST" => "SW", "SOUTHEAST" => "SE",
                _ => word
            }));
    }
}
