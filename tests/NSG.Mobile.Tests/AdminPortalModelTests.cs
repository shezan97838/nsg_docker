using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using NSG.Mobile.API.Controllers;
using NSG.Mobile.Application.Admin;
using NSG.Mobile.Application.Admin.DTOs;
using NSG.Mobile.Application.Admin.Services;
using NSG.Mobile.Application.Common;
using NSG.Mobile.Application.Interfaces.Repositories;
using NSG.Mobile.Domain.Constants;
using NSG.Mobile.Domain.Entities;
using NSG.Mobile.Domain.Enums;

namespace NSG.Mobile.Tests;

/// <summary>Checks that need no database: the password policy and the authorization attribute on every admin endpoint.</summary>
public class AdminPortalModelTests
{
    [Theory]
    [InlineData("Str0ng!Passw0rd#1", "ADM-1", null)]
    [InlineData("short1!A", "ADM-1", "at least 12")]
    [InlineData("alllowercase1!x", "ADM-1", "upper-case")]
    [InlineData("ALLUPPERCASE1!X", "ADM-1", "upper-case")]
    [InlineData("NoDigitsHere!!Aa", "ADM-1", "digit")]
    [InlineData("NoSymbolsHere12Aa", "ADM-1", "symbol")]
    [InlineData("My-adm-1-Passw0rd!", "ADM-1", "NSG number")]
    public void Password_policy_requires_length_complexity_and_no_nsg_number(string password, string nsg, string? expectedFragment)
    {
        string? violation = AdminPasswordPolicy.Violation(password, nsg);

        if (expectedFragment == null) Assert.Null(violation);
        else Assert.Contains(expectedFragment, violation);
    }

    [Fact]
    public void Every_admin_endpoint_is_explicitly_anonymous_or_behind_an_admin_policy()
    {
        Type[] controllers = typeof(Program).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(ControllerBase)) && t.Name.StartsWith("Admin", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, controllers.Length);

        HashSet<string> adminPolicies = new()
        {
            DomainConstants.Policies.RequireAdminAccount, DomainConstants.Policies.RequireSuperAdmin,
            DomainConstants.Policies.RequirePisAdmin, DomainConstants.Policies.RequireGrievanceAdmin, DomainConstants.Policies.RequireMediaCellAdmin,
            DomainConstants.Policies.RequireSalaryManagementAdmin, DomainConstants.Policies.RequireLeaveAdmin
        };

        List<string> problems = new();
        foreach (Type controller in controllers)
        {
            string? classPolicy = controller.GetCustomAttribute<AuthorizeAttribute>()?.Policy;
            foreach (MethodInfo action in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                         .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any()))
            {
                bool anonymous = action.GetCustomAttribute<AllowAnonymousAttribute>() != null;
                string? policy = action.GetCustomAttribute<AuthorizeAttribute>()?.Policy ?? classPolicy;
                if (anonymous) continue;
                if (policy == null || !adminPolicies.Contains(policy))
                    problems.Add($"{controller.Name}.{action.Name} has no admin policy");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void Only_the_public_sign_in_and_activation_steps_are_anonymous()
    {
        string[] anonymous = typeof(Program).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(ControllerBase)) && t.Name.StartsWith("Admin", StringComparison.Ordinal))
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttribute<AllowAnonymousAttribute>() != null).Select(m => $"{t.Name}.{m.Name}"))
            .OrderBy(n => n).ToArray();

        Assert.Equal(new[]
        {
            "AdminActivationController.Complete", "AdminActivationController.SendOtp",
            "AdminAuthController.ForgotPasswordConfirm", "AdminAuthController.ForgotPasswordSendOtp", "AdminAuthController.ForgotPasswordVerifyOtp",
            "AdminAuthController.Login", "AdminAuthController.Logout", "AdminAuthController.Refresh", "AdminAuthController.VerifyLogin"
        }, anonymous);
    }

    [Fact]
    public async Task Auth_me_returns_fullName_and_preserves_existing_fields()
    {
        AdminAccountRow row = ActiveAdminRow(id: 2, nsgNumber: "741582", fullName: "Admin Full Name");
        AdminAuthController controller = CreateMeController(row, profileIdClaim: "2");

        IActionResult actionResult = await controller.Me(CancellationToken.None);

        OkObjectResult ok = Assert.IsType<OkObjectResult>(actionResult);
        ApiResult<AdminProfileSummaryDto> envelope = Assert.IsType<ApiResult<AdminProfileSummaryDto>>(ok.Value);
        Assert.Equal(AdminMessages.ProfileRetrieved, envelope.Message);
        Assert.NotNull(envelope.Data);
        Assert.Equal(2, envelope.Data.Id);
        Assert.Equal("741582", envelope.Data.NsgNumber);
        Assert.Equal("Admin Full Name", envelope.Data.FullName);
        Assert.Equal(AdminRoleCodes.PisAdmin, envelope.Data.RoleCode);
        Assert.Equal("PIS Admin", envelope.Data.RoleName);
    }

    [Fact]
    public async Task Auth_me_allows_missing_pis_record_or_null_fullName()
    {
        AdminAccountRow row = ActiveAdminRow(id: 2, nsgNumber: "741582", fullName: null);
        AdminAuthController controller = CreateMeController(row, profileIdClaim: "2");

        IActionResult actionResult = await controller.Me(CancellationToken.None);

        OkObjectResult ok = Assert.IsType<OkObjectResult>(actionResult);
        ApiResult<AdminProfileSummaryDto> envelope = Assert.IsType<ApiResult<AdminProfileSummaryDto>>(ok.Value);
        Assert.NotNull(envelope.Data);
        Assert.Equal(2, envelope.Data.Id);
        Assert.Equal("741582", envelope.Data.NsgNumber);
        Assert.Null(envelope.Data.FullName);
        Assert.Equal(AdminRoleCodes.PisAdmin, envelope.Data.RoleCode);
        Assert.Equal("PIS Admin", envelope.Data.RoleName);
    }

    [Fact]
    public async Task Auth_me_rejects_inactive_or_missing_admin_profile()
    {
        AdminAccountRow inactive = ActiveAdminRow(id: 2, nsgNumber: "741582", fullName: "Admin Full Name", isActive: false);
        AdminAuthController controller = CreateMeController(inactive, profileIdClaim: "2");

        IActionResult actionResult = await controller.Me(CancellationToken.None);

        ObjectResult problem = Assert.IsType<ObjectResult>(actionResult);
        Assert.Equal(StatusCodes.Status401Unauthorized, problem.StatusCode);
    }

    private static AdminAccountRow ActiveAdminRow(long id, string nsgNumber, string? fullName, bool isActive = true) => new(
        new AdminProfile
        {
            Id = id,
            NsgNumber = nsgNumber,
            RoleId = 3,
            Role = new AdminRole { Id = 3, RoleCode = AdminRoleCodes.PisAdmin, RoleName = "PIS Admin", IsActive = true },
            PasswordHash = "hashed-password",
            ActivationStatus = AdminActivationStatus.Active,
            IsActive = isActive
        },
        fullName);

    private static AdminAuthController CreateMeController(AdminAccountRow? row, string profileIdClaim)
    {
        AdminAuthService service = new(
            new FakeAdminProfileRepository(row),
            null!, null!, null!, null!, null!, null!, null!, null!, null!, new MobileAuthSettings(), TimeProvider.System);
        AdminAuthController controller = new(service, null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        new[] { new Claim(DomainConstants.AdminClaims.ProfileId, profileIdClaim) },
                        "AdminBearer"))
                }
            }
        };
        return controller;
    }

    private sealed class FakeAdminProfileRepository : IAdminProfileRepository
    {
        private readonly AdminAccountRow? _row;
        public FakeAdminProfileRepository(AdminAccountRow? row) => _row = row;

        public Task<AdminAccountRow?> GetRowByIdAsync(long id, CancellationToken cancellationToken = default)
            => Task.FromResult(_row is not null && _row.Profile.Id == id ? _row : null);

        public Task<AdminProfile?> GetByIdAsync(long id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AdminProfile?> GetByNsgNumberAsync(string nsgNumber, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(IReadOnlyList<AdminAccountRow> Items, int TotalCount)> GetPagedAsync(int pageNumber, int pageSize, AdminAccountFilter filter, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AdminCreateOutcome> AddAsync(AdminProfile profile, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> AnySuperAdminAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<int> CountActiveSuperAdminsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> ActivateAsync(long id, string passwordHash, DateTime nowIst, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AdminStateChangeOutcome> SetEnabledAsync(long id, bool enabled, long actorId, DateTime nowIst, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<FailedLoginState> RegisterFailedLoginAsync(long id, int maxAttempts, TimeSpan lockoutDuration, DateTime nowIst, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task ClearExpiredLockoutAsync(long id, DateTime nowIst, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RecordSuccessfulLoginAsync(long id, DateTime nowIst, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> ResetPasswordWithGrantAsync(long adminProfileId, string passwordHash, long grantId, DateTime nowIst, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
