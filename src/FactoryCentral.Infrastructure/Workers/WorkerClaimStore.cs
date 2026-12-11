using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using FactoryCentral.Domain.Workers;
using FactoryCentral.Infrastructure.Persistence;

namespace FactoryCentral.Infrastructure.Workers;

public class WorkerClaimStore
{
    private readonly FactoryCentralDbContext _dbContext;

    public WorkerClaimStore(FactoryCentralDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<bool> TryAcquireAsync(Guid workerId, string ownerKind, Guid ownerId, CancellationToken cancellationToken = default)
    {
        var existing = await _dbContext.WorkerClaims.FindAsync(new object[] { workerId }, cancellationToken);
        if (existing != null)
        {
            if (existing.OwnerId == ownerId)
            {
                return true; // Already claimed by this owner
            }
            return false;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var claim = new WorkerClaim
        {
            WorkerId = workerId,
            OwnerKind = ownerKind,
            OwnerId = ownerId,
            AcquiredAtUtc = now,
            HeartbeatAtUtc = now
        };

        _dbContext.WorkerClaims.Add(claim);

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            // Concurrent insert conflict
            return false;
        }
    }

    public async Task<bool> ReleaseAsync(Guid workerId, Guid ownerId, CancellationToken cancellationToken = default)
    {
        var existing = await _dbContext.WorkerClaims.FindAsync(new object[] { workerId }, cancellationToken);
        if (existing == null)
        {
            return true;
        }

        if (existing.OwnerId != ownerId)
        {
            return false;
        }

        _dbContext.WorkerClaims.Remove(existing);
        await _dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<WorkerClaim?> GetClaimAsync(Guid workerId, CancellationToken cancellationToken = default)
    {
        return await _dbContext.WorkerClaims.AsNoTracking().FirstOrDefaultAsync(c => c.WorkerId == workerId, cancellationToken);
    }

    public async Task<bool> HeartbeatAsync(Guid workerId, Guid ownerId, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var rows = await _dbContext.WorkerClaims
            .Where(c => c.WorkerId == workerId && c.OwnerId == ownerId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(c => c.HeartbeatAtUtc, now), cancellationToken);
        return rows > 0;
    }

    public async Task ForceReleaseAsync(Guid workerId, CancellationToken cancellationToken = default)
    {
        var existing = await _dbContext.WorkerClaims.FindAsync(new object[] { workerId }, cancellationToken);
        if (existing != null)
        {
            _dbContext.WorkerClaims.Remove(existing);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<IAsyncDisposable?> TryAcquireScopeAsync(Guid workerId, string ownerKind, Guid ownerId, CancellationToken cancellationToken = default)
    {
        var acquired = await TryAcquireAsync(workerId, ownerKind, ownerId, cancellationToken);
        if (!acquired) return null;
        return new ClaimScope(this, workerId, ownerId);
    }

    private sealed class ClaimScope : IAsyncDisposable
    {
        private readonly WorkerClaimStore _store;
        private readonly Guid _workerId;
        private readonly Guid _ownerId;
        private int _disposed;

        public ClaimScope(WorkerClaimStore store, Guid workerId, Guid ownerId)
        {
            _store = store;
            _workerId = workerId;
            _ownerId = ownerId;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    await _store.ReleaseAsync(_workerId, _ownerId);
                }
                catch { }
            }
        }
    }
}
