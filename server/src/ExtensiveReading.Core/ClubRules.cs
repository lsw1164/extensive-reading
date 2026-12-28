namespace ExtensiveReading.Core;

public sealed record ClubRules
{
    /// <summary>The only place the fine amounts are set. Weeks already settled keep the fine they were given.</summary>
    public FineSchedule Fines { get; init; } = new(2000, 2000, 2000);
    public int WeeklyTarget => Fines.Target;
    public int DefaultRestWeeks { get; init; } = 4;
    public bool ExemptFirstWeek { get; init; } = true;
    public int FirstAnnualPassYear { get; init; } = 2027;
    public bool AnnualPassExpiresAtYearEnd { get; init; } = true;
}
