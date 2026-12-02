using NSG.Mobile.Application.Admin.DTOs;
using NSG.Mobile.Application.Authentication.Interfaces;
using NSG.Mobile.Application.Common;
using NSG.Mobile.Application.Interfaces.Repositories;
using NSG.Mobile.Application.Interfaces.Services;
using NSG.Mobile.Application.MobileAuth.Validators;
using NSG.Mobile.Application.Pis.Mappings;
using NSG.Mobile.Domain.Common;
using NSG.Mobile.Domain.Constants;
using NSG.Mobile.Domain.Entities;
using NSG.Mobile.Domain.Enums;

namespace NSG.Mobile.Application.Admin.Services;

/// <summary>
/// Admin Portal password reset (authenticated and public forgot-password):
/// verify identity/password and send OTP to PIS-registered mobile, verify OTP to issue a short-lived single-use reset token,
/// then consume the token to update the password and revoke all active admin sessions.
/// </summary>
public interface IAdminPasswordResetService
{
    Task<Result<AdminOtpSentDto>> SendOtpAsync(long adminProfileId, AdminPasswordResetOtpRequestDto request, string? ipAddress, CancellationToken cancellationToken = default);
    Task<Result<AdminPasswordResetVerifiedDto>> VerifyOtpAsync(long adminProfileId, AdminPasswordResetVerifyOtpRequestDto request, string? ipAddress, CancellationToken cancellationToken = default);
    Task<Result<string>> ConfirmAsync(long adminProfileId, AdminPasswordResetConfirmRequestDto request, string? ipAddress, CancellationToken cancellationToken = default);

    Task<Result<AdminOtpSentDto>> ForgotPasswordSendOtpAsync(AdminForgotPasswordOtpRequestDto request, string? ipAddress, CancellationToken cancellationToken = default);
    Task<Result<AdminPasswordResetVerifiedDto>> ForgotPasswordVerifyOtpAsync(AdminForgotPasswordVerifyOtpRequestDto request, string? ipAddress, CancellationToken cancellationToken = default);
    Task<Result<string>> ForgotPasswordConfirmAsync(AdminPasswordResetConfirmRequestDto request, string? ipAddress, CancellationToken cancellationToken = default);
}

public class AdminPasswordResetService : IAdminPasswordResetService
{
    private readonly IAdminProfileRepository _profiles;
    private readonly IAdminRefreshTokenRepository _sessions;
    private readonly IAdminPasswordResetGrantRepository _grants;
    private readonly IUserPisRepository _pis;
    private readonly IOtpRequestRepository _otpRequests;
    private readonly IOtpService _otpService;
    private readonly IPasswordHashingService _hasher;
    private readonly ITokenService _tokenService;
    private readonly IAuditService _audit;
    private readonly ICurrentUserService _currentUser;
    private readonly MobileAuthSettings _settings;
    private readonly TimeProvider _time;

    public AdminPasswordResetService(
        IAdminProfileRepository profiles,
        IAdminRefreshTokenRepository sessions,
        IAdminPasswordResetGrantRepository grants,
        IUserPisRepository pis,
        IOtpRequestRepository otpRequests,
        IOtpService otpService,
        IPasswordHashingService hasher,
        ITokenService tokenService,
        IAuditService audit,
        ICurrentUserService currentUser,
        MobileAuthSettings settings,
        TimeProvider time)
    {
        _profiles = profiles;
        _sessions = sessions;
        _grants = grants;
        _pis = pis;
        _otpRequests = otpRequests;
        _otpService = otpService;
        _hasher = hasher;
        _tokenService = tokenService;
        _audit = audit;
        _currentUser = currentUser;
        _settings = settings;
        _time = time;
    }

    private DateTime Now() => IndianStandardTime.ConvertFromUtc(_time.GetUtcNow().UtcDateTime);

    public async Task<Result<AdminOtpSentDto>> SendOtpAsync(
        long adminProfileId, AdminPasswordResetOtpRequestDto request, string? ipAddress, CancellationToken cancellationToken = default)
    {
        if (!AdminActor.TryFrom(adminProfileId, out AdminActor actor))
            return Result.Failure<AdminOtpSentDto>(ApiErrorCodes.Unauthorized, AdminActorExtensions.AdminNotIdentifiedMessage);

        AdminProfile? profile = await _profiles.GetByIdAsync(adminProfileId, cancellationToken);
        if (profile == null || profile.ActivationStatus != AdminActivationStatus.Active || string.IsNullOrEmpty(profile.PasswordHash))
            return Result.Failure<AdminOtpSentDto>(ApiErrorCodes.Unauthorized, AdminMessages.SessionInvalid);

        if (!profile.IsActive || profile.Role is not { IsActive: true })
        {
            await _sessions.RevokeAllForProfileAsync(profile.Id, AdminSessionRevokeReasons.AccountDeactivated, Now(), cancellationToken);
            return Result.Failure<AdminOtpSentDto>(ApiErrorCodes.Forbidden, AdminMessages.AccessUnavailable);
        }

        DateTime now = Now();
        if (profile.LockoutEndIst.HasValue)
        {
            if (profile.LockoutEndIst.Value > now)
            {
                await AuditFailureAsync(actor.Key, profile.Id, "Locked", ipAddress, cancellationToken);
                return Result.Failure<AdminOtpSentDto>(ApiErrorCodes.AccountLocked, AdminMessages.AccountLocked);
            }
            await _profiles.ClearExpiredLockoutAsync(profile.Id, now, cancellationToken);
        }

        if (!_hasher.VerifyPassword(request.CurrentPassword, profile.PasswordHash))
        {
            FailedLoginState state = await _profiles.RegisterFailedLoginAsync(
                profile.Id, _settings.MaxFailedAttempts, TimeSpan.FromMinutes(_settings.LockoutMinutes), now, cancellationToken);
            await AuditFailureAsync(actor.Key, profile.Id, "WrongPassword", ipAddress, cancellationToken);
            return state.LockedUntilIst > now
                ? Result.Failure<AdminOtpSentDto>(ApiErrorCodes.AccountLocked, AdminMessages.AccountLocked)
                : Result.Failure<AdminOtpSentDto>(ApiErrorCodes.InvalidCredentials, AdminMessages.InvalidCredentials);
        }

        UserPis? person = await ActivePersonnelAsync(actor.Key, profile, ipAddress, cancellationToken);
        if (person == null)
            return Result.Failure<AdminOtpSentDto>(ApiErrorCodes.Forbidden, AdminMessages.AccessUnavailable);

        string destination = AdminSupport.OtpDestination(person);
        int sentLastHour = await _otpRequests.CountSinceAsync(destination, OtpPurpose.AdminPasswordReset, now.AddHours(-1), cancellationToken);
        if (sentLastHour >= _settings.OtpMaxSendsPerHour)
            return Result.Failure<AdminOtpSentDto>(ApiErrorCodes.OtpRateLimited, AdminMessages.OtpRateLimited);

        OtpGenerationResult sent = await _otpService.GenerateAndSendAsync(destination, OtpPurpose.AdminPasswordReset, cancellationToken);
        if (!sent.Success && !(sent.IsUncertain && sent.ReferenceId.HasValue))
            return Result.Failure<AdminOtpSentDto>(sent.ErrorCode ?? ApiErrorCodes.OtpSendFailed, sent.ErrorMessage ?? "Failed to send OTP. Please try again.");

        await _audit.LogAsync(AuditAction.OtpRequested, DomainConstants.AuditResults.Success, userId: actor.Key, entityType: nameof(OtpRequest),
            entityId: sent.ReferenceId?.ToString(), ipAddress: ipAddress, correlationId: _currentUser.CorrelationId,
            additionalData: AdminSupport.Audit(("flow", "AdminPasswordReset"), ("adminProfileId", profile.Id), ("demo", sent.IsDemo), ("uncertain", sent.IsUncertain)),
            cancellationToken: cancellationToken);

        return Result.Success(new AdminOtpSentDto
        {
            OtpReferenceId = sent.ReferenceId!.Value,
            MaskedMobileNumber = PisMasking.Mask(person.MobileNumber),
            OtpExpiresAt = IstTime.FromIst(sent.ExpiresAtIst ?? now),
            DemoOtpMode = sent.IsDemo
        });
    }

    public async Task<Result<AdminPasswordResetVerifiedDto>> VerifyOtpAsync(
        long adminProfileId, AdminPasswordResetVerifyOtpRequestDto request, string? ipAddress, CancellationToken cancellationToken = default)
    {
        if (!AdminActor.TryFrom(adminProfileId, out AdminActor actor))
            return Result.Failure<AdminPasswordResetVerifiedDto>(ApiErrorCodes.Unauthorized, AdminActorExtensions.AdminNotIdentifiedMessage);

        AdminProfile? profile = await _profiles.GetByIdAsync(adminProfileId, cancellationToken);
        if (!IsAllowedIn(profile))
            return Result.Failure<AdminPasswordResetVerifiedDto>(ApiErrorCodes.Forbidden, AdminMessages.AccessUnavailable);

        DateTime now = Now();
        if (profile!.LockoutEndIst.HasValue && profile.LockoutEndIst.Value > now)
            return Result.Failure<AdminPasswordResetVerifiedDto>(ApiErrorCodes.AccountLocked, AdminMessages.AccountLocked);

        UserPis? person = await ActivePersonnelAsync(actor.Key, profile, ipAddress, cancellationToken);
        if (person == null)
            return Result.Failure<AdminPasswordResetVerifiedDto>(ApiErrorCodes.Forbidden, AdminMessages.AccessUnavailable);

        OtpRequest? otp = await _otpRequests.GetByReferenceIdAsync(request.OtpReferenceId, cancellationToken);
        if (otp == null || !string.Equals(otp.MobileNumber, AdminSupport.OtpDestination(person), StringComparison.Ordinal))
            return Result.Failure<AdminPasswordResetVerifiedDto>(ApiErrorCodes.OtpInvalid, AdminMessages.OtpReferenceInvalid);

        OtpVerificationResult verified = await _otpService.VerifyAsync(request.OtpReferenceId, request.OtpCode, OtpPurpose.AdminPasswordReset, cancellationToken);
        if (!verified.Success)
        {
            await _audit.LogAsync(AuditAction.OtpFailed, DomainConstants.AuditResults.Failure, userId: actor.Key, entityType: nameof(OtpRequest),
                entityId: request.OtpReferenceId.ToString(), ipAddress: ipAddress, correlationId: _currentUser.CorrelationId,
                additionalData: AdminSupport.Audit(("flow", "AdminPasswordReset"), ("errorCode", verified.ErrorCode)), cancellationToken: cancellationToken);
            return Result.Failure<AdminPasswordResetVerifiedDto>(verified.ErrorCode ?? ApiErrorCodes.OtpInvalid, verified.ErrorMessage ?? "OTP verification failed.");
        }

        string resetToken = _tokenService.GenerateRefreshToken();
        DateTime expiresAtIst = now.AddMinutes(_settings.GrantLifetimeMinutes);
        AdminPasswordResetGrant grant = new()
        {
            AdminProfileId = profile.Id,
            TokenHash = _tokenService.HashToken(resetToken),
            ExpiresAtIst = expiresAtIst,
            CreatedAtIst = now,
            CreatedByIp = ipAddress
        };
        await _grants.IssueGrantAsync(grant, now, cancellationToken);

        await _audit.LogAsync(AuditAction.OtpVerified, DomainConstants.AuditResults.Success, userId: actor.Key, entityType: nameof(OtpRequest),
            entityId: request.OtpReferenceId.ToString(), ipAddress: ipAddress, correlationId: _currentUser.CorrelationId,
            additionalData: AdminSupport.Audit(("flow", "AdminPasswordReset"), ("adminProfileId", profile.Id)), cancellationToken: cancellationToken);

        return Result.Success(new AdminPasswordResetVerifiedDto
        {
            ResetToken = resetToken,
            ExpiresAt = IstTime.FromIst(expiresAtIst)
        });
    }

    public async Task<Result<string>> ConfirmAsync(
        long adminProfileId, AdminPasswordResetConfirmRequestDto request, string? ipAddress, CancellationToken cancellationToken = default)
    {
        if (!AdminActor.TryFrom(adminProfileId, out AdminActor actor))
            return Result.Failure<string>(ApiErrorCodes.Unauthorized, AdminActorExtensions.AdminNotIdentifiedMessage);

        AdminProfile? profile = await _profiles.GetByIdAsync(adminProfileId, cancellationToken);
        if (!IsAllowedIn(profile))
            return Result.Failure<string>(ApiErrorCodes.Forbidden, AdminMessages.AccessUnavailable);

        string? violation = AdminPasswordPolicy.Violation(request.NewPassword, profile!.NsgNumber);
        if (violation != null)
            return Result.Failure<string>(ApiErrorCodes.ValidationFailed, violation);

        if (!string.Equals(request.NewPassword, request.ConfirmPassword, StringComparison.Ordinal))
            return Result.Failure<string>(ApiErrorCodes.ValidationFailed, "Passwords do not match.");

        DateTime now = Now();
        AdminPasswordResetGrant? grant = await _grants.GetByTokenHashAsync(_tokenService.HashToken(request.ResetToken), cancellationToken);
        if (grant == null || grant.AdminProfileId != profile.Id || grant.UsedAtIst != null || grant.ExpiresAtIst <= now)
            return Result.Failure<string>(ApiErrorCodes.GrantInvalid, AdminMessages.PasswordResetTokenInvalid);

        return await CompletePasswordResetWithGrantAsync(profile, grant, request.NewPassword, actor.Key, ipAddress, "AdminPasswordReset", now, cancellationToken);
    }

    public async Task<Result<AdminOtpSentDto>> ForgotPasswordSendOtpAsync(
        AdminForgotPasswordOtpRequestDto request, string? ipAddress, CancellationToken cancellationToken = default)
    {
        (AdminProfile? profile, UserPis? person) = await FindEligibleForForgotPasswordAsync(
            request.NsgNumber, request.MobileNumber, request.DateOfBirth, cancellationToken);
        if (profile == null || person == null)
        {
            await _audit.LogAsync(AuditAction.OtpFailed, DomainConstants.AuditResults.Failure, entityType: nameof(AdminProfile),
                ipAddress: ipAddress, correlationId: _currentUser.CorrelationId,
                additionalData: AdminSupport.Audit(("flow", "AdminForgotPassword"), ("reason", "NotMatched")), cancellationToken: cancellationToken);
            return Result.Failure<AdminOtpSentDto>(ApiErrorCodes.MobileNotMatched, AdminMessages.NotMatched);
        }

        DateTime now = Now();
        string destination = AdminSupport.OtpDestination(person);
        int sentLastHour = await _otpRequests.CountSinceAsync(destination, OtpPurpose.AdminPasswordReset, now.AddHours(-1), cancellationToken);
        if (sentLastHour >= _settings.OtpMaxSendsPerHour)
            return Result.Failure<AdminOtpSentDto>(ApiErrorCodes.OtpRateLimited, AdminMessages.OtpRateLimited);

        OtpGenerationResult sent = await _otpService.GenerateAndSendAsync(destination, OtpPurpose.AdminPasswordReset, cancellationToken);
        if (!sent.Success && !(sent.IsUncertain && sent.ReferenceId.HasValue))
            return Result.Failure<AdminOtpSentDto>(sent.ErrorCode ?? ApiErrorCodes.OtpSendFailed, sent.ErrorMessage ?? "Failed to send OTP. Please try again.");

        await _audit.LogAsync(AuditAction.OtpRequested, DomainConstants.AuditResults.Success, entityType: nameof(OtpRequest),
            entityId: sent.ReferenceId?.ToString(), ipAddress: ipAddress, correlationId: _currentUser.CorrelationId,
            additionalData: AdminSupport.Audit(("flow", "AdminForgotPassword"), ("adminProfileId", profile.Id), ("demo", sent.IsDemo), ("uncertain", sent.IsUncertain)),
            cancellationToken: cancellationToken);

        return Result.Success(new AdminOtpSentDto
        {
            OtpReferenceId = sent.ReferenceId!.Value,
            MaskedMobileNumber = PisMasking.Mask(person.MobileNumber),
            OtpExpiresAt = IstTime.FromIst(sent.ExpiresAtIst ?? now),
            DemoOtpMode = sent.IsDemo
        });
    }

    public async Task<Result<AdminPasswordResetVerifiedDto>> ForgotPasswordVerifyOtpAsync(
        AdminForgotPasswordVerifyOtpRequestDto request, string? ipAddress, CancellationToken cancellationToken = default)
    {
        (AdminProfile? profile, UserPis? person) = await FindEligibleForForgotPasswordAsync(
            request.NsgNumber, request.MobileNumber, request.DateOfBirth, cancellationToken);
        if (profile == null || person == null)
        {
            await _audit.LogAsync(AuditAction.OtpFailed, DomainConstants.AuditResults.Failure, entityType: nameof(AdminProfile),
                ipAddress: ipAddress, correlationId: _currentUser.CorrelationId,
                additionalData: AdminSupport.Audit(("flow", "AdminForgotPassword"), ("reason", "NotMatched")), cancellationToken: cancellationToken);
            return Result.Failure<AdminPasswordResetVerifiedDto>(ApiErrorCodes.MobileNotMatched, AdminMessages.NotMatched);
        }

        if (!AdminActor.TryFrom(profile.Id, out AdminActor actor))
            return Result.Failure<AdminPasswordResetVerifiedDto>(ApiErrorCodes.Unauthorized, AdminActorExtensions.AdminNotIdentifiedMessage);

        OtpRequest? otp = await _otpRequests.GetByReferenceIdAsync(request.OtpReferenceId, cancellationToken);
        if (otp == null || !string.Equals(otp.MobileNumber, AdminSupport.OtpDestination(person), StringComparison.Ordinal))
            return Result.Failure<AdminPasswordResetVerifiedDto>(ApiErrorCodes.OtpInvalid, AdminMessages.OtpReferenceInvalid);

        OtpVerificationResult verified = await _otpService.VerifyAsync(request.OtpReferenceId, request.OtpCode, OtpPurpose.AdminPasswordReset, cancellationToken);
        if (!verified.Success)
        {
            await _audit.LogAsync(AuditAction.OtpFailed, DomainConstants.AuditResults.Failure, userId: actor.Key, entityType: nameof(OtpRequest),
                entityId: request.OtpReferenceId.ToString(), ipAddress: ipAddress, correlationId: _currentUser.CorrelationId,
                additionalData: AdminSupport.Audit(("flow", "AdminForgotPassword"), ("errorCode", verified.ErrorCode)), cancellationToken: cancellationToken);
            return Result.Failure<AdminPasswordResetVerifiedDto>(verified.ErrorCode ?? ApiErrorCodes.OtpInvalid, verified.ErrorMessage ?? "OTP verification failed.");
        }

        DateTime now = Now();
        AdminPasswordResetVerifiedDto grantDto = await IssueResetGrantAsync(profile.Id, ipAddress, now, cancellationToken);

        await _audit.LogAsync(AuditAction.OtpVerified, DomainConstants.AuditResults.Success, userId: actor.Key, entityType: nameof(OtpRequest),
            entityId: request.OtpReferenceId.ToString(), ipAddress: ipAddress, correlationId: _currentUser.CorrelationId,
            additionalData: AdminSupport.Audit(("flow", "AdminForgotPassword"), ("adminProfileId", profile.Id)), cancellationToken: cancellationToken);

        return Result.Success(grantDto);
    }

    public async Task<Result<string>> ForgotPasswordConfirmAsync(
        AdminPasswordResetConfirmRequestDto request, string? ipAddress, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(request.NewPassword, request.ConfirmPassword, StringComparison.Ordinal))
            return Result.Failure<string>(ApiErrorCodes.ValidationFailed, "Passwords do not match.");

        DateTime now = Now();
        AdminPasswordResetGrant? grant = await _grants.GetByTokenHashAsync(_tokenService.HashToken(request.ResetToken), cancellationToken);
        if (grant == null || grant.UsedAtIst != null || grant.ExpiresAtIst <= now)
            return Result.Failure<string>(ApiErrorCodes.GrantInvalid, AdminMessages.PasswordResetTokenInvalid);

        AdminProfile? profile = await _profiles.GetByIdAsync(grant.AdminProfileId, cancellationToken);
        if (!IsAllowedIn(profile) || !AdminActor.TryFrom(profile!.Id, out AdminActor actor))
            return Result.Failure<string>(ApiErrorCodes.GrantInvalid, AdminMessages.PasswordResetTokenInvalid);

        string? violation = AdminPasswordPolicy.Violation(request.NewPassword, profile.NsgNumber);
        if (violation != null)
            return Result.Failure<string>(ApiErrorCodes.ValidationFailed, violation);

        return await CompletePasswordResetWithGrantAsync(profile, grant, request.NewPassword, actor.Key, ipAddress, "AdminForgotPassword", now, cancellationToken);
    }

    private async Task<(AdminProfile? Profile, UserPis? Person)> FindEligibleForForgotPasswordAsync(
        string nsgNumber, string mobileNumber, DateOnly dateOfBirth, CancellationToken cancellationToken)
    {
        string nsg = MobileAuthInput.Nsg(nsgNumber);
        AdminProfile? profile = await _profiles.GetByNsgNumberAsync(nsg, cancellationToken);
        UserPis? person = await AdminSupport.FindMatchingPersonnelAsync(_pis, nsg, MobileAuthInput.Mobile(mobileNumber), dateOfBirth, cancellationToken);
        return IsAllowedIn(profile) && person != null ? (profile, person) : (null, null);
    }

    private async Task<AdminPasswordResetVerifiedDto> IssueResetGrantAsync(
        long adminProfileId, string? ipAddress, DateTime now, CancellationToken cancellationToken)
    {
        string resetToken = _tokenService.GenerateRefreshToken();
        DateTime expiresAtIst = now.AddMinutes(_settings.GrantLifetimeMinutes);
        AdminPasswordResetGrant grant = new()
        {
            AdminProfileId = adminProfileId,
            TokenHash = _tokenService.HashToken(resetToken),
            ExpiresAtIst = expiresAtIst,
            CreatedAtIst = now,
            CreatedByIp = ipAddress
        };
        await _grants.IssueGrantAsync(grant, now, cancellationToken);
        return new AdminPasswordResetVerifiedDto
        {
            ResetToken = resetToken,
            ExpiresAt = IstTime.FromIst(expiresAtIst)
        };
    }

    private async Task<Result<string>> CompletePasswordResetWithGrantAsync(
        AdminProfile profile, AdminPasswordResetGrant grant, string newPassword, int actorKey, string? ipAddress, string flowName, DateTime now, CancellationToken cancellationToken)
    {
        if (_hasher.VerifyPassword(newPassword, profile.PasswordHash!))
            return Result.Failure<string>(ApiErrorCodes.ValidationFailed, AdminMessages.PasswordSameAsCurrent);

        string newHash = _hasher.HashPassword(newPassword);
        bool updated = await _profiles.ResetPasswordWithGrantAsync(profile.Id, newHash, grant.Id, now, cancellationToken);
        if (!updated)
            return Result.Failure<string>(ApiErrorCodes.GrantInvalid, AdminMessages.PasswordResetTokenInvalid);

        await _sessions.RevokeAllForProfileAsync(profile.Id, AdminSessionRevokeReasons.PasswordChanged, now, cancellationToken);

        await _audit.LogAsync(AuditAction.PasswordChanged, DomainConstants.AuditResults.Success, userId: actorKey, entityType: nameof(AdminProfile),
            entityId: profile.Id.ToString(), ipAddress: ipAddress, correlationId: _currentUser.CorrelationId,
            additionalData: AdminSupport.Audit(("flow", flowName)), cancellationToken: cancellationToken);

        return Result.Success(AdminMessages.PasswordResetSuccess);
    }

    private static bool IsAllowedIn(AdminProfile? profile)
        => profile is { IsActive: true, ActivationStatus: AdminActivationStatus.Active, PasswordHash: not null, Role.IsActive: true };

    private async Task<UserPis?> ActivePersonnelAsync(int actorUserId, AdminProfile profile, string? ipAddress, CancellationToken cancellationToken)
    {
        UserPis? person = await _pis.GetByNsgNumberAsync(profile.NsgNumber, cancellationToken);
        if (person is { IsActive: true, MobileNumber.Length: > 0 }) return person;

        await AuditFailureAsync(actorUserId, profile.Id, "PersonnelUnavailable", ipAddress, cancellationToken);
        return null;
    }

    private Task AuditFailureAsync(int actorUserId, long adminProfileId, string reason, string? ipAddress, CancellationToken cancellationToken)
        => _audit.LogAsync(AuditAction.LoginFailure, DomainConstants.AuditResults.Failure, userId: actorUserId, entityType: nameof(AdminProfile),
            entityId: adminProfileId.ToString(), ipAddress: ipAddress, correlationId: _currentUser.CorrelationId,
            additionalData: AdminSupport.Audit(("flow", "AdminPasswordReset"), ("reason", reason)), cancellationToken: cancellationToken);
}
