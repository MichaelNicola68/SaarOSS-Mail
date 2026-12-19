// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.IO.Compression;

namespace SaarOSS.Mail.Services;

public static class MailImageRules
{
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(index =>
    {
        var remainder = (uint)index;
        for (var bit = 0; bit < 8; bit++)
            remainder = (remainder & 1) == 0 ? remainder >> 1 : 0xedb88320u ^ (remainder >> 1);
        return remainder;
    }).ToArray();

    public static ContactImageDimensions Validate(byte[] png)
    {
        if (png.Length > SafeMailHtml.MaximumImageBytes)
            throw new InvalidDataException("Ein eingebettetes Bild ist zu groß.");
        var size = ContactPhotoRules.Inspect(png);
        if (!size.Png || size.Width > SafeMailHtml.MaximumImageSide || size.Height > SafeMailHtml.MaximumImageSide ||
            png.Length < 45 || png[24] != 8 || png[25] is not (2 or 6) || png[26] != 0 || png[27] != 0 || png[28] != 0)
            throw new InvalidDataException("Das eingebettete Bild muss als bereinigtes RGB-PNG vorliegen.");
        var span = png.AsSpan();
        using var compressed = new MemoryStream();
        var ended = false;
        var imageData = false;
        for (var position = 8; position <= span.Length - 12;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(span[position..]);
            if (length < 0 || length > span.Length - position - 12) throw new InvalidDataException("Ein PNG-Abschnitt ist unvollständig.");
            var type = span.Slice(position + 4, 4);
            var payload = span.Slice(position + 8, length);
            var checksum = uint.MaxValue;
            foreach (var value in span.Slice(position + 4, length + 4))
                checksum = CrcTable[(checksum ^ value) & 255] ^ (checksum >> 8);
            if (~checksum != BinaryPrimitives.ReadUInt32BigEndian(span[(position + 8 + length)..]))
                throw new InvalidDataException("Die PNG-Prüfsumme ist ungültig.");
            position += 12 + length;
            if (type.SequenceEqual("IDAT"u8)) { compressed.Write(payload); imageData = true; continue; }
            if (type.SequenceEqual("IEND"u8)) { ended = position == span.Length && length == 0; break; }
            if (imageData || !(type.SequenceEqual("IHDR"u8) && position == 33 ||
                type.SequenceEqual("pHYs"u8) && length == 9 || type.SequenceEqual("sRGB"u8) && length == 1 ||
                type.SequenceEqual("gAMA"u8) && length == 4 || type.SequenceEqual("cHRM"u8) && length == 32))
                throw new InvalidDataException("Das PNG enthält zusätzliche oder nicht unterstützte Bildinformationen.");
        }
        if (!ended || !imageData) throw new InvalidDataException("Das PNG ist unvollständig.");
        compressed.Position = 0;
        var line = new byte[size.Width * (png[25] == 6 ? 4 : 3) + 1];
        using var pixels = new ZLibStream(compressed, CompressionMode.Decompress);
        try
        {
            for (var row = 0; row < size.Height; row++)
            {
                pixels.ReadExactly(line);
                if (line[0] > 4) throw new InvalidDataException("Das PNG enthält einen ungültigen Zeilenfilter.");
            }
            if (pixels.ReadByte() != -1) throw new InvalidDataException("Die PNG-Pixeldaten überschreiten die angegebenen Abmessungen.");
        }
        catch (EndOfStreamException error) { throw new InvalidDataException("Die PNG-Pixeldaten sind unvollständig.", error); }
        return size;
    }
}
