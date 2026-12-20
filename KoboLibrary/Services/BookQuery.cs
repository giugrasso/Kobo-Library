using KoboLibrary.Models;

namespace KoboLibrary.Services;

/// <summary>Tri proposé dans la barre d'outils.</summary>
public enum BookSort
{
    Title,
    Author,
    RecentlyAdded,
    ReadingStatus
}

/// <summary>Filtre par état de lecture (source = table KoboReadingState).</summary>
public enum BookReadFilter
{
    All,
    Unread,
    InProgress,
    Finished
}

/// <summary>Regroupement proposé pour la grille.</summary>
public enum BookGrouping
{
    None,
    Author,
    Series
}

/// <summary>
/// Requêtes pures sur la collection d'ouvrages (filtre, tri, regroupement),
/// sans UI ni SQLite — testables indépendamment. MainWindow ne fait que
/// mapper les textes des ComboBox vers ces énumérations.
/// </summary>
public static class BookQuery
{
    /// <summary>Nom du groupe qui reçoit les livres sans série connue (toujours en dernier).</summary>
    public const string NoSeriesGroupName = "Hors série";

    /// <summary>Nom du groupe qui reçoit les livres sans auteur connu (toujours en dernier).</summary>
    public const string UnknownAuthorGroupName = "Auteur inconnu";

    /// <summary>Conserve les livres dont le titre, l'auteur, la série, l'ISBN
    /// (avec ou sans tirets), l'éditeur, la langue ou les notes contiennent la
    /// recherche (insensible à la casse).</summary>
    public static IEnumerable<Book> Filter(IEnumerable<Book> books, string? search)
    {
        ArgumentNullException.ThrowIfNull(books);
        if (string.IsNullOrWhiteSpace(search))
            return books;

        var term = search.Trim();
        return books.Where(b =>
            Contains(b.Title, term)
            || Contains(b.Author, term)
            || Contains(b.Series, term)
            || Contains(b.Isbn, term)
            || Contains(b.Publisher, term)
            || Contains(b.Language, term)
            || Contains(b.Notes, term)
            || (b.Isbn is { Length: > 0 } isbn && Contains(isbn.Replace("-", "").Replace(" ", ""), term.Replace("-", "").Replace(" ", ""))));
    }

    private static bool Contains(string? value, string term) =>
        !string.IsNullOrEmpty(value) && value.Contains(term, StringComparison.OrdinalIgnoreCase);

    /// <summary>Applique le tri choisi ; « Récemment ajouté » = du plus récent au plus ancien.
    /// « État de lecture » : en cours (progression décroissante) puis terminé,
    /// puis non lus (par titre).</summary>
    public static IOrderedEnumerable<Book> Sort(IEnumerable<Book> books, BookSort sort)
    {
        ArgumentNullException.ThrowIfNull(books);
        return sort switch
        {
            BookSort.Author => books
                .OrderBy(b => b.Author, StringComparer.CurrentCulture)
                .ThenBy(b => b.Title, StringComparer.CurrentCulture),
            BookSort.RecentlyAdded => books.OrderByDescending(b => b.DateAdded),
            BookSort.ReadingStatus => books
                .OrderBy(b => ReadingRank(b))
                .ThenByDescending(b => b.ReadingPercentRead)
                .ThenBy(b => b.Title, StringComparer.CurrentCulture),
            _ => books.OrderBy(b => b.Title, StringComparer.CurrentCulture)
        };
    }

    /// <summary>Conserve uniquement les livres de la catégorie d'état demandée.</summary>
    public static IEnumerable<Book> FilterByReading(IEnumerable<Book> books, BookReadFilter filter)
    {
        ArgumentNullException.ThrowIfNull(books);
        return filter switch
        {
            BookReadFilter.Unread => books.Where(b => b.ReadingStatusKind == "unread"),
            BookReadFilter.InProgress => books.Where(b => b.ReadingStatusKind == "inprogress"),
            BookReadFilter.Finished => books.Where(b => b.ReadingStatusKind == "finished"),
            _ => books,
        };
    }

    private static int ReadingRank(Book book) => book.ReadingStatusKind switch
    {
        "inprogress" => 0,
        "finished" => 1,
        _ => 2,
    };

    /// <summary>
    /// Répartit les livres (déjà triés) en groupes. Les groupes sont triés
    /// alphabétiquement (insensible à la casse) ; le groupe de repli
    /// (« Hors série » / « Auteur inconnu ») termine toujours la liste.
    /// Dans un groupe de séries, les livres suivent l'ordre de lecture
    /// (numéro de tome numérique d'abord, puis titre) quel que soit le tri global.
    /// Sans regroupement : un groupe unique, sans en-tête.
    /// </summary>
    public static List<BookGroup> Group(IEnumerable<Book> books, BookGrouping grouping)
    {
        ArgumentNullException.ThrowIfNull(books);
        var list = books.ToList();

        if (grouping == BookGrouping.None)
            return list.Count == 0 ? [] : [new BookGroup { Books = list, ShowHeader = false }];

        if (list.Count == 0)
            return [];

        bool estSerie = grouping == BookGrouping.Series;
        string repli = estSerie ? NoSeriesGroupName : UnknownAuthorGroupName;

        Func<Book, string> cle = estSerie
            ? b => string.IsNullOrWhiteSpace(b.Series) ? repli : b.Series.Trim()
            : b => string.IsNullOrWhiteSpace(b.Author) ? repli : b.Author.Trim();

        var groups = new List<BookGroup>();
        foreach (var groupe in list.GroupBy(cle, StringComparer.OrdinalIgnoreCase))
        {
            if (groupe.Key == repli)
                continue; // réajouté en dernier, après les noms alphabétiques

            groups.Add(new BookGroup
            {
                Name = groupe.Key,
                Books = estSerie ? OrdreDeLecture(groupe) : groupe.ToList()
            });
        }

        groups.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        var replis = list.Where(b => string.IsNullOrWhiteSpace(estSerie ? b.Series : b.Author)).ToList();
        if (replis.Count > 0)
            groups.Add(new BookGroup
            {
                Name = repli,
                Books = estSerie ? OrdreDeLecture(replis) : replis
            });

        return groups;
    }

    /// <summary>Ordre de lecture d'un groupe de séries : tome numérique croissant
    /// (les tome non numériques ou vides viennent après, triés par titre).</summary>
    private static List<Book> OrdreDeLecture(IEnumerable<Book> livres) =>
        livres
            .OrderBy(livre => int.TryParse(livre.VolumeNumber, out var tome) ? tome : int.MaxValue)
            .ThenBy(livre => livre.Title, StringComparer.CurrentCulture)
            .ToList();
}