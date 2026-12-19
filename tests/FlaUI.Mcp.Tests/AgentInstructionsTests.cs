using PlaywrightWindows.Mcp.Core;
using Xunit;

namespace FlaUI.Mcp.Tests;

public class AgentInstructionsTests
{
    private static ServerConfig Config(bool yolo, bool gameProfile)
    {
        var config = new ServerConfig { Yolo = yolo };
        if (gameProfile)
        {
            config.GameProfiles.Add(new GameProfile { Name = "minecraft", Process = "javaw.exe", WindowClass = "^GLFW30$" });
        }
        return config;
    }

    /// <summary>The host cuts the instructions at <see cref="AgentInstructions.MaxLength"/>: whatever is past it never reaches the model.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Build_FitsTheHostLimit_InEveryConfiguration(bool yolo, bool gameProfile)
    {
        var length = AgentInstructions.Build(Config(yolo, gameProfile)).Length;
        Assert.True(length <= AgentInstructions.MaxLength,
            $"Instructions are {length} characters with yolo={yolo}, game profile={gameProfile}; the host cuts them at {AgentInstructions.MaxLength}.");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Build_SendsOnlyTheParagraphsOfTheMode(bool yolo, bool gameProfile)
    {
        var text = AgentInstructions.Build(Config(yolo, gameProfile));
        Assert.Equal(gameProfile, text.Contains("windows_game_status"));
        Assert.Equal(yolo, text.Contains("YOLO MODE IS ON"));
        Assert.Equal(!yolo, text.Contains("windows_request_access"));
    }
}
