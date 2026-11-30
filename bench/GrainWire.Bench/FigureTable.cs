using System.Globalization;

namespace GrainWire.Bench;

/// <summary>One number a run of a workload reports.</summary>
/// <param name="Name">What it is, with its unit; runs are matched by it.</param>
/// <param name="Format">How it is printed, a .NET numeric format such as <c>F1</c> or <c>N0</c>.</param>
public readonly record struct Figure(string Name, double Value, string Format = "F1");

/// <summary>The figures of several runs of one workload side by side, with the median of each.</summary>
public static class FigureTable
{
    /// <summary>
    /// The median of <paramref name="values"/>: the middle one, or the mean of the middle two when their number is even.
    /// </summary>
    /// <exception cref="ArgumentException">There is no value.</exception>
    public static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0)
        {
            throw new ArgumentException("There is no median of nothing.", nameof(values));
        }

        double[] sorted = [.. values];
        Array.Sort(sorted);
        int middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    /// <summary>
    /// A Markdown table with one row for each figure of the first run, in its order, one column for each run and one
    /// for the median. A run that does not have a figure shows a dash, and the median is of the runs that have it.
    /// </summary>
    public static IEnumerable<string> Render(IReadOnlyList<IReadOnlyList<Figure>> runs)
    {
        if (runs.Count == 0)
        {
            yield break;
        }

        yield return $"| Figure | {string.Join(" | ", Enumerable.Range(1, runs.Count).Select(run => $"Run {run}"))} | Median |";
        yield return $"|---|{string.Concat(Enumerable.Repeat("---|", runs.Count))}---|";
        foreach (Figure first in runs[0])
        {
            List<double> values = [];
            List<string> cells = [];
            foreach (IReadOnlyList<Figure> run in runs)
            {
                int index = IndexOf(run, first.Name);
                if (index < 0)
                {
                    cells.Add("–");
                    continue;
                }

                values.Add(run[index].Value);
                cells.Add(run[index].Value.ToString(first.Format, CultureInfo.InvariantCulture));
            }

            yield return $"| {first.Name} | {string.Join(" | ", cells)} | {Median(values).ToString(first.Format, CultureInfo.InvariantCulture)} |";
        }
    }

    private static int IndexOf(IReadOnlyList<Figure> run, string name)
    {
        for (int i = 0; i < run.Count; i++)
        {
            if (run[i].Name == name)
            {
                return i;
            }
        }

        return -1;
    }
}
