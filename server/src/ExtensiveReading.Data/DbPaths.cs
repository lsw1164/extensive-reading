namespace ExtensiveReading.Data;

/// <summary>Every Firestore path the app uses. Renaming one here leaves its existing data behind.</summary>
public static class DbPaths
{
    // Filled by the Telegram webhook, which is still the TypeScript code. The names must match it.
    public const string Users = "users";
    public const string CertEvents = "cert_events";

    public const string Settlements = "settlements";
    public const string FinePolicies = "fine_policies";
    public const string LedgerEntries = "ledger_entries";
    public const string PaymentClaims = "payment_claims";
    public const string RestPasses = "rest_passes";
    public const string RestPassEvents = "rest_pass_events";
    public const string GroupRestWeeks = "group_rest_weeks";
    public const string MemberProfiles = "member_profiles";
    public const string Operators = "operators";
    public const string BankTransactions = "bank_transactions";
    public const string BankState = "bank_state/main";
    public const string DataProtectionKeys = "data_protection_keys";
}
