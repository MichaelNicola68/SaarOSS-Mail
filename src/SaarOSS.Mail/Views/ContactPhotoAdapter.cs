// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal static class ContactPhotoAdapter
{
    internal static byte[] Normalize(byte[] input, string? extension = null)
    {
        var info = ContactPhotoRules.Inspect(input);
        if (extension is not null && (info.Png ? extension != ".png" : extension is not (".jpg" or ".jpeg")))
            throw new InvalidDataException("Dateiendung und tatsächliches Bildformat stimmen nicht überein.");
        using var source = new MemoryStream(input, writable: false);
        BitmapDecoder decoder = info.Png
            ? new PngBitmapDecoder(source, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad)
            : new JpegBitmapDecoder(source, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count != 1 || decoder.Frames[0].PixelWidth != info.Width || decoder.Frames[0].PixelHeight != info.Height)
            throw new InvalidDataException("Das Foto enthält unerwartete Bilddaten.");
        var ratio = Math.Min(1d, (double)ContactPhotoRules.AvatarSize / Math.Max(info.Width, info.Height));
        BitmapSource sized = ratio < 1 ? new TransformedBitmap(decoder.Frames[0], new ScaleTransform(ratio, ratio)) : decoder.Frames[0];
        var converted = new FormatConvertedBitmap(sized, PixelFormats.Bgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        var clean = BitmapSource.Create(converted.PixelWidth, converted.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(clean));
        using var output = new MemoryStream();
        encoder.Save(output);
        var result = output.ToArray();
        if (!ContactPhotoRules.IsNormalized(result)) throw new InvalidDataException("Das Kontaktfoto ist nach dem Skalieren zu groß.");
        return result;
    }

    internal static ImageSource? Display(byte[]? input)
    {
        if (input is null || !ContactPhotoRules.IsNormalized(input)) return null;
        try
        {
            using var source = new MemoryStream(input, writable: false);
            var image = new PngBitmapDecoder(source, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException) { return null; }
    }
}

