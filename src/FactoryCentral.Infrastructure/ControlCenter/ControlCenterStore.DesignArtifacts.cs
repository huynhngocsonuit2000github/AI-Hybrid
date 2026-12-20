using System;
using System.Collections.Generic;
using System.Linq;
using FactoryCentral.Domain.Execution;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Infrastructure.ControlCenter;

public sealed partial class ControlCenterStore
{
    /// <summary>
    /// Persists verified design artifact asset records immutably for a validated ApprovedDesignArtifact.
    /// Existing rows for the same ArtifactId are preserved (append-only / idempotent).
    /// </summary>
    public List<DesignArtifactAssetEntity> SaveDesignArtifactAssetsImmutable(
        string artifactId,
        IEnumerable<DesignArtifactAssetEntity> assets)
    {
        var items = assets.ToList();
        if (string.IsNullOrWhiteSpace(artifactId) || items.Count == 0)
            return [];

        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var existingById = db.DesignArtifactAssets
                .Where(a => a.ArtifactId == artifactId)
                .ToDictionary(a => a.Id, StringComparer.Ordinal);

            foreach (var asset in items)
            {
                if (existingById.TryGetValue(asset.Id, out var current))
                {
                    if (!string.Equals(current.Sha256, asset.Sha256, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(current.PayloadHash, asset.PayloadHash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"Immutable DesignArtifactAsset conflict for '{asset.Id}': stored SHA-256 '{current.Sha256}' differs from incoming '{asset.Sha256}'.");
                    }
                    continue;
                }

                asset.CreatedAt = string.IsNullOrWhiteSpace(asset.CreatedAt) ? now : asset.CreatedAt;
                db.DesignArtifactAssets.Add(asset);
            }

            db.SaveChanges();
            return db.DesignArtifactAssets.AsNoTracking()
                .Where(a => a.ArtifactId == artifactId)
                .OrderBy(a => a.ScreenId)
                .ThenBy(a => a.AssetId)
                .ToList();
        }
        finally { _writeLock.Exit(); }
    }

    public List<DesignArtifactAssetEntity> ListDesignArtifactAssets(string artifactId)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.DesignArtifactAssets.AsNoTracking()
            .Where(a => a.ArtifactId == artifactId)
            .OrderBy(a => a.ScreenId)
            .ThenBy(a => a.AssetId)
            .ToList();
    }

    public ApprovedDesignArtifact? GetApprovedDesignArtifactByRequirementPayload(
        string requirementId,
        int requirementVersion,
        string payloadHash)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.ApprovedDesignArtifacts.AsNoTracking()
            .FirstOrDefault(a =>
                a.RequirementId == requirementId &&
                a.RequirementVersion == requirementVersion &&
                a.PayloadHash == payloadHash);
    }

    /// <summary>
    /// Invalidates stale visual QA runs and quality gate runs whenever the approved design artifact hash
    /// or requirement payload hash changes for a requirement or task.
    /// </summary>
    public int InvalidateStaleEvidenceForRequirementChange(
        string requirementId,
        string? currentPayloadHash,
        string? currentDesignArtifactHash,
        string reason)
    {
        var now = Timestamp(DateTimeOffset.UtcNow);
        _writeLock.Enter();
        try
        {
            using var db = _dbFactory.CreateDbContext();
            var invalidated = 0;

            var visualRuns = db.VisualQaRuns
                .Where(v => v.RequirementId == requirementId && !v.IsStale)
                .ToList();
            foreach (var v in visualRuns)
            {
                var payloadChanged = !string.IsNullOrWhiteSpace(currentPayloadHash) &&
                                     !string.Equals(v.PayloadHash, currentPayloadHash, StringComparison.OrdinalIgnoreCase);
                var artifactHash = !string.IsNullOrWhiteSpace(v.DesignArtifactHash) ? v.DesignArtifactHash : v.SpecSha256;
                var designChanged = !string.IsNullOrWhiteSpace(currentDesignArtifactHash) &&
                                    !string.Equals(artifactHash, currentDesignArtifactHash, StringComparison.OrdinalIgnoreCase);
                if (!payloadChanged && !designChanged)
                    continue;

                v.IsStale = true;
                v.Status = "Stale";
                v.StaleReason = reason;
                v.UpdatedAtUtc = now;
                invalidated++;
            }

            var gates = db.QualityGateRuns
                .Where(q => q.RequirementId == requirementId && !q.IsStale)
                .ToList();
            foreach (var q in gates)
            {
                var payloadChanged = !string.IsNullOrWhiteSpace(currentPayloadHash) &&
                                     !string.Equals(q.PayloadHash, currentPayloadHash, StringComparison.OrdinalIgnoreCase);
                if (!payloadChanged && invalidated == 0)
                    continue;

                q.IsStale = true;
                q.StaleReason = reason;
                q.UpdatedAtUtc = now;
                invalidated++;
            }

            if (invalidated > 0)
                db.SaveChanges();

            return invalidated;
        }
        finally { _writeLock.Exit(); }
    }
}
