using System.IO;
using System.Windows;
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

    /// <summary>Vrai si le rapport largeur/hauteur de l'image est déjà celui
    /// du cadre Kobo (tolérance relative), donc qu'aucun recadrage n'est
    /// nécessaire.</summary>
    public static bool IsAspectRatio(byte[] imageBytes, int frameWidth, int frameHeight, double tolerance = 0.005)
    {
        var (width, height) = ReadDimensions(imageBytes);
        if (width <= 0 || height <= 0)
            return false;
        var target = (double)frameWidth / frameHeight;
        return Math.Abs((double)width / height - target) <= target * tolerance;
    }

    /// <summary>Résolution minimale de la couverture normalisée : la taille de
    /// l'écran de la Clara BW (1072×1448) moins un pixel de marge en hauteur,
    /// pour que la page `cover.xhtml` (max-width/max-height: 100 %) de Nickel
    /// remplisse la vignette sans jamais réduire l'image sur fond noir.</summary>
    public const int MinNormalizedWidth = 1072;
    public const int MinNormalizedHeight = 1447;

    /// <summary>Normalise une couverture au rapport du cadre Kobo (355×479 par
    /// défaut) par RECADRAGE CENTRÉ (aucune déformation) : les couvertures plus
    /// étroites sont rognées en haut/bas, les plus larges sur les côtés. La
    /// résolution maximale de la source est conservée ; une image plus petite
    /// que la résolution écran Kobo (1072×1447) est agrandie à cette taille
    /// (sinon Nickel, qui n'agrandit pas l'image de cover.xhtml, l'affiche en
    /// petit sur fond noir).</summary>
    public static byte[] NormalizeToFrame(byte[] sourceImageBytes,
        int frameWidth = 355, int frameHeight = 479, int quality = 90)
    {
        using var stream = new MemoryStream(sourceImageBytes, writable: false);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        var srcW = frame.PixelWidth;
        var srcH = frame.PixelHeight;
        if (srcW <= 0 || srcH <= 0)
            throw new InvalidDataException("Image source vide.");

        var targetAspect = (double)frameWidth / frameHeight;
        var srcAspect = (double)srcW / srcH;
        int cropW = srcW, cropH = srcH, x = 0, y = 0;
        if (srcAspect > targetAspect)
        {
            cropW = Math.Max(1, (int)Math.Round(srcH * targetAspect));
            x = (srcW - cropW) / 2;
        }
        else if (srcAspect < targetAspect)
        {
            cropH = Math.Max(1, (int)Math.Round(srcW / targetAspect));
            y = (srcH - cropH) / 2;
        }

        BitmapSource result = cropW == srcW && cropH == srcH
            ? frame
            : new CroppedBitmap(frame, new Int32Rect(x, y, cropW, cropH));

        if (cropW < MinNormalizedWidth || cropH < MinNormalizedHeight)
        {
            var targetW = (int)Math.Round(MinNormalizedHeight * targetAspect);
            result = new TransformedBitmap(result,
                new ScaleTransform((double)targetW / cropW, (double)MinNormalizedHeight / cropH));
        }

        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(result));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }
}
