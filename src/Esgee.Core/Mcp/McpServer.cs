using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Esgee.Peers;
using Esgee.Store;

namespace Esgee.Mcp;

/// <summary>Platform seam: shrink a capture to something an agent can look at
/// (long edge ≤ maxEdge), and turn an agent's image into the PNG the archive
/// stores. The Windows app supplies WPF imaging; a host without one passes
/// null and tools return paths and text only (and accept only PNG hand-offs).</summary>
public interface IAgentImageEncoder
{
    (byte[] Data, string MimeType) Encode(string path, int maxEdge);

    /// <summary>The image at <paramref name="path"/> as PNG bytes plus its
    /// pixel size — the original bytes when it already is a PNG.</summary>
    (byte[] Png, int Width, int Height) ToPng(string path);
}

/// <summary>Per-call context: the client's cancellation (notifications/cancelled
/// or the agent going away) and a progress callback that is a no-op unless the
/// client asked for progress (params._meta.progressToken).</summary>
public sealed class McpCall(CancellationToken cancellation, Func<string, Task> progress)
{
    public CancellationToken Cancellation { get; } = cancellation;
    public Func<string, Task> Progress { get; } = progress;
    public static McpCall None { get; } = new(CancellationToken.None, _ => Task.CompletedTask);
}

/// <summary>
/// esgee as an MCP server (stdio, newline-delimited JSON-RPC 2.0). Agents —
/// Claude Code, the Claude desktop app, Codex — launch `esgee --mcp` and get
/// tools over the whole mesh, in both directions: the newest capture from any
/// machine, screen-text/app/window/time search everywhere, waiting for the
/// user's next capture, taking a screenshot of a screen or one window (here or
/// on another machine), and handing an image back to the user's shelf. It's a
/// separate short-lived process the agent owns: zero cost to the resident
/// until an agent asks for something.
/// </summary>
/// <remarks>
/// Protocol: the 2025-11-25 initialize handshake (echoing older versions a
/// client asks for). Unknown methods — including the 2026 "server/discover"
/// probe — get -32601 so probing clients fall back to initialize. Nothing but
/// MCP messages ever goes to stdout; diagnostics go to esgee.log. Exits on
/// stdin EOF, cancelling whatever is still waiting.
/// </remarks>
public sealed class McpServer
{
    private const string LatestProtocol = "2025-11-25";
    private static readonly HashSet<string> Supported = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
    private const int AgentImageEdge = 1568; // Claude's vision sweet spot: full detail, no server-side downscale
    private const int MaxImagesPerResult = 3;
    private const long MaxHandOffBytes = 64L * 1024 * 1024;

    private const string NotRunning =
        "esgee isn't running on this machine. Ask the user to start it (Start menu → esgee); agents don't start it themselves.";

    private readonly Mesh _mesh;
    private readonly IAgentImageEncoder? _images;
    private readonly Func<string, Task<string?>>? _resident;
    private readonly List<McpTool> _tools;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _calls = new();

    /// <param name="resident">Sends one command-channel line to this
    /// machine's resident ("capture screen wait via:mcp", "show 12 note") and returns
    /// its reply; null reply = no resident answered. Null where there is no
    /// resident at all (node).</param>
    public McpServer(Mesh mesh, IAgentImageEncoder? images, Func<string, Task<string?>>? resident,
        IEnumerable<McpTool>? extraTools = null)
    {
        _mesh = mesh;
        _images = images;
        _resident = resident;
        _tools = [.. BuiltInTools(), .. extraTools ?? []];
    }

    public async Task RunAsync(Stream input, Stream output, CancellationToken ct = default)
    {
        Log.Info($"mcp: server up (v{AppVersion.Current}, machine {Mesh.LocalMachine}, peers {(_mesh.PeersConfigured ? "on" : "off")})");
        using var reader = new StreamReader(input, new UTF8Encoding(false));
        var writeGate = new SemaphoreSlim(1, 1);

        async Task Send(JsonObject message)
        {
            var bytes = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
            await writeGate.WaitAsync(ct);
            try
            {
                await output.WriteAsync(bytes, ct);
                await output.FlushAsync(ct);
            }
            finally { writeGate.Release(); }
        }

        var inflight = new List<Task>();
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) break; // client closed stdin: we're done
            if (string.IsNullOrWhiteSpace(line)) continue;

            JsonObject? msg;
            try { msg = JsonNode.Parse(line) as JsonObject; }
            catch (JsonException)
            {
                await Send(Error(null, -32700, "parse error"));
                continue;
            }
            if (msg is null) continue;

            // The agent gave up on a request (user hit Esc, its own timeout):
            // stop the wait instead of holding a long-poll open for nobody.
            if (msg["method"] is JsonValue mv && mv.TryGetValue<string>(out var method) &&
                method == "notifications/cancelled")
            {
                var key = msg["params"]?["requestId"]?.ToJsonString();
                if (key is not null && _calls.TryRemove(key, out var cts))
                {
                    Log.Info($"mcp: request {key} cancelled by the client");
                    TryCancel(cts);
                }
                continue;
            }

            // Requests run concurrently: a region capture or a wait_for_capture
            // waiting on the user must not stall a quick lookup issued meanwhile.
            inflight.RemoveAll(t => t.IsCompleted);
            inflight.Add(Task.Run(async () =>
            {
                var reply = await HandleAsync(msg, Send);
                if (reply is not null) await Send(reply);
            }, ct));
        }

        foreach (var cts in _calls.Values) TryCancel(cts); // nobody is listening any more
        await Task.WhenAll(inflight);
        Log.Info("mcp: stdin closed; exiting");
    }

    /// <summary>The call may finish (and dispose its source) between being
    /// looked up and being cancelled; that race must not take down the read loop.</summary>
    private static void TryCancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task<JsonObject?> HandleAsync(JsonObject msg, Func<JsonObject, Task> send)
    {
        var id = msg["id"]?.DeepClone();
        // A non-string method must still get an error reply, not throw out here.
        var method = msg["method"] is JsonValue m && m.TryGetValue<string>(out var methodName) ? methodName : "";
        if (id is null) return null; // notification (notifications/initialized, cancelled…): no reply

        try
        {
            switch (method)
            {
                case "initialize":
                {
                    var asked = msg["params"]?["protocolVersion"]?.GetValue<string>();
                    var client = msg["params"]?["clientInfo"]?["name"]?.GetValue<string>() ?? "?";
                    Log.Info($"mcp: initialize from {client} (protocol {asked})");
                    return Result(id, new JsonObject
                    {
                        ["protocolVersion"] = asked is not null && Supported.Contains(asked) ? asked : LatestProtocol,
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                        ["serverInfo"] = new JsonObject { ["name"] = "esgee", ["version"] = AppVersion.Current },
                        ["instructions"] =
                            "esgee is the user's screenshot archive and shelf across all their machines. " +
                            "When the user mentions a screenshot, capture, recording, or 'what I just grabbed', call " +
                            "latest_captures (it covers every machine). When you need to see something, either take it " +
                            "yourself with take_screenshot (whole screen, or one window by title/app, on this or another " +
                            "machine) or ask the user to capture it and call wait_for_capture in the same turn — don't end " +
                            "your turn to wait. search_captures finds older captures by screen text, app, window title, " +
                            "or time. show_on_shelf hands an image you made back to the user, ready to drag or paste. " +
                            "Refs look like MACHINE:ID; pass them to get_capture or get_screen_text.",
                    });
                }
                case "ping":
                    return Result(id, new JsonObject());
                case "tools/list":
                    return Result(id, new JsonObject
                    {
                        ["tools"] = new JsonArray([.. _tools.Select(t => (JsonNode)t.Describe())]),
                    });
                case "tools/call":
                {
                    var name = msg["params"]?["name"]?.GetValue<string>() ?? "";
                    var args = msg["params"]?["arguments"] as JsonObject ?? [];
                    var tool = _tools.FirstOrDefault(t => t.Name == name);
                    if (tool is null) return Error(id, -32602, $"unknown tool '{name}'");

                    var key = id.ToJsonString();
                    using var cts = new CancellationTokenSource();
                    _calls[key] = cts;
                    var progressToken = msg["params"]?["_meta"]?["progressToken"]?.DeepClone();
                    var step = 0;
                    Func<string, Task> progress = progressToken is null
                        ? _ => Task.CompletedTask
                        : text => send(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["method"] = "notifications/progress",
                            ["params"] = new JsonObject
                            {
                                ["progressToken"] = progressToken.DeepClone(),
                                ["progress"] = Interlocked.Increment(ref step),
                                ["message"] = text,
                            },
                        });

                    Log.Info($"mcp: {name} {args.ToJsonString()}");
                    try
                    {
                        var content = await tool.Run(args, new McpCall(cts.Token, progress));
                        return Result(id, new JsonObject { ["content"] = content, ["isError"] = false });
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested)
                    {
                        // The client withdrew the request; the spec says not to answer it.
                        Log.Info($"mcp: {name} stopped (cancelled)");
                        return null;
                    }
                    catch (Exception ex)
                    {
                        // First sentence only: details (a window list, say) are for the
                        // agent, and window titles don't belong in the log.
                        Log.Warn($"mcp: {name} failed: {Clip(ex.Message.Split(". ")[0], 160)}");
                        return Result(id, new JsonObject
                        {
                            ["content"] = new JsonArray(Text(ex.Message)),
                            ["isError"] = true,
                        });
                    }
                    finally
                    {
                        _calls.TryRemove(key, out _);
                    }
                }
                default:
                    return Error(id, -32601, $"method not found: {method}");
            }
        }
        catch (Exception ex)
        {
            Log.Error($"mcp: {method} crashed: {ex}");
            return Error(id, -32603, ex.Message);
        }
    }

    // ---- tools ----------------------------------------------------------------

    private IEnumerable<McpTool> BuiltInTools()
    {
        var machineProp = new JsonObject
        {
            ["type"] = "string",
            ["description"] = "Which machine: \"any\" (default, every machine in the mesh), \"local\", or a machine name from list_machines.",
        };
        JsonObject TimeProp(string what) => new()
        {
            ["type"] = "string",
            ["description"] = $"{what}: ISO 8601 (\"2026-12-05T14:00\"), \"today\", \"yesterday\", or a duration back from now (\"30m\", \"2h\", \"3d\").",
        };

        yield return new McpTool("latest_captures",
            "The user's most recent screenshots/recordings, newest first, across all their machines. " +
            "Call this whenever the user refers to a capture they just took. Returns refs, local file paths, " +
            "the window/app each was taken over, and (by default) the images themselves. " +
            "For a capture the user is ABOUT to take, use wait_for_capture instead.",
            new JsonObject
            {
                ["count"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 20, ["description"] = "How many (default 1)." },
                ["machine"] = machineProp.DeepClone(),
                ["include_images"] = new JsonObject { ["type"] = "boolean", ["description"] = $"Attach images (up to {MaxImagesPerResult}). Default true." },
            },
            [],
            async a =>
            {
                var count = Math.Clamp(Int(a, "count") ?? 1, 1, 20);
                var shots = await _mesh.RecentAsync(count, Str(a, "machine"));
                return await Listing(shots, Bool(a, "include_images") ?? true, withText: false);
            });

        yield return new McpTool("wait_for_capture",
            "Wait for the user's NEXT screenshot or recording, on any of their machines, and return it (image " +
            "included) in this same turn. Use it right after asking the user to capture something (\"grab the " +
            "error dialog and I'll look\") instead of ending your turn and waiting for them to come back. Blocks " +
            "until a new capture lands or timeout_s passes; returns the first one (call again for the next). " +
            "Files handed over with show_on_shelf don't count.",
            new JsonObject
            {
                ["timeout_s"] = new JsonObject { ["type"] = "integer", ["minimum"] = 5, ["maximum"] = 900, ["description"] = "How long to wait, in seconds (default 120)." },
                ["machine"] = machineProp.DeepClone(),
                ["since"] = TimeProp("Also accept a capture taken this far back, if the user may have beaten you to it (e.g. \"1m\"). Default: only captures after the call"),
                ["include_images"] = new JsonObject { ["type"] = "boolean", ["description"] = "Attach the image. Default true." },
            },
            [],
            async (a, call) =>
            {
                var timeout = Math.Clamp(Int(a, "timeout_s") ?? 120, 5, 900);
                var since = When.Parse(Str(a, "since"), DateTimeOffset.Now);
                var shot = await _mesh.WaitForCaptureAsync(TimeSpan.FromSeconds(timeout), Str(a, "machine"), since,
                    call.Progress, call.Cancellation);
                if (shot is null)
                    return new JsonArray(Text($"No new capture in {timeout}s. The user may not have taken it yet: " +
                                              "ask, or call wait_for_capture again to keep waiting."));
                return await Listing([shot], Bool(a, "include_images") ?? true, withText: false);
            });

        yield return new McpTool("search_captures",
            "Find past captures on every machine by any mix of: words that were on screen (OCR full text), the app " +
            "that was in front (process name, e.g. \"chrome\", \"Code\"), its window title, and when it was taken. " +
            "All filters are optional and combine — e.g. app=\"chrome\" since=\"2h\", or query=\"connection " +
            "refused\" window=\"portal\" since=\"yesterday\". With no filters it lists the newest captures.",
            new JsonObject
            {
                ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Words that were on screen." },
                ["app"] = new JsonObject { ["type"] = "string", ["description"] = "Process-name substring of the app in front at capture time (\"chrome\", \"WindowsTerminal\")." },
                ["window"] = new JsonObject { ["type"] = "string", ["description"] = "Window-title substring at capture time." },
                ["since"] = TimeProp("Taken at or after"),
                ["until"] = TimeProp("Taken at or before"),
                ["count"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 50, ["description"] = "Max results (default 8)." },
                ["machine"] = machineProp.DeepClone(),
                ["include_images"] = new JsonObject { ["type"] = "boolean", ["description"] = "Attach images of the top results. Default false." },
            },
            [],
            async a =>
            {
                var now = DateTimeOffset.Now;
                var query = new ShotQuery
                {
                    Text = Str(a, "query"),
                    App = Str(a, "app"),
                    Window = Str(a, "window"),
                    Since = When.Parse(Str(a, "since"), now),
                    Until = When.Parse(Str(a, "until"), now),
                };
                var result = await _mesh.SearchAsync(query, Math.Clamp(Int(a, "count") ?? 8, 1, 50), Str(a, "machine"));
                var content = await Listing(result.Shots, Bool(a, "include_images") ?? false, withText: true);
                if (result.Notes.Count > 0) content.Add(Text("Not covered: " + string.Join("; ", result.Notes)));
                return content;
            });

        yield return new McpTool("get_capture",
            "One capture by ref (MACHINE:ID from a listing): the image, its local path, and its screen text.",
            new JsonObject { ["ref"] = new JsonObject { ["type"] = "string", ["description"] = "MACHINE:ID, a local id, or a file path." } },
            ["ref"],
            async a =>
            {
                var shot = await _mesh.ResolveAsync(Str(a, "ref") ?? "") ?? throw new ArgumentException("no such capture");
                var content = await Listing([shot], includeImages: true, withText: false);
                var text = await _mesh.ScreenTextAsync(shot);
                content.Add(Text(string.IsNullOrWhiteSpace(text) ? "(no screen text)" : "Screen text:\n" + text));
                return content;
            });

        yield return new McpTool("get_screen_text",
            "Just the OCR'd screen text of a capture — cheap, no image.",
            new JsonObject { ["ref"] = new JsonObject { ["type"] = "string", ["description"] = "MACHINE:ID from a listing." } },
            ["ref"],
            async a =>
            {
                var shot = await _mesh.ResolveAsync(Str(a, "ref") ?? "") ?? throw new ArgumentException("no such capture");
                var text = await _mesh.ScreenTextAsync(shot);
                return new JsonArray(Text(string.IsNullOrWhiteSpace(text) ? "(no screen text yet)" : text));
            });

        yield return new McpTool("list_machines",
            "Machines in the user's esgee mesh that are reachable right now: capture counts, and whether each " +
            "lets agents take screenshots there (take_screenshot machine=…) and accepts show_on_shelf.",
            new JsonObject(),
            [],
            async _ =>
            {
                var sb = new StringBuilder($"{Mesh.LocalMachine} (this machine)\n");
                if (!_mesh.PeersConfigured) sb.Append("Peers are not set up on this machine; only local captures are visible.\n");
                foreach (var (info, ping) in await _mesh.PeersAsync(refresh: true))
                {
                    var caps = ping.EffectiveCapabilities;
                    var capture = caps.Contains(PeerProtocol.CapCapture) ? "agent capture on"
                        : caps.Contains(PeerProtocol.CapShelf) ? "agent capture off (the user can turn it on there: esgee tray icon → Peers → \"Let agents capture this screen\")"
                        : "no agent capture";
                    var shelf = caps.Contains(PeerProtocol.CapShelf) ? "shelf" : "no shelf";
                    sb.Append($"{ping.Machine}: {ping.Captures} captures, esgee {ping.Version}, {capture}, {shelf} ({info.BaseUrl})\n");
                }
                return new JsonArray(Text(sb.ToString().TrimEnd()));
            });

        yield return new McpTool("take_screenshot",
            "Take a screenshot yourself, right now, and get the image back — no help from the user. " +
            "mode \"screen\" (default) = the whole screen; \"window\" = one app window, named by window " +
            "(a title or app substring like \"Chrome\" or \"Visual Studio Code\") — captured even when it's " +
            "behind other windows, without bringing it forward (not if minimized); \"last\" = the user's " +
            "last-used region; \"region\" = ask the user to drag a box (waits for them; this machine only). " +
            "machine = capture another machine's screen instead (screen, window, or last; that machine must have " +
            "\"Let agents capture this screen\" turned on — list_machines shows which do). Every capture lands " +
            "in the user's archive and on their shelf, so it's never invisible to them.",
            new JsonObject
            {
                ["mode"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray("screen", "window", "last", "region"),
                    ["description"] = "Default \"screen\" (\"window\" when window is given).",
                },
                ["window"] = new JsonObject { ["type"] = "string", ["description"] = "For mode window: title or app-name substring, case-insensitive." },
                ["machine"] = new JsonObject { ["type"] = "string", ["description"] = "\"local\" (default) or a machine name from list_machines." },
            },
            [],
            async (a, call) =>
            {
                var window = Str(a, "window");
                var mode = Str(a, "mode")?.ToLowerInvariant() ?? (window is not null ? "window" : "screen");
                if (mode is not ("screen" or "window" or "last" or "region"))
                    throw new ArgumentException("mode must be screen, window, last, or region");
                if (mode == "window" && window is null)
                    throw new ArgumentException("mode window needs window: a title or app name, e.g. window=\"Chrome\"");

                var machine = Str(a, "machine");
                if (!Mesh.IsLocal(machine))
                {
                    if (mode == "region")
                        throw new ArgumentException("region waits for the user to drag on that screen, so it only runs locally; on another machine use screen, window, or last");
                    var remote = await _mesh.CaptureAsync(machine!, mode, window, call.Cancellation);
                    return await Listing([remote], includeImages: true, withText: false);
                }

                if (_resident is null) throw new InvalidOperationException("this host has no screen to capture");
                var line = mode == "window" ? $"capture window wait via:mcp {Uri.EscapeDataString(window!)}" : $"capture {mode} wait via:mcp";
                var reply = await _resident(line) ?? throw new InvalidOperationException(NotRunning);
                if (reply == "cancelled") return new JsonArray(Text("The user cancelled the capture."));
                if (reply == "busy") throw new InvalidOperationException("a capture is already in progress");
                if (reply.StartsWith("error ", StringComparison.Ordinal)) throw new InvalidOperationException(reply[6..]);
                if (!reply.StartsWith("ok ", StringComparison.Ordinal)) throw new InvalidOperationException(reply);
                var id = reply.Split(' ', 3)[1];
                var shot = await _mesh.ResolveAsync(id) ?? throw new InvalidOperationException($"capture {id} not found");
                return await Listing([shot], includeImages: true, withText: false);
            });

        yield return new McpTool("show_on_shelf",
            "Hand an image to the user: it appears as a card on their screenshot shelf (bottom-right of their " +
            "screen) and lands on their clipboard, ready to drag or paste into any app, and is saved in their " +
            "archive. Use it for visual output they'll want to look at or pass on — a chart or diagram you made, " +
            "an annotated or cropped screenshot, a render. Takes PNG, JPEG, GIF, BMP, TIFF, or WebP (stored as " +
            "PNG). machine = put it on another machine's shelf instead, e.g. the one their latest capture came " +
            "from, since that's probably where they're sitting.",
            new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "The image file, as a path on this machine." },
                ["note"] = new JsonObject { ["type"] = "string", ["description"] = "One line shown on the card (what it is)." },
                ["machine"] = new JsonObject { ["type"] = "string", ["description"] = "\"local\" (default) or a machine name from list_machines." },
            },
            ["path"],
            async (a, call) =>
            {
                var path = Path.GetFullPath(Str(a, "path") ?? throw new ArgumentException("path is required"));
                if (!File.Exists(path)) throw new ArgumentException($"no file at {path}");
                if (new FileInfo(path).Length > MaxHandOffBytes) throw new ArgumentException($"{Path.GetFileName(path)} is over {MaxHandOffBytes / 1024 / 1024} MB");
                var note = Str(a, "note")?.ReplaceLineEndings(" ").Trim();
                var (png, width, height) = LoadPng(path);

                var machine = Str(a, "machine");
                if (!Mesh.IsLocal(machine))
                {
                    var remote = await _mesh.ShowAsync(machine!, png, width, height, note, call.Cancellation);
                    return new JsonArray(Text($"On {remote.Machine}'s shelf and clipboard now as {remote.Ref} ({width}x{height})."));
                }

                if (_resident is null) throw new InvalidOperationException("this host has no shelf");
                if (await _resident("ping") is null) throw new InvalidOperationException(NotRunning);
                var shot = _mesh.SaveAgentImage(png, width, height);
                var reply = await _resident($"show {shot.Id} {Uri.EscapeDataString(note ?? "")}".TrimEnd())
                            ?? throw new InvalidOperationException(NotRunning);
                if (!reply.StartsWith("ok", StringComparison.Ordinal))
                    throw new InvalidOperationException(reply.StartsWith("error ", StringComparison.Ordinal) ? reply[6..] : reply);
                return new JsonArray(Text($"On the user's shelf and clipboard now as {Mesh.LocalMachine}:{shot.Id} " +
                                          $"({width}x{height}), saved at {shot.Path}."));
            });
    }

    /// <summary>The hand-off as PNG: re-encoded by the host's imaging when it
    /// has some, else accepted only if it already is a PNG.</summary>
    private (byte[] Png, int Width, int Height) LoadPng(string path)
    {
        try
        {
            if (_images is not null) return _images.ToPng(path);
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < 24 || bytes[0] != 0x89 || bytes[1] != (byte)'P' || bytes[2] != (byte)'N' || bytes[3] != (byte)'G')
                throw new NotSupportedException("not a PNG");
            var w = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
            var h = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
            return (bytes, w, h);
        }
        catch (Exception ex) when (ex is not IOException and not UnauthorizedAccessException)
        {
            throw new ArgumentException(
                $"{Path.GetFileName(path)} isn't an image esgee can show ({ex.Message}). " +
                (_images is null ? "This host accepts PNG only. " : "") +
                "For other files, tell the user the path instead.");
        }
    }

    /// <summary>A text block listing the captures, plus image blocks for up to
    /// MaxImagesPerResult of them. Remote captures are downloaded into the peer
    /// cache so every path printed is a real local file.</summary>
    private async Task<JsonArray> Listing(List<MeshShot> shots, bool includeImages, bool withText)
    {
        var content = new JsonArray();
        if (shots.Count == 0)
        {
            content.Add(Text("No captures found."));
            return content;
        }

        var sb = new StringBuilder();
        var images = new List<JsonNode>();
        foreach (var shot in shots)
        {
            string? path = null;
            try { path = await _mesh.MaterializeAsync(shot); }
            catch (Exception ex) { Log.Warn($"mcp: couldn't fetch {shot.Ref}: {ex.Message}"); }

            sb.Append($"[{shot.Ref}] {shot.TakenAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {shot.Width}x{shot.Height}");
            if (shot.IsVideo) sb.Append($" · video {TimeSpan.FromMilliseconds(shot.DurationMs):m\\:ss}");
            if (ShotOrigin.IsAgent(shot.Origin)) sb.Append($" · handed over by {shot.Origin}");
            else if (shot.Origin.Length > 0) sb.Append($" · from {shot.Origin}");
            sb.Append('\n');
            if (shot.WindowTitle is not null || shot.ProcessName is not null)
                sb.Append("  window: ").Append(Squash(shot.WindowTitle ?? "(untitled)", 120))
                  .Append(shot.ProcessName is null ? "" : $" ({shot.ProcessName})").Append('\n');
            sb.Append("  ").Append(path ?? "(file unavailable)").Append('\n');

            if (withText)
            {
                var text = await SafeText(shot);
                if (!string.IsNullOrWhiteSpace(text))
                    sb.Append("  text: ").Append(Squash(text, 220)).Append('\n');
            }

            if (includeImages && _images is not null && path is not null && images.Count < MaxImagesPerResult)
            {
                // A recording is represented by its preview frame.
                var still = shot.IsVideo ? path + ".png" : path;
                if (File.Exists(still))
                {
                    try
                    {
                        var (data, mime) = _images.Encode(still, AgentImageEdge);
                        images.Add(new JsonObject
                        {
                            ["type"] = "image",
                            ["data"] = Convert.ToBase64String(data),
                            ["mimeType"] = mime,
                        });
                    }
                    catch (Exception ex) { Log.Warn($"mcp: couldn't encode {still}: {ex.Message}"); }
                }
            }
        }

        content.Add(Text(sb.ToString().TrimEnd()));
        foreach (var image in images) content.Add(image);
        return content;
    }

    private async Task<string?> SafeText(MeshShot shot)
    {
        try { return await _mesh.ScreenTextAsync(shot); }
        catch { return null; }
    }

    // ---- helpers --------------------------------------------------------------

    public static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private static string Squash(string text, int max)
    {
        var flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= max ? flat : flat[..max] + "…";
    }

    public static string? Str(JsonObject a, string key) =>
        a[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length > 0 ? s.Trim() : null;

    public static int? Int(JsonObject a, string key) =>
        a[key] is JsonValue v ? v.TryGetValue<int>(out var i) ? i
            : v.TryGetValue<double>(out var d) ? (int)d
            : v.TryGetValue<string>(out var s) && int.TryParse(s, out var p) ? p : null : null;

    public static bool? Bool(JsonObject a, string key) =>
        a[key] is JsonValue v ? v.TryGetValue<bool>(out var b) ? b
            : v.TryGetValue<string>(out var s) && bool.TryParse(s, out var p) ? p : null : null;

    private static JsonObject Result(JsonNode id, JsonObject result) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    private static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };
}

/// <summary>One MCP tool: schema plus handler. Hosts add their own (projects).</summary>
public sealed class McpTool
{
    private readonly string _description;
    private readonly JsonObject _properties;
    private readonly string[] _required;

    public McpTool(string name, string description, JsonObject properties, string[] required,
        Func<JsonObject, Task<JsonArray>> run)
        : this(name, description, properties, required, (a, _) => run(a)) { }

    /// <summary>A tool that can wait: it gets the call's cancellation and a
    /// progress callback.</summary>
    public McpTool(string name, string description, JsonObject properties, string[] required,
        Func<JsonObject, McpCall, Task<JsonArray>> run)
    {
        Name = name;
        _description = description;
        _properties = properties;
        _required = required;
        RunWith = run;
    }

    public string Name { get; }
    public Func<JsonObject, McpCall, Task<JsonArray>> RunWith { get; }

    public Task<JsonArray> Run(JsonObject args, McpCall? call = null) => RunWith(args, call ?? McpCall.None);

    public JsonObject Describe() => new()
    {
        ["name"] = Name,
        ["description"] = _description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = _properties.DeepClone(),
            ["required"] = new JsonArray([.. _required.Select(r => (JsonNode)r)]),
        },
    };
}
