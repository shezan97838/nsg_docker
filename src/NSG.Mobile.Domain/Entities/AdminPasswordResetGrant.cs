namespace NSG.Mobile.Domain.Entities;

/// <summary>
/// Short-lived, single-use authorization grant proving an authenticated admin completed OTP verification for password reset.
/// Table <c>admin_password_reset_grants</c>. Only the SHA-256 hash of the token is stored; the token is bound to
/// <see cref="AdminProfileId"/>, expires quickly, and is consumed atomically with the password update. All timestamps are IST.
/// </summary>
public class AdminPasswordResetGrant
{
    /// <summary>Surrogate key (MySQL BIGINT).</summary>
    public long Id { get; set; }

    /// <summary>Owning admin profile (BIGINT, same type as <see cref="AdminProfile.Id"/>).</summary>
    public long AdminProfileId { get; set; }

    /// <summary>SHA-256 of the reset token, base64. Unique. Never the token.</summary>
    public string TokenHash { get; set; } = string.Empty;

    public DateTime ExpiresAtIst { get; set; }

    /// <summary>When the grant was consumed or invalidated (IST). Null while still usable.</summary>
    public DateTime? UsedAtIst { get; set; }

    public DateTime CreatedAtIst { get; set; } = NSG.Mobile.Domain.Common.IndianStandardTime.Now;

    public string? CreatedByIp { get; set; }
}
