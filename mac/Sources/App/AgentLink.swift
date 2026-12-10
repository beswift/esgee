import Foundation

/// "Connect my agents" on the Mac (docs/INTEGRATIONS.md): Claude Code and
/// Codex get esgee's MCP tools — latest captures, OCR search and capture
/// images from every machine in the mesh — with no setup commands pasted.
///
/// None of it is reimplemented in Swift. The app bundle carries esgee-node,
/// the C# headless node (`Contents/Helpers`, put there at build time by
/// mac/Scripts/bundle-esgee-node.sh): its `mcp` verb is the server agents
/// launch, reading this app's own settings.json and `~/esgee` index
/// read-only, and its `agents` verb is the registration code the Windows
/// tray toggle runs (Core's AgentSetup: the claude CLI, ~/.codex/config.toml,
/// the esgee skill). This file runs that helper and reads its one-line JSON.
/// Mirrors src/Esgee/AgentLink.cs.
enum AgentLink {
    struct Report: Decodable, Sendable {
        let agent: String
        /// connected | stale | off | notinstalled | foreign | failed
        let state: String
        let detail: String
        let changed: Bool
    }

    struct Result: Decodable, Sendable {
        /// The command line agents launch: "<bundle>/Contents/Helpers/esgee-node mcp".
        let target: String
        let ok: Bool
        let changed: Bool
        /// The menu's status line — "✓ connected: Claude Code, Codex" or the
        /// first problem; worded by Core so both platforms say the same thing.
        let summary: String
        let reports: [Report]

        /// One line per piece, for the status row's tooltip.
        var details: String {
            reports.map { "\($0.agent): \($0.detail)" }.joined(separator: "\n")
        }
    }

    enum Verb: String, Sendable {
        case status, connect, disconnect
    }

    /// The bundled helper, or nil when this build has none (the build
    /// machine had no .NET SDK — the menu item is then disabled, not broken).
    static var helper: URL? {
        let url = Bundle.main.bundleURL
            .appendingPathComponent("Contents/Helpers/esgee-node", isDirectory: false)
        return FileManager.default.isExecutableFile(atPath: url.path) ? url : nil
    }

    /// Runs `esgee-node agents <verb> --json` and decodes the answer. Blocks
    /// for as long as the helper does — `connect` may run the claude CLI for
    /// several seconds — so never call it on the main actor. Every failure
    /// comes back as a Result, never a throw: the menu always has a line.
    static func run(_ verb: Verb, helper: URL? = AgentLink.helper) -> Result {
        guard let helper else {
            return failure("this esgee build doesn't include esgee-node")
        }

        let proc = Process()
        proc.executableURL = helper
        proc.arguments = ["agents", verb.rawValue, "--json"]
        let out = Pipe()
        proc.standardOutput = out
        // The helper logs to the shared esgee.log; its stderr carries only a
        // usage line. Discarding it also means a chatty stderr can never fill
        // a pipe nobody drains while stdout is being read.
        proc.standardError = FileHandle.nullDevice
        proc.standardInput = FileHandle.nullDevice

        do {
            try proc.run()
        } catch {
            return failure("couldn't start esgee-node: \(error.localizedDescription)")
        }
        let data = out.fileHandleForReading.readDataToEndOfFile()
        proc.waitUntilExit()

        // One JSON object on the last non-empty line; anything else is a
        // crash or a helper too old to know --json.
        let lastLine = String(decoding: data, as: UTF8.self)
            .split(whereSeparator: \.isNewline).last.map(String.init) ?? ""
        guard let result = try? JSONDecoder().decode(Result.self, from: Data(lastLine.utf8)) else {
            return failure("esgee-node agents \(verb.rawValue) exited \(proc.terminationStatus) " +
                           "without an answer (see esgee.log)")
        }
        return result
    }

    private static func failure(_ why: String) -> Result {
        Result(target: "", ok: false, changed: false, summary: "⚠ \(why)",
               reports: [Report(agent: "esgee", state: "failed", detail: why, changed: false)])
    }
}
