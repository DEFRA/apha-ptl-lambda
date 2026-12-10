using System.Data;
using System.Diagnostics;
using Serilog;

namespace PTL.Lambda.Shared;

/// <summary>
/// Time budget for one invocation. A static field inside a generic type is not shared across its closed
/// constructions (Sonar S2743), so this lives in a non-generic type - which also lets a multi-pass
/// function share one budget across all of its engines.
/// </summary>
public static class CleanupTimeBudget
{
    /// <summary>Leaves headroom under Lambda's 15-minute hard timeout for the batch in flight plus the summary audit entry.</summary>
    public static readonly TimeSpan Default = TimeSpan.FromMinutes(12);

    /// <summary>Budget left for a later pass after <paramref name="elapsed"/> has been spent; never negative.</summary>
    public static TimeSpan Remaining(TimeSpan total, TimeSpan elapsed) =>
        elapsed >= total ? TimeSpan.Zero : total - elapsed;
}

/// <summary>
/// Generic replacement for the shared batch-paging/dry-run/transaction/audit pattern that was
/// duplicated across DeleteAttachmentsService, DeleteConsultantService and RemoveCustomerDataService
/// (proficiency-testing-2026-08-17, all via BaseCleanupService.ProcessRecords). Each Lambda supplies
/// only an <see cref="IBatchCleanupRepository{TRecord}"/> (its own stored procedure calls) - the
/// paging loop, dry-run sampling/years-breakdown reporting, transactional apply with
/// commit/rollback, the elapsed-time guard, and the audit trail are implemented once, here.
/// </summary>
public sealed class BatchCleanupEngine<TRecord> where TRecord : ICleanupRecord
{
    // Keeps each audit row (and CloudWatch log line, capped at 256 KB) comfortably small: a dry-run
    // reads every eligible record in one batch, so the list is written in chunks of this size.
    private const int RecordsPerAuditEntry = 500;

    private readonly string _cleanupName;
    private readonly LegacyServiceType _serviceType;
    private readonly IBatchCleanupRepository<TRecord> _repository;
    private readonly IAuditLogger _auditLogger;
    private readonly TimeSpan _timeBudget;
    private readonly bool _auditRecordIds;

    /// <param name="auditRecordIds">
    /// When true, a live run also writes the IDs of every batch to the audit log before applying it (legacy
    /// RemoveCustomerDataService did this - it is the trace of which records were anonymised). A dry-run
    /// always lists every record it identified, whatever this is set to.
    /// </param>
    public BatchCleanupEngine(
        string cleanupName,
        LegacyServiceType serviceType,
        IBatchCleanupRepository<TRecord> repository,
        IAuditLogger auditLogger,
        TimeSpan? timeBudget = null,
        bool auditRecordIds = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cleanupName);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(auditLogger);

        _cleanupName = cleanupName;
        _serviceType = serviceType;
        _repository = repository;
        _auditLogger = auditLogger;
        _timeBudget = timeBudget ?? CleanupTimeBudget.Default;
        _auditRecordIds = auditRecordIds;
    }

    /// <summary>
    /// Runs one cleanup pass. Mirrors BaseCleanupService.RunCleanup(batchSize, dryRun, testDate):
    /// a future <paramref name="testDate"/> outside dry-run mode is a deliberate no-op (matches the
    /// legacy guard verbatim), dry-run never mutates data and reports counts only, and a real run
    /// commits each batch independently so a mid-run stop simply defers the remainder.
    /// </summary>
    public async Task<CleanupRunResult> RunAsync(
        IDbConnection connection,
        int batchSize,
        bool dryRun,
        DateTime? testDate = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (batchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize), batchSize, "Batch size must be greater than zero.");
        }

        try
        {
            return await RunCoreAsync(connection, batchSize, dryRun, testDate, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Legacy BaseCleanupService.RunCleanup wrote "Error during cleanup process" (type Error) to
            // tblDeletionLog before rethrowing - keep that audit record so failures are visible there too.
            await TryLogFailureAsync(connection, exception).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<CleanupRunResult> RunCoreAsync(
        IDbConnection connection, int batchSize, bool dryRun, DateTime? testDate, CancellationToken cancellationToken)
    {
        // Legacy compared against / defaulted to server-local DateTime.Now (UK) - see UkClock.
        if (testDate.HasValue && testDate.Value.Date > UkClock.Now.Date && !dryRun)
        {
            return new CleanupRunResult(new Dictionary<string, int>(), 0, TimeSpan.Zero, DeferredRemainingWork: false);
        }

        var referenceDate = testDate ?? UkClock.Now;
        var effectiveBatchSize = dryRun ? int.MaxValue : batchSize;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var processedIds = new HashSet<Guid>();
        var stopwatch = Stopwatch.StartNew();
        var deferredRemainingWork = false;

        await LogAsync(
            connection,
            dryRun ? $"Starting {_cleanupName} cleanup process (DRY RUN)" : $"Starting {_cleanupName} cleanup process",
            AuditLogLevel.Information,
            cancellationToken).ConfigureAwait(false);

        while (true)
        {
            if (stopwatch.Elapsed >= _timeBudget)
            {
                deferredRemainingWork = true;
                await LogDeferredAsync(connection, stopwatch.Elapsed, cancellationToken).ConfigureAwait(false);
                break;
            }

            var batch = await _repository.GetBatchAsync(connection, effectiveBatchSize, referenceDate, processedIds, cancellationToken)
                .ConfigureAwait(false);

            if (batch.Count == 0)
            {
                break;
            }

            AddCounts(counts, await ProcessBatchAsync(connection, batch, dryRun, referenceDate, cancellationToken).ConfigureAwait(false));

            foreach (var record in batch)
            {
                processedIds.Add(record.Id);
            }
        }

        var totalProcessed = counts.Values.Sum();
        await LogAsync(
            connection,
            BuildSummary(dryRun, counts, totalProcessed, stopwatch.Elapsed),
            AuditLogLevel.Information,
            cancellationToken).ConfigureAwait(false);

        return new CleanupRunResult(counts, totalProcessed, stopwatch.Elapsed, deferredRemainingWork);
    }

    /// <summary>Dry-run: report what was found and change nothing. Live: apply the batch in its own transaction.</summary>
    private async Task<IReadOnlyDictionary<string, int>> ProcessBatchAsync(
        IDbConnection connection, IReadOnlyList<TRecord> batch, bool dryRun, DateTime referenceDate, CancellationToken cancellationToken)
    {
        if (dryRun)
        {
            await LogDryRunDetailAsync(connection, batch, referenceDate, cancellationToken).ConfigureAwait(false);
            await LogRecordIdsAsync(connection, batch, "IDs identified (DRY RUN)", cancellationToken).ConfigureAwait(false);
            return batch.GroupBy(r => r.Category, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        }

        // Written before the apply so the record of what was attempted exists even if the apply fails.
        if (_auditRecordIds)
        {
            await LogRecordIdsAsync(connection, batch, "IDs being processed", cancellationToken).ConfigureAwait(false);
        }

        return await ApplyBatchWithTransactionAsync(connection, batch, cancellationToken).ConfigureAwait(false);
    }

    private Task LogDeferredAsync(IDbConnection connection, TimeSpan elapsed, CancellationToken cancellationToken) =>
        LogAsync(
            connection,
            $"Stopping {_cleanupName} early after {elapsed.TotalMinutes:N1} minutes; " +
            "remaining records are deferred to the next scheduled invocation.",
            AuditLogLevel.Warning,
            cancellationToken);

    private async Task<IReadOnlyDictionary<string, int>> ApplyBatchWithTransactionAsync(
        IDbConnection connection, IReadOnlyList<TRecord> batch, CancellationToken cancellationToken)
    {
        using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
        try
        {
            var applied = await _repository.ApplyBatchAsync(connection, transaction, batch, cancellationToken).ConfigureAwait(false);
            transaction.Commit();
            return applied;
        }
        catch (Exception exception)
        {
            await RollbackSafelyAsync(connection, transaction, exception).ConfigureAwait(false);
            throw;
        }
    }

    private async Task RollbackSafelyAsync(IDbConnection connection, IDbTransaction transaction, Exception originalException)
    {
        try
        {
            transaction.Rollback();
            Log.Warning(originalException, "{CleanupName}: transaction rolled back after an apply failure", _cleanupName);
            await TryAuditAsync(
                connection,
                $"Transaction rolled back. Original error: {originalException.Message}",
                AuditLogLevel.Warning).ConfigureAwait(false);
        }
        catch (Exception rollbackException)
        {
            Log.Error(
                rollbackException,
                "{CleanupName}: failed to roll back transaction. Original error: {OriginalError}",
                _cleanupName, originalException.Message);
            await TryAuditAsync(
                connection,
                $"Failed to rollback transaction. Rollback error: {rollbackException.Message}. Original error: {originalException.Message}",
                AuditLogLevel.Error).ConfigureAwait(false);
        }
    }

    private Task TryLogFailureAsync(IDbConnection connection, Exception exception) =>
        TryAuditAsync(
            connection,
            $"Error during cleanup process: {exception.Message}\n{exception.StackTrace}",
            AuditLogLevel.Error);

    /// <summary>
    /// Failure-path audit write: must never replace the exception being reported, so it is shielded
    /// from its own failures (and never cancelled - the point is to record the failure).
    /// </summary>
    private async Task TryAuditAsync(IDbConnection connection, string message, AuditLogLevel level)
    {
        try
        {
            await LogAsync(connection, message, level, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception auditException)
        {
            Log.Error(auditException, "{CleanupName}: failed to write failure audit entry", _cleanupName);
        }
    }

    private async Task LogDryRunDetailAsync(
        IDbConnection connection, IReadOnlyList<TRecord> batch, DateTime referenceDate, CancellationToken cancellationToken)
    {
        var lines = new List<string> { $"Batch of {batch.Count} records:", "Breakdown by years inactive:" };
        lines.AddRange(batch
            .GroupBy(r => referenceDate.Year - r.InactiveSince.Year)
            .OrderBy(g => g.Key)
            .Select(g => $"{g.Count():N0} records inactive for {g.Key} years"));

        await LogAsync(connection, string.Join('\n', lines), AuditLogLevel.Information, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists every record in the batch, one line each, grouped by category and split into chunks. This is
    /// the replacement for the legacy dry-run's per-record DryRun_*.txt file (a Lambda has no persistent
    /// disk): the audit table is already where operators look, and the same text reaches CloudWatch.
    /// IDs and dates only - no names or other personal data are copied into the logs.
    /// </summary>
    private async Task LogRecordIdsAsync(
        IDbConnection connection, IReadOnlyList<TRecord> batch, string heading, CancellationToken cancellationToken)
    {
        foreach (var group in batch.GroupBy(r => r.Category, StringComparer.Ordinal))
        {
            var records = group.ToList();
            for (var offset = 0; offset < records.Count; offset += RecordsPerAuditEntry)
            {
                var chunk = records.Skip(offset).Take(RecordsPerAuditEntry).ToList();
                var lines = new List<string> { $"{heading} ({group.Key}) [{offset + 1}-{offset + chunk.Count} of {records.Count}]:" };
                lines.AddRange(chunk.Select(r => $"{r.Id} (inactive since {r.InactiveSince:dd/MM/yyyy})"));

                await LogAsync(connection, string.Join('\n', lines), AuditLogLevel.Information, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void AddCounts(Dictionary<string, int> counts, IReadOnlyDictionary<string, int> toAdd)
    {
        foreach (var (category, amount) in toAdd)
        {
            counts[category] = counts.GetValueOrDefault(category) + amount;
        }
    }

    private static string BuildSummary(bool dryRun, Dictionary<string, int> counts, int totalProcessed, TimeSpan duration)
    {
        var action = dryRun ? "identified" : "cleaned";
        var lines = new List<string>
        {
            $"Cleanup {(dryRun ? "dry run" : "process")} completed:",
            $"Total records {action}: {totalProcessed:N0}"
        };
        lines.AddRange(counts.Select(kvp => $"- {kvp.Key}: {kvp.Value:N0}"));
        lines.Add($"Total duration: {duration.TotalMinutes:N1} minutes");

        if (dryRun)
        {
            lines.Add("NOTE: This was a dry run - no records were actually changed.");
        }

        return string.Join('\n', lines);
    }

    private async Task LogAsync(IDbConnection connection, string message, AuditLogLevel level, CancellationToken cancellationToken)
    {
        switch (level)
        {
            case AuditLogLevel.Error:
                Log.Error("{CleanupName}: {Message}", _cleanupName, message);
                break;
            case AuditLogLevel.Warning:
                Log.Warning("{CleanupName}: {Message}", _cleanupName, message);
                break;
            default:
                Log.Information("{CleanupName}: {Message}", _cleanupName, message);
                break;
        }

        await _auditLogger.LogAsync(connection, _serviceType, message, level, cancellationToken).ConfigureAwait(false);
    }
}
