using System.Windows;

namespace V8Ci.Gui.Configuration;

internal sealed class PipelineLinkRouter(Rect[] cards, double width)
{
    private const double Clearance = 5;
    private readonly List<Segment> occupied = [];

    internal Point[] Route(Point start, Point end)
    {
        var top = cards.Where(card => card.Bottom < end.Y && card.Bottom >= start.Y)
            .Select(card => card.Bottom).DefaultIfEmpty(start.Y).Max();
        var bottom = cards.Where(card => card.Top > start.Y && card.Top <= end.Y)
            .Select(card => card.Top).DefaultIfEmpty(end.Y).Min();
        var arrivals = Levels(top, end.Y, fromEnd: true).ToArray();
        if (start.X == end.X && end.Y >= start.Y && Accept([start, end])) return [start, end];
        foreach (var y in arrivals)
        {
            Point[] points = [start, new(start.X, y), new(end.X, y), end];
            if (Accept(points)) return points;
        }

        var lanes = cards.SelectMany(card => new[] { card.Left - 9, card.Right + 9 })
            .Concat(Enumerable.Range(1, 5).SelectMany(index => new[] { index * 6d, width - index * 6d }))
            .Where(x => x > 0 && x < width && x != start.X && x != end.X).Distinct()
            .OrderBy(x => Math.Abs(x - start.X) + Math.Abs(x - end.X));
        foreach (var lane in lanes)
            foreach (var departure in Levels(start.Y, bottom, fromEnd: false))
                foreach (var arrival in arrivals.Where(y => y > departure))
                {
                    Point[] points = [start, new(start.X, departure), new(lane, departure),
                        new(lane, arrival), new(end.X, arrival), end];
                    if (Accept(points)) return points;
                }

        // Keep a connector visible even in a draft with a cycle or too little routing space.
        var bend = end.Y - 7;
        return [start, new(start.X, bend), new(end.X, bend), end];
    }

    private static IEnumerable<double> Levels(double top, double bottom, bool fromEnd)
    {
        for (var offset = 7d; offset <= bottom - top - 4; offset += 5)
            yield return fromEnd ? bottom - offset : top + offset;
    }

    private bool Accept(Point[] points)
    {
        var segments = points.Zip(points.Skip(1), (a, b) => new Segment(a, b))
            .Where(segment => segment.End > segment.Start).ToArray();
        if (segments.Any(segment => cards.Any(segment.Hits) || occupied.Any(segment.MergesWith))) return false;
        occupied.AddRange(segments);
        return true;
    }

    private readonly record struct Segment(Point A, Point B)
    {
        private bool Vertical => A.X == B.X;
        private double Axis => Vertical ? A.X : A.Y;
        private double Along(Point p) => Vertical ? p.Y : p.X;
        internal double Start => Math.Min(Along(A), Along(B));
        internal double End => Math.Max(Along(A), Along(B));

        internal bool MergesWith(Segment other) =>
            Vertical == other.Vertical && Math.Abs(Axis - other.Axis) < Clearance &&
            Math.Max(Start, other.Start) < Math.Min(End, other.End);

        internal bool Hits(Rect card) => Vertical
            ? Axis > card.Left - Clearance && Axis < card.Right + Clearance && Start < card.Bottom && End > card.Top
            : Axis > card.Top && Axis < card.Bottom && Start < card.Right + Clearance && End > card.Left - Clearance;
    }
}
