namespace PTL.Lambda.DeleteConsultant;

/// <summary>Ported from ProficiencyTestingDeleteConsultantService/Poco/ConsultantType.cs verbatim.</summary>
public enum ConsultantType
{
    Internal = 1,
    External = 2
}

internal static class ConsultantTypeExtensions
{
    /// <summary>Legacy result keys ("Internal consultants"/"External consultants") - shared by dry-run and live counts.</summary>
    public static string ToCategory(this ConsultantType type) => type switch
    {
        ConsultantType.Internal => "Internal consultants",
        ConsultantType.External => "External consultants",
        _ => type.ToString()
    };
}
