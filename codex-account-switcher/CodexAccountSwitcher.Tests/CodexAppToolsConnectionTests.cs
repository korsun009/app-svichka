using System.Diagnostics;
using System.IO.Pipes;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.Tests;

public sealed class CodexAppToolsConnectionTests
{
    [Fact]
    public async Task MultipleAdvertisedPipesDoNotBlockTheVerifiedDesktop()
    {
        using var process = Process.GetCurrentProcess();
        var desktop = new CodexDesktopInstance(process.Id, process.StartTime.ToUniversalTime());
        var valid = Guid.NewGuid().ToString("N");
        var unavailable = Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(valid, PipeDirection.InOut,
            1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var accepting = server.WaitForConnectionAsync(timeout.Token);

        var chosen = await CodexAppToolsClient.FindVerifiedPipeAsync(desktop, [unavailable, valid], timeout.Token);
        Assert.NotNull(chosen);
        Assert.Equal(valid, chosen.Value.Name);
        await using var connection = chosen.Value.Pipe;

        await accepting;
        Assert.True(connection.IsConnected);
    }

    [Fact]
    public async Task AnEndpointFromADifferentProcessGenerationIsNeverAccepted()
    {
        using var process = Process.GetCurrentProcess();
        var desktop = new CodexDesktopInstance(process.Id, process.StartTime.ToUniversalTime().AddSeconds(-1));
        var name = Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut,
            1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var accepting = server.WaitForConnectionAsync(timeout.Token);

        Assert.Null(await CodexAppToolsClient.FindVerifiedPipeAsync(desktop, [name], timeout.Token));

        await accepting;
        Assert.Equal(0, await server.ReadAsync(new byte[1], timeout.Token));
    }
}
