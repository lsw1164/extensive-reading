using ExtensiveReading.Data;

namespace ExtensiveReading.Web;

/// <summary>Records that a member says they paid, and tells the group so everyone can see it.</summary>
public sealed class PaymentReports(ClubStore store, GroupNotices notices, TimeProvider clock)
{
    /// <summary>The newly reported amount. When it is 0 there was nothing new, and the group is not told.</summary>
    public async Task<long> ReportAsync(string userId, CancellationToken ct)
    {
        var amount = await store.ClaimPaidAsync(userId, clock.GetUtcNow(), ct);
        if (amount == 0) return 0;

        var name = (await store.FindActiveMemberAsync(userId, ct))?.Name ?? "멤버";
        await notices.SendAsync($"📢 {name} 님이 벌금 {SettlementMessage.Won(amount)}을 납부했다고 알렸어요.\n통장 확인 전이에요.", ct);
        return amount;
    }
}
