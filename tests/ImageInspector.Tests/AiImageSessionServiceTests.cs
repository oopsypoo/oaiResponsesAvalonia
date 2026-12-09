using oaiResponsesAvalonia.Services;

namespace ImageInspector.Tests;

public sealed class AiImageSessionServiceTests
{
    [Theory]
    [InlineData("svgpng -o image.png --svg-raw <svg><text>A &amp; B; C</text></svg>")]
    [InlineData("svgwebp --frames 12 --svg-raw <svg><image href=\"data:image/svg+xml,%3Csvg%3E...%3C/svg%3E\"/></svg>")]
    public void ShellOperatorValidation_IgnoresOperatorsInsideRawSvgPayload(string command)
    {
        Assert.False(AiImageSessionService.ContainsShellOperatorOutsideQuotes(command));
    }

    [Theory]
    [InlineData("svgpng; help --svg-raw <svg/>")]
    [InlineData("svgwebp --frames 12 | help --svg-raw <svg/>")]
    public void ShellOperatorValidation_StillRejectsOperatorsBeforeRawSvgPayload(string command)
    {
        Assert.True(AiImageSessionService.ContainsShellOperatorOutsideQuotes(command));
    }

    [Fact]
    public void ShellOperatorValidation_DoesNotSpecialCaseRawFlagOnOtherCommands()
    {
        Assert.True(AiImageSessionService.ContainsShellOperatorOutsideQuotes("help --svg-raw <svg/>; ls"));
    }
}
