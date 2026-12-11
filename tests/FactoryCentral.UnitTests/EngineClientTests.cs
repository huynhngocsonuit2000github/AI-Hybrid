using FactoryCentral.Infrastructure.Docker;
using Xunit;

namespace FactoryCentral.UnitTests;

public class EngineClientTests
{
    [Theory]
    [InlineData("npipe://./pipe/docker_engine", ".", "docker_engine")]
    [InlineData("npipe:////./pipe/docker_engine", ".", "docker_engine")]
    [InlineData("npipe:////./pipe/dockerDesktopLinuxEngine", ".", "dockerDesktopLinuxEngine")]
    [InlineData(@"\\.\pipe\docker_engine", ".", "docker_engine")]
    [InlineData("//./pipe/docker_engine", ".", "docker_engine")]
    [InlineData("npipe:////remotehost/pipe/docker_engine", "remotehost", "docker_engine")]
    public void ParseNamedPipeEndpoint_NormalizesAllWindowsPipeFormats(string input, string expectedServer, string expectedPipe)
    {
        var (server, pipe) = EngineClient.ParseNamedPipeEndpoint(input);
        Assert.Equal(expectedServer, server);
        Assert.Equal(expectedPipe, pipe);
    }
}
