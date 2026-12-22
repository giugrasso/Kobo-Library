using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoboLibrary.Services.Kobo;

/// <summary>Rendu des caches de couverture Kobo (`.kobo-images/*.parsed` sont
/// des JPEG) : redimensionne la couverture locale aux dimensions exactes du
/// cache existant et encode en JPEG ; les caches « N3_FULL » (plein écran
/// e-ink) sont convertis en niveaux de gris comme l'original.</summary>
public static class KoboCoverImageRenderer
{
    public static (int Width, int Height) ReadDimensions(byte[] imageBytes)
    {
        using var stream = new MemoryStream(imageBytes, writable: false);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        return (frame.PixelWidth, frame.PixelHeight);
    }

    public static byte[] RenderJpeg(byte[] sourceImageBytes, int targetWidth, int targetHeight,
        bool grayscale, int quality = 85)
    {
        if (targetWidth <= 0 || targetHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetWidth), "Dimensions cibles invalides.");

        using var stream = new MemoryStream(sourceImageBytes, writable: false);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0)
            throw new InvalidDataException("Image source vide.");

        BitmapSource scaled = new TransformedBitmap(frame,
            new ScaleTransform((double)targetWidth / frame.PixelWidth,
                (double)targetHeight / frame.PixelHeight));
        if (grayscale)
            scaled = new FormatConvertedBitmap(scaled, PixelFormats.Gray8, null, 0);

        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(scaled));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }
}
