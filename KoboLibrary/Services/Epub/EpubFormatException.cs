namespace KoboLibrary.Services.Epub;

/// <summary>
/// Levée quand un fichier ne peut pas être lu comme EPUB
/// (archive invalide, container.xml ou OPF manquant/corrompu).
/// </summary>
public sealed class EpubFormatException : Exception
{
    public EpubFormatException(string message) : base(message) { }

    public EpubFormatException(string message, Exception innerException)
        : base(message, innerException) { }
}