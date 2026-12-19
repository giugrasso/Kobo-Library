using KoboLibrary.Services.Kobo;
using Xunit;

namespace KoboLibrary.Tests;

/// <summary>
/// Tests purs de la politique de résolution des conflits de progression et
/// des contrôles de cohérence (point 2 et point 4 de la relecture technique) :
/// aucune valeur n'est écrasée sans règle de résolution fiable ; les dates
/// absentes/invalides ne sont jamais comparées comme si elles étaient fiables ;
/// les combinaisons ReadStatus ↔ ___PercentRead incohérentes ne sont que
/// signalées, jamais corrigées.
/// </summary>
public class KoboReadingPolicyTests
{
    private static KoboReadingState Etat(
        int percentRead = 50,
        int readStatus = 1,
        string dateLastRead = "2026-12-10 08:30:00",
        string deviceUpdatedAt = "2026-12-10T08:30:00Z",
        string contentId = "g1") => new(
        contentId, 1, "Livre", "Auteur", percentRead, readStatus, dateLastRead,
        3600, "2026-12-01T07:00:00Z", "chap3", 10, 200, deviceUpdatedAt, "2026-12-19T00:00:00Z");

    // ---- Horodatages : seuls les formats observés sont fiables ----------------

    [Theory]
    [InlineData("2026-12-18T23:15:44Z", true)]        // format observé (content.DateLastRead)
    [InlineData("2026-12-01 10:00:00", true)]          // format observé (Bookmark.DateModified)
    [InlineData("2026-12-01 10:00:00.123", true)]      // variante SQLite avec millisecondes
    [InlineData("2026-12-18T23:15:44.1234567Z", true)] // roundtrip « O » (horodatages applicatifs)
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("pas une date", false)]
    [InlineData("31/12/2026", false)]                  // forme non observée : jamais devinée
    [InlineData("2026-13-45T00:00:00Z", false)]        // mois/jour invalides
    public void HorodatagesReconnusEtRejetes(string valeur, bool attendu)
    {
        Assert.Equal(attendu, KoboReadingPolicy.TryParseKoboDate(valeur, out _));
    }

    // ---- Décision d'import ------------------------------------------------------

    [Fact]
    public void PremiereImportationAppliquee()
    {
        var decision = KoboReadingPolicy.Decide(null, Etat(), out var reason);

        Assert.Equal(KoboImportDecision.Applied, decision);
        Assert.Contains("première importation", reason);
    }

    [Fact]
    public void PremiereImportationSansDateFiableIncertaine()
    {
        var decision = KoboReadingPolicy.Decide(null, Etat(deviceUpdatedAt: ""), out var reason);

        // Rien à écraser, mais sans référence temporelle : incertitude signalée.
        Assert.Equal(KoboImportDecision.Uncertain, decision);
        Assert.Contains("date", reason);
    }

    [Fact]
    public void ValeursIdentiquesRafraichissementSansConflit()
    {
        var decision = KoboReadingPolicy.Decide(Etat(), Etat(), out var reason);

        Assert.Equal(KoboImportDecision.Applied, decision);
        Assert.Equal("", reason);
    }

    [Fact]
    public void ValeurAppareilStrictementPlusRecenteAppliquee()
    {
        var stored = Etat(percentRead: 50, deviceUpdatedAt: "2026-12-10T08:30:00Z");
        var incoming = Etat(percentRead: 80, deviceUpdatedAt: "2026-12-15T08:30:00Z");

        Assert.Equal(KoboImportDecision.Applied, KoboReadingPolicy.Decide(stored, incoming, out _));
    }

    [Fact]
    public void ValeurAppareilPlusAncienneConflitValeurStockeeConsauvee()
    {
        var stored = Etat(percentRead: 80, deviceUpdatedAt: "2026-12-15T12:00:00Z");
        var incoming = Etat(percentRead: 10, deviceUpdatedAt: "2026-12-01T09:00:00Z");

        Assert.Equal(KoboImportDecision.Conflict, KoboReadingPolicy.Decide(stored, incoming, out _));
    }

    [Fact]
    public void DateAppareilInvalideIncertaineRienEcrase()
    {
        var stored = Etat(percentRead: 80, deviceUpdatedAt: "2026-12-15T12:00:00Z");
        var incoming = Etat(percentRead: 10, deviceUpdatedAt: "invalide");

        Assert.Equal(KoboImportDecision.Uncertain, KoboReadingPolicy.Decide(stored, incoming, out _));
    }

    [Fact]
    public void DateStockeeInvalideIncertaineRienEcrase()
    {
        var stored = Etat(percentRead: 80, deviceUpdatedAt: "invalide");
        var incoming = Etat(percentRead: 10, deviceUpdatedAt: "2026-12-20T09:00:00Z");

        Assert.Equal(KoboImportDecision.Uncertain, KoboReadingPolicy.Decide(stored, incoming, out _));
    }

    [Fact]
    public void DatesIdentiquesValeursDifferentesIncertaines()
    {
        var stored = Etat(percentRead: 80, deviceUpdatedAt: "2026-12-15T12:00:00Z");
        var incoming = Etat(percentRead: 10, deviceUpdatedAt: "2026-12-15T12:00:00Z");

        Assert.Equal(KoboImportDecision.Uncertain, KoboReadingPolicy.Decide(stored, incoming, out _));
    }

    // ---- Cohérence ReadStatus ↔ ___PercentRead ----------------------------------

    [Theory]
    [InlineData(100, 0, true)]   // 100 % lu avec le seul statut observé sur des livres non lus
    [InlineData(0, 1, true)]     // progression nulle avec un statut non observé
    [InlineData(50, 1, false)]
    [InlineData(0, 0, false)]
    [InlineData(100, 1, false)]
    [InlineData(42, 0, false)]
    public void CoherenceReadStatusPercentRead(int percentRead, int readStatus, bool incoherenceAttendue)
    {
        var avertissement = KoboReadingPolicy.CheckCoherence(percentRead, readStatus);

        Assert.Equal(incoherenceAttendue, avertissement is not null);
        if (avertissement is not null)
            Assert.Contains("à vérifier", avertissement);
    }
}