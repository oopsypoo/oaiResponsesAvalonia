using oaiResponsesAvalonia.Data;

namespace ImageInspector.Tests;

public sealed class DeveloperToolActivityItemTests
{
    [Fact]
    public void GetTarget_ReturnsAiImageCommand()
    {
        string command = "convert frame.png --format webp";
        string arguments = System.Text.Json.JsonSerializer.Serialize(new { command });

        Assert.Equal(command, DeveloperToolActivityItem.GetTarget(arguments));
    }
}
