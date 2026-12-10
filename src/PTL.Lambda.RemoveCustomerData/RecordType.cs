namespace PTL.Lambda.RemoveCustomerData;

/// <summary>Ported from ProficiencyTestingRemoveCustomerDataService/Poco/RecordType.cs verbatim.</summary>
public enum RecordType
{
    Customer = 1,
    Participant = 2,
    // New platform: lab users (tblLabUser) - deleted, not anonymised, once inactive for 7 years. Not in the legacy enum.
    LabUser = 3
}
