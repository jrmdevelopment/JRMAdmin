using JarvisAdmin.Web.Data.Jarvis;
using Microsoft.EntityFrameworkCore;

namespace JarvisAdmin.Web.Services;

public class DatabaseChecksService(JarvisDbContext db)
{
    public async Task<List<DatabaseCheckRow>> RunShiftChecksAsync()
    {
        var rows = new List<DatabaseCheckRow>();

        rows.AddRange(await RunShiftKeyBlankCheckAsync());
        rows.AddRange(await RunUnbalancedShiftsCheckAsync());
        rows.AddRange(await RunStaleOpenShiftsCheckAsync());
        rows.AddRange(await RunEndedNotBalancedShiftsCheckAsync());

        return rows;
    }

    // All Sponsor-area checks live in dbcheck_Sponsor (create_dbcheck_sponsor.sql): duplicate
    // sponsors, overpaid pledges and unpaid pledges, in the standard dbcheck columns.
    public async Task<List<DatabaseCheckRow>> RunSponsorChecksAsync() =>
        await db.Database.SqlQuery<DatabaseCheckRow>($"EXEC dbcheck_Sponsor").ToListAsync();

    // All Donation-area checks live in dbcheck_Donation (Jarvis2024 database/create_dbcheck_donation.sql,
    // 2026-11-29): scholarship balances vs awards and status, awards with no account credit,
    // contribution vs payment, cross-organization rows, and donation setup gaps, in the standard
    // dbcheck columns. Leaves out org 32 and inactive organizations itself.
    public async Task<List<DatabaseCheckRow>> RunDonationChecksAsync() =>
        await db.Database.SqlQuery<DatabaseCheckRow>($"EXEC dbcheck_Donation").ToListAsync();

    // Flags active recurring-billing memberships (RecurringPaymentAddedDate set, not yet cancelled) at
    // MXGateway organizations that are missing the RecurringPaymentToken and/or MXVaultedCustomerId
    // they need for MX Merchant to actually process the recurring charge.
    public async Task<List<DatabaseCheckRow>> RunRecurringBillingChecksAsync() =>
        await (
            from m in db.Memberships
            join o in db.Organizations on m.OrganizationKey equals o.OrganizationKey
            where o.GatewayUsed == "MXGateway"
                  && o.OrganizationKey != 32
                  && m.RecurringPaymentAddedDate != null
                  && m.RecurringPaymentCancelDate == null
                  && (string.IsNullOrEmpty(m.RecurringPaymentToken) || m.MxVaultedCustomerId == null)
            select new DatabaseCheckRow
            {
                OrganizationName = o.OrganizationName,
                SystemArea = "Membership",
                DatabaseCheck = "Recurring billing missing MX token/vault customer ID",
                DatabaseKey = m.MembershipKey,
                Field1 = m.MemberFirstName,
                Field2 = m.MemberLastName
            }
        ).ToListAsync();

    // Flags shifts at MXGateway organizations using shifts that started more than 2 days ago
    // and were never ended - i.e. a shift that got left open. Shifts over 30 days old are
    // excluded along with every other Shift-area check.
    private async Task<List<DatabaseCheckRow>> RunStaleOpenShiftsCheckAsync()
    {
        var cutoff = DateTime.Now.AddDays(-2);
        var maxAge = DateTime.Now.AddDays(-30);

        return await (
            from s in db.Shifts
            join o in db.Organizations on s.OrganizationKey equals o.OrganizationKey
            where o.UseShifts && o.GatewayUsed == "MXGateway" && o.OrganizationKey != 32
                  && s.ShiftStartDate < cutoff
                  && s.ShiftStartDate >= maxAge
                  && s.ShiftEndDate == null
            select new DatabaseCheckRow
            {
                OrganizationName = o.OrganizationName,
                SystemArea = "Shift",
                DatabaseCheck = "Shift open more than 2 days",
                DatabaseKey = s.ShiftKey,
                Field1 = s.ShiftStartDate.ToString("MM/dd/yyyy"),
                Field2 = s.ShiftStartName
            }
        ).ToListAsync();
    }

    // Flags shifts at MXGateway organizations that were ended but never balanced.
    // Shifts started within the last 2 days are given a grace period and excluded,
    // since staff may not have gotten around to balancing them yet.
    private async Task<List<DatabaseCheckRow>> RunEndedNotBalancedShiftsCheckAsync()
    {
        var cutoff = DateTime.Now.AddDays(-2);
        var maxAge = DateTime.Now.AddDays(-30);

        return await (
            from s in db.Shifts
            join o in db.Organizations on s.OrganizationKey equals o.OrganizationKey
            where o.UseShifts && o.GatewayUsed == "MXGateway" && o.OrganizationKey != 32
                  && s.ShiftStartDate >= maxAge
                  && s.ShiftStartDate < cutoff
                  && s.ShiftEndDate != null
                  && s.BalancedOn == null
            select new DatabaseCheckRow
            {
                OrganizationName = o.OrganizationName,
                SystemArea = "Shift",
                DatabaseCheck = "Shift ended but not balanced",
                DatabaseKey = s.ShiftKey,
                Field1 = s.ShiftStartDate.ToString("MM/dd/yyyy"),
                Field2 = s.ShiftStartName
            }
        ).ToListAsync();
    }

    // dbcheck_SeasonPass returns the standard dbcheck columns
    // (OrganizationName, SystemArea, DatabaseCheck, DatabaseKey, Field1, Field2); it already
    // leaves out org 32 itself.
    public async Task<List<DatabaseCheckRow>> RunSeasonPassChecksAsync() =>
        await db.Database.SqlQuery<DatabaseCheckRow>($"EXEC dbcheck_seasonpass").ToListAsync();

    private async Task<List<DatabaseCheckRow>> RunShiftKeyBlankCheckAsync() =>
        await db.Database.SqlQuery<DatabaseCheckRow>($"EXEC dbcheck_shiftkeyblank").ToListAsync();

    // Ported from the old admin tool's CheckUnbalancedShifts VB function - dbcheck_shiftendbalance
    // was never a real stored procedure, it was this application-code check. Re-checks every
    // already-balanced shift from the last 30 days (excluding the most recent 4 days, which may
    // still be actively worked) against shift_bypaymenttype's live payment totals, flagging any
    // shift whose drawer totals no longer match - i.e. a payment was added/changed/removed after
    // the shift was balanced.
    private async Task<List<DatabaseCheckRow>> RunUnbalancedShiftsCheckAsync()
    {
        var startDate = DateTime.Now.AddDays(-30);
        var endDate = DateTime.Now.AddDays(-4);

        var candidateShifts = await (
            from s in db.Shifts
            join o in db.Organizations on s.OrganizationKey equals o.OrganizationKey
            where o.UseShifts && o.OrganizationKey != 32
                  && s.ShiftStartDate >= startDate && s.ShiftStartDate <= endDate
                  && s.BalancedOn != null
            select new
            {
                s.ShiftKey,
                s.OrganizationKey,
                o.OrganizationName,
                s.ShiftStartDate,
                s.ShiftStartName,
                DrawerCash = s.DrawerTotalCash ?? 0m,
                DrawerChecks = s.DrawerTotalChecks ?? 0m,
                DrawerCreditCard = s.DrawerTotalCreditCard ?? 0m
            }
        ).ToListAsync();

        var rows = new List<DatabaseCheckRow>();

        foreach (var shift in candidateShifts)
        {
            var paymentTotals = await db.Database
                .SqlQuery<PaymentTypeTotal>($"EXEC shift_bypaymenttype @OrganizationKey = {shift.OrganizationKey}, @ShiftKey = {shift.ShiftKey}")
                .ToListAsync();

            var totalCash = 0m;
            var totalChecks = 0m;
            var totalCreditCards = 0m;

            foreach (var pt in paymentTotals)
            {
                var received = pt.TotalReceived ?? 0m;
                switch (pt.PaymentType)
                {
                    case "Cash":
                        totalCash += received;
                        break;
                    case "Check":
                        totalChecks += received;
                        break;
                    case "Credit Card":
                    case "CC Swipe":
                        totalCreditCards += received;
                        break;
                }
            }

            if (totalCash != shift.DrawerCash || totalChecks != shift.DrawerChecks || totalCreditCards != shift.DrawerCreditCard)
            {
                rows.Add(new DatabaseCheckRow
                {
                    OrganizationName = shift.OrganizationName,
                    SystemArea = "Shift",
                    DatabaseCheck = "Balanced shift no longer balanced",
                    DatabaseKey = shift.ShiftKey,
                    Field1 = shift.ShiftStartDate.ToString("MM/dd/yyyy"),
                    Field2 = shift.ShiftStartName
                });
            }
        }

        return rows;
    }
}
