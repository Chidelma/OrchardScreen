namespace OrchardScreen.Viewer.Diagnostics;

// Nearest rank: the smallest observed value whose cumulative fraction reaches the requested percentile.
internal sealed class Samples(List<double> values)
{
    public Samples() : this([]) { }
    private bool sorted;
    public int Count => values.Count;

    public void Add(double value)
    {
        values.Add(value);
        sorted = false;
    }

    public double? Percentile(int percent)
    {
        if (Count == 0) return null;
        if (!sorted) values.Sort();
        sorted = true;
        return values[(int)(((long)Count * percent + 99) / 100) - 1];
    }
}
