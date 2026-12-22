using AiCare.Domain;
using AiCare.Infrastructure;
using Xunit;

namespace AiCare.Tests;

public sealed class CareRetentionTests
{
    private static readonly DateTimeOffset Closure = new(2016, 2, 29, 0, 0, 0, TimeSpan.Zero);
    private static RetentionPolicy Policy => new(Guid.NewGuid(), "CareRecords", 2922, "Approved care schedule", "Review", true,
        new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero), DateTimeOffset.UtcNow, Guid.NewGuid(),
        CalendarYears: 8, StartEvent: "CareClosure", ApprovalReference: "Synthetic approval");

    [Fact]
    public void EightYearsUsesCalendarAnniversaryRatherThan2920Days()
    {
        var due = Closure.AddYears(8);
        Assert.False(CareRetention.Evaluate(Policy, "Discharged", Closure, null, null, false, due.AddTicks(-1)).ReviewEligible);
        var result = CareRetention.Evaluate(Policy, "Discharged", Closure, null, null, false, due);
        Assert.True(result.ReviewEligible);
        Assert.Equal(due, result.ReviewEligibleAt);
    }

    [Theory]
    [InlineData("Active")]
    [InlineData("Suspended")]
    [InlineData("Anonymized")]
    public void OnlyConfirmedClosedCareCanBecomeEligible(string status) =>
        Assert.False(CareRetention.Evaluate(Policy, status, Closure, null, null, false, Closure.AddYears(9)).ReviewEligible);

    [Fact]
    public void MissingClosureExpiredPolicyAndUnapprovedLegacyPolicyFailClosed()
    {
        var now = Closure.AddYears(9);
        Assert.False(CareRetention.Evaluate(Policy, "Archived", null, null, null, false, now).ReviewEligible);
        Assert.False(CareRetention.Evaluate(Policy with { ReviewDueAt = now }, "Archived", Closure, null, null, false, now).ReviewEligible);
        Assert.False(CareRetention.Evaluate(Policy with { CalendarYears = null }, "Archived", Closure, null, null, false, now).ReviewEligible);
        Assert.False(CareRetention.Evaluate(null, "Archived", Closure, null, null, false, now).ReviewEligible);
    }

    [Fact]
    public void HoldsAndResumedUseOverrideElapsedPeriod()
    {
        var now = Closure.AddYears(9);
        Assert.Equal("LegalHold", CareRetention.Evaluate(Policy, "Archived", Closure, null, null, true, now).Status);
        Assert.False(CareRetention.Evaluate(Policy, "Archived", Closure, Closure.AddDays(1), null, false, now).ReviewEligible);
        Assert.False(CareRetention.Evaluate(Policy, "Archived", Closure, null, Closure.AddDays(1), false, now).ReviewEligible);
    }
}
