using System.IO;
using System.Windows.Media.Imaging;
using Esgee.Mcp;

namespace Esgee.Interop;

/// <summary>
/// Captures sized for an agent's eyes. A capture that already fits is sent as
/// the original PNG (crisp text, no re-encode); a bigger one — ultrawide grabs
/// especially — is decoded straight to the target size (never the full
/// bitmap) and sent as a high-quality JPEG. Vision models price images by
/// pixel count, so the downscale saves tokens as well as bytes. Frozen,
/// dispatcher-free, safe on any thread — same pattern as WpfThumbEncoder.
/// </summary>
internal sealed class WpfAgentImageEncoder : IAgentImageEncoder
{
    private const long KeepOriginalMaxBytes = 2 * 1024 * 1024;

    public (byte[] Data, string MimeType) Encode(string path, int maxEdge)
    {
        int width, height;
        using (var probe = File.OpenRead(path))
        {
            var frame = BitmapDecoder.Create(probe, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            (width, height) = (frame.PixelWidth, frame.PixelHeight);
        }

        var isPng = path.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
        if (isPng && Math.Max(width, height) <= maxEdge && new FileInfo(path).Length <= KeepOriginalMaxBytes)
            return (File.ReadAllBytes(path), "image/png");

        using var fs = File.OpenRead(path);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.StreamSource = fs;
        // Setting one dimension preserves the aspect ratio.
        if (width >= height) bmp.DecodePixelWidth = Math.Min(width, maxEdge);
        else bmp.DecodePixelHeight = Math.Min(height, maxEdge);
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.EndInit();
        bmp.Freeze();

        var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return (ms.ToArray(), "image/jpeg");
    }

    /// <summary>An agent's hand-off as the PNG the archive stores: a PNG
    /// passes through byte for byte; anything WIC can decode (JPEG, GIF — first
    /// frame — BMP, TIFF, WebP with the codec) is re-encoded losslessly.</summary>
    public (byte[] Png, int Width, int Height) ToPng(string path)
    {
        var bytes = File.ReadAllBytes(path);
        using var input = new MemoryStream(bytes, writable: false);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        if (decoder is PngBitmapDecoder) return (bytes, frame.PixelWidth, frame.PixelHeight);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(frame));
        using var output = new MemoryStream();
        encoder.Save(output);
        return (output.ToArray(), frame.PixelWidth, frame.PixelHeight);
    }
}
