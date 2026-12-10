namespace PTL.Lambda.Shared;

/// <summary>
/// Mirrors ProficiencyTestingServiceObjects.ServiceTypeEnum's exact integer values.
/// tblDeletionLog.fldService (via spInsertDeletionLog) is an INT column, not a free-text name - these
/// values must stay numerically identical to the legacy enum for audit-log continuity.
/// </summary>
public enum LegacyServiceType
{
    DeleteConsultantService = 1,
    RemoveCustomerDataService = 2,
    DeleteAttachmentsService = 3
}

public static class LegacyServiceTypeExtensions
{
    /// <summary>The legacy ServiceTypeEnum [Display(Name)] text, used in audit messages so they read exactly as before.</summary>
    public static string GetDisplayName(this LegacyServiceType serviceType) => serviceType switch
    {
        LegacyServiceType.DeleteConsultantService => "Delete Consultant Service",
        LegacyServiceType.RemoveCustomerDataService => "Remove Customer Data Service",
        LegacyServiceType.DeleteAttachmentsService => "Delete Attachments Service",
        _ => serviceType.ToString()
    };
}
