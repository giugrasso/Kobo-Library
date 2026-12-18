using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace KoboLibrary.Converters;

/// <summary>
/// Convertit un chemin de couverture en <see cref="BitmapImage"/> en lisant le
/// fichier via un flux : aucune conversion par URI, donc compatible avec tous
/// les caractères des noms de fichiers (accents, apostrophes, crochets…).
/// Les images décodées sont mises en cache (fichiers figés, partageables entre
/// vignettes) ; une couverture absente ou illisible donne null — la vignette
/// affiche alors les initiales.
/// </summary>
public sealed class CoverPathToImageConverter : IValueConverter
{
    private static readonly ConcurrentDictionary<string, BitmapImage?> Cache = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string path ? TryLoad(path) : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    /// <summary>Charge une image depuis le disque, ou null si chemin vide/introuvable/illisible.</summary>
    public static BitmapImage? TryLoad(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        return Cache.GetOrAdd(path, static chemin =>
        {
            try
            {
                if (!File.Exists(chemin))
                    return null;

                using var stream = File.Open(chemin, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad; // décode tout, libère le fichier
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch
            {
                // Une couverture illisible ne doit jamais bloquer l'affichage de la fiche.
                return null;
            }
        });
    }
}