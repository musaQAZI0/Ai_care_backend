using AiCare.Domain;

namespace AiCare.Infrastructure;

public sealed record CareRetentionResult(string Status, DateTimeOffset? ReviewEligibleAt)
{
    public bool ReviewEligible => Status == "ReviewEligible";
}

/// <summary>Retention expiry permits review, never automatic disposal.</summary>
public static class CareRetention
{
    public static CareRetentionResult Evaluate(RetentionPolicy? policy, string personStatus,
        DateTimeOffset? dischargedAt, DateTimeOffset? admittedAt, DateTimeOffset? lastOperationalUse,
        bool holdActive, DateTimeOffset now)
    {
        if (holdActive) return new("LegalHold", null);
        if (policy is null || !policy.IsActive || policy.ReviewDueAt <= now ||
            policy.CalendarYears is not (>= 1 and <= 100) || policy.StartEvent != "CareClosure" ||
            policy.DispositionAction != "Review" || string.IsNullOrWhiteSpace(policy.ApprovalReference))
            return new("PolicyUnavailable", null);
        if (!string.Equals(personStatus, "Discharged", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(personStatus, "Archived", StringComparison.OrdinalIgnoreCase))
            return new("Operational", null);
        if (dischargedAt is null || dischargedAt > now || dischargedAt.Value.Year + policy.CalendarYears.Value > 9999)
            return new("ClosureUnverified", null);
        if ((admittedAt is not null && admittedAt > dischargedAt) ||
            (lastOperationalUse is not null && lastOperationalUse > dischargedAt))
            return new("OperationalUseAfterClosure", null);
        // UTC anniversary semantics are explicit; leap-day closure anniversaries use Feb 28.
        var due = dischargedAt.Value.ToUniversalTime().AddYears(policy.CalendarYears.Value);
        return new(due <= now ? "ReviewEligible" : "Retained", due);
    }
}
