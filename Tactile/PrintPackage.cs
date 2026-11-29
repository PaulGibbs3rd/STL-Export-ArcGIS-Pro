using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace STL_Export_Tool.Tactile;

internal static class PrintPackage
{
    internal static JsonSerializerOptions JsonOptions { get; } = new() { WriteIndented = true };
    private const string Core = "http://schemas.microsoft.com/3dmanufacturing/core/2015/02";
    private const string Relationship = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";

    internal static void Save(TactileModel model, string directory)
    {
        if (Directory.Exists(directory) || File.Exists(directory))
            throw new IOException("Choose a new print-package folder.");
        var parent = Path.GetDirectoryName(Path.GetFullPath(directory));
        var stage = Path.Combine(parent!, $".tactile-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            var swatches = model.Recipe.Design.Swatches;
            model.Map.Exterior.WriteStl(Path.Combine(stage, "map.stl"));
            model.Legend.Exterior.WriteStl(Path.Combine(stage, "legend.stl"));
            Write3mf(Path.Combine(stage, "map.3mf"), model.Map, swatches, model.Recipe.Source.Title);
            Write3mf(Path.Combine(stage, "legend.3mf"), model.Legend, swatches, model.Recipe.Source.Title + " · legend");
            File.WriteAllText(Path.Combine(stage, "recipe.json"), JsonSerializer.Serialize(model.Recipe, JsonOptions));
            File.WriteAllText(Path.Combine(stage, "guide.html"), Guide(model), Encoding.UTF8);
            var manifest = new
            {
                Units = "millimeter",
                Shape = model.Recipe.Design.Shape.ToString(),
                model.Scale,
                Colors = swatches,
                MapParts = model.Map.Parts.Select(p => new { p.Name, Filament = p.Slot }),
                LegendParts = model.Legend.Parts.Select(p => new { p.Name, Filament = p.Slot }),
                model.Notes,
                Files = Directory.EnumerateFiles(stage).OrderBy(path => path, StringComparer.Ordinal).ToDictionary(
                    Path.GetFileName, path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
            };
            File.WriteAllText(Path.Combine(stage, "manifest.json"), JsonSerializer.Serialize(manifest, JsonOptions));
            Directory.Move(stage, directory);
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    internal static void Write3mf(string path, PrintModel file, string[] swatches, string title)
    {
        XNamespace rel = Relationship;
        XNamespace types = ContentTypes;
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        SaveXml(zip, "[Content_Types].xml", new XElement(types + "Types",
            new XElement(types + "Default", new XAttribute("Extension", "rels"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(types + "Default", new XAttribute("Extension", "model"),
                new XAttribute("ContentType", "application/vnd.ms-package.3dmanufacturing-3dmodel+xml")),
            new XElement(types + "Default", new XAttribute("Extension", "config"),
                new XAttribute("ContentType", "application/xml"))));
        SaveXml(zip, "_rels/.rels", new XElement(rel + "Relationships",
            new XElement(rel + "Relationship", new XAttribute("Id", "rel0"),
                new XAttribute("Target", "/3D/3dmodel.model"),
                new XAttribute("Type", "http://schemas.microsoft.com/3dmanufacturing/2013/01/3dmodel"))));

        var assembly = file.Parts.Length + 2;
        // Orca reads print-part names and filament assignment here.
        // The standard 3MF model also carries the materials and geometry.
        SaveXml(zip, "Metadata/model_settings.config",
            new XElement("config", new XElement("object", new XAttribute("id", assembly),
                Setting("name", title), Setting("extruder", file.Parts[0].Slot.ToString(CultureInfo.InvariantCulture)),
                file.Parts.Select((part, index) => new XElement("part", new XAttribute("id", index + 2),
                    new XAttribute("subtype", "normal_part"), Setting("name", $"T{part.Slot} {part.Name}"),
                    Setting("extruder", part.Slot.ToString(CultureInfo.InvariantCulture)))))));

        using var stream = zip.CreateEntry("3D/3dmodel.model", CompressionLevel.Optimal).Open();
        using var xml = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
        xml.WriteStartDocument();
        xml.WriteStartElement("model", Core);
        xml.WriteAttributeString("unit", "millimeter");
        xml.WriteAttributeString("xml", "lang", null, "en-US");
        xml.WriteStartElement("metadata", Core);
        xml.WriteAttributeString("name", "Title");
        xml.WriteString(title);
        xml.WriteEndElement();
        xml.WriteStartElement("resources", Core);
        xml.WriteStartElement("basematerials", Core);
        Attr("id", 1);
        for (var slot = 0; slot < 4; slot++)
        {
            xml.WriteStartElement("base", Core);
            xml.WriteAttributeString("name", $"Filament {slot + 1}");
            xml.WriteAttributeString("displaycolor", swatches[slot]);
            xml.WriteEndElement();
        }
        xml.WriteEndElement();

        for (var i = 0; i < file.Parts.Length; i++)
        {
            var part = file.Parts[i];
            StartObject(i + 2, $"T{part.Slot} {part.Name}");
            Attr("pid", 1);
            Attr("pindex", part.Slot - 1);
            xml.WriteStartElement("mesh", Core);
            xml.WriteStartElement("vertices", Core);
            foreach (var v in part.Mesh.Vertices)
            {
                xml.WriteStartElement("vertex", Core);
                Attr("x", v.X); Attr("y", v.Y); Attr("z", v.Z);
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
            xml.WriteStartElement("triangles", Core);
            foreach (var t in part.Mesh.Triangles)
            {
                xml.WriteStartElement("triangle", Core);
                Attr("v1", t.A); Attr("v2", t.B); Attr("v3", t.C);
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
            xml.WriteEndElement();
            xml.WriteEndElement();
        }

        StartObject(assembly, title);
        xml.WriteStartElement("components", Core);
        for (var i = 0; i < file.Parts.Length; i++)
        {
            xml.WriteStartElement("component", Core);
            Attr("objectid", i + 2);
            xml.WriteEndElement();
        }
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteStartElement("build", Core);
        xml.WriteStartElement("item", Core);
        Attr("objectid", assembly);
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndElement();

        static XElement Setting(string key, string value) =>
            new("metadata", new XAttribute("key", key), new XAttribute("value", value));

        void Attr(string key, double value) =>
            xml.WriteAttributeString(key, value.ToString("0.######", CultureInfo.InvariantCulture));
        void StartObject(int id, string name)
        {
            xml.WriteStartElement("object", Core);
            Attr("id", id);
            xml.WriteAttributeString("type", "model");
            xml.WriteAttributeString("name", name);
        }
    }

    private static void SaveXml(ZipArchive zip, string path, XElement root)
    {
        using var stream = zip.CreateEntry(path, CompressionLevel.Optimal).Open();
        new XDocument(root).Save(stream);
    }

    private static string Guide(TactileModel model)
    {
        static string H(string value) => WebUtility.HtmlEncode(value);
        var title = H(model.Recipe.Source.Title);
        var credits = H(model.Recipe.Source.Credits);
        var material = string.Join("", model.Map.Parts.Select(p => $"<li>{H(p.Name)} · filament {p.Slot}</li>"));
        var notes = string.Join("", model.Notes.Select(n => $"<li>{H(n)}</li>"));
        var reference = model.Map.Parts.Any(part => part.Name == TactilePlan.ReferencePart)
            ? "<p>Find the raised star on the map. Its matching sample is labeled You are here in print and Braille.</p>" : "";
        var square = model.Recipe.Design.Shape == PlateShape.Square;
        var orientation = square
            ? "The raised arrow in the title band points north. The title is printed above the terrain in raised letters and Braille."
            : "Turn the tile so the short edge marker is farthest from you. That edge is north.";
        var keyLocation = square
            ? "Read the samples below the terrain, starting at the top of the left column. A separate copy of the key is also included."
            : "On the separate key, find the clipped upper-left corner and feel the samples down the left edge.";
        return $"""
            <!doctype html>
            <html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width">
            <title>{title} · Tactile print guide</title>

            <main style="font:1.15rem/1.55 system-ui;margin:2rem auto;padding:0 1rem;max-width:48rem"><h1>{title}</h1>
            <p>Nominal scale 1 to {model.Scale:F0}. Set the tile flat with the raised face up. {orientation}</p>
            <h2>Read the tactile key</h2>
            {reference}
            <p>{keyLocation} Uncontracted English Braille identifies each sample to its right, below the raised print label. Roads have a continuous raised rib. Sidewalks have spaced dots. Buildings have a field of diagonal ribs. At a crossing, your finger moves over three short bars as it follows the walking direction. The bars rise above the nearby road and sidewalk textures. A round crossing marker gives the location only. The map may shift a crossing symbol to keep it intact and separate from the reference star, nearby crossings or the tile edge. The key includes the symbols used on this tile.</p>
            <h2>Print map and legend</h2>
            <p>Open each 3MF as one multipart model in OrcaSlicer. Select the Snapmaker U1 profile and verify the named T1–T4 parts against the spools loaded on your printer. Confirm millimeters and 100% scale. Slice with the base down. Compare the slicer’s filament preview to the key before printing.</p>
            <ul>{material}</ul>
            <h2>Source and generalization</h2><p>{credits}</p><ul>{notes}</ul>
            <p>Use this plate for orientation. Verify present street and crossing conditions separately.</p>
            </main></html>
            """;
    }
}
