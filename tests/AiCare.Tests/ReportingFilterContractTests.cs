using System.Reflection;
using AiCare.Api;
using Xunit;

namespace AiCare.Tests;

public sealed class ReportingFilterContractTests
{
    [Theory]
    [InlineData("Today")]
    [InlineData("Last 7 days")]
    [InlineData("Last 30 days")]
    [InlineData("Current month")]
    public void UiPeriodsAndBranchFilterAreRecognized(string period)
    {
        var method = typeof(ReportingComplianceController).GetMethod("TryParseFilters", BindingFlags.NonPublic | BindingFlags.Static)!;
        object?[] args = [new Dictionary<string,string> { ["period"] = period, ["branchId"] = Guid.NewGuid().ToString() }, null, null];
        Assert.True((bool)method.Invoke(null, args)!, args[2]?.ToString());
        Assert.NotNull(args[1]);
    }

    [Fact]
    public void UnknownFiltersRemainRejected()
    {
        var method = typeof(ReportingComplianceController).GetMethod("TryParseFilters", BindingFlags.NonPublic | BindingFlags.Static)!;
        object?[] args = [new Dictionary<string,string> { ["arbitrary"] = "value" }, null, null];
        Assert.False((bool)method.Invoke(null, args)!);
        Assert.Contains("Unsupported", args[2]?.ToString());
    }
}
