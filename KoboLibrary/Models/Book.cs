using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace KoboLibrary.Models;

/// <summary>
/// Ouvrage de la bibliothèque. Propriétés persistées (base SQLite) plus
/// <see cref="IsSelected"/>, état d'interface non persisté : le modèle notifie
/// ses changements pour que les déclencheurs XAML (sélection, badges) se
/// rafraîchissent sans reconstruction de la liste.
/// </summary>
public sealed class Book : INotifyPropertyChanged
{
    /// <summary>Auteur affiché quand aucun auteur n'est identifié. Remis en
    /// place par l'édition groupée quand le champ auteur est effacé.</summary>
    public const string PlaceholderAuthor = "Métadonnées à identifier";

    /// <summary>Identifiant SQLite (0 tant que le livre n'est pas persisté).</summary>
    public long Id { get; set; }

    public string Title { get; set; } = "Titre inconnu";
    public string Author { get; set; } = "Auteur inconnu";
    public string Series { get; set; } = "";
    public string VolumeNumber { get; set; } = "";
    public string? Isbn { get; set; }
    public string? Identifier { get; set; }
    public string? Language { get; set; }
    public string? Publisher { get; set; }
    public string? PublishedDate { get; set; }
    public string? Description { get; set; }

    /// <summary>Notes personnelles de l'ouvrage (migration v5).</summary>
    public string Notes { get; set; } = "";

    /// <summary>Favori utilisateur (migration v10) — filtre « Favoris » de la
    /// bibliothèque locale, sans lien avec la liseuse.</summary>
    public bool IsFavorite { get; set; }

    /// <summary>Les métadonnées ont été appliquées depuis un fournisseur
    /// (Google Books / Open Library) — pilote le badge « Métadonnées
    /// importées » (migration v6). L'import brut d'un EPUB ne compte pas.</summary>
    public bool MetadataEnriched { get; set; }

    /// <summary>La couverture a été téléchargée depuis un fournisseur — pilote
    /// le badge « Vignette importée » (migration v6). Une couverture extraite
    /// de l'EPUB à l'import ne compte pas.</summary>
    public bool CoverEnriched { get; set; }

    public string FilePath { get; set; } = "";
    public string CoverPath { get; set; } = "";

    /// <summary>Empreinte SHA-256 (hexadécimal) du fichier EPUB : détecte les
    /// ré-importations du même contenu. Null pour les livres importés avant la
    /// migration v4 (remplie paresseusement au prochain import).</summary>
    public string? ContentHash { get; set; }

    public DateTime DateAdded { get; set; }

    /// <summary>Identifiant du livre sur la liseuse (content.ContentID de
    /// KoboReader.sqlite, migration v7) — vide tant que le lien n'est pas
    /// établi. C'est l'identification stable pour la synchronisation.</summary>
    public string KoboContentId { get; set; } = "";

    /// <summary>État de synchronisation Kobo (migration v7) : « none »
    /// (non synchronisé), « pending », « syncing », « synced »,
    /// « synced_warning », « error ». Pilote le badge ⟳ Kobo.</summary>
    public string KoboSyncState { get; set; } = KoboSyncStates.None;

    /// <summary>Libellé du périphérique sur lequel l'ouvrage a été vu pour
    /// la dernière fois (migration v7).</summary>
    public string KoboDeviceLabel { get; set; } = "";

    /// <summary>Horodatage (UTC, format ISO « O ») de la dernière
    /// synchronisation réussie de cet ouvrage (migration v7).</summary>
    public string KoboLastSync { get; set; } = "";

    // ---- État de lecture importé de la liseuse (non persisté sur Books :
    // source de référence = table KoboReadingState, remplie par la synchro). ----

    /// <summary>Progression en % importée de la liseuse ; -1 = aucune donnée
    /// (affiché « Non lu — 0 % »).</summary>
    public int ReadingPercentRead { get; set; } = -1;

    /// <summary>Valeur brute ReadStatus importée (jamais interprétée).</summary>
    public int ReadingReadStatus { get; set; }

    /// <summary>Date de dernière lecture (chaîne brute appareil).</summary>
    public string ReadingDateLastRead { get; set; } = "";

    /// <summary>Temps de lecture cumulé en secondes (0 si absent).</summary>
    public int ReadingTimeSpentReading { get; set; }

    /// <summary>Horodatage de dernier démarrage de lecture (chaîne brute).</summary>
    public string ReadingLastTimeStartedReading { get; set; } = "";

    /// <summary>Vrai si un état de lecture a été importé pour cet ouvrage.</summary>
    public bool HasReadingData => ReadingPercentRead >= 0;

    /// <summary>Valeur de progression sûre pour une barre WPF (0..100).</summary>
    public double ReadingProgressValue => HasReadingData
        ? Math.Clamp(ReadingPercentRead, 0, 100)
        : 0;

    /// <summary>Le livre a-t-il été commencé ? Un pourcentage nul n'y suffit
    /// pas toujours : on tient aussi compte du statut, de la date de dernière
    /// lecture, du temps de lecture et du dernier démarrage.</summary>
    public bool IsReadingStarted => HasReadingData && (
        ReadingPercentRead > 0
        || ReadingReadStatus != 0
        || !string.IsNullOrWhiteSpace(ReadingDateLastRead)
        || ReadingTimeSpentReading > 0
        || !string.IsNullOrWhiteSpace(ReadingLastTimeStartedReading));

    /// <summary>Catégorie d'état de lecture, utilisée par le tri et les filtres.</summary>
    public string ReadingStatusKind =>
        !HasReadingData ? "unread"
        : ReadingPercentRead >= 100 ? "finished"
        : IsReadingStarted ? "inprogress"
        : "unread";

    /// <summary>Libellé d'état affiché (respecte les données réelles de la
    /// liseuse : terminé = 100 %, en cours = 1..99 % ou démarré, non lu sinon ;
    /// aucune progression n'est inventée).</summary>
    public string ReadingStatusLabel
    {
        get
        {
            if (ReadingPercentRead >= 100)
                return "Terminé — 100 %";
            if (ReadingPercentRead > 0 || IsReadingStarted)
                return $"En cours — {Math.Clamp(ReadingPercentRead, 0, 99)} %";
            return "Non lu — 0 %";
        }
    }

    /// <summary>Libellé court de la progression pour la vignette.</summary>
    public string ReadingProgressText => HasReadingData
        ? $"{Math.Clamp(ReadingPercentRead, 0, 100)} %"
        : "";

    private bool _isSelected;

    /// <summary>État de sélection dans la vue principale (non persisté).
    /// Notifie le changement pour les déclencheurs XAML (surlignage, barre
    /// d'actions groupées, panneau d'aperçu).</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public string Initials => string.Join("", Author.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Take(2).Select(p => char.ToUpperInvariant(p[0])));

    public bool HasCover => !string.IsNullOrEmpty(CoverPath);

    /// <summary>Série avec numéro de tome s'il est connu (ex. « Foundation #2 »).</summary>
    public string SeriesLabel =>
        string.IsNullOrEmpty(Series)
            ? ""
            : string.IsNullOrEmpty(VolumeNumber) ? Series : $"{Series} #{VolumeNumber}";

    /// <summary>Vrai dès que l'ouvrage porte un état de synchronisation Kobo
    /// autre que « non synchronisé » — pilote l'affichage du badge ⟳ Kobo.</summary>
    public bool HasKoboState => KoboSyncState != KoboSyncStates.None;

    /// <summary>Symbole du badge Kobo (voir <see cref="KoboSyncStates.ToSymbol"/>) ;
    /// vide quand l'état est « non synchronisé » (le badge est alors masqué).</summary>
    public string KoboBadgeSymbol => KoboSyncStates.ToSymbol(KoboSyncState);

    /// <summary>Infobulle du badge Kobo : état, périphérique, date de dernière
    /// synchronisation (UTC stockée, affichée en heure locale) et identifiant
    /// de liseuse.</summary>
    public string KoboSyncTooltip
    {
        get
        {
            var lines = new List<string> { $"État : {KoboSyncStates.ToFrench(KoboSyncState)}" };
            if (!string.IsNullOrEmpty(KoboDeviceLabel))
                lines.Add($"Périphérique : {KoboDeviceLabel}");
            if (DateTime.TryParse(KoboLastSync, null, System.Globalization.DateTimeStyles.RoundtripKind, out var when))
                lines.Add($"Dernière synchronisation : {when.ToLocalTime():dd/MM/yyyy HH:mm}");
            if (!string.IsNullOrEmpty(KoboContentId))
                lines.Add($"Identifiant liseuse : {KoboContentId}");
            return string.Join("\n", lines);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}