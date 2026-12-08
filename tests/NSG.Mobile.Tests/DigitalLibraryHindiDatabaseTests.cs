using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using NSG.Mobile.Application.Interfaces.Repositories;
using NSG.Mobile.Domain.Common;
using NSG.Mobile.Domain.Constants;
using NSG.Mobile.Domain.Entities;
using NSG.Mobile.Infrastructure.Persistence;

namespace NSG.Mobile.Tests;

/// <summary>
/// DATABASE-BACKED INTEGRATION TESTS (real MySQL, real host). Covers the Hindi (Devanagari) round trip through the real
/// <c>description_hindi</c> column of <c>digital_library</c> and the mobile <c>GET /api/v1/digital-library</c> response.
/// </summary>
[Collection("mysql")]
public class DigitalLibraryHindiDatabaseTests : IAsyncLifetime
{
    private const string Hindi = "एनएसजी डिजिटल लाइब्रेरी में आपका स्वागत है।";
    private const string MixedHindi = "NSG परिपत्र संख्या 12 - 2026";

    private readonly ApiFactory _factory;

    public DigitalLibraryHindiDatabaseTests(DatabaseFixture fixture) => _factory = fixture.Factory;

    public async Task InitializeAsync() => await CleanAsync();

    public async Task DisposeAsync() => await CleanAsync();

    private async Task CleanAsync()
    {
        await using AppDbContext ctx = _factory.CreateContext();
        await ctx.Database.ExecuteSqlRawAsync("DELETE FROM `digital_library`");
        await ctx.Database.ExecuteSqlRawAsync("DELETE FROM `audit_logs`");
    }

    [Fact]
    public async Task Hindi_and_mixed_descriptions_survive_mysql_round_trip_and_column_is_nullable_utf8mb4()
    {
        await using (AppDbContext ctx = _factory.CreateContext())
        {
            ctx.DigitalLibrary.AddRange(
                new DigitalLibraryItem
                {
                    Description = "Legacy English only.",
                    DescriptionHindi = null,
                    FilePath = "2026/12/legacy.pdf",
                    FileType = "PDF",
                    IsImportant = false,
                    IsActive = true,
                    CreatedAtIst = IndianStandardTime.Now.AddMinutes(-10),
                    CreatedBy = 1
                },
                new DigitalLibraryItem
                {
                    Description = "Hindi circular.",
                    DescriptionHindi = Hindi,
                    FilePath = "2026/12/hindi.pdf",
                    FileType = "PDF",
                    IsImportant = true,
                    IsActive = true,
                    CreatedAtIst = IndianStandardTime.Now.AddMinutes(-5),
                    CreatedBy = 1
                },
                new DigitalLibraryItem
                {
                    Description = "Mixed circular.",
                    DescriptionHindi = MixedHindi,
                    FilePath = "2026/12/mixed.pdf",
                    FileType = "PDF",
                    IsImportant = false,
                    IsActive = true,
                    CreatedAtIst = IndianStandardTime.Now,
                    CreatedBy = 1
                });
            await ctx.SaveChangesAsync();
        }

        await using AppDbContext verify = _factory.CreateContext();
        List<DigitalLibraryItem> rows = await verify.DigitalLibrary.AsNoTracking().OrderBy(d => d.CreatedAtIst).ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.Null(rows[0].DescriptionHindi);
        Assert.Equal(Hindi, rows[1].DescriptionHindi);
        Assert.DoesNotContain('\uFFFD', rows[1].DescriptionHindi);
        Assert.DoesNotContain('?', rows[1].DescriptionHindi);
        Assert.Equal(MixedHindi, rows[2].DescriptionHindi);

        List<string> charset = await verify.Database.SqlQueryRaw<string>(
            "SELECT CHARACTER_SET_NAME AS `Value` FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'digital_library' AND COLUMN_NAME = 'description_hindi'").ToListAsync();
        Assert.Equal("utf8mb4", Assert.Single(charset));

        List<string> nullable = await verify.Database.SqlQueryRaw<string>(
            "SELECT IS_NULLABLE AS `Value` FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'digital_library' AND COLUMN_NAME = 'description_hindi'").ToListAsync();
        Assert.Equal("YES", Assert.Single(nullable));
    }

    [Fact]
    public async Task Mobile_get_returns_descriptionHindi_and_null_for_legacy_rows()
    {
        Guid session = Guid.NewGuid();
        FakeSessionRepository sessions = new();
        sessions.Tokens.Add(new MobileRefreshToken { ProfileId = 502, FamilyId = session });

        await using (AppDbContext ctx = _factory.CreateContext())
        {
            ctx.DigitalLibrary.Add(new DigitalLibraryItem
            {
                Description = "Legacy",
                DescriptionHindi = null,
                FilePath = "2026/12/legacy.pdf",
                FileType = "PDF",
                IsActive = true,
                CreatedAtIst = IndianStandardTime.Now.AddMinutes(-5),
                CreatedBy = 1
            });
            ctx.DigitalLibrary.Add(new DigitalLibraryItem
            {
                Description = "Hindi",
                DescriptionHindi = Hindi,
                FilePath = "2026/12/hindi.pdf",
                FileType = "PDF",
                IsActive = true,
                CreatedAtIst = IndianStandardTime.Now,
                CreatedBy = 1
            });
            await ctx.SaveChangesAsync();
        }

        using WebApplicationFactory<Program> host = _factory.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IMobileRefreshTokenRepository>(sessions)));
        IConfigurationSection jwt = host.Services.GetRequiredService<IConfiguration>().GetSection("Jwt");
        JwtSecurityToken token = new(jwt["Issuer"], jwt["Audience"],
            new[]
            {
                new Claim(DomainConstants.MobileClaims.TokenUse, DomainConstants.MobileClaims.MobileAccess),
                new Claim(DomainConstants.MobileClaims.ProfileId, "502"),
                new Claim(DomainConstants.MobileClaims.SessionId, session.ToString())
            },
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt["Secret"]!)), SecurityAlgorithms.HmacSha256));
        HttpClient client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));

        HttpResponseMessage response = await client.GetAsync("/api/v1/digital-library");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonElement data = await response.ReadDataAsync();
        JsonElement[] items = data.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal(Hindi, items.Single(i => i.GetProperty("description").GetString() == "Hindi").GetProperty("descriptionHindi").GetString());
        Assert.Equal(JsonValueKind.Null, items.Single(i => i.GetProperty("description").GetString() == "Legacy").GetProperty("descriptionHindi").ValueKind);
    }
}
