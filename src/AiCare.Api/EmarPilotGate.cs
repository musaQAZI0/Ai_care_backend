namespace AiCare.Api;

public static class EmarPilotGate
{
    public static bool IsEnabledForBranch(IConfiguration configuration, Guid branchId)
    {
        if (!configuration.GetValue<bool>("MedicationSafety:EmarProductionEnabled")) return false;
        var configured = configuration["MedicationSafety:PilotBranchId"];
        return Guid.TryParse(configured, out var pilotBranchId) &&
               pilotBranchId != Guid.Empty &&
               pilotBranchId == branchId;
    }

    public static bool IsSyntheticUatEnabled(IConfiguration configuration, string environmentName, Guid organizationId, Guid branchId)
    {
        if (!string.Equals(environmentName, "Staging", StringComparison.OrdinalIgnoreCase) ||
            !configuration.GetValue<bool>("MedicationSafety:UatSimulationEnabled")) return false;
        return Guid.TryParse(configuration["MedicationSafety:UatOrganizationId"], out var configuredOrganization) &&
               configuredOrganization != Guid.Empty && configuredOrganization == organizationId &&
               Guid.TryParse(configuration["MedicationSafety:UatBranchId"], out var configuredBranch) &&
               configuredBranch != Guid.Empty && configuredBranch == branchId;
    }

    public static bool IsEnabledForScope(IConfiguration configuration, string environmentName, Guid organizationId, Guid branchId) =>
        IsEnabledForBranch(configuration, branchId) ||
        IsSyntheticUatEnabled(configuration, environmentName, organizationId, branchId);
}
