using System.IO;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using KoboLibrary.Models;
using KoboLibrary.Services;

namespace KoboLibrary;

public partial class MainWindow : Window
{
    private readonly LibraryService _library = new();
    private readonly ObservableCollection<Book> _books = new();

    public MainWindow()
    {
        InitializeComponent();
        BooksItems.ItemsSource = _books;
        LibraryPathText.Text = $"Bibliothèque : {_library.LibraryRoot}";
        RefreshView();
    }

    private void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Importer des livres EPUB",
            Filter = "Livres EPUB (*.epub)|*.epub",
            Multiselect = true
        };

        if (dialog.ShowDialog() != true)
            return;

        var imported = 0;
        foreach (var file in dialog.FileNames)
        {
            try
            {
                var destination = _library.ImportEpub(file);
                _books.Add(new Book
                {
                    Title = Path.GetFileNameWithoutExtension(destination),
                    Author = "Métadonnées à identifier",
                    FilePath = destination
                });
                imported++;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Impossible d'importer {Path.GetFileName(file)} :\n{ex.Message}",
                    "Erreur d'importation", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        RefreshView();
        if (imported > 0)
            MessageBox.Show($"{imported} fichier(s) EPUB copié(s) dans votre bibliothèque.\n\nLa lecture des métadonnées sera ajoutée à la prochaine étape.",
                "Importation terminée", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshView();
    private void SortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsInitialized) RefreshView();
    }

    private void RefreshView()
    {
        if (BooksItems is null) return;

        IEnumerable<Book> query = _books;
        var search = SearchBox?.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(b => b.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
                                  || b.Author.Contains(search, StringComparison.OrdinalIgnoreCase));

        var sort = (SortCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString();
        query = sort switch
        {
            "Auteur (A-Z)" => query.OrderBy(b => b.Author).ThenBy(b => b.Title),
            "Récemment ajouté" => query.Reverse(),
            _ => query.OrderBy(b => b.Title)
        };

        BooksItems.ItemsSource = query.ToList();
        BookCountText.Text = $"VOTRE COLLECTION  ·  {_books.Count} LIVRE(S)";
    }
}
