// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal static class EditorImageAdapter
{
    public static EmbeddedMailImage Read(string path)
    {
        var input = ContactTransferFiles.ReadLocalFile(path, ContactPhotoRules.MaximumInput);
        var guess = ContactPhotoRules.Inspect(input);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (guess.Png ? extension != ".png" : extension is not (".jpg" or ".jpeg"))
            throw new InvalidDataException("Dateiendung und tatsächliches Bildformat stimmen nicht überein.");
        using var buffer = new MemoryStream(input, writable: false);
        BitmapDecoder decoder = guess.Png
            ? new PngBitmapDecoder(buffer, BitmapCreateOptions.None, BitmapCacheOption.OnLoad)
            : new JpegBitmapDecoder(buffer, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count != 1 || decoder.Frames[0].PixelWidth != guess.Width || decoder.Frames[0].PixelHeight != guess.Height)
            throw new InvalidDataException("Die Bilddatei enthält unerwartete Daten.");
        return Clean(decoder.Frames[0]);
    }

    public static EmbeddedMailImage Clean(BitmapSource source)
    {
        if (source.PixelWidth is <= 0 or > 4096 || source.PixelHeight is <= 0 or > 4096 ||
            (long)source.PixelWidth * source.PixelHeight > 8_000_000)
            throw new InvalidDataException("Das Bild überschreitet die zulässige Pixelgröße.");
        var ratio = Math.Min(1d, (double)SafeMailHtml.MaximumImageSide / Math.Max(source.PixelWidth, source.PixelHeight));
        if (ratio < 1) source = new TransformedBitmap(source, new ScaleTransform(ratio, ratio));
        var bitmap = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        var clean = BitmapSource.Create(bitmap.PixelWidth, bitmap.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(clean));
        using var output = new MemoryStream();
        png.Save(output);
        var result = output.ToArray();
        _ = MailImageRules.Validate(result);
        return new(Guid.NewGuid(), result);
    }

    public static BitmapSource Display(EmbeddedMailImage image)
    {
        using var buffer = new MemoryStream(image.Png, writable: false);
        var frame = new PngBitmapDecoder(buffer, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        frame.Freeze();
        return frame;
    }
}
