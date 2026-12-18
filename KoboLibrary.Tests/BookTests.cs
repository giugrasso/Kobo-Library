using System.ComponentModel;
using KoboLibrary.Models;
using Xunit;

namespace KoboLibrary.Tests;

public class BookTests
{
    [Fact]
    public void DrapeauxEnrichissementDefautFauxMemeSiAuteurEtCouverturePresents()
    {
        // Un import brut d'EPUB (auteur + couverture lus dans le fichier) ne doit
        // PAS allumer les badges : ceux-ci ne reflètent que l'enrichissement
        // depuis un fournisseur (voir Book.MetadataEnriched/CoverEnriched).
        var livre = new Book { Author = "Ursula K. Le Guin", CoverPath = "C:\\Covers\\livre.jpg" };
        Assert.False(livre.MetadataEnriched);
        Assert.False(livre.CoverEnriched);
        // Les indicateurs « présents » restent indépendants.
        Assert.True(livre.HasCover);
    }

    [Fact]
    public void IsSelectedNotifieLeChangementPourLesDeclencheursXaml()
    {
        var livre = new Book();
        var proprietesNotifiees = new List<string?>();
        ((INotifyPropertyChanged)livre).PropertyChanged += (_, e) => proprietesNotifiees.Add(e.PropertyName);

        livre.IsSelected = true;
        Assert.True(livre.IsSelected);

        livre.IsSelected = true; // sans changement : aucune notification
        Assert.Equal(["IsSelected"], proprietesNotifiees);

        livre.IsSelected = false;
        Assert.Equal(["IsSelected", "IsSelected"], proprietesNotifiees);
    }

    [Fact]
    public void InitialsETSeriesLabelRestentStables()
    {
        var livre = new Book { Author = "Jean Marie Le Clézio", Series = "Récit", VolumeNumber = "3" };
        Assert.Equal("JM", livre.Initials); // les deux premières initiales seulement
        Assert.Equal("Récit #3", livre.SeriesLabel);

        var sansSerie = new Book { Series = "", VolumeNumber = "" };
        Assert.Equal("", sansSerie.SeriesLabel);
    }
}