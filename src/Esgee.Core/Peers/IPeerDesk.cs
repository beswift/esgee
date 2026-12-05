using Esgee.Store;

namespace Esgee.Peers;

/// <summary>
/// What a desktop resident lends the peer API so agents on other machines can
/// act on this one: take a screenshot on request, and put an agent's hand-off
/// on the shelf. The headless node and `--serve` have no desk, so they never
/// advertise "capture" or "shelf" and the /capture route doesn't exist there.
/// </summary>
public interface IPeerDesk
{
    /// <summary>The per-machine "Let agents capture this screen" switch. Read
    /// per request, so the tray toggle takes effect immediately.</summary>
    bool RemoteCaptureAllowed { get; }

    /// <summary>Runs a capture through the normal pipeline and answers in the
    /// command-channel grammar: "ok &lt;id&gt; &lt;path&gt;", "busy", "cancelled",
    /// or "error &lt;why&gt;".</summary>
    Task<string> CaptureAsync(string mode, string? window, string requestedBy);

    /// <summary>An agent's file already saved into this archive (via /ingest):
    /// carry it through the rest of the pipeline — shelf → clipboard → index.
    /// <paramref name="from"/> is the sender's origin ("agent@MACHINE"), which
    /// can differ from the row's when the image was already archived.</summary>
    void ShowOnShelf(Shot shot, string? note, string from);
}
