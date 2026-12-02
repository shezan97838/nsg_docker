using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NSG.Mobile.Application.Authentication.Interfaces;
using NSG.Mobile.Application.Interfaces.Infrastructure;
using NSG.Mobile.Application.Interfaces.Repositories;
using NSG.Mobile.Application.Interfaces.Services;
using NSG.Mobile.Domain.Constants;
using NSG.Mobile.Domain.Entities;
using NSG.Mobile.Domain.Enums;
using NSG.Mobile.Infrastructure.Options;

namespace NSG.Mobile.Tests;

/// <summary>
/// Full-pipeline authorization and security tests for DG Messages endpoints: real JWT validation (Bearer and AdminBearer),
/// real RequireMediaCellAdmin and RequireMobileProfile policies, middleware, multipart binding, controller, service, and audit.
/// </summary>
[Collection("GrievanceHost")]
public sealed class DgMessageAuthorizationHostTests : IDisposable
{
    private static readonly string[] Variables =
    {
        "ConnectionStrings__MySql", "Database__MigrateOnStartup", "Security__DisableAuthorization", "Jwt__Secret",
        "Encryption__Key", "ASPNETCORE_ENVIRONMENT"
    };

    private const long AdminId = 9001, EmployeeId = 501;

    private readonly Dictionary<string, string?> _previous = new();
    private readonly DgFakeRepository _repo = new();
    private readonly GrvFakeStorage _storage = new();
    private readonly GrvAvailability _availability = new();
    private readonly FakeAudit _audit = new();
    private readonly FakeAdminSessions _adminSessions = new();
    private readonly FakeMobileSessions _mobileSessions = new();
    private readonly WebApplicationFactory<Program> _factory;

    public DgMessageAuthorizationHostTests()
    {
        foreach (string name in Variables) _previous[name] = Environment.GetEnvironmentVariable(name);

        Environment.SetEnvironmentVariable("ConnectionStrings__MySql", "Server=127.0.0.1;Port=1;Database=host_check_dummy;Uid=x;Pwd=x;");
        Environment.SetEnvironmentVariable("Database__MigrateOnStartup", "false");
        Environment.SetEnvironmentVariable("Security__DisableAuthorization", "false");
        Environment.SetEnvironmentVariable("Jwt__Secret", Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)));
        Environment.SetEnvironmentVariable("Encryption__Key", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IDgMessageRepository>();
            services.AddSingleton<IDgMessageRepository>(_repo);
            services.RemoveAll<IFileStorageService>();
            services.AddSingleton<IFileStorageService>(_storage);
            services.RemoveAll<IStorageAvailability>();
            services.AddSingleton<IStorageAvailability>(_availability);
            services.RemoveAll<IAuditService>();
            services.AddSingleton<IAuditService>(_audit);
            services.RemoveAll<IAdminRefreshTokenRepository>();
            services.AddSingleton<IAdminRefreshTokenRepository>(_adminSessions);
            services.RemoveAll<IMobileRefreshTokenRepository>();
            services.AddSingleton<IMobileRefreshTokenRepository>(_mobileSessions);
        }));
    }

    public void Dispose()
    {
        _factory.Dispose();
        foreach ((string name, string? value) in _previous) Environment.SetEnvironmentVariable(name, value);
    }

    private string AdminToken(string roleCode, bool registerSession = true)
    {
        Guid sid = Guid.NewGuid();
        if (registerSession) _adminSessions.Active.Add((sid, AdminId, roleCode));
        using IServiceScope scope = _factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IAdminTokenService>()
            .GenerateAdminAccessToken(new AdminProfile { Id = AdminId }, roleCode, sid).Token;
    }

    private string CustomAdminToken(
        string roleCode,
        DateTime? expiresUtc = null,
        DateTime? notBeforeUtc = null,
        bool includeTokenUse = true,
        bool includeProfileId = true,
        bool includeRole = true,
        bool registerSession = true)
    {
        Guid sid = Guid.NewGuid();
        if (registerSession) _adminSessions.Active.Add((sid, AdminId, roleCode));

        using IServiceScope scope = _factory.Services.CreateScope();
        JwtOptions jwt = scope.ServiceProvider.GetRequiredService<IOptions<JwtOptions>>().Value;
        SymmetricSecurityKey key = new(Encoding.UTF8.GetBytes(jwt.Secret));
        SigningCredentials creds = new(key, SecurityAlgorithms.HmacSha256);

        List<Claim> claims = new()
        {
            new(JwtRegisteredClaimNames.Sub, $"admin:{AdminId}"),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new(DomainConstants.AdminClaims.SessionId, sid.ToString())
        };
        if (includeRole) claims.Add(new(ClaimTypes.Role, roleCode));
        if (includeProfileId) claims.Add(new(DomainConstants.AdminClaims.ProfileId, AdminId.ToString()));
        if (includeTokenUse) claims.Add(new(DomainConstants.AdminClaims.TokenUse, DomainConstants.AdminClaims.AdminAccess));

        DateTime now = DateTime.UtcNow;
        JwtSecurityToken token = new(
            issuer: jwt.Issuer,
            audience: jwt.EffectiveAdminAudience,
            claims: claims,
            notBefore: notBeforeUtc ?? now.AddMinutes(-10),
            expires: expiresUtc ?? now.AddMinutes(15),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private string MobileToken()
    {
        Guid sid = Guid.NewGuid();
        _mobileSessions.Active.Add((sid, EmployeeId));
        using IServiceScope scope = _factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ITokenService>()
            .GenerateMobileAccessToken(new MobileUserProfile { Id = EmployeeId }, sid).Token;
    }

    private static MultipartFormDataContent Form(bool isActive = true)
    {
        MultipartFormDataContent form = new()
        {
            { new StringContent("Gen. Test DG"), "dgName" },
            { new StringContent("Director General"), "designation" },
            { new StringContent("Official message content."), "message" },
            { new StringContent(isActive ? "true" : "false"), "isActive" }
        };
        return form;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? bearer, HttpContent? content = null)
    {
        HttpRequestMessage request = new(method, url) { Content = content };
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await _factory.CreateClient().SendAsync(request);
    }

    private static readonly (HttpMethod Method, string Url, bool Multipart)[] WriteRoutes =
    {
        (HttpMethod.Post, "/api/v1/admin/dg-messages", true),
        (HttpMethod.Put, "/api/v1/admin/dg-messages/1", true),
        (HttpMethod.Delete, "/api/v1/admin/dg-messages/1", false)
    };

    private static HttpContent? BodyFor((HttpMethod Method, string Url, bool Multipart) route)
        => route.Multipart ? Form() : null;

    [Fact]
    public async Task Write_routes_reject_anonymous_callers_with_401()
    {
        DgMessage existing = _repo.Seed();

        foreach (var route in WriteRoutes)
        {
            HttpResponseMessage response = await SendAsync(route.Method, route.Url, null, BodyFor(route));
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        Assert.Single(_repo.Rows);
        Assert.False(existing.IsDeleted);
        Assert.Equal("DG One", existing.DgName);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task Write_routes_reject_mobile_user_tokens_and_modify_nothing()
    {
        DgMessage existing = _repo.Seed();
        string mobile = MobileToken();

        foreach (var route in WriteRoutes)
        {
            HttpResponseMessage response = await SendAsync(route.Method, route.Url, mobile, BodyFor(route));
            Assert.True(
                response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
                $"{route.Method} {route.Url} returned {(int)response.StatusCode}");
        }

        Assert.Single(_repo.Rows);
        Assert.False(existing.IsDeleted);
        Assert.Equal("DG One", existing.DgName);
        Assert.Empty(_audit.Entries);
    }

    [Theory]
    [InlineData(AdminRoleCodes.SuperAdmin)]
    [InlineData(AdminRoleCodes.RegistrationAdmin)]
    [InlineData(AdminRoleCodes.PisAdmin)]
    [InlineData(AdminRoleCodes.GrievanceAdmin)]
    [InlineData(AdminRoleCodes.SalaryManagementAdmin)]
    [InlineData(AdminRoleCodes.LeaveAdmin)]
    public async Task Write_routes_reject_other_admin_roles_with_403(string roleCode)
    {
        DgMessage existing = _repo.Seed();
        string token = AdminToken(roleCode);

        foreach (var route in WriteRoutes)
        {
            HttpResponseMessage response = await SendAsync(route.Method, route.Url, token, BodyFor(route));
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        Assert.Single(_repo.Rows);
        Assert.False(existing.IsDeleted);
        Assert.Equal("DG One", existing.DgName);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task Write_routes_reject_expired_and_revoked_media_cell_admin_tokens_with_401()
    {
        _repo.Seed();

        string expired = CustomAdminToken(
            AdminRoleCodes.MediaCellAdmin,
            expiresUtc: DateTime.UtcNow.AddMinutes(-5),
            notBeforeUtc: DateTime.UtcNow.AddMinutes(-20));

        string revoked = AdminToken(AdminRoleCodes.MediaCellAdmin, registerSession: false);

        foreach (string token in new[] { expired, revoked })
        {
            foreach (var route in WriteRoutes)
            {
                HttpResponseMessage response = await SendAsync(route.Method, route.Url, token, BodyFor(route));
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }
        }

        Assert.Single(_repo.Rows);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task Write_routes_reject_tokens_missing_required_admin_claims_or_with_invalid_signature()
    {
        _repo.Seed();

        string missingTokenUse = CustomAdminToken(AdminRoleCodes.MediaCellAdmin, includeTokenUse: false);
        string missingProfileId = CustomAdminToken(AdminRoleCodes.MediaCellAdmin, includeProfileId: false);
        string missingRole = CustomAdminToken(AdminRoleCodes.MediaCellAdmin, includeRole: false);
        string tampered = AdminToken(AdminRoleCodes.MediaCellAdmin) + "tampered";

        foreach (string token in new[] { missingTokenUse, missingProfileId, missingRole, tampered })
        {
            foreach (var route in WriteRoutes)
            {
                HttpResponseMessage response = await SendAsync(route.Method, route.Url, token, BodyFor(route));
                Assert.True(
                    response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
                    $"{route.Method} {route.Url} returned {(int)response.StatusCode}");
            }
        }

        Assert.Single(_repo.Rows);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task Media_cell_admin_can_create_update_and_delete_dg_messages_with_audit_and_actor_identity()
    {
        string mediaAdmin = AdminToken(AdminRoleCodes.MediaCellAdmin);

        // 1. Create
        HttpResponseMessage createResponse = await SendAsync(HttpMethod.Post, "/api/v1/admin/dg-messages", mediaAdmin, Form());
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        int createdId;
        using (JsonDocument doc = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync()))
        {
            createdId = doc.RootElement.GetProperty("data").GetProperty("id").GetInt32();
        }
        Assert.Equal(AdminId, _repo.Rows.Single(r => r.Id == createdId).CreatedBy);
        Assert.Contains(_audit.Entries, e => e.Action == AuditAction.DgMessageCreated && e.UserId == (int)AdminId && e.EntityId == createdId.ToString());

        // 2. Update
        HttpResponseMessage updateResponse = await SendAsync(HttpMethod.Put, $"/api/v1/admin/dg-messages/{createdId}", mediaAdmin, Form(isActive: false));
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        Assert.Equal(AdminId, _repo.Rows.Single(r => r.Id == createdId).UpdatedBy);
        Assert.Contains(_audit.Entries, e => e.Action == AuditAction.DgMessageUpdated && e.UserId == (int)AdminId && e.EntityId == createdId.ToString());

        // 3. Delete
        HttpResponseMessage deleteResponse = await SendAsync(HttpMethod.Delete, $"/api/v1/admin/dg-messages/{createdId}", mediaAdmin);
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
        Assert.True(_repo.Rows.Single(r => r.Id == createdId).IsDeleted);
        Assert.Equal(AdminId, _repo.Rows.Single(r => r.Id == createdId).UpdatedBy);
        Assert.Contains(_audit.Entries, e => e.Action == AuditAction.DgMessageDeleted && e.UserId == (int)AdminId && e.EntityId == createdId.ToString());
    }

    [Fact]
    public async Task Existing_get_endpoints_remain_unchanged()
    {
        _repo.Seed();
        string mobile = MobileToken();
        string mediaAdmin = AdminToken(AdminRoleCodes.MediaCellAdmin);
        string pisAdmin = AdminToken(AdminRoleCodes.PisAdmin);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/v1/dg-messages", mobile)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/api/v1/dg-messages", mediaAdmin)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/v1/admin/dg-messages", mediaAdmin)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/v1/admin/dg-messages", pisAdmin)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/api/v1/admin/dg-messages", null)).StatusCode);
    }

    private sealed class FakeAdminSessions : IAdminRefreshTokenRepository
    {
        public HashSet<(Guid Session, long Profile, string Role)> Active { get; } = new();

        public Task<bool> IsSessionActiveAsync(Guid sessionId, long adminProfileId, string roleCode, CancellationToken cancellationToken = default)
            => Task.FromResult(Active.Contains((sessionId, adminProfileId, roleCode)));

        public Task StartSessionAsync(AdminRefreshToken first, DateTime nowIst, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RefreshRotationResult> RotateAsync(string presentedTokenHash, AdminRefreshToken next, DateTime nowIst, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RevokeSessionByTokenAsync(string tokenHash, string reason, DateTime nowIst, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RevokeAllForProfileAsync(long adminProfileId, string reason, DateTime nowIst, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeMobileSessions : IMobileRefreshTokenRepository
    {
        public HashSet<(Guid Session, long Profile)> Active { get; } = new();

        public Task<bool> IsSessionActiveAsync(Guid sessionId, long profileId, CancellationToken cancellationToken = default)
            => Task.FromResult(Active.Contains((sessionId, profileId)));

        public Task<SessionStartOutcome> StartSessionAsync(MobileRefreshToken first, DateTime nowUtc, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RefreshRotationResult> RotateAsync(string presentedTokenHash, MobileRefreshToken next, DateTime nowUtc, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RevokeSessionByTokenAsync(string tokenHash, string reason, DateTime nowUtc, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RevokeAllForProfileAsync(long profileId, string reason, DateTime nowUtc, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
