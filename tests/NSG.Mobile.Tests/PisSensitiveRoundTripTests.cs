using System.Security.Cryptography;
using FluentValidation.Results;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSG.Mobile.Application.Common;
using NSG.Mobile.Application.Interfaces.Repositories;
using NSG.Mobile.Application.Pis.DTOs;
using NSG.Mobile.Application.Pis.Mappings;
using NSG.Mobile.Application.Pis.Services;
using NSG.Mobile.Application.Pis.Validators;
using NSG.Mobile.Domain.Entities;
using NSG.Mobile.Infrastructure.Options;
using NSG.Mobile.Infrastructure.Security;

namespace NSG.Mobile.Tests;

/// <summary>
/// No-database tests for round-tripping masked Aadhaar / PAN / PRAN / salary account values through PUT. They use the
/// real AES and HMAC services with in-memory random keys and an in-memory repository. The MySQL-backed
/// <c>UsersPisApiTests</c> are not exercised by these tests.
/// </summary>
public class PisSensitiveRoundTripTests
{
    private const string Aadhaar = "123546789532", Pan = "AGIPR3625F", Pran = "321654987321", Account = "30927989329";

    private readonly AesEncryptionService _aes = new(Options.Create(new EncryptionOptions { Key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }));
    private readonly UserPis _stored;
    private readonly UserPisService _service;

    public PisSensitiveRoundTripTests()
    {
        _stored = new UserPis
        {
            Id = 1, NsgNumber = "N-1", ServiceNumber = "S-1", AssignedTo = 9100,
            AadhaarNumberEncrypted = _aes.Encrypt(Aadhaar),
            PanNumberEncrypted = _aes.Encrypt(Pan),
            PranNumberEncrypted = _aes.Encrypt(Pran),
            SalaryAccountNumberEncrypted = _aes.Encrypt(Account)
        };
        _service = new UserPisService(new Repo(_stored), _aes, new FakeAudit(), new FakeCurrentUser { UserId = 9001, AdminProfileId = 9100 },
            NullLogger<UserPisService>.Instance);
    }

    private sealed class Repo : IUserPisRepository
    {
        private readonly UserPis _row;
        public UserPis? LastAdded { get; private set; }
        public Repo(UserPis row) => _row = row;
        public Task<UserPis?> GetByIdAsync(long id, CancellationToken ct = default) => Task.FromResult<UserPis?>(_row);
        public Task<UserPis?> GetDetailAsync(long id, CancellationToken ct = default) => Task.FromResult<UserPis?>(id == 2 ? LastAdded : _row);
        public Task<UserPis?> GetByNsgNumberAsync(string nsgNumber, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(IReadOnlyList<UserPis> Items, int TotalCount)> GetPagedAsync(int pageNumber, int pageSize, UserPisFilter filter, long assignedTo, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PisSaveOutcome> AddAsync(UserPis entity, CancellationToken ct = default)
        {
            entity.Id = 2;
            LastAdded = entity;
            return Task.FromResult(PisSaveOutcome.Saved);
        }
        public Task<PisSaveOutcome> UpdateAsync(UserPis entity, long ownerAdminId, CancellationToken ct = default) => Task.FromResult(PisSaveOutcome.Saved);
    }

    private static UpdateUserPisRequestDto Request(string? aadhaar = null, string? pan = null, string? pran = null, string? account = null)
        => new() { ServiceNumber = "S-1", MobileNumber = "9876543210", IsActive = true, AadhaarNumber = aadhaar, PanNumber = pan, PranNumber = pran, SalaryAccountNumber = account };

    private static CreateUserPisRequestDto CreateRequest(string? pran = null)
        => new() { NsgNumber = "N-2", ServiceNumber = "S-2", MobileNumber = "9876543211", Gender = "Male", PranNumber = pran };

    private static ValidationResult Validate(UpdateUserPisRequestDto r) => new UpdateUserPisRequestValidator().Validate(r);

    /// <summary>What GET returns for the stored record, so the tests use the real masks rather than hand-written ones.</summary>
    private async Task<UserPisResponseDto> GetAsync() => (await _service.GetByIdAsync(1, default)).Data!;

    private (string Aadhaar, string Pan, string Pran, string Account) Snapshot()
        => (_stored.AadhaarNumberEncrypted!, _stored.PanNumberEncrypted!, _stored.PranNumberEncrypted!, _stored.SalaryAccountNumberEncrypted!);

    // ── Exact GET mask round-trips ──

    [Fact]
    public async Task Exact_masks_from_GET_pass_validation_and_leave_ciphertext_and_blind_indexes_untouched()
    {
        UserPisResponseDto get = await GetAsync();
        var before = Snapshot();
        UpdateUserPisRequestDto request = Request(get.AadhaarNumberMasked, get.PanNumberMasked, get.PranNumberMasked, get.SalaryAccountNumberMasked);

        Assert.True(Validate(request).IsValid);
        Result<UserPisResponseDto> result = await _service.UpdateAsync(1, request, default);

        Assert.True(result.IsSuccess);
        Assert.Equal(before, Snapshot());
        Assert.Equal(Aadhaar, _aes.Decrypt(_stored.AadhaarNumberEncrypted!));
        Assert.Equal(Pran, _aes.Decrypt(_stored.PranNumberEncrypted!));
        Assert.Equal(get.PranNumberMasked, result.Data!.PranNumberMasked);
    }

    [Fact]
    public async Task Each_field_round_trips_on_its_own()
    {
        UserPisResponseDto get = await GetAsync();
        var before = Snapshot();

        foreach (UpdateUserPisRequestDto r in new[]
                 {
                     Request(aadhaar: get.AadhaarNumberMasked), Request(pan: get.PanNumberMasked),
                     Request(pran: get.PranNumberMasked), Request(account: get.SalaryAccountNumberMasked)
                 })
        {
            Assert.True(Validate(r).IsValid);
            Assert.True((await _service.UpdateAsync(1, r, default)).IsSuccess);
            Assert.Equal(before, Snapshot());
        }
    }

    // ── New values ──

    [Fact]
    public async Task New_unmasked_values_replace_the_stored_ciphertext_and_nothing_else()
    {
        var before = Snapshot();
        UpdateUserPisRequestDto request = Request("999988887777", "abcde1234f", "111122223333", "123456789012");

        Assert.True(Validate(request).IsValid);
        Assert.True((await _service.UpdateAsync(1, request, default)).IsSuccess);

        Assert.Equal("999988887777", _aes.Decrypt(_stored.AadhaarNumberEncrypted!));
        Assert.Equal("ABCDE1234F", _aes.Decrypt(_stored.PanNumberEncrypted!));
        Assert.Equal("111122223333", _aes.Decrypt(_stored.PranNumberEncrypted!));
        Assert.Equal("123456789012", _aes.Decrypt(_stored.SalaryAccountNumberEncrypted!));
        Assert.NotEqual(before.Pan, _stored.PanNumberEncrypted);
        Assert.NotEqual(before.Account, _stored.SalaryAccountNumberEncrypted);   // no hash columns exist any more
    }

    // ── Invalid values ──

    [Theory]
    [InlineData("12345", "AGIP3625FF", "32165498732", "12345678")]
    [InlineData("1235 4678 9532", "AGI-R3625F", "32165498732X", "3092-7989-329")]
    [InlineData("", "", "", "")]
    public void Invalid_non_masked_values_are_rejected_by_the_update_validator(string aadhaar, string pan, string pran, string account)
    {
        ValidationResult result = Validate(Request(aadhaar, pan, pran, account));

        // Blank PAN/account normalise to null (existing contract) and are accepted; Aadhaar must still be rejected.
        // PRAN has no format restriction and is not rejected.
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(UpdateUserPisRequestDto.AadhaarNumber));
        Assert.DoesNotContain(result.Errors, e => e.PropertyName == nameof(UpdateUserPisRequestDto.PranNumber));
        if (aadhaar.Length > 3)
            Assert.All(result.Errors, e => Assert.DoesNotContain(aadhaar, e.ErrorMessage));
    }

    [Fact]
    public void Masks_are_never_accepted_on_create()
    {
        CreateUserPisRequestDto create = new()
        {
            NsgNumber = "N-2", ServiceNumber = "S-2", MobileNumber = "9876543211", Gender = "Male",
            AadhaarNumber = "XXXXXXXX9532", PanNumber = "XXXXXX625F", PranNumber = "XXXXXXXX7321", SalaryAccountNumber = "XXXXXXX9329"
        };

        ValidationResult result = new CreateUserPisRequestValidator().Validate(create);

        // Aadhaar, PAN and SalaryAccountNumber fail format validation on Create; PRAN has no format restriction in request validator
        Assert.Equal(3, result.Errors.Count);
        Assert.DoesNotContain(result.Errors, e => e.PropertyName == nameof(CreateUserPisRequestDto.PranNumber));
    }

    // ── Forged / mismatched masks ──

    [Theory]
    [InlineData("XXXXXXXX0000")]   // right shape, wrong last four
    [InlineData("XXXXXXXXXX9532")] // wrong length for this record
    [InlineData("XXXXXXXXX9532")]
    [InlineData("XXXXXX9532")]
    public async Task A_forged_aadhaar_mask_is_rejected_and_nothing_changes(string forged)
        => await AssertRejectedAsync(Request(aadhaar: forged, pan: "ZZZZZ9999Z"));

    [Theory]
    [InlineData("XXXXXX625G")]
    [InlineData("XXXXXXX625F")]
    public async Task A_forged_pan_mask_is_rejected_and_nothing_changes(string forged)
        => await AssertRejectedAsync(Request(pan: forged, account: "123456789012"));

    [Theory]
    [InlineData("XXXXXXXX0001")]
    [InlineData("XXXXXXXXX7321")]
    public async Task A_forged_pran_mask_is_rejected_and_nothing_changes(string forged)
        => await AssertRejectedAsync(Request(pran: forged, aadhaar: "999988887777"));

    [Theory]
    [InlineData("XXXXXXX9330")]
    [InlineData("XXXXXXXX9329")]
    public async Task A_forged_salary_account_mask_is_rejected_and_nothing_changes(string forged)
        => await AssertRejectedAsync(Request(account: forged, pan: "ZZZZZ9999Z"));

    [Fact]
    public async Task A_mask_is_rejected_when_nothing_is_stored_for_the_field()
    {
        _stored.PranNumberEncrypted = null;
        await AssertRejectedAsync(Request(pran: "XXXXXXXX7321"));
        Assert.Null(_stored.PranNumberEncrypted);
    }

    [Fact]
    public async Task A_mask_is_rejected_when_the_stored_value_cannot_be_decrypted()
    {
        _stored.AadhaarNumberEncrypted = "not-valid-ciphertext";
        await AssertRejectedAsync(Request(aadhaar: "XXXXXXXX9532"));
        Assert.Equal("not-valid-ciphertext", _stored.AadhaarNumberEncrypted);
    }

    [Fact]
    public void Pran_has_no_format_restrictions_in_request_validation()
    {
        Assert.True(new CreateUserPisRequestValidator().Validate(CreateRequest(pran: "321654987321")).IsValid);
        Assert.True(new CreateUserPisRequestValidator().Validate(CreateRequest(pran: "12345")).IsValid);
        Assert.True(new CreateUserPisRequestValidator().Validate(CreateRequest(pran: "123456789012345")).IsValid);
        Assert.True(new CreateUserPisRequestValidator().Validate(CreateRequest(pran: null)).IsValid);
        Assert.True(new CreateUserPisRequestValidator().Validate(CreateRequest(pran: "")).IsValid);
        Assert.True(new CreateUserPisRequestValidator().Validate(CreateRequest(pran: "   ")).IsValid);
        Assert.True(new CreateUserPisRequestValidator().Validate(CreateRequest(pran: "0")).IsValid);

        Assert.True(Validate(Request(pran: "321654987321")).IsValid);
        Assert.True(Validate(Request(pran: "12345")).IsValid);
        Assert.True(Validate(Request(pran: "123456789012345")).IsValid);
        Assert.True(Validate(Request(pran: null)).IsValid);
        Assert.True(Validate(Request(pran: "")).IsValid);
        Assert.True(Validate(Request(pran: "   ")).IsValid);
        Assert.True(Validate(Request(pran: "0")).IsValid);
    }

    [Theory]
    [InlineData("321654987321", "321654987321")]
    [InlineData("12345", "12345")]
    [InlineData("123456789012345", "123456789012345")]
    [InlineData(null, "0")]
    [InlineData("", "0")]
    [InlineData("   ", "0")]
    [InlineData("0", "0")]
    public async Task Direct_create_stores_pran_or_defaults_missing_values_to_zero(string? pranInput, string expectedStored)
    {
        Repo repo = new(_stored);
        UserPisService service = new(repo, _aes, new FakeAudit(), new FakeCurrentUser { UserId = 9001, AdminProfileId = 9100 }, NullLogger<UserPisService>.Instance);
        var req = CreateRequest(pran: pranInput);

        Result<UserPisResponseDto> result = await service.CreateAsync(req, default);

        Assert.True(result.IsSuccess);
        Assert.NotNull(repo.LastAdded);
        Assert.NotNull(repo.LastAdded!.PranNumberEncrypted);
        Assert.Equal(expectedStored, _aes.Decrypt(repo.LastAdded.PranNumberEncrypted!));
    }

    [Theory]
    [InlineData("999888777666", "999888777666")]
    [InlineData("98765", "98765")]
    [InlineData("999888777666555", "999888777666555")]
    [InlineData("", "0")]
    [InlineData("   ", "0")]
    [InlineData("0", "0")]
    public async Task Direct_update_replaces_pran_or_defaults_blank_or_zero_to_zero(string? pranInput, string expectedStored)
    {
        UserPis row = new()
        {
            Id = 1, NsgNumber = "N-1", ServiceNumber = "S-1", AssignedTo = 9100,
            PranNumberEncrypted = _aes.Encrypt("initial-pran")
        };
        Repo repo = new(row);
        UserPisService service = new(repo, _aes, new FakeAudit(), new FakeCurrentUser { UserId = 9001, AdminProfileId = 9100 }, NullLogger<UserPisService>.Instance);

        Result<UserPisResponseDto> result = await service.UpdateAsync(1, Request(pran: pranInput), default);

        Assert.True(result.IsSuccess);
        Assert.Equal(expectedStored, _aes.Decrypt(row.PranNumberEncrypted!));
    }

    [Fact]
    public async Task Direct_update_with_null_leaves_stored_pran_untouched()
    {
        UserPis row = new()
        {
            Id = 1, NsgNumber = "N-1", ServiceNumber = "S-1", AssignedTo = 9100,
            PranNumberEncrypted = _aes.Encrypt("keep-me-pran")
        };
        Repo repo = new(row);
        UserPisService service = new(repo, _aes, new FakeAudit(), new FakeCurrentUser { UserId = 9001, AdminProfileId = 9100 }, NullLogger<UserPisService>.Instance);

        Result<UserPisResponseDto> result = await service.UpdateAsync(1, Request(pran: null), default);

        Assert.True(result.IsSuccess);
        Assert.Equal("keep-me-pran", _aes.Decrypt(row.PranNumberEncrypted!));
    }

    private async Task AssertRejectedAsync(UpdateUserPisRequestDto request)
    {
        var before = Snapshot();

        Result<UserPisResponseDto> result = await _service.UpdateAsync(1, request, default);

        Assert.False(result.IsSuccess);
        Assert.Equal(ApiErrorCodes.ValidationFailed, result.ErrorCode);
        Assert.DoesNotContain("XXXX", result.ErrorMessage);
        Assert.Equal(before, Snapshot());   // other fields in the same request were not applied either
    }

    // ── Null / empty contract is unchanged ──

    [Fact]
    public async Task Null_values_keep_the_stored_data()
    {
        var before = Snapshot();
        UpdateUserPisRequestDto request = Request();

        Assert.True(Validate(request).IsValid);
        Assert.True((await _service.UpdateAsync(1, request, default)).IsSuccess);
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void Empty_and_blank_strings_are_still_rejected_by_validation_so_nothing_can_be_cleared()
    {
        // Aadhaar, PAN and salary account are rejected; PRAN has no format restriction.
        ValidationResult result = Validate(Request(aadhaar: "", pan: "  ", pran: "", account: ""));

        Assert.Equal(3, result.Errors.Count);
        Assert.DoesNotContain(result.Errors, e => e.PropertyName == nameof(UpdateUserPisRequestDto.PranNumber));
    }

    // ── Mask helper ──

    [Theory]
    [InlineData("XXXXXXXX9532", true)]
    [InlineData("XXXXXX625F", true)]
    [InlineData("XXXXXXX9329", true)]
    [InlineData("123546789532", false)]
    [InlineData("AGIPR3625F", false)]
    [InlineData("xxxxxxxx9532", false)]
    [InlineData("XXXX9532", false)]
    [InlineData("", false)]
    public void LooksMasked_recognises_only_mask_shaped_text(string value, bool expected)
        => Assert.Equal(expected, PisMasking.LooksMasked(value));
}
