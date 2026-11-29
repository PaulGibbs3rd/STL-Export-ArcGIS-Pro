using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace STL_Export_Tool.Tactile;

internal record SquareMapLayout(double Width, string[] TitleLines, double MapTop)
{
    internal const double MinimumWidth = 236;
    internal const double DefaultWidth = 250;
    internal const double MapBottom = 59;
    private const double TerrainTransition = 4;
    private const double TitlePitch = 20.5;
    private const double TitleInset = 8;
    private const double ArrowLane = 41;

    internal static SquareMapLayout Create(double width, string title)
    {
        var clean = Regex.Replace((title ?? "").Replace("&", " and "), @"[^A-Za-z0-9 ,.'-]", " ").Trim();
        if (!clean.Any(char.IsLetterOrDigit)) clean = "Tactile map";
        int capacity = (int)((width - TitleInset - ArrowLane) / LegendBraille.CellPitch);
        var lines = new List<string>();
        string line = "";
        foreach (string word in clean.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (LegendBraille.Transcribe(word).Length > capacity)
                throw new InvalidOperationException("Shorten the title so its longest word fits on the square tile.");
            string candidate = line.Length == 0 ? word : line + " " + word;
            if (LegendBraille.Transcribe(candidate).Length <= capacity)
                line = candidate;
            else
            {
                lines.Add(line);
                line = word;
            }
        }
        lines.Add(line);
        double headerDepth = Math.Max(44, 27 + (lines.Count - 1) * TitlePitch);
        if (width - headerDepth - MapBottom < 110)
            throw new InvalidOperationException("Shorten the title to leave room for the terrain and touch legend.");
        return new(width, lines.ToArray(), width - headerDepth);
    }

    internal double TerrainWeight(double y) =>
        Math.Clamp(Math.Min(y - MapBottom, MapTop - y) / TerrainTransition, 0, 1);

    internal IEnumerable<Relief> Header(int slot)
    {
        for (int i = 0; i < TitleLines.Length; i++)
        {
            var line = TitleLines[i];
            double y = Width - 20 - i * TitlePitch;
            yield return new(slot, $"Map title line {i + 1}", .8, LegendLetters.Render(line, TitleInset, y + 7.2, .94));
            yield return LegendBraille.Label(slot, line, TitleInset, y, $"Map title Braille line {i + 1}");
        }

        double x = Width - 19, northY = Width - 16;
        var arrow = TactilePlan.Polygon((x - 1.2, northY - 8), (x + 1.2, northY - 8),
            (x + 1.2, northY + .4), (x + 4.8, northY + .4), (x, northY + 8),
            (x - 4.8, northY + .4), (x - 1.2, northY + .4));
        yield return new(slot, "North arrow", 1.4, arrow);
        yield return new(slot, "North label", .8, LegendLetters.Render("N", x - 7, northY - 19));
        yield return LegendBraille.Label(slot, "N", x + 3, northY - 16, "North Braille");
    }
}
