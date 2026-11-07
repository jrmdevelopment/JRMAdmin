using System;
using System.Collections.Generic;

namespace JarvisAdmin.Web.Data.Jarvis;

/// <summary>
/// One gift certificate payment row (Jarvis2024 gift certificates, 2026-11). A certificate is
/// charged on its own (Sell Gift Certificate). PaymentAmount includes ConvenienceFee. There is
/// no OrganizationKey column - the organization is GiftCertificate.OrganizationKey.
/// Audit triggers (Audit_PaymentGiftCertificate) - see the HasTrigger mapping.
/// </summary>
public partial class PaymentGiftCertificate
{
    public int PaymentGiftCertificateKey { get; set; }

    public int GiftCertificateKey { get; set; }

    public string PaymentType { get; set; } = null!;

    public decimal PaymentAmount { get; set; }

    public decimal ConvenienceFee { get; set; }

    public DateTime PaymentDate { get; set; }

    public string? RegistrationNbr { get; set; }

    public string? ConfirmationNbr { get; set; }

    public string? CheckNbr { get; set; }

    public string? PaymentId { get; set; }

    public string? PaymentToken { get; set; }

    public string? ValorTxnId { get; set; }

    public byte[]? CclastFour { get; set; }

    public byte[]? Ccexpiration { get; set; }

    public string? RevenueCode { get; set; }

    public int? ShiftKey { get; set; }

    public int? GroupId { get; set; }

    public string? MerchantBatchId { get; set; }

    public long? MerchantBatchIdNum { get; set; }

    public DateTime? PaymentReleaseDate { get; set; }

    public int? RefundedPaymentGiftCertificateKey { get; set; }

    public string? PaymentComments { get; set; }

    public string? PaymentPostedBy { get; set; }

    public string? LastUpdatedBy { get; set; }
}
