using System.Buffers.Binary;

namespace Esgee.Store;

/// <summary>
/// "Are these bytes a PNG at all?" — a header check, no decode, cheap enough
/// for every capture. It exists because other programs hand esgee buffers with
/// the right length and nothing in them: on HQ, 16 clipboard restores between
/// August and December 2026 published a zero-filled copy of an image esgee had
/// already saved, and each was archived as a new 0x0 capture.
/// </summary>
public static class PngBytes
{
    private static ReadOnlySpan<byte> Signature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Signature, an IHDR chunk where the format requires it, and a
    /// non-empty size. Says nothing about the pixels after the header.</summary>
    public static bool IsPng(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 24 &&
        bytes[..8].SequenceEqual(Signature) &&
        bytes.Slice(12, 4).SequenceEqual("IHDR"u8) &&
        BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]) > 0 &&
        BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]) > 0;

    /// <summary>For the log line when <see cref="IsPng"/> says no.</summary>
    public static string Describe(ReadOnlySpan<byte> bytes) =>
        bytes.Length == 0 ? "0 bytes"
        : bytes.IndexOfAnyExcept((byte)0) < 0 ? $"{bytes.Length} bytes, all zero"
        : $"{bytes.Length} bytes starting {Convert.ToHexString(bytes[..Math.Min(8, bytes.Length)])}";
}
