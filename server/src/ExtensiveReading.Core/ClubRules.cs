namespace ExtensiveReading.Core;

public sealed record ClubRules
{
    public int DefaultRestWeeks { get; init; } = 4;
    public bool ExemptFirstWeek { get; init; } = true;
    public int FirstAnnualPassYear { get; init; } = 2027;
    public bool AnnualPassExpiresAtYearEnd { get; init; } = true;
}
