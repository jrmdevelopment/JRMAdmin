using System.Text;

namespace JarvisAdmin.Web.Services;

// Faithful port of the legacy RC4Encrypt.vb (Jarvis2024 DBAccessLayer / JarvisAdmin DataAccess), used for
// the Organization merchant credential columns (MerchantAcctNbr / MerchantAcctKey / MerchantSecretKey).
// RC4 is symmetric, so the same operation encrypts and decrypts. Uses Microsoft.VisualBasic.Strings.Asc/Chr
// rather than a plain (char) cast so byte values in the 128-255 range round-trip exactly as VB's Asc/Chr did,
// since the stored ciphertext is produced and read through VB's Asc/Chr semantics. On disk the cipher string
// is stored as its UTF-8 bytes.
public static class JarvisRc4
{
    // Every legacy caller uses "sorganizationc" + OrganizationKey as the RC4 password.
    public static string MerchantPassword(int organizationKey) => "sorganizationc" + organizationKey;

    public static string EnDeCrypt(string password, string text)
    {
        var sbox = new int[256];
        var key = new int[256];
        var passwordLength = password.Length;

        for (var a = 0; a < 256; a++)
        {
            key[a] = Microsoft.VisualBasic.Strings.Asc(password[a % passwordLength]);
            sbox[a] = a;
        }

        var b = 0;
        for (var a = 0; a < 256; a++)
        {
            b = (b + sbox[a] + key[a]) % 256;
            (sbox[a], sbox[b]) = (sbox[b], sbox[a]);
        }

        var result = new StringBuilder(text.Length);
        var i = 0;
        var j = 0;
        foreach (var ch in text)
        {
            i = (i + 1) % 256;
            j = (j + sbox[i]) % 256;
            (sbox[i], sbox[j]) = (sbox[j], sbox[i]);

            var k = sbox[(sbox[i] + sbox[j]) % 256];
            var outByte = Microsoft.VisualBasic.Strings.Asc(ch) ^ k;
            result.Append(Microsoft.VisualBasic.Strings.Chr(outByte));
        }

        return result.ToString();
    }

    // Plain text -> the bytes stored in the Organization column (as EncryptMerchant.aspx did).
    public static byte[] EncryptMerchantValue(int organizationKey, string plainText) =>
        Encoding.UTF8.GetBytes(EnDeCrypt(MerchantPassword(organizationKey), plainText));

    // Stored Organization column bytes -> plain text (as PaymentService.vb ReadMerchantCredentials does).
    public static string DecryptMerchantValue(int organizationKey, byte[] stored) =>
        EnDeCrypt(MerchantPassword(organizationKey), Encoding.UTF8.GetString(stored));
}
