namespace G14Pilot.Service;

/// <summary>Cheap running statistics for the dials: average, first value, and best sustained (10-sample) average.</summary>
public sealed class RunningStat
{
    readonly Queue<int> _win = new();
    long _winSum;

    public int Count { get; private set; }
    public double Sum { get; private set; }
    public int? First { get; private set; }
    public double? BestSustained { get; private set; }
    public double? Avg => Count > 0 ? Sum / Count : null;

    public void Add(int v)
    {
        if (v < 0) return;
        Count++;
        Sum += v;
        First ??= v;
        _win.Enqueue(v);
        _winSum += v;
        if (_win.Count > 10) _winSum -= _win.Dequeue();
        if (_win.Count == 10)
        {
            double avg = _winSum / 10.0;
            if (BestSustained is null || avg > BestSustained) BestSustained = avg;
        }
    }
}
