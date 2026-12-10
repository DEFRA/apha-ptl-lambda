using PTL.Lambda.Shared;

namespace PTL.Lambda.RemoveCustomerData;

/// <summary>
/// Ported from ProficiencyTestingRemoveCustomerDataService/Poco/RecordToUpdate.cs, extended to
/// implement ICleanupRecord. Shared by both the Customer and Participant passes - each pass's
/// stored procedures only ever return one RecordType, so Category is always consistent within a run.
/// </summary>
public sealed class RecordToUpdate : ICleanupRecord
{
    public Guid Id { get; init; }
    public DateTime InactiveDate { get; init; }
    public RecordType Type { get; init; }
    public string Identifier { get; init; } = string.Empty;

    public DateTime InactiveSince => InactiveDate;

    // Legacy result keys ("Customers"/"Participants") plus "Lab users". Used for dry-run counts too, so dry-run and live
    // runs report under the same keys - SqlRecordUpdateCleanupRepository reports the same strings for live runs.
    public string Category => Type switch
    {
        RecordType.Customer => "Customers",
        RecordType.Participant => "Participants",
        RecordType.LabUser => "Lab users",
        _ => Type.ToString()
    };
}
