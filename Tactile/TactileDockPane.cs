using System;
using ArcGIS.Core.Geometry;
using ArcGIS.Desktop.Framework;
using ArcGIS.Desktop.Framework.Contracts;

namespace STL_Export_Tool.Tactile;

internal record TactileArea(Envelope Extent, string MapUri);

internal class TactileDockPane : DockPane
{
    protected TactileDockPane() { }

    internal TactileArea Area { get; private set; }
    internal event Action AreaChanged;

    internal void SetArea(TactileArea area)
    {
        Area = area;
        AreaChanged?.Invoke();
    }

    internal static TactileDockPane Find() =>
        FrameworkApplication.DockPaneManager.Find("STL_Export_Tool_TactilePane") as TactileDockPane;

    internal static void Show() => Find()?.Activate();
}

internal sealed class ShowTactilePane : Button
{
    protected override void OnClick() => TactileDockPane.Show();
}
