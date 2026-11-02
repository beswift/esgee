using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Esgee.Peers;
using Esgee.Store;

namespace Esgee.Mcp;

/// <summary>Platform seam: shrink a capture to something an agent can look at
/// (long edge ≤ maxEdge). The Windows app supplies WPF imaging; a host without
/// one passes null and tools return paths and text only.</summary>
public interface IAgentImageEncoder
{
    (byte[] Data, string MimeType) Encode(string path, int maxEdge);
}

/// <summary>
/// esgee as an MCP server (stdio, newline-delimited JSON-RPC 2.0). Agents —
/// Claude Code, the Claude desktop app, Codex — launch `esgee --mcp` and get
/// tools over the whole mesh: the newest capture from any machine, screen-text
/// search everywhere, a capture's image + OCR text, and (on a machine with a
/// resident) taking a screenshot. It's a separate short-lived process the
/// agent owns: zero cost to the resident until an agent asks for something.
/// </summary>
/// <remarks>
/// Protocol: the 2025-11-25 initialize handshake (echoing older versions a
/// client asks for). Unknown methods — including the 2026 "server/discover"
/// probe — get -32601 so probing clients fall back to initialize. Nothing but
/// MCP messages ever goes to stdout; diagnostics go to esgee.log. Exits on
/// stdin EOF.
/// </remarks>
public sealed class McpServer
{
    private const string LatestProtocol = "2025-11-25";
    private static readonly HashSet<string> Supported = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
    private const int AgentImageEdge = 1568; // Claude's vision sweet spot: full detail, no server-side downscale
    private const int MaxImagesPerResult = 3;

    private readonly Mesh _mesh;
    private readonly IAgentImageEncoder? _images;
    private readonly Func<string, Task<string?>>? _capture;
    private readonly List<McpTool> _tools;

    /// <param name="capture">Runs "capture &lt;mode&gt; wait" on this machine's
    /// resident and returns its reply; null where there is no resident (node).</param>
    public McpServer(Mesh mesh, IAgentImageEncoder? images, Func<string, Task<string?>>? capture,
        IEnumerable<McpTool>? extraTools = null)
    {
        _mesh = mesh;
        _images = images;
        _capture = capture;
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

            // Requests run concurrently: a region capture waiting on the user
            // must not stall a quick text lookup issued meanwhile.
            inflight.RemoveAll(t => t.IsCompleted);
            inflight.Add(Task.Run(async () =>
            {
                var reply = await HandleAsync(msg);
                if (reply is not null) await Send(reply);
            }, ct));
        }

        await Task.WhenAll(inflight);
        Log.Info("mcp: stdin closed; exiting");
    }

    private async Task<JsonObject?> HandleAsync(JsonObject msg)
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
                            "esgee is the user's screenshot archive across all their machines. When the user mentions " +
                            "a screenshot, capture, recording, or 'what I just grabbed', call latest_captures (it covers " +
                            "every machine). Use search_captures to find old captures by words that were on screen. " +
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

                    Log.Info($"mcp: {name} {args.ToJsonString()}");
                    try
                    {
                        var content = await tool.Run(args);
                        return Result(id, new JsonObject { ["content"] = content, ["isError"] = false });
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"mcp: {name} failed: {ex.Message}");
                        return Result(id, new JsonObject
                        {
                            ["content"] = new JsonArray(Text(ex.Message)),
                            ["isError"] = true,
                        });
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

        yield return new McpTool("latest_captures",
            "The user's most recent screenshots/recordings, newest first, across all their machines. " +
            "Call this whenever the user refers to a capture they just took. Returns refs, local file paths, " +
            "and (by default) the images themselves.",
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

        yield return new McpTool("search_captures",
            "Find captures by words that were visible on screen (OCR full-text search), on every machine.",
            new JsonObject
            {
                ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Words that were on screen." },
                ["count"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 50, ["description"] = "Max results (default 8)." },
                ["machine"] = machineProp.DeepClone(),
                ["include_images"] = new JsonObject { ["type"] = "boolean", ["description"] = "Attach images of the top results. Default false." },
            },
            ["query"],
            async a =>
            {
                var query = Str(a, "query") ?? throw new ArgumentException("query is required");
                var shots = await _mesh.SearchAsync(query, Math.Clamp(Int(a, "count") ?? 8, 1, 50), Str(a, "machine"));
                return await Listing(shots, Bool(a, "include_images") ?? false, withText: true);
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
            "Machines in the user's esgee mesh that are reachable right now, with capture counts.",
            new JsonObject(),
            [],
            async _ =>
            {
                var sb = new StringBuilder($"{Mesh.LocalMachine} (this machine)\n");
                if (!_mesh.PeersConfigured) sb.Append("Peers are not set up on this machine; only local captures are visible.\n");
                foreach (var (info, ping) in await _mesh.PeersAsync(refresh: true))
                    sb.Append($"{ping.Machine}: {ping.Captures} captures, esgee {ping.Version} ({info.BaseUrl})\n");
                return new JsonArray(Text(sb.ToString().TrimEnd()));
            });

        if (_capture is not null)
        {
            yield return new McpTool("take_screenshot",
                "Take a screenshot on this machine now and return it. \"screen\" = whole screen, " +
                "\"last\" = the user's last-used region, \"region\" = ask the user to drag a region " +
                "(waits for them). It lands in the user's archive and shelf like any capture.",
                new JsonObject
                {
                    ["mode"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("screen", "last", "region"),
                        ["description"] = "Default \"screen\".",
                    },
                },
                [],
                async a =>
                {
                    var mode = Str(a, "mode") ?? "screen";
                    if (mode is not ("screen" or "last" or "region")) throw new ArgumentException("mode must be screen, last, or region");
                    var reply = await _capture(mode) ?? throw new InvalidOperationException("esgee isn't running on this machine. Ask the user to start it (Start menu → esgee); agents don't start it themselves.");
                    if (reply == "cancelled") return new JsonArray(Text("The user cancelled the capture."));
                    if (reply == "busy") throw new InvalidOperationException("a capture is already in progress");
                    if (!reply.StartsWith("ok ")) throw new InvalidOperationException(reply);
                    var id = reply.Split(' ', 3)[1];
                    var shot = await _mesh.ResolveAsync(id) ?? throw new InvalidOperationException($"capture {id} not found");
                    return await Listing([shot], includeImages: true, withText: false);
                });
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
            sb.Append('\n').Append("  ").Append(path ?? "(file unavailable)").Append('\n');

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

    private static string Squash(string text, int max)
    {
        var flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= max ? flat : flat[..max] + "…";
    }

    public static string? Str(JsonObject a, string key) =>
        a[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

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
public sealed class McpTool(string name, string description, JsonObject properties, string[] required,
    Func<JsonObject, Task<JsonArray>> run)
{
    public string Name { get; } = name;
    public Func<JsonObject, Task<JsonArray>> Run { get; } = run;

    public JsonObject Describe() => new()
    {
        ["name"] = Name,
        ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties.DeepClone(),
            ["required"] = new JsonArray([.. required.Select(r => (JsonNode)r)]),
        },
    };
}
