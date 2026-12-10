namespace PTL.Lambda.Shared.Tests;

public class LegacyServiceTypeTests
{
    [Theory]
    [InlineData(LegacyServiceType.DeleteConsultantService, "Delete Consultant Service")]
    [InlineData(LegacyServiceType.RemoveCustomerDataService, "Remove Customer Data Service")]
    [InlineData(LegacyServiceType.DeleteAttachmentsService, "Delete Attachments Service")]
    public void GetDisplayName_ReturnsTheLegacyDisplayText(LegacyServiceType serviceType, string expected) =>
        Assert.Equal(expected, serviceType.GetDisplayName());

    [Fact]
    public void GetDisplayName_FallsBackToTheEnumName_ForUnknownValues() =>
        Assert.Equal("99", ((LegacyServiceType)99).GetDisplayName());
}
