using System.Threading.Tasks;
using System.Windows;
using ArcGIS.Core.Geometry;
using ArcGIS.Desktop.Mapping;

namespace STL_Export_Tool.Tactile;

internal sealed class PickTactileArea : MapTool
{
    internal const string Id = "STL_Export_Tool_PickTactileArea";

    public PickTactileArea()
    {
        IsSketchTool = true;
        SketchType = SketchGeometryType.Rectangle;
        SketchOutputMode = SketchOutputMode.Map;
        CompleteSketchOnMouseUp = true;
    }

    protected override async Task<bool> OnSketchCompleteAsync(Geometry geometry)
    {
        var extent = geometry?.Extent;
        var view = ActiveMapView;
        if (view == null || extent == null || extent.IsEmpty || extent.Width <= 0 || extent.Height <= 0)
            return false;

        var selection = new TactileArea(extent, view.Map.URI);
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            var pane = TactileDockPane.Find();
            pane?.SetArea(selection);
            pane?.Activate();
        });
        return true;
    }
}
