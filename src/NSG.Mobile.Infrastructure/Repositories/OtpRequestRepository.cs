using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NSG.Mobile.Application.Interfaces.Repositories;
using NSG.Mobile.Domain.Entities;
using NSG.Mobile.Domain.Enums;
using NSG.Mobile.Infrastructure.Persistence;

namespace NSG.Mobile.Infrastructure.Repositories;

public class OtpRequestRepository : IOtpRequestRepository
{
    private readonly AppDbContext _context;

    public OtpRequestRepository(AppDbContext context) => _context = context;

    public async Task<OtpRequest?> GetByReferenceIdAsync(Guid referenceId, CancellationToken cancellationToken = default)
        => await _context.OtpRequests
            .FirstOrDefaultAsync(o => o.ReferenceId == referenceId, cancellationToken);

    public async Task<OtpRequest?> GetLatestByMobileAndPurposeAsync(string normalizedMobileNumber, OtpPurpose purpose, CancellationToken cancellationToken = default)
        => await _context.OtpRequests
            .Where(o => o.MobileNumber == normalizedMobileNumber && o.Purpose == purpose)
            .OrderByDescending(o => o.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<int> CountSinceAsync(string normalizedMobileNumber, OtpPurpose purpose, DateTime sinceIst, CancellationToken cancellationToken = default)
        => await _context.OtpRequests.CountAsync(o => o.MobileNumber == normalizedMobileNumber && o.Purpose == purpose && o.CreatedAt >= sinceIst, cancellationToken);

    public async Task<DateTime?> GetOldestCreatedAtSinceAsync(string normalizedMobileNumber, OtpPurpose purpose, DateTime sinceIst, CancellationToken cancellationToken = default)
        => await _context.OtpRequests
            .Where(o => o.MobileNumber == normalizedMobileNumber && o.Purpose == purpose && o.CreatedAt >= sinceIst)
            .OrderBy(o => o.CreatedAt)
            .Select(o => (DateTime?)o.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<DateTime?> GetActiveLockUntilAsync(string normalizedMobileNumber, OtpPurpose purpose, DateTime nowIst, CancellationToken cancellationToken = default)
        => await _context.OtpRequests
            .Where(o => o.MobileNumber == normalizedMobileNumber && o.Purpose == purpose && o.LockedUntil != null && o.LockedUntil > nowIst)
            .MaxAsync(o => o.LockedUntil, cancellationToken);

    public async Task InvalidateActiveOtpsAsync(string normalizedMobileNumber, OtpPurpose purpose, DateTime invalidatedAtIst, CancellationToken cancellationToken = default)
        => await _context.OtpRequests
            .Where(o => o.MobileNumber == normalizedMobileNumber
                        && o.Purpose == purpose
                        && !o.IsVerified
                        && !o.IsInvalidated
                        && o.ExpiresAt > invalidatedAtIst)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.IsInvalidated, true)
                .SetProperty(o => o.InvalidatedAt, invalidatedAtIst), cancellationToken);

    public async Task<T> ExecuteAtomicAsync<T>(string normalizedMobileNumber, OtpPurpose purpose, Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken = default)
    {
        if (!_context.Database.IsRelational())
            return await operation(cancellationToken);

        string lockKey = BuildAdvisoryLockKey(normalizedMobileNumber, purpose);
        IExecutionStrategy strategy = _context.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(async ct =>
        {
            await _context.Database.OpenConnectionAsync(ct);
            bool lockAcquired = false;
            try
            {
                await using IDbContextTransaction tx = await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                lockAcquired = await AcquireMySqlLockAsync(lockKey, ct);
                T result = await operation(ct);
                await tx.CommitAsync(ct);
                return result;
            }
            finally
            {
                if (lockAcquired)
                {
                    await ReleaseMySqlLockAsync(lockKey);
                }
                await _context.Database.CloseConnectionAsync();
            }
        }, cancellationToken);
    }

    private async Task<bool> AcquireMySqlLockAsync(string lockKey, CancellationToken cancellationToken)
    {
        var conn = _context.Database.GetDbConnection();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = _context.Database.CurrentTransaction?.GetDbTransaction();
        cmd.CommandText = "SELECT GET_LOCK(@lockKey, 10)";
        var param = cmd.CreateParameter();
        param.ParameterName = "@lockKey";
        param.Value = lockKey;
        cmd.Parameters.Add(param);

        object? scalar = await cmd.ExecuteScalarAsync(cancellationToken);
        if (Convert.ToInt32(scalar) != 1)
            throw new TimeoutException($"Timed out acquiring OTP advisory lock '{lockKey}'.");
        return true;
    }

    private async Task ReleaseMySqlLockAsync(string lockKey)
    {
        try
        {
            var conn = _context.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open) return;
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT RELEASE_LOCK(@lockKey)";
            var param = cmd.CreateParameter();
            param.ParameterName = "@lockKey";
            param.Value = lockKey;
            cmd.Parameters.Add(param);
            await cmd.ExecuteScalarAsync(CancellationToken.None);
        }
        catch
        {
            // Connection close also releases session-level MySQL advisory locks.
        }
    }

    private static string BuildAdvisoryLockKey(string normalizedMobileNumber, OtpPurpose purpose)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{normalizedMobileNumber}:{(int)purpose}"));
        return "otp:" + Convert.ToHexString(hash)[..48];
    }

    public async Task AddAsync(OtpRequest otpRequest, CancellationToken cancellationToken = default)
    {
        await _context.OtpRequests.AddAsync(otpRequest, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task UpdateAsync(OtpRequest otpRequest, CancellationToken cancellationToken = default)
    {
        _context.OtpRequests.Update(otpRequest);
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteByReferenceIdAsync(Guid referenceId, CancellationToken cancellationToken = default)
    {
        if (_context.Database.IsRelational())
        {
            await _context.OtpRequests
                .Where(o => o.ReferenceId == referenceId)
                .ExecuteDeleteAsync(cancellationToken);
            return;
        }

        OtpRequest? existing = await _context.OtpRequests.FirstOrDefaultAsync(o => o.ReferenceId == referenceId, cancellationToken);
        if (existing != null)
        {
            _context.OtpRequests.Remove(existing);
            await _context.SaveChangesAsync(cancellationToken);
        }
    }
}
