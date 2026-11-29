using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using ArcGIS.Core.CIM;
using ArcGIS.Core.Data;
using ArcGIS.Core.Geometry;
using ArcGIS.Desktop.Framework.Threading.Tasks;
using ArcGIS.Desktop.Mapping;

namespace STL_Export_Tool.Tactile;

internal record ElevationInput(string Label, RasterLayer Raster = null, ElevationSurfaceLayer Ground = null)
{
    internal static ElevationInput Flat { get; } = new("Flat");
}

internal static class ProTactileSource
{
    internal static Task<(string MapUri, string Credits, FeatureLayer[] Features, FeatureLayer[] Points,
        ElevationInput[] Elevation)> Layers() => QueuedTask.Run(() =>
    {
        var map = MapView.Active?.Map;
        var layers = map?.GetLayersAsFlattenedList();
        var choices = new List<ElevationInput> { ElevationInput.Flat };
        var ground = map?.GetGroundElevationSurfaceLayer();
        if (ground?.Layers.Count > 0) choices.Add(new("Scene Ground", Ground: ground));
        if (layers != null)
            choices.AddRange(layers.OfType<RasterLayer>().Select(layer => new ElevationInput(layer.Name, Raster: layer)));
        var metadata = map?.GetMetadata();
        var credits = string.IsNullOrWhiteSpace(metadata) ? null :
            XDocument.Parse(metadata).Descendants("idCredit").FirstOrDefault()?.Value.Trim();
        var features = layers?.OfType<FeatureLayer>().ToArray() ?? Array.Empty<FeatureLayer>();
        var points = features.Where(layer => layer.ShapeType == esriGeometryType.esriGeometryPoint).ToArray();
        return (map?.URI, credits, features, points, choices.ToArray());
    });

    internal static Task<(SourceMap Source, ReferencePoint Reference)> Read(string title, string credits,
        IReadOnlyDictionary<Role, FeatureLayer> sources, PlateDesign design, ElevationInput elevation,
        double metersPerUnit, TactileArea area, FeatureLayer referenceLayer, TactileRecipe previous)
    {
        var view = MapView.Active ?? throw new InvalidOperationException("Open a map or Local Scene.");
        return QueuedTask.Run(async () =>
        {
            if (sources.Count == 0) throw new InvalidOperationException("Select at least one input feature layer.");
            var layerIds = view.Map.GetLayersAsFlattenedList().Select(layer => layer.URI).ToHashSet();
            if (sources.Values.Any(layer => !layerIds.Contains(layer.URI)) ||
                (referenceLayer != null && !layerIds.Contains(referenceLayer.URI)) ||
                (elevation?.Raster is { } raster && !layerIds.Contains(raster.URI)) ||
                (elevation?.Ground is { } ground && ground.URI != view.Map.GetGroundElevationSurfaceLayer()?.URI))
                throw new InvalidOperationException("Refresh layers to use the inputs from the active map or scene.");
            if (area != null && area.MapUri != view.Map.URI)
                throw new InvalidOperationException("Draw a print area in the active map or clear the previous area.");
            var extent = area?.Extent ?? view.Extent;
            if (extent == null || extent.IsEmpty || extent.SpatialReference == null)
                throw new InvalidOperationException("Zoom to the block in a map with a defined coordinate system.");
            var engine = GeometryEngine.Instance;
            var middle = (MapPoint)engine.Project(extent.Center, SpatialReferences.WGS84);
            if (middle.Y is < -80 or > 84) throw new InvalidOperationException("Choose a site inside the UTM coverage area.");
            var zone = Math.Clamp((int)Math.Floor((middle.X + 180) / 6) + 1, 1, 60);
            var projection = SpatialReferenceBuilder.CreateSpatialReference((middle.Y >= 0 ? 32600 : 32700) + zone);
            var projected = (Envelope)engine.Project(extent, projection);
            var features = new List<SourceFeature>();
            foreach (var pair in sources)
            {
                using var featureClass = pair.Value.GetFeatureClass();
                using var definition = featureClass.GetDefinition();
                var spatialReference = definition.GetSpatialReference();
                if (spatialReference == null || spatialReference.IsUnknown)
                    throw new InvalidOperationException($"Set the coordinate system for {pair.Value.Name}.");
                var shapeType = definition.GetShapeType();
                if ((pair.Key == Role.Buildings && shapeType != GeometryType.Polygon)
                    || (pair.Key is Role.Roads or Role.Sidewalks && shapeType != GeometryType.Polyline)
                    || (pair.Key == Role.Crossings && shapeType is not (GeometryType.Polyline or GeometryType.Point)))
                    throw new InvalidOperationException($"{pair.Value.Name} has the wrong geometry type for {pair.Key}.");
                if (sources.Count(x => x.Value.URI == pair.Value.URI) > 1 && definition.FindField("subclass") < 0
                    && definition.FindField("tactile_role") < 0)
                    throw new InvalidOperationException("For a shared transportation layer, use an explicit subclass or tactile_role field.");
                using var cursor = pair.Value.Search(new SpatialQueryFilter
                {
                    FilterGeometry = engine.Project(extent, spatialReference),
                    SpatialRelationship = SpatialRelationship.Intersects
                });
                while (cursor.MoveNext())
                {
                    using var row = (Feature)cursor.Current;
                    if (!Matches(pair.Key, definition, row)) continue;
                    var shape = row.GetShape();
                    if (shape == null || shape.IsEmpty) continue;
                    var geometry = engine.Project(shape, projection);
                    if (geometry is Multipart multipart && multipart.HasCurves)
                        geometry = engine.DensifyByLength(geometry, .25);
                    if (area != null) geometry = engine.Clip(geometry, projected);
                    if (geometry == null || geometry.IsEmpty || geometry.GeometryType != shapeType) continue;
                    var oid = row.GetObjectID();
                    var name = Field(definition, row, "name") ?? Field(definition, row, "STNAME_ORD")
                        ?? Field(definition, row, "UNITID") ?? $"{pair.Value.Name} {oid}";
                    var id = Field(definition, row, "id") ?? oid.ToString();
                    var crossedStreet = pair.Key == Role.Crossings ? Field(definition, row, "ONSTREET") : null;
                    features.Add(new($"{pair.Key}:{pair.Value.URI}:{id}:{oid}", name, pair.Key,
                        engine.ExportToWKT(WktExportFlags.WktExportDefaults, geometry), crossedStreet));
                    if (features.Count > 5000)
                        throw new InvalidOperationException("The selection exceeds 5,000 features. Zoom closer to the block.");
                }
            }
            var reference = ReadReference(referenceLayer, extent, projection) ?? ReprojectReference(previous, projection);
            var source = new SourceMap(title, credits, projected.XMin, projected.YMin, projected.XMax, projected.YMax,
                features.ToArray(), CoordinateWkid: projection.Wkid);
            if (elevation?.Raster == null && elevation?.Ground == null) return (source, reference);
            var grid = await ReadTerrain(view.Map, projection, source, design, elevation, metersPerUnit);
            return (source with { Terrain = grid }, reference);
        });
    }

    private static ReferencePoint ReadReference(FeatureLayer layer, Envelope extent, SpatialReference projection)
    {
        if (layer == null) return null;
        using var featureClass = layer.GetFeatureClass();
        using var definition = featureClass.GetDefinition();
        var sr = definition.GetSpatialReference();
        if (definition.GetShapeType() != GeometryType.Point || sr == null || sr.IsUnknown)
            throw new InvalidOperationException("Choose a reference point layer with a defined coordinate system.");
        using var cursor = layer.Search(new SpatialQueryFilter
        {
            FilterGeometry = GeometryEngine.Instance.Project(extent, sr),
            SpatialRelationship = SpatialRelationship.Intersects
        });
        ReferencePoint found = null;
        while (cursor.MoveNext())
        {
            using var row = (Feature)cursor.Current;
            if (row.GetShape() is not MapPoint { IsEmpty: false } point) continue;
            if (found != null)
                throw new InvalidOperationException("The reference layer has more than one point in the area. Draw around one point or clear the layer choice.");
            found = ProjectReference(point, projection, Field(definition, row, "name") ?? layer.Name);
        }
        return found;
    }

    private static ReferencePoint ReprojectReference(TactileRecipe previous, SpatialReference projection)
    {
        if (previous?.Reference is not { } reference) return null;
        if ((reference.Geographic ?? previous.Source.LocalFrame?.ToGeographic(reference.X, reference.Y)) is { } position)
            return ProjectReference(MapPointBuilderEx.CreateMapPoint(position.Longitude, position.Latitude,
                SpatialReferences.WGS84), projection, reference.Name);
        if (previous.Source.CoordinateWkid <= 0) return null;
        var sr = SpatialReferenceBuilder.CreateSpatialReference(previous.Source.CoordinateWkid);
        return ProjectReference(MapPointBuilderEx.CreateMapPoint(reference.X, reference.Y, sr), projection, reference.Name);
    }

    private static ReferencePoint ProjectReference(MapPoint point, SpatialReference projection, string name)
    {
        var engine = GeometryEngine.Instance;
        var location = (MapPoint)engine.Project(point, projection);
        var geographic = (MapPoint)engine.Project(point, SpatialReferences.WGS84);
        return new(location.X, location.Y, name, new GeographicCoordinate(geographic.X, geographic.Y));
    }

    private static async Task<TerrainGrid> ReadTerrain(Map map, SpatialReference projection, SourceMap source,
        PlateDesign design, ElevationInput elevation, double metersPerUnit, TactileArea area = null)
    {
        var bounds = TactilePlan.TerrainBounds(source, design);
        // Provide room for ordinary plate edits while keeping DEM coverage local to the tile.
        bounds.ExpandBy(bounds.Width * .05, bounds.Height * .05);
        const int count = 33;
        var points = (from row in Enumerable.Range(0, count)
                      from column in Enumerable.Range(0, count)
                      select MapPointBuilderEx.CreateMapPoint(
                          bounds.MinX + column * bounds.Width / (count - 1),
                          bounds.MinY + row * bounds.Height / (count - 1), projection)).ToArray();
        double[] heights;
        string name;
        if (elevation.Raster is { } rasterLayer)
        {
            using var raster = rasterLayer.GetRaster();
            if (raster.GetBandCount() != 1)
                throw new InvalidOperationException("Select a single-band elevation raster.");
            heights = points.Select(point => rasterLayer.GetSurfaceValues(point).Elevation).ToArray();
            name = rasterLayer.Name;
        }
        else
        {
            var ground = elevation.Ground;
            var locations = MultipointBuilderEx.CreateMultipoint(points, projection);
            var result = await map.GetZsFromSurfaceAsync(locations, ground,
                new SurfaceZsMissingHandler { OutputZ = -1e20 });
            if (result.Status != SurfaceZsResultStatus.Ok || result.Geometry is not Multipoint sampled ||
                sampled.PointCount != points.Length)
                throw new InvalidOperationException($"Could not sample Scene Ground ({result.Status}). Check the elevation sources and tile coverage.");
            heights = sampled.Points.Select(point => point.Z).ToArray();
            name = string.Join(", ", ground.Layers.Where(layer => layer.IsVisible).Select(layer => layer.Name));
            name = string.IsNullOrWhiteSpace(name) ? ground.Name : name;
        }

        if (heights.Any(z => !double.IsFinite(z) || Math.Abs(z * metersPerUnit) > 12000))
            throw new InvalidOperationException("The elevation source has missing or invalid heights. Use a DEM that covers the tile.");
        return new TerrainGrid(name, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY,
            count, count, heights.Select(z => z * metersPerUnit).ToArray());
    }

    private static bool Matches(Role role, FeatureClassDefinition definition, Row row)
    {
        var label = Field(definition, row, "tactile_role");
        if (label != null) return Enum.TryParse<Role>(label, true, out var value) && value == role;
        if (definition.FindField("subtype") < 0 || definition.FindField("class") < 0 || role == Role.Buildings) return true;
        if (Field(definition, row, "subtype") != "road") return false;
        var subclass = Field(definition, row, "subclass");
        return role switch
        {
            Role.Sidewalks => subclass == "sidewalk",
            Role.Crossings => subclass == "crosswalk",
            Role.Roads => Field(definition, row, "class") is "primary" or "secondary" or "tertiary"
                or "residential" or "living_street" or "trunk" or "motorway" or "unclassified",
            _ => false
        };
    }

    private static string Field(FeatureClassDefinition definition, Row row, string key)
    {
        int index = definition.FindField(key);
        return index < 0 || row[index] == null || row[index] is DBNull ? null : row[index].ToString();
    }
}
