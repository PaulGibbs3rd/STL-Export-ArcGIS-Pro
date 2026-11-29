using System.Collections.Generic;
using System.Linq;
using System.Text;
using NetTopologySuite.Geometries;

namespace STL_Export_Tool.Tactile;

internal static class LegendBraille
{
    private const string Alphabet = "⠁⠃⠉⠙⠑⠋⠛⠓⠊⠚⠅⠇⠍⠝⠕⠏⠟⠗⠎⠞⠥⠧⠺⠭⠽⠵";
    private const string Digits = "⠚⠁⠃⠉⠙⠑⠋⠛⠓⠊";
    private const double DotPitch = 2.4;
    internal const double CellPitch = 6.4;
    private const double DotRadius = .775;
    private const double DotHeight = .8;

    internal static string Transcribe(string label)
    {
        var cells = new StringBuilder();
        foreach (string word in label.Split(' ', System.StringSplitOptions.RemoveEmptyEntries))
        {
            if (cells.Length > 0) cells.Append('\u2800');
            bool capitalsWord = word.Length > 1 && word.All(c => c is >= 'A' and <= 'Z');
            if (capitalsWord) cells.Append("⠠⠠");
            bool numeric = false;
            foreach (var character in word)
            {
                if (character is >= '0' and <= '9')
                {
                    if (!numeric) cells.Append('⠼');
                    cells.Append(Digits[character - '0']);
                    numeric = true;
                    continue;
                }
                if (numeric && character is (>= 'a' and <= 'j') or (>= 'A' and <= 'J'))
                    cells.Append('⠰');
                numeric = false;
                if (character is >= 'A' and <= 'Z')
                {
                    if (!capitalsWord) cells.Append('⠠');
                    cells.Append(Alphabet[character - 'A']);
                }
                else if (character is >= 'a' and <= 'z')
                    cells.Append(Alphabet[character - 'a']);
                else
                    cells.Append(character switch { ',' => '⠂', '.' => '⠲', '-' => '⠤', _ => '⠄' });
            }
        }
        return cells.ToString();
    }

    internal static Relief Label(int slot, string text, double x, double middleY, string partName = null)
    {
        var dots = new List<Geometry>();
        foreach (char cell in Transcribe(text))
        {
            int pattern = cell - '\u2800';
            for (int dot = 0; dot < 6; dot++)
            {
                if ((pattern & (1 << dot)) == 0) continue;
                var center = new Coordinate(x + dot / 3 * DotPitch, middleY + (1 - dot % 3) * DotPitch);
                dots.Add(TactilePlan.Factory.CreatePoint(center).Buffer(DotRadius, 6));
            }
            x += CellPitch;
        }
        return new(slot, partName ?? $"Braille {text}", DotHeight,
            TactilePlan.SnapPolygon(TactilePlan.Factory.BuildGeometry(dots)), Domed: true);
    }
}
