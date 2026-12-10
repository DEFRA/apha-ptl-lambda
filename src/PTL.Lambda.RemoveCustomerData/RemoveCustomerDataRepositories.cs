using PTL.Lambda.Shared;

namespace PTL.Lambda.RemoveCustomerData;

/// <summary>
/// The repository for each Remove Customer Data pass, run in this order: Customers, Participants, Lab users.
/// Grouped into one parameter to stay under SonarCloud's S107 max-parameter-count rule.
/// </summary>
public sealed record RemoveCustomerDataRepositories(
    IBatchCleanupRepository<RecordToUpdate> Customers,
    IBatchCleanupRepository<RecordToUpdate> Participants,
    IBatchCleanupRepository<RecordToUpdate> LabUsers);
