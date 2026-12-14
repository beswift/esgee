using System.Runtime.InteropServices;
using SkiaSharp;

namespace Esgee.Node;

/// <summary>
/// The node's image codec (decode, rotate upright, resize, encode JPEG/PNG),
/// shared by <see cref="SkiaThumbEncoder"/> and <see cref="SkiaAgentImageEncoder"/>.
/// The Windows app uses WIC for this. On a Mac this code runs only in the
/// esgee-node helper inside esgee.app; the Swift app itself uses ImageIO.
///
/// SkiaSharp (MIT) replaced ImageSharp in 0.3.8. ImageSharp 3.1.12 has six
/// advisories, and the patched 3.2 line won't build Release without a Six
/// Labors license key.
///
/// Hardening, so a hostile file in the archive or a share upload reaches as
/// little decoder code as possible:
/// - Only PNG, JPEG, GIF, BMP and WebP decode. Skia identifies the format from
///   the bytes (the file name doesn't matter), and anything else throws before
///   a pixel is decoded.
/// - A header that claims more than <see cref="MaxPixels"/> throws before the
///   pixels are allocated.
/// Every caller already handles a throw (thumbnail 500, MCP skips the image).
/// </summary>
internal static class SkiaImages
{
    /// <summary>What esgee captures and hands around (PNG, JPEG, GIF), plus BMP
    /// and WebP an agent might make.</summary>
    private static readonly HashSet<SKEncodedImageFormat> Allowed =
    [
        SKEncodedImageFormat.Png, SKEncodedImageFormat.Jpeg, SKEncodedImageFormat.Gif,
        SKEncodedImageFormat.Bmp, SKEncodedImageFormat.Webp,
    ];

    /// <summary>150 MP, 600 MB decoded. Three 4K screens side by side are 25 MP
    /// and a long scrolling capture perhaps 80, so this only stops a forged
    /// header from asking for gigabytes.</summary>
    public const long MaxPixels = 150_000_000;

    /// <summary>Reads the header of the image in <paramref name="stream"/> and
    /// takes ownership of the stream. Throws unless the image is an allowed
    /// format of a sane size. Info is the stored size, before EXIF orientation.</summary>
    public static SKCodec Open(Stream stream)
    {
        var codec = SKCodec.Create(stream, out var result)
            ?? throw new InvalidDataException($"not a decodable image ({result})");
        try
        {
            if (!Allowed.Contains(codec.EncodedFormat))
                throw new InvalidDataException($"image format {codec.EncodedFormat} is not accepted");
            var (w, h) = (codec.Info.Width, codec.Info.Height);
            if (w <= 0 || h <= 0 || (long)w * h > MaxPixels)
                throw new InvalidDataException($"image size {w}x{h} is out of range");
            return codec;
        }
        catch
        {
            codec.Dispose();
            throw;
        }
    }

    /// <summary>The first frame as 8-bit sRGB pixels, turned upright per its
    /// EXIF orientation. The pixels are converted from any embedded color
    /// profile (a Mac's Display P3 screenshot, say) to sRGB. Premul for
    /// anything that will be resampled; Unpremul keeps a PNG's straight alpha
    /// exact.</summary>
    public static SKBitmap DecodeUpright(SKCodec codec, SKAlphaType alpha)
    {
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height,
            SKImageInfo.PlatformColorType, alpha, SKColorSpace.CreateSrgb());
        var bitmap = new SKBitmap(info);
        try
        {
            // IncompleteInput still decodes what's there (a truncated JPEG),
            // as browsers do; the rest of the frame stays blank.
            var result = codec.GetPixels(info, bitmap.GetPixels());
            if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                throw new InvalidDataException($"image decode failed ({result})");
            return Orient(bitmap, codec.EncodedOrigin);
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    /// <summary>Rotates/flips stored pixels to upright. Returns
    /// <paramref name="src"/> itself when there's nothing to do; otherwise a new
    /// bitmap, and <paramref name="src"/> is disposed. Plain pixel moves, so it
    /// is exact for either alpha type.</summary>
    private static SKBitmap Orient(SKBitmap src, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft or < SKEncodedOrigin.TopLeft or > SKEncodedOrigin.LeftBottom)
            return src;

        int w = src.Width, h = src.Height;
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var dst = new SKBitmap(src.Info.WithSize(swap ? h : w, swap ? w : h));
        var from = MemoryMarshal.Cast<byte, uint>(src.GetPixelSpan());
        var to = MemoryMarshal.Cast<byte, uint>(dst.GetPixelSpan());
        int fromStride = src.RowBytes / 4, toStride = dst.RowBytes / 4;

        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            // Where stored pixel (x, y) lands upright (EXIF orientations 2-8).
            var (ux, uy) = origin switch
            {
                SKEncodedOrigin.TopRight => (w - 1 - x, y),             // 2: mirrored
                SKEncodedOrigin.BottomRight => (w - 1 - x, h - 1 - y),  // 3: 180°
                SKEncodedOrigin.BottomLeft => (x, h - 1 - y),           // 4: flipped
                SKEncodedOrigin.LeftTop => (y, x),                      // 5: transposed
                SKEncodedOrigin.RightTop => (h - 1 - y, x),             // 6: 90° clockwise
                SKEncodedOrigin.RightBottom => (h - 1 - y, w - 1 - x),  // 7: transversed
                _ => (y, w - 1 - x),                                    // 8: 90° counter-clockwise
            };
            to[uy * toStride + ux] = from[y * fromStride + x];
        }

        src.Dispose();
        return dst;
    }

    /// <summary>A new <paramref name="width"/> × <paramref name="height"/> copy.
    /// Shrinking uses mipmapped trilinear sampling, which Skia treats as its
    /// high-quality downscale; enlarging uses Mitchell cubic.</summary>
    public static SKBitmap Resize(SKBitmap src, int width, int height)
    {
        var sampling = width < src.Width || height < src.Height
            ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
            : new SKSamplingOptions(SKCubicResampler.Mitchell);
        return src.Resize(src.Info.WithSize(width, height), sampling)
            ?? throw new InvalidOperationException($"resize to {width}x{height} failed");
    }

    /// <summary>JPEG at <paramref name="quality"/>, 4:2:0 like WIC's default.
    /// No metadata: orientation is in the pixels now, and they are already
    /// sRGB, so the image goes out untagged (no EXIF, no ICC profile). Alpha is
    /// dropped.</summary>
    public static byte[] Jpeg(SKBitmap bitmap, int quality) =>
        Encode(bitmap, p => p.Encode(new SKJpegEncoderOptions(quality,
            SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore)));

    /// <summary>PNG, untagged sRGB, no metadata.</summary>
    public static byte[] Png(SKBitmap bitmap) =>
        Encode(bitmap, p => p.Encode(SKEncodedImageFormat.Png, 100));

    private static byte[] Encode(SKBitmap bitmap, Func<SKPixmap, SKData?> encode)
    {
        using var untagged = new SKPixmap(bitmap.Info.WithColorSpace(null), bitmap.GetPixels(), bitmap.RowBytes);
        using var data = encode(untagged) ?? throw new InvalidOperationException("image encode failed");
        return data.ToArray();
    }
}
