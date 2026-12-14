namespace V8Ci.Gui.Configuration;

internal sealed record DiffLine(int? Before, int? After, string Text, bool EndsWithNewline)
{
    public bool Changed => Before is null || After is null;
}

internal sealed record DiffHunk(int Before, int BeforeCount, int After, int AfterCount, IReadOnlyList<DiffLine> Lines);

internal static class UnifiedDiff
{
    private const int Context = 3;
    private const int MaxComparisonCells = 4_000_000;
    private sealed record SourceLine(string Text, bool EndsWithNewline);

    internal static IReadOnlyList<DiffHunk> Compare(string before, string after)
    {
        var old = Split(before);
        var current = Split(after);
        var lines = new List<DiffLine>();
        var oldIndex = 0;
        var newIndex = 0;
        while (oldIndex < old.Length && newIndex < current.Length && old[oldIndex] == current[newIndex]) Match();

        var oldEnd = old.Length;
        var newEnd = current.Length;
        while (oldEnd > oldIndex && newEnd > newIndex && old[oldEnd - 1] == current[newEnd - 1])
        { oldEnd--; newEnd--; }

        var oldCount = oldEnd - oldIndex;
        var newCount = newEnd - newIndex;
        // Bound memory use for very large rewrites. The middle then appears as one replacement.
        if (oldCount > 0 && newCount > 0 && ((long)oldCount + 1) * (newCount + 1L) <= MaxComparisonCells)
        {
            var oldStart = oldIndex;
            var newStart = newIndex;
            var common = new int[oldCount + 1, newCount + 1];
            for (var i = oldCount - 1; i >= 0; i--)
                for (var j = newCount - 1; j >= 0; j--)
                    common[i, j] = old[oldStart + i] == current[newStart + j] ? common[i + 1, j + 1] + 1
                        : Math.Max(common[i + 1, j], common[i, j + 1]);
            while (oldIndex < oldEnd && newIndex < newEnd)
            {
                var matchOld = oldIndex;
                var matchNew = newIndex;
                while (matchOld < oldEnd && matchNew < newEnd && old[matchOld] != current[matchNew])
                {
                    var i = matchOld - oldStart;
                    var j = matchNew - newStart;
                    if (common[i + 1, j] >= common[i, j + 1]) matchOld++;
                    else matchNew++;
                }
                ReplaceUpTo(matchOld, matchNew);
                if (oldIndex < oldEnd && newIndex < newEnd) Match();
            }
        }
        ReplaceUpTo(oldEnd, newEnd);
        while (oldIndex < old.Length) Match();

        var hunks = new List<DiffHunk>();
        var start = -1;
        var end = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].Changed) continue;
            var left = Math.Max(0, i - Context);
            if (start >= 0 && left > end) AddHunk();
            if (start < 0 || left > end) start = left;
            end = Math.Min(lines.Count, i + Context + 1);
        }
        if (start >= 0) AddHunk();
        return hunks;

        void Match()
        {
            var line = old[oldIndex++];
            lines.Add(new(oldIndex, ++newIndex, line.Text, line.EndsWithNewline));
        }

        void ReplaceUpTo(int oldLimit, int newLimit)
        {
            while (oldIndex < oldLimit)
            {
                var line = old[oldIndex++];
                lines.Add(new(oldIndex, null, line.Text, line.EndsWithNewline));
            }
            while (newIndex < newLimit)
            {
                var line = current[newIndex++];
                lines.Add(new(null, newIndex, line.Text, line.EndsWithNewline));
            }
        }

        void AddHunk()
        {
            var slice = lines.GetRange(start, end - start);
            var first = slice.FirstOrDefault(line => line.Before.HasValue)?.Before;
            var second = slice.FirstOrDefault(line => line.After.HasValue)?.After;
            hunks.Add(new(first ?? Previous(start, oldSide: true), slice.Count(line => line.Before.HasValue),
                second ?? Previous(start, oldSide: false), slice.Count(line => line.After.HasValue), slice));
        }

        int Previous(int index, bool oldSide)
        {
            for (var i = index - 1; i >= 0; i--)
                if ((oldSide ? lines[i].Before : lines[i].After) is { } number) return number;
            return 0;
        }
    }

    private static SourceLine[] Split(string text)
    {
        if (text.Length == 0) return [];
        var parts = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var terminated = parts[^1].Length == 0;
        return parts.Take(terminated ? parts.Length - 1 : parts.Length)
            .Select((line, index) => new SourceLine(line, terminated || index < parts.Length - 1)).ToArray();
    }
}
