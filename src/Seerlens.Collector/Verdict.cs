namespace Seerlens.Collector;

// Change is (B - A) / A, null when A is 0 and B isn't. Better is null when the change is under 1% of A.
public record VerdictMetric(string Name, double A, double B, double? Change, bool? Better);

// Label: tie | improvement | regression | tradeoff.
public record Verdict(string Label, IReadOnlyList<VerdictMetric> Metrics)
{
    const double Flat = 0.01;

    // A metric with a missing side is left out.
    public static Verdict Of(params (string Name, double? A, double? B, bool Lower)[] metrics)
    {
        var res = new List<VerdictMetric>();
        foreach (var (name, a, b, lower) in metrics)
        {
            if (a is not { } x || b is not { } y) continue;
            var d = y - x;
            bool? better = d == 0 || Math.Abs(d) < Math.Abs(x) * Flat ? null : d < 0 == lower;
            double? change = x != 0 ? d / x : y == 0 ? 0 : null;
            res.Add(new VerdictMetric(name, x, y, change, better));
        }
        var up = res.Any(m => m.Better == true);
        var down = res.Any(m => m.Better == false);
        return new Verdict(up && down ? "tradeoff" : up ? "improvement" : down ? "regression" : "tie", res);
    }
}
