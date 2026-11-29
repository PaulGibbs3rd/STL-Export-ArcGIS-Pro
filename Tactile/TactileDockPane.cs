using ArcGIS.Desktop.Framework;
using ArcGIS.Desktop.Framework.Contracts;

namespace STL_Export_Tool.Tactile;

internal class TactileDockPane : DockPane
{
    protected TactileDockPane() { }

    internal static void Show() =>
        FrameworkApplication.DockPaneManager.Find("STL_Export_Tool_TactilePane")?.Activate();
}

internal sealed class ShowTactilePane : Button
{
    protected override void OnClick() => TactileDockPane.Show();
}
