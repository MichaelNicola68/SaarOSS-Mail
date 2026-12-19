// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;

namespace SaarOSS.Mail.Services;

public readonly record struct ContactImageDimensions(int Width, int Height, bool Png);

public static class ContactPhotoRules
{
    public const int MaximumInput = 4 * 1024 * 1024, MaximumPhoto = 180 * 1024, AvatarSize = 192;
    private static ReadOnlySpan<byte> PngMagic => [137, 80, 78, 71, 13, 10, 26, 10];

    public static ContactImageDimensions Inspect(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 24 or > MaximumInput) throw new InvalidDataException("Das Foto überschreitet das Dateilimit oder ist unvollständig.");
        if (bytes.StartsWith(PngMagic) && bytes[8..16].SequenceEqual(new byte[] { 0, 0, 0, 13, 73, 72, 68, 82 }))
            return Limit(BinaryPrimitives.ReadInt32BigEndian(bytes[16..20]), BinaryPrimitives.ReadInt32BigEndian(bytes[20..24]), png: true);
        if (bytes[0] == 255 && bytes[1] == 216)
        {
            var end = Math.Min(bytes.Length, 512 * 1024);
            for (var index = 2; index + 4 < end;)
            {
                if (bytes[index++] != 255) break;
                while (index < end && bytes[index] == 255) index++;
                if (index + 2 >= end) break;
                var marker = bytes[index++];
                var length = BinaryPrimitives.ReadUInt16BigEndian(bytes[index..]);
                if (length < 2 || index + length > end) break;
                if (marker is 0xC0 or 0xC1 or 0xC2 && length >= 8)
                    return Limit(BinaryPrimitives.ReadUInt16BigEndian(bytes[(index + 5)..]), BinaryPrimitives.ReadUInt16BigEndian(bytes[(index + 3)..]), png: false);
                if (marker is 0xDA or 0xD9) break;
                index += length;
            }
        }
        throw new InvalidDataException("Erlaubt sind lokale, lesbare JPG- und PNG-Bilder.");
    }

    public static bool IsNormalized(byte[] photo)
    {
        if (photo.Length > MaximumPhoto) return false;
        try { return Inspect(photo) is { Png: true, Width: <= AvatarSize, Height: <= AvatarSize }; }
        catch (InvalidDataException) { return false; }
    }

    private static ContactImageDimensions Limit(int width, int height, bool png) =>
        width is > 0 and <= 4096 && height is > 0 and <= 4096 && (long)width * height <= 8_000_000
            ? new(width, height, png) : throw new InvalidDataException("Das Bild überschreitet die zulässige Pixelgröße.");
}

