using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace CollimationCircles.Services.Indi;

// An image an INDI driver sent for an exposure; Format is the file extension the driver reported (for example ".fits").
internal sealed record IndiBlob(long Stamp, string Format, byte[] Data);

// Pixels are [x, y] or [x, y, plane] arrays with the first row at the top, the layout FitsUtils expects.
internal sealed record IndiFitsImage(Array Data, string? BayerPattern);

// Reads the uncompressed FITS images INDI camera drivers send. Only the keywords needed to build the pixel array are interpreted.
internal static class IndiFitsReader
{
    private const int BlockSize = 2880;
    private const int CardSize = 80;

    public static bool IsFits(ReadOnlySpan<byte> data) => data.StartsWith("SIMPLE"u8);

    public static IndiFitsImage Read(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var header = ReadHeader(data, out var dataOffset);
        var bitpix = RequireInt(header, "BITPIX");
        var axes = RequireInt(header, "NAXIS");
        if (axes is not (2 or 3)) throw new InvalidDataException($"Unsupported FITS image with {axes} axes.");
        var width = RequireInt(header, "NAXIS1");
        var height = RequireInt(header, "NAXIS2");
        var planes = axes == 3 ? RequireInt(header, "NAXIS3") : 1;
        if (width <= 0 || height <= 0 || planes <= 0) throw new InvalidDataException("The FITS image has no pixels.");

        var bzero = header.TryGetValue("BZERO", out var zero) && double.TryParse(zero, NumberStyles.Float, CultureInfo.InvariantCulture, out var z) ? z : 0;
        var size = Math.Abs(bitpix) / 8;
        if ((long)width * height * planes * size > data.Length - dataOffset)
            throw new InvalidDataException("The FITS image data is truncated.");

        // FITS stores the bottom row first; a top-down order only needs the Bayer pattern adjusted when it flips an even row count.
        var flip = !header.TryGetValue("ROWORDER", out var order) || !order.StartsWith("TOP", StringComparison.OrdinalIgnoreCase);
        var layout = new Layout(data, dataOffset, width, height, planes, size, flip);
        Array pixels = bitpix switch
        {
            8 => Build(layout, span => span[0]),
            16 when bzero == 32768 => Build(layout, span => (ushort)(BinaryPrimitives.ReadUInt16BigEndian(span) ^ 0x8000)),
            16 => Build(layout, span => BinaryPrimitives.ReadInt16BigEndian(span)),
            32 when bzero == 2147483648 => Build(layout, span => BinaryPrimitives.ReadUInt32BigEndian(span) ^ 0x80000000u),
            32 => Build(layout, span => BinaryPrimitives.ReadInt32BigEndian(span)),
            -32 => Build(layout, span => BinaryPrimitives.ReadSingleBigEndian(span)),
            -64 => Build(layout, span => BinaryPrimitives.ReadDoubleBigEndian(span)),
            _ => throw new InvalidDataException($"Unsupported FITS BITPIX {bitpix}.")
        };

        header.TryGetValue("BAYERPAT", out var bayer);
        if (flip && height % 2 == 0) bayer = FlipPattern(bayer);
        return new IndiFitsImage(pixels, bayer);
    }

    private sealed record Layout(byte[] Data, int Offset, int Width, int Height, int Planes, int Size, bool Flip);

    private delegate T Reader<out T>(ReadOnlySpan<byte> value);

    private static Array Build<T>(Layout layout, Reader<T> read)
    {
        var (data, offset, width, height, planes, size, flip) = layout;
        Array result = planes == 1 ? new T[width, height] : new T[width, height, planes];
        for (var plane = 0; plane < planes; plane++)
        {
            for (var row = 0; row < height; row++)
            {
                var y = flip ? height - 1 - row : row;
                var start = offset + ((plane * height + row) * width) * size;
                for (var x = 0; x < width; x++)
                {
                    var value = read(data.AsSpan(start + x * size, size));
                    if (planes == 1) ((T[,])result)[x, y] = value;
                    else ((T[,,])result)[x, y, plane] = value;
                }
            }
        }
        return result;
    }

    private static string? FlipPattern(string? pattern) => pattern?.Trim().ToUpperInvariant() switch
    {
        "RGGB" => "GBRG",
        "GBRG" => "RGGB",
        "GRBG" => "BGGR",
        "BGGR" => "GRBG",
        _ => pattern
    };

    private static Dictionary<string, string> ReadHeader(byte[] data, out int dataOffset)
    {
        var header = new Dictionary<string, string>(StringComparer.Ordinal);
        var offset = 0;
        while (true)
        {
            if (offset + BlockSize > data.Length) throw new InvalidDataException("The FITS header is truncated.");
            for (var card = 0; card < BlockSize / CardSize; card++)
            {
                var text = Encoding.ASCII.GetString(data, offset + card * CardSize, CardSize);
                var key = text[..8].TrimEnd();
                if (key == "END")
                {
                    dataOffset = offset + BlockSize;
                    return header;
                }
                if (text[8] == '=') header[key] = ParseValue(text[10..]);
            }
            offset += BlockSize;
        }
    }

    private static string ParseValue(string text)
    {
        var value = text.Trim();
        if (value.StartsWith('\''))
        {
            var close = value.IndexOf('\'', 1);
            return (close < 0 ? value[1..] : value[1..close]).Trim();
        }
        var comment = value.IndexOf('/');
        return (comment < 0 ? value : value[..comment]).Trim();
    }

    private static int RequireInt(Dictionary<string, string> header, string key) =>
        header.TryGetValue(key, out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidDataException($"The FITS header has no valid {key}.");
}
