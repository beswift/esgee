using Esgee.Mcp;
using SkiaSharp;

namespace Esgee.Node;

/// <summary>The node's side of the IAgentImageEncoder seam, same contract as
/// the app's WPF encoder, so an agent on a node sees what an agent on Windows
/// sees. A capture that already fits (long edge ≤ maxEdge, PNG ≤ 2 MB) goes
/// out untouched. Anything bigger is scaled to maxEdge and sent as JPEG 90.</summary>
internal sealed class SkiaAgentImageEncoder : IAgentImageEncoder
{
    private const long KeepOriginalMaxBytes = 2 * 1024 * 1024;

    public (byte[] Data, string MimeType) Encode(string path, int maxEdge)
    {
        using var codec = SkiaImages.Open(File.OpenRead(path));
        int width = codec.Info.Width, height = codec.Info.Height;
        var longEdge = Math.Max(width, height);
        if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && longEdge <= maxEdge &&
            new FileInfo(path).Length <= KeepOriginalMaxBytes)
            return (File.ReadAllBytes(path), "image/png");

        using var upright = SkiaImages.DecodeUpright(codec, SKAlphaType.Premul);
        if (longEdge <= maxEdge)
            return (SkiaImages.Jpeg(upright, 90), "image/jpeg");

        // Fit the maxEdge box, aspect kept; only ever shrink.
        var scale = (double)maxEdge / longEdge;
        using var fitted = SkiaImages.Resize(upright,
            Math.Max(1, (int)Math.Round(upright.Width * scale)),
            Math.Max(1, (int)Math.Round(upright.Height * scale)));
        return (SkiaImages.Jpeg(fitted, 90), "image/jpeg");
    }

    /// <summary>show_on_shelf's hand-off (to another machine's shelf, since a
    /// node has none). A PNG goes through byte for byte, as with the WPF
    /// encoder. Any other accepted format is turned upright and re-encoded.</summary>
    public (byte[] Png, int Width, int Height) ToPng(string path)
    {
        var bytes = File.ReadAllBytes(path);
        using var codec = SkiaImages.Open(new MemoryStream(bytes, writable: false));
        if (codec.EncodedFormat == SKEncodedImageFormat.Png)
            return (bytes, codec.Info.Width, codec.Info.Height);

        using var upright = SkiaImages.DecodeUpright(codec, SKAlphaType.Unpremul);
        return (SkiaImages.Png(upright), upright.Width, upright.Height);
    }
}
