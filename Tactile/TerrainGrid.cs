using System;
using System.Linq;

namespace STL_Export_Tool.Tactile;

internal record TerrainGrid(string Source, double XMin, double YMin, double XMax, double YMax,
    int Columns, int Rows, double[] Elevations)
{
    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Source) || Columns is < 2 or > 128 || Rows is < 2 or > 128 ||
            Elevations?.Length != Columns * Rows ||
            !double.IsFinite(XMin) || !double.IsFinite(YMin) || !double.IsFinite(XMax) || !double.IsFinite(YMax) ||
            !(XMin < XMax) || !(YMin < YMax) || Elevations.Any(z => !double.IsFinite(z)))
            throw new InvalidOperationException("The elevation grid is incomplete or invalid.");
    }

    internal double Height(double x, double y)
    {
        var column = Math.Clamp((x - XMin) / (XMax - XMin) * (Columns - 1), 0, Columns - 1);
        var row = Math.Clamp((y - YMin) / (YMax - YMin) * (Rows - 1), 0, Rows - 1);
        var c = Math.Min((int)column, Columns - 2);
        var r = Math.Min((int)row, Rows - 2);
        var index = r * Columns + c;
        var fx = column - c;
        var sy = Elevations[index] + (Elevations[index + 1] - Elevations[index]) * fx;
        var ny = Elevations[index + Columns] + (Elevations[index + Columns + 1] - Elevations[index + Columns]) * fx;
        return sy + (ny - sy) * (row - r);
    }
}
