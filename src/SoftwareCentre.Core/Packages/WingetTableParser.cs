using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Packages;

/// <summary>
/// Parses winget's fixed-width tables. Columns are located from the header row (the row above the "-----" rule).
/// Positions are measured in display cells so East-Asian wide characters don't shift columns.
/// </summary>
public static class WingetTableParser
{
    public sealed class Table
    {
        public List<string> Headers { get; } = new();
        public List<string[]> Rows { get; } = new();

        public int IndexOf(string englishName, int fallback)
        {
            var i = Headers.FindIndex(h => h.Equals(englishName, StringComparison.OrdinalIgnoreCase));
            return i >= 0 ? i : (fallback < Headers.Count ? fallback : -1);
        }
    }

    public static Table Parse(string output)
    {
        var table = new Table();
        var lines = output.Replace("\r\n", "\n").Split('\n').Select(ProcessRunner.Clean).ToList();

        int header = -1;
        for (int i = 0; i < lines.Count - 1; i++)
        {
            if (lines[i].Trim().Length > 0 && lines[i + 1].TrimStart().StartsWith("---", StringComparison.Ordinal))
            {
                header = i;
                break;
            }
        }
        if (header < 0) return table;

        var headerLine = lines[header];
        var starts = new List<int>(); // display-cell start of each column
        int cell = 0;
        bool prevSpace = true;
        var current = new System.Text.StringBuilder();
        foreach (var ch in headerLine)
        {
            bool space = ch == ' ';
            if (!space && prevSpace)
            {
                if (current.Length > 0) { table.Headers.Add(current.ToString().Trim()); current.Clear(); }
                starts.Add(cell);
            }
            current.Append(ch);
            cell += Width(ch);
            prevSpace = space;
        }
        if (current.Length > 0) table.Headers.Add(current.ToString().Trim());
        if (starts.Count < 2) return table;

        for (int r = header + 2; r < lines.Count; r++)
        {
            var line = lines[r];
            if (string.IsNullOrWhiteSpace(line)) break;
            if (line.TrimStart().StartsWith("---", StringComparison.Ordinal)) continue;
            table.Rows.Add(Split(line, starts));
        }
        return table;
    }

    static string[] Split(string line, List<int> starts)
    {
        var cells = new string[starts.Count];
        var sbs = Enumerable.Range(0, starts.Count).Select(_ => new System.Text.StringBuilder()).ToArray();
        int pos = 0;
        foreach (var ch in line)
        {
            int col = 0;
            for (int k = starts.Count - 1; k >= 0; k--)
                if (pos >= starts[k]) { col = k; break; }
            sbs[col].Append(ch);
            pos += Width(ch);
        }
        for (int i = 0; i < cells.Length; i++) cells[i] = sbs[i].ToString().Trim();
        return cells;
    }

    static int Width(char c)
    {
        int v = c;
        if (v < 0x1100) return 1;
        if (v <= 0x115F || (v >= 0x2E80 && v <= 0xA4CF) || (v >= 0xAC00 && v <= 0xD7A3) ||
            (v >= 0xF900 && v <= 0xFAFF) || (v >= 0xFE30 && v <= 0xFE4F) || (v >= 0xFF00 && v <= 0xFF60) ||
            (v >= 0xFFE0 && v <= 0xFFE6)) return 2;
        return 1;
    }
}
