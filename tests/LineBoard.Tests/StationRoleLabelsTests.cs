using LineBoard.Core.ViewModels;

namespace LineBoard.Tests;

public class StationRoleLabelsTests
{
    [Theory]
    [InlineData("Expo", "EXPO")]
    [InlineData(" expo ", "EXPO")]
    [InlineData("Kitchen", "KITCHEN")]
    [InlineData("", "KITCHEN")]
    public void Name_NormalizesRoleForEveryHeader(string role, string expected) =>
        Assert.Equal(expected, StationRoleLabels.Name(role));

    [Fact]
    public void ApprovedHybridHeaderCopy_UsesSameRoleEverywhere()
    {
        Assert.Equal("STATION: EXPO", StationRoleLabels.Header("Expo"));
        Assert.Equal("EXPO • SERVICE ONLINE • 3 OPEN", StationRoleLabels.ServiceSummary("Expo", 3));
    }
}
