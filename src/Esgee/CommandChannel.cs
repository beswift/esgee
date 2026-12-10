using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;

namespace Esgee;

/// <summary>
/// One line in, one line out, over a per-session named pipe into the resident.
/// It's how everything that isn't a hotkey starts a capture: `esgee --capture`
/// (right-click menu entries, mouse-button bindings, Stream Deck, scripts), the
/// archive window's + menu (which may live in a separate `--archive` process),
/// and the MCP server agents talk to. Idle cost is one thread parked in
/// WaitForConnection.
/// </summary>
/// <remarks>
/// Grammar (space-separated, first word is the verb):
///   ping                                  → "ok esgee &lt;version&gt;"
///   capture region|screen|last|timer [wait] [via:&lt;caller&gt;]
///                                         → "ok" | "ok &lt;id&gt; &lt;path&gt;" | "cancelled" | "busy" | "error …"
///   capture window [wait] [via:&lt;caller&gt;] &lt;title-or-app&gt;
///                                         → same replies; the target is URL-escaped (one word)
///   show &lt;id&gt; [note]                      → "ok &lt;id&gt; &lt;path&gt;": an agent hand-off already in the
///                                         archive goes to the shelf + clipboard (note URL-escaped)
///   record [via:&lt;caller&gt;]                → "ok started" | "ok stopped"
///   archive                               → "ok"
///   agents connect|disconnect             → "ok|error &lt;report&gt; | &lt;report&gt; | …" (flips the tray toggle)
/// via:&lt;caller&gt; (archive, mcp, cli, menu, start, …) names the trigger in the
/// capture's log line and context row; older clients omit it, older residents
/// ignore it.
/// CurrentUserOnly on both ends: another account on the machine can't connect.
/// </remarks>
public static class CommandChannel
{
    private const int MaxLine = 4096;

    /// <summary>Per Windows session (two signed-in users each get their own
    /// resident) and per ESGEE_INSTANCE (side-by-side test installs).</summary>
    public static string PipeName
    {
        get
        {
            var instance = Environment.GetEnvironmentVariable("ESGEE_INSTANCE");
            var session = Process.GetCurrentProcess().SessionId;
            return string.IsNullOrEmpty(instance) ? $"esgee.cmd.{session}" : $"esgee.cmd.{session}.{instance}";
        }
    }

    /// <summary>Sends one command. Null when no resident answered within
    /// <paramref name="connectTimeout"/>; "error …" (never an exception) when
    /// the resident connected but the exchange failed or timed out.</summary>
    public static async Task<string?> SendAsync(string command, TimeSpan connectTimeout, TimeSpan replyTimeout)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync((int)connectTimeout.TotalMilliseconds);
            }
            catch (TimeoutException)
            {
                return null;
            }

            using var cts = new CancellationTokenSource(replyTimeout);
            var bytes = Encoding.UTF8.GetBytes(command.Trim() + "\n");
            await pipe.WriteAsync(bytes, cts.Token);
            await pipe.FlushAsync(cts.Token);
            return await ReadLineAsync(pipe, cts.Token) ?? "error no reply";
        }
        catch (OperationCanceledException)
        {
            return "error the resident didn't answer in time";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"error {ex.Message}";
        }
    }

    /// <summary>
    /// <see cref="SendAsync"/>, starting the resident first when none is
    /// running — a right-click "Capture region" works even if esgee wasn't up.
    /// Startup can take several seconds on a loaded machine, hence the patient
    /// reconnect loop. Agents (the MCP server) must NOT use this: see
    /// <see cref="StartResidentDetached"/> for why the resident is never a
    /// child of the caller.
    /// </summary>
    public static async Task<string?> SendEnsuringResidentAsync(string command, TimeSpan replyTimeout)
    {
        var reply = await SendAsync(command, TimeSpan.FromMilliseconds(400), replyTimeout);
        if (reply is not null) return reply;

        if (!StartResidentDetached()) return null;

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            reply = await SendAsync(command, TimeSpan.FromMilliseconds(500), replyTimeout);
            if (reply is not null) return reply;
        }
        return null;
    }

    /// <summary>
    /// Starts the resident through the desktop shell, never as our child. A
    /// child would inherit our stdio pipes (a `$(esgee --capture …)` caller
    /// would hang until the resident exits) and our working directory — and if
    /// we were launched inside an app container (the Claude desktop app's MSIX
    /// container, docs/NOTES.md), so would it: shadowed settings, log, registry,
    /// and a singleton that locks out the real launch. explorer.exe hands the
    /// request to the running shell, which starts esgee outside all of that.
    /// </summary>
    public static bool StartResidentDetached()
    {
        var exe = Environment.ProcessPath;
        if (exe is null) return false;
        try
        {
            Log.Info($"command channel: no resident answered; starting {exe} via the shell");
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{exe}\"")
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                RedirectStandardInput = false,
            });
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"command channel: couldn't start the resident: {ex.Message}");
            return false;
        }
    }

    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[1];
        var line = new List<byte>(64);
        while (line.Count < MaxLine)
        {
            var n = await stream.ReadAsync(buffer, ct);
            if (n == 0) break;
            if (buffer[0] == (byte)'\n') break;
            line.Add(buffer[0]);
        }
        return line.Count == 0 && ct.IsCancellationRequested ? null : Encoding.UTF8.GetString([.. line]).TrimEnd('\r');
    }

    /// <summary>The resident's end. Each connection is handled on its own task so
    /// a long `capture region wait` never blocks a second client.</summary>
    public sealed class Server : IDisposable
    {
        private readonly Func<string, Task<string>> _handler;
        private readonly CancellationTokenSource _stop = new();

        public Server(Func<string, Task<string>> handler)
        {
            _handler = handler;
            _ = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            Log.Info($"command channel: listening on \\\\.\\pipe\\{PipeName}");
            while (!_stop.IsCancellationRequested)
            {
                NamedPipeServerStream? pipe = null;
                try
                {
                    pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(_stop.Token);
                    var connected = pipe;
                    pipe = null;
                    _ = Task.Run(() => HandleAsync(connected));
                }
                catch (OperationCanceledException)
                {
                    pipe?.Dispose();
                    return;
                }
                catch (Exception ex)
                {
                    pipe?.Dispose();
                    Log.Error($"command channel: accept failed: {ex.Message}");
                    await Task.Delay(1000); // never spin if the pipe can't be created
                }
            }
        }

        private async Task HandleAsync(NamedPipeServerStream pipe)
        {
            await using (pipe)
            {
                try
                {
                    using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var line = await ReadLineAsync(pipe, readCts.Token);
                    if (string.IsNullOrWhiteSpace(line)) return;

                    Log.Info($"command channel: {line}");
                    string reply;
                    try { reply = await _handler(line); }
                    catch (Exception ex)
                    {
                        Log.Error($"command channel: '{line}' failed: {ex}");
                        reply = "error " + ex.Message.ReplaceLineEndings(" ");
                    }

                    var bytes = Encoding.UTF8.GetBytes(reply + "\n");
                    await pipe.WriteAsync(bytes);
                    await pipe.FlushAsync();
                    pipe.WaitForPipeDrain();
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException)
                {
                    // Client went away mid-command; the capture itself still completes.
                }
            }
        }

        public void Dispose() => _stop.Cancel();
    }
}
