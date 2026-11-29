# STL Export Tool for ArcGIS Pro

An ArcGIS Pro add-in for exporting 3D scenes to STL and building 3D-printable tactile maps from GIS layers.

## Features

- **Export 3D Scenes to STL**: Export terrain, buildings, and other 3D features from ArcGIS Pro Local Scenes to STL format
- **Automatic Base Generation**: Adds a solid, printable base to exported models using advanced mesh processing
- **Interactive Extent Selection**: Draw export extents directly on the map or use the current view
- **3D Print Ready**: Generates watertight, solid models optimized for 3D printing

## Requirements

- **ArcGIS Pro 3.7** on Windows for version 1.3, tested with ArcGIS Pro 3.7.1
- **.NET 10** Windows Desktop Runtime
- **Local Scene** for scene STL export. Tactile Map works in a 2D map or local scene.

## Installation

### Option 1: Install the packaged add-in

1. Open the [version 1.3 add-in package](STL%20Export%20Tool.esriAddinX) on GitHub and download the raw file.
2. Double-click the `.esriAddinX` file to install
3. Restart ArcGIS Pro if it's currently running

### Option 2: Build from Source

1. Clone this repository:
   ```bash
   git clone https://github.com/PaulGibbs3rd/STL-Export-ArcGIS-Pro.git
   ```

2. Open the solution in Visual Studio 2026 with the ArcGIS Pro 3.7 SDK for .NET

3. Restore NuGet packages:
   ```bash
   dotnet restore
   ```

4. Build the solution:
   ```bash
   dotnet build --configuration Release
   ```

5. The `.esriAddinX` file will be in the `bin/Release/net10.0-windows` folder

6. Double-click the `.esriAddinX` file to install in ArcGIS Pro

## Known Limitations / Planned Enhancements

- **Rotated extents are still exported as a north-aligned bounding box.** ArcGIS Pro's
  `ExportScene3DObjects` / `STLExportSceneContentsFormat.Extent` API only accepts an
  axis-aligned `Envelope`, so any export request - no matter how the extent was drawn -
  physically generates mesh geometry only within a north/south-aligned rectangular
  region. The current "Draw Extent on Map" tool works around this by:
  1. Reading the true rotated rectangle corners from the sketch (via a minimum-area
     bounding rectangle over the drawn points).
  2. Exporting the north-aligned bounding envelope that fully contains the rotated
     rectangle (since that's all the export API will accept).
  3. Cropping/de-rotating the resulting mesh down to the exact rotated footprint
     (`STL_Basifier.CropAndDeRotateMesh`) as a post-process "boolean cut" step.

  This produces a correctly rotated final STL, but requires exporting a larger
  north-aligned area first and is bounded by whatever ArcGIS Pro's exporter is able to
  generate for that larger box.

  **Enhancement idea:** Investigate accepting/exporting an arbitrary 3D volume (e.g. a
  rotated prism or user-defined polygon footprint with a height range) instead of only a
  2D axis-aligned extent, if/when ArcGIS Pro exposes an export API that isn't limited to
  an `Envelope`. Until then, rotated/oriented exports rely on the export-then-crop
  workaround described above.

## Usage

### Opening the Tool

1. Open ArcGIS Pro and create or open a **Local Scene** project
2. Navigate to the **STL Export** tab in the ribbon
3. Click **STL Export Dockpane** to open the tool

### Exporting a Model

1. **Set Export Extent**:
   - **Option A**: Click "Draw Extent" and draw a rectangle on your scene
   - **Option B**: Click "Set from View" to use the current view extent
   - **Option C**: Manually enter coordinates in the Min/Max X/Y fields

2. **Configure Output**:
   - Choose an output folder
   - Enter a filename (`.stl` extension will be added automatically)

3. **Base Generation Options** (Optional):
   - **Add Base**: Check to add a solid base for 3D printing
   - **Base Thickness**: Set the thickness in scene units (typically meters)

4. **Export**:
   - Click **Export** to generate the STL file
   - The tool will automatically add a base if enabled
   - A backup of the original export is saved as `.bak`

## How It Works

### Export Process

1. **Scene Export**: Uses ArcGIS Pro's built-in STL exporter to convert 3D scene content
2. **Base Generation**: Applies one of two methods to add a printable base:
   - **Primary Method**: Extruded base - creates vertical walls from mesh boundary edges
   - **Fallback Method**: Rectangular base - simple box under the mesh
3. **File Management**: Creates backups and safely replaces the original with the enhanced version

### Base Generation Algorithms

The tool uses a sophisticated approach to create 3D-printable bases:

**Extruded Base Method** (Primary):
- Detects vertices at the mesh boundary edges
- Projects these vertices straight down to create base level
- Connects edge vertices to their projections with vertical walls
- Adds a flat bottom surface
- Creates a watertight, solid object

**Rectangular Base Method** (Fallback):
- Creates a simple rectangular box under the entire mesh
- Ensures a flat, stable base for printing
- Used when boundary detection fails

## Project Structure

```
STL Export Tool/
??? Config.daml                 # Add-in configuration and UI definitions
??? Module1.cs                  # Add-in module entry point
??? Dockpane1.xaml             # UI layout (XAML)
??? Dockpane1ViewModel.cs      # Main ViewModel and export logic
??? displayDockpane.cs         # Button command to show dockpane
??? DrawExtentTool.cs          # Interactive extent drawing tool
??? STL_Basifier.cs            # STL base generation algorithms
??? Images/                     # Icons and images
```

## Key Components

### STL_Basifier.cs
Core STL processing engine that:
- Reads binary and ASCII STL files
- Implements mesh analysis algorithms
- Generates printable bases using geometry processing

### Dockpane1ViewModel.cs
Main application logic:
- Manages UI state and data binding
- Coordinates the export workflow
- Integrates ArcGIS Pro API with STL processing

### DrawExtentTool.cs
Custom map tool for interactive extent selection

## Technical Details

- **Language**: C# 12.0
- **Framework**: .NET 10
- **Platform**: ArcGIS Pro SDK
- **UI Framework**: WPF (Windows Presentation Foundation)

## Troubleshooting

### "Export requires a Local Scene" error
**Solution**: Ensure you're working in a Local Scene, not a Global Scene or 2D Map.

### Base generation fails
**Solution**: The tool will automatically try the fallback method. Check that:
- The mesh has valid geometry
- The base thickness is appropriate for your scene units
- That the full map extent is populated, the base 'walks' the edges to create the base and if say for example on city data is present with no elevation surface the base will fail
- If the STL doesn't appear right, try adding Esri's elevation surface to fill in any gaps. 



### Export produces empty file
**Solution**: Verify that:
- There's 3D content within your export extent
- The extent coordinates are valid
- You have write permissions to the output folder

## Contributing

Contributions are welcome! Please:

1. Fork the repository
2. Create a feature branch (`git checkout -b feature/amazing-feature`)
3. Commit your changes (`git commit -m 'Add amazing feature'`)
4. Push to the branch (`git push origin feature/amazing-feature`)
5. Open a Pull Request

## License

This project is licensed under the MIT License 

## Acknowledgments

- Built with the [ArcGIS Pro SDK](https://pro.arcgis.com/en/pro-app/latest/sdk/)
- Inspired by the need for better 3D GIS to 3D printing workflows

## Support

For issues, questions, or suggestions:
- Open an [Issue](../../issues)
- Check existing [Discussions](../../discussions)

## Author

**Paul** ([@PaulGibbs3rd](https://github.com/PaulGibbs3rd))

## Version History

### Version 1.3

- Square tactile maps with terrain, raised print and Braille, a north arrow, and an integrated tactile key.
- Configurable filament slots, crossing alignment, and an editable reference star.
- Built-in Seattle recipes for the Braille Library and Pioneer Square.

### Version 1.0.0
- Initial release
- STL export with base generation
- Interactive extent selection
- Automatic base generation with fallback methods



## Tactile Map and four-toolhead 3MF

Open **STL Export → Tactile Map**. Choose **Braille Library** for the Day 28 square tile or **Pioneer Square** for a second built-in example. Both recipes contain their features and sampled terrain. [Day 28 Touch walkthrough, slicer preview, and sample 3MF](https://paulgibbs3rd.github.io/30DayMapChallenge2026/day28/)

### Data for a new map

For a new location, provide at least **one queryable feature layer** with a defined spatial reference. Use separate role-ready feature layers when possible. A file geodatabase or a queryable feature service works. The built-in Seattle samples already contain their features and terrain.

| Layer | ArcGIS Pro input | Use |
| --- | --- | --- |
| Roads | Polyline centerlines | Use for the road network. Centerlines also help orient crossings that are supplied as points. |
| Sidewalks | Polylines | Use mapped pedestrian lines. Add both sides of a street when you want the print to show both. |
| Buildings | Footprint polygons | Use actual footprints. Print relief is configurable, so source building heights are optional. |
| Marked crossings | Polylines or points | Optional. Lines should follow the pedestrian travel direction. Points give locations. A crossed-street name such as `ONSTREET` and nearby roads help infer the direction. |
| Terrain | Single-band elevation raster or Scene Ground | Optional for a flat plate and needed for terrain relief. Use valid elevation values across the print area and set the source’s vertical units. |
| You are here | One reference point or manual placement | Optional. Use a point at the entrance or landmark inside the print area, or place the star on the 3D preview. |

Separate role-ready layers are the simplest setup. A file geodatabase or a queryable feature service works. For Overture, extract the local building footprints and transportation lines and load them into ArcGIS Pro as feature layers. If you use a shared transportation layer, expose the scalar `subtype`, `class`, and `subclass` fields for filtering, or use an explicit `tactile_role` field. Materialize sidewalk and crossing spans as their own geometries before loading them. Use known crossing or sidewalk inventories when coverage matters. [Overture transportation schema](https://docs.overturemaps.org/schema/reference/transportation/segment/)

### Build and export

1. Open a 2D map or local scene containing the source layers. Click **Refresh layers** and assign the layers to the roles. Select an elevation source and units for terrain, or use **Flat**. Enter a title and source credits.
2. Click **Draw print area** and drag a rectangle around a small group of blocks. Click **Build from drawn area**. Clear the selection to use the current map extent again.
3. Choose **Square**, **Hexagon**, or **Rectangle** and set the plate dimensions in millimeters. At 1× terrain exaggeration, vertical terrain uses the horizontal map scale. The plate has a flat underside and the legend has a level base.
4. Preview the model and reference star. Change role widths, relief, and filament slots and click **Apply plate and role edits**. Select a building to shift, trim, or omit it. Use **Measure gap** to check spacing and **Undo** or **Redo** to compare edits.
5. Review the clearance notes. Check **I reviewed the current model** and click **Export STL, 3MF and legend**. The export also includes the editable recipe, a manifest, and a print guide. Saved recipes carry their sampled elevation grid. Rebuild against the original terrain source if a changed print area needs additional elevation coverage.
6. Use the multipart 3MF for four-toolhead printing. In OrcaSlicer, choose the Snapmaker U1 profile, check the T1–T4 assignments against the loaded spools, and inspect the sliced layers. Use the STL for a single-material mesh.


The Braille Library example is centered at the Washington Talking Book & Braille Library in Seattle. Draw a print area around the landmark and build it with the **Library entrance reference** point layer selected, or rebuild with the georeferenced star from the library example. A saved map reference stays at the same geographic location when the extent changes. If the location falls outside the tile or too close to its edge, the pane reports that before export. To set a reference on another tile, choose **Place star** and click its position in the preview. The key includes a matching star labeled **You are here** in print and Braille. **Clear star** removes it, and the saved recipe preserves the reference location.

The **Square** layout prints the title in raised type and uncontracted Unified English Braille, a north arrow, and a two-column touch key on the same plate. The library sample uses a 250 mm square. The separate printable key is also included in the export.

The map and tactile key use a continuous road rib, spaced sidewalk dots, diagonal building ribs and three transverse crossing bars. The key includes domed dots in uncontracted Unified English Braille below each raised print label. Crossing lines supply the walking direction. Point crossings use nearby road geometry and the crossed street name when available. Crossings reserve space before the road, sidewalk and building textures. If they conflict with the reference star, each other or the edge, the add-in shifts their complete symbols locally and reports the displacement. Crossing relief stays above the road and sidewalk textures. A tile that cannot fit all its crossing symbols needs a smaller extent, larger plate or narrower crossing bars. A round symbol in the map and key indicates a crossing with uncertain direction. To correct an individual crossing, select it on the tile or in the object list, enter its walking bearing in degrees clockwise from tile north, and apply the edit. Leave the bearing blank for automatic alignment.

The 3MF contains both standard material properties and Orca part-slot assignments. It uses the selected profile in your slicer for printer and filament settings. Each STL is a closed single-material exterior. Scene STL export and Add Base to STL have their existing commands.

The library sample was verified in the add-in preview and exported as a closed mesh. The four-part 3MF was sliced in OrcaSlicer with a Snapmaker U1 profile and a 0.4 mm nozzle. Physical print quality and tactile readability still need testing.

[USGS 3DEP elevation data](https://www.usgs.gov/news/technical-announcement/new-elevation-map-service-available-usgs-3d-elevation-program) · [Overture transportation schema](https://docs.overturemaps.org/schema/reference/transportation/segment/) · [3MF specification](https://3mf.io/spec/) · [Snapmaker U1](https://www.snapmaker.com/en-US/snapmaker-u1/specs)
