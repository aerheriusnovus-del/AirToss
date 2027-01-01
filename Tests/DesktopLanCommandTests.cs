using System.IO.Pipes;
using System.Text.Json;
using Xunit;

namespace AirToss.Tests;

public sealed class DesktopLanCommandTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("对方拒绝了操作")]
    public async Task OriginalLanResultCanBeReadAfterClientStopsWaiting(string? error)
    {
        if (!OperatingSystem.IsWindows()) return;

        string pipeName = $"AirToss.tests.{Guid.NewGuid():N}";
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var server = new CommandServer(_ =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            return result.Task;
        }, () => { }, pipeName);

        string requestId = Guid.NewGuid().ToString("N");
        var command = new Command("lan-peer-disconnect", "test-peer", RequestId: requestId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using (var original = await ConnectAsync(pipeName, timeout.Token))
        {
            await WriteCommandAsync(original, command, timeout.Token);
            await started.Task.WaitAsync(timeout.Token);
        }

        var lookup = new Command(Wire.LanResultAction, RequestId: requestId);
        Assert.Equal(LanCommandStatus.Pending, (await CallAsync(pipeName, lookup, timeout.Token)).LanStatus);
        Assert.NotNull((await CallAsync(pipeName, command, timeout.Token)).Error);

        result.SetResult(new Reply(Error: error));
        var confirmed = await CallAsync(pipeName, lookup, timeout.Token);
        Assert.Null(confirmed.LanStatus);
        Assert.Equal(error, confirmed.Error);
        Assert.Equal(1, calls);

        var missing = lookup with { RequestId = Guid.NewGuid().ToString("N") };
        Assert.Equal(LanCommandStatus.Unknown, (await CallAsync(pipeName, missing, timeout.Token)).LanStatus);
    }

    private static async Task<Reply> CallAsync(string name, Command command, CancellationToken token)
    {
        using var pipe = await ConnectAsync(name, token);
        await WriteCommandAsync(pipe, command, token);
        using var reader = new StreamReader(pipe, Wire.Utf8);
        var line = await reader.ReadLineAsync(token);
        return JsonSerializer.Deserialize<Reply>(Assert.IsType<string>(line))!;
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(string name, CancellationToken token)
    {
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(token);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private static async Task WriteCommandAsync(NamedPipeClientStream pipe, Command command, CancellationToken token)
    {
        using var writer = new StreamWriter(pipe, Wire.Utf8, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(JsonSerializer.Serialize(command).AsMemory(), token);
    }
}
