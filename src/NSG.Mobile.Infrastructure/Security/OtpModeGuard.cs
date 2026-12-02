using NSG.Mobile.Infrastructure.Options;

namespace NSG.Mobile.Infrastructure.Security;

/// <summary>
/// Enforces environment-specific OTP mode rules.
/// Production must never run in <see cref="OtpMode.Demo"/>; Development and UAT allow Demo mode without extra flags;
/// other non-Development environments require explicit <see cref="OtpOptions.AllowDemoOutsideDevelopment"/> approval.
/// </summary>
public static class OtpModeGuard
{
    public static void EnsureAllowed(OtpOptions options, string? environmentName)
    {
        if (options.Mode != OtpMode.Demo)
            return;

        if (string.Equals(environmentName, "Production", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Otp:Mode=Demo is forbidden in Production. Configure Otp:Mode=Sms and provide Production SMS gateway configuration.");

        if (!string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(environmentName, "UAT", StringComparison.OrdinalIgnoreCase)
            && !options.AllowDemoOutsideDevelopment)
        {
            throw new InvalidOperationException(
                $"Otp:Mode=Demo is not allowed in environment '{environmentName ?? "unknown"}' unless Otp:AllowDemoOutsideDevelopment=true is explicitly set.");
        }
    }

    public static void EnsureDemoDatabase(OtpOptions options, string? environmentName, string? connectionString)
    {
        EnsureAllowed(options, environmentName);
    }
}
