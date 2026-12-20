# Validation de la version 1.0 — build, tests et publication autonome

**Date : 20 décembre 2026** — base : commits `712a9ca` + préparation 1.0.
Aucune écriture réelle sur la Kobo, aucun transfert, aucun remplacement de
base, `DeviceWritesAllowed=false`, sauvegardes et bibliothèque locale
restaurées à l'identique après validation.

## 1. Version et métadonnées d'application

- `Version` / `ProductVersion` : **`1.0.0`** ; `AssemblyVersion` /
  `FileVersion` : `1.0.0.0` ; `Product` : `KoboLibrary`.
- Pied de page : `KOBO LIBRARY · VERSION 1.0`.
- User-Agent HTTP : `KoboLibrary/1.0`.
- Aucune icône n'existait dans le projet avant la 1.0 ; aucune icône
  personnalisée n'a été ajoutée (l'application garde l'icône par défaut
  Windows).
- Profil de publication : `KoboLibrary/Properties/PublishProfiles/win-x64.pubxml`
  (`Release`, `win-x64`, `SelfContained=true`, `PublishSingleFile=false`,
  sans symboles de débogage).

## 2. Séquence de validation exécutée

| Étape | Commande | Résultat |
|---|---|---|
| 1 | `dotnet clean KoboLibrary.sln` | Réussi |
| 2 | `dotnet build KoboLibrary.sln -c Release` | **Réussi — 0 erreur, 0 avertissement** |
| 3 | `dotnet test KoboLibrary.Tests.csproj -c Release --no-build` | **323 tests réussis / 323**, 0 échec, 0 ignoré (~33 s) |
| 4 | `dotnet publish KoboLibrary/KoboLibrary.csproj -c Release -r win-x64 --self-contained true -p:PublishProfile=win-x64 -o artifacts/publish/KoboLibrary-1.0.0-win-x64` | **Réussi** |

Nouveaux tests 1.0 (`ReleaseReadinessTests`, 3) :

- `PremierDemarrageCreeLesDossiersEtLaBasePuisLaReouvertureConserveTout` :
  création des dossiers `KoboLibrary`/`Covers` et de `library.db` au premier
  démarrage, persistance des livres/notes/favoris/paramètres à la
  réouverture/mise à jour, `user_version=10`.
- `DonneesUtilisateurParDefautHorsDossierDePublication` : l'emplacement par
  défaut est `Documents\KoboLibrary`, jamais le dossier de l'application.
- `DetectionSansLiseuseRetourneUneListeVideSansException` : détection avec
  aucun lecteur → liste vide sans exception.

## 3. Publication autonome

- Dossier : **`artifacts\publish\KoboLibrary-1.0.0-win-x64`** (ignoré par
  Git car `artifacts/` est déjà dans `.gitignore`).
- **404 fichiers, 142,3 Mo** ; `KoboLibrary.exe` + runtime .NET 10 / WPF /
  `e_sqlite3.dll` — **aucun runtime .NET requis sur le PC cible**.
- `ProductVersion=1.0.0`, `FileVersion=1.0.0.0`, `Product=KoboLibrary`.
- Aucun `.pdb` ni fichier XML de documentation dans la publication.
- Contrôle des fichiers sensibles : aucune base `KoboReader.sqlite`, aucune
  sauvegarde `KoboBackups`, aucun `Samples/`, aucun EPUB de test, aucune base
  `library.db`, aucun fichier de données personnelles dans le dossier publié
  (seul `Microsoft.Data.Sqlite.dll` correspond au motif de nom, c'est la
  bibliothèque SQLite).
- Aucun fichier créé dans le dossier de publication après lancement de
  l'exécutable (`PUBLISH_DIFF=0`) : les données utilisateur restent dans
  `Documents\KoboLibrary`.

## 4. Lancement réel de l'exécutable publié

L'exécutable **`artifacts\publish\KoboLibrary-1.0.0-win-x64\KoboLibrary.exe`**
a été lancé directement (répertoire courant = dossier publié), piloté par UI
Automation.

### Avec la Kobo Clara BW connectée (lecture seule)

- Fenêtre principale : `LISEUSE KOBO CONNECTÉE`, `KOBOeReader (D:)`,
  `firmware 4.9.77 (build 4.46.23852) · série P365692007761 — lecture seule,
  transferts indisponibles.` ; `VERSION 1.0` visible ; bibliothèque locale
  chargée (17 livres, 6 auteurs, 3 séries, couvertures réelles).
- Bouton latéral renommé « 📱 Gestion de la liseuse Kobo… », infobulle
  contenant le message lecture seule.
- Fenêtre Kobo : bandeau visible et exact
  « **Synchronisation Kobo en lecture seule — les modifications et transferts
  vers la liseuse ne sont pas disponibles dans cette version.** »
- Diagnostic réel : `kobo-content-v176` (DbVersion 176), intégrité ok, journal
  wal ; 27 états de lecture ; **17 livres physiquement présents**, 10 références
  sans fichier local (10 non téléchargées), 0 fichier introuvable, 0
  indéterminé, 2 302 contenus techniques exclus ; 10 associés, 7 locaux seuls,
  7 présents seuls, 10 références seules ; 21 éléments de préparation.
- Onglet « Préparation transferts » : bouton
  **« ⇄ Exécuter les transferts vers la liseuse (indisponible) »** visible,
  `IsEnabled=False`, infobulle rappelant le message lecture seule, avec texte
  « Exécution désactivée dans cette version (lecture seule) : le plan ci-dessous
  sert uniquement à préparer et vérifier les écarts. ».
- Recherche locale testée dans l'exécutable publié (`psy` → 1 affiché sur 17).
- `KoboReader.sqlite` sur `D:` : **SHA-256 inchangé**
  (`ce951234d92948132e868d84872f582acd8fdfc3a4e025d9b81f9c9738e67fbd`).
  Observation déjà documentée : SQLite en lecture seule sur base WAL a
  rafraîchi les dates de modification des sidecars existants (`-wal` 0 o,
  `-shm` 32 768 o, tailles inchangées), aucun `-journal`, aucune écriture
  applicative, fichier principal inchangé.

### Sans Kobo connectée

- **Limite de la session de validation** : la Kobo Clara BW est restée
  branchée sur `D:` pendant toute la mission ; le débranchement physique n'a
  pas été effectué (aucune manipulation matérielle/USB). Le test « exécutable
  publié lancé sans liseuse » n'a donc **pas** été exécuté physiquement et
  n'est pas déclaré réussi.
- Le chemin sans périphérique est couvert par : le test automatisé
  `DetectionSansLiseuseRetourneUneListeVideSansException` (Release), le test
  existant `LiseuseDisparueInterromptProprement` (retrait en cours
  d'opération), et le code de `MainWindow.UpdateDeviceStatus` /
  `KoboSyncWindow` (branche « aucune liseuse détectée », opérations désactivées
  ou erreurs retournées en français). Le démarrage de l'exécutable publié
  charge par ailleurs toute la bibliothèque locale indépendamment de la
  liseuse.
- Le retrait physique de la liseuse en cours d'utilisation n'a pas été simulé
  sur la Kobo réelle ; l'interruption propre est couverte par les tests
  synthétiques et les `try/catch` des opérations UI.

## 5. Sécurité vérifiée

- `DeviceWritesAllowed` reste `false` (seule occurrence = champ
  `KoboSchemaAssessment` renseigné `false`).
- Aucune référence UI à `KoboReplacementWriter`, `KoboContentWriter`,
  `ReplaceMetadata`, `PushMetadata`, `OpenForWrite`, `IKoboReplacementWriter`.
- Aucun `Click` sur le bouton de transfert (désactivé en permanence).
- Sauvegardes existantes intactes (`KoboBackupService` non appelé ; SHA de
  `KoboReader-20261219-125016.sqlite` inchangé).
- Bibliothèque locale restaurée après le diagnostic publié : SHA initial
  `b023915a87f36697626af2809ac4c69523210e73fb730710ab16ea7c854f04ae`,
  aucun fichier de test résiduel.
- Aucun push Git.

## 6. Défauts corrigés pour la 1.0

- Message lecture seule exact et visible dans la fenêtre Kobo + infobulle ;
  bouton d'exécution des transferts visible mais désactivé avec explication ;
  bouton latéral renommé « Gestion de la liseuse Kobo… ».
- Version 1.0 cohérente (assembly, pied de page, User-Agent, README,
  documentation d'installation).
- Robustesse au démarrage : lecture du réglage de surveillance et démarrage du
  `FileSystemWatcher` protégés (un dossier réseau/illisible ne fait plus
  échouer le démarrage ou l'import) ; arrêt de surveillance protégé ;
  message de chargement de bibliothèque corrigé ; `UpdateDeviceStatus` couvre
  aussi `UnauthorizedAccessException`.
- Message trompeur de la recherche de métadonnées sur la série/tome corrigé
  (« rarement fournis, parfois par Google Books »).
- Métadonnées de publication (`Properties/PublishProfiles/win-x64.pubxml`) et
  documentation `docs/installation-windows.md`.
