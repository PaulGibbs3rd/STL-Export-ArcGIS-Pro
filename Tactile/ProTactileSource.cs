using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ArcGIS.Core.Data;
using ArcGIS.Core.Geometry;
using ArcGIS.Desktop.Framework.Threading.Tasks;
using ArcGIS.Desktop.Mapping;

namespace STL_Export_Tool.Tactile;

internal static class ProTactileSource
{
    internal static Task<FeatureLayer[]> Layers() => QueuedTask.Run(() =>
        MapView.Active?.Map.GetLayersAsFlattenedList().OfType<FeatureLayer>().ToArray()
        ?? Array.Empty<FeatureLayer>());

    internal static Task<SourceMap> Read(string title, string credits, IReadOnlyDictionary<Role, FeatureLayer> sources)
    {
        var view = MapView.Active ?? throw new InvalidOperationException("Open a map or Local Scene.");
        return QueuedTask.Run(() =>
        {
            if (sources.Count == 0) throw new InvalidOperationException("Select at least one input feature layer.");
            var extent = view.Extent;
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
                    var oid = row.GetObjectID();
                    var name = Field(definition, row, "name") ?? Field(definition, row, "STNAME_ORD")
                        ?? Field(definition, row, "UNITID") ?? $"{pair.Value.Name} {oid}";
                    var id = Field(definition, row, "id") ?? oid.ToString();
                    features.Add(new($"{pair.Key}:{pair.Value.URI}:{id}:{oid}", name, pair.Key,
                        engine.ExportToWKT(WktExportFlags.WktExportDefaults, geometry)));
                    if (features.Count > 5000)
                        throw new InvalidOperationException("The selection exceeds 5,000 features. Zoom closer to the block.");
                }
            }
            return new SourceMap(title, credits, projected.XMin, projected.YMin, projected.XMax, projected.YMax,
                features.ToArray());
        });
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
