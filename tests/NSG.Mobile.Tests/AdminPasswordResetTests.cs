using NSG.Mobile.Application.Admin;
using NSG.Mobile.Application.Admin.DTOs;
using NSG.Mobile.Application.Admin.Services;
using NSG.Mobile.Application.Admin.Validators;
using NSG.Mobile.Application.Authentication.Interfaces;
using NSG.Mobile.Application.Common;
using NSG.Mobile.Application.Interfaces.Repositories;
using NSG.Mobile.Application.Interfaces.Services;
using NSG.Mobile.Domain.Common;
using NSG.Mobile.Domain.Entities;
using NSG.Mobile.Domain.Enums;
using NSG.Mobile.Infrastructure.Security;

namespace NSG.Mobile.Tests;

/// <summary>
/// Unit tests for Admin Password Reset validators and <see cref="AdminPasswordResetService"/> covering Send OTP,
/// Verify OTP, Confirm Password, lockout, OTP limits, grant isolation, atomic failure handling, and session revocation.
/// </summary>
public class AdminPasswordResetTests
{
    private const string Nsg = "ADM-1001";
    private const string Mobile = "9811110001";
    private const string CurrentPwd = "Str0ng!Passw0rd#1";
    private const string NewPwd = "N3wStr0ng!Passw0rd#2";

    // ───────────────────────── Validators ─────────────────────────

    [Fact]
    public void Validators_reject_invalid_inputs_and_accept_valid_inputs()
    {
        var otpReqValidator = new AdminPasswordResetOtpRequestValidator();
        Assert.False(otpReqValidator.Validate(new AdminPasswordResetOtpRequestDto { CurrentPassword = "" }).IsValid);
        Assert.True(otpReqValidator.Validate(new AdminPasswordResetOtpRequestDto { CurrentPassword = CurrentPwd }).IsValid);

        var verifyValidator = new AdminPasswordResetVerifyOtpRequestValidator();
        Assert.False(verifyValidator.Validate(new AdminPasswordResetVerifyOtpRequestDto { OtpReferenceId = Guid.Empty, OtpCode = "123456" }).IsValid);
        Assert.False(verifyValidator.Validate(new AdminPasswordResetVerifyOtpRequestDto { OtpReferenceId = Guid.NewGuid(), OtpCode = "abc" }).IsValid);
        Assert.True(verifyValidator.Validate(new AdminPasswordResetVerifyOtpRequestDto { OtpReferenceId = Guid.NewGuid(), OtpCode = "123456" }).IsValid);

        var confirmValidator = new AdminPasswordResetConfirmRequestValidator();
        Assert.False(confirmValidator.Validate(new AdminPasswordResetConfirmRequestDto { ResetToken = "", NewPassword = NewPwd, ConfirmPassword = NewPwd }).IsValid);
        Assert.False(confirmValidator.Validate(new AdminPasswordResetConfirmRequestDto { ResetToken = "tok", NewPassword = "weak", ConfirmPassword = "weak" }).IsValid);
        Assert.False(confirmValidator.Validate(new AdminPasswordResetConfirmRequestDto { ResetToken = "tok", NewPassword = NewPwd, ConfirmPassword = "Mismatch!12345" }).IsValid);
        Assert.True(confirmValidator.Validate(new AdminPasswordResetConfirmRequestDto { ResetToken = "tok", NewPassword = NewPwd, ConfirmPassword = NewPwd }).IsValid);
    }

    // ───────────────────────── Send OTP ─────────────────────────

    [Fact]
    public async Task SendOtp_succeeds_for_active_admin_with_correct_password()
    {
        var harness = new Harness();
        Result<AdminOtpSentDto> result = await harness.Service.SendOtpAsync(
            1, new AdminPasswordResetOtpRequestDto { CurrentPassword = CurrentPwd }, "127.0.0.1");

        Assert.True(result.IsSuccess);
        Assert.NotEqual(Guid.Empty, result.Data!.OtpReferenceId);
        Assert.EndsWith("0001", result.Data.MaskedMobileNumber);
        Assert.DoesNotContain(Mobile, result.Data.MaskedMobileNumber);
        Assert.Contains(harness.Audit.Entries, e => e.Action == AuditAction.OtpRequested);
    }

    [Fact]
    public async Task SendOtp_rejects_unauthorized_profile_id()
    {
        var harness = new Harness();
        Result<AdminOtpSentDto> result = await harness.Service.SendOtpAsync(
            0, new AdminPasswordResetOtpRequestDto { CurrentPassword = CurrentPwd }, "127.0.0.1");

        Assert.False(result.IsSuccess);
        Assert.Equal(ApiErrorCodes.Unauthorized, result.ErrorCode);
    }

    [Fact]
    public async Task SendOtp_rejects_wrong_password_and_locks_out_after_max_attempts()
    {
        var harness = new Harness();
        for (int i = 1; i < harness.Settings.MaxFailedAttempts; i++)
        {
            Result<AdminOtpSentDto> fail = await harness.Service.SendOtpAsync(
                1, new AdminPasswordResetOtpRequestDto { CurrentPassword = "WrongPassword!123" }, "127.0.0.1");
            Assert.False(fail.IsSuccess);
            Assert.Equal(ApiErrorCodes.InvalidCredentials, fail.ErrorCode);
        }

        Result<AdminOtpSentDto> locked = await harness.Service.SendOtpAsync(
            1, new AdminPasswordResetOtpRequestDto { CurrentPassword = "WrongPassword!123" }, "127.0.0.1");
        Assert.False(locked.IsSuccess);
        Assert.Equal(ApiErrorCodes.AccountLocked, locked.ErrorCode);
    }

    [Fact]
    public async Task SendOtp_rejects_inactive_admin_and_inactive_role_and_missing_mobile()
    {
        var inactiveAdmin = new Harness();
        inactiveAdmin.Profile.IsActive = false;
        var r1 = await inactiveAdmin.Service.SendOtpAsync(1, new AdminPasswordResetOtpRequestDto { CurrentPassword = CurrentPwd }, null);
        Assert.Equal(ApiErrorCodes.Forbidden, r1.ErrorCode);

        var inactiveRole = new Harness();
        inactiveRole.Profile.Role!.IsActive = false;
        var r2 = await inactiveRole.Service.SendOtpAsync(1, new AdminPasswordResetOtpRequestDto { CurrentPassword = CurrentPwd }, null);
        Assert.Equal(ApiErrorCodes.Forbidden, r2.ErrorCode);

        var noMobile = new Harness();
        noMobile.Person.MobileNumber = string.Empty;
        var r3 = await noMobile.Service.SendOtpAsync(1, new AdminPasswordResetOtpRequestDto { CurrentPassword = CurrentPwd }, null);
        Assert.Equal(ApiErrorCodes.Forbidden, r3.ErrorCode);
    }

    [Fact]
    public async Task SendOtp_enforces_cooldown_and_hourly_limit()
    {
        var cooldown = new Harness();
        cooldown.OtpService.NextGenerateResult = new OtpGenerationResult(false, null, ApiErrorCodes.OtpResendCooldown, "Please wait before requesting another OTP.");
        var r1 = await cooldown.Service.SendOtpAsync(1, new AdminPasswordResetOtpRequestDto { CurrentPassword = CurrentPwd }, null);
        Assert.Equal(ApiErrorCodes.OtpResendCooldown, r1.ErrorCode);

        var hourly = new Harness();
        hourly.OtpRequests.CountSinceOverride = hourly.Settings.OtpMaxSendsPerHour;
        var r2 = await hourly.Service.SendOtpAsync(1, new AdminPasswordResetOtpRequestDto { CurrentPassword = CurrentPwd }, null);
        Assert.Equal(ApiErrorCodes.OtpRateLimited, r2.ErrorCode);
    }

    // ───────────────────────── Verify OTP ─────────────────────────

    [Fact]
    public async Task VerifyOtp_issues_hashed_single_use_grant_on_valid_otp()
    {
        var harness = new Harness();
        Guid refId = harness.SeedOtp("+91" + Mobile, OtpPurpose.AdminPasswordReset);

        Result<AdminPasswordResetVerifiedDto> result = await harness.Service.VerifyOtpAsync(
            1, new AdminPasswordResetVerifyOtpRequestDto { OtpReferenceId = refId, OtpCode = "123456" }, "127.0.0.1");

        Assert.True(result.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(result.Data!.ResetToken));
        Assert.Single(harness.Grants.Stored);
        Assert.NotEqual(result.Data.ResetToken, harness.Grants.Stored[0].TokenHash);
        Assert.Equal(1, harness.Grants.Stored[0].AdminProfileId);
        Assert.Contains(harness.Audit.Entries, e => e.Action == AuditAction.OtpVerified);
    }

    [Fact]
    public async Task VerifyOtp_rejects_otp_for_another_admin_or_wrong_purpose_or_invalid_states()
    {
        var otherAdminOtp = new Harness();
        Guid otherRef = otherAdminOtp.SeedOtp("+919999999999", OtpPurpose.AdminPasswordReset);
        var r1 = await otherAdminOtp.Service.VerifyOtpAsync(1, new AdminPasswordResetVerifyOtpRequestDto { OtpReferenceId = otherRef, OtpCode = "123456" }, null);
        Assert.Equal(ApiErrorCodes.OtpInvalid, r1.ErrorCode);

        var wrongPurpose = new Harness();
        Guid loginRef = wrongPurpose.SeedOtp("+91" + Mobile, OtpPurpose.AdminLogin);
        wrongPurpose.OtpService.NextVerifyResult = new OtpVerificationResult(false, ApiErrorCodes.OtpInvalid, "Invalid OTP reference.");
        var r2 = await wrongPurpose.Service.VerifyOtpAsync(1, new AdminPasswordResetVerifyOtpRequestDto { OtpReferenceId = loginRef, OtpCode = "123456" }, null);
        Assert.Equal(ApiErrorCodes.OtpInvalid, r2.ErrorCode);

        var expired = new Harness();
        Guid expRef = expired.SeedOtp("+91" + Mobile, OtpPurpose.AdminPasswordReset);
        expired.OtpService.NextVerifyResult = new OtpVerificationResult(false, ApiErrorCodes.OtpExpired, "OTP has expired.");
        var r3 = await expired.Service.VerifyOtpAsync(1, new AdminPasswordResetVerifyOtpRequestDto { OtpReferenceId = expRef, OtpCode = "123456" }, null);
        Assert.Equal(ApiErrorCodes.OtpExpired, r3.ErrorCode);

        var maxAttempts = new Harness();
        Guid maxRef = maxAttempts.SeedOtp("+91" + Mobile, OtpPurpose.AdminPasswordReset);
        maxAttempts.OtpService.NextVerifyResult = new OtpVerificationResult(false, ApiErrorCodes.OtpMaxAttemptsExceeded, "Maximum verification attempts exceeded.");
        var r4 = await maxAttempts.Service.VerifyOtpAsync(1, new AdminPasswordResetVerifyOtpRequestDto { OtpReferenceId = maxRef, OtpCode = "123456" }, null);
        Assert.Equal(ApiErrorCodes.OtpMaxAttemptsExceeded, r4.ErrorCode);
    }

    // ───────────────────────── Confirm Password ─────────────────────────

    [Fact]
    public async Task Confirm_updates_password_consumes_grant_revokes_sessions_and_audits()
    {
        var harness = new Harness();
        string token = harness.SeedGrant(adminProfileId: 1);

        Result<string> result = await harness.Service.ConfirmAsync(
            1, new AdminPasswordResetConfirmRequestDto { ResetToken = token, NewPassword = NewPwd, ConfirmPassword = NewPwd }, "127.0.0.1");

        Assert.True(result.IsSuccess);
        Assert.True(harness.Hasher.VerifyPassword(NewPwd, harness.Profile.PasswordHash!));
        Assert.NotNull(harness.Grants.Stored[0].UsedAtIst);
        Assert.Equal(AdminSessionRevokeReasons.PasswordChanged, harness.Sessions.LastRevokeReason);
        Assert.Equal(1, harness.Sessions.LastRevokedProfileId);
        Assert.Contains(harness.Audit.Entries, e => e.Action == AuditAction.PasswordChanged);
    }

    [Fact]
    public async Task Confirm_rejects_invalid_expired_reused_or_cross_admin_grant()
    {
        var harness = new Harness();
        string token = harness.SeedGrant(adminProfileId: 1);

        // Wrong token
        var rWrong = await harness.Service.ConfirmAsync(1, new AdminPasswordResetConfirmRequestDto { ResetToken = "unknown", NewPassword = NewPwd, ConfirmPassword = NewPwd }, null);
        Assert.Equal(ApiErrorCodes.GrantInvalid, rWrong.ErrorCode);

        // Cross-admin token
        var rCross = await harness.Service.ConfirmAsync(2, new AdminPasswordResetConfirmRequestDto { ResetToken = token, NewPassword = NewPwd, ConfirmPassword = NewPwd }, null);
        Assert.False(rCross.IsSuccess);

        // Expired token
        var expHarness = new Harness();
        string expToken = expHarness.SeedGrant(adminProfileId: 1, expiresOffsetMinutes: -1);
        var rExp = await expHarness.Service.ConfirmAsync(1, new AdminPasswordResetConfirmRequestDto { ResetToken = expToken, NewPassword = NewPwd, ConfirmPassword = NewPwd }, null);
        Assert.Equal(ApiErrorCodes.GrantInvalid, rExp.ErrorCode);

        // Reused token
        var reuseHarness = new Harness();
        string reuseToken = reuseHarness.SeedGrant(adminProfileId: 1);
        Assert.True((await reuseHarness.Service.ConfirmAsync(1, new AdminPasswordResetConfirmRequestDto { ResetToken = reuseToken, NewPassword = NewPwd, ConfirmPassword = NewPwd }, null)).IsSuccess);
        var rReuse = await reuseHarness.Service.ConfirmAsync(1, new AdminPasswordResetConfirmRequestDto { ResetToken = reuseToken, NewPassword = "An0ther!Passw0rd#3", ConfirmPassword = "An0ther!Passw0rd#3" }, null);
        Assert.Equal(ApiErrorCodes.GrantInvalid, rReuse.ErrorCode);
    }

    [Fact]
    public async Task Confirm_rejects_weak_mismatched_and_same_as_current_password()
    {
        var harness = new Harness();
        string token = harness.SeedGrant(adminProfileId: 1);

        var rWeak = await harness.Service.ConfirmAsync(1, new AdminPasswordResetConfirmRequestDto { ResetToken = token, NewPassword = "weak", ConfirmPassword = "weak" }, null);
        Assert.Equal(ApiErrorCodes.ValidationFailed, rWeak.ErrorCode);

        var rMismatch = await harness.Service.ConfirmAsync(1, new AdminPasswordResetConfirmRequestDto { ResetToken = token, NewPassword = NewPwd, ConfirmPassword = "Other!Passw0rd#9" }, null);
        Assert.Equal(ApiErrorCodes.ValidationFailed, rMismatch.ErrorCode);

        var rSame = await harness.Service.ConfirmAsync(1, new AdminPasswordResetConfirmRequestDto { ResetToken = token, NewPassword = CurrentPwd, ConfirmPassword = CurrentPwd }, null);
        Assert.Equal(ApiErrorCodes.ValidationFailed, rSame.ErrorCode);
        Assert.Null(harness.Grants.Stored[0].UsedAtIst);
    }

    [Fact]
    public async Task Confirm_does_not_consume_grant_or_revoke_sessions_when_database_update_fails()
    {
        var harness = new Harness();
        string token = harness.SeedGrant(adminProfileId: 1);
        harness.Profiles.SimulateResetFailure = true;

        Result<string> result = await harness.Service.ConfirmAsync(
            1, new AdminPasswordResetConfirmRequestDto { ResetToken = token, NewPassword = NewPwd, ConfirmPassword = NewPwd }, null);

        Assert.False(result.IsSuccess);
        Assert.Null(harness.Grants.Stored[0].UsedAtIst);
        Assert.Null(harness.Sessions.LastRevokeReason);
        Assert.DoesNotContain(harness.Audit.Entries, e => e.Action == AuditAction.PasswordChanged);
    }

    // ───────────────────────── Test Harness & Fakes ─────────────────────────

    private sealed class Harness
    {
        public PasswordHashingService Hasher { get; } = new();
        public FakeTokenService TokenService { get; } = new();
        public FakeAdminProfileRepo Profiles { get; }
        public FakeAdminRefreshTokenRepo Sessions { get; } = new();
        public FakeGrantRepo Grants { get; } = new();
        public FakePisRepo Pis { get; }
        public FakeOtpRepo OtpRequests { get; } = new();
        public FakeOtpService OtpService { get; } = new();
        public FakeAuditService Audit { get; } = new();
        public MobileAuthSettings Settings { get; } = new();
        public AdminProfile Profile { get; }
        public UserPis Person { get; }
        public AdminPasswordResetService Service { get; }

        public Harness()
        {
            Profile = new AdminProfile
            {
                Id = 1,
                NsgNumber = Nsg,
                RoleId = 1,
                Role = new AdminRole { Id = 1, RoleCode = "SUPER_ADMIN", RoleName = "Super Admin", IsActive = true },
                PasswordHash = Hasher.HashPassword(CurrentPwd),
                ActivationStatus = AdminActivationStatus.Active,
                IsActive = true
            };
            Person = new UserPis { Id = 10, NsgNumber = Nsg, MobileNumber = Mobile, IsActive = true };
            Profiles = new FakeAdminProfileRepo(Profile, Grants);
            Pis = new FakePisRepo(Person);

            Service = new AdminPasswordResetService(
                Profiles, Sessions, Grants, Pis, OtpRequests, OtpService, Hasher, TokenService, Audit,
                new FakeCurrentUserService(), Settings, TimeProvider.System);
        }

        public Guid SeedOtp(string destination, OtpPurpose purpose)
        {
            var req = new OtpRequest { ReferenceId = Guid.NewGuid(), MobileNumber = destination, Purpose = purpose, ExpiresAt = IndianStandardTime.Now.AddMinutes(5) };
            OtpRequests.Stored[req.ReferenceId] = req;
            return req.ReferenceId;
        }

        public string SeedGrant(long adminProfileId, int expiresOffsetMinutes = 10)
        {
            string raw = TokenService.GenerateRefreshToken();
            Grants.Stored.Add(new AdminPasswordResetGrant
            {
                Id = Grants.Stored.Count + 1,
                AdminProfileId = adminProfileId,
                TokenHash = TokenService.HashToken(raw),
                ExpiresAtIst = IndianStandardTime.Now.AddMinutes(expiresOffsetMinutes),
                CreatedAtIst = IndianStandardTime.Now
            });
            return raw;
        }
    }

    private sealed class FakeTokenService : ITokenService
    {
        public MobileAccessToken GenerateMobileAccessToken(MobileUserProfile profile, Guid sessionId) => throw new NotImplementedException();
        public string GenerateRefreshToken() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        public string HashToken(string token) => Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));
    }

    private sealed class FakeAdminProfileRepo : IAdminProfileRepository
    {
        private readonly AdminProfile _profile;
        private readonly FakeGrantRepo _grants;
        public bool SimulateResetFailure { get; set; }
        public FakeAdminProfileRepo(AdminProfile profile, FakeGrantRepo grants) { _profile = profile; _grants = grants; }

        public Task<AdminProfile?> GetByIdAsync(long id, CancellationToken ct = default) => Task.FromResult(id == _profile.Id ? _profile : null);
        public Task<AdminProfile?> GetByNsgNumberAsync(string nsg, CancellationToken ct = default) => Task.FromResult(nsg == _profile.NsgNumber ? _profile : null);
        public Task<AdminAccountRow?> GetRowByIdAsync(long id, CancellationToken ct = default) => Task.FromResult<AdminAccountRow?>(null);
        public Task<(IReadOnlyList<AdminAccountRow> Items, int TotalCount)> GetPagedAsync(int p, int s, AdminAccountFilter f, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AdminCreateOutcome> AddAsync(AdminProfile p, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> AnySuperAdminAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<int> CountActiveSuperAdminsAsync(CancellationToken ct = default) => Task.FromResult(1);
        public Task<bool> ActivateAsync(long id, string h, DateTime n, CancellationToken ct = default) => Task.FromResult(false);
        public Task<AdminStateChangeOutcome> SetEnabledAsync(long id, bool e, long a, DateTime n, CancellationToken ct = default) => throw new NotImplementedException();
        public Task ClearExpiredLockoutAsync(long id, DateTime n, CancellationToken ct = default) { _profile.FailedLoginAttempts = 0; _profile.LockoutEndIst = null; return Task.CompletedTask; }
        public Task RecordSuccessfulLoginAsync(long id, DateTime n, CancellationToken ct = default) => Task.CompletedTask;

        public Task<FailedLoginState> RegisterFailedLoginAsync(long id, int maxAttempts, TimeSpan lockoutDuration, DateTime nowIst, CancellationToken ct = default)
        {
            _profile.FailedLoginAttempts++;
            if (_profile.FailedLoginAttempts >= maxAttempts) _profile.LockoutEndIst = nowIst.Add(lockoutDuration);
            return Task.FromResult(new FailedLoginState(_profile.FailedLoginAttempts, _profile.LockoutEndIst));
        }

        public Task<bool> ResetPasswordWithGrantAsync(long adminProfileId, string passwordHash, long grantId, DateTime nowIst, CancellationToken ct = default)
        {
            if (SimulateResetFailure) return Task.FromResult(false);
            var grant = _grants.Stored.FirstOrDefault(g => g.Id == grantId && g.AdminProfileId == adminProfileId && g.UsedAtIst == null && g.ExpiresAtIst > nowIst);
            if (grant == null) return Task.FromResult(false);
            grant.UsedAtIst = nowIst;
            _profile.PasswordHash = passwordHash;
            _profile.FailedLoginAttempts = 0;
            _profile.LockoutEndIst = null;
            _profile.UpdatedAtIst = nowIst;
            _profile.UpdatedBy = adminProfileId;
            return Task.FromResult(true);
        }
    }

    private sealed class FakeGrantRepo : IAdminPasswordResetGrantRepository
    {
        public List<AdminPasswordResetGrant> Stored { get; } = new();
        public Task IssueGrantAsync(AdminPasswordResetGrant grant, DateTime nowIst, CancellationToken ct = default)
        {
            foreach (var g in Stored.Where(x => x.AdminProfileId == grant.AdminProfileId && x.UsedAtIst == null)) g.UsedAtIst = nowIst;
            grant.Id = Stored.Count + 1;
            Stored.Add(grant);
            return Task.CompletedTask;
        }
        public Task<AdminPasswordResetGrant?> GetByTokenHashAsync(string tokenHash, CancellationToken ct = default)
            => Task.FromResult(Stored.FirstOrDefault(g => g.TokenHash == tokenHash));
    }

    private sealed class FakeAdminRefreshTokenRepo : IAdminRefreshTokenRepository
    {
        public long? LastRevokedProfileId { get; private set; }
        public string? LastRevokeReason { get; private set; }
        public Task StartSessionAsync(AdminRefreshToken f, DateTime n, CancellationToken ct = default) => Task.CompletedTask;
        public Task<RefreshRotationResult> RotateAsync(string h, AdminRefreshToken n, DateTime now, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> RevokeSessionByTokenAsync(string h, string r, DateTime n, CancellationToken ct = default) => Task.FromResult(true);
        public Task RevokeAllForProfileAsync(long adminProfileId, string reason, DateTime nowIst, CancellationToken ct = default)
        {
            LastRevokedProfileId = adminProfileId;
            LastRevokeReason = reason;
            return Task.CompletedTask;
        }
        public Task<bool> IsSessionActiveAsync(Guid s, long a, string r, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class FakePisRepo : IUserPisRepository
    {
        private readonly UserPis _person;
        public FakePisRepo(UserPis person) => _person = person;
        public Task<UserPis?> GetByNsgNumberAsync(string nsgNumber, CancellationToken ct = default) => Task.FromResult(nsgNumber == _person.NsgNumber ? _person : null);
        public Task<UserPis?> GetByIdAsync(long id, CancellationToken ct = default) => Task.FromResult<UserPis?>(null);
        public Task<UserPis?> GetDetailAsync(long id, CancellationToken ct = default) => Task.FromResult<UserPis?>(null);
        public Task<(IReadOnlyList<UserPis> Items, int TotalCount)> GetPagedAsync(int p, int s, NSG.Mobile.Application.Pis.DTOs.UserPisFilter f, long a, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<PisSaveOutcome> AddAsync(UserPis p, CancellationToken ct = default) => Task.FromResult(PisSaveOutcome.Saved);
        public Task<PisSaveOutcome> UpdateAsync(UserPis p, long ownerAdminId, CancellationToken ct = default) => Task.FromResult(PisSaveOutcome.Saved);
    }

    private sealed class FakeOtpRepo : IOtpRequestRepository
    {
        public Dictionary<Guid, OtpRequest> Stored { get; } = new();
        public int CountSinceOverride { get; set; }
        public Task<OtpRequest?> GetByReferenceIdAsync(Guid referenceId, CancellationToken ct = default)
            => Task.FromResult(Stored.TryGetValue(referenceId, out var r) ? r : null);
        public Task<OtpRequest?> GetLatestByMobileAndPurposeAsync(string m, OtpPurpose p, CancellationToken ct = default) => Task.FromResult<OtpRequest?>(null);
        public Task<int> CountSinceAsync(string m, OtpPurpose p, DateTime sinceIst, CancellationToken ct = default) => Task.FromResult(CountSinceOverride);
        public Task<DateTime?> GetOldestCreatedAtSinceAsync(string m, OtpPurpose p, DateTime sinceIst, CancellationToken ct = default) => Task.FromResult<DateTime?>(null);
        public Task<DateTime?> GetActiveLockUntilAsync(string m, OtpPurpose p, DateTime nowIst, CancellationToken ct = default) => Task.FromResult<DateTime?>(null);
        public Task InvalidateActiveOtpsAsync(string m, OtpPurpose p, DateTime invalidatedAtIst, CancellationToken ct = default) => Task.CompletedTask;
        public Task<T> ExecuteAtomicAsync<T>(string m, OtpPurpose p, Func<CancellationToken, Task<T>> operation, CancellationToken ct = default) => operation(ct);
        public Task AddAsync(OtpRequest o, CancellationToken ct = default) { Stored[o.ReferenceId] = o; return Task.CompletedTask; }
        public Task UpdateAsync(OtpRequest o, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteByReferenceIdAsync(Guid referenceId, CancellationToken ct = default) { Stored.Remove(referenceId); return Task.CompletedTask; }
    }

    private sealed class FakeOtpService : IOtpService
    {
        public OtpGenerationResult? NextGenerateResult { get; set; }
        public OtpVerificationResult NextVerifyResult { get; set; } = new(true);
        public Task<OtpGenerationResult> GenerateAndSendAsync(string m, OtpPurpose p, CancellationToken ct = default)
            => Task.FromResult(NextGenerateResult ?? new OtpGenerationResult(true, Guid.NewGuid(), ExpiresAtIst: IndianStandardTime.Now.AddMinutes(5), IsDemo: true));
        public Task<OtpVerificationResult> VerifyAsync(Guid refId, string code, OtpPurpose p, CancellationToken ct = default)
            => Task.FromResult(NextVerifyResult);
    }

    private sealed class FakeAuditService : IAuditService
    {
        public List<(AuditAction Action, string Result)> Entries { get; } = new();
        public Task LogAsync(AuditAction action, string result, int? userId = null, string? entityType = null, string? entityId = null,
            string? ipAddress = null, int? deviceId = null, string? correlationId = null, string? additionalData = null, CancellationToken ct = default)
        {
            Entries.Add((action, result));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCurrentUserService : ICurrentUserService
    {
        public int? UserId => null;
        public int? DeviceId => null;
        public long? ProfileId => null;
        public long? AdminProfileId => 1;
        public string? Role => "SUPER_ADMIN";
        public string? CorrelationId => "test-corr";
        public bool IsAuthenticated => true;
    }
}
