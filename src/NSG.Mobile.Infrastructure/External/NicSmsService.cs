using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSG.Mobile.Application.Interfaces.Infrastructure;
using NSG.Mobile.Infrastructure.Options;

namespace NSG.Mobile.Infrastructure.External;

/// <summary>
/// Production Government (NIC / CDAC) SMS gateway client using <c>multipart/form-data</c> POST.
/// Never logs OTP values, gateway PINs, full mobile numbers, or raw request payloads.
/// Note: <c>API000</c> indicates gateway acceptance only — not confirmed handset delivery.
/// </summary>
public sealed class NicSmsService : INicSmsService
{
    private static readonly Regex RequestIdPattern = new(
        @"(?:request[_\s-]*id|req[_\s-]*id|msgid|message[_\s-]*id)\s*[:=]\s*([A-Za-z0-9\-_]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ErrorCodePattern = new(
        @"\b(API\d{3}|[1-9]\d{2})\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _httpClient;
    private readonly SmsOptions _options;
    private readonly ILogger<NicSmsService> _logger;

    public NicSmsService(HttpClient httpClient, IOptions<SmsOptions> options, ILogger<NicSmsService> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<SmsSendResult> SendOtpAsync(
        string mobileNumber, string otpCode, string? templateId = null, CancellationToken cancellationToken = default)
    {
        string effectiveTemplateId = !string.IsNullOrWhiteSpace(templateId)
            ? templateId.Trim()
            : _options.EffectiveTemplateId.Trim();
        string effectiveSignature = _options.EffectiveSignature.Trim();
        string messageTemplate = string.IsNullOrWhiteSpace(_options.MessageTemplate)
            ? SmsOptions.DefaultMessageTemplate
            : _options.MessageTemplate;

        if (!Uri.TryCreate(_options.BaseUrl, UriKind.Absolute, out Uri? endpoint)
            || !string.Equals(endpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(_options.Username)
            || string.IsNullOrWhiteSpace(_options.Pin)
            || string.IsNullOrWhiteSpace(effectiveSignature)
            || string.IsNullOrWhiteSpace(_options.DltEntityId)
            || string.IsNullOrWhiteSpace(effectiveTemplateId)
            || string.IsNullOrWhiteSpace(otpCode)
            || !messageTemplate.Contains("{OTP}", StringComparison.Ordinal))
        {
            _logger.LogError("SMS gateway configuration is incomplete or invalid; OTP was not sent.");
            return new SmsSendResult(false, ErrorMessage: "SMS gateway configuration is incomplete.", Outcome: SmsSendOutcome.DefiniteFailure);
        }

        string formattedMobile = FormatDestinationMobile(mobileNumber);
        if (string.IsNullOrWhiteSpace(formattedMobile))
        {
            _logger.LogWarning("SMS send aborted due to invalid destination mobile format.");
            return new SmsSendResult(false, ErrorMessage: "Invalid destination mobile number.", Outcome: SmsSendOutcome.DefiniteFailure);
        }

        string message = messageTemplate.Replace("{OTP}", otpCode, StringComparison.Ordinal);

        using MultipartFormDataContent form = new()
        {
            { new StringContent(_options.Username.Trim()), "username" },
            { new StringContent(_options.Pin), "pin" },
            { new StringContent(message), "message" },
            { new StringContent(formattedMobile), "mnumber" },
            { new StringContent(effectiveSignature), "signature" },
            { new StringContent(_options.DltEntityId.Trim()), "dlt_entity_id" },
            { new StringContent(effectiveTemplateId), "dlt_template_id" }
        };

        using HttpRequestMessage request = new(HttpMethod.Post, endpoint)
        {
            Content = form
        };

        int timeoutSeconds = Math.Clamp(_options.TimeoutSeconds, 1, 120);
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token);
            string body = await response.Content.ReadAsStringAsync(timeoutCts.Token);

            if (!response.IsSuccessStatusCode)
            {
                int statusCode = (int)response.StatusCode;
                // 5xx (e.g. 502/503/504) may occur after the upstream gateway accepted the SMS; only 4xx is a definite rejection.
                SmsSendOutcome httpOutcome = statusCode >= 500
                    ? SmsSendOutcome.Uncertain
                    : SmsSendOutcome.DefiniteFailure;
                _logger.LogError("SMS gateway returned HTTP status {StatusCode} (outcome={Outcome}).", statusCode, httpOutcome);
                return new SmsSendResult(false, ErrorMessage: $"SMS gateway returned HTTP {statusCode}.", Outcome: httpOutcome);
            }

            (bool accepted, string? requestId, string? errorCode) = ParseGatewayResponse(body);
            if (!accepted)
            {
                _logger.LogError("SMS gateway rejected request with error category {ErrorCode}.", errorCode ?? "Unknown");
                return new SmsSendResult(false, ErrorMessage: "SMS gateway rejected the request.", Outcome: SmsSendOutcome.DefiniteFailure);
            }

            _logger.LogInformation(
                "SMS gateway accepted OTP request (not confirmed handset delivery). RequestId={RequestId}",
                requestId ?? "unavailable");
            return new SmsSendResult(true, MessageId: requestId, Outcome: SmsSendOutcome.Accepted);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("SMS gateway request was cancelled by caller; delivery outcome uncertain.");
            return new SmsSendResult(false, ErrorMessage: "SMS gateway request was cancelled.", Outcome: SmsSendOutcome.Uncertain);
        }
        catch (OperationCanceledException)
        {
            _logger.LogError("SMS gateway request timed out after {TimeoutSeconds}s; delivery outcome uncertain.", timeoutSeconds);
            return new SmsSendResult(false, ErrorMessage: "SMS gateway request timed out.", Outcome: SmsSendOutcome.Uncertain);
        }
        catch (HttpRequestException ex)
        {
            // Only DNS, TLS handshake, and proxy-tunnel failures are guaranteed to occur before any HTTP request bytes are sent.
            // ConnectionError can occur on pooled/reused connections or mid-send resets, so it is classified as Uncertain.
            bool definitePreSendFailure = ex.HttpRequestError is HttpRequestError.NameResolutionError
                or HttpRequestError.SecureConnectionError
                or HttpRequestError.ProxyTunnelError;
            SmsSendOutcome outcome = definitePreSendFailure ? SmsSendOutcome.DefiniteFailure : SmsSendOutcome.Uncertain;
            _logger.LogError(ex, "SMS gateway HTTP transport failure ({HttpRequestError}, outcome={Outcome}).", ex.HttpRequestError, outcome);
            return new SmsSendResult(false, ErrorMessage: "SMS gateway transport failure.", Outcome: outcome);
        }
        catch (IOException ex)
        {
            _logger.LogError(ex, "SMS gateway I/O failure during response read; delivery outcome uncertain.");
            return new SmsSendResult(false, ErrorMessage: "SMS gateway I/O failure.", Outcome: SmsSendOutcome.Uncertain);
        }
    }

    internal static (bool Accepted, string? RequestId, string? ErrorCode) ParseGatewayResponse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return (false, null, "EmptyResponse");

        string trimmed = body.Trim();

        // Try JSON response format first if applicable
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmed);
                JsonElement root = doc.RootElement;
                string? status = TryGetString(root, "status") ?? TryGetString(root, "code") ?? TryGetString(root, "responseCode");
                string? reqId = TryGetString(root, "requestId") ?? TryGetString(root, "request_id") ?? TryGetString(root, "messageId");
                if (string.Equals(status, "API000", StringComparison.OrdinalIgnoreCase))
                    return (true, string.IsNullOrWhiteSpace(reqId) ? null : reqId, null);
                if (!string.IsNullOrWhiteSpace(status))
                    return (false, null, status);
            }
            catch (JsonException)
            {
                // Fall through to plain-text parsing
            }
        }

        if (trimmed.Contains("API000", StringComparison.OrdinalIgnoreCase))
        {
            Match reqMatch = RequestIdPattern.Match(trimmed);
            string? reqId = reqMatch.Success ? reqMatch.Groups[1].Value : null;
            return (true, reqId, null);
        }

        Match errMatch = ErrorCodePattern.Match(trimmed);
        return (false, null, errMatch.Success ? errMatch.Groups[1].Value : "GatewayRejected");
    }

    private static string? TryGetString(JsonElement root, string propertyName)
    {
        foreach (JsonProperty prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString();
            }
        }
        return null;
    }

    private static string FormatDestinationMobile(string mobileNumber)
    {
        if (string.IsNullOrWhiteSpace(mobileNumber))
            return string.Empty;

        string cleaned = mobileNumber.Trim();
        if (cleaned.StartsWith('+'))
            cleaned = cleaned[1..];

        foreach (char c in cleaned)
        {
            if (!char.IsAsciiDigit(c))
                return string.Empty;
        }

        return cleaned.Length is 10 or 12 ? cleaned : string.Empty;
    }
}
