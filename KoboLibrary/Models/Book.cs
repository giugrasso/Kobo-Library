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

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}