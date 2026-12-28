namespace ExtensiveReading.Core;

/// <summary>
/// What a week's fine is made of: the amount each certification takes off it, the first one first.
/// 2000/2000/2000 is a flat fine per miss; with 3000/2000/1000 the first certification saves the most.
/// </summary>
public sealed class FineSchedule
{
    /// <summary>For weeks before any policy was set.</summary>
    public static FineSchedule Default { get; } = new(2000, 2000, 2000);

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

/// <summary>A schedule that applies from this week until a later policy takes over.</summary>
public sealed record FinePolicy(CertWeek From, FineSchedule Fines)
{
    private const long MaxStep = 100_000;

    /// <summary>Only for a week that has not begun, so nobody's running week changes under them.</summary>
    public static FinePolicy Plan(CertWeek from, IReadOnlyList<long> steps, DateTimeOffset now)
    {
        RequirePlanned(from, now);
        if (steps.Count is < 1 or > 7) throw new RuleViolationException("금액은 1개에서 7개까지 적을 수 있어요.");
        if (steps.Any(s => s is < 0 or > MaxStep)) throw new RuleViolationException("금액은 0원에서 100,000원 사이여야 해요.");
        return new FinePolicy(from, new FineSchedule([.. steps]));
    }

    public static void RequirePlanned(CertWeek from, DateTimeOffset now)
    {
        if (from <= CertWeek.At(now)) throw new RuleViolationException("이미 시작한 주차의 벌금 정책은 바꿀 수 없어요. 다음 주부터 골라 주세요.");
    }
}

/// <summary>Every policy ever set. The week decides which one applies.</summary>
public sealed class FinePolicies(IEnumerable<FinePolicy> policies)
{
    public IReadOnlyList<FinePolicy> All { get; } = [.. policies.OrderBy(p => p.From)];

    public FineSchedule For(CertWeek week) => All.LastOrDefault(p => p.From <= week)?.Fines ?? FineSchedule.Default;
}
