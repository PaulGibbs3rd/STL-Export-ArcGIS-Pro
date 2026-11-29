using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using ArcGIS.Desktop.Framework;
using ArcGIS.Desktop.Mapping;
using Microsoft.Win32;
using NetTopologySuite.Geometries;

namespace STL_Export_Tool.Tactile;

public partial class TactilePaneView : UserControl
{
    private readonly Stack<TactileRecipe> _undo = new();
    private readonly Stack<TactileRecipe> _redo = new();
    private TactileModel _model;
    private TactileDockPane _dockPane;
    private string _layerMapUri;
    private bool _areaNeedsBuild;
    private bool _filling = true;
    private bool _busy;
    private bool _dirty;
    private bool _placingStar;
    private double _azimuth = -56, _elevation = 47, _zoom = 1;
    private Point3D _center;
    private double _size;
    private System.Windows.Point? _dragStart;
    private ModelVisual3D _selectionOverlay;

    public TactilePaneView()
    {
        InitializeComponent();
        Fill(PlateDesign.Default);
        SetButtons();
        Loaded += async (_, _) =>
        {
            _dockPane = DataContext as TactileDockPane ?? TactileDockPane.Find();
            if (_dockPane != null) _dockPane.AreaChanged += OnAreaChanged;
            RefreshArea();
            await Run(RefreshLayers);
        };
        Unloaded += (_, _) =>
        {
            if (_dockPane != null) _dockPane.AreaChanged -= OnAreaChanged;
        };
        SizeChanged += (_, e) => ArrangePanels(e.NewSize.Width >= 550);
    }

    private void ArrangePanels(bool sideBySide)
    {
        if (sideBySide == (PanelSplitter.ResizeDirection == GridResizeDirection.Columns)) return;

        SettingsColumn.Width = sideBySide ? new GridLength(300) : new GridLength(1, GridUnitType.Star);
        SplitterColumn.Width = new GridLength(sideBySide ? 7 : 0);
        PreviewColumn.Width = sideBySide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        SplitterRow.Height = new GridLength(sideBySide ? 0 : 7);
        SettingsRow.Height = sideBySide ? new GridLength(0) : new GridLength(2, GridUnitType.Star);

        Grid.SetRow(SettingsPanel, sideBySide ? 0 : 2);
        Grid.SetRow(PanelSplitter, sideBySide ? 0 : 1);
        Grid.SetColumn(PanelSplitter, sideBySide ? 1 : 0);
        Grid.SetColumn(PreviewPanel, sideBySide ? 2 : 0);
        PanelSplitter.ResizeDirection = sideBySide ? GridResizeDirection.Columns : GridResizeDirection.Rows;
        PreviewPanel.Margin = sideBySide ? new Thickness(8, 0, 0, 0) : new Thickness(0, 0, 0, 4);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await Run(RefreshLayers);
    private async Task RefreshLayers()
    {
        var (mapUri, credits, layers, points, elevations) = await ProTactileSource.Layers();
        var sameMap = mapUri != null && _layerMapUri == mapUri;
        if (!sameMap && !string.IsNullOrWhiteSpace(credits)) SourceCredits.Text = credits;
        var existingTerrain = sameMap ? TerrainLayer.SelectedItem as ElevationInput : null;
        var referenceUri = sameMap ? (ReferenceLayer.SelectedItem as FeatureLayer)?.URI : null;
        _layerMapUri = mapUri;
        ReferenceLayer.ItemsSource = new FeatureLayer[] { null }.Concat(points);
        ReferenceLayer.SelectedItem = sameMap ? points.FirstOrDefault(point => point.URI == referenceUri)
            : points.FirstOrDefault(point => point.Name.Contains("reference", StringComparison.OrdinalIgnoreCase));
        TerrainLayer.ItemsSource = elevations;
        TerrainLayer.SelectedItem = elevations.FirstOrDefault(input => input == existingTerrain)
            ?? elevations.FirstOrDefault(input => input.Ground != null)
            ?? elevations.FirstOrDefault(input => input.Raster != null && input.Label.Contains(" DEM", StringComparison.OrdinalIgnoreCase))
            ?? ElevationInput.Flat;
        foreach (var (role, control) in LayerSelectors())
        {
            var existing = (control.SelectedItem as FeatureLayer)?.URI;
            control.ItemsSource = new FeatureLayer[] { null }.Concat(layers);
            control.SelectedItem = layers.FirstOrDefault(x => x.URI == existing)
                ?? layers.FirstOrDefault(x => x.Name.Contains(role.ToString().TrimEnd('s'),
                    StringComparison.OrdinalIgnoreCase));
        }
        Status.Text = layers.Length == 0 ? "Open a map or load a saved recipe." : $"Found {layers.Length} feature layers.";
    }

    private IEnumerable<(Role Role, ComboBox Control)> LayerSelectors()
    {
        yield return (Role.Roads, RoadLayer);
        yield return (Role.Sidewalks, SidewalkLayer);
        yield return (Role.Buildings, BuildingLayer);
        yield return (Role.Crossings, CrossingLayer);
    }

    private async void Pick_Click(object sender, RoutedEventArgs e)
    {
        if (MapView.Active == null)
        {
            Status.Text = "Open a map or scene before drawing a print area.";
            return;
        }
        await FrameworkApplication.SetCurrentToolAsync(PickTactileArea.Id);
        PrintAreaStatus.Text = "Drag a rectangle around the area you want to print.";
    }

    private void ClearArea_Click(object sender, RoutedEventArgs e) => _dockPane?.SetArea(null);

    private void RefreshArea()
    {
        var hasSketch = _dockPane?.Area != null;
        ClearArea.IsEnabled = hasSketch;
        BuildButton.Content = hasSketch ? "Build from drawn area" : "Build from current extent";
        PrintAreaStatus.Text = hasSketch ? "Using the drawn print area." : "Using the current map extent.";
    }

    private void OnAreaChanged()
    {
        RefreshArea();
        _areaNeedsBuild = _model != null;
        Unapprove();
    }

    private async void Load_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (_layerMapUri != MapView.Active?.Map?.URI)
            await RefreshLayers();
        var design = ReadDesign();
        var layers = LayerSelectors().Where(x => x.Control.SelectedItem is FeatureLayer)
            .ToDictionary(x => x.Role, x => (FeatureLayer)x.Control.SelectedItem);
        var metersPerUnit = TerrainUnits.SelectedIndex switch { 1 => .3048, 2 => 1200d / 3937, _ => 1 };
        Status.Text = "Reading map layers and elevation…";
        var (source, reference) = await ProTactileSource.Read(MapTitle.Text, SourceCredits.Text, layers, design,
            TerrainLayer.SelectedItem as ElevationInput, metersPerUnit, _dockPane?.Area,
            ReferenceLayer.SelectedItem as FeatureLayer, _model?.Recipe);
        await OpenModel(new TactileRecipe(source, design, new(), reference));
    });

    private async void Open_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var dialog = new OpenFileDialog { Filter = "Tactile recipe (*.json)|*.json" };
        if (dialog.ShowDialog() != true) return;
        var recipe = JsonSerializer.Deserialize<TactileRecipe>(await File.ReadAllTextAsync(dialog.FileName))
            ?? throw new IOException("The file contains no tactile recipe.");
        await OpenModel(recipe);
    });

    private async void Sample_Click(object sender, RoutedEventArgs e) => await Run(() => OpenSample("Seattle"));
    private async void Library_Click(object sender, RoutedEventArgs e) => await Run(() => OpenSample("SeattleBrailleLibrary"));

    private async Task OpenSample(string name)
    {
        await using var sample = typeof(TactilePaneView).Assembly.GetManifestResourceStream($"STL_Export_Tool.Tactile.{name}")
            ?? throw new IOException("The sample is missing from this add-in.");
        var recipe = await JsonSerializer.DeserializeAsync<TactileRecipe>(sample)
            ?? throw new IOException("The sample could not be read.");
        await OpenModel(recipe);
    }
    private async Task OpenModel(TactileRecipe recipe)
    {
        await Rebuild(recipe);
        _areaNeedsBuild = false;
        _undo.Clear();
        _redo.Clear();
        SourceCredits.Text = recipe.Source.Credits;
        Objects.ItemsSource = recipe.Source.Features
            .OrderBy(f => f.Role).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => new ObjectRow(f.Id, f.Role, $"{f.Role} · {f.Name}")).ToArray();
    }

    private async void ApplyDesign_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var current = RequireModel().Recipe;
        await Apply(current with { Design = ReadDesign() });
    });

    private async void ApplyObject_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var current = RequireModel().Recipe;
        var selected = Objects.SelectedItem as ObjectRow ?? throw new InvalidOperationException("Select an object.");
        var feature = current.Source.Features.Single(f => f.Id == selected.Id);
        double? bearing = feature.Role == Role.Crossings && !string.IsNullOrWhiteSpace(WalkingBearing.Text)
            ? Number(WalkingBearing) : null;
        var edit = new FeatureEdit(Omit.IsChecked == true, Number(ShiftX), Number(ShiftY), Number(Trim), bearing);
        if (feature.Role is Role.Roads or Role.Sidewalks or Role.Crossings && (edit.OffsetX != 0 || edit.OffsetY != 0))
            throw new InvalidOperationException("Move buildings in the print editor. Edit connected line positions in the source data.");
        if (feature.Role != Role.Buildings && edit.Trim != 0)
            throw new InvalidOperationException("Edge trim is for building footprints.");
        var edits = new Dictionary<string, FeatureEdit>(current.Edits) { [selected.Id] = edit };
        await Apply(current with { Design = ReadDesign(), Edits = edits });
    });

    private async Task Apply(TactileRecipe next)
    {
        var previous = RequireModel().Recipe;
        await Rebuild(next with { Source = next.Source with { Title = MapTitle.Text.Trim() } });
        _undo.Push(previous);
        _redo.Clear();
    }

    private async void Undo_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (_undo.Count == 0) return;
        var current = RequireModel().Recipe;
        await Rebuild(_undo.Peek());
        _undo.Pop();
        _redo.Push(current);
    });

    private async void Redo_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (_redo.Count == 0) return;
        var current = RequireModel().Recipe;
        await Rebuild(_redo.Peek());
        _redo.Pop();
        _undo.Push(current);
    });

    private async void Save_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var model = RequireModel();
        var dialog = new SaveFileDialog { Filter = "Tactile recipe (*.json)|*.json", FileName = "tactile-design.json" };
        if (dialog.ShowDialog() == true)
            await File.WriteAllTextAsync(dialog.FileName, JsonSerializer.Serialize(model.Recipe, PrintPackage.JsonOptions));
    });

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_dirty || _areaNeedsBuild || Approve.IsChecked != true) return;
        await Run(async () =>
        {
            var model = RequireModel();
            var dialog = new OpenFolderDialog { Title = "Select a parent folder for the new print package" };
            if (dialog.ShowDialog() != true) return;
            var safe = string.Concat(model.Recipe.Source.Title.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c))
                .Trim(' ', '.');
            if (string.IsNullOrWhiteSpace(safe)) safe = "tactile-map";
            var target = Path.Combine(dialog.FolderName, safe + "-print");
            await Task.Run(() => PrintPackage.Save(model, target));
            Status.Text = $"Exported map, legend and editable recipe to {target}";
        });
    }

    private async Task Run(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        IsEnabled = false;
        SetButtons();
        try { await action(); }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { _busy = false; IsEnabled = true; SetButtons(); }
    }

    private async Task Rebuild(TactileRecipe recipe)
    {
        Unapprove();
        SetStarPlacement(false);
        Status.Text = "Building the solid map and legend…";
        var model = await Task.Run(() => TactilePlan.Build(recipe));
        _model = model;
        _dirty = false;
        Fill(recipe.Design);
        MapTitle.Text = recipe.Source.Title;
        FillObject();
        Render();
        Status.Text = $"1:{model.Scale:F0} · {model.Map.Exterior.Vertices.Max(v => v.X):F1} × "
            + $"{model.Map.Exterior.Vertices.Max(v => v.Y):F1} mm"
            + (model.Notes.Length == 0 ? "" : Environment.NewLine + string.Join(Environment.NewLine, model.Notes));
    }

    private TactileModel RequireModel() => _model ?? throw new InvalidOperationException("Build or open a map first.");
    private static double Number(TextBox field) =>
        double.TryParse(field.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value)
            ? value : throw new InvalidOperationException($"Enter a number in the {field.Name} field.");

    private PlateDesign ReadDesign()
    {
        StylesGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        StylesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var shape = (PlateShape)Shape.SelectedIndex;
        var width = Number(PlateWidth);
        return new(shape, width, shape == PlateShape.Square ? width : Number(PlateHeight),
            Number(BaseThickness), Number(PlateMargin), Number(PlateClearance),
            Colors.Text.Split(',', StringSplitOptions.TrimEntries),
            StylesGrid.Items.OfType<StyleRow>().Select(x => new MarkStyle(x.Role, x.Width, x.Relief, x.Slot)).ToArray(),
            Number(TerrainExaggeration));
    }

    private void Fill(PlateDesign d)
    {
        _filling = true;
        Shape.SelectedIndex = (int)d.Shape;
        PlateWidth.Text = d.Width.ToString(CultureInfo.CurrentCulture);
        PlateHeight.IsEnabled = d.Shape == PlateShape.Rectangle;
        PlateHeight.Text = (d.Shape == PlateShape.Square ? d.Width : d.Height).ToString(CultureInfo.CurrentCulture);
        BaseThickness.Text = d.Thickness.ToString(CultureInfo.CurrentCulture);
        PlateMargin.Text = d.Margin.ToString(CultureInfo.CurrentCulture);
        PlateClearance.Text = d.Clearance.ToString(CultureInfo.CurrentCulture);
        TerrainExaggeration.Text = d.TerrainExaggeration.ToString(CultureInfo.CurrentCulture);
        Colors.Text = string.Join(", ", d.Swatches);
        StylesGrid.ItemsSource = d.Styles.Select(x => new StyleRow(x)).ToArray();
        _filling = false;
    }

    private void ObjectChanged(object sender, SelectionChangedEventArgs e)
    {
        FillObject();
        HighlightSelection();
    }
    private void ShapeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_filling) return;
        PlateHeight.IsEnabled = Shape.SelectedIndex == (int)PlateShape.Rectangle;
        if (Shape.SelectedIndex == (int)PlateShape.Square &&
            double.TryParse(PlateWidth.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var width) &&
            width < SquareMapLayout.MinimumWidth)
            PlateWidth.Text = SquareMapLayout.DefaultWidth.ToString(CultureInfo.CurrentCulture);
        Change();
    }

    private void ObjectEditChanged(object sender, RoutedEventArgs e) => Change();
    private void SettingsChanged(object sender, RoutedEventArgs e) => Change();
    private void StyleChanged(object sender, DataGridCellEditEndingEventArgs e) => Change();
    private void ApprovalChanged(object sender, RoutedEventArgs e) => SetButtons();
    private void ShowLegendChanged(object sender, RoutedEventArgs e)
    {
        if (ShowLegend.IsChecked == true && _placingStar) SetStarPlacement(false);
        Render();
    }

    private void PlaceStar_Click(object sender, RoutedEventArgs e)
    {
        if (_model == null) return;
        ShowLegend.IsChecked = false;
        SetStarPlacement(!_placingStar);
        Status.Text = _placingStar ? "Click the tile to place the reference star." : "Reference star placement canceled.";
    }

    private async void ClearStar_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var current = RequireModel().Recipe;
        await Apply(current with { Design = ReadDesign(), Reference = null });
        ReferenceLayer.SelectedItem = null;
    });

    private void SetStarPlacement(bool active)
    {
        _placingStar = active;
        PlaceStar.Content = active ? "Cancel placement" : "Place star";
        ModelView.Cursor = active ? Cursors.Cross : null;
    }

    private void FillObject()
    {
        var row = Objects?.SelectedItem as ObjectRow;
        if (BearingPanel != null)
            BearingPanel.Visibility = row?.Role == Role.Crossings ? Visibility.Visible : Visibility.Collapsed;
        if (row == null || _model == null) return;
        var edit = _model.Recipe.Edits.GetValueOrDefault(row.Id, new FeatureEdit());
        _filling = true;
        ShiftX.Text = edit.OffsetX.ToString(CultureInfo.CurrentCulture);
        ShiftY.Text = edit.OffsetY.ToString(CultureInfo.CurrentCulture);
        Trim.Text = edit.Trim.ToString(CultureInfo.CurrentCulture);
        WalkingBearing.Text = edit.WalkingBearing?.ToString(CultureInfo.CurrentCulture) ?? "";
        Omit.IsChecked = edit.Omitted;
        _filling = false;
    }

    private void Change()
    {
        if (_filling || _busy || _model == null) return;
        _dirty = true;
        Unapprove();
        Status.Text = "Apply your changes to rebuild the print model.";
    }

    private void Unapprove()
    {
        if (Approve != null) Approve.IsChecked = false;
        SetButtons();
    }

    private void SetButtons()
    {
        if (ExportButton == null) return;
        Approve.IsEnabled = _model != null && !_busy && !_dirty && !_areaNeedsBuild;
        ExportButton.IsEnabled = Approve.IsEnabled && Approve.IsChecked == true;
        SaveButton.IsEnabled = _model != null && !_busy && !_dirty && !_areaNeedsBuild;
        UndoButton.IsEnabled = !_busy && _undo.Count > 0;
        RedoButton.IsEnabled = !_busy && _redo.Count > 0;
        PlaceStar.IsEnabled = _model != null && !_busy;
        ClearStar.IsEnabled = _model?.Recipe.Reference != null && !_busy;
    }

    private void Measure_Click(object sender, RoutedEventArgs e)
    {
        var selected = Objects.SelectedItem as ObjectRow;
        var target = _model?.Footprints.FirstOrDefault(x => x.Id == selected?.Id);
        if (target == null) { Status.Text = "Select a visible object first."; return; }
        var nearest = _model.Footprints.Where(x => x.Role != target.Role)
            .Select(x => (x.Role, Gap: target.Footprint.Distance(x.Footprint)))
            .OrderBy(x => x.Gap).FirstOrDefault();
        Status.Text = nearest.Role == Role.Base ? "No other visible feature class." :
            $"Closest other role is {nearest.Role}, {nearest.Gap:F2} mm edge to edge.";
    }

    private void Render()
    {
        if (_model == null || ModelView == null) return;
        var current = ShowLegend.IsChecked == true ? _model.Legend : _model.Map;
        var group = new Model3DGroup();
        group.Children.Add(new AmbientLight(Color.FromRgb(158, 158, 158)));
        group.Children.Add(new DirectionalLight(System.Windows.Media.Colors.White, new Vector3D(1, 2, -4)));
        foreach (var part in current.Parts)
        {
            var geometry = new MeshGeometry3D();
            foreach (var v in part.Mesh.Vertices) geometry.Positions.Add(new Point3D(v.X, v.Y, v.Z));
            foreach (var f in part.Mesh.Triangles)
            {
                geometry.TriangleIndices.Add(f.A); geometry.TriangleIndices.Add(f.B); geometry.TriangleIndices.Add(f.C);
            }
            var color = (Color)ColorConverter.ConvertFromString(_model.Recipe.Design.Swatches[part.Slot - 1]);
            var material = new DiffuseMaterial(new SolidColorBrush(color));
            var view = new GeometryModel3D(geometry, material);
            view.Freeze();
            group.Children.Add(view);
        }
        ModelView.Children.Clear();
        ModelView.Children.Add(new ModelVisual3D { Content = group });
        _selectionOverlay = new ModelVisual3D();
        ModelView.Children.Add(_selectionOverlay);
        HighlightSelection();
        var xs = current.Exterior.Vertices.Max(v => v.X);
        var ys = current.Exterior.Vertices.Max(v => v.Y);
        _center = new Point3D(xs / 2, ys / 2, current.Exterior.Vertices.Max(v => v.Z) / 2);
        _size = Math.Max(xs, ys);
        UpdateCamera();
    }

    private void HighlightSelection()
    {
        if (_selectionOverlay == null) return;
        _selectionOverlay.Content = null;
        if (_model == null || ShowLegend.IsChecked == true || Objects.SelectedItem is not ObjectRow row) return;
        var selected = _model.Footprints.FirstOrDefault(f => f.Id == row.Id);
        if (selected == null) return;
        var design = _model.Recipe.Design;
        var relief = selected.Role == Role.Crossings ? TactilePlan.CrossingHeight(design)
            : design.Styles.Single(style => style.Role == selected.Role).Relief;
        var z = _model.Recipe.Design.Thickness + relief + .07;
        var mesh = new MeshGeometry3D();
        foreach (var polygon in TactilePlan.Polygons(selected.Footprint))
        {
            Outline(polygon.ExteriorRing);
            for (var i = 0; i < polygon.NumInteriorRings; i++) Outline(polygon.GetInteriorRingN(i));
        }
        var paint = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(255, 200, 58)));
        var model = new GeometryModel3D(mesh, paint) { BackMaterial = paint };
        model.Freeze();
        _selectionOverlay.Content = model;

        Point3D OnSurface(double x, double y) =>
            new(x, y, z + (_model.TerrainHeight?.Invoke(new Vertex(x, y, 0)) ?? 0));

        void Outline(LineString ring)
        {
            var coordinates = ring.Coordinates;
            for (var i = 1; i < coordinates.Length; i++)
            {
                var a = coordinates[i - 1];
                var b = coordinates[i];
                var dx = b.X - a.X;
                var dy = b.Y - a.Y;
                var length = Math.Sqrt(dx * dx + dy * dy);
                if (length < .001) continue;
                var x = -.22 * dy / length;
                var y = .22 * dx / length;
                var steps = _model.TerrainHeight == null ? 1 : (int)Math.Ceiling(length / 3);
                for (var step = 0; step < steps; step++)
                {
                    var start = (double)step / steps;
                    var end = (step + 1d) / steps;
                    var index = mesh.Positions.Count;
                    mesh.Positions.Add(OnSurface(a.X + dx * start + x, a.Y + dy * start + y));
                    mesh.Positions.Add(OnSurface(a.X + dx * start - x, a.Y + dy * start - y));
                    mesh.Positions.Add(OnSurface(a.X + dx * end - x, a.Y + dy * end - y));
                    mesh.Positions.Add(OnSurface(a.X + dx * end + x, a.Y + dy * end + y));
                    foreach (var local in new[] { 0, 1, 2, 0, 2, 3 }) mesh.TriangleIndices.Add(index + local);
                }
            }
        }
    }
    private void UpdateCamera()
    {
        if (_size <= 0) return;
        var a = _azimuth * Math.PI / 180;
        var e = _elevation * Math.PI / 180;
        var offset = 3 * _size * new Vector3D(Math.Cos(a) * Math.Cos(e), Math.Sin(a) * Math.Cos(e), Math.Sin(e));
        ModelView.Camera = new OrthographicCamera(_center + offset, -offset, new Vector3D(0, 0, 1), _size * 1.35 / _zoom);
    }

    private void Top_Click(object sender, RoutedEventArgs e) { _azimuth = -90; _elevation = 89.9; _zoom = 1; UpdateCamera(); }
    private void Side_Click(object sender, RoutedEventArgs e) { _azimuth = -90; _elevation = 0; _zoom = 1; UpdateCamera(); }
    private void Iso_Click(object sender, RoutedEventArgs e) { _azimuth = -56; _elevation = 47; _zoom = 1; UpdateCamera(); }
    private void RotateStart(object sender, MouseButtonEventArgs e) { _dragStart = e.GetPosition(ModelView); ModelView.CaptureMouse(); }
    private void RotateEnd(object sender, MouseButtonEventArgs e) { _dragStart = null; ModelView.ReleaseMouseCapture(); }
    private void RotateMove(object sender, MouseEventArgs e)
    {
        if (_dragStart == null) return;
        var p = e.GetPosition(ModelView);
        var d = p - _dragStart.Value;
        _azimuth += d.X * .65;
        _elevation = Math.Clamp(_elevation + d.Y * .65, 0, 89.9);
        _dragStart = p;
        UpdateCamera();
    }

    private void ViewportZoom(object sender, MouseWheelEventArgs e)
    {
        _zoom = Math.Clamp(_zoom * Math.Pow(1.16, e.Delta / 120d), .5, 6);
        UpdateCamera();
        e.Handled = true;
    }

    private async void ViewportPick(object sender, MouseButtonEventArgs e)
    {
        if (_model == null || ShowLegend.IsChecked == true || _busy) return;
        RayMeshGeometry3DHitTestResult hit = null;
        VisualTreeHelper.HitTest(ModelView, null, result =>
        {
            if (result is RayMeshGeometry3DHitTestResult meshHit && meshHit.VisualHit != _selectionOverlay &&
                (hit == null || meshHit.DistanceToRayOrigin < hit.DistanceToRayOrigin))
                hit = meshHit;
            return HitTestResultBehavior.Continue;
        }, new PointHitTestParameters(e.GetPosition(ModelView)));
        if (hit == null) return;
        if (_placingStar)
        {
            e.Handled = true;
            await Run(async () =>
            {
                var current = RequireModel().Recipe;
                var reference = TactilePlan.ReferenceAt(current, hit.PointHit.X, hit.PointHit.Y);
                await Apply(current with { Design = ReadDesign(), Reference = reference });
                ReferenceLayer.SelectedItem = null;
            });
            return;
        }
        var p = TactilePlan.Factory.CreatePoint(new Coordinate(hit.PointHit.X, hit.PointHit.Y));
        var id = _model.Footprints
            .Where(x => x.Footprint.Covers(p))
            .OrderBy(x => x.Footprint.Area)
            .FirstOrDefault()?.Id;
        if (id != null) Objects.SelectedItem = Objects.Items.OfType<ObjectRow>().First(x => x.Id == id);
    }

    private record ObjectRow(string Id, Role Role, string Label);
    private sealed class StyleRow
    {
        public Role Role { get; }
        public double Width { get; set; }
        public double Relief { get; set; }
        public int Slot { get; set; }
        public StyleRow(MarkStyle style)
        {
            Role = style.Role; Width = style.Width; Relief = style.Relief; Slot = style.Slot;
        }
    }
}
