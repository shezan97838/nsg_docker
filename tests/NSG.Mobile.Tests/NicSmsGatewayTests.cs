using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSG.Mobile.Application.Common;
using NSG.Mobile.Application.Interfaces.Infrastructure;
using NSG.Mobile.Application.Interfaces.Repositories;
using NSG.Mobile.Application.Interfaces.Services;
using NSG.Mobile.Domain.Entities;
using NSG.Mobile.Domain.Enums;
using NSG.Mobile.Infrastructure;
using NSG.Mobile.Infrastructure.External;
using NSG.Mobile.Infrastructure.Options;
using NSG.Mobile.Infrastructure.Security;

namespace NSG.Mobile.Tests;

public class NicSmsGatewayTests
{
    private const string GatewayUrl = "https://api1.sms.gov.in/failsafe/MLink";
    private const string TestUser = "NSGSMS.OTP";
    private const string TestPin = "TEST-SYNTHETIC-PIN";
    private const string TestSignature = "NSGSMS";
    private const string TestEntityId = "1401597350000081419";
    private const string TestTemplateId = "1477179325936671287";

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
        public HttpRequestMessage? LastRequest { get; private set; }
        public Dictionary<string, string> LastFormFields { get; } = new(StringComparer.Ordinal);

        public CapturingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
            => _responder = responder;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            if (request.Content is MultipartFormDataContent multipart)
            {
                foreach (HttpContent part in multipart)
                {
                    string? name = part.Headers.ContentDisposition?.Name?.Trim('"');
                    if (!string.IsNullOrEmpty(name))
                    {
                        LastFormFields[name] = await part.ReadAsStringAsync(cancellationToken);
                    }
                }
            }
            return await _responder(request, cancellationToken);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }

    private sealed class StubEnv : IHostEnvironment
    {
        public StubEnv(string name) => EnvironmentName = name;
        public string EnvironmentName { get; set; }
        public string ApplicationName { get; set; } = "NSG.Mobile.API";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static SmsOptions ValidOptions(int timeoutSeconds = 15) => new()
    {
        BaseUrl = GatewayUrl,
        Username = TestUser,
        Pin = TestPin,
        Signature = TestSignature,
        SenderId = TestSignature,
        DltEntityId = TestEntityId,
        DltTemplateId = TestTemplateId,
        MessageTemplate = SmsOptions.DefaultMessageTemplate,
        TimeoutSeconds = timeoutSeconds
    };

    // ───────────────────────── Gateway Request & Response ─────────────────────────

    [Fact]
    public async Task SendOtpAsync_posts_exact_multipart_contract_and_parses_API000_with_request_id()
    {
        CapturingHandler handler = new((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("API000 - Message Accepted. Request ID : REQ-77889900")
            }));

        CapturingLogger<NicSmsService> log = new();
        using HttpClient client = new(handler);
        NicSmsService svc = new(client, Options.Create(ValidOptions()), log);

        SmsSendResult result = await svc.SendOtpAsync("+919876543210", "654321");

        Assert.True(result.Success);
        Assert.Equal("REQ-77889900", result.MessageId);
        Assert.NotNull(handler.LastRequest);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal(GatewayUrl, handler.LastRequest.RequestUri!.ToString());
        Assert.StartsWith("multipart/form-data", handler.LastRequest.Content!.Headers.ContentType!.MediaType);

        Assert.Equal(TestUser, handler.LastFormFields["username"]);
        Assert.Equal(TestPin, handler.LastFormFields["pin"]);
        Assert.Equal("654321 is your OTP to login to NSG Application valid for 10 Mins. Do not share it with anyone.", handler.LastFormFields["message"]);
        Assert.Equal("919876543210", handler.LastFormFields["mnumber"]);
        Assert.Equal(TestSignature, handler.LastFormFields["signature"]);
        Assert.Equal(TestEntityId, handler.LastFormFields["dlt_entity_id"]);
        Assert.Equal(TestTemplateId, handler.LastFormFields["dlt_template_id"]);

        Assert.NotEmpty(log.Lines);
        Assert.All(log.Lines, l =>
        {
            Assert.DoesNotContain("654321", l);
            Assert.DoesNotContain(TestPin, l);
            Assert.DoesNotContain("9876543210", l);
        });
    }

    [Theory]
    [InlineData("207 - Telemarketer PE-TM Hash Error / Suspended", false, null)]
    [InlineData("API001 - Invalid credentials", false, null)]
    [InlineData("{\"status\":\"API000\",\"requestId\":\"JSON-REQ-123\"}", true, "JSON-REQ-123")]
    [InlineData("API000 Accepted", true, null)]
    public async Task SendOtpAsync_parses_text_json_and_error_responses(string body, bool expectedAccepted, string? expectedReqId)
    {
        using HttpClient client = new(new CapturingHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) })));
        NicSmsService svc = new(client, Options.Create(ValidOptions()), new CapturingLogger<NicSmsService>());

        SmsSendResult result = await svc.SendOtpAsync("+919876543210", "654321");
        Assert.Equal(expectedAccepted, result.Success);
        Assert.Equal(expectedReqId, result.MessageId);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task SendOtpAsync_classifies_http_5xx_as_uncertain(HttpStatusCode statusCode)
    {
        using HttpClient client = new(new CapturingHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(statusCode) { Content = new StringContent("gateway error") })));
        NicSmsService svc = new(client, Options.Create(ValidOptions()), new CapturingLogger<NicSmsService>());

        SmsSendResult result = await svc.SendOtpAsync("+919876543210", "654321");
        Assert.False(result.Success);
        Assert.Equal(SmsSendOutcome.Uncertain, result.EffectiveOutcome);
        Assert.Contains(((int)statusCode).ToString(), result.ErrorMessage);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task SendOtpAsync_classifies_http_4xx_as_definite_failure(HttpStatusCode statusCode)
    {
        using HttpClient client = new(new CapturingHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(statusCode) { Content = new StringContent("rejected") })));
        NicSmsService svc = new(client, Options.Create(ValidOptions()), new CapturingLogger<NicSmsService>());

        SmsSendResult result = await svc.SendOtpAsync("+919876543210", "654321");
        Assert.False(result.Success);
        Assert.Equal(SmsSendOutcome.DefiniteFailure, result.EffectiveOutcome);
    }

    [Fact]
    public async Task SendOtpAsync_handles_timeout_cancellation_and_post_send_io_exception_as_uncertain()
    {
        // Timeout -> Uncertain
        using HttpClient slowClient = new(new CapturingHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        NicSmsService timeoutSvc = new(slowClient, Options.Create(ValidOptions(timeoutSeconds: 1)), new CapturingLogger<NicSmsService>());
        SmsSendResult timeoutResult = await timeoutSvc.SendOtpAsync("+919876543210", "654321");
        Assert.False(timeoutResult.Success);
        Assert.Equal(SmsSendOutcome.Uncertain, timeoutResult.EffectiveOutcome);
        Assert.Contains("timed out", timeoutResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // Caller cancellation -> Uncertain
        using CancellationTokenSource cts = new();
        cts.Cancel();
        SmsSendResult cancelResult = await timeoutSvc.SendOtpAsync("+919876543210", "654321", cancellationToken: cts.Token);
        Assert.False(cancelResult.Success);
        Assert.Equal(SmsSendOutcome.Uncertain, cancelResult.EffectiveOutcome);
        Assert.Contains("cancelled", cancelResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // Post-transmission IOException -> Uncertain
        using HttpClient ioClient = new(new CapturingHandler((_, _) => throw new IOException("stream aborted")));
        NicSmsService ioSvc = new(ioClient, Options.Create(ValidOptions()), new CapturingLogger<NicSmsService>());
        SmsSendResult ioResult = await ioSvc.SendOtpAsync("+919876543210", "654321");
        Assert.False(ioResult.Success);
        Assert.Equal(SmsSendOutcome.Uncertain, ioResult.EffectiveOutcome);
    }

    [Fact]
    public async Task SendOtpAsync_classifies_http_exceptions_non_https_and_invalid_mobile()
    {
        // Non-HTTPS URL -> DefiniteFailure without calling handler
        bool called = false;
        using HttpClient nonHttpsClient = new(new CapturingHandler((_, _) =>
        {
            called = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));
        SmsOptions nonHttpsOpts = ValidOptions();
        nonHttpsOpts.BaseUrl = "http://api1.sms.gov.in/failsafe/MLink";
        NicSmsService nonHttpsSvc = new(nonHttpsClient, Options.Create(nonHttpsOpts), new CapturingLogger<NicSmsService>());
        SmsSendResult nonHttpsRes = await nonHttpsSvc.SendOtpAsync("+919876543210", "654321");
        Assert.False(nonHttpsRes.Success);
        Assert.Equal(SmsSendOutcome.DefiniteFailure, nonHttpsRes.EffectiveOutcome);
        Assert.False(called);

        // Invalid mobile -> DefiniteFailure without calling handler
        NicSmsService validSvc = new(nonHttpsClient, Options.Create(ValidOptions()), new CapturingLogger<NicSmsService>());
        SmsSendResult invalidMobRes = await validSvc.SendOtpAsync("12345", "654321");
        Assert.False(invalidMobRes.Success);
        Assert.Equal(SmsSendOutcome.DefiniteFailure, invalidMobRes.EffectiveOutcome);
        Assert.False(called);

        // Confirmed pre-transmission DNS / TLS / ProxyTunnel failure -> DefiniteFailure
        foreach (HttpRequestError preSendError in new[]
        {
            HttpRequestError.NameResolutionError,
            HttpRequestError.SecureConnectionError,
            HttpRequestError.ProxyTunnelError
        })
        {
            using HttpClient preSendClient = new(new CapturingHandler((_, _) =>
                throw new HttpRequestException(preSendError, "pre-send failure")));
            NicSmsService preSendSvc = new(preSendClient, Options.Create(ValidOptions()), new CapturingLogger<NicSmsService>());
            SmsSendResult preSendRes = await preSendSvc.SendOtpAsync("+919876543210", "654321");
            Assert.False(preSendRes.Success);
            Assert.Equal(SmsSendOutcome.DefiniteFailure, preSendRes.EffectiveOutcome);
        }

        // ConnectionError (may occur on reused/pooled socket or mid-send reset) -> Uncertain
        using HttpClient connClient = new(new CapturingHandler((_, _) =>
            throw new HttpRequestException(HttpRequestError.ConnectionError, "connection reset")));
        NicSmsService connSvc = new(connClient, Options.Create(ValidOptions()), new CapturingLogger<NicSmsService>());
        SmsSendResult connRes = await connSvc.SendOtpAsync("+919876543210", "654321");
        Assert.False(connRes.Success);
        Assert.Equal(SmsSendOutcome.Uncertain, connRes.EffectiveOutcome);

        // Mid-stream / connection-reset failure -> Uncertain
        using HttpClient resetClient = new(new CapturingHandler((_, _) =>
            throw new HttpRequestException(HttpRequestError.ResponseEnded, "connection reset")));
        NicSmsService resetSvc = new(resetClient, Options.Create(ValidOptions()), new CapturingLogger<NicSmsService>());
        SmsSendResult resetRes = await resetSvc.SendOtpAsync("+919876543210", "654321");
        Assert.False(resetRes.Success);
        Assert.Equal(SmsSendOutcome.Uncertain, resetRes.EffectiveOutcome);
    }

    // ───────────────────────── Environment & Startup Safety ─────────────────────────

    private static IConfiguration BuildConfig(string otpMode, bool includeSms = true, string? pinOverride = TestPin)
    {
        Dictionary<string, string?> values = new()
        {
            ["ConnectionStrings:MySql"] = "Server=localhost;Database=test_db;Uid=u;Pwd=p;",
            ["Jwt:Secret"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)),
            ["Jwt:Issuer"] = "NSG.Mobile.API",
            ["Jwt:Audience"] = "NSG.Mobile.App",
            ["Encryption:Key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["Otp:Mode"] = otpMode
        };

        if (includeSms)
        {
            values["Sms:BaseUrl"] = GatewayUrl;
            values["Sms:Username"] = TestUser;
            values["Sms:Pin"] = pinOverride;
            values["Sms:Signature"] = TestSignature;
            values["Sms:SenderId"] = TestSignature;
            values["Sms:DltEntityId"] = TestEntityId;
            values["Sms:DltTemplateId"] = TestTemplateId;
            values["Sms:MessageTemplate"] = SmsOptions.DefaultMessageTemplate;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Fact]
    public async Task Production_with_Sms_registers_real_NicSmsService_while_Dev_and_UAT_register_Placeholder()
    {
        ServiceCollection prodServices = new();
        prodServices.AddLogging();
        prodServices.AddInfrastructure(BuildConfig("Sms"), new StubEnv("Production"));
        using ServiceProvider prodSp = prodServices.BuildServiceProvider();
        using IServiceScope prodScope = prodSp.CreateScope();
        Assert.IsType<NicSmsService>(prodScope.ServiceProvider.GetRequiredService<INicSmsService>());

        ServiceCollection devServices = new();
        devServices.AddLogging();
        devServices.AddInfrastructure(BuildConfig("Demo"), new StubEnv("Development"));
        using ServiceProvider devSp = devServices.BuildServiceProvider();
        using IServiceScope devScope = devSp.CreateScope();
        Assert.IsType<NicSmsServicePlaceholder>(devScope.ServiceProvider.GetRequiredService<INicSmsService>());

        ServiceCollection uatServices = new();
        uatServices.AddLogging();
        uatServices.AddInfrastructure(BuildConfig("Demo"), new StubEnv("UAT"));
        using ServiceProvider uatSp = uatServices.BuildServiceProvider();
        using IServiceScope uatScope = uatSp.CreateScope();
        Assert.IsType<NicSmsServicePlaceholder>(uatScope.ServiceProvider.GetRequiredService<INicSmsService>());

        // UAT + Demo OtpService constructs and runs in Demo mode without AllowDemoOutsideDevelopment
        OtpModeGuard.EnsureAllowed(new OtpOptions { Mode = OtpMode.Demo }, "UAT");
        OtpService uatOtpSvc = new(
            new InMemoryOtpRepo(),
            uatScope.ServiceProvider.GetRequiredService<INicSmsService>(),
            Options.Create(new SecurityOptions()),
            Options.Create(new OtpOptions { Mode = OtpMode.Demo }),
            new StubEnv("UAT"),
            new CapturingLogger<OtpService>());
        Assert.True((await uatOtpSvc.GenerateAndSendAsync("+919876543210", OtpPurpose.Registration)).Success);

        // Production + Demo is unconditionally blocked
        Assert.Throws<InvalidOperationException>(() => OtpModeGuard.EnsureAllowed(new OtpOptions { Mode = OtpMode.Demo, AllowDemoOutsideDevelopment = true }, "Production"));
    }

    [Fact]
    public void StartupSecretsValidator_blocks_Production_Sms_mode_with_missing_credentials()
    {
        IConfiguration missingAll = BuildConfig("Sms", includeSms: false);
        Assert.Throws<InvalidOperationException>(() => StartupSecretsValidator.EnsureValid(missingAll, "Production"));

        IConfiguration missingPin = BuildConfig("Sms", includeSms: true, pinOverride: "");
        Assert.Throws<InvalidOperationException>(() => StartupSecretsValidator.EnsureValid(missingPin, "Production"));

        IConfiguration validProd = BuildConfig("Sms", includeSms: true);
        StartupSecretsValidator.EnsureValid(validProd, "Production");
    }

    // ───────────────────────── Failed-SMS Rollback & Uncertain Outcome ─────────────────────────

    private sealed class FlakySmsService : INicSmsService
    {
        public SmsSendOutcome NextOutcome { get; set; } = SmsSendOutcome.DefiniteFailure;
        public bool Succeeds { get; set; }
        public bool ThrowException { get; set; }
        public string LastOtp { get; private set; } = string.Empty;

        public Task<SmsSendResult> SendOtpAsync(string mobileNumber, string otpCode, string? templateId = null, CancellationToken cancellationToken = default)
        {
            LastOtp = otpCode;
            if (ThrowException) throw new InvalidOperationException("unexpected transport error");
            return Task.FromResult(Succeeds
                ? new SmsSendResult(true, MessageId: "REQ-OK-1", Outcome: SmsSendOutcome.Accepted)
                : new SmsSendResult(false, ErrorMessage: "gateway issue", Outcome: NextOutcome));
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

    [Fact]
    public async Task Failed_SMS_rolls_back_OTP_record_and_does_not_consume_cooldown_or_hourly_quota()
    {
        InMemoryOtpRepo repo = new();
        FlakySmsService sms = new() { Succeeds = false };
        OtpService svc = new(
            repo,
            sms,
            Options.Create(new SecurityOptions()),
            Options.Create(new OtpOptions { Mode = OtpMode.Sms }),
            new StubEnv("Production"),
            new CapturingLogger<OtpService>());

        OtpGenerationResult failed = await svc.GenerateAndSendAsync("+919876543210", OtpPurpose.AdminLogin);
        Assert.False(failed.Success);
        Assert.Equal(ApiErrorCodes.OtpSendFailed, failed.ErrorCode);
        Assert.Empty(repo.Requests);

        // Immediate retry when gateway recovers succeeds (no cooldown or quota consumed by definite failure)
        sms.Succeeds = true;
        OtpGenerationResult recovered = await svc.GenerateAndSendAsync("+919876543210", OtpPurpose.AdminLogin);
        Assert.True(recovered.Success);
        Assert.Single(repo.Requests);
    }

    [Fact]
    public async Task Unhandled_exception_during_SMS_send_treats_outcome_as_uncertain_and_retains_OTP_with_ReferenceId()
    {
        InMemoryOtpRepo repo = new();
        FlakySmsService sms = new() { ThrowException = true };
        OtpService svc = new(
            repo,
            sms,
            Options.Create(new SecurityOptions()),
            Options.Create(new OtpOptions { Mode = OtpMode.Sms }),
            new StubEnv("Production"),
            new CapturingLogger<OtpService>());

        OtpGenerationResult uncertain = await svc.GenerateAndSendAsync("+919876543210", OtpPurpose.AdminLogin);
        string generatedOtp = sms.LastOtp;
        Assert.False(uncertain.Success);
        Assert.True(uncertain.IsUncertain);
        Assert.Equal(ApiErrorCodes.OtpSendFailed, uncertain.ErrorCode);
        Assert.NotNull(uncertain.ReferenceId);
        Assert.Single(repo.Requests);
        Assert.Equal(repo.Requests[0].ReferenceId, uncertain.ReferenceId);

        // User can still verify using the propagated ReferenceId if the SMS was delivered
        Assert.True((await svc.VerifyAsync(uncertain.ReferenceId!.Value, generatedOtp, OtpPurpose.AdminLogin)).Success);
    }

    [Fact]
    public async Task Uncertain_timeout_retains_new_OTP_record_cooldown_propagates_ReferenceId_and_does_not_restore_previous_invalidated_OTP()
    {
        InMemoryOtpRepo repo = new();
        FlakySmsService sms = new() { Succeeds = true };
        OtpService svc = new(
            repo,
            sms,
            Options.Create(new SecurityOptions()),
            Options.Create(new OtpOptions { Mode = OtpMode.Sms }),
            new StubEnv("Production"),
            new CapturingLogger<OtpService>());

        // First OTP succeeds
        OtpGenerationResult first = await svc.GenerateAndSendAsync("+919876543210", OtpPurpose.AdminLogin);
        string firstOtp = sms.LastOtp;
        Assert.True(first.Success);

        // Age past cooldown, then send second OTP which times out (Uncertain)
        repo.Requests[0].CreatedAt = repo.Requests[0].CreatedAt.AddSeconds(-61);
        sms.Succeeds = false;
        sms.NextOutcome = SmsSendOutcome.Uncertain;

        OtpGenerationResult uncertain = await svc.GenerateAndSendAsync("+919876543210", OtpPurpose.AdminLogin);
        string secondOtp = sms.LastOtp;
        Assert.False(uncertain.Success);
        Assert.True(uncertain.IsUncertain);
        Assert.Equal(ApiErrorCodes.OtpSendFailed, uncertain.ErrorCode);
        Assert.NotNull(uncertain.ReferenceId);
        Assert.Equal(repo.Requests[1].ReferenceId, uncertain.ReferenceId);

        // Both rows exist; first remains invalidated; second is retained and verifiable using the propagated ReferenceId
        Assert.Equal(2, repo.Requests.Count);
        Assert.True(repo.Requests[0].IsInvalidated);
        Assert.False(repo.Requests[1].IsInvalidated);

        Assert.False((await svc.VerifyAsync(first.ReferenceId!.Value, firstOtp, OtpPurpose.AdminLogin)).Success);
        Assert.True((await svc.VerifyAsync(uncertain.ReferenceId!.Value, secondOtp, OtpPurpose.AdminLogin)).Success);

        // Cooldown is retained after uncertain outcome
        OtpGenerationResult immediateRetry = await svc.GenerateAndSendAsync("+919876543210", OtpPurpose.AdminLogin);
        Assert.False(immediateRetry.Success);
        Assert.Equal(ApiErrorCodes.OtpResendCooldown, immediateRetry.ErrorCode);
    }
}
