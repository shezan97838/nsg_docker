using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSG.Mobile.Application.Common;
using NSG.Mobile.Application.Interfaces.Infrastructure;
using NSG.Mobile.Application.Interfaces.Repositories;
using NSG.Mobile.Application.Interfaces.Services;
using NSG.Mobile.Domain.Common;
using NSG.Mobile.Domain.Entities;
using NSG.Mobile.Domain.Enums;
using NSG.Mobile.Infrastructure.Options;

namespace NSG.Mobile.Infrastructure.Security;

/// <summary>
/// OTP generation, hashing, verification, and SMS dispatch.
/// Enforces attempt limits, temporary purpose-specific lock, expiration, cooldown, hourly generation cap,
/// prior-OTP invalidation, and purpose isolation.
/// OTP values are hashed before storage — never stored in plaintext.
/// </summary>
public class OtpService : IOtpService
{
    private readonly IOtpRequestRepository _otpRepository;
    private readonly INicSmsService _smsService;
    private readonly SecurityOptions _securityOptions;
    private readonly OtpOptions _otpOptions;
    private readonly TimeProvider _time;
    private readonly ILogger<OtpService> _logger;

    public OtpService(
        IOtpRequestRepository otpRepository,
        INicSmsService smsService,
        IOptions<SecurityOptions> securityOptions,
        IOptions<OtpOptions> otpOptions,
        IHostEnvironment environment,
        ILogger<OtpService> logger,
        TimeProvider? timeProvider = null)
    {
        _otpRepository = otpRepository;
        _smsService = smsService;
        _securityOptions = securityOptions.Value;
        _otpOptions = otpOptions.Value;
        _time = timeProvider ?? TimeProvider.System;

        // Second line of defence behind the startup check in Program.cs: a demo-mode service cannot even be constructed in Production.
        OtpModeGuard.EnsureAllowed(_otpOptions, environment.EnvironmentName);
        _logger = logger;
    }

    private DateTime Now() => IndianStandardTime.ConvertFromUtc(_time.GetUtcNow().UtcDateTime);

    public async Task<OtpGenerationResult> GenerateAndSendAsync(
        string normalizedMobileNumber, OtpPurpose purpose, CancellationToken cancellationToken = default)
    {
        bool demo = _otpOptions.Mode == OtpMode.Demo;
        string otpCode = demo ? OtpOptions.DemoCode : GenerateSecureOtp(_securityOptions.OtpLength);

        OtpRequest? createdRequest = null;
        OtpGenerationResult? earlyFailure = await _otpRepository.ExecuteAtomicAsync<OtpGenerationResult?>(
            normalizedMobileNumber,
            purpose,
            async ct =>
            {
                DateTime now = Now();

                // 1. Purpose-specific temporary lock check (15 minutes after 5 incorrect attempts)
                DateTime? lockedUntil = await _otpRepository.GetActiveLockUntilAsync(normalizedMobileNumber, purpose, now, ct);
                if (lockedUntil.HasValue && lockedUntil.Value > now)
                {
                    return new OtpGenerationResult(false, null, ApiErrorCodes.OtpLocked, FormatLockMessage(lockedUntil.Value, now));
                }

                // 2. Resend cooldown check (60 seconds)
                OtpRequest? latestOtp = await _otpRepository.GetLatestByMobileAndPurposeAsync(normalizedMobileNumber, purpose, ct);
                if (latestOtp != null)
                {
                    DateTime cooldownEnd = latestOtp.CreatedAt.AddSeconds(_securityOptions.OtpResendCooldownSeconds);
                    if (now < cooldownEnd)
                    {
                        int remainingSeconds = Math.Max(1, (int)Math.Ceiling((cooldownEnd - now).TotalSeconds));
                        return new OtpGenerationResult(
                            false,
                            null,
                            ApiErrorCodes.OtpResendCooldown,
                            $"Please wait {remainingSeconds} second(s) before requesting another OTP.");
                    }
                }

                // 3. Rolling hourly generation limit check (5 per 60 minutes)
                DateTime windowStart = now.AddMinutes(-_securityOptions.OtpGenerationWindowMinutes);
                int sentInWindow = await _otpRepository.CountSinceAsync(normalizedMobileNumber, purpose, windowStart, ct);
                if (sentInWindow >= _securityOptions.OtpMaxGenerationCount)
                {
                    DateTime? oldest = await _otpRepository.GetOldestCreatedAtSinceAsync(normalizedMobileNumber, purpose, windowStart, ct);
                    int retryMinutes = oldest.HasValue
                        ? Math.Max(1, (int)Math.Ceiling((oldest.Value.AddMinutes(_securityOptions.OtpGenerationWindowMinutes) - now).TotalMinutes))
                        : _securityOptions.OtpGenerationWindowMinutes;
                    return new OtpGenerationResult(
                        false,
                        null,
                        ApiErrorCodes.OtpRateLimited,
                        $"Maximum OTP generation limit reached. Please try again in {retryMinutes} minute(s).");
                }

                // 4. Immediately invalidate all previous active OTPs for this mobile and purpose
                await _otpRepository.InvalidateActiveOtpsAsync(normalizedMobileNumber, purpose, now, ct);

                Guid referenceId = Guid.NewGuid();
                OtpRequest otpRequest = new()
                {
                    ReferenceId = referenceId,
                    MobileNumber = normalizedMobileNumber,
                    OtpHash = HashOtp(referenceId, otpCode),
                    Purpose = purpose,
                    AttemptCount = 0,
                    IsVerified = false,
                    IsInvalidated = false,
                    ExpiresAt = now.AddSeconds(_securityOptions.OtpExpirationSeconds),
                    CreatedAt = now
                };

                await _otpRepository.AddAsync(otpRequest, ct);
                createdRequest = otpRequest;
                return null;
            },
            cancellationToken);

        if (earlyFailure != null)
            return earlyFailure;

        if (demo)
        {
            // Demo mode: nothing is sent, and the OTP is neither logged nor claimed to have been delivered.
            _logger.LogWarning("DEMO OTP MODE: fixed OTP issued without SMS for purpose {Purpose}, reference {ReferenceId}", purpose, createdRequest!.ReferenceId);
            return new OtpGenerationResult(true, createdRequest.ReferenceId, ExpiresAtIst: createdRequest.ExpiresAt, IsDemo: true);
        }

        // Send OTP via the SMS gateway. A failure is a failure: there is deliberately no fallback to the demo code.
        // Only confirmed definite failures roll back the newly created OTP record; uncertain outcomes and post-transmission
        // exceptions retain the OTP record, cooldown, and quota so a delivered SMS can still be verified.
        SmsSendResult smsResult;
        try
        {
            smsResult = await _smsService.SendOtpAsync(normalizedMobileNumber, otpCode, cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SMS sending threw an exception for OTP purpose {Purpose}, reference {ReferenceId}; delivery outcome uncertain, OTP record retained.", purpose, createdRequest!.ReferenceId);
            return new OtpGenerationResult(
                false,
                createdRequest.ReferenceId,
                ApiErrorCodes.OtpSendFailed,
                "SMS delivery status is uncertain. If you receive the OTP, you may verify it; otherwise please try again shortly.",
                createdRequest.ExpiresAt,
                IsUncertain: true);
        }

        if (!smsResult.Success)
        {
            if (smsResult.EffectiveOutcome == SmsSendOutcome.Uncertain)
            {
                // Uncertain outcome (e.g., timeout or 5xx after request may have reached NIC): retain the OTP record,
                // cooldown, and hourly quota so a user who receives the SMS can still verify it.
                _logger.LogWarning(
                    "SMS gateway outcome uncertain for OTP purpose {Purpose}, reference {ReferenceId}: {Error}. OTP record retained.",
                    purpose,
                    createdRequest!.ReferenceId,
                    smsResult.ErrorMessage);
                return new OtpGenerationResult(
                    false,
                    createdRequest.ReferenceId,
                    ApiErrorCodes.OtpSendFailed,
                    "SMS delivery status is uncertain. If you receive the OTP, you may verify it; otherwise please try again shortly.",
                    createdRequest.ExpiresAt,
                    IsUncertain: true);
            }

            _logger.LogError("SMS sending failed for OTP purpose {Purpose}, reference {ReferenceId}: {Error}", purpose, createdRequest!.ReferenceId, smsResult.ErrorMessage);
            await RollbackFailedOtpAsync(normalizedMobileNumber, purpose, createdRequest.ReferenceId);
            return new OtpGenerationResult(false, null, ApiErrorCodes.OtpSendFailed, "Failed to send OTP via SMS.");
        }

        // Do NOT log the OTP value or mobile number
        _logger.LogInformation(
            "OTP accepted by SMS gateway for purpose {Purpose}, reference {ReferenceId}, requestId {ProviderRequestId}",
            purpose,
            createdRequest!.ReferenceId,
            smsResult.MessageId ?? "unavailable");

        return new OtpGenerationResult(true, createdRequest.ReferenceId, ExpiresAtIst: createdRequest.ExpiresAt);
    }

    private async Task RollbackFailedOtpAsync(string normalizedMobileNumber, OtpPurpose purpose, Guid referenceId)
    {
        try
        {
            await _otpRepository.ExecuteAtomicAsync(
                normalizedMobileNumber,
                purpose,
                async ct =>
                {
                    await _otpRepository.DeleteByReferenceIdAsync(referenceId, ct);
                    return true;
                },
                CancellationToken.None);
        }
        catch (Exception rollbackEx)
        {
            _logger.LogError(rollbackEx, "Failed to roll back OTP record {ReferenceId} after SMS send failure for purpose {Purpose}", referenceId, purpose);
        }
    }

    public async Task<OtpVerificationResult> VerifyAsync(
        Guid referenceId, string otpCode, OtpPurpose expectedPurpose, CancellationToken cancellationToken = default)
    {
        OtpRequest? initial = await _otpRepository.GetByReferenceIdAsync(referenceId, cancellationToken);
        if (initial == null || initial.Purpose != expectedPurpose)
            return new OtpVerificationResult(false, ApiErrorCodes.OtpInvalid, "Invalid OTP reference.");

        return await _otpRepository.ExecuteAtomicAsync(
            initial.MobileNumber,
            expectedPurpose,
            async ct =>
            {
                DateTime now = Now();

                // 1. Purpose-specific temporary lock check
                DateTime? lockedUntil = await _otpRepository.GetActiveLockUntilAsync(initial.MobileNumber, expectedPurpose, now, ct);
                if (lockedUntil.HasValue && lockedUntil.Value > now)
                {
                    return new OtpVerificationResult(false, ApiErrorCodes.OtpMaxAttemptsExceeded, FormatLockMessage(lockedUntil.Value, now));
                }

                OtpRequest? otpRequest = await _otpRepository.GetByReferenceIdAsync(referenceId, ct);
                if (otpRequest == null || otpRequest.Purpose != expectedPurpose)
                    return new OtpVerificationResult(false, ApiErrorCodes.OtpInvalid, "Invalid OTP reference.");

                if (otpRequest.IsVerified)
                    return new OtpVerificationResult(false, ApiErrorCodes.OtpInvalid, "OTP has already been used.");

                if (otpRequest.IsInvalidated)
                    return new OtpVerificationResult(false, ApiErrorCodes.OtpInvalid, "OTP is no longer valid. Please request a new OTP.");

                if (now > otpRequest.ExpiresAt)
                    return new OtpVerificationResult(false, ApiErrorCodes.OtpExpired, "OTP has expired.");

                if (otpRequest.AttemptCount >= _securityOptions.OtpMaxAttempts)
                    return new OtpVerificationResult(false, ApiErrorCodes.OtpMaxAttemptsExceeded, "Maximum verification attempts exceeded.");

                otpRequest.AttemptCount++;

                if (!VerifyHash(otpRequest.ReferenceId, otpCode, otpRequest.OtpHash))
                {
                    if (otpRequest.AttemptCount >= _securityOptions.OtpMaxAttempts)
                    {
                        otpRequest.IsInvalidated = true;
                        otpRequest.InvalidatedAt = now;
                        otpRequest.LockedUntil = now.AddMinutes(_securityOptions.OtpLockDurationMinutes);
                        await _otpRepository.UpdateAsync(otpRequest, ct);
                        return new OtpVerificationResult(
                            false,
                            ApiErrorCodes.OtpMaxAttemptsExceeded,
                            FormatLockMessage(otpRequest.LockedUntil.Value, now));
                    }

                    await _otpRepository.UpdateAsync(otpRequest, ct);
                    return new OtpVerificationResult(false, ApiErrorCodes.OtpInvalid, "Invalid OTP code.");
                }

                // Success — consume OTP and reset applicable attempt/lock state
                otpRequest.IsVerified = true;
                otpRequest.VerifiedAt = now;
                otpRequest.AttemptCount = 0;
                otpRequest.LockedUntil = null;
                await _otpRepository.UpdateAsync(otpRequest, ct);

                return new OtpVerificationResult(true);
            },
            cancellationToken);
    }

    private static string FormatLockMessage(DateTime lockedUntilIst, DateTime nowIst)
    {
        int remainingMinutes = Math.Max(1, (int)Math.Ceiling((lockedUntilIst - nowIst).TotalMinutes));
        return $"Too many incorrect OTP attempts. OTP verification and generation are temporarily locked. Please try again in {remainingMinutes} minute(s).";
    }

    private static string GenerateSecureOtp(int length)
    {
        int max = (int)Math.Pow(10, length);
        int otp = RandomNumberGenerator.GetInt32(0, max);
        return otp.ToString().PadLeft(length, '0');
    }

    private static string HashOtp(Guid referenceId, string otp)
    {
        byte[] bytes = Encoding.UTF8.GetBytes($"{referenceId:N}:{otp}");
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToBase64String(hash);
    }

    private static bool VerifyHash(Guid referenceId, string otpCode, string storedHash)
    {
        byte[] expected = Convert.FromBase64String(HashOtp(referenceId, otpCode));
        try
        {
            byte[] actual = Convert.FromBase64String(storedHash);
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
