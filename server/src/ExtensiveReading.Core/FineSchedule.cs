namespace ExtensiveReading.Core;

/// <summary>
/// What a week's fine is made of: the amount each certification takes off it, the first one first.
/// 2000/2000/2000 is a flat fine per miss; with 3000/2000/1000 the first certification saves the most.
/// </summary>
public sealed class FineSchedule
{
    public FineSchedule(params long[] steps)
    {
        if (steps.Length == 0 || steps.Any(s => s < 0)) throw new ArgumentException("A schedule needs one amount per certification, none negative.", nameof(steps));
        Steps = [.. steps];
    }

    public IReadOnlyList<long> Steps { get; }

    /// <summary>Certifications needed for no fine.</summary>
    public int Target => Steps.Count;

    public bool IsFlat => Steps.Distinct().Count() == 1;

    public long For(int count) => Steps.Skip(count).Sum();
}
