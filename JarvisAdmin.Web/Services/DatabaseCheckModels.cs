namespace JarvisAdmin.Web.Services;

// Shape shared by every database-check stored procedure (matches the #TempPayments layout the
// stored procedures already return: OrganizationName, SystemArea, DatabaseCheck, DatabaseKey,
// Field1, Field2). Materialized via EF Core's Database.SqlQuery<T>, which requires a settable POCO.
public class DatabaseCheckRow
{
    // Nullable: the dbcheck_ procs LEFT JOIN Organization, and dbcheck_SeasonPass deliberately
    // returns rows whose OrganizationName is NULL (e.g. orphaned SeasonPassId rows).
    public string? OrganizationName { get; set; }
    public string SystemArea { get; set; } = null!;
    public string DatabaseCheck { get; set; } = null!;
    public int DatabaseKey { get; set; }
    public string? Field1 { get; set; }
    public string? Field2 { get; set; }
}

// Result shape of the shift_bypaymenttype stored procedure.
internal class PaymentTypeTotal
{
    public string? PaymentType { get; set; }
    public decimal? TotalReceived { get; set; }
}
