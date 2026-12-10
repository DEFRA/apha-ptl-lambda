using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Amazon.Lambda.Core;
using PTL.Lambda.Shared;

namespace PTL.Lambda.RemoveCustomerData;

/// <summary>
/// Retention clean-up of data inactive for 7+ years, ported from RemoveCustomerDataService.ProcessRecords
/// (proficiency-testing-2026-08-17): customers and participants are anonymized (UPDATE, blanks PII - the
/// row is kept), then lab users (introduced by the new platform) are deleted. Runs the passes in that order,
/// preserving the legacy's deliberate 300ms pause between passes.
/// </summary>
public static class RemoveCustomerDataFunction
{
    private const string CleanupName = "RemoveCustomerData";
    private static readonly TimeSpan PassDelay = TimeSpan.FromMilliseconds(300);

    // Excluded from coverage: pure delegation to the tested overload below with real collaborators,
    // which would require an actual DB connection to exercise (see README's Program.cs exclusion
    // rationale for the same class of non-testable wiring).
    [ExcludeFromCodeCoverage]
    public static Task<CleanupResult> FunctionHandler(CleanupInvocationRequest? input, ILambdaContext context) =>
        FunctionHandler(
            input,
            context,
            new SqlConnectionFactory(LambdaConfiguration.Build()),
            new SqlRecordUpdateCleanupRepository("spgInactiveCustomerData", "spdInactiveCustomerData", "Customers"),
            new SqlRecordUpdateCleanupRepository("spgInactiveParticipantData", "spdInactiveParticipantData", "Participants"),
            new SqlRecordUpdateCleanupRepository("spgInactiveLabUsers", "spdInactiveLabUsers", "Lab users"),
            new SqlAuditLogger());

    // Internal overload lets tests inject fakes for every collaborator that would otherwise need a
    // real SQL Server socket (see PTL.Lambda.RemoveCustomerData.Tests, InternalsVisibleTo below).
    // timeBudget is the budget for the WHOLE invocation, shared by all passes, so together they
    // can never run past Lambda's 15-minute timeout.
    internal static Task<CleanupResult> FunctionHandler(
        CleanupInvocationRequest? input,
        ILambdaContext context,
        IDbConnectionFactory connectionFactory,
        IBatchCleanupRepository<RecordToUpdate> customerRepository,
        IBatchCleanupRepository<RecordToUpdate> participantRepository,
        IBatchCleanupRepository<RecordToUpdate> labUserRepository,
        IAuditLogger auditLogger,
        TimeSpan? timeBudget = null) =>
        LambdaLogging.InvokeAsync(nameof(RemoveCustomerDataFunction), context, async () =>
        {
            var request = input ?? new CleanupInvocationRequest();
            var configuration = LambdaConfiguration.Build();
            var options = StartupChecks.RequireDatabaseOptions(configuration);

            DatabaseConnectivity.VerifyConnection(connectionFactory, options);

            using var connection = connectionFactory.CreateConnection();
            connection.Open();

            var totalBudget = timeBudget ?? CleanupTimeBudget.Default;
            var invocationClock = Stopwatch.StartNew();
            var serviceName = LegacyServiceType.RemoveCustomerDataService.GetDisplayName();

            (string Label, IBatchCleanupRepository<RecordToUpdate> Repository)[] passes =
            [
                ("Customers", customerRepository),
                ("Participants", participantRepository),
                ("Lab users", labUserRepository)
            ];

            var results = new List<CleanupRunResult>(passes.Length);
            for (var i = 0; i < passes.Length; i++)
            {
                if (i > 0)
                {
                    await Task.Delay(PassDelay).ConfigureAwait(false);
                }

                var engine = new BatchCleanupEngine<RecordToUpdate>(
                    $"{serviceName} ({passes[i].Label})", LegacyServiceType.RemoveCustomerDataService, passes[i].Repository, auditLogger,
                    CleanupTimeBudget.Remaining(totalBudget, invocationClock.Elapsed), auditRecordIds: true);
                results.Add(await engine.RunAsync(connection, request.BatchSize, request.DryRun, request.TestDate).ConfigureAwait(false));
            }

            var combined = Combine(results);

            return new CleanupResult(
                CleanupName,
                combined.DeferredRemainingWork ? "PartiallyCompleted" : "Completed",
                BuildMessage(request, combined),
                DateTime.UtcNow);
        });

    private static CleanupRunResult Combine(IReadOnlyList<CleanupRunResult> results)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (category, count) in results.SelectMany(r => r.Counts))
        {
            counts[category] = counts.GetValueOrDefault(category) + count;
        }

        return new CleanupRunResult(
            counts,
            results.Sum(r => r.TotalProcessed),
            TimeSpan.FromTicks(results.Sum(r => r.Duration.Ticks)),
            results.Any(r => r.DeferredRemainingWork));
    }

    private static string BuildMessage(CleanupInvocationRequest request, CleanupRunResult result)
    {
        var action = request.DryRun ? "identified" : "cleaned";
        var deferredNote = result.DeferredRemainingWork
            ? " Stopped early - the remainder is deferred to the next scheduled invocation."
            : string.Empty;

        return $"{(request.DryRun ? "[DRY RUN] " : string.Empty)}{action} {result.TotalProcessed} record(s) " +
               $"in {result.Duration.TotalSeconds:N1}s.{deferredNote}";
    }
}

