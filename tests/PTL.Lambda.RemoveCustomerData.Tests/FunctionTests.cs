using Amazon.Lambda.TestUtilities;
using PTL.Lambda.RemoveCustomerData;
using PTL.Lambda.Shared;
using PTL.Lambda.TestKit;

namespace PTL.Lambda.RemoveCustomerData.Tests;

public class FunctionTests
{
    private static readonly DateTime ReferenceDate = new(2026, 10, 12, 0, 0, 0, DateTimeKind.Utc);

    public FunctionTests()
    {
        Environment.SetEnvironmentVariable("Database__Host", "db-host,1433");
        Environment.SetEnvironmentVariable("Database__Name", "PtlLambda");
        Environment.SetEnvironmentVariable("Database__User", "svc-user");
        Environment.SetEnvironmentVariable("Database__Password", "svc-password");
        Environment.SetEnvironmentVariable("Database__TrustServerCertificate", "true");
    }

    private static List<RecordToUpdate> CustomerBatch() =>
    [
        new() { Id = Guid.NewGuid(), Type = RecordType.Customer, InactiveDate = ReferenceDate.AddYears(-8), Identifier = "CUST-1" }
    ];

    private static List<RecordToUpdate> ParticipantBatch() =>
    [
        new() { Id = Guid.NewGuid(), Type = RecordType.Participant, InactiveDate = ReferenceDate.AddYears(-9), Identifier = "PART-1" }
    ];

    private static List<RecordToUpdate> LabUserBatch() =>
    [
        new() { Id = Guid.NewGuid(), Type = RecordType.LabUser, InactiveDate = ReferenceDate.AddYears(-7) }
    ];

    private static FakeBatchCleanupRepository<RecordToUpdate> Repository(List<RecordToUpdate> batch) => new([batch]);

    private static RemoveCustomerDataRepositories Repositories(
        IBatchCleanupRepository<RecordToUpdate> customers,
        IBatchCleanupRepository<RecordToUpdate> participants,
        IBatchCleanupRepository<RecordToUpdate> labUsers) => new(customers, participants, labUsers);

    [Fact]
    public async Task FunctionHandler_CleansAllThreePasses_OnDefaultScheduledInvocation()
    {
        var connectionFactory = new FakeDbConnectionFactory();
        var context = new TestLambdaContext();

        var result = await RemoveCustomerDataFunction.FunctionHandler(
            input: null, context, connectionFactory,
            Repositories(Repository(CustomerBatch()), Repository(ParticipantBatch()), Repository(LabUserBatch())),
            new FakeAuditLogger());

        Assert.Equal("RemoveCustomerData", result.Service);
        Assert.Equal("Completed", result.Status);
        Assert.Contains("cleaned 3 record(s)", result.Message, StringComparison.Ordinal);
        Assert.Equal(3, connectionFactory.LastConnection!.Transactions.Count);
        Assert.All(connectionFactory.LastConnection.Transactions, t => Assert.True(t.Committed));
    }

    [Fact]
    public async Task FunctionHandler_ReportsDryRun_WithoutCommittingAnyTransaction()
    {
        var connectionFactory = new FakeDbConnectionFactory();
        var context = new TestLambdaContext();

        var result = await RemoveCustomerDataFunction.FunctionHandler(
            new CleanupInvocationRequest(DryRun: true), context, connectionFactory,
            Repositories(Repository(CustomerBatch()), Repository(ParticipantBatch()), Repository(LabUserBatch())), new FakeAuditLogger());

        Assert.Equal("Completed", result.Status);
        Assert.StartsWith("[DRY RUN] identified 3 record(s)", result.Message, StringComparison.Ordinal);
        Assert.Empty(connectionFactory.LastConnection!.Transactions);
    }

    [Fact]
    public async Task FunctionHandler_Throws_WhenConnectionFails()
    {
        var context = new TestLambdaContext();
        var connectionFactory = new FakeDbConnectionFactory(throwOnOpen: true);

        await Assert.ThrowsAsync<LambdaInvocationException>(
            () => RemoveCustomerDataFunction.FunctionHandler(
                input: null, context, connectionFactory,
                Repositories(
                    new FakeBatchCleanupRepository<RecordToUpdate>([]),
                    new FakeBatchCleanupRepository<RecordToUpdate>([]),
                    new FakeBatchCleanupRepository<RecordToUpdate>([])),
                new FakeAuditLogger()));
    }

    [Fact]
    public async Task FunctionHandler_SharesOneTimeBudgetAcrossAllPasses_AndReportsPartialCompletion()
    {
        var customerRepository = new SlowEmptyRepository(TimeSpan.FromMilliseconds(400));
        var participantRepository = Repository(ParticipantBatch());
        var labUserRepository = Repository(LabUserBatch());
        var auditLogger = new FakeAuditLogger();

        // Pass 1 starts inside the 300ms budget but takes 400ms, so by the time the later passes start the one shared
        // budget is spent. Had each pass been given its own 300ms, passes 2 and 3 would each fetch a batch.
        var result = await RemoveCustomerDataFunction.FunctionHandler(
            input: null, new TestLambdaContext(), new FakeDbConnectionFactory(),
            Repositories(customerRepository, participantRepository, labUserRepository),
            auditLogger, timeBudget: TimeSpan.FromMilliseconds(300));

        Assert.Equal(1, customerRepository.GetBatchCallCount);
        Assert.Equal(0, participantRepository.GetBatchCallCount);
        Assert.Equal(0, labUserRepository.GetBatchCallCount);
        Assert.Equal("PartiallyCompleted", result.Status);
        Assert.Equal(2, auditLogger.Entries.Count(e => e.Level == AuditLogLevel.Warning && e.Message.Contains("deferred", StringComparison.Ordinal)));
    }

    private sealed class SlowEmptyRepository(TimeSpan delay) : IBatchCleanupRepository<RecordToUpdate>
    {
        public int GetBatchCallCount { get; private set; }

        public async Task<IReadOnlyList<RecordToUpdate>> GetBatchAsync(
            System.Data.IDbConnection connection, int batchSize, DateTime referenceDate, IReadOnlySet<Guid> excludedIds,
            CancellationToken cancellationToken = default)
        {
            GetBatchCallCount++;
            await Task.Delay(delay, cancellationToken);
            return [];
        }

        public Task<IReadOnlyDictionary<string, int>> ApplyBatchAsync(
            System.Data.IDbConnection connection, System.Data.IDbTransaction transaction, IReadOnlyList<RecordToUpdate> batch,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task FunctionHandler_AuditMessages_UseTheLegacyServiceNameAndPassLabel()
    {
        var auditLogger = new FakeAuditLogger();

        await RemoveCustomerDataFunction.FunctionHandler(
            input: null, new TestLambdaContext(), new FakeDbConnectionFactory(),
            Repositories(Repository(CustomerBatch()), Repository(ParticipantBatch()), Repository(LabUserBatch())), auditLogger);

        Assert.Contains(auditLogger.Entries, e => e.Message == "Starting Remove Customer Data Service (Customers) cleanup process");
        Assert.Contains(auditLogger.Entries, e => e.Message == "Starting Remove Customer Data Service (Participants) cleanup process");
        Assert.Contains(auditLogger.Entries, e => e.Message == "Starting Remove Customer Data Service (Lab users) cleanup process");
    }

    [Fact]
    public async Task FunctionHandler_AuditsTheIdsOfEveryRecordItCleans_OnLiveRuns()
    {
        var customers = CustomerBatch();
        var participants = ParticipantBatch();
        var labUsers = LabUserBatch();
        var auditLogger = new FakeAuditLogger();

        await RemoveCustomerDataFunction.FunctionHandler(
            input: null, new TestLambdaContext(), new FakeDbConnectionFactory(),
            Repositories(Repository(customers), Repository(participants), Repository(labUsers)), auditLogger);

        AssertIdsAudited(auditLogger, "Customers", customers[0].Id);
        AssertIdsAudited(auditLogger, "Participants", participants[0].Id);
        AssertIdsAudited(auditLogger, "Lab users", labUsers[0].Id);
    }

    private static void AssertIdsAudited(FakeAuditLogger auditLogger, string category, Guid id) =>
        Assert.Contains(auditLogger.Entries, e =>
            e.Message.StartsWith($"IDs being processed ({category})", StringComparison.Ordinal)
            && e.Message.Contains(id.ToString(), StringComparison.Ordinal));

    [Fact]
    public async Task FunctionHandler_Throws_AndNeverRunsLaterPasses_WhenAnEarlierPassFails()
    {
        var connectionFactory = new FakeDbConnectionFactory();
        var customerRepository = new FakeBatchCleanupRepository<RecordToUpdate>([CustomerBatch()]) { ThrowOnApply = true };
        var participantRepository = Repository(ParticipantBatch());
        var labUserRepository = Repository(LabUserBatch());
        var context = new TestLambdaContext();

        await Assert.ThrowsAsync<LambdaInvocationException>(
            () => RemoveCustomerDataFunction.FunctionHandler(
                input: null, context, connectionFactory,
                Repositories(customerRepository, participantRepository, labUserRepository), new FakeAuditLogger()));

        Assert.True(connectionFactory.LastConnection!.Transactions[0].RolledBack);
        Assert.Equal(0, participantRepository.GetBatchCallCount);
        Assert.Equal(0, labUserRepository.GetBatchCallCount);
    }
}

