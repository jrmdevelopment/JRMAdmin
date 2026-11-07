using System;
using System.Collections.Generic;

namespace JarvisAdmin.Web.Data.Jarvis;

/// <summary>
/// A gift certificate (Jarvis2024, 2026-11). Mapped here only so the MX reconciliation can reach
/// a PaymentGiftCertificate row's organization - JRMAdmin reads it and never writes it. The
/// certificate code is deliberately not mapped: it is redeemable like cash.
/// </summary>
public partial class GiftCertificate
{
    public int GiftCertificateKey { get; set; }

    public int OrganizationKey { get; set; }

    public decimal Amount { get; set; }

    public int PurchaserAccountKey { get; set; }

    public string CertificateStatus { get; set; } = null!;

    public int? GiftCertificateTypeKey { get; set; }
}
