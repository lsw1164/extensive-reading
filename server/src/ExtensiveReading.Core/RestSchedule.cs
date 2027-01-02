namespace ExtensiveReading.Core;

/// <summary>When rests really start and end, once the weeks the whole club rests are taken into account.</summary>
public static class RestSchedule
{
    /// <summary>A rest that grew into the same member's next one pushes it back, so neither pass loses a week.</summary>
    public static IReadOnlyList<RestPass> Resolve(IEnumerable<RestPass> passes, IReadOnlySet<CertWeek> groupRests)
    {
        var all = passes.ToList();
        var resolved = new Dictionary<string, RestPass>();
        foreach (var rests in all.Where(p => p.StartWeek is not null).GroupBy(p => p.UserId))
        {
            CertWeek? free = null;
            foreach (var rest in rests.OrderBy(p => p.RequestedStart!.Value.Monday))
            {
                var requested = rest.RequestedStart!.Value;
                var start = free is { } f && f > requested ? f : requested;
                var placed = Extend(rest with { StartWeek = start, DelayWeeks = (start.Monday.DayNumber - requested.Monday.DayNumber) / 7 }, groupRests);
                resolved[rest.Id] = placed;
                free = placed.EndWeek;
            }
        }

        return [.. all.Select(p => resolved.GetValueOrDefault(p.Id, p))];
    }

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
