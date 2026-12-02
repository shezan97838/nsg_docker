using Microsoft.Extensions.Configuration;
using NSG.Mobile.Infrastructure.Options;

namespace NSG.Mobile.Infrastructure.Security;

/// <summary>
/// Refuses to start the host with a missing, placeholder or weak secret. The committed <c>appsettings.json</c> carries
/// <c>REPLACE_*</c> placeholders that are public: a deployment that forgets the environment variables must stop, not sign tokens
/// with a key everybody knows. Messages never include the offending value.
/// </summary>
public static class StartupSecretsValidator
{
    private const string PlaceholderPrefix = "REPLACE_";
    private const int MinJwtSecretBytes = 32;

    public static void EnsureValid(IConfiguration configuration, string? environmentName = null)
    {
        string jwt = configuration["Jwt:Secret"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(jwt) || jwt.StartsWith(PlaceholderPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException("Jwt:Secret is not configured (empty or a placeholder). Set the Jwt__Secret environment variable to a random value of at least 32 bytes.");
        if (System.Text.Encoding.UTF8.GetByteCount(jwt) < MinJwtSecretBytes)
            throw new InvalidOperationException("Jwt:Secret is too short: HMAC-SHA256 needs at least 32 bytes of random key material.");

        RequireSet(configuration, "Jwt:Issuer");
        RequireSet(configuration, "Jwt:Audience");

        RequireBase64(configuration, "Encryption:Key", exactBytes: 32);

        if (string.Equals(environmentName, "Production", StringComparison.OrdinalIgnoreCase))
        {
            OtpOptions otp = configuration.GetSection(OtpOptions.SectionName).Get<OtpOptions>() ?? new OtpOptions();
            if (otp.Mode == OtpMode.Sms)
            {
                ValidateProductionSmsConfiguration(configuration);
            }
        }
    }

    private static void ValidateProductionSmsConfiguration(IConfiguration configuration)
    {
        string baseUrl = configuration["Sms:BaseUrl"] ?? string.Empty;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri) || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Sms:BaseUrl must be a valid HTTPS URL when Otp:Mode=Sms in Production.");

        RequireSet(configuration, "Sms:Username");
        RequireSet(configuration, "Sms:Pin");

        string signature = configuration["Sms:Signature"] ?? string.Empty;
        string senderId = configuration["Sms:SenderId"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(signature) && string.IsNullOrWhiteSpace(senderId))
            throw new InvalidOperationException("Sms:Signature (or Sms:SenderId) is not configured.");

        RequireSet(configuration, "Sms:DltEntityId");

        string dltTemplateId = configuration["Sms:DltTemplateId"] ?? string.Empty;
        string templateId = configuration["Sms:TemplateId"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(dltTemplateId) && string.IsNullOrWhiteSpace(templateId))
            throw new InvalidOperationException("Sms:DltTemplateId (or Sms:TemplateId) is not configured.");

        string messageTemplate = configuration["Sms:MessageTemplate"] ?? SmsOptions.DefaultMessageTemplate;
        if (string.IsNullOrWhiteSpace(messageTemplate) || !messageTemplate.Contains("{OTP}", StringComparison.Ordinal))
            throw new InvalidOperationException("Sms:MessageTemplate must contain the '{OTP}' placeholder.");
    }

    private static void RequireSet(IConfiguration configuration, string key)
    {
        string value = configuration[key] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith(PlaceholderPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"{key} is not configured (empty or a placeholder).");
    }

    private static byte[] RequireBase64(IConfiguration configuration, string key, int exactBytes = 0, int minBytes = 0)
    {
        string value = configuration[key] ?? string.Empty;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(value); }
        catch (FormatException) { throw new InvalidOperationException($"{key} must be a base64 string (it is empty, a placeholder or malformed)."); }

        if ((exactBytes > 0 && bytes.Length != exactBytes) || (minBytes > 0 && bytes.Length < minBytes))
            throw new InvalidOperationException($"{key} has the wrong length: expected {(exactBytes > 0 ? $"exactly {exactBytes}" : $"at least {minBytes}")} bytes.");
        return bytes;
    }
}
