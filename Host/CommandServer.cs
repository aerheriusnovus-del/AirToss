using System.IO.Pipes;
using System.Text.Json;
using AirToss.Core;

namespace AirToss;

internal sealed class CommandServer : IDisposable
{
    readonly CancellationTokenSource stop = new();
    readonly Func<Command, Task<Reply>> handle;
    readonly Action exit;
    readonly SemaphoreSlim clients = new(12);
    readonly object lanSync = new();
    readonly Dictionary<Guid, (Task<Reply> Result, long StartedAt)> lanCommands = new();
    readonly string pipeName;
    const int MaxLanCommands = 128;
    const int LanResultRetentionMs = 120_000;

    public CommandServer(Func<Command, Task<Reply>> handle, Action exit, string? pipeName = null)
    {
        this.handle = handle;
        this.exit = exit;
        this.pipeName = pipeName ?? Wire.Name;
        _ = RunAsync();
    }

    async Task RunAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await clients.WaitAsync(stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await pipe.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                _ = Serve(pipe);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                pipe?.Dispose();
                clients.Release();
            }
        }
    }

    async Task Serve(NamedPipeServerStream pipe)
    {
        try
        {
            using (pipe)
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
            using (var input = new StreamReader(pipe, Wire.Utf8, leaveOpen: true))
            using (var output = new StreamWriter(pipe, Wire.Utf8, leaveOpen: true) { AutoFlush = true })
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var line = await input.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                if (line == null || line.Length > 8192 || JsonSerializer.Deserialize<Command>(line) is not { } command)
                {
                    return;
                }

                timeout.CancelAfter(TimeSpan.FromSeconds(Wire.Budget(command.Action) + 2));
                var result = await HandleCommandAsync(command).WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    await output.WriteLineAsync(JsonSerializer.Serialize(result).AsMemory(), timeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    if (command.Action == "exit" && result.Error == null)
                    {
                        exit();
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            clients.Release();
        }
    }

    Task<Reply> HandleCommandAsync(Command command)
    {
        if (command.Action == Wire.LanResultAction)
        {
            lock (lanSync)
            {
                if (!Guid.TryParseExact(command.RequestId, "N", out var id) || !lanCommands.TryGetValue(id, out var entry))
                    return Task.FromResult(new Reply(LanStatus: LanCommandStatus.Unknown));
                return entry.Result.IsCompleted
                    ? entry.Result
                    : Task.FromResult(new Reply(LanStatus: LanCommandStatus.Pending));
            }
        }

        if (!Wire.IsLanAction(command.Action) || !Guid.TryParseExact(command.RequestId, "N", out var requestId))
            return handle(command);

        lock (lanSync)
        {
            long now = Environment.TickCount64;
            foreach (var stale in lanCommands.Where(pair => pair.Value.Result.IsCompleted &&
                now - pair.Value.StartedAt >= LanResultRetentionMs).Select(pair => pair.Key).ToArray())
                lanCommands.Remove(stale);

            if (lanCommands.ContainsKey(requestId))
                return Task.FromResult(new Reply(L.Z("这次局域网操作已提交，请查询原操作结果。")));
            if (lanCommands.Count >= MaxLanCommands)
                return Task.FromResult(new Reply(L.Z("后台正在处理较多局域网操作，请稍后再试。")));

            // This task belongs to the host. The original pipe may close while the operation is still running.
            var result = handle(command);
            lanCommands.Add(requestId, (result, now));
            return result;
        }
    }

    public void Dispose() => stop.Cancel();
}
