using System.Data;
using JarvisAdmin.Web.Data.Jarvis;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JarvisAdmin.Web.Services;

// Saves an MX Merchant organization's API credentials into Organization.MerchantAcctNbr / MerchantAcctKey /
// MerchantSecretKey - the JRMAdmin version of the old JarvisAdmin JarvisMgmt/EncryptMerchant.aspx, MX only.
// Each value is RC4-encrypted (password "sorganizationc" + OrganizationKey), stored as the cipher string's
// UTF-8 bytes, and written through the shared admin_updatemerchantapi proc, exactly as that page did.
//
// Column meaning for MX, from Jarvis2024 Payments/PaymentService.vb (ReadMerchantCredentials and callers):
//   MerchantAcctNbr   -> MX Merchant ID ("merchantId" in the payment JSON)
//   MerchantAcctKey   -> MX API key     (Basic auth user name)
//   MerchantSecretKey -> MX API secret  (Basic auth password)
// ReadMerchantCredentials only reads the key when MerchantAcctNbr is also set, so all three are required.
public class MxKeysService(IDbContextFactory<JarvisDbContext> dbFactory)
{
    public const string MxGateway = "MXGateway";

    public async Task<List<OrganizationListItem>> GetMxOrganizationListAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Organizations
            .Where(o => o.GatewayUsed == MxGateway)
            .OrderBy(o => o.OrganizationName)
            .Select(o => new OrganizationListItem(
                o.OrganizationKey,
                o.OrganizationName + " (" + o.OrganizationKey + ")" + (o.Status == "I" ? " - Inactive" : "")))
            .ToListAsync();
    }

    // What's on file now, for display: the Merchant ID in full, the API key's last 4, and whether a secret exists.
    public async Task<MxKeysStatus?> GetStatusAsync(int organizationKey)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var org = await db.Organizations.AsNoTracking()
            .Where(o => o.OrganizationKey == organizationKey)
            .Select(o => new { o.GatewayUsed, o.MerchantAcctNbr, o.MerchantAcctKey, o.MerchantSecretKey })
            .FirstOrDefaultAsync();
        if (org is null)
            return null;

        string? merchantId = org.MerchantAcctNbr is { Length: > 0 } nbr ? JarvisRc4.DecryptMerchantValue(organizationKey, nbr) : null;
        string? apiKey = org.MerchantAcctKey is { Length: > 0 } key ? JarvisRc4.DecryptMerchantValue(organizationKey, key) : null;

        return new MxKeysStatus(
            org.GatewayUsed,
            merchantId,
            apiKey is null ? null : (apiKey.Length > 4 ? "…" + apiKey[^4..] : "(set)"),
            org.MerchantSecretKey is { Length: > 0 });
    }

    public async Task SaveAsync(int organizationKey, string merchantId, string apiKey, string apiSecret)
    {
        merchantId = merchantId.Trim();
        apiKey = apiKey.Trim();
        apiSecret = apiSecret.Trim();
        if (merchantId.Length == 0 || apiKey.Length == 0 || apiSecret.Length == 0)
            throw new InvalidOperationException("Merchant ID, API Key and API Secret are all required.");

        await using var db = await dbFactory.CreateDbContextAsync();

        var gateway = await db.Organizations.Where(o => o.OrganizationKey == organizationKey)
            .Select(o => o.GatewayUsed).FirstOrDefaultAsync()
            ?? throw new InvalidOperationException($"No organization was found with key {organizationKey}.");
        if (gateway != MxGateway)
            throw new InvalidOperationException($"This organization uses {gateway}, not MX Merchant. Only MX keys can be saved here.");

        var encMerchantId = EncryptVerified(organizationKey, merchantId, "Merchant ID");
        var encApiKey = EncryptVerified(organizationKey, apiKey, "API Key");
        var encApiSecret = EncryptVerified(organizationKey, apiSecret, "API Secret");

        await db.Database.ExecuteSqlRawAsync(
            "EXEC dbo.admin_updatemerchantapi @OrganizationKey, @MerchantAcctNbr, @MerchantAcctKey, @MerchantSecretKey",
            new SqlParameter("@OrganizationKey", SqlDbType.Int) { Value = organizationKey },
            new SqlParameter("@MerchantAcctNbr", SqlDbType.VarBinary, 255) { Value = encMerchantId },
            new SqlParameter("@MerchantAcctKey", SqlDbType.VarBinary, 255) { Value = encApiKey },
            new SqlParameter("@MerchantSecretKey", SqlDbType.VarBinary, 255) { Value = encApiSecret });

        // Read the row back and decrypt it the way Jarvis will, so a bad save is reported right away.
        var saved = await db.Organizations.AsNoTracking()
            .Where(o => o.OrganizationKey == organizationKey)
            .Select(o => new { o.MerchantAcctNbr, o.MerchantAcctKey, o.MerchantSecretKey })
            .FirstAsync();
        if (!ReadsBackAs(organizationKey, saved.MerchantAcctNbr, merchantId)
            || !ReadsBackAs(organizationKey, saved.MerchantAcctKey, apiKey)
            || !ReadsBackAs(organizationKey, saved.MerchantSecretKey, apiSecret))
        {
            throw new InvalidOperationException("The keys were saved, but they did not decrypt back to the values entered. Please check them before taking payments.");
        }
    }

    private static byte[] EncryptVerified(int organizationKey, string plainText, string fieldName)
    {
        var encrypted = JarvisRc4.EncryptMerchantValue(organizationKey, plainText);
        if (encrypted.Length > 255)
            throw new InvalidOperationException($"{fieldName} is too long to store.");
        if (JarvisRc4.DecryptMerchantValue(organizationKey, encrypted) != plainText)
            throw new InvalidOperationException($"{fieldName} contains characters that can't be stored. Nothing was saved.");
        return encrypted;
    }

    private static bool ReadsBackAs(int organizationKey, byte[]? stored, string expected) =>
        stored is { Length: > 0 } && JarvisRc4.DecryptMerchantValue(organizationKey, stored) == expected;
}

public sealed record MxKeysStatus(string GatewayUsed, string? MerchantId, string? ApiKeyHint, bool HasSecret);
