using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSG.Mobile.Application.Admin;
using NSG.Mobile.Application.Admin.DTOs;
using NSG.Mobile.Application.Admin.Services;
using NSG.Mobile.Application.Admin.Validators;
using NSG.Mobile.Application.Authentication.Interfaces;
using NSG.Mobile.Application.Common;
using NSG.Mobile.Application.Interfaces.Infrastructure;
using NSG.Mobile.Application.Interfaces.Repositories;
using NSG.Mobile.Application.Interfaces.Services;
using NSG.Mobile.Domain.Common;
using NSG.Mobile.Domain.Entities;
using NSG.Mobile.Domain.Enums;
using NSG.Mobile.Infrastructure.Options;
using NSG.Mobile.Infrastructure.Security;

namespace NSG.Mobile.Tests;

public class AdminForgotPasswordTests
{
    private const string Nsg = "ADM-2001";
    private const string Mobile = "9811112222";
    private static readonly DateOnly Dob = new(1988, 4, 15);
    private const string CurrentPwd = "Str0ng!Passw0rd#1";
    private const string NewPwd = "N3wStr0ng!Passw0rd#2";

    [Fact]
    public void ForgotPassword_validators_enforce_required_fields_and_6_digit_otp()
    {
        var step1 = new AdminForgotPasswordOtpRequestValidator();
        Assert.False(step1.Validate(new AdminForgotPasswordOtpRequestDto { NsgNumber = "", MobileNumber = Mobile, DateOfBirth = Dob }).IsValid);
        Assert.False(step1.Validate(new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = "12345", DateOfBirth = Dob }).IsValid);
        Assert.False(step1.Validate(new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = default }).IsValid);
        Assert.True(step1.Validate(new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob }).IsValid);

        var step2 = new AdminForgotPasswordVerifyOtpRequestValidator();
        Assert.False(step2.Validate(new AdminForgotPasswordVerifyOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob, OtpReferenceId = Guid.NewGuid(), OtpCode = "1234" }).IsValid);
        Assert.True(step2.Validate(new AdminForgotPasswordVerifyOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob, OtpReferenceId = Guid.NewGuid(), OtpCode = "123456" }).IsValid);
    }

    [Fact]
    public async Task Uncertain_sms_outcome_propagates_ReferenceId_to_caller_and_allows_verification()
    {
        var h = new Harness();
        h.Sms.NextOutcome = SmsSendOutcome.Uncertain;

        var sent = await h.Service.ForgotPasswordSendOtpAsync(
            new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob }, "127.0.0.1");

        Assert.True(sent.IsSuccess);
        Assert.NotNull(sent.Data);
        Assert.NotEqual(Guid.Empty, sent.Data!.OtpReferenceId);
        Assert.Single(h.Sms.SentCodes);

        var verified = await h.Service.ForgotPasswordVerifyOtpAsync(
            new AdminForgotPasswordVerifyOtpRequestDto
            {
                NsgNumber = Nsg,
                MobileNumber = Mobile,
                DateOfBirth = Dob,
                OtpReferenceId = sent.Data.OtpReferenceId,
                OtpCode = h.Sms.SentCodes[0]
            },
            "127.0.0.1");

        Assert.True(verified.IsSuccess);
    }

    [Fact]
    public async Task Identity_mismatch_never_generates_otp_and_returns_generic_not_matched()
    {
        // Missing admin profile
        var noAdmin = new Harness(hasAdmin: false);
        var r1 = await noAdmin.Service.ForgotPasswordSendOtpAsync(new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob }, "127.0.0.1");
        Assert.False(r1.IsSuccess);
        Assert.Equal(ApiErrorCodes.MobileNotMatched, r1.ErrorCode);
        Assert.Equal(AdminMessages.NotMatched, r1.ErrorMessage);
        Assert.Empty(noAdmin.OtpRepo.Requests);

        // Missing PIS record
        var noPis = new Harness(hasPis: false);
        var r2 = await noPis.Service.ForgotPasswordSendOtpAsync(new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob }, "127.0.0.1");
        Assert.Equal(ApiErrorCodes.MobileNotMatched, r2.ErrorCode);
        Assert.Equal(AdminMessages.NotMatched, r2.ErrorMessage);
        Assert.Empty(noPis.OtpRepo.Requests);

        // Wrong mobile number
        var wrongMobile = new Harness();
        var r3 = await wrongMobile.Service.ForgotPasswordSendOtpAsync(new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = "9999999999", DateOfBirth = Dob }, "127.0.0.1");
        Assert.Equal(ApiErrorCodes.MobileNotMatched, r3.ErrorCode);
        Assert.Equal(AdminMessages.NotMatched, r3.ErrorMessage);
        Assert.Empty(wrongMobile.OtpRepo.Requests);

        // Wrong DOB
        var wrongDob = new Harness();
        var r4 = await wrongDob.Service.ForgotPasswordSendOtpAsync(new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = new DateOnly(1990, 1, 1) }, "127.0.0.1");
        Assert.Equal(ApiErrorCodes.MobileNotMatched, r4.ErrorCode);
        Assert.Equal(AdminMessages.NotMatched, r4.ErrorMessage);
        Assert.Empty(wrongDob.OtpRepo.Requests);

        // PendingActivation or Inactive admin profile
        var pendingAdmin = new Harness(activationStatus: AdminActivationStatus.PendingActivation);
        var r5 = await pendingAdmin.Service.ForgotPasswordSendOtpAsync(new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob }, "127.0.0.1");
        Assert.Equal(ApiErrorCodes.MobileNotMatched, r5.ErrorCode);
        Assert.Empty(pendingAdmin.OtpRepo.Requests);
    }

    [Fact]
    public async Task Complete_forgot_password_flow_updates_password_revokes_sessions_and_prevents_grant_replay()
    {
        var h = new Harness();

        // Step 1: Send OTP
        var sendRes = await h.Service.ForgotPasswordSendOtpAsync(new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob }, "127.0.0.1");
        Assert.True(sendRes.IsSuccess);
        Assert.Single(h.Sms.SentCodes);
        string code = h.Sms.SentCodes[0];
        Assert.Matches(@"^\d{6}$", code);
        Assert.Equal(OtpPurpose.AdminPasswordReset, h.OtpRepo.Requests.Single().Purpose);
        Assert.Equal("+91" + Mobile, h.OtpRepo.Requests.Single().MobileNumber);

        // Step 2: Verify OTP -> ResetToken
        var verifyRes = await h.Service.ForgotPasswordVerifyOtpAsync(new AdminForgotPasswordVerifyOtpRequestDto
        {
            NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob,
            OtpReferenceId = sendRes.Data!.OtpReferenceId, OtpCode = code
        }, "127.0.0.1");
        Assert.True(verifyRes.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(verifyRes.Data!.ResetToken));

        // OTP cannot be reused
        var otpReuse = await h.Service.ForgotPasswordVerifyOtpAsync(new AdminForgotPasswordVerifyOtpRequestDto
        {
            NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob,
            OtpReferenceId = sendRes.Data.OtpReferenceId, OtpCode = code
        }, "127.0.0.1");
        Assert.False(otpReuse.IsSuccess);

        // Step 3: Mismatch & policy checks
        var mismatch = await h.Service.ForgotPasswordConfirmAsync(new AdminPasswordResetConfirmRequestDto
        {
            ResetToken = verifyRes.Data.ResetToken, NewPassword = NewPwd, ConfirmPassword = "Different!Password#9"
        }, "127.0.0.1");
        Assert.False(mismatch.IsSuccess);
        Assert.Equal(ApiErrorCodes.ValidationFailed, mismatch.ErrorCode);

        var weak = await h.Service.ForgotPasswordConfirmAsync(new AdminPasswordResetConfirmRequestDto
        {
            ResetToken = verifyRes.Data.ResetToken, NewPassword = "weak", ConfirmPassword = "weak"
        }, "127.0.0.1");
        Assert.False(weak.IsSuccess);
        Assert.Equal(ApiErrorCodes.ValidationFailed, weak.ErrorCode);

        // Step 3: Valid confirm
        var confirmRes = await h.Service.ForgotPasswordConfirmAsync(new AdminPasswordResetConfirmRequestDto
        {
            ResetToken = verifyRes.Data.ResetToken, NewPassword = NewPwd, ConfirmPassword = NewPwd
        }, "127.0.0.1");
        Assert.True(confirmRes.IsSuccess);
        Assert.Equal("hash:" + NewPwd, h.Profile!.PasswordHash);
        Assert.Equal(1, h.Sessions.RevokeAllCount);
        Assert.Equal(AdminSessionRevokeReasons.PasswordChanged, h.Sessions.LastRevokeReason);

        // Replay of used grant must fail
        var replay = await h.Service.ForgotPasswordConfirmAsync(new AdminPasswordResetConfirmRequestDto
        {
            ResetToken = verifyRes.Data.ResetToken, NewPassword = "An0ther!Passw0rd#3", ConfirmPassword = "An0ther!Passw0rd#3"
        }, "127.0.0.1");
        Assert.False(replay.IsSuccess);
        Assert.Equal(ApiErrorCodes.GrantInvalid, replay.ErrorCode);
    }

    [Fact]
    public async Task Expired_reset_grant_is_rejected()
    {
        var h = new Harness();
        var sendRes = await h.Service.ForgotPasswordSendOtpAsync(new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob }, "127.0.0.1");
        var verifyRes = await h.Service.ForgotPasswordVerifyOtpAsync(new AdminForgotPasswordVerifyOtpRequestDto
        {
            NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob,
            OtpReferenceId = sendRes.Data!.OtpReferenceId, OtpCode = h.Sms.SentCodes[0]
        }, "127.0.0.1");

        h.Clock.Advance(TimeSpan.FromMinutes(11)); // grant lifetime is 10 minutes
        var confirmRes = await h.Service.ForgotPasswordConfirmAsync(new AdminPasswordResetConfirmRequestDto
        {
            ResetToken = verifyRes.Data!.ResetToken, NewPassword = NewPwd, ConfirmPassword = NewPwd
        }, "127.0.0.1");

        Assert.False(confirmRes.IsSuccess);
        Assert.Equal(ApiErrorCodes.GrantInvalid, confirmRes.ErrorCode);
    }

    [Fact]
    public async Task Otp_cooldown_hourly_limit_invalidation_and_wrong_attempt_lock_work_without_locking_admin_profile()
    {
        var h = new Harness();

        // Send 1
        var s1 = await h.Service.ForgotPasswordSendOtpAsync(new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob }, "127.0.0.1");
        Assert.True(s1.IsSuccess);

        // Cooldown at 30s
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        var cooldown = await h.Service.ForgotPasswordSendOtpAsync(new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob }, "127.0.0.1");
        Assert.Equal(ApiErrorCodes.OtpResendCooldown, cooldown.ErrorCode);

        // Send 2 at 60s invalidates Send 1
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        var s2 = await h.Service.ForgotPasswordSendOtpAsync(new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob }, "127.0.0.1");
        Assert.True(s2.IsSuccess);
        var oldVerify = await h.Service.ForgotPasswordVerifyOtpAsync(new AdminForgotPasswordVerifyOtpRequestDto
        {
            NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob,
            OtpReferenceId = s1.Data!.OtpReferenceId, OtpCode = h.Sms.SentCodes[0]
        }, "127.0.0.1");
        Assert.False(oldVerify.IsSuccess);

        // 5 wrong attempts on s2 trigger 15-min OTP lock without locking AdminProfile
        string wrongCode = h.Sms.SentCodes[1] == "000000" ? "999999" : "000000";
        for (int i = 0; i < 5; i++)
        {
            var bad = await h.Service.ForgotPasswordVerifyOtpAsync(new AdminForgotPasswordVerifyOtpRequestDto
            {
                NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob,
                OtpReferenceId = s2.Data!.OtpReferenceId, OtpCode = wrongCode
            }, "127.0.0.1");
            Assert.False(bad.IsSuccess);
        }

        Assert.Null(h.Profile!.LockoutEndIst);
        Assert.Equal(0, h.Profile.FailedLoginAttempts);

        // Resend during 15-min lock is rejected
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        var lockedSend = await h.Service.ForgotPasswordSendOtpAsync(new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob }, "127.0.0.1");
        Assert.Equal(ApiErrorCodes.OtpLocked, lockedSend.ErrorCode);

        // After 15-min lock expires, can send up to hourly cap (5 total in window; 2 already sent, 3 more allowed, 6th rejected)
        h.Clock.Advance(TimeSpan.FromMinutes(11));
        for (int i = 0; i < 3; i++)
        {
            if (i > 0) h.Clock.Advance(TimeSpan.FromSeconds(60));
            Assert.True((await h.Service.ForgotPasswordSendOtpAsync(new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob }, "127.0.0.1")).IsSuccess);
        }

        h.Clock.Advance(TimeSpan.FromSeconds(60));
        var sixth = await h.Service.ForgotPasswordSendOtpAsync(new AdminForgotPasswordOtpRequestDto { NsgNumber = Nsg, MobileNumber = Mobile, DateOfBirth = Dob }, "127.0.0.1");
        Assert.Equal(ApiErrorCodes.OtpRateLimited, sixth.ErrorCode);
    }

    // ───────────────────────── Test Harness ─────────────────────────

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class Harness
    {
        public AdminProfile? Profile { get; }
        public MutableTimeProvider Clock { get; } = new();
        public CapturingSms Sms { get; } = new();
        public InMemoryOtpRepo OtpRepo { get; } = new();
        public FakeSessionRepo Sessions { get; } = new();
        public AdminPasswordResetService Service { get; }

        public Harness(bool hasAdmin = true, bool hasPis = true, AdminActivationStatus activationStatus = AdminActivationStatus.Active)
        {
            Profile = hasAdmin ? new AdminProfile
            {
                Id = 10,
                NsgNumber = Nsg,
                RoleId = 1,
                Role = new AdminRole { Id = 1, RoleCode = "SUPER_ADMIN", RoleName = "Super Admin", IsActive = true },
                PasswordHash = "hash:" + CurrentPwd,
                ActivationStatus = activationStatus,
                IsActive = true
            } : null;

            UserPis? pis = hasPis ? new UserPis
            {
                Id = 100,
                NsgNumber = Nsg,
                MobileNumber = Mobile,
                DateOfBirth = Dob,
                IsActive = true
            } : null;

            OtpService otpService = new(
                OtpRepo,
                Sms,
                Options.Create(new SecurityOptions()),
                Options.Create(new OtpOptions { Mode = OtpMode.Sms }),
                new StubEnv(),
                NullLogger<OtpService>.Instance,
                Clock);

            var grants = new FakeGrantRepo();
            Service = new AdminPasswordResetService(
                new FakeProfileRepo(Profile, grants),
                Sessions,
                grants,
                new FakePisRepo(pis),
                OtpRepo,
                otpService,
                new FakeHasher(),
                new FakeTokenService(),
                new FakeAuditService(),
                new FakeCurrentUserService(),
                new MobileAuthSettings(),
                Clock);
        }
    }

    private sealed class StubEnv : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class CapturingSms : INicSmsService
    {
        public List<string> SentCodes { get; } = new();
        public SmsSendOutcome NextOutcome { get; set; } = SmsSendOutcome.Accepted;
        public Task<SmsSendResult> SendOtpAsync(string mobileNumber, string otpCode, string? templateId = null, CancellationToken cancellationToken = default)
        {
            SentCodes.Add(otpCode);
            return Task.FromResult(NextOutcome == SmsSendOutcome.Accepted
                ? new SmsSendResult(true)
                : new SmsSendResult(false, ErrorMessage: "uncertain", Outcome: NextOutcome));
        }
    }

    private sealed class InMemoryOtpRepo : IOtpRequestRepository
    {
        public List<OtpRequest> Requests { get; } = new();
        public Task<OtpRequest?> GetByReferenceIdAsync(Guid referenceId, CancellationToken ct = default) => Task.FromResult(Requests.FirstOrDefault(o => o.ReferenceId == referenceId));
        public Task<OtpRequest?> GetLatestByMobileAndPurposeAsync(string m, OtpPurpose p, CancellationToken ct = default)
            => Task.FromResult(Requests.Where(o => o.MobileNumber == m && o.Purpose == p).OrderByDescending(o => o.CreatedAt).FirstOrDefault());
        public Task<int> CountSinceAsync(string m, OtpPurpose p, DateTime sinceIst, CancellationToken ct = default)
            => Task.FromResult(Requests.Count(o => o.MobileNumber == m && o.Purpose == p && o.CreatedAt >= sinceIst));
        public Task<DateTime?> GetOldestCreatedAtSinceAsync(string m, OtpPurpose p, DateTime sinceIst, CancellationToken ct = default)
            => Task.FromResult(Requests.Where(o => o.MobileNumber == m && o.Purpose == p && o.CreatedAt >= sinceIst).OrderBy(o => o.CreatedAt).Select(o => (DateTime?)o.CreatedAt).FirstOrDefault());
        public Task<DateTime?> GetActiveLockUntilAsync(string m, OtpPurpose p, DateTime nowIst, CancellationToken ct = default)
            => Task.FromResult(Requests.Where(o => o.MobileNumber == m && o.Purpose == p && o.LockedUntil != null && o.LockedUntil > nowIst).Select(o => o.LockedUntil).DefaultIfEmpty().Max());
        public Task InvalidateActiveOtpsAsync(string m, OtpPurpose p, DateTime invalidatedAtIst, CancellationToken ct = default)
        {
            foreach (var r in Requests.Where(o => o.MobileNumber == m && o.Purpose == p && !o.IsVerified && !o.IsInvalidated && o.ExpiresAt > invalidatedAtIst))
            {
                r.IsInvalidated = true;
                r.InvalidatedAt = invalidatedAtIst;
            }
            return Task.CompletedTask;
        }
        public Task<T> ExecuteAtomicAsync<T>(string m, OtpPurpose p, Func<CancellationToken, Task<T>> operation, CancellationToken ct = default) => operation(ct);
        public Task AddAsync(OtpRequest o, CancellationToken ct = default) { Requests.Add(o); return Task.CompletedTask; }
        public Task UpdateAsync(OtpRequest o, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteByReferenceIdAsync(Guid referenceId, CancellationToken ct = default) { Requests.RemoveAll(o => o.ReferenceId == referenceId); return Task.CompletedTask; }
    }

    private sealed class FakeProfileRepo : IAdminProfileRepository
    {
        private readonly AdminProfile? _profile;
        private readonly FakeGrantRepo _grants;
        public FakeProfileRepo(AdminProfile? profile, FakeGrantRepo grants) { _profile = profile; _grants = grants; }
        public Task<AdminProfile?> GetByIdAsync(long id, CancellationToken ct = default) => Task.FromResult(_profile?.Id == id ? _profile : null);
        public Task<AdminProfile?> GetByNsgNumberAsync(string nsgNumber, CancellationToken ct = default)
            => Task.FromResult(_profile != null && string.Equals(_profile.NsgNumber, nsgNumber, StringComparison.OrdinalIgnoreCase) ? _profile : null);
        public Task<AdminAccountRow?> GetRowByIdAsync(long id, CancellationToken ct = default) => Task.FromResult<AdminAccountRow?>(null);
        public Task<(IReadOnlyList<AdminAccountRow> Items, int TotalCount)> GetPagedAsync(int p, int s, AdminAccountFilter f, CancellationToken ct = default)
            => Task.FromResult<(IReadOnlyList<AdminAccountRow>, int)>((Array.Empty<AdminAccountRow>(), 0));
        public Task<AdminCreateOutcome> AddAsync(AdminProfile p, CancellationToken ct = default) => Task.FromResult(AdminCreateOutcome.Created);
        public Task<bool> AnySuperAdminAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<int> CountActiveSuperAdminsAsync(CancellationToken ct = default) => Task.FromResult(1);
        public Task<bool> ActivateAsync(long id, string h, DateTime n, CancellationToken ct = default) => Task.FromResult(true);
        public Task<AdminStateChangeOutcome> SetEnabledAsync(long id, bool e, long a, DateTime n, CancellationToken ct = default) => Task.FromResult(AdminStateChangeOutcome.Changed);
        public Task<FailedLoginState> RegisterFailedLoginAsync(long id, int max, TimeSpan d, DateTime now, CancellationToken ct = default) => Task.FromResult(new FailedLoginState(0, null));
        public Task ClearExpiredLockoutAsync(long id, DateTime n, CancellationToken ct = default) => Task.CompletedTask;
        public Task RecordSuccessfulLoginAsync(long id, DateTime n, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> ResetPasswordWithGrantAsync(long adminProfileId, string passwordHash, long grantId, DateTime nowIst, CancellationToken ct = default)
        {
            if (_profile == null || _profile.Id != adminProfileId) return Task.FromResult(false);
            if (!_grants.TryConsume(grantId, adminProfileId, nowIst)) return Task.FromResult(false);
            _profile.PasswordHash = passwordHash;
            _profile.FailedLoginAttempts = 0;
            _profile.LockoutEndIst = null;
            return Task.FromResult(true);
        }
    }

    private sealed class FakeGrantRepo : IAdminPasswordResetGrantRepository
    {
        private readonly List<AdminPasswordResetGrant> _grants = new();
        private long _nextId = 1;
        public Task IssueGrantAsync(AdminPasswordResetGrant grant, DateTime nowIst, CancellationToken ct = default)
        {
            foreach (var g in _grants.Where(x => x.AdminProfileId == grant.AdminProfileId && x.UsedAtIst == null))
                g.UsedAtIst = nowIst;
            grant.Id = _nextId++;
            _grants.Add(grant);
            return Task.CompletedTask;
        }
        public Task<AdminPasswordResetGrant?> GetByTokenHashAsync(string tokenHash, CancellationToken ct = default)
            => Task.FromResult(_grants.FirstOrDefault(g => g.TokenHash == tokenHash));
        public bool TryConsume(long grantId, long adminProfileId, DateTime nowIst)
        {
            var g = _grants.FirstOrDefault(x => x.Id == grantId && x.AdminProfileId == adminProfileId && x.UsedAtIst == null && x.ExpiresAtIst > nowIst);
            if (g == null) return false;
            g.UsedAtIst = nowIst;
            return true;
        }
    }

    private sealed class FakeSessionRepo : IAdminRefreshTokenRepository
    {
        public int RevokeAllCount { get; private set; }
        public string? LastRevokeReason { get; private set; }
        public Task StartSessionAsync(AdminRefreshToken first, DateTime nowIst, CancellationToken ct = default) => Task.CompletedTask;
        public Task<RefreshRotationResult> RotateAsync(string h, AdminRefreshToken n, DateTime now, CancellationToken ct = default)
            => Task.FromResult(new RefreshRotationResult(RefreshRotationOutcome.Invalid, 0, Guid.Empty, null));
        public Task<bool> RevokeSessionByTokenAsync(string h, string r, DateTime now, CancellationToken ct = default) => Task.FromResult(true);
        public Task RevokeAllForProfileAsync(long adminProfileId, string reason, DateTime nowIst, CancellationToken ct = default)
        {
            RevokeAllCount++;
            LastRevokeReason = reason;
            return Task.CompletedTask;
        }
        public Task<bool> IsSessionActiveAsync(Guid s, long a, string r, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class FakePisRepo : IUserPisRepository
    {
        private readonly UserPis? _pis;
        public FakePisRepo(UserPis? pis) => _pis = pis;
        public Task<UserPis?> GetByNsgNumberAsync(string nsgNumber, CancellationToken ct = default)
            => Task.FromResult(_pis != null && string.Equals(_pis.NsgNumber, nsgNumber, StringComparison.OrdinalIgnoreCase) ? _pis : null);
        public Task<UserPis?> GetByIdAsync(long id, CancellationToken ct = default) => Task.FromResult<UserPis?>(null);
        public Task<UserPis?> GetDetailAsync(long id, CancellationToken ct = default) => Task.FromResult<UserPis?>(null);
        public Task<(IReadOnlyList<UserPis> Items, int TotalCount)> GetPagedAsync(int p, int s, NSG.Mobile.Application.Pis.DTOs.UserPisFilter f, long a, CancellationToken ct = default)
            => Task.FromResult<(IReadOnlyList<UserPis>, int)>((Array.Empty<UserPis>(), 0));
        public Task<PisSaveOutcome> AddAsync(UserPis p, CancellationToken ct = default) => Task.FromResult(PisSaveOutcome.Saved);
        public Task<PisSaveOutcome> UpdateAsync(UserPis p, long ownerAdminId, CancellationToken ct = default) => Task.FromResult(PisSaveOutcome.Saved);
    }

    private sealed class FakeAuditService : IAuditService
    {
        public Task LogAsync(AuditAction action, string result, int? userId = null, string? entityType = null, string? entityId = null,
            string? ipAddress = null, int? deviceId = null, string? correlationId = null, string? additionalData = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class FakeCurrentUserService : ICurrentUserService
    {
        public int? UserId => null;
        public int? DeviceId => null;
        public long? ProfileId => null;
        public long? AdminProfileId => null;
        public string? Role => null;
        public string? CorrelationId => "corr-forgot";
        public bool IsAuthenticated => false;
    }
}
