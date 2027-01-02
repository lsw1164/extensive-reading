using ExtensiveReading.Core;
using ExtensiveReading.Data;
using Google.Api.Gax;
using Google.Cloud.Firestore;

namespace ExtensiveReading.Tests;

/// <summary>Runs only against the emulator, and only when FIRESTORE_EMULATOR_HOST is set.</summary>
public sealed class EmulatorFactAttribute : FactAttribute
{
    public EmulatorFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST")))
        {
            Skip = "FIRESTORE_EMULATOR_HOST is not set. Run server/test.sh.";
        }
    }
}

public class ClubStoreTests
{
    private static readonly CertWeek Week = CertWeek.Parse("2027-01-11");
    private static readonly DateTimeOffset Now = Week.End.AddHours(5);

    // Each test gets its own project, so tests never see each other's data.
    private readonly FirestoreDb db = new FirestoreDbBuilder
    {
        ProjectId = "demo-" + Guid.NewGuid().ToString("N")[..12], EmulatorDetection = EmulatorDetection.EmulatorOnly
    }.Build();

    private ClubStore Store => new(db, "-100777", new ClubRules());

    private Task AddUser(string id, string chat = "-100777", bool active = true) =>
        db.Collection(DbPaths.Users).Document(id).SetAsync(new { user_id = id, display_name = "n" + id, chat_id = chat, is_active = active });

    private Task AddCert(string user, string kst) =>
        db.Collection(DbPaths.CertEvents).AddAsync(new { user_id = user, telegram_date = DateTimeOffset.Parse(kst + "+09:00") });

    [EmulatorFact]
    public async Task Settles_from_the_existing_collections_once()
    {
        await Task.WhenAll(AddUser("1"), AddUser("2", "-777"), AddUser("3", active: false), AddUser("4", "-100888"), AddUser("5"),
            AddCert("1", "2027-01-12T10:00"), AddCert("1", "2027-01-13T01:30"), AddCert("1", "2027-01-18T02:00"),
            AddCert("1", "2027-01-18T02:01"), AddCert("1", "2027-01-11T02:00"));
        var pass = await Store.GrantPassAsync("5", null, "출장", "op", Week.Start.AddDays(-3));
        await Store.ChangePassAsync("5", pass.Id, (p, all, groupRests) => p.Use(Week, all, groupRests, Week.Start.AddDays(-3)));

        var first = await Store.SettleAsync(Week, Now);
        await AddUser("6");
        var second = await Store.SettleAsync(Week, Now.AddHours(1));

        Assert.Equal([("1", 2, 2000L), ("2", 0, 6000L), ("5", 0, 0L)], first.Results.Select(r => (r.UserId, r.Count, r.Fine)).Order());
        Assert.Equal(first.Results, second.Results);
        Assert.Equal(2000, (await Store.GetLedgerAsync("1")).Outstanding);
        Assert.Equal(0, (await Store.GetLedgerAsync("6")).Outstanding);
    }

    [EmulatorFact]
    public async Task Runs_at_the_same_time_fine_only_once()
    {
        await AddUser("1");
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Store.SettleAsync(Week, Now)));
        Assert.Equal(6000, (await Store.GetLedgerAsync("1")).Outstanding);
    }

    [EmulatorFact]
    public async Task Claims_pays_waives_and_voids()
    {
        await AddUser("1");
        await Store.SetOpeningBalanceAsync("1", 4000, "op", Now);
        await Store.SettleAsync(Week, Now);

        Assert.Equal(10000, await Store.ClaimPaidAsync("1", Now));
        Assert.Equal(10000, (await Store.GetLedgerAsync("1")).AwaitingConfirmation);

        await Store.AddPaymentAsync("bank-1", "1", 5000, "op", Now);
        await Assert.ThrowsAsync<RuleViolationException>(() => Store.AddPaymentAsync("bank-1", "1", 5000, "op", Now));
        await Store.WaiveAsync("1", LedgerEntry.FineId(Week, "1"), 5000, "병원", "op", Now);
        Assert.Equal(0, (await Store.GetLedgerAsync("1")).Outstanding);

        await Store.VoidEntryAsync("bank-1", "op", Now);
        Assert.Equal(5000, (await Store.GetLedgerAsync("1")).Outstanding);
        await Assert.ThrowsAsync<RuleViolationException>(() => Store.VoidEntryAsync(LedgerEntry.FineId(Week, "1"), "op", Now));
    }

    [EmulatorFact]
    public async Task Two_waivers_at_once_cannot_exceed_the_fine()
    {
        await AddUser("1");
        await Store.SettleAsync(Week, Now);
        var tries = Enumerable.Range(0, 3).Select(async _ =>
        {
            try { await Store.WaiveAsync("1", LedgerEntry.FineId(Week, "1"), 6000, "병원", "op", Now); return 1; }
            catch (RuleViolationException) { return 0; }
        });
        Assert.Equal(1, (await Task.WhenAll(tries)).Sum());
    }

    [EmulatorFact]
    public async Task Annual_pass_is_given_once_and_passes_round_trip()
    {
        Assert.True(await Store.GrantAnnualPassAsync("1", 2027, Now));
        Assert.False(await Store.GrantAnnualPassAsync("1", 2027, Now));
        var used = await Store.ChangePassAsync("1", "annual_2027_1", (p, all, groupRests) => p.Use(CertWeek.Parse("2027-02-01"), all, groupRests, Now));
        Assert.Equal(used, Assert.Single(await Store.ListPassesAsync("1")));
    }

    [EmulatorFact]
    public async Task Group_rest_must_be_set_before_settlement()
    {
        await AddUser("1");
        await Store.AddGroupRestWeekAsync(Week, "op", Now);
        Assert.Equal(WeekOutcome.GroupRest, Assert.Single((await Store.SettleAsync(Week, Now)).Results).Outcome);
        await Assert.ThrowsAsync<RuleViolationException>(() => Store.AddGroupRestWeekAsync(Week, "op", Now));
    }

    [EmulatorFact]
    public async Task A_group_week_set_after_the_request_moves_the_end_of_the_rest_and_back()
    {
        await AddUser("1");
        var pass = await Store.GrantPassAsync("1", 2, "출장", "op", Now);
        var start = CertWeek.Parse("2027-02-01");
        await Store.ChangePassAsync("1", pass.Id, (p, all, groupRests) => p.Use(start, all, groupRests, Now));

        await Store.AddGroupRestWeekAsync(start.AddWeeks(1), "op", Now);
        Assert.Equal(start.AddWeeks(3), Assert.Single(await Store.ListAllPassesAsync()).EndWeek);
        await Store.RemoveGroupRestWeekAsync(start.AddWeeks(1));
        Assert.Equal(start.AddWeeks(2), Assert.Single(await Store.ListPassesAsync("1")).EndWeek);
        await Store.AddGroupRestWeekAsync(start.AddWeeks(1), "op", Now);

        var outcomes = new List<WeekOutcome>();
        for (var i = 0; i < 4; i++) outcomes.Add(Assert.Single((await Store.SettleAsync(start.AddWeeks(i), start.AddWeeks(i).End)).Results).Outcome);
        Assert.Equal([WeekOutcome.Resting, WeekOutcome.GroupRest, WeekOutcome.Resting, WeekOutcome.Fined], outcomes);
    }

    [EmulatorFact]
    public async Task Changing_a_pushed_rest_keeps_the_start_the_member_asked_for()
    {
        await AddUser("1");
        var (first, second) = (await Store.GrantPassAsync("1", 2, "출장", "op", Now), await Store.GrantPassAsync("1", 2, "출장", "op", Now));
        var start = CertWeek.Parse("2027-02-01");
        await Store.ChangePassAsync("1", first.Id, (p, all, groupRests) => p.Use(start, all, groupRests, Now));
        await Store.ChangePassAsync("1", second.Id, (p, all, groupRests) => p.Use(start.AddWeeks(2), all, groupRests, Now));
        await Store.AddGroupRestWeekAsync(start, "op", Now);

        var ended = await Store.ChangePassAsync("1", second.Id, (p, _, _) => p.EndEarly(start.AddWeeks(3).Start));
        Assert.Equal((start.AddWeeks(3), start.AddWeeks(4)), (ended.StartWeek, ended.EndWeek));
        await Store.RemoveGroupRestWeekAsync(start);
        Assert.Equal(start.AddWeeks(2), (await Store.ListPassesAsync("1")).Single(p => p.Id == second.Id).StartWeek);
    }
}
