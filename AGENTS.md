# AGENTS.md — KoboLibrary

Application Windows de gestion de bibliothèque EPUB (WPF/C#), inspiration
Steam, interface en français. Lisible sans liseuse Kobo : toute fonction Kobo
non testée sur une vraie Clara BW ne doit pas être présentée comme disponible.

## État réel du dépôt (vérifié)

- **Synchronisation métadonnées + couverture (22/12/2026)** : « Synchroniser la
  sélection / Tout synchroniser » (onglet Préparation transferts /
  `KoboSyncWindow`) met à jour, pour les livres **nouveaux ET déjà présents**,
  les métadonnées de la base Kobo via `KoboReplacementWriter` (writer de
  remplacement contrôlé, sauvegarde vérifiée obligatoire — **jamais**
  `KoboContentWriter`/WAL direct), réécrit métadonnées + couverture dans l'EPUB
  de la liseuse (`EpubMetadataWriter`, original sauvegardé dans
  `KoboBackups\EpubOriginals`) et les caches `.kobo-images`
  (`KoboMetadataCoverSyncService` + `KoboCoverImageRenderer`, originaux
  sauvegardés dans `KoboBackups\CoverCacheOriginals`). Les données de lecture
  (progression, ReadStatus, annotations, mots) ne sont jamais modifiées ;
  `DeviceWritesAllowed` reste `false` et `PushMetadata`/
  `KoboMetadataSynchronizer`/`KoboCoverSynchronizer` lèvent toujours
  `NotSupportedException` (anciens chemins non activés). Test réel du
  22/12/2026 sur un livre (« Le Pumpkin Spice Café ») : base remplacée,
  intégrité ok, progression 99 %/ReadStatus 2 conservés, aucun sidecar, EPUB +
  3 caches mis à jour, sauvegardes créées ; affichage Nickel après reconnexion
  à confirmer. Détail : `docs/kobo-synchronisation-metadonnees-couverture.md`.
  Suite complète : **356 tests réussis / 356**.
- Solution mono-projet applicatif : `KoboLibrary/KoboLibrary.csproj`,
  `net10.0-windows`, `WinExe`, `UseWPF`, nullable activé. Ne pas migrer vers
  WinUI/MAUI/Avalonia ou une app web sans demande explicite.
- **Version 1.0.0** (`Version`/`ProductVersion=1.0.0`,
  `AssemblyVersion`/`FileVersion=1.0.0.0`, `Product=KoboLibrary`, sans
  révision Git dans `ProductVersion`). Publication autonome `win-x64`
  (`SelfContained=true`, `PublishSingleFile=false`, sans PDB) via
  `KoboLibrary/Properties/PublishProfiles/win-x64.pubxml` vers
  `artifacts\publish\KoboLibrary-1.0.0-win-x64` (ignoré par Git via
  `artifacts/`). Procédure :
  `docs/installation-windows.md` ; validation de publication :
  `docs/release-1.0-validation.md`. Aucune icône personnalisée n'existe dans
  le projet (icône Windows par défaut).
- Seul le SDK .NET 10 est installé sur ce poste (10.0.405) ; il compile la
  cible `net10.0-windows` sans problème (build vérifié, 0
  erreur/avertissement) et fournit le runtime Desktop 10 pour les tests.
  `Microsoft.Data.Sqlite` 10.0.16 tire `SQLitePCLRaw` 2.1.14 — corrige
  CVE-2025-6965 (SQLite < 3.50.2, `SQLitePCLRaw.lib.e_sqlite3` ≤ 2.1.11) ;
  ne pas redescendre sous Microsoft.Data.Sqlite 10.x sans revérifier
  (`dotnet list package --vulnerable --include-transitive`).
- Projet de tests `KoboLibrary.Tests` (xunit) : couvre `EpubService` et
  `LibraryService` avec des EPUB fabriqués en mémoire (`EpubBuilder`), aucune
  fixture binaire ; le module Kobo est couvert par `KoboSyncTests` +
  `KoboBookMatcherTests` + `KoboReadingPolicyTests` sur des bases
  synthétiques (`KoboDatabaseBuilder`, schéma de la famille
  `kobo-content-v176` observé le 19/12/2026, anonymisé — aucune fixture
  binaire réelle non plus) et par `KoboRealDatabaseTests` sur une copie de
  la vraie base dans `Samples/kobo/KoboReader.sqlite` (ignoré par Git, copié
  via sqlite3_backup vérifié ; le test passe silencieusement si absente).
  Pas de CI, pas de `opencode.json`.
- Dossier `Samples/` à la racine : EPUB réels pour tests manuels, **ignoré par
  Git** (seul son README est suivi). `SamplesEpubTests` les lit automatiquement
  s'il en contient (`dotnet test --logger "console;verbosity=detailed"` pour
  voir les métadonnées extraites) ; sans EPUB, le test passe silencieusement.
- Le code applicatif reste minimal : `App.xaml` → `MainWindow` en code-behind
  (pas encore de MVVM, même si c'est la cible), `Models/`,
  `Services/LibraryService.cs`, `Services/Epub/EpubService.cs`,
  `Services/BookQuery.cs` (filtre/tri/regroupement purs, testable — l'UI ne
  fait que mapper les textes des ComboBox),
  `Services/Metadata/` (fournisseurs Google Books + Open Library :
  `IMetadataProvider`, parsing en méthodes `static` pures testables sans
  réseau, `MetadataSearchService` qui fusionne les résultats et isole les
  erreurs par fournisseur ; `MetadataSearchWindow` renvoie un
  `MetadataMatch` à `BookDetailWindow` qui remplit ses champs. Google
  Books accepte une clé API optionnelle — saisie dans `SettingsWindow`
  (« ⚙ Paramètres »), stockée en base (table `Settings`) avec repli sur la
  variable d'environnement `KOBO_LIBRARY_GOOGLE_BOOKS_API_KEY` ; la clé de
  la base prime),
  `Data/LibraryDatabase.cs` + `Data/BookRepository.cs` +
  `Data/SettingsRepository.cs` (SQLite via `Microsoft.Data.Sqlite`),
  `BookDetailWindow` (fiche ouvrage), `SettingsWindow` (paramètres),
  `BulkEditWindow` (édition groupée des champs cohérents),
  `KoboSyncWindow` (synchronisation Kobo, lecture seule) et
  `Converters/CoverPathToImageConverter.cs`. Ne pas inventer de couches
  absentes.
- Module Kobo (`Services/Kobo/`, 27 fichiers) : `KoboDeviceDetector`
  (dossiers amovibles contenant `.kobo\KoboReader.sqlite`, + lecture de
  `.kobo\version` via `KoboDeviceIdentityParser` pur : numéro de série,
  firmware, build, système de fichiers ; `KoboDeviceInfo` porte ces champs
  optionnels),
  `KoboConnectionManager` (ouverture `ReadOnly` + `Pooling=False` ;
  **aucune copie de repli** principal+`-wal`+`-shm` — supprimée, aucune
  garantie de cohérence ; échec d'ouverture = `KoboDeviceAccessException`,
  opération interrompue ; `OpenForWrite` réservé au lot A avec
  `WriteBusyTimeoutSeconds` — **en SECONDES**, équivaut au délai par défaut
  de Microsoft.Data.Sqlite),
  `KoboDatabaseInspector` (schéma réel : `PRAGMA table_info`, `DbVersion`,
  intégrité, sidecars), `KoboSchemaAdapter` (familles de schéma,
  `Known`/`Incompatible`/`Unknown`), `KoboBackupService` (copie datée via
  `BackupDatabase` + `integrity_check` — seule méthode de snapshot
  approuvée ; **manifeste sidecar JSON** `<backup>.manifest.json` écrit en
  dernier et atomiquement : SHA-256, taille, date UTC, DbVersion, résultat
  d'intégrité ; copie produite dans `.part-…` puis `File.Move` — crash-safe ;
  `VerifyBackup` exige le manifeste (nom/taille/SHA-256 cohérents) et contrôle
  l'intégrité sur une **copie temporaire** — l'original et ses éventuels
  sidecars d'anciennes lectures `ReadOnly` ne sont jamais modifiés ; sans
  manifeste, pas vérifiée, restauration refusée ; `RestoreVerifiedBackup`
  re-vérifie puis recopie via `sqlite3_backup` depuis une copie temporaire ;
  `ListBackups` inventorie le dossier ; `VerifyBackupWithRestoreTest` vérifie
  puis restaure sur une copie temporaire PC ; ne supprime jamais qu'un fichier
  qu'il vient de créer),
  `KoboBookMatcher` v2 (identification pure : identifiant Kobo
  connu jamais relinké, ISBN identique = 100, nom de fichier unique = 90,
  ISBN différents = suggestion « édition différente », titre+auteur =
  suggestion 80 ; seuil d'auto-lien 90 ; `.epub` et `.kepub.epub` des deux
  côtés), `KoboReadingPolicy` (politique PURE de résolution des conflits :
  aucune écrasure sans règle fiable, formats d'horodatages observés
  uniquement, cohérence ReadStatus ↔ progression signalée jamais corrigée),
  `KoboSyncRepository`/`KoboSyncHistoryService` (tables locales, migrations
  v7+v8, table `KoboSyncConflicts`),
  `KoboReadingDataImporter` (lectures défensives colonnes observées
  uniquement, `Hidden`/`VolumeID` préservés, aucun DELETE),
  `KoboSyncService` (orchestration, ne lève jamais, garde de conservation du
  lien Kobo connu, conflits dans `KoboSyncResult.Conflicts`, expose catalogue
  liseuse + comparaison + plan de préparation, vérification/test de
  restauration des sauvegardes PC, association manuelle locale
  `LinkBookManually` qui refuse d'écraser un identifiant Kobo connu),
  `KoboCatalogService` (lecture seule défensive du catalogue liseuse :
  titre/auteur/ISBN/série/tome/progression/dates/annotations + classification
  explicite des entrées `ContentType=6` et lecture des contenus non-livres
  `ContentType=9/899`/autres comme liste technique séparée ; **énumération
  réelle du système de fichiers hors `.kobo`** → `PhysicalBooks` (source
  unique de `PhysicalCount`/`PresentCount`), `KoboDatabaseBooks`/`Books`,
  `MatchedBooks`, `OrphanedEntries`, `UnindexedFiles`, `RemoteBooks`),
  `KoboCatalogDiagnostic` (rapport texte lecture seule comparant fichiers
  physiques, base Kobo et reconnaissance Nickel, doublons/orphelines/distantes ; onglet Diagnostic + export `.txt`),
  `KoboPlacement` (rapprochement uniquement sur les **fichiers physiques
  réels** : binaire → structurel complet → textuel → structurel secondaire →
  identifiant Kobo connu relié à un physique / ISBN+auteur / titre+auteur ;
  candidat unique = `ProbableMatch` jamais assimilé à une présence ni copié,
  plusieurs meilleurs candidats = `Ambiguous`, aucun = `NewToSend` ; les
  entrées SQL orphelines/distantes ne sont jamais des candidats et ne bloquent
  aucun envoi ; deux ISBN différents = jamais une correspondance),
  `KoboFileSyncService` (copie des seuls `NewToSend`, temp `.part-…`,
  vérification taille + SHA-256 du temporaire puis relecture indépendante du
  fichier final après `File.Move(overwrite:false)`, jamais d'écrasement ni de
  suppression de livre existant ; `KoboFileSyncItemResult.OutcomeLabel`
  distingue « Copié sur la liseuse — intégration Nickel non encore constatée »,
  « Déjà présent » et « Échec de copie » ; `NickelIntegrationObserved`
  toujours `false`),
  `KoboCatalogClassifier` (règles PURES + sondage fichier :
  `PresentOnDevice` seulement si `file:///mnt/onboard/...` résolu sous la
  racine du volume, fichier existant, lisible, non vide, extension
  `.epub`/`.kepub.epub`/`.kepub` ; sinon `FileMissing`, `ReferenceWithoutLocalFile`
  sans chemin inventé, `RemoteOrNotDownloaded` si `IsDownloaded=false`
  explicite sur entrée sans chemin, `Technical` pour CT=9/899, `Unknown`
  (« Indéterminé ») pour chemin invalide/montage non résolu/extension
  inconnue/fichier vide ou illisible/ContentType inconnu ; voir
  `docs/kobo-classification-catalogue.md`),
  `KoboLibraryComparisonService` (comparaison PURE locaux ↔ liseuse :
  `Matched` = fichier physiquement présent uniquement, `MatchedNonPhysical`,
  `LocalOnly`, `DeviceOnly` physiques, `ReferenceOnly`, `UncertainDevice`,
  `Suggestions` calculées uniquement sur les livres physiquement présents),
  `KoboTransferPlanner` (plan de préparation en lecture seule, aucune
  écriture — n'efface jamais une valeur liseuse avec une valeur locale vide ;
  suspend tout transfert si une correspondance existe déjà sur un livre
  présent (`KindExistingCandidate`) ou une entrée non physique
  (`KindReferenceCandidate`), anti-doublon, un seul élément par livre local ;
  `KoboSimilarity` ignore le score 40 « ISBN différents — édition différente »
  et ajoute un rapprochement prudent titre proche : préfixe au mot près = 70
  prioritaire, inclusion = 60, + auteur compatible ; utilisé par la
  comparaison (suggestions) et le plan, sans association automatique),
  `KoboDeviceIdentityParser` + `KoboVersionFile`,
  `KoboReplacementWriter` (écriture des métadonnées par fichier de
  remplacement indépendant : identité **post-remplacement informative** —
  FAT32 la change au `File.Move` — tandis que taille/SHA-256/intégrité/
  schéma+DbVersion/colonnes/nombre de livres et lignes `content`/`Bookmark`/
  `WordList`/mode journal/absence `-wal`/`-shm`/`-journal`/sauvegarde
  préopération re-vérifiée restent bloquants ; toujours non câblé à l'UI),
  **lot A (préparé, non activé)** : `KoboContentWriter` (`PushMetadata` :
  liste blanche stricte `Title`/`Attribution`/`Series`/`SeriesNumber`,
  re-vérification du `ContentID` avec `ContentType='6'` et ISBN cohérent,
  sauvegarde vérifiée obligatoire, `integrity_check` avant/après, une seule
  instruction `UPDATE … WHERE ContentID = $id AND ContentType='6'`,
  lignes modifiées = 1 sinon rollback, ne lève jamais — retourne
  `KoboWriteOutcome` ; `RestoreColumns` : restauration CIBLÉE des champs
  modifiés, refus conservateur si la valeur a changé depuis, parcours du
  journal du plus récent au plus ancien ; `FailBatch` garantit une ligne
  d'audit même pour un échec avant ouverture du lot) et
  `KoboWriteJournalRepository` (tables `KoboWriteBatches`/`KoboWriteJournal`,
  migration v9 ; `StartBatch` idempotent `INSERT OR IGNORE` sur `sync_id` ;
  commande neuve à chaque appel). `KoboSyncWindow` (onglets Vue d'ensemble /
  Catalogue liseuse / Diagnostic / Comparaison / Préparation transferts /
  Sauvegardes PC / Historique ; synthèse permanente livres locaux / physiques
  Kobo / indexés Nickel / non indexés / nouveaux / déjà présents / probables /
  conflits ; la copie physique de nouveaux EPUB est disponible mais aucune
  écriture SQL n'est câblée). L'UI ne fait jamais de SQL sur la base de
  la liseuse. **Phase lecture seule : `DeviceWritesAllowed` est toujours
  `false`, `KoboContentWriter` n'est appelé que par les tests (jamais par
  l'UI) et `KoboMetadataSynchronizer.Push`/`KoboCoverSynchronizer.Push`
  lèvent `NotSupportedException`** — n'activer aucune écriture tant que
  `docs/kobo-rapport-lot-a.md` n'est pas validé par l'utilisateur **ET** que
  l'approche d'écriture n'a pas été revue à la lumière du rapport réel
  ci-dessous. **IMPORTANT — première écriture réelle contrôlée
  (19/12/2026, rapport `docs/kobo-rapport-premiere-ecriture-reelle.md`)** :
  l'écriture d'une seule colonne (`Title`) sur un livre a réussi côté base
  mais n'a pas persisté après redémarrage, et la base de la liseuse a été
  **structurellement corrompue** par le traitement du WAL par le firmware
  (`integrity_check` en échec) ; base restaurée depuis la sauvegarde
  vérifiée. **L'approche d'écriture par WAL externe n'est PAS sûre : le
  lot A ne doit PAS être activé en l'état** ; la validation du rapport lot A
  ne suffit plus. Les tests sur copie réelle `KoboRealDatabaseWriteTests` ont
  été joués le 19/12/2026 (fixture réelle présente, test réussi) — ils ne
  préjugent pas de la sûreté après redémarrage de la liseuse. Rappel : un
  test ignoré n'est pas un test réussi.
- Racine de bibliothèque codée en dur dans `LibraryService.LibraryRoot`
  (`Documents\KoboLibrary`), créée au constructeur du service ; le
  constructeur accepte une racine optionnelle (utilisée par les tests).
  La base SQLite `library.db` vit dans cette racine (précédent Calibre).

## Commandes

```powershell
dotnet build                                              # vérification compilation
dotnet test                                               # suite KoboLibrary.Tests (xunit)
dotnet test --filter "FullyQualifiedName~EpubServiceTests"  # une classe de tests ciblée
dotnet run --project .\KoboLibrary\KoboLibrary.csproj     # lance la GUI (non vérifiable en session headless)
```

Après chaque modification significative : `dotnet restore` puis `dotnet build`,
et corriger les erreurs introduites. Ne pas masquer les avertissements ni
désactiver le nullable pour les faire disparaître.

## Pièges vérifiés dans le code

- `MainWindow.RefreshView()` trie et regroupe en comparant le texte exact des
  entrées de `SortCombo` (« Auteur (A-Z) », « Récemment ajouté ») et de
  `GroupCombo` (« Par auteur », « Par série ») via `ParseSort`/`ParseGrouping` :
  renommer un item du XAML casse silencieusement le tri/le regroupement.
- L'import n'écrase jamais un fichier existant : renommage automatique en
  ` (2)`, ` (3)`… dans `LibraryService.ImportEpub`. Conserver ce comportement.
- Les href du manifeste OPF sont relatifs à l'emplacement du fichier OPF lui-même
  (tel que déclaré dans `container.xml`) : l'élément `<package>` n'a pas
  d'attribut `path`. La recherche d'entrée dans le ZIP ignore la casse
  (`EpubService.FindEntry`) car les archives varient.
- Les messages utilisateur sont en français et passent par `MessageBox` ;
  les erreurs d'import nomment le fichier fautif.
- `LibraryDatabase.CreateConnection` utilise `Pooling=False` : avec le
  pooling activé, Microsoft.Data.Sqlite garde la connexion ouverte après
  `Dispose`, ce qui verrouille `library.db` sur Windows (dossiers de test
  non supprimables, bibliothèque non déplaçable). Ne pas retirer.
- `Border` n'a pas d'événement `MouseDoubleClick` (ce n'est pas un Control) :
  la vignette livre détecte le double-clic via `PreviewMouseLeftButtonDown`
  + `e.ClickCount == 2`.
- Un `Style` **explicite** dont le `TargetType` ne correspond pas à l'élément
  qui le applique fait lever `InvalidOperationException` au moment de
  l'application — la fenêtre plante à sa construction (vérifié : crash
  « Modifier… » de la barre groupée, `BulkEditWindow` avec un style
  `TargetType="TextBlock"` posé sur des `CheckBox`). Toujours vérifier le
  `TargetType` d'un `Style` référencé via `StaticResource`.
- Les couvertures sont chargées via flux (`CoverPathToImageConverter.TryLoad`,
  `BitmapImage` figé + cache statique) et jamais par URI : les vrais noms de
  fichiers contiennent accents, apostrophes et crochets qui cassent la
  conversion URI.
- Aperçu des couvertures distantes (recherche de métadonnées) : ne pas
  confier l'`UriSource` à WPF — un échec de téléchargement différé remonte
  comme exception non gérée du dispatcher et `BitmapImage` n'expose aucun
  événement public pour le neutraliser (`InitFailed` n'existe pas, CS1061
  vérifié par le compilateur). `MetadataResultRow` télécharge lui-même les
  octets (HttpClient statique, http/https seulement) puis décode depuis un
  flux (`CacheOption.OnLoad` + `Freeze`) ; toute erreur laisse la vignette
  vide (glyphe « 🖼 » de repli).
- L'ISBN n'est extrait de l'OPF que depuis un `dc:identifier` dont l'attribut
  `scheme` (EPUB 3) ou `opf:scheme` (EPUB 2) mentionne ISBN. Pas de
  reconnaissance par motif dans le texte — sinon un faux ISBN serait persisté.
- Le `KoboLibrary.GlobalUsings.g.cs` généré dans `obj/` peut être périmé
  (il a manqué `System.Net.Http`/`System.IO` un build, d'où des CS0246
  trompeurs alors qu'`ImplicitUsings=enable`). Convention du dépôt : toujours
  ajouter les `using` explicites dans les nouveaux fichiers ; si un type
  « introuvable » semble anormal, faire un `dotnet clean` avant de conclure.
- `Assert.Throws<JsonException>` d xUnit exige une correspondance EXACTE du
  type : `JsonDocument.Parse` lève `JsonReaderException` (sous-classe).
  Utiliser `Assert.ThrowsAny<JsonException>` pour les erreurs de parsing.
- Google Books bridde l'accès **anonyme** (429 « quota épuisé », souvent
  dès la première requête ; le quota anonyme vaut parfois 0). Ne pas
  réessayer en boucle ni scraper : la clé API personnelle gratuite est la
  voie officielle, saisie dans `SettingsWindow` (stockée en base, table
  `Settings`, migration v3) avec repli sur la variable d'environnement
  `KOBO_LIBRARY_GOOGLE_BOOKS_API_KEY` — résolution par
  `GoogleBooksProvider.ResolveApiKey` (pur, testé ; la base prime). La clé
  est en clair dans `library.db` : même modèle de menace qu'une variable
  d'environnement, ne pas promettre de chiffrement. Les codes HTTP sont
  traduits en français par `GoogleBooksProvider.DescribeHttpError`
  (pur, testé) — ne pas revenir à `EnsureSuccessStatusCode` (message brut
  anglais à l'écran).
- Migrations SQLite : `PRAGMA user_version` + transactions avec rollback
  dans `LibraryDatabase.Migrate` (v1 Books, v2 colonne `isbn`, v3 table
  `Settings`, v4 colonne `content_hash`, v5 colonne `notes`, v6 drapeaux
  `metadata_enriched`/`cover_enriched`, v7 colonnes Kobo `kobo_content_id`/
  `kobo_sync_state`/`kobo_device_label`/`kobo_last_sync` + tables
  `KoboReadingState`/`KoboAnnotations`/`KoboWords`/`KoboSyncHistory`, v8
  colonnes de résolution `sync_status`/`conflict_reason`/`first_seen_at` +
  `hidden`/`volume_id` + table `KoboSyncConflicts`, v9 tables
  `KoboWriteBatches` (lots d'écriture du lot A : `sync_id` clé primaire,
  appareil, DbVersion, début/fin, statut, message, intégrité avant/après)
  et `KoboWriteJournal` (une ligne par colonne modifiée : `content_id`,
  `column_name`, `old_value`, `new_value`, date, DbVersion, `sync_id`,
  résultat des contrôles) + index `IX_KoboWriteJournal_Content`, v10 colonne
  `is_favorite` sur `Books` pour le filtre « Favoris » local). Toute
  nouvelle table ou colonne passe par une migration incrémentale — ne jamais
  `ALTER`/`CREATE` hors `Migrate`, et mettre à jour les assertions de version
  dans `BookRepositoryTests`/`SettingsRepositoryTests`. Chaque bloc de
  migration doit finir par `SetUserVersion` + `Commit` — un oubli fait
  rollback au Dispose et la colonne disparaît silencieusement (vérifié : 18
  tests en échec pour ce seul oubli).
- Sélection multiple (MainWindow) : la vue est un `ItemsControl` à regroupement
  manuel — pas de sélection native. Elle est tenue à la main : `HashSet<Book>
  _selectedBooks` + liste plate `_displayedBooks` (ordre d'affichage, pour la
  plage Maj+clic) + `Book.IsSelected` (INotifyPropertyChanged) que le
  surlignage XAML déclenche. `Border` n'ayant pas `MouseDoubleClick`, le
  clic/double-clic passe par `PreviewMouseLeftButtonDown` (Ctrl = bascule,
  Maj = plage, clic dans le vide et Échap = désélection, Ctrl+A = tout) ; le
  clic dans le vide se repère via le preview du `ScrollViewer` + remontée de
  l'arbre visuel jusqu'à un `DataContext` de type `Book`.
- Import automatique (`EpubFolderWatcher`) : les événements `BookImported` /
  `ImportFailed` sont levés depuis des threads d'arrière-plan — l'UI doit les
  retransmettre via son `Dispatcher`. L'import n'a lieu qu'après une période
  d'accalmie (injectable pour les tests) et une ouverture exclusive du
  fichier (`FileShare.None`) : une copie en cours n'est jamais lue à moitié.
  Les imports (manuellement et automatiquement) passent par
  `EpubImportService`, sérialisés par `SemaphoreSlim` — la détection de
  doublons (empreinte) ne doit jamais être concurrencée. Si la lecture des
  métadonnées échoue, la copie orpheline est retirée de la bibliothèque.
- Le dossier surveillé est persisté (réglage `watch_folder` dans `Settings`)
  et repris au démarrage ; s'il n'existe plus, le réglage obsolète est
  supprimé en silence. « Arrêter la surveillance » retire le réglage.
- Édition groupée (`BulkEditWindow`) : champ coché + vide = effacer la valeur
  (auteur vidé = retour au placeholder `Book.PlaceholderAuthor`). Titre, ISBN,
  description et notes sont exclus de l'édition groupée.
- Les notes personnelles (colonne `notes`, migration v5) sont lues à l'ordinal
  15, les drapeaux `metadata_enriched`/`cover_enriched` (migration v6) aux
  ordinaux 16/17, les colonnes Kobo (migration v7) aux ordinaux 18-21 et
  `is_favorite` (migration v10) à l'ordinal 22 dans `BookRepository.ReadBook`
  — ajouter une colonne = l'ajouter en fin de SELECT et recaler les ordinaux,
  sinon `IndexOutOfRange` au premier chargement.
- `BookRepository.Update` persiste `cover_path` : une couverture fournisseur
  téléchargée depuis la fiche (`BookDetailWindow.ApplyMatchAsync` écrit le
  chemin en mémoire) doit survivre au redémarrage. Ne jamais retirer cette
  colonne de l'UPDATE (bug rencontré : couverture perdue au relancement).
  `file_path`, lui, ne change jamais via Update.
- Badges « Métadonnées/Vignette importées » : ils ne reflètent QUE
  l'enrichissement depuis un fournisseur (`Book.MetadataEnriched` /
  `CoverEnriched`, migration v6), jamais l'import brut d'un EPUB. Le drapeau
  n'est posé dans `BookDetailWindow` qu'à l'« Enregistrer » suivant
  l'application d'un résultat fournisseur (`_matchApplied`) — un « Annuler »
  ne doit rien activer ni persister.
- Kobo — Microsoft.Data.Sqlite 10 n'expose que DEUX surcharges de
  `BackupDatabase` : `(destination)` et `(destination, destinationName,
  sourceName)`. La version 6 arguments de sqlite3_backup n'existe pas —
  CS1501 si tenté. Utiliser `(destination)` : snapshot cohérent, WAL géré
  par SQLite elle-même.
- Kobo — la version du firmware N'est PAS `PRAGMA user_version` (toujours 0
  sur la Clara BW observée) : c'est la table `DbVersion(version)` qu'il faut
  lire. Le schéma réel observé (DbVersion 176, famille `kobo-content-v176`)
  est documenté dans `docs/kobo-rapport-schema.md` ; ne jamais présumer une
  colonne : chaque lecture est gardée par `PRAGMA table_info`
  (`KoboReadingDataImporter`).
- Kobo — politique de schéma conservatrice en phase lecture seule :
  `Unknown` (table `content` absente) OU `Incompatible` (même une seule
  colonne utile manquante) = opération refusée, éléments manquants listés
  pour le rapport. Ne pas assouplir sans décision explicite.
- Kobo — séquence en DEUX PASSES obligatoire pour les métadonnées/séries
  (validé sur Clara BW le 22/12/2026) : Nickel réimporte les EPUB modifiés à
  la connexion suivante et **réinitialise** `Series`, `SeriesNumber`,
  `SeriesNumberFloat` et `SeriesID` (il ne lit pas les séries dans les EPUB
  sideloadés ; Title/Attribution/etc. proviennent de l'OPF). Après l'import
  Kobo, relancer la synchronisation : le plan ne contient plus que des
  métadonnées de base (`epub=False`, `cover=False`) et écrit `SeriesID`
  (= nom de la série) sans toucher aux EPUB — les séries sont alors visibles
  et persistent après rebranchement/redémarrage. Vérifié aussi : un EPUB
  réécrit avec `<opf:metadata>`/`<opf:meta>` (préfixe ajouté par le
  sérialiseur XML) n'était pas indexé par Nickel — normaliser l'OPF supprime
  le préfixe `opf:` des balises.
- Kobo — synchronisation métadonnées/couverture : ne jamais réactiver
  l'écriture WAL directe (`KoboContentWriter`/`OpenForWrite`) qui a corrompu la
  base le 19/12/2026 ; passer par `KoboReplacementWriter` (base),
  `EpubMetadataWriter` (EPUB de la liseuse, original sauvegardé) et
  `KoboMetadataCoverSyncService`/`KoboCoverImageRenderer` (caches
  `.kobo-images` `.parsed` = JPEG, dimensions conservées, `N3_FULL` en niveaux
  de gris). Toujours sauvegarder l'original avant remplacement et ne jamais
  toucher aux données de lecture. Voir
  `docs/kobo-synchronisation-metadonnees-couverture.md`.
- Kobo — association lecture seule : outre `KoboBookMatcher` (seuil
  d'auto-lien 90), `KoboReadingDataImporter` associe par **identité binaire**
  (SHA-256 du fichier local == SHA-256 du fichier physique copié sur la
  liseuse, cas unique des deux côtés) — preuve forte qui contourne les
  métadonnées liseuse non fiables (`ISBN` = `calibre:…`, `urn:uuid:…`, ASIN,
  titres suffixés, fichiers réorganisés). `KoboBookMatcher.IsbnKey` n'accepte
  que 10 ou 13 chiffres (X final admis) et rejette le reste : ne jamais
  comparer un ISBN local à un UUID/identifiant Calibre. Un lien Kobo connu
  n'est JAMAIS relinké tant que son ContentID existe sur la liseuse (conflit
  conservé) ; s'il est totalement absent du catalogue et qu'une identité
  binaire est prouvée, il est remplacé (note « lien obsolète remplacé » dans
  le résultat). Vérifié sur la base réelle du 22/12/2026 : 17/17 livres
  associés par SHA-256, progression visible (3 livres en cours), l'ancien
  état « La psy terminé » appartenait à une entrée supprimée de la liseuse.
- Kobo — comparaison ISBN : `KoboBookMatcher.Normalize` remplace la
  ponctuation par des espaces, donc « 978-2-290-35343-1 » ≠
  « 9782290353431 » après normalisation. La comparaison passe par
  `IsbnKey` dédié (chiffres + X uniquement) — ne pas comparer les ISBN via
  `Normalize`.
- Kobo — `KoboDeviceDetector` est `sealed` : pas de membre `virtual`
  possible. Le test injecte `DriveEnumerator` (propriété `Func`) au lieu
  d'hériter. Même piège pour les helpers de test : une méthode d'instance
  d'une classe de test xUnit n'est pas accessible depuis un helper `static`.
- Kobo — `KoboDatabaseBuilder` crée son schéma paresseusement
  (`EnsureSchema` + `CREATE TABLE IF NOT EXISTS`) : les tests appellent
  `AddBook`/`AddBookmark`/`AddWord` AVANT `Build()` ; sans paresse,
  « no such table: content ». `Lock()` garde une transaction EXCLUSIVE
  ouverte jusqu'au Dispose du retour.
- Kobo — ne JAMAIS réutiliser une `SqliteCommand` déjà exécutée avec des
  paramètres liés : la réutilisation transporterait leurs valeurs (doublons)
  et Microsoft.Data.Sqlite lève « Must add values for the following
  parameters: » (liste vide, message trompeur — vérifié en reproduction
  hors application). Toujours créer une commande neuve
  (`KoboSyncRepository.ResolveConflicts` en est la cause corrigée).
- Kobo — lectures lecture seule (inspection, catalogue, import des données de
  lecture) : utiliser `KoboConnectionManager.OpenForDiagnostics` (ReadWrite
  SANS écriture) et jamais `OpenReadOnly` — sur une base WAL fermée propre,
  `ReadOnly` laisse `-wal`/`-shm` sur le volume de la liseuse après fermeture
  (vérifié le 22/12/2026 : OpenForDiagnostics ne laisse aucun sidecar, SHA et
  mtime du principal inchangés). Ne jamais exécuter d'écriture sur cette
  connexion. `KoboDatabaseInspector` relève les sidecars présents AVANT
  ouverture (la connexion en crée tant qu'elle est ouverte).
- Kobo — SQLite est typé dynamiquement : une colonne déclarée `INTEGER` peut
  contenir du texte booléen sur la vraie base (observé le 22/12/2026 :
  `Bookmark.Hidden` = `'false'` sur un signet `dogear` récent). Toute lecture
  numérique doit être défensive (`KoboReadingDataImporter.Int/Long/Double`,
  `KoboCatalogService.Int` : `'true'`/`'false'` et texte non numérique ne
  doivent JAMAIS lever de `FormatException`).
- Kobo — la copie de fichiers principal+`-wal`+`-shm` comme repli de
  lecture a été SUPPRIMÉE de `KoboConnectionManager` (décembre 2026, point 1
  de la relecture technique) : aucune garantie de cohérence si la liseuse
  écrit pendant la copie. Ne jamais la réintroduire ; échec d'ouverture =
  `KoboDeviceAccessException`, opération interrompue. Seul sqlite3_backup
  (`KoboBackupService`) produit un snapshot fiable.
- Kobo — ReadStatus : SEULE la valeur 0 a été observée sur la vraie base
  (livres non lus). Aucune table de correspondance n'est inventée ; la
  cohérence ReadStatus ↔ `___PercentRead` n'est que signalée
  (`KoboReadingPolicy.CheckCoherence`), jamais corrigée. L'écriture de
  ReadStatus (lot C) reste interdite tant que d'autres valeurs n'ont pas
  été observées (harnais `kobo-diag`, étude ReadStatus, à rejouer à la
  prochaine connexion de la liseuse).
- Kobo — `SqliteConnection.DefaultTimeout`/`CommandTimeout` (et donc
  `KoboConnectionManager.WriteBusyTimeoutSeconds`) s'expriment en
  **SECONDES** (défaut 30), pas en millisecondes : une valeur en ms (ex.
  `1000`) fait attendre ~16 minutes au lieu d'1 s (vérifié — blocage observé
  sur un test de base verrouillée). Toujours raisonner en secondes.
- Kobo — le dossier de sauvegardes contient désormais un **manifeste
  sidecar** `<backup>.manifest.json` à côté de chaque sauvegarde vérifiée :
  tout test qui vérifie le contenu du dossier (`Directory.GetFiles`) doit
  exclure le manifeste (`KoboBackupService.ManifestPathFor(...)`), sinon il
  échoue. Une sauvegarde sans manifeste n'est PAS vérifiée (crash possible en
  cours de création) et `RestoreVerifiedBackup` la refuse. Les sauvegardes
  utilisateur existantes (dossier `Documents\KoboLibrary\KoboBackups`) ont été
  vérifiées le 20/12/2026 : deux vérifiées et restaurables sur copie (même
  SHA, 2 329 livres, DbVersion 176), une sans manifeste conservée non
  vérifiée, avec artefacts `-wal` 0 o / `-shm` 32 Ko conservés — voir
  `docs/kobo-verification-sauvegardes.md`. `VerifyBackup`/restauration ne
  modifient jamais l'original (copie temporaire).
- Kobo — `KoboWindowsFileGuard.SidecarsPresent` couvre `-wal`, `-shm` **et
  `-journal`** ; le writer de remplacement exige l'absence des trois. Son
  identité post-remplacement est **informative** (FAT32 change l'identité au
  `File.Move`) ; ne pas la rendre bloquante, mais ne jamais affaiblir les
  contrôles de contenu (taille, SHA-256, intégrité, schéma/DbVersion, colonnes,
  comptages `content`/livres `ContentType='6'`, `Bookmark`/`WordList`, mode
  journal, sidecars, sauvegarde/manifeste re-vérifiés). `DeviceWritesAllowed`
  reste `false` et le writer reste non câblé à l'UI.
- UI — boutons de navigation : « Récemment ajoutés » trie par date d'ajout,
  « Favoris » filtre `Book.IsFavorite` (migration v10, bascule via menu
  contextuel ou fiche), regroupement Auteurs/Séries via le ComboBox. Les
  ComboBox utilisent les styles sombres implicites de `App.xaml` (ne pas
  remettre `Foreground="#202630"` sur fond sombre). La page Kobo expose des
  onglets Vue d'ensemble / Catalogue liseuse / Comparaison / Préparation
  transferts / Sauvegardes PC / Historique ; elle ne fait jamais de SQL sur la
  liseuse et n'expose aucun bouton d'écriture. L'onglet Catalogue liseuse
  affiche le compteur principal « LIVRES SUR LA LISEUSE » = seuls les fichiers
  locaux confirmés, des compteurs séparés (références sans fichier local,
  fichiers introuvables, indéterminés, contenus techniques exclus) et des
  filtres par statut ; les badges ne présentent jamais une référence comme un
  livre installé.
- Kobo — classification/catalogue : ne jamais déduire la présence physique de
  la seule ligne `content` ni de la seule absence de `file://` ; ne jamais
  inventer de chemin pour une entrée sans chemin ; ne jamais associer
  automatiquement un EPUB local à une entrée `ReferenceWithoutLocalFile`,
  `RemoteOrNotDownloaded`, `FileMissing` ou `Unknown` (l'auto-lien
  `KoboReadingDataImporter` et les suggestions `KoboLibraryComparisonService`
  ne portent que sur `PresentOnDevice`, mais les états de lecture/annotations
  de toutes les entrées restent importés). `KoboSyncService.LinkBookManually`
  refuse une entrée non physiquement présente. `KoboCatalogBook.Status` a une
  valeur par défaut `PresentOnDevice` pour compatibilité des constructions de
  tests ; l'application construit toujours le statut via
  `KoboCatalogClassifier`. La copie `Samples/kobo/KoboReader.sqlite` sans
  dossiers `Auteur/...` classe logiquement les 17 références `file://` en
  `FileMissing` ; ne pas en déduire l'état réel du volume `D:` (vérifié le
  20/12/2026 : les 17 fichiers existent bien sur la Clara BW réelle).
  Voir `docs/kobo-classification-catalogue.md` et
  `docs/kobo-validation-fonctionnelle-reelle.md`.
- Import EPUB — `EpubImportService` doit recopier **tous** les champs OPF dans
  `Book`, notamment `Isbn = metadata.Isbn` (oubli corrigé le 20/12/2026 : la
  fiche du livre importé affichait un ISBN vide malgré un OPF valide ; test
  `ImportFiles_ConserveLisbnDeclareDansLopf`). Vérifier ce mapping lors de
  toute évolution de `EpubMetadata`.
- Kobo — `KoboContentWriter.FailBatch` doit laisser une ligne d'audit même
  pour un échec survenant **avant** l'ouverture du lot (liseuse absente, base
  verrouillée, ouverture impossible) : il appelle `StartBatch` (idempotent,
  `INSERT OR IGNORE` sur `sync_id`) avant `CompleteBatch`. Sans cela,
  `GetRecentBatches()` est vide pour ces échecs et les tests qui attendent un
  lot « échec » échouent. `StartBatch` ne doit JAMAIS réinitialiser un lot
  déjà ouvert (d'où `INSERT OR IGNORE`).
- Kobo — le nombre de livres physiquement présents vient **exclusivement de
  l'énumération du système de fichiers** (`KoboCatalogService.ReadPhysicalBooks`,
  `.epub`/`.kepub.epub`/`.kepub`, exclusion stricte de `.kobo`,
  `System Volume Information`, `$RECYCLE.BIN`). Ne jamais recompter depuis les
  lignes `content` : sur la Clara BW réelle du 21/12/2026, 6 fichiers réels
  sous `D:\KoboLibrary\...` n'étaient pas indexés alors que `content` contenait
  27 entrées `ContentType=6` (17 orphelines `file://` obsolètes + 10
  références distantes UUID) et 2 302 contenus techniques. Un même fichier
  physique pointé par plusieurs lignes SQL n'est compté qu'une fois
  (doublon signalé dans le rapport de diagnostic).
- Kobo — `KoboPlacement` ne construit ses candidats que sur les fichiers
  physiques réels (avec métadonnées de l'entrée `MatchedBooks` correspondante).
  Ne JAMAIS réintroduire les entrées `OrphanedEntries`/`RemoteBooks` (ou
  `catalog.Books` non physiques) comme candidats métadonnées : c'était la
  cause de l'écart 6/11 (11 livres locaux classés `Ambiguous` à cause d'anciens
  `kobo_content_id`/métadonnées d'entrées SQL sans fichier). Un candidat
  unique crédible = `ProbableMatch` (non copié, jamais assimilé à une présence
  physique), plusieurs meilleurs candidats = `Ambiguous`, aucun = `NewToSend`.
  Voir `docs/kobo-rapport-diagnostic-6-11.md`.
- Kobo — « copié sur la liseuse » ≠ « intégré Nickel » : `KoboFileSyncService`
  vérifie taille + SHA-256 du temporaire puis du fichier final après
  `File.Move`, et renvoie « Copié sur la liseuse — intégration Nickel non
  encore constatée » (`NickelIntegrationObserved=false`). L'intégration n'est
  constatée qu'après relecture indépendante montrant une entrée
  `ContentType=6` correspondant au fichier physique (`MatchedBooks`) ; tant
  qu'elle manque, le fichier est dans `UnindexedFiles`. Ne jamais annoncer
  « intégré Nickel » juste après une copie.
- Tests — `dotnet test --no-build` exécute le DLL applicatif **copié dans la
  sortie des tests** lors de la dernière build complète : rebâtir
  uniquement `KoboLibrary.csproj` ne suffit pas, les tests tournent alors sur
  un DLL périmé (symptôme : un correctif applicatif « ignoré »). Rebâtir le
  projet de tests (`dotnet build KoboLibrary.Tests\KoboLibrary.Tests.csproj`)
  ou lancer `dotnet test` sans `--no-build`.
- Tests — xUnit compte comme « réussi » un test qui **return tôt** (fixture
  absente) : `KoboRealDatabaseWriteTests` s'achève sur un avertissement et ne
  vérifie rien quand `Samples/kobo/KoboReader.sqlite` manque. Dans les
  rapports, ne PAS le compter comme réussi (règle du cahier des charges : « un
  test ignoré n'est pas un test réussi »). Le 19/12/2026 la fixture a été
  créée via `kobo-diag --copier` (manifeste + `VerifyBackup`) et le test a
  été réellement joué et réussi.
- PowerShell : `Get-Content -Raw`/`Set-Content` sans `-Encoding UTF8`
  corrompent les accents des fichiers sources (caractères parasites
  observés dans du texte français). Toujours `-Encoding UTF8` ou passer par
  les outils d'édition dédiés.

## Règles projet non négociables

- Importation = copie dans la bibliothèque ; ne jamais modifier silencieusement
  l'EPUB source. Les métadonnées corrigées iront dans une copie à l'export.
- Fournisseurs de métadonnées : API officielles uniquement (Google Books,
  Open Library), jamais de scraping fragile, jamais de contournement
  d'anti-robots. N'envoyer que titre/auteur/ISBN — jamais le fichier EPUB.
- Pas de dépendance à Calibre.
- Kobo : `.kobo/KoboReader.sqlite` est critique — sauvegarde datée et
  vérifiée avant toute écriture, transactions SQLite avec rollback, mode
  diagnostic lecture seule d'abord, inspecter le schéma réel plutôt que
  présumer un format, respecter l'éjection USB. **La phase lecture seule est
  implémentée et validée sur une Clara BW réelle (base de la liseuse
  vérifiée inchangée, SHA-256) ; les écritures directes restent interdites
  (`NotSupportedException`) tant que `docs/kobo-rapport-ecriture.md` et
  `docs/kobo-rapport-lot-a.md` ne sont pas validés par l'utilisateur — et
  **l'approche par WAL externe est de surcroît invalidée par l'écriture réelle
  du 19/12/2026 (`docs/kobo-rapport-premiere-ecriture-reelle.md`) : lot A
  direct NON activable, base corrompue puis restaurée.** Seule exception
  activée le 22/12/2026 : la synchronisation métadonnées/couverture via
  `KoboReplacementWriter` + `EpubMetadataWriter` + caches `.kobo-images`, avec
  sauvegardes vérifiées obligatoires (voir
  `docs/kobo-synchronisation-metadonnees-couverture.md`). ReadStatus et
  données de lecture : toujours aucune écriture.
- Prévoir MVVM quand la logique grandit : les ViewModels ne doivent pas accéder
  directement à SQLite ou aux API réseau.

## Roadmap

Étapes 1 (métadonnées OPF + couvertures), 2 (persistance SQLite), 3 (fiche
ouvrage + édition des métadonnées, schéma SQLite v2 avec colonne `isbn`),
4 (vue regroupée par auteur/série, `BookQuery` + `BookGroup`) et 5
(fournisseurs de métadonnées Google Books + Open Library, couche
`Services/Metadata`) terminées, plus les paramètres en base (table
`Settings`, migration v3, fenêtre `SettingsWindow`) et le téléchargement de
la couverture du fournisseur (`MetadataMatch.CoverImageUrl` annoncée par
l'API — jamais devinée ; `CoverDownloader` télécharge et valide ;
`LibraryService.SaveDownloadedCover` écrit dans Covers avec renommage
«  (2) » comme l'import ; le bouton « 🖼 Couverture » de
`MetadataSearchWindow` ne l'applique à l'ouvrage que si le MÊME résultat
est ensuite « Appliqué »), la détection des doublons à l'import (empreinte
SHA-256 en base, colonne `content_hash`, migration v4 ;
`LibraryService.ImportEpub` retourne un `ImportedEpub(Path, ContentHash)` et
lève `DuplicateBookException` ; les livres pré-v4 ont leur empreinte
calculée paresseusement au prochain import), le tome/série Google Books
(`seriesInfo` → `MetadataMatch.VolumeNumber`/`SeriesId`, nom de série via
`GetSeriesTitleAsync` au moment d'« Appliquer », best effort), l'aperçu des
couvertures fournisseurs dans la liste des résultats (`MetadataResultRow`),
l'import d'un dossier d'EPUB avec import automatique (`EpubImportService` +
`EpubFolderWatcher`, dossier persisté `watch_folder`), les indices d'état sur
les vignettes (enrichissement fournisseur uniquement — `Book.MetadataEnriched`
/ `CoverEnriched`, migration v6), la sélection
multiple avec actions groupées (`BulkEditWindow`) et l'aperçu sur sélection
simple avec notes personnelles (colonne `notes`, migration v5 — éditées dans
l'aperçu et la fiche). Étape 6 : synchronisation Kobo en **lecture seule**
(module `Services/Kobo/`, migration v7, `KoboSyncWindow`, badges ⟳ Kobo,
section « KOBO » de la fiche, import de la progression/signets/annotations/
mots, sauvegarde vérifiée, historique, identification `KoboBookMatcher`) —
schéma réel inspecté sur la Clara BW de l'utilisateur (DbVersion 176,
famille `kobo-content-v176`), rapport technique dans
`docs/kobo-rapport-schema.md`, validation réelle bout en bout réussie
(27 états de lecture importés, base de la liseuse vérifiée inchangée par
SHA-256). Étape 6 bis : préparation de la phase d'écriture après relecture
technique en 7 points (décembre 2026) — migration v8 (résolution de
conflits : `sync_status`/`conflict_reason`/`first_seen_at`,
`hidden`/`volume_id`, table `KoboSyncConflicts`), politique pure
`KoboReadingPolicy` (aucune écrasure sans règle fiable, horodatages observés
uniquement, cohérence signalée jamais corrigée), matcher v2 (identifiant Kobo
connu jamais relinké, seuil 90, `.epub`/`.kepub.epub`, collisions),
suppression de la copie de repli principal+`-wal`+`-shm`
(`KoboDeviceAccessException`), préservation `Hidden`/`VolumeID` des
annotations (aucun DELETE), étude ReadStatus/couvertures dans le harnais
`kobo-diag` (hors dépôt, mode `--copier` → `Samples/kobo/`), rapport
`docs/kobo-rapport-ecriture.md` (lots A/B/C, risques résiduels). Étape 6 ter
: préparation du **lot A** (écriture des métadonnées bibliographiques,
décembre 2026) — migration v9 (tables `KoboWriteBatches`/`KoboWriteJournal`),
mécanisme `KoboContentWriter` (liste blanche `Title`/`Attribution`/`Series`/
`SeriesNumber`, re-vérification du `ContentID`, sauvegarde vérifiée
obligatoire, `integrity_check` avant/après, lignes modifiées = 1 sinon
rollback, ne lève jamais) avec restauration **ciblée** `RestoreColumns`
(jamais de restauration globale, refus conservateur si la valeur a changé
depuis), sauvegardes durcies (manifeste sidecar SHA-256, écriture atomique
crash-safe, `VerifyBackup`, `RestoreVerifiedBackup`), `OpenForWrite` +
`WriteBusyTimeoutSeconds` (en secondes), analyse des écritures
`docs/kobo-analyse-ecritures-content.md`, rapport final
`docs/kobo-rapport-lot-a.md` (checklist d'activation), harnais `kobo-diag`
étendu (`StudyWriteAnalysis`, `--copier`). **`DeviceWritesAllowed` reste
`false` ; `KoboContentWriter` n'est appelé que par les tests.** 226 tests
(30 ajoutés par le lot A : `KoboWriteTests` 21, `KoboBackupTests` 8,
`KoboRealDatabaseWriteTests` 1). **Diagnostic réel du 19/12/2026**
(section 7 du rapport) : Clara BW connectée, copie réelle vérifiée avec
manifeste (`--copier` adapté : manifeste + `VerifyBackup`,
`StudyWriteAnalysis` exécutée exclusivement sur la copie — aucun
`NOT NULL`/index/trigger ne couvre les colonnes du lot A),
`KoboRealDatabaseWriteTests` réellement joué et réussi, base de la liseuse
SHA-256 inchangée, ReadStatus 0/1/2 observés (lot C toujours interdit).
Voir ci-dessus et « Prochaines étapes » du `README.md` : après l'écriture
réelle du 19/12/2026 (`docs/kobo-rapport-premiere-ecriture-reelle.md`,
corruption de la base par le WAL externe, base restaurée), le lot A ne doit
PAS être activé en l'état ; une nouvelle approche d'écriture sans WAL externe
doit être conçue, testée et validée. `DeviceWritesAllowed` reste `false`.
Étape 6 quater (finalisation produit, 20/12/2026) : adaptation FAT32 du writer
de remplacement (identité post-remplacement informative, contrôles renforcés,
tests d'acceptation FAT32), `KoboBackupService` durci (liste, vérification et
test de restauration sur copie temporaire sans modifier les originaux),
identification enrichie de la liseuse (`.kobo\version`, système de fichiers),
catalogue liseuse + comparaison + préparation des transferts + association
manuelle locale, refonte de `KoboSyncWindow` en onglets, favoris (migration
v10), navigation « Récemment ajoutés »/« Favoris », recherche élargie
(`BookQuery.Filter`), contrastes ComboBox et gestion d'erreurs d'import.
**Suite complète : 295 tests réussis / 295** (0 échec, 0 ignoré, ~32 s),
incluant `KoboReplacementWriterTests` (24), `KoboBackupTests` (11),
`KoboDeviceIdentityTests` (5), `KoboCatalogTests` (5). Vérification réelle des
sauvegardes utilisateur consignée dans `docs/kobo-verification-sauvegardes.md`
(aucune modification des originaux). `DeviceWritesAllowed` reste `false`,
aucun remplacement/transfert réel effectué, aucun push.
Étape 6 quinquies (classification catalogue Kobo, 20/12/2026) : distinction
explicite livres physiquement présents (fichier local réellement sondé sur le
volume) / références sans fichier local / contenus distants ou non téléchargés
établies (`IsDownloaded=false`) / fichiers introuvables / contenus techniques
(ContentType 9/899 exclus) / indéterminés ; compteur principal « Livres sur la
liseuse » limité aux fichiers confirmés, filtres dans l'onglet Catalogue,
comparaison et plan de transfert adaptés (aucune auto-association d'une
référence, anti-doublon, transfert suspendu en cas de correspondance déjà
présente). Documentation : `docs/kobo-classification-catalogue.md`.
Étape 6 sexies (validation fonctionnelle réelle du 20/12/2026, rapport
`docs/kobo-validation-fonctionnelle-reelle.md`) : Clara BW `P365692007761`
(D: / KOBOeReader / FAT32 / 4.9.77 build 4.46.23852 / DbVersion 176)
validée en lecture seule — 27 entrées ContentType=6 : **17 livres
physiquement présents** (fichiers .kepub.epub réellement sondés sur D:),
**10 références non téléchargées** (`IsDownloaded=false`), 0 fichier
introuvable, 0 indéterminé, 2 302 contenus techniques exclus ; SHA-256 de
`KoboReader.sqlite` sur D: inchangé (`ce951234…67fbd`), seul le mtime du
sidecar `-shm` existant a été rafraîchi par SQLite en lecture seule ;
bibliothèque locale restaurée à l'identique après tests (SHA `b023915a…4ae`),
sauvegardes intactes. Défauts corrigés pendant la validation : ComboBox/TabItem
sombres, `KoboDeviceInfo.ToString()` = `DisplayLabel`, mise en page
catalogue/pied de page, rapprochement plan (score 40 écarté, titre proche
préfixe 70 > inclusion 60, suggestions fusionnées/compteur), et
`EpubImportService` qui omettait de recopier `metadata.Isbn` dans `Book`.
Documentation : `docs/kobo-classification-catalogue.md`,
`docs/kobo-validation-fonctionnelle-reelle.md`. **Suite complète : 311 tests
réussis / 311** (0 échec, 0 ignoré, ~32 s), dont `KoboReplacementWriterTests`
(24), `KoboBackupTests` (11), `KoboDeviceIdentityTests` (5),
`KoboCatalogTests` (5), `KoboCatalogClassificationTests` (15). Aucune écriture
sur la Kobo, aucune suppression d'entrée, aucun changement du writer ni des
sauvegardes, aucun push.
Étape 9 (finalisation : empreintes EPUB, abandon réorganisation) :
`EpubFingerprintService` calcule SHA-256 binaire, empreinte structurelle
complète (toutes ressources décompressées, chemins triés ; ignore ordre/dates/
compression ZIP), empreinte structurelle secondaire (exclut uniquement
`META-INF/calibre_bookmarks.txt` et `iTunesMetadata.plist` — jamais OPF/images
en bloc) et empreinte textuelle XHTML normalisée. `KoboPlacement` applique
l'ordre binaire → structurel complet → structurel secondaire → textuel →
métadonnées (ambigu seulement), avec catégories `NewToSend` (« Nouveau »),
`AlreadyPresentBinary` (« Déjà présent »), `AlreadyPresentStructural` (« Déjà
présent — contenu identique »), `ProbableMatch` (« Correspondance probable »),
`Ambiguous`, `Conflict`, `Impossible` ; plus de `Reorganize`. Les livres déjà
présents ne sont jamais déplacés/supprimés ; les ambigus ne bloquent plus
l'envoi des nouveaux ; destination occupée par un contenu différent = Conflit ;
idempotence même avant scan Nickel. UI récapitulatif : Nouveaux / Déjà présents
/ Contenus identiques / Correspondances probables / Ambigus / Conflits /
Impossibles. Tests `EpubFingerprintTests` (8) + `KoboSyncFeatureTests`
étendus. Documentation : `docs/kobo-synchronisation.md`. **Suite complète :
333 tests réussis / 333**.
Mission corrective 6/11 (21/12/2026) : catalogue physique basé sur le système
de fichiers (`PhysicalBooks`, `KoboDatabaseBooks`, `MatchedBooks`,
`OrphanedEntries`, `UnindexedFiles`, `RemoteBooks`), rapport
`KoboCatalogDiagnostic` (onglet Diagnostic + export `.txt`), rapprochement
`KoboPlacement` limité aux fichiers physiques (métadonnées fortes uniques =
`ProbableMatch`, plusieurs candidats = `Ambiguous`, orphelines/distantes
jamais bloquantes), copie vérifiée taille + SHA-256 avant/après `File.Move`
et état « intégration Nickel non encore constatée », journal local enrichi,
interface simplifiée. Rapport : `docs/kobo-rapport-diagnostic-6-11.md` ;
validation réelle lecture seule : 6 fichiers physiques, 0 indexé, 6 non
indexés, 17 orphelines, 10 distantes, plan sur 17 livres locaux = 6 déjà
présents binaires + 11 nouveaux exécutables, 0 ambigu/conflit, SHA-256 de
`D:\.kobo\KoboReader.sqlite` inchangé `cf05e21e…813adb`, aucun sidecar créé,
bibliothèque locale non modifiée. Nouveaux tests `KoboPhysicalCatalogTests`
(5). **Suite complète : 338 tests réussis / 338**, build Release 0
erreur/avertissement, publication `win-x64` reconstruite. `DeviceWritesAllowed`
reste `false`, aucune écriture SQL sur la Kobo, aucun push.
Étape 8 (synchronisation physique + état de lecture, 20/12/2026) : état de
lecture affiché dans la bibliothèque (barre + libellé « Non lu — 0 % » /
« En cours — N % » / « Terminé — 100 % », filtres Non lus/En cours/Terminés,
tri par état, date de dernière lecture et temps total dans l'aperçu ; source =
`KoboReadingState`, liseuse reste la référence, aucune donnée inventée) ;
synchronisation physique `KoboPlacement` (chemin
`KoboLibrary/Author/[Series/]Book/Book.epub`, sanitisation FAT32/Windows,
catégories Nouveau/Déjà présent/À réorganiser/Ambigü/Conflit/Impossible,
collisions) + `KoboFileSyncService` (copie des seuls nouveaux, idempotente,
validation EPUB, SHA vérifié, jamais d'écrasement/suppression, arrêt sur
déconnexion USB) intégrés à `KoboSyncService` (BuildSyncPlan/SynchronizeBooks,
journal local) et à `KoboSyncWindow` (boutons « Synchroniser la sélection » /
« Tout synchroniser », récapitulatif, barres de progression, résultat).
**Aucune écriture dans `KoboReader.sqlite`** : import Nickel au prochain scan
USB ; réorganisation des livres déjà présents et correspondances ambiguës
listées mais non exécutées (écriture DB non validée). Documentation :
`docs/kobo-synchronisation.md`. **Suite complète : 323 tests réussis / 323**
(dont `KoboSyncFeatureTests` 9, `ReleaseReadinessTests` 3), `DeviceWritesAllowed`
reste `false`, aucun writer appelé.
Étape 7 (préparation version 1.0, 20/12/2026) : message exact
« Synchronisation Kobo en lecture seule — les modifications et transferts
vers la liseuse ne sont pas disponibles dans cette version. » affiché dans un
bandeau de la fenêtre Kobo et en infobulle du bouton latéral renommé
« Gestion de la liseuse Kobo… » ; onglet « Préparation transferts » avec
bouton « Exécuter les transferts vers la liseuse (indisponible) » toujours
désactivé et explication ; `DeviceWritesAllowed` reste `false`, aucun writer
câblé. Robustesse démarrage (surveillance de dossier et réglages protégés,
`UnauthorizedAccessException` couverte à la détection). Métadonnées d'assembly
1.0.0 + profil `win-x64.pubxml` + `docs/installation-windows.md` +
`docs/release-1.0-validation.md`. Publication autonome validée :
`artifacts\publish\KoboLibrary-1.0.0-win-x64` (404 fichiers, 142,3 Mo, sans
PDB, sans Samples/base Kobo/sauvegarde/données personnelles), exécutable
publié lancé réellement avec la Kobo en lecture seule (17 présents / 10
références / 2 302 techniques, SHA `KoboReader.sqlite` inchangé
`ce951234…67fbd`, `library.db` restauré SHA `b023915a…4ae`, sauvegardes
intactes, aucun fichier créé dans le dossier publié). **Suite complète :
323 tests réussis / 323** en Release (0 échec, 0 ignoré, ~33 s), dont
`ReleaseReadinessTests` (3 : premier démarrage/redémarrage, données hors
dossier de publication, détection sans liseuse). Le test physique « exécutable
publié sans Kobo débranchée » n'a pas été réalisé (Kobo restée branchée) et
n'est pas déclaré réussi. Sidecars `D:` : seules les dates de modification de
`-wal` 0 o / `-shm` 32 768 o existants ont été rafraîchies par SQLite en
lecture seule, tailles et SHA principal inchangés.