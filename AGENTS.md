# AGENTS.md — KoboLibrary

Application Windows de gestion de bibliothèque EPUB (WPF/C#), inspiration
Steam, interface en français. Lisible sans liseuse Kobo : toute fonction Kobo
non testée sur une vraie Clara BW ne doit pas être présentée comme disponible.

## État réel du dépôt (vérifié)

- Solution mono-projet : `KoboLibrary/KoboLibrary.csproj`, `net8.0-windows`,
  `WinExe`, `UseWPF`, nullable activé. Ne pas migrer vers WinUI/MAUI/Avalonia
  ou une app web sans demande explicite.
- Seul le SDK .NET 10 est installé sur ce poste ; il compile la cible
  `net8.0-windows` sans problème (build vérifié, 0 erreur/avertissement).
  Le « .NET 8 SDK » du README est désuet.
- Aucun projet de test, aucune CI, aucune dépendance NuGet, pas de
  `opencode.json`. Ne jamais prétendre avoir exécuté des tests.
- Le code existant est minimal : `App.xaml` → `MainWindow` en code-behind
  (pas encore de MVVM, même si c'est la cible), `Models/Book.cs`,
  `Services/LibraryService.cs`. Ne pas inventer de couches absentes.
- Racine de bibliothèque codée en dur dans `LibraryService.LibraryRoot`
  (`Documents\KoboLibrary`), créée au constructeur du service.

## Commandes

```powershell
dotnet build                                              # vérification compilation
dotnet run --project .\KoboLibrary\KoboLibrary.csproj     # lance la GUI (non vérifiable en session headless)
```

Après chaque modification significative : `dotnet restore` puis `dotnet build`,
et corriger les erreurs introduites. Ne pas masquer les avertissements ni
désactiver le nullable pour les faire disparaître.

## Pièges vérifiés dans le code

- `MainWindow.RefreshView()` trie en comparant le texte exact des entrées de
  `SortCombo` (« Auteur (A-Z) », « Récemment ajouté ») : renommer un item du
  XAML casse silencieusement le tri.
- L'import n'écrase jamais un fichier existant : renommage automatique en
  ` (2)`, ` (3)`… dans `LibraryService.ImportEpub`. Conserver ce comportement.
- Les messages utilisateur sont en français et passent par `MessageBox` ;
  les erreurs d'import nomment le fichier fautif.

## Règles projet non négociables

- Importation = copie dans la bibliothèque ; ne jamais modifier silencieusement
  l'EPUB source. Les métadonnées corrigées iront dans une copie à l'export.
- Fournisseurs de métadonnées : API officielles uniquement (Google Books,
  Open Library), jamais de scraping fragile, jamais de contournement
  d'anti-robots. N'envoyer que titre/auteur/ISBN — jamais le fichier EPUB.
- Pas de dépendance à Calibre.
- Kobo (non implémenté à ce jour) : `.kobo/KoboReader.sqlite` est critique —
  sauvegarde datée et vérifiée avant toute écriture, transactions SQLite avec
  rollback, mode diagnostic lecture seule d'abord, inspecter le schéma réel
  plutôt que présumer un format, respecter l'éjection USB.
- Prévoir MVVM quand la logique grandit : les ViewModels ne doivent pas accéder
  directement à SQLite ou aux API réseau.

## Roadmap

Voir « Prochaines étapes » du `README.md` (métadonnées OPF/couverture → SQLite
→ fiche ouvrage → Auteur/Série/Tome → fournisseurs → Kobo → tests). Ne pas
traiter ces étapes comme déjà faites.