using ExtensiveReading.Core;

namespace ExtensiveReading.Tests;

public class LedgerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2027-01-20T12:00+09:00");
    private static readonly CertWeek W1 = CertWeek.Parse("2026-11-16"), W2 = CertWeek.Parse("2026-12-07");
    private static readonly LedgerEntry F1 = LedgerEntry.Fine(W1, "u", 2000, Now), F2 = LedgerEntry.Fine(W2, "u", 6000, Now);
    private static LedgerEntry Pay(long amount) => LedgerEntry.Payment("pay" + amount, "u", amount, "op", Now);

    [Fact]
    public void Old_fines_stay_until_paid()
    {
        var ledger = MemberLedger.Build("u", [F2, F1, LedgerEntry.Fine(W1, "other", 4000, Now)]);
        Assert.Equal(8000, ledger.Outstanding);
        Assert.Equal([W1, W2], ledger.Charges.Select(c => c.Week!.Value));
    }

    [Fact]
    public void Part_payment_covers_the_oldest_first()
    {
        var ledger = MemberLedger.Build("u", [F2, F1, Pay(5000)]);
        Assert.Equal([ChargeStatus.Paid, ChargeStatus.Unpaid], ledger.Charges.Select(c => c.Status));
        Assert.Equal(3000, ledger.Outstanding);
    }

    [Fact]
    public void Overpayment_goes_to_the_next_fine()
    {
        Assert.Equal(3000, MemberLedger.Build("u", [F1, Pay(5000)]).Credit);
        Assert.Equal((3000L, 0L), (MemberLedger.Build("u", [F1, F2, Pay(5000)]).Outstanding, MemberLedger.Build("u", [F1, F2, Pay(5000)]).Credit));
    }

    [Fact]
    public void Opening_balance_is_the_oldest_debt()
    {
        var ledger = MemberLedger.Build("u", [F1, LedgerEntry.Opening("u", 10000, "op", Now), Pay(10000)]);
        Assert.Equal([ChargeStatus.Paid, ChargeStatus.Unpaid], ledger.Charges.Select(c => c.Status));
    }

    [Fact]
    public void Claim_waits_for_confirmation_and_does_not_clear_the_debt()
    {
        var ledger = MemberLedger.Build("u", [F1, F2], [F1.Id]);
        Assert.Equal((8000L, 2000L, 6000L), (ledger.Outstanding, ledger.AwaitingConfirmation, ledger.Unpaid));
        Assert.Equal(ChargeStatus.Paid, MemberLedger.Build("u", [F1, F2, Pay(2000)], [F1.Id]).Charges[0].Status);
    }

    [Fact]
    public void Waiver_reduces_one_fine_and_can_be_voided()
    {
        var ledger = MemberLedger.Build("u", [F1, F2]);
        var part = ledger.Waive("w", F2.Id, 4000, "병원", "op", Now);
        Assert.Equal(4000, MemberLedger.Build("u", [F1, F2, part]).Outstanding);
        Assert.Equal(8000, MemberLedger.Build("u", [F1, F2, part with { VoidedAt = Now }]).Outstanding);
        Assert.Equal(ChargeStatus.Waived, MemberLedger.Build("u", [F1, ledger.Waive("w", F1.Id, 2000, "병원", "op", Now)]).Charges[0].Status);
        Assert.Throws<RuleViolationException>(() => ledger.Waive("w", F1.Id, 2001, "병원", "op", Now));
        Assert.Throws<RuleViolationException>(() => ledger.Waive("w", F1.Id, 1000, " ", "op", Now));
    }
}
