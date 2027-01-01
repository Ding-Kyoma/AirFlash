using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;

namespace AirFlash.App.Services;

internal enum LocalControlCommand : byte { Status = 1, Connect = 2, Disconnect = 3 }

internal sealed record LocalControlReply(bool Ok, string Result, string? State = null,
    string? ReceiverId = null, bool? Active = null, bool? Stopping = null,
    bool? AudioObserved = null, ulong? AudioIdleMs = null);

/// <summary>Small, versioned, current-user-only control endpoint. The existing
/// activation pipe is independent and retains its original behavior.</summary>
internal sealed class LocalControl : IAsyncDisposable
{
    private const int MaxReply = 4096;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _server;

    internal LocalControl(string name, Func<LocalControlCommand, CancellationToken, Task<LocalControlReply>> handle,
        Action<string> log)
    {
        _server = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                    var command = new byte[1];
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    read.CancelAfter(TimeSpan.FromSeconds(3));
                    if (await pipe.ReadAsync(command, read.Token).ConfigureAwait(false) != 1) continue;
                    LocalControlReply reply;
                    if (!Enum.IsDefined((LocalControlCommand)command[0])) reply = new(false, "invalid_command");
                    else
                    {
                        try { reply = await handle((LocalControlCommand)command[0], _stop.Token).WaitAsync(_stop.Token).ConfigureAwait(false); }
                        catch (Exception error) when (!_stop.IsCancellationRequested)
                        {
                            log("Local control failed: " + error.Message);
                            reply = new(false, "operation_failed");
                        }
                    }
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(reply, Json);
                    if (bytes.Length > MaxReply) bytes = JsonSerializer.SerializeToUtf8Bytes(new LocalControlReply(false, "reply_too_large"), Json);
                    var length = new byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
                    using var write = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    write.CancelAfter(TimeSpan.FromSeconds(3));
                    await pipe.WriteAsync(length, write.Token).ConfigureAwait(false);
                    await pipe.WriteAsync(bytes, write.Token).ConfigureAwait(false);
                    await pipe.FlushAsync(write.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                catch (OperationCanceledException) { /* A stalled client cannot block the next request. */ }
                catch (IOException) { /* A client disconnected; listen again. */ }
                catch (Exception error)
                {
                    log("Local control listener stopped: " + error.Message);
                    break;
                }
            }
        });
    }

    internal static async Task<LocalControlReply> SendAsync(string name, LocalControlCommand command,
        CancellationToken cancellation = default)
    {
        await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        connect.CancelAfter(TimeSpan.FromSeconds(3));
        await pipe.ConnectAsync(connect.Token).ConfigureAwait(false);
        using var response = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        response.CancelAfter(TimeSpan.FromSeconds(60));
        await pipe.WriteAsync(new[] { (byte)command }, response.Token).ConfigureAwait(false);
        await pipe.FlushAsync(response.Token).ConfigureAwait(false);
        var length = new byte[4];
        await pipe.ReadExactlyAsync(length, response.Token).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadInt32LittleEndian(length);
        if (size is <= 0 or > MaxReply) throw new IOException("Invalid local control response length.");
        var bytes = new byte[size];
        await pipe.ReadExactlyAsync(bytes, response.Token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<LocalControlReply>(bytes, Json) ?? throw new IOException("Empty local control response.");
    }

    internal static bool TryParse(string command, out LocalControlCommand value)
    {
        value = command switch
        {
            "status" => LocalControlCommand.Status,
            "connect" => LocalControlCommand.Connect,
            "disconnect" => LocalControlCommand.Disconnect,
            _ => default
        };
        return value != default;
    }

    internal static int Run(string name, string[] args)
    {
        // The portable executable is a Windows GUI application. A JSON output
        // file and process exit code also work in non-interactive scripts.
        if (args.Length != 4 || args[0] != "--control" || args[2] != "--output"
            || !TryParse(args[1], out var command) || string.IsNullOrWhiteSpace(args[3])) return 2;
        LocalControlReply reply;
        try { reply = SendAsync(name, command).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { reply = new(false, "timeout_outcome_unknown"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { reply = new(false, "control_unavailable"); }
        try { File.WriteAllText(Path.GetFullPath(args[3]), JsonSerializer.Serialize(reply, Json)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return 2; }
        return reply.Ok ? 0 : 1;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _server.ConfigureAwait(false);
        _stop.Dispose();
    }
}
