using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;

namespace Esgee.Node;

/// <summary>
/// The only image formats the node lets ImageSharp decode: what esgee captures
/// and hands around (PNG, JPEG, GIF), plus BMP and WebP an agent might make.
/// Every Load/Identify/DetectFormat in the node goes through <see cref="Decoder"/>.
///
/// ImageSharp picks the decoder from the bytes, not the file name. Under
/// Configuration.Default, a share upload or archive file that is really a TIFF
/// reaches the TIFF decoder. 3.1.12's TIFF decoder has an unpatched heap
/// overwrite (GHSA-v76p-62qx-wwq2) and a hang (GHSA-wmxv-xphr-5c9g). The fix
/// is 3.2, but 3.2 won't build Release without a Six Labors license key. So the
/// package stays at 3.1.12, with TIFF (and TGA, PBM and QOI) left unregistered.
/// A file in one of those formats now fails to decode, and every caller already
/// handles that (thumbnail 500, MCP skips the image).
///
/// The other four 3.1.12 advisories don't reach the node:
/// - It never encodes TIFF (GHSA-j9gm-c75j-xc9q, GHSA-jjfr-hcj7-qf5w).
/// - It never runs HistogramEqualization (GHSA-j3p4-wp97-rph4).
/// - It never reads IccProfile.Entries (GHSA-gwg2-r3hj-4w44). Decoders keep the
///   profile as bytes and check only its header, and encoders copy those bytes.
/// </summary>
internal static class ImageSharpFormats
{
    public static readonly DecoderOptions Decoder = new()
    {
        Configuration = new Configuration(
            new PngConfigurationModule(),
            new JpegConfigurationModule(),
            new GifConfigurationModule(),
            new BmpConfigurationModule(),
            new WebpConfigurationModule()),
    };
}
