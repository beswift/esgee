using Esgee.Mcp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Processing;

namespace Esgee.Node;

/// <summary>ImageSharp's side of the IAgentImageEncoder seam — same contract
/// as the app's WPF encoder, so an agent on a node sees what an agent on
/// Windows sees: a capture that already fits (long edge ≤ maxEdge, ≤ 2 MB PNG)
/// goes out untouched; anything bigger is scaled to maxEdge and sent as JPEG 90.</summary>
internal sealed class ImageSharpAgentImageEncoder : IAgentImageEncoder
{
    private const long KeepOriginalMaxBytes = 2 * 1024 * 1024;

    public (byte[] Data, string MimeType) Encode(string path, int maxEdge)
    {
        var info = Image.Identify(ImageSharpFormats.Decoder, path);
        var longEdge = Math.Max(info.Width, info.Height);
        if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && longEdge <= maxEdge &&
            new FileInfo(path).Length <= KeepOriginalMaxBytes)
            return (File.ReadAllBytes(path), "image/png");

        using var image = Image.Load(ImageSharpFormats.Decoder, path);
        image.Mutate(x =>
        {
            x.AutoOrient();
            // Max mode fits the box keeping aspect; only ever shrink.
            if (longEdge > maxEdge)
                x.Resize(new ResizeOptions { Mode = ResizeMode.Max, Size = new Size(maxEdge, maxEdge) });
        });
        using var ms = new MemoryStream();
        image.Save(ms, new JpegEncoder { Quality = 90, SkipMetadata = true });
        return (ms.ToArray(), "image/jpeg");
    }

    /// <summary>show_on_shelf's hand-off (to another machine's shelf, since a
    /// node has none): a PNG goes through byte-for-byte, like the WPF encoder;
    /// anything else ImageSharp reads is upright-rotated and re-encoded.</summary>
    public (byte[] Png, int Width, int Height) ToPng(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (Image.DetectFormat(ImageSharpFormats.Decoder, bytes) is PngFormat)
        {
            var info = Image.Identify(ImageSharpFormats.Decoder, bytes);
            return (bytes, info.Width, info.Height);
        }

        using var image = Image.Load(ImageSharpFormats.Decoder, bytes);
        image.Mutate(x => x.AutoOrient());
        using var ms = new MemoryStream();
        image.Save(ms, new PngEncoder());
        return (ms.ToArray(), image.Width, image.Height);
    }
}
