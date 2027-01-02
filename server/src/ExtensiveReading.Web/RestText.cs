using ExtensiveReading.Core;

namespace ExtensiveReading.Web;

public static class RestText
{
    /// <summary>For example "1/4 ~ 2/1 새벽 2시".</summary>
    public static string Period(RestPass pass) => $"{pass.StartWeek!.Value.Monday:M/d} ~ {pass.EndWeek!.Value.Monday:M/d} 새벽 2시";

    /// <summary>For example "4주", or "4주 + 전체 휴독 1주" when the club's own break made it longer.</summary>
    public static string Length(RestPass pass) => $"{pass.Weeks}주" + (pass.GroupRestWeeks > 0 ? $" + 전체 휴독 {pass.GroupRestWeeks}주" : "");

    /// <summary>For example "휴독 중 (~2/1 새벽 2시)", or null when the member is not resting that week.</summary>
    public static string? For(string userId, CertWeek week, IReadOnlyList<RestPass> passes, IReadOnlySet<CertWeek> groupRests)
    {
        if (groupRests.Contains(week)) return $"전체 휴독 (~{week.AddWeeks(1).Monday:M/d} 새벽 2시)";
        return passes.FirstOrDefault(p => p.UserId == userId && p.Covers(week))?.EndWeek is { } end ? $"휴독 중 (~{end.Monday:M/d} 새벽 2시)" : null;
    }
}
