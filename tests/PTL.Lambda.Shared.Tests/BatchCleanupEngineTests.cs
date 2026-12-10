using PTL.Lambda.TestKit;

namespace PTL.Lambda.Shared.Tests;

public class BatchCleanupEngineTests
{
    private static readonly DateTime ReferenceDate = new(2026, 10, 12, 0, 0, 0, DateTimeKind.Utc);
    private const LegacyServiceType ServiceType = LegacyServiceType.DeleteAttachmentsService;

    [Fact]
    public async Task RunAsync_ReturnsEmptyResult_WhenNoRecordsFound()
    {
        var repository = new FakeBatchCleanupRepository<FakeCleanupRecord>([]);
        var auditLogger = new FakeAuditLogger();
        var engine = new BatchCleanupEngine<FakeCleanupRecord>("Test Cleanup", ServiceType, repository, auditLogger);

        var result = await engine.RunAsync(new FakeDbConnection(), batchSize: 1000, dryRun: false, testDate: ReferenceDate);

        Assert.Empty(result.Counts);
        Assert.Equal(0, result.TotalProcessed);
        Assert.False(result.DeferredRemainingWork);
        Assert.Contains(auditLogger.Entries, e => e.Message.Contains("Starting", StringComparison.Ordinal));
        Assert.Contains(auditLogger.Entries, e => e.Message.Contains("Total records cleaned: 0", StringComparison.Ordinal));
        Assert.All(auditLogger.Entries, e => Assert.Equal(ServiceType, e.ServiceType));
    }

    [Fact]
    public async Task RunAsync_ProcessesSingleBatch_AndCommitsTransaction()
    {
        var batch = new List<FakeCleanupRecord>
        {
            new(Guid.NewGuid(), ReferenceDate.AddYears(-8), "Internal"),
            new(Guid.NewGuid(), ReferenceDate.AddYears(-9), "External")
        };
        var repository = new FakeBatchCleanupRepository<FakeCleanupRecord>([batch]);
        var auditLogger = new FakeAuditLogger();
        var connection = new FakeDbConnection();
        var engine = new BatchCleanupEngine<FakeCleanupRecord>("Test Cleanup", ServiceType, repository, auditLogger);

        var result = await engine.RunAsync(connection, batchSize: 1000, dryRun: false, testDate: ReferenceDate);

        Assert.Equal(1, result.Counts["Internal"]);
        Assert.Equal(1, result.Counts["External"]);
        Assert.Equal(2, result.TotalProcessed);
        Assert.False(result.DeferredRemainingWork);
        Assert.Single(connection.Transactions);
        Assert.True(connection.Transactions[0].Committed);
        Assert.False(connection.Transactions[0].RolledBack);
    }

    [Fact]
    public async Task RunAsync_ProcessesMultipleBatches_UntilEmpty_AndExcludesEarlierIds()
    {
        var firstId = Guid.NewGuid();
        var firstBatch = new List<FakeCleanupRecord> { new(firstId, ReferenceDate.AddYears(-8), "Internal") };
        var secondBatch = new List<FakeCleanupRecord> { new(Guid.NewGuid(), ReferenceDate.AddYears(-8), "Internal") };
        var repository = new FakeBatchCleanupRepository<FakeCleanupRecord>([firstBatch, secondBatch]);
        var engine = new BatchCleanupEngine<FakeCleanupRecord>("Test Cleanup", ServiceType, repository, new FakeAuditLogger());

        var result = await engine.RunAsync(new FakeDbConnection(), batchSize: 1000, dryRun: false, testDate: ReferenceDate);

        Assert.Equal(2, result.Counts["Internal"]);
        Assert.Equal(3, repository.GetBatchCallCount); // two batches + the final empty call that stops the loop
        Assert.Empty(repository.ExcludedIdsSeenPerCall[0]);
        Assert.Contains(firstId, repository.ExcludedIdsSeenPerCall[1]);
    }

    [Fact]
    public async Task RunAsync_DryRun_NeverAppliesOrCommits_ButCountsAndSamplesRecords()
    {
        var batch = Enumerable.Range(0, 7)
            .Select(i => new FakeCleanupRecord(Guid.NewGuid(), ReferenceDate.AddYears(-7 - i), "Internal"))
            .ToList();
        var repository = new FakeBatchCleanupRepository<FakeCleanupRecord>([batch]);
        var auditLogger = new FakeAuditLogger();
        var connection = new FakeDbConnection();
        var engine = new BatchCleanupEngine<FakeCleanupRecord>("Test Cleanup", ServiceType, repository, auditLogger);

        var result = await engine.RunAsync(connection, batchSize: 1000, dryRun: true, testDate: ReferenceDate);

        Assert.Equal(7, result.Counts["Internal"]);
        Assert.Equal(0, repository.ApplyBatchCallCount);
        Assert.Empty(connection.Transactions);
        Assert.Contains(auditLogger.Entries, e => e.Message.Contains("Breakdown by years inactive", StringComparison.Ordinal));
        Assert.Contains(auditLogger.Entries, e => e.Message.Contains("dry run", StringComparison.Ordinal));
        // Every identified record is listed (not a 5-row sample), each ID exactly once.
        var listed = string.Join('\n', auditLogger.Entries.Where(e => e.Message.StartsWith("IDs identified (DRY RUN)", StringComparison.Ordinal)).Select(e => e.Message));
        Assert.All(batch, r => Assert.Contains(r.Id.ToString(), listed, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_DryRun_SplitsLargeLists_IntoChunksPerCategory()
    {
        var batch = Enumerable.Range(0, 1200)
            .Select(_ => new FakeCleanupRecord(Guid.NewGuid(), ReferenceDate.AddYears(-8), "Internal"))
            .Concat([new FakeCleanupRecord(Guid.NewGuid(), ReferenceDate.AddYears(-8), "External")])
            .ToList();
        var auditLogger = new FakeAuditLogger();
        var engine = new BatchCleanupEngine<FakeCleanupRecord>(
            "Test Cleanup", ServiceType, new FakeBatchCleanupRepository<FakeCleanupRecord>([batch]), auditLogger);

        await engine.RunAsync(new FakeDbConnection(), batchSize: 1000, dryRun: true, testDate: ReferenceDate);

        var headings = auditLogger.Entries
            .Select(e => e.Message.Split('\n')[0])
            .Where(m => m.StartsWith("IDs identified", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(
            [
                "IDs identified (DRY RUN) (Internal) [1-500 of 1200]:",
                "IDs identified (DRY RUN) (Internal) [501-1000 of 1200]:",
                "IDs identified (DRY RUN) (Internal) [1001-1200 of 1200]:",
                "IDs identified (DRY RUN) (External) [1-1 of 1]:"
            ],
            headings);
    }

    [Fact]
    public async Task RunAsync_LiveRun_WritesIdsToAuditLogBeforeApplying_WhenAuditRecordIdsIsOn()
    {
        var record = new FakeCleanupRecord(Guid.NewGuid(), ReferenceDate.AddYears(-8), "Internal");
        var repository = new FakeBatchCleanupRepository<FakeCleanupRecord>([[record]]) { ThrowOnApply = true };
        var auditLogger = new FakeAuditLogger();
        var engine = new BatchCleanupEngine<FakeCleanupRecord>(
            "Test Cleanup", ServiceType, repository, auditLogger, auditRecordIds: true);

        // The apply fails, yet the IDs were already recorded - that is the point of writing them first.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => engine.RunAsync(new FakeDbConnection(), batchSize: 1000, dryRun: false, testDate: ReferenceDate));

        Assert.Contains(auditLogger.Entries, e =>
            e.Message.StartsWith("IDs being processed (Internal) [1-1 of 1]:", StringComparison.Ordinal)
            && e.Message.Contains(record.Id.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_LiveRun_DoesNotListIds_ByDefault()
    {
        var batch = new List<FakeCleanupRecord> { new(Guid.NewGuid(), ReferenceDate.AddYears(-8), "Internal") };
        var auditLogger = new FakeAuditLogger();
        var engine = new BatchCleanupEngine<FakeCleanupRecord>(
            "Test Cleanup", ServiceType, new FakeBatchCleanupRepository<FakeCleanupRecord>([batch]), auditLogger);

        await engine.RunAsync(new FakeDbConnection(), batchSize: 1000, dryRun: false, testDate: ReferenceDate);

        Assert.DoesNotContain(auditLogger.Entries, e => e.Message.StartsWith("IDs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_RollsBackTransaction_AndRethrows_WhenApplyFails()
    {
        var batch = new List<FakeCleanupRecord> { new(Guid.NewGuid(), ReferenceDate.AddYears(-8), "Internal") };
        var repository = new FakeBatchCleanupRepository<FakeCleanupRecord>([batch]) { ThrowOnApply = true };
        var connection = new FakeDbConnection();
        var engine = new BatchCleanupEngine<FakeCleanupRecord>("Test Cleanup", ServiceType, repository, new FakeAuditLogger());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => engine.RunAsync(connection, batchSize: 1000, dryRun: false, testDate: ReferenceDate));

        Assert.Equal("Simulated apply failure.", exception.Message);
        Assert.Single(connection.Transactions);
        Assert.True(connection.Transactions[0].RolledBack);
        Assert.False(connection.Transactions[0].Committed);
    }

    [Fact]
    public async Task RunAsync_StillRethrowsOriginalException_WhenRollbackItselfFails()
    {
        var batch = new List<FakeCleanupRecord> { new(Guid.NewGuid(), ReferenceDate.AddYears(-8), "Internal") };
        var repository = new FakeBatchCleanupRepository<FakeCleanupRecord>([batch]) { ThrowOnApply = true };
        var connection = new FakeDbConnection(throwOnRollback: true);
        var engine = new BatchCleanupEngine<FakeCleanupRecord>("Test Cleanup", ServiceType, repository, new FakeAuditLogger());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => engine.RunAsync(connection, batchSize: 1000, dryRun: false, testDate: ReferenceDate));

        Assert.Equal("Simulated apply failure.", exception.Message);
    }

    [Fact]
    public async Task RunAsync_StopsEarly_AndDefersRemainingWork_WhenTimeBudgetIsExceeded()
    {
        var repository = new FakeBatchCleanupRepository<FakeCleanupRecord>([[new FakeCleanupRecord(Guid.NewGuid(), ReferenceDate, "Internal")]]);
        var auditLogger = new FakeAuditLogger();
        var engine = new BatchCleanupEngine<FakeCleanupRecord>("Test Cleanup", ServiceType, repository, auditLogger, timeBudget: TimeSpan.Zero);

        var result = await engine.RunAsync(new FakeDbConnection(), batchSize: 1000, dryRun: false, testDate: ReferenceDate);

        Assert.True(result.DeferredRemainingWork);
        Assert.Equal(0, repository.GetBatchCallCount);
        Assert.Contains(auditLogger.Entries, e => e.Level == AuditLogLevel.Warning && e.Message.Contains("deferred", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_WritesErrorAndRollbackEntriesToAuditLog_WhenApplyFails()
    {
        var batch = new List<FakeCleanupRecord> { new(Guid.NewGuid(), ReferenceDate.AddYears(-8), "Internal") };
        var repository = new FakeBatchCleanupRepository<FakeCleanupRecord>([batch]) { ThrowOnApply = true };
        var auditLogger = new FakeAuditLogger();
        var engine = new BatchCleanupEngine<FakeCleanupRecord>("Test Cleanup", ServiceType, repository, auditLogger);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => engine.RunAsync(new FakeDbConnection(), batchSize: 1000, dryRun: false, testDate: ReferenceDate));

        Assert.Contains(auditLogger.Entries, e =>
            e.Level == AuditLogLevel.Warning && e.Message.Contains("Transaction rolled back. Original error: Simulated apply failure.", StringComparison.Ordinal));
        Assert.Contains(auditLogger.Entries, e =>
            e.Level == AuditLogLevel.Error && e.Message.StartsWith("Error during cleanup process: Simulated apply failure.", StringComparison.Ordinal));
        Assert.All(auditLogger.Entries, e => Assert.Equal(ServiceType, e.ServiceType));
    }

    [Fact]
    public async Task RunAsync_WritesRollbackFailureToAuditLog_WhenRollbackItselfFails()
    {
        var batch = new List<FakeCleanupRecord> { new(Guid.NewGuid(), ReferenceDate.AddYears(-8), "Internal") };
        var repository = new FakeBatchCleanupRepository<FakeCleanupRecord>([batch]) { ThrowOnApply = true };
        var auditLogger = new FakeAuditLogger();
        var engine = new BatchCleanupEngine<FakeCleanupRecord>("Test Cleanup", ServiceType, repository, auditLogger);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => engine.RunAsync(new FakeDbConnection(throwOnRollback: true), batchSize: 1000, dryRun: false, testDate: ReferenceDate));

        Assert.Contains(auditLogger.Entries, e =>
            e.Level == AuditLogLevel.Error && e.Message.StartsWith("Failed to rollback transaction.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_RethrowsOriginalException_WhenWritingTheFailureAuditEntryAlsoFails()
    {
        var batch = new List<FakeCleanupRecord> { new(Guid.NewGuid(), ReferenceDate.AddYears(-8), "Internal") };
        var repository = new FakeBatchCleanupRepository<FakeCleanupRecord>([batch]) { ThrowOnApply = true };
        var engine = new BatchCleanupEngine<FakeCleanupRecord>("Test Cleanup", ServiceType, repository, new FailOnErrorAuditLogger());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => engine.RunAsync(new FakeDbConnection(), batchSize: 1000, dryRun: false, testDate: ReferenceDate));

        Assert.Equal("Simulated apply failure.", exception.Message);
    }

    [Fact]
    public async Task RunAsync_WritesErrorToAuditLog_WhenFetchingABatchFails()
    {
        var auditLogger = new FakeAuditLogger();
        var engine = new BatchCleanupEngine<FakeCleanupRecord>("Test Cleanup", ServiceType, new ThrowingFetchRepository(), auditLogger);

        await Assert.ThrowsAsync<TimeoutException>(
            () => engine.RunAsync(new FakeDbConnection(), batchSize: 1000, dryRun: false, testDate: ReferenceDate));

        Assert.Contains(auditLogger.Entries, e =>
            e.Level == AuditLogLevel.Error && e.Message.StartsWith("Error during cleanup process: fetch timed out", StringComparison.Ordinal));
    }

    [Fact]
    public void CleanupTimeBudget_Remaining_SubtractsElapsedTime_AndNeverGoesNegative()
    {
        var total = TimeSpan.FromMinutes(12);

        Assert.Equal(TimeSpan.FromMinutes(9), CleanupTimeBudget.Remaining(total, TimeSpan.FromMinutes(3)));
        Assert.Equal(TimeSpan.Zero, CleanupTimeBudget.Remaining(total, total));
        Assert.Equal(TimeSpan.Zero, CleanupTimeBudget.Remaining(total, TimeSpan.FromMinutes(20)));
    }

    private sealed class FailOnErrorAuditLogger : IAuditLogger
    {
        public Task LogAsync(
            System.Data.IDbConnection connection, LegacyServiceType serviceType, string message, AuditLogLevel level,
            CancellationToken cancellationToken = default) =>
            level == AuditLogLevel.Error ? throw new InvalidOperationException("audit write failed") : Task.CompletedTask;
    }

    private sealed class ThrowingFetchRepository : IBatchCleanupRepository<FakeCleanupRecord>
    {
        public Task<IReadOnlyList<FakeCleanupRecord>> GetBatchAsync(
            System.Data.IDbConnection connection, int batchSize, DateTime referenceDate, IReadOnlySet<Guid> excludedIds,
            CancellationToken cancellationToken = default) =>
            throw new TimeoutException("fetch timed out");

        public Task<IReadOnlyDictionary<string, int>> ApplyBatchAsync(
            System.Data.IDbConnection connection, System.Data.IDbTransaction transaction, IReadOnlyList<FakeCleanupRecord> batch,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task RunAsync_SkipsEntirely_WhenTestDateIsFutureAndNotDryRun()
    {
        var repository = new FakeBatchCleanupRepository<FakeCleanupRecord>([[new FakeCleanupRecord(Guid.NewGuid(), ReferenceDate, "Internal")]]);
        var auditLogger = new FakeAuditLogger();
        var engine = new BatchCleanupEngine<FakeCleanupRecord>("Test Cleanup", ServiceType, repository, auditLogger);

        var result = await engine.RunAsync(
            new FakeDbConnection(), batchSize: 1000, dryRun: false, testDate: DateTime.UtcNow.AddDays(1));

        Assert.Empty(result.Counts);
        Assert.Equal(0, repository.GetBatchCallCount);
        Assert.Empty(auditLogger.Entries);
    }

    [Fact]
    public async Task RunAsync_RunsNormally_WhenTestDateIsFutureButDryRun()
    {
        var repository = new FakeBatchCleanupRepository<FakeCleanupRecord>([[new FakeCleanupRecord(Guid.NewGuid(), ReferenceDate, "Internal")]]);
        var engine = new BatchCleanupEngine<FakeCleanupRecord>("Test Cleanup", ServiceType, repository, new FakeAuditLogger());

        var result = await engine.RunAsync(
            new FakeDbConnection(), batchSize: 1000, dryRun: true, testDate: DateTime.UtcNow.AddDays(1));

        Assert.Equal(1, result.Counts["Internal"]);
    }

    [Fact]
    public async Task RunAsync_Throws_WhenConnectionIsNull()
    {
        var engine = new BatchCleanupEngine<FakeCleanupRecord>(
            "Test Cleanup", ServiceType, new FakeBatchCleanupRepository<FakeCleanupRecord>([]), new FakeAuditLogger());

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => engine.RunAsync(null!, batchSize: 1000, dryRun: false));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task RunAsync_Throws_WhenBatchSizeIsNotPositive(int batchSize)
    {
        var engine = new BatchCleanupEngine<FakeCleanupRecord>(
            "Test Cleanup", ServiceType, new FakeBatchCleanupRepository<FakeCleanupRecord>([]), new FakeAuditLogger());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => engine.RunAsync(new FakeDbConnection(), batchSize, dryRun: false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void Constructor_Throws_WhenCleanupNameIsNullOrWhiteSpace(string? cleanupName) =>
        Assert.ThrowsAny<ArgumentException>(
            () => new BatchCleanupEngine<FakeCleanupRecord>(cleanupName!, ServiceType, new FakeBatchCleanupRepository<FakeCleanupRecord>([]), new FakeAuditLogger()));

    [Fact]
    public void Constructor_Throws_WhenRepositoryIsNull() =>
        Assert.Throws<ArgumentNullException>(
            () => new BatchCleanupEngine<FakeCleanupRecord>("Test Cleanup", ServiceType, null!, new FakeAuditLogger()));

    [Fact]
    public void Constructor_Throws_WhenAuditLoggerIsNull() =>
        Assert.Throws<ArgumentNullException>(
            () => new BatchCleanupEngine<FakeCleanupRecord>("Test Cleanup", ServiceType, new FakeBatchCleanupRepository<FakeCleanupRecord>([]), null!));
}

