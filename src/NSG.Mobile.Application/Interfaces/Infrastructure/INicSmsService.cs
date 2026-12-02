namespace NSG.Mobile.Application.Interfaces.Infrastructure;

/// <summary>
/// NIC SMS gateway abstraction for OTP delivery.
/// SOW §3.7: "Mobile OTP is sent via NIC-approved SMS gateway."
/// SOW §4: "NIC-approved SMS service for OTP."
/// 
/// OPEN QUESTION: Exact NIC SMS gateway API contract is not provided in the SOW.
/// This interface defines the minimal contract; implementation will adapt to the actual gateway.
/// </summary>
public interface INicSmsService
{
    /// <summary>Send an OTP message to the specified mobile number.</summary>
    Task<SmsSendResult> SendOtpAsync(string mobileNumber, string otpCode, string? templateId = null, CancellationToken cancellationToken = default);
}

public enum SmsSendOutcome
{
    /// <summary>Gateway explicitly accepted the request (e.g., API000). Not confirmed handset delivery.</summary>
    Accepted = 0,

    /// <summary>Definite failure before or at the gateway (invalid config/input, HTTP 4xx/5xx, explicit gateway rejection).</summary>
    DefiniteFailure = 1,

    /// <summary>Uncertain outcome (e.g., HTTP timeout or transport failure after request may have reached the gateway).</summary>
    Uncertain = 2
}

public record SmsSendResult(bool Success, string? MessageId = null, string? ErrorMessage = null, SmsSendOutcome? Outcome = null)
{
    public SmsSendOutcome EffectiveOutcome => Outcome ?? (Success ? SmsSendOutcome.Accepted : SmsSendOutcome.DefiniteFailure);
}
