using KoboLibrary.Models;
using KoboLibrary.Services;
using Xunit;

namespace KoboLibrary.Tests;

public class BookQueryTests
{
    private static readonly DateTime BaseDate = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static Book CreateBook(string title, string author = "Auteur Test", string series = "",
        string volume = "", DateTime? dateAdded = null) => new()
    {
        Title = title,
        Author = author,
        Series = series,
        VolumeNumber = volume,
        DateAdded = dateAdded ?? BaseDate
    };

    // ---- Filtre ----

    [Fact]
    public void FilterSansRechercheRetourneTousLesLivres()
    {
        var books = new[] { CreateBook("Dune"), CreateBook("Fondation") };

        Assert.Equal(2, BookQuery.Filter(books, null).Count());
        Assert.Equal(2, BookQuery.Filter(books, "   ").Count());
    }

    [Fact]
    public void FilterInsensibleLaCasseSurLeTitreEtLAuteur()
    {
        var books = new[] { CreateBook("Dune", "Herbert"), CreateBook("Fondation", "Asimov") };

        Assert.Equal("Dune", Assert.Single(BookQuery.Filter(books, "DUNE")).Title);
        Assert.Equal("Herbert", Assert.Single(BookQuery.Filter(books, "hERBERT")).Author);
    }

    [Fact]
    public void FilterSansCorrespondanceRetourneUneListeVide()
    {
        var books = new[] { CreateBook("Dune", "Herbert") };

        Assert.Empty(BookQuery.Filter(books, "inexistant"));
    }

    // ---- Tri ----

    [Fact]
    public void TriParTitre()
    {
        var books = new[] { CreateBook("Zora"), CreateBook("Anna"), CreateBook("Bela") };

        var result = BookQuery.Sort(books, BookSort.Title).Select(b => b.Title).ToList();

        Assert.Equal(new[] { "Anna", "Bela", "Zora" }, result);
    }

    [Fact]
    public void TriParAuteurPuisTitre()
    {
        var books = new[]
        {
            CreateBook("Zebulus", "Asimov"),
            CreateBook("Dune", "Herbert"),
            CreateBook("Anna", "Asimov")
        };

        var result = BookQuery.Sort(books, BookSort.Author).Select(b => b.Title).ToList();

        Assert.Equal(new[] { "Anna", "Zebulus", "Dune" }, result);
    }

    [Fact]
    public void TriParAjoutRecentDuPlusRecentAuPlusAncien()
    {
        var vieux = CreateBook("Vieux", dateAdded: BaseDate);
        var recent = CreateBook("Recent", dateAdded: BaseDate.AddDays(10));
        var median = CreateBook("Moyen", dateAdded: BaseDate.AddDays(5));

        var result = BookQuery.Sort(new[] { vieux, recent, median }, BookSort.RecentlyAdded)
            .Select(b => b.Title).ToList();

        Assert.Equal(new[] { "Recent", "Moyen", "Vieux" }, result);
    }

    // ---- Regroupement désactivé ----

    [Fact]
    public void SansGroupementUnGroupeUniqueSansEntete()
    {
        var books = new[] { CreateBook("Dune"), CreateBook("Fondation") };

        var groupe = Assert.Single(BookQuery.Group(books, BookGrouping.None));

        Assert.False(groupe.ShowHeader);
        Assert.Equal(2, groupe.Books.Count);
    }

    [Fact]
    public void ListeVideAucunGroupeQuelQueLeRegroupement()
    {
        Assert.Empty(BookQuery.Group([], BookGrouping.None));
        Assert.Empty(BookQuery.Group([], BookGrouping.Author));
        Assert.Empty(BookQuery.Group([], BookGrouping.Series));
    }

    // ---- Regroupement par auteur ----

    [Fact]
    public void RegroupementParAuteurAlphabetiqueOrdreInternePreserve()
    {
        var books = new[]
        {
            CreateBook("Dune", "Herbert"),
            CreateBook("Basese", "Asimov"),
            CreateBook("Fondation", "Asimov")
        };

        var groupes = BookQuery.Group(books, BookGrouping.Author);

        Assert.Equal(new[] { "Asimov", "Herbert" }, groupes.Select(g => g.Name));
        // Ordre d'entrée conservé à l'intérieur du groupe (tri global déjà appliqué).
        Assert.Equal(new[] { "Basese", "Fondation" }, groupes[0].Books.Select(b => b.Title));
        Assert.All(groupes, g => Assert.True(g.ShowHeader));
    }

    [Fact]
    public void RegroupementParAuteurFusionneLesDoublonsInsensiblesALaCasse()
    {
        var books = new[] { CreateBook("Livre 1", "herbert"), CreateBook("Livre 2", "Herbert") };

        var groupe = Assert.Single(BookQuery.Group(books, BookGrouping.Author));

        Assert.Equal("herbert", groupe.Name); // première occurrence conservée comme nom du groupe
        Assert.Equal(2, groupe.Books.Count);
    }

    [Fact]
    public void RegroupementParAuteurSansAuteurGroupeDeRepliEnDernier()
    {
        var books = new[]
        {
            CreateBook("Zulu", "Zebrafilm"),
            CreateBook("Sans auteur", "")
        };

        var groupes = BookQuery.Group(books, BookGrouping.Author);

        Assert.Equal(new[] { "Zebrafilm", BookQuery.UnknownAuthorGroupName },
            groupes.Select(g => g.Name));
    }

    // ---- Regroupement par série ----

    [Fact]
    public void RegroupementParSerieHorsSerieToujoursEnDernier()
    {
        var books = new[]
        {
            CreateBook("Livre Z", series: "Zorros"),
            CreateBook("Livre A", series: "Alpha"),
            CreateBook("Sans série")
        };

        var groupes = BookQuery.Group(books, BookGrouping.Series);

        // Alphabétique d'abord, puis « Hors série » même si son nom trierait avant « Zorros ».
        Assert.Equal(new[] { "Alpha", "Zorros", BookQuery.NoSeriesGroupName },
            groupes.Select(g => g.Name));
    }

    [Fact]
    public void RegroupementParSerieOrdreDeLectureParTome()
    {
        var books = new[]
        {
            CreateBook("Dix", series: "Cycle", volume: "10"),
            CreateBook("Deux", series: "Cycle", volume: "2"),
            CreateBook("Abc", series: "Cycle", volume: "abc"),
            CreateBook("Sans", series: "Cycle")
        };

        var groupe = Assert.Single(BookQuery.Group(books, BookGrouping.Series));

        // Tome numérique croissant, puis tome non numérique/vides triés par titre.
        Assert.Equal(new[] { "Deux", "Dix", "Abc", "Sans" }, groupe.Books.Select(b => b.Title));
    }

    [Fact]
    public void RegroupementParSerieFusionneLesNomsInsensiblesALaCasse()
    {
        var books = new[]
        {
            CreateBook("Livre 1", series: "dream harbor"),
            CreateBook("Livre 2", series: "Dream Harbor")
        };

        var groupe = Assert.Single(BookQuery.Group(books, BookGrouping.Series));

        Assert.Equal(2, groupe.Books.Count);
    }

    [Fact]
    public void FilterChercheAussiSerieIsbnEditeurLangueEtNotes()
    {
        var dune = CreateBook("Dune", "Herbert", series: "Cycle de Dune");
        dune.Isbn = "978-2-266-11156-0";
        dune.Publisher = "Pocket";
        dune.Language = "fr";
        dune.Notes = "à relire absolument";
        var autre = CreateBook("Autre", "Auteur");
        var books = new[] { dune, autre };

        Assert.Equal("Dune", Assert.Single(BookQuery.Filter(books, "cycle de")).Title);
        Assert.Equal("Dune", Assert.Single(BookQuery.Filter(books, "9782266111560")).Title);
        Assert.Equal("Dune", Assert.Single(BookQuery.Filter(books, "pocket")).Title);
        Assert.Equal("Dune", Assert.Single(BookQuery.Filter(books, "relire")).Title);
        Assert.Empty(BookQuery.Filter(books, "inexistant"));
    }
}