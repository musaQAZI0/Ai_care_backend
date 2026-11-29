using System.Text.Json;
using AiCare.Domain;
using Xunit;

namespace AiCare.Tests;

public sealed class VisitStatusSerializationTests
{
    [Theory]
    [InlineData(VisitStatus.Scheduled, "Scheduled", 0)]
    [InlineData(VisitStatus.InProgress, "InProgress", 1)]
    [InlineData(VisitStatus.Completed, "Completed", 2)]
    [InlineData(VisitStatus.Cancelled, "Cancelled", 3)]
    [InlineData(VisitStatus.Missed, "Missed", 4)]
    public void StatusWritesReadableNamesAndAcceptsNamedAndLegacyNumericInputs(VisitStatus value, string name, int legacy)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.Equal($"\"{name}\"", JsonSerializer.Serialize(value, options));
        Assert.Equal(value, JsonSerializer.Deserialize<VisitStatus>($"\"{name}\"", options));
        Assert.Equal(value, JsonSerializer.Deserialize<VisitStatus>(legacy.ToString(), options));
        var visit = new Visit(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow,
            "Synthetic status contract", 30, "", value, null, null, null, null, null, null);
        using var response = JsonDocument.Parse(JsonSerializer.Serialize(new { visit }, options));
        Assert.Equal(name, response.RootElement.GetProperty("visit").GetProperty("status").GetString());
    }
}
