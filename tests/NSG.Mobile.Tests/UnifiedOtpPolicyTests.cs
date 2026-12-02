using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSG.Mobile.Application.Admin.DTOs;
using NSG.Mobile.Application.Admin.Services;
using NSG.Mobile.Application.Admin.Validators;
using NSG.Mobile.Application.Common;
using NSG.Mobile.Application.Interfaces.Infrastructure;
using NSG.Mobile.Application.Interfaces.Repositories;
using NSG.Mobile.Application.Interfaces.Services;
using NSG.Mobile.Application.MobileAuth.Validators;
using NSG.Mobile.Domain.Common;
using NSG.Mobile.Domain.Entities;
using NSG.Mobile.Domain.Enums;
using NSG.Mobile.Infrastructure.Options;
using NSG.Mobile.Infrastructure.Security;

namespace NSG.Mobile.Tests;

public class UnifiedOtpPolicyTests
{
    private const string MobileA = "+919876543210";
    private const string MobileB = "+919123456789";

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;
        public MutableTimeProvider(DateTimeOffset start) => _utcNow = start;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class StubEnv : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class CapturingSmsService : INicSmsService
    {
        public List<string> SentCodes { get; } = new();
        public Task<SmsSendResult> SendOtpAsync(string mobileNumber, string otpCode, string? templateId = null, CancellationToken cancellationToken = default)
        {
            SentCodes.Add(otpCode);
            return Task.FromResult(new SmsSendResult(true));
        }
    }

    private sealed class ThreadSafeInMemoryOtpRepo : IOtpRequestRepository
    {
        private readonly Dictionary<string, SemaphoreSlim> _locks = new();
        private readonly object _dictLock = new();
        public List<OtpRequest> Requests { get; } = new();

        public Task<OtpRequest?> GetByReferenceIdAsync(Guid referenceId, CancellationToken cancellationToken = default)
            => Task.FromResult(Requests.FirstOrDefault(o => o.ReferenceId == referenceId));

        public Task<OtpRequest?> GetLatestByMobileAndPurposeAsync(string normalizedMobileNumber, OtpPurpose purpose, CancellationToken cancellationToken = default)
            => Task.FromResult(Requests
                .Where(o => o.MobileNumber == normalizedMobileNumber && o.Purpose == purpose)
                .OrderByDescending(o => o.CreatedAt)
                .FirstOrDefault());

        public Task<int> CountSinceAsync(string normalizedMobileNumber, OtpPurpose purpose, DateTime sinceIst, CancellationToken cancellationToken = default)
            => Task.FromResult(Requests.Count(o => o.MobileNumber == normalizedMobileNumber && o.Purpose == purpose && o.CreatedAt >= sinceIst));

        public Task<DateTime?> GetOldestCreatedAtSinceAsync(string normalizedMobileNumber, OtpPurpose purpose, DateTime sinceIst, CancellationToken cancellationToken = default)
            => Task.FromResult(Requests
                .Where(o => o.MobileNumber == normalizedMobileNumber && o.Purpose == purpose && o.CreatedAt >= sinceIst)
                .OrderBy(o => o.CreatedAt)
                .Select(o => (DateTime?)o.CreatedAt)
                .FirstOrDefault());

        public Task<DateTime?> GetActiveLockUntilAsync(string normalizedMobileNumber, OtpPurpose purpose, DateTime nowIst, CancellationToken cancellationToken = default)
            => Task.FromResult(Requests
                .Where(o => o.MobileNumber == normalizedMobileNumber && o.Purpose == purpose && o.LockedUntil != null && o.LockedUntil > nowIst)
                .Select(o => o.LockedUntil)
                .DefaultIfEmpty()
                .Max());

        public Task InvalidateActiveOtpsAsync(string normalizedMobileNumber, OtpPurpose purpose, DateTime invalidatedAtIst, CancellationToken cancellationToken = default)
        {
            foreach (OtpRequest r in Requests.Where(o => o.MobileNumber == normalizedMobileNumber && o.Purpose == purpose && !o.IsVerified && !o.IsInvalidated && o.ExpiresAt > invalidatedAtIst))
            {
                r.IsInvalidated = true;
                r.InvalidatedAt = invalidatedAtIst;
            }
            return Task.CompletedTask;
        }

        public async Task<T> ExecuteAtomicAsync<T>(string normalizedMobileNumber, OtpPurpose purpose, Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken = default)
        {
            string key = $"{normalizedMobileNumber}:{(int)purpose}";
            SemaphoreSlim gate;
            lock (_dictLock)
            {
                if (!_locks.TryGetValue(key, out gate!))
                {
                    gate = new SemaphoreSlim(1, 1);
                    _locks[key] = gate;
                }
            }

            await gate.WaitAsync(cancellationToken);
            try
            {
                return await operation(cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        }

        public Task AddAsync(OtpRequest otpRequest, CancellationToken cancellationToken = default)
        {
            Requests.Add(otpRequest);
            return Task.CompletedTask;
        }

        public Task UpdateAsync(OtpRequest otpRequest, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteByReferenceIdAsync(Guid referenceId, CancellationToken cancellationToken = default)
        {
            Requests.RemoveAll(o => o.ReferenceId == referenceId);
            return Task.CompletedTask;
        }
    }

    private static (OtpService Service, ThreadSafeInMemoryOtpRepo Repo, CapturingSmsService Sms, MutableTimeProvider Clock) CreateHarness(OtpMode mode = OtpMode.Sms)
    {
        MutableTimeProvider clock = new(new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero));
        ThreadSafeInMemoryOtpRepo repo = new();
        CapturingSmsService sms = new();
        OtpService service = new(
            repo,
            sms,
            Options.Create(new SecurityOptions()),
            Options.Create(new OtpOptions { Mode = mode }),
            new StubEnv(),
            NullLogger<OtpService>.Instance,
            clock);
        return (service, repo, sms, clock);
    }

    public static IEnumerable<object[]> AllPurposes()
        => Enum.GetValues<OtpPurpose>().Select(p => new object[] { p });

    [Fact]
    public void SecurityOptions_defaults_match_finalized_unified_policy()
    {
        SecurityOptions opts = new();
        Assert.Equal(6, opts.OtpLength);
        Assert.Equal(600, opts.OtpExpirationSeconds);
        Assert.Equal(60, opts.OtpResendCooldownSeconds);
        Assert.Equal(5, opts.OtpMaxGenerationCount);
        Assert.Equal(60, opts.OtpGenerationWindowMinutes);
        Assert.Equal(5, opts.OtpMaxAttempts);
        Assert.Equal(15, opts.OtpLockDurationMinutes);
    }

    [Theory]
    [MemberData(nameof(AllPurposes))]
    public async Task Generation_produces_6_numeric_digits_and_10_minute_expiry_for_every_purpose(OtpPurpose purpose)
    {
        var (service, repo, sms, clock) = CreateHarness(OtpMode.Sms);
        OtpGenerationResult res = await service.GenerateAndSendAsync(MobileA, purpose);

        Assert.True(res.Success);
        Assert.NotNull(res.ReferenceId);
        Assert.Single(sms.SentCodes);
        Assert.Matches(@"^\d{6}$", sms.SentCodes[0]);

        DateTime nowIst = IndianStandardTime.ConvertFromUtc(clock.GetUtcNow().UtcDateTime);
        Assert.Equal(nowIst.AddSeconds(600), res.ExpiresAtIst);
        Assert.Equal(nowIst.AddSeconds(600), repo.Requests.Single().ExpiresAt);
    }

    [Theory]
    [MemberData(nameof(AllPurposes))]
    public async Task Second_otp_invalidates_previous_active_otp_for_same_user_and_purpose(OtpPurpose purpose)
    {
        var (service, repo, sms, clock) = CreateHarness(OtpMode.Sms);
        OtpGenerationResult first = await service.GenerateAndSendAsync(MobileA, purpose);
        string firstCode = sms.SentCodes[0];

        clock.Advance(TimeSpan.FromSeconds(60));
        OtpGenerationResult second = await service.GenerateAndSendAsync(MobileA, purpose);
        string secondCode = sms.SentCodes[1];

        Assert.True(second.Success);
        Assert.True(repo.Requests[0].IsInvalidated);
        Assert.False(repo.Requests[1].IsInvalidated);

        OtpVerificationResult verifyFirst = await service.VerifyAsync(first.ReferenceId!.Value, firstCode, purpose);
        Assert.False(verifyFirst.Success);
        Assert.Equal(ApiErrorCodes.OtpInvalid, verifyFirst.ErrorCode);

        OtpVerificationResult verifySecond = await service.VerifyAsync(second.ReferenceId!.Value, secondCode, purpose);
        Assert.True(verifySecond.Success);
    }

    [Fact]
    public async Task Different_purposes_and_different_users_remain_isolated()
    {
        var (service, _, sms, _) = CreateHarness(OtpMode.Sms);

        OtpGenerationResult regA = await service.GenerateAndSendAsync(MobileA, OtpPurpose.Registration);
        string codeRegA = sms.SentCodes[0];

        OtpGenerationResult loginA = await service.GenerateAndSendAsync(MobileA, OtpPurpose.AdminLogin);
        string codeLoginA = sms.SentCodes[1];

        OtpGenerationResult regB = await service.GenerateAndSendAsync(MobileB, OtpPurpose.Registration);
        string codeRegB = sms.SentCodes[2];

        // Generating AdminLogin for MobileA or Registration for MobileB must NOT invalidate Registration for MobileA
        Assert.False((await service.VerifyAsync(regA.ReferenceId!.Value, codeRegA, OtpPurpose.AdminLogin)).Success);
        Assert.True((await service.VerifyAsync(regA.ReferenceId.Value, codeRegA, OtpPurpose.Registration)).Success);
        Assert.True((await service.VerifyAsync(loginA.ReferenceId!.Value, codeLoginA, OtpPurpose.AdminLogin)).Success);
        Assert.True((await service.VerifyAsync(regB.ReferenceId!.Value, codeRegB, OtpPurpose.Registration)).Success);
    }

    [Theory]
    [MemberData(nameof(AllPurposes))]
    public async Task Cooldown_rejects_at_59_seconds_and_allows_at_60_seconds(OtpPurpose purpose)
    {
        var (service, _, _, clock) = CreateHarness(OtpMode.Demo);
        Assert.True((await service.GenerateAndSendAsync(MobileA, purpose)).Success);

        clock.Advance(TimeSpan.FromSeconds(59));
        OtpGenerationResult at59 = await service.GenerateAndSendAsync(MobileA, purpose);
        Assert.False(at59.Success);
        Assert.Equal(ApiErrorCodes.OtpResendCooldown, at59.ErrorCode);
        Assert.Contains("1 second", at59.ErrorMessage);

        clock.Advance(TimeSpan.FromSeconds(1));
        OtpGenerationResult at60 = await service.GenerateAndSendAsync(MobileA, purpose);
        Assert.True(at60.Success);
    }

    [Theory]
    [MemberData(nameof(AllPurposes))]
    public async Task Hourly_limit_allows_5_requests_rejects_6th_and_recovers_after_window(OtpPurpose purpose)
    {
        var (service, _, _, clock) = CreateHarness(OtpMode.Demo);

        for (int i = 0; i < 5; i++)
        {
            if (i > 0) clock.Advance(TimeSpan.FromSeconds(60));
            OtpGenerationResult res = await service.GenerateAndSendAsync(MobileA, purpose);
            Assert.True(res.Success);
        }

        // 4 minutes have passed since the first OTP; advance 60s (total 5m) and try 6th
        clock.Advance(TimeSpan.FromSeconds(60));
        OtpGenerationResult sixth = await service.GenerateAndSendAsync(MobileA, purpose);
        Assert.False(sixth.Success);
        Assert.Equal(ApiErrorCodes.OtpRateLimited, sixth.ErrorCode);
        Assert.Contains("minute", sixth.ErrorMessage);

        // Advance past 60 minutes from the first OTP
        clock.Advance(TimeSpan.FromMinutes(56));
        OtpGenerationResult afterWindow = await service.GenerateAndSendAsync(MobileA, purpose);
        Assert.True(afterWindow.Success);
    }

    [Theory]
    [MemberData(nameof(AllPurposes))]
    public async Task Five_incorrect_attempts_invalidate_otp_and_lock_for_15_minutes(OtpPurpose purpose)
    {
        var (service, repo, sms, clock) = CreateHarness(OtpMode.Sms);
        OtpGenerationResult sent = await service.GenerateAndSendAsync(MobileA, purpose);
        string realCode = sms.SentCodes[0];
        string wrongCode = realCode == "000000" ? "999999" : "000000";

        // First 4 wrong attempts do NOT lock
        for (int i = 1; i <= 4; i++)
        {
            OtpVerificationResult wrong = await service.VerifyAsync(sent.ReferenceId!.Value, wrongCode, purpose);
            Assert.False(wrong.Success);
            Assert.Equal(ApiErrorCodes.OtpInvalid, wrong.ErrorCode);
            Assert.Equal(i, repo.Requests[0].AttemptCount);
            Assert.False(repo.Requests[0].IsInvalidated);
            Assert.Null(repo.Requests[0].LockedUntil);
        }

        // 5th wrong attempt invalidates OTP and triggers 15-minute lock
        OtpVerificationResult fifth = await service.VerifyAsync(sent.ReferenceId!.Value, wrongCode, purpose);
        Assert.False(fifth.Success);
        Assert.Equal(ApiErrorCodes.OtpMaxAttemptsExceeded, fifth.ErrorCode);
        Assert.Contains("15 minute", fifth.ErrorMessage);
        Assert.True(repo.Requests[0].IsInvalidated);
        Assert.NotNull(repo.Requests[0].LockedUntil);

        // During lock: verification and generation are rejected
        clock.Advance(TimeSpan.FromMinutes(5));
        OtpVerificationResult verifyDuringLock = await service.VerifyAsync(sent.ReferenceId!.Value, realCode, purpose);
        Assert.False(verifyDuringLock.Success);
        Assert.Equal(ApiErrorCodes.OtpMaxAttemptsExceeded, verifyDuringLock.ErrorCode);

        OtpGenerationResult sendDuringLock = await service.GenerateAndSendAsync(MobileA, purpose);
        Assert.False(sendDuringLock.Success);
        Assert.Equal(ApiErrorCodes.OtpLocked, sendDuringLock.ErrorCode);
        Assert.Contains("10 minute", sendDuringLock.ErrorMessage);

        // Other purpose for same user is NOT locked
        Assert.True((await service.GenerateAndSendAsync(MobileA, purpose == OtpPurpose.Registration ? OtpPurpose.AdminLogin : OtpPurpose.Registration)).Success);

        // After 15 minutes: new OTP allowed, old OTP remains invalid
        clock.Advance(TimeSpan.FromMinutes(10));
        OtpVerificationResult oldOtpAfterLock = await service.VerifyAsync(sent.ReferenceId!.Value, realCode, purpose);
        Assert.False(oldOtpAfterLock.Success);
        Assert.Equal(ApiErrorCodes.OtpInvalid, oldOtpAfterLock.ErrorCode);

        OtpGenerationResult newOtpAfterLock = await service.GenerateAndSendAsync(MobileA, purpose);
        Assert.True(newOtpAfterLock.Success);
    }

    [Fact]
    public async Task Expired_otp_is_rejected_and_consumed_otp_cannot_be_reused()
    {
        var (service, _, sms, clock) = CreateHarness(OtpMode.Sms);
        OtpGenerationResult first = await service.GenerateAndSendAsync(MobileA, OtpPurpose.Registration);
        string code1 = sms.SentCodes[0];

        // Consumed OTP cannot be reused
        Assert.True((await service.VerifyAsync(first.ReferenceId!.Value, code1, OtpPurpose.Registration)).Success);
        OtpVerificationResult reuse = await service.VerifyAsync(first.ReferenceId!.Value, code1, OtpPurpose.Registration);
        Assert.False(reuse.Success);
        Assert.Equal(ApiErrorCodes.OtpInvalid, reuse.ErrorCode);

        // Expired OTP after 601 seconds is rejected
        clock.Advance(TimeSpan.FromSeconds(60));
        OtpGenerationResult second = await service.GenerateAndSendAsync(MobileA, OtpPurpose.Registration);
        string code2 = sms.SentCodes[1];

        clock.Advance(TimeSpan.FromSeconds(601));
        OtpVerificationResult expired = await service.VerifyAsync(second.ReferenceId!.Value, code2, OtpPurpose.Registration);
        Assert.False(expired.Success);
        Assert.Equal(ApiErrorCodes.OtpExpired, expired.ErrorCode);
    }

    [Fact]
    public async Task Concurrent_verification_consumes_otp_at_most_once()
    {
        var (service, _, sms, _) = CreateHarness(OtpMode.Sms);
        OtpGenerationResult sent = await service.GenerateAndSendAsync(MobileA, OtpPurpose.AdminLogin);
        string code = sms.SentCodes[0];

        OtpVerificationResult[] results = await Task.WhenAll(
            Enumerable.Range(0, 10).Select(_ => service.VerifyAsync(sent.ReferenceId!.Value, code, OtpPurpose.AdminLogin)));

        Assert.Equal(1, results.Count(r => r.Success));
        Assert.Equal(9, results.Count(r => !r.Success));
    }

    [Fact]
    public async Task Concurrent_generation_respects_cooldown_and_hourly_cap()
    {
        var (service, _, _, _) = CreateHarness(OtpMode.Demo);

        OtpGenerationResult[] results = await Task.WhenAll(
            Enumerable.Range(0, 10).Select(_ => service.GenerateAndSendAsync(MobileA, OtpPurpose.AdminPasswordReset)));

        Assert.Equal(1, results.Count(r => r.Success));
        Assert.Equal(9, results.Count(r => !r.Success && r.ErrorCode == ApiErrorCodes.OtpResendCooldown));
    }

    [Fact]
    public void Admin_and_mobile_validators_enforce_exact_6_numeric_digits()
    {
        var adminVerify = new AdminLoginVerifyRequestValidator();
        Assert.False(adminVerify.Validate(new AdminLoginVerifyRequestDto { NsgNumber = "NSG1", Password = "p", OtpReferenceId = Guid.NewGuid(), OtpCode = "1234" }).IsValid);
        Assert.False(adminVerify.Validate(new AdminLoginVerifyRequestDto { NsgNumber = "NSG1", Password = "p", OtpReferenceId = Guid.NewGuid(), OtpCode = "12345678" }).IsValid);
        Assert.True(adminVerify.Validate(new AdminLoginVerifyRequestDto { NsgNumber = "NSG1", Password = "p", OtpReferenceId = Guid.NewGuid(), OtpCode = "123456" }).IsValid);

        var mobileVerify = new MobileOtpVerifyRequestValidator();
        Assert.False(mobileVerify.Validate(new Application.MobileAuth.DTOs.MobileOtpVerifyRequestDto
        {
            NsgNumber = "NSG1", MobileNumber = "9876543210", DateOfBirth = new DateOnly(1990, 1, 1), OtpReferenceId = Guid.NewGuid(), OtpCode = "1234"
        }).IsValid);
        Assert.True(mobileVerify.Validate(new Application.MobileAuth.DTOs.MobileOtpVerifyRequestDto
        {
            NsgNumber = "NSG1", MobileNumber = "9876543210", DateOfBirth = new DateOnly(1990, 1, 1), OtpReferenceId = Guid.NewGuid(), OtpCode = "123456"
        }).IsValid);
    }
}
