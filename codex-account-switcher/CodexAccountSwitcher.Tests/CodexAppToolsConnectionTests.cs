using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.Tests;

// These tests observe real elapsed time across process, pipe and loopback operations.
// Under xUnit 2.5 a queued Task.Yield can otherwise run after the stop deadline
// when other test classes occupy the runner's synchronization context.
[CollectionDefinition(nameof(WindowsTimingCollection), DisableParallelization = true)]
public sealed class WindowsTimingCollection { }

[Collection(nameof(WindowsTimingCollection))]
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
    public async Task ABusyEndpointDoesNotBlockTheNextVerifiedEndpoint()
    {
        using var process = Process.GetCurrentProcess();
        var desktop = new CodexDesktopInstance(process.Id, process.StartTime.ToUniversalTime());
        var busy = Guid.NewGuid().ToString("N");
        var valid = Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var busyServer = new NamedPipeServerStream(busy, PipeDirection.InOut,
            1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var blocker = new NamedPipeClientStream(".", busy, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(busyServer.WaitForConnectionAsync(timeout.Token), blocker.ConnectAsync(timeout.Token));
        await using var validServer = new NamedPipeServerStream(valid, PipeDirection.InOut,
            1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accepting = validServer.WaitForConnectionAsync(timeout.Token);

        var result = await CodexAppToolsClient.FindVerifiedPipeAsync(desktop, [busy, valid], timeout.Token);

        Assert.NotNull(result);
        await using var connection = result.Value.Pipe;
        await accepting;
        Assert.Equal(valid, result.Value.Name);
        Assert.True(blocker.IsConnected);
    }

    [Fact]
    public async Task AListeningEndpointFromAnotherProcessReceivesNoRequestAndIsSkipped()
    {
        using var process = Process.GetCurrentProcess();
        var desktop = new CodexDesktopInstance(process.Id, process.StartTime.ToUniversalTime());
        var wrong = Guid.NewGuid().ToString("N");
        var valid = Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var foreignServer = StartForeignPipeServer(wrong);
        try
        {
            Assert.Equal("ready", await foreignServer.StandardOutput.ReadLineAsync(timeout.Token));
            await using var server = new NamedPipeServerStream(valid, PipeDirection.InOut,
                1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var accepting = server.WaitForConnectionAsync(timeout.Token);

            var result = await CodexAppToolsClient.FindVerifiedPipeAsync(desktop, [wrong, valid], timeout.Token);

            Assert.NotNull(result);
            await using var connection = result.Value.Pipe;
            await accepting;
            Assert.Equal(valid, result.Value.Name);
            var report = await foreignServer.StandardOutput.ReadLineAsync(timeout.Token);
            await foreignServer.WaitForExitAsync(timeout.Token);
            Assert.True(foreignServer.ExitCode == 0, await foreignServer.StandardError.ReadToEndAsync(timeout.Token));
            Assert.Equal("closed-without-bytes", report);
        }
        finally
        {
            if (!foreignServer.HasExited)
            {
                foreignServer.Kill();
                await foreignServer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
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

    private static Process StartForeignPipeServer(string pipeName)
    {
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $server = [System.IO.Pipes.NamedPipeServerStream]::new('{{pipeName}}', [System.IO.Pipes.PipeDirection]::InOut,
                1, [System.IO.Pipes.PipeTransmissionMode]::Byte, [System.IO.Pipes.PipeOptions]::Asynchronous)
            try {
                $accept = $server.WaitForConnectionAsync()
                [Console]::WriteLine('ready')
                [void]$accept.GetAwaiter().GetResult()
                if ($server.ReadByte() -ne -1) { exit 1 }
                [Console]::WriteLine('closed-without-bytes')
            } finally { $server.Dispose() }
            """;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
            @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the fixture pipe server.");
    }
}
