using Esgee.Peers;
using SkiaSharp;

namespace Esgee.Node;

/// <summary>The node's side of the IThumbEncoder seam, same contract as the
/// app's WPF encoder: a 448px-wide JPEG, aspect preserved, quality 80.</summary>
internal sealed class SkiaThumbEncoder : IThumbEncoder
{
    private const int Width = 448;

    public byte[] EncodeThumb(string sourcePath)
    {
        using var codec = SkiaImages.Open(File.OpenRead(sourcePath));
        // Upright BEFORE the resize: a phone JPEG's EXIF orientation must
        // rotate the pixels, and the thumb carries no metadata to rotate it
        // later. Otherwise an EXIF-honoring client (the Mac app's NSImage, any
        // browser) shows a shared item in a different orientation from a
        // Windows-encoded thumb of the same capture.
        using var upright = SkiaImages.DecodeUpright(codec, SKAlphaType.Premul);
        var height = Math.Max(1, (int)Math.Round(upright.Height * (double)Width / upright.Width));
        using var thumb = SkiaImages.Resize(upright, Width, height);
        return SkiaImages.Jpeg(thumb, 80);
    }
}
