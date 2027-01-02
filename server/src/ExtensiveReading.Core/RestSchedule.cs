namespace ExtensiveReading.Core;

/// <summary>When rests really end, once the weeks the whole club rests are taken into account.</summary>
public static class RestSchedule
{
    public static IReadOnlyList<RestPass> Resolve(IEnumerable<RestPass> passes, IReadOnlySet<CertWeek> groupRests) =>
        [.. passes.Select(p => Extend(p, groupRests))];

    /// <summary>Makes the rest long enough to hold all its own weeks besides the group's.</summary>
    internal static RestPass Extend(RestPass pass, IReadOnlySet<CertWeek> groupRests)
    {
        if (pass.StartWeek is not { } start) return pass;
        var (own, group) = (0, 0);
        while (own < pass.Weeks)
        {
            if (groupRests.Contains(start.AddWeeks(own + group))) group++;
            else own++;
        }

        return pass with { GroupRestWeeks = group };
    }
}
