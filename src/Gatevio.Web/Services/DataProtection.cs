using Gatevio.Web.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Services;

/// <summary>
/// What a store holds, in the regulator's terms rather than the vendor's.
///
/// The distinction that matters, and that this market routinely gets wrong, is
/// the middle one. "Anonymous" means no one can be singled out, and anonymous
/// data falls outside the GDPR entirely. Pseudonymous data is data that has had
/// the identifiers replaced but could still single someone out, and it is
/// personal data in full. Vendors claim the first when they mean the second; a
/// competent data protection officer catches it, and the procurement stops
/// there. Saying it correctly costs nothing and is worth more than the claim.
/// </summary>
public enum DataClass
{
    /// <summary>Counts and aggregates. No one can be singled out from them.</summary>
    None,
    /// <summary>Identifiers replaced, but a person could still be singled out. Personal data.</summary>
    Pseudonymous,
    /// <summary>Plainly identifies a person.</summary>
    Personal
}

public record StoreFacts(
    string Table,
    string Holds,
    DataClass Class,
    string Basis,
    int? RetentionDays,
    string RetentionReason,
    long Rows,
    DateTime? OldestUtc,
    DateTime? NewestUtc)
{
    public int? AgeDays => OldestUtc is DateTime o ? (int)(DateTime.UtcNow - o).TotalDays : null;

    /// <summary>
    /// Held longer than the stated policy. Checked against the data rather than
    /// taken on trust, because a retention policy nobody measures is a sentence
    /// in a document, not a control.
    /// </summary>
    public bool OverRetention => RetentionDays is int d && AgeDays is int a && a > d;
}

/// <summary>Data kept that nothing reads. Minimisation is a duty, not a preference.</summary>
public record MinimisationFinding(
    string Where, string What, long Affected, string Why, string Fix);

public record ProtectionReport(
    List<StoreFacts> Stores,
    List<MinimisationFinding> Findings)
{
    public int OverRetention => Stores.Count(s => s.OverRetention);
    public long PersonalRows => Stores.Where(s => s.Class != DataClass.None).Sum(s => s.Rows);
    public bool Clean => OverRetention == 0 && Findings.Count == 0;
}

/// <summary>
/// Evidence for the claim printed in the sidebar, instead of the claim.
///
/// An EU authority putting cameras into public space has to produce a data
/// protection impact assessment before it can buy anything: large-scale
/// monitoring of a publicly accessible area is one of the cases the GDPR names
/// outright. That assessment is the real gate on this market, and the thing it
/// asks for is not a slogan but an inventory — what is held, on what basis, for
/// how long, and how anyone would know.
///
/// This product has an unusually good answer, which is exactly why the answer
/// has to be measured rather than asserted. Everything here is read from the
/// live database.
/// </summary>
public class DataProtection(string connectionString)
{
    /// <summary>
    /// How long each store may be kept, and why that length and not another.
    ///
    /// Counts carry no retention limit on purpose. They are not personal data,
    /// and a multi-year baseline is the thing an authority is buying: deleting
    /// it to look careful would destroy the product's value for no gain to
    /// anybody. A limit is only honest where there is something to limit.
    /// </summary>
    static readonly (string Table, string Holds, DataClass Class, string Basis,
                     int? Days, string Reason)[] Policy =
    [
        ("CountBuckets", "Counts by road-user class, in 15-minute buckets, by approach.",
         DataClass.None,
         "Not personal data. Nobody can be singled out from a count.",
         null,
         "Kept indefinitely. A trend needs years of it, and there is no person in it to protect."),

        ("SafetyEvents", "That a conflict happened, how close it was, and the conditions.",
         DataClass.None,
         "Not personal data. No image, no track, no identifier is retained — only the event.",
         null,
         "Kept indefinitely. Rare events need years before a rate means anything."),

        ("ImpressionBuckets", "Passages past an advertising screen, aggregated to the quarter hour.",
         DataClass.None,
         "Not personal data. Passages are counted, never attributed.",
         null,
         "Kept indefinitely. Audience figures are sold against historic series."),

        ("ParkingSessions", "A stay: when a vehicle arrived and left, and a rotating token.",
         DataClass.Pseudonymous,
         "Public task, GDPR Art. 6(1)(e), for the authority's parking management. "
       + "The token is a salted rotating hash and cannot be reversed to a plate, but it "
       + "could single out one vehicle's stays within its rotation window, which makes it "
       + "personal data under Art. 4(1) and Recital 26 — not anonymous.",
         90,
         "90 days. Long enough for a season's turnover analysis, short enough that a "
       + "rotating token has long since rotated."),

        ("ValidationRuns", "Who hand-counted a validation run, and when.",
         DataClass.Personal,
         "Legitimate interest, GDPR Art. 6(1)(f). The observer is named so a buyer can "
       + "ask them whether the count was really done.",
         null,
         "Kept as long as the accuracy figure it supports. Removing the name would make "
       + "the evidence unverifiable, which is the one thing it exists to be."),

        ("Users", "Sign-in accounts: name, work email, password hash.",
         DataClass.Personal,
         "Contract, GDPR Art. 6(1)(b). Needed to give the customer access to what they bought.",
         null,
         "Kept while the account exists, deleted with it.")
    ];

    /// <summary>The timestamp column each store is aged by.</summary>
    static readonly Dictionary<string, string> AgeColumn = new()
    {
        ["CountBuckets"] = "BucketStartUtc",
        ["SafetyEvents"] = "OccurredUtc",
        ["ImpressionBuckets"] = "BucketStartUtc",
        ["ParkingSessions"] = "EnteredUtc",
        ["ValidationRuns"] = "FromUtc",
        ["Users"] = "CreatedUtc"
    };

    /// <summary>
    /// How each store is narrowed to one customer. The assessment is written by
    /// the authority, about its own sites, so a customer reading this page has to
    /// see their own figures and not the fleet's.
    /// </summary>
    static string TenantFilter(string table) => table switch
    {
        "Users" => "CustomerId = $c",
        _ => "SiteId IN (SELECT Id FROM Sites WHERE CustomerId = $c)"
    };

    public async Task<ProtectionReport> GetAsync(int? customerId)
    {
        await using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync();

        var stores = new List<StoreFacts>();
        foreach (var p in Policy)
        {
            var (rows, oldest, newest) =
                await CountAsync(conn, p.Table, AgeColumn[p.Table], customerId);
            stores.Add(new StoreFacts(
                p.Table, p.Holds, p.Class, p.Basis, p.Days, p.Reason, rows, oldest, newest));
        }

        return new ProtectionReport(stores, await FindingsAsync(conn, customerId));
    }

    static async Task<(long Rows, DateTime? Oldest, DateTime? Newest)> CountAsync(
        SqliteConnection conn, string table, string ageColumn, int? customerId)
    {
        // Table and column names come from the constants above, never from input.
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT COUNT(*), MIN({ageColumn}), MAX({ageColumn}) FROM {table}"
          + (customerId is null ? "" : $" WHERE {TenantFilter(table)}");

        if (customerId is int c) cmd.Parameters.AddWithValue("$c", c);

        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return (0, null, null);

        return (r.GetInt64(0),
                r.IsDBNull(1) ? null : DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Utc),
                r.IsDBNull(2) ? null : DateTime.SpecifyKind(r.GetDateTime(2), DateTimeKind.Utc));
    }

    /// <summary>
    /// Data held that nothing in this product reads.
    ///
    /// Minimisation (Art. 5(1)(c)) is not satisfied by holding less than you
    /// could; it is satisfied by holding only what the purpose needs. Processing
    /// that nothing consumes has no purpose to be adequate to, so there is no
    /// argument available for keeping it — which makes this the cheapest finding
    /// in the whole regulation to act on, and the most embarrassing to be shown.
    /// </summary>
    static async Task<List<MinimisationFinding>> FindingsAsync(
        SqliteConnection conn, int? customerId)
    {
        var findings = new List<MinimisationFinding>();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT COUNT(*) FROM ParkingSessions "
          + "WHERE ExitedUtc IS NOT NULL AND VehicleToken <> ''"
          + (customerId is null ? "" : $" AND {TenantFilter("ParkingSessions")}");

        if (customerId is int c) cmd.Parameters.AddWithValue("$c", c);

        var stale = Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0L);

        if (stale > 0)
        {
            findings.Add(new MinimisationFinding(
                "ParkingSessions.VehicleToken",
                "Completed stays still carrying their vehicle token",
                stale,
                "The token exists so the edge unit can match a departure to an arrival. Once "
              + "both times are recorded that job is done, and nothing in this product reads "
              + "the token afterwards — not the parking page, not the analytics, not the API. "
              + "Pseudonymous personal data kept for no purpose cannot be defended as adequate "
              + "and relevant to a purpose, because there is no longer one.",
                "Clear the token when the stay closes, and clear the ones already stored."));
        }

        return findings;
    }

    /// <summary>
    /// Acts on the findings: clears tokens from closed stays and deletes
    /// anything past its stated retention.
    ///
    /// Deliberately a button rather than a silent background job. Deletion is
    /// not reversible, the counts it reports are what a DPO will be shown, and
    /// an operator ought to be the one who decided.
    /// </summary>
    public async Task<(long TokensCleared, long RowsDeleted)> EnforceAsync()
    {
        await using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync();

        await using var clear = conn.CreateCommand();
        clear.CommandText =
            "UPDATE ParkingSessions SET VehicleToken = '' " +
            "WHERE ExitedUtc IS NOT NULL AND VehicleToken <> ''";
        long cleared = await clear.ExecuteNonQueryAsync();

        long deleted = 0;
        foreach (var p in Policy.Where(x => x.Days is not null))
        {
            await using var del = conn.CreateCommand();
            del.CommandText =
                $"DELETE FROM {p.Table} WHERE {AgeColumn[p.Table]} < $cutoff";
            del.Parameters.AddWithValue("$cutoff", DateTime.UtcNow.AddDays(-p.Days!.Value));
            deleted += await del.ExecuteNonQueryAsync();
        }

        return (cleared, deleted);
    }

    public static string ClassLabel(DataClass c) => c switch
    {
        DataClass.None => "No personal data",
        DataClass.Pseudonymous => "Pseudonymous — still personal data",
        _ => "Personal data"
    };
}
