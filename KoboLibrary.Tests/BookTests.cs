using System.ComponentModel;
using KoboLibrary.Models;
using Xunit;

namespace KoboLibrary.Tests;

public class BookTests
{
    [Fact]
    public void HasIdentifiedMetadataEstVraiSeulementSiAuteurIdentifie()
    {
        var livre = new Book { Author = "Ursula K. Le Guin" };
        Assert.True(livre.HasIdentifiedMetadata);

        livre.Author = Book.PlaceholderAuthor;
        Assert.False(livre.HasIdentifiedMetadata);

        livre.Author = "";
        Assert.False(livre.HasIdentifiedMetadata);

        livre.Author = "   ";
        Assert.False(livre.HasIdentifiedMetadata);
    }

    [Fact]
    public void HasIdentifiedMetadataNuitPasAuxAutresBadges()
    {
        var livre = new Book { Author = Book.PlaceholderAuthor, CoverPath = "C:\\Covers\\livre.jpg" };
        Assert.False(livre.HasIdentifiedMetadata);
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