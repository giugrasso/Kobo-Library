# Rapport de diagnostic — incohérence 6 livres Nickel / 11 livres KoboLibrary

**Date : 21 décembre 2026.** Mission corrective prioritaire sur la Kobo Clara BW
réelle `P365692007761` (volume `D:` / `KOBOeReader` / FAT32 / firmware `4.9.77`
build `4.46.23852` / base `DbVersion 176`).

**Sécurité :** toutes les lectures de la base réelle ont été faites sur des
copies (instantané `KoboReader.sqlite` SHA-256
`cf05e21eb8fd0d76349c6a13d9c2ce45605124a4e76955c5e9be953eb9813adb`, identique
à la base sur `D:` avant et après) ; aucune écriture dans `KoboReader.sqlite`,
aucun déplacement ni suppression de fichier sur la liseuse,
`DeviceWritesAllowed=false`, aucun appel à `KoboReplacementWriter`,
`KoboContentWriter` ou `OpenForWrite`. La bibliothèque locale de l'utilisateur
n'a pas été modifiée par la validation (copie temporaire de `library.db`).

## 1. Fichiers physiques réels (système de fichiers)

Énumération réelle de `D:` hors dossier système `.kobo` (les 23 fichiers
`D:\.kobo\eLabel\*.epub` sont système et ne sont jamais comptés) :

| # | Fichier | Taille | SHA-256 binaire | État base Kobo |
|---|---|---:|---|---|
| 1 | `D:\KoboLibrary\Laurie Gilmore\Dream Harbor\La boulangerie du pain d'épices\La boulangerie du pain d'épices.epub` | 321 509 o | `82f5db967c304dfa50a66f4608bd40bf4f61fe827a5b0c985699694a3edd8677` | non indexé |
| 2 | `D:\KoboLibrary\Laurie Gilmore\Dream Harbor\La Ferme des sapins de Noël\La Ferme des sapins de Noël.epub` | 929 873 o | `af07597e1964a3e41c096cc917e07a8a016e0967e50b33a0734af7c8bfc6d3ae` | non indexé |
| 3 | `D:\KoboLibrary\Laurie Gilmore\Dream Harbor\La librairie du cinnamon roll\La librairie du cinnamon roll.epub` | 491 601 o | `da31fc4e1d3a8d79ce34119b8cd432a61f9a9580a2b0fc8f17a18841b1f08671` | non indexé |
| 4 | `D:\KoboLibrary\Laurie Gilmore\Dream Harbor\La maison des pancakes aux fraises\La maison des pancakes aux fraises.epub` | 471 750 o | `b1d50c5ebd666c4ac0b1b108a67ea1dae507b4743967d18685db61e82e5c991f` | non indexé |
| 5 | `D:\KoboLibrary\Laurie Gilmore\Dream Harbor\Le Pumpkin Spice Café\Le Pumpkin Spice Café.epub` | 1 867 750 o | `34f2bdacd8d76c140ddd2889ede42d5f0b0bff4a5fe07eaaab788a93e7f76134` | non indexé |
| 6 | `D:\KoboLibrary\Sue Watson\Premier Rencard\Premier Rencard.epub` | 458 879 o | `207bf5c5e768275508719d96ab57bcd2734a91fe9681acf6f7b5587b3f65ec7f` | non indexé |

Total : **6 fichiers EPUB réels**, tous lisibles, tous avec empreinte EPUB
(binaire + structurelle complète + secondaire + textuelle) calculée.

## 2. Base Kobo (`content`, `ContentType=6`)

- `ContentType=6` : **27 entrées**, toutes sans fichier physique correspondant
  sur le volume :
  - **10 références distantes** (UUID, sans chemin fichier, `IsDownloaded=false`,
    ISBN renseigné) : *Celle qui sait*, *Le jour où Rose a disparu*,
    *In the Dead of Winter*, *Angle mort*, *La Veuve*, *Bons baisers de
    Londres*, *How Not to Hurt*, *Changer l'eau des fleurs*, *L'Arbre de Rose*,
    *Patience*.
  - **17 entrées `file:///mnt/onboard/...` orphelines/obsolètes**
    (`IsDownloaded=true` mais fichier ABSENT du volume) : anciens chemins
    `.kepub.epub` sous `Gilmore, Laurie\`, `McFadden, Freida\`, `Brown, Dan\`,
    `Reed, Azra\`, `Jewell, Lisa & ...\`, `Watson, Sue & ...\`,
    `McFadden, Freida & ...\`.
- `ContentType=9` : 1 190 chapitres ; `ContentType=899` : 1 112 ressources
  internes → **2 302 contenus techniques exclus** du comptage des livres.
- Croisement base ↔ fichiers : **0 entrée indexée** (0 correspondance), **17
  orphelines**, **10 distantes**, **6 fichiers physiques non indexés**.
- Les six fichiers physiques portent exactement les mêmes SHA-256 que six
  livres de la bibliothèque locale et correspondent aux anciens livres
  Gilmore/Premier Rencard, mais ils ont été copiés sous
  `D:\KoboLibrary\<Auteur>\...` et n'ont pas (encore) de ligne `content`.

## 3. Cause exacte de l'écart 6 / 11

1. **Le comptage « livres sur la liseuse » était dérivé de SQLite**, pas du
   système de fichiers : `KoboCatalogService` ne voyait que les entrées
   `ContentType=6` dont le `ContentID` pointait vers un fichier existant. Les
   6 fichiers réellement copiés sous `D:\KoboLibrary\...` n'étant pas indexés
   dans `content`, l'ancien catalogue annonçait **0 livre présent** (ou
   mélangeait les 27 entrées SQL : 10 références + 17 fichiers introuvables).
2. **Le rapprochement utilisait les entrées SQL sans fichier comme candidats** :
   `KoboPlacement.Build` constituait les empreintes uniquement sur les entrées
   `PresentOnDevice` (0 ici), mais `FindMetadataCandidates` interrogeait
   `allDeviceBooks` = **toutes** les entrées `ContentType=6`, y compris les
   17 orphelines et les 10 références distantes. Les 11 livres locaux liés par
   `kobo_content_id` à ces anciennes entrées (ou dont les métadonnées
   correspondaient à ces références) recevaient donc un « candidat
   métadonnées/lien » sans empreinte de contenu et étaient classés
   **`Ambiguous`** — non copiables et présentés comme à résoudre manuellement.
3. **Deux sources mélangées** : les 6 fichiers présents (déjà copiés, même
   contenu binaire que leurs livres locaux) et les 11 livres rattachés à des
   références SQL obsolètes formaient un total incohérent (6 visibles dans
   Nickel / 11 classés ou détectés par l'application). Les références SQL sans
   fichier physique ne doivent jamais être comptées comme livres ni servir de
   candidats bloquants.

## 4. Correctif appliqué

- **Catalogue physique énuméré depuis le volume** (`KoboCatalogService`) :
  fichiers `.epub`/`.kepub.epub`/`.kepub` réels hors `.kobo` (et dossiers
  système), avec chemin, nom, extension, taille, SHA-256 binaire et empreintes
  EPUB. `PhysicalBooks` est l'unique source de `PhysicalCount`/`PresentCount`.
- **Séparation explicite** dans `KoboCatalogReadResult` : `PhysicalBooks`,
  `KoboDatabaseBooks` (= `Books`), `MatchedBooks`, `OrphanedEntries`,
  `UnindexedFiles`, `RemoteBooks` ; un même fichier physique n'est jamais
  compté deux fois, même si plusieurs lignes SQL pointent vers lui.
- **Rapport de diagnostic** (`KoboCatalogDiagnostic.BuildReport`, onglet
  « Diagnostic » + export `.txt`) comparant les trois sources : fichiers
  physiques réels, entrées `content`, reconnaissance Nickel (indexé/non
  indexé), doublons de base, orphelines, distantes.
- **Rapprochement (`KoboPlacement.Build`) limité aux seuls fichiers physiques
  réels** : SHA-256 binaire → structurel complet → textuel → structurel
  secondaire → ISBN identique + auteur compatible → titre normalisé/proche +
  auteur compatible. Plusieurs meilleurs candidats crédibles = `Ambiguous` ;
  un candidat crédible unique = `ProbableMatch` (jamais assimilé à une présence
  physique, jamais copié) ; aucun candidat = `NewToSend`.
- **Les références SQL orphelines ou distantes ne sont plus des candidats et ne
  bloquent plus aucun envoi.** Un envoi en échec ou ambigu ne bloque pas les
  autres nouveaux livres.
- **Cycle de copie fiabilisé** (`KoboFileSyncService`, `KoboSyncService`) :
  copie `.part-…` → vérification taille + SHA-256 du temporaire → `File.Move`
  sans écrasement → **relecture indépendante du fichier final** (taille +
  SHA-256). Statut explicite : « Copié sur la liseuse — intégration Nickel non
  encore constatée » ; jamais « intégré Nickel ». Journal local enrichi
  (`KoboHistory`, mode `envoi-fichiers`) avec SHA-256, taille et état. Après
  copie, un diagnostic lecture seule actualise le catalogue : les fichiers
  copiés apparaissent dans `UnindexedFiles` jusqu'à ce que Nickel les indexe.
- **Interface simplifiée** (`KoboSyncWindow`) :
  - synthèse claire : livres locaux, livres physiquement présents sur la Kobo,
    indexés base/Nickel, non indexés, nouveaux à envoyer, déjà présents
    (binaire/contenu identique), probablement identiques, conflits, ambigus,
    impossibles ;
  - onglet Catalogue centré sur les fichiers physiques et filtres par source
    (physiques, indexés base, non indexés, orphelines, distantes, techniques) ;
  - nouvel onglet « Diagnostic » avec rapport texte et enregistrement sur PC ;
  - référence obsolètes/distantes signalées comme non bloquantes.

## 5. Validation sur les données réelles (lecture seule)

Opération contrôlée unique exécutée sans écrire sur `D:` ni dans la
bibliothèque réelle : lecture de l'instantané de `KoboReader.sqlite`
(SHA `cf05e21e…813adb`), énumération réelle des fichiers de `D:`, lecture de
la copie de `library.db` (SHA `2319527e…4a6d0`, 17 livres, 17 fichiers locaux
existants), calcul des empreintes sur les fichiers locaux/copies.

- **Catalogue** : `physique=6`, `baseCT6=27`, `matches=0`, `nonIndexés=6`,
  `orphelines=17`, `distantes=10`, `techniques=2302` → **6 livres physiques
  affichés, jamais 11 ni 27**.
- **Plan de synchronisation des 17 livres locaux** :
  - `dejaBinaire=6` (les six fichiers déjà présents, SHA identiques) ;
  - `nouveaux=11` (tous exécutables, aucun bloqué par les 17 orphelines ni les
    10 références distantes) ;
  - `ambigus=0`, `probables=0`, `conflits=0`, `impossibles=0`.
- **Intégrité de la liseuse** : SHA-256 de `D:\.kobo\KoboReader.sqlite`
  inchangé (`cf05e21eb8fd0d76349c6a13d9c2ce45605124a4e76955c5e9be953eb9813adb`),
  taille 4 531 200 o, mtime inchangé, aucun sidecar `-wal`/`-shm`/`-journal`
  créé.
- Aucune copie, aucun déplacement, aucune suppression n'a été effectué sur `D:`
  pendant cette validation (seule la lecture/énumération a eu lieu).

## 6. Tests automatisés

- Nouveaux tests `KoboPhysicalCatalogTests` (5) :
  1. 6 fichiers physiques + 11 entrées SQL (8 orphelines dont 2 doublons de
     chemin, 3 distantes) → 6 physiques, 0 match, 6 non indexés, 8 orphelines,
     3 distantes ; `.kobo/eLabel` exclu ; rapport de diagnostic complet ;
     après indexation Nickel simulée → 6 matchés, 0 non indexé ; base non
     modifiée par la lecture.
  2. Doublons de base vers le même fichier → 1 seul livre physique, 2 entrées
     matchées, avertissement doublon, pas d'ambiguïté de rapprochement.
  3. Scénario complet 6 physiques / 11 entrées SQL / 17 livres locaux :
     6 déjà présents + 11 nouveaux exécutables, copie vérifiée SHA/taille,
     journal « intégration Nickel non encore constatée », relecture après
     reconnexion 11 physiques non indexés, deuxième synchronisation = 0 copie,
     aucun doublon, aucune écriture SQLite.
  4. ISBN+auteur et titre normalisé+auteur uniques → `ProbableMatch` non
     exécuté ; deux candidats crédibles → `Ambiguous` ; un nouveau livre reste
     envoyé malgré ambigus/probables ; aucune correspondance probable copiée.
  5. Copie vérifiée distinguée de la reconnaissance Nickel (non indexé après
     copie, matché seulement après entrée `ContentType=6`).
- Tests existants adaptés : métadonnées fortes uniques = `ProbableMatch`
  (au lieu d'`Ambiguous`), message d'échec de copie explicite.
- Suite complète : **338 tests réussis / 338** (0 échec, 0 ignoré).

## 7. Build, publication et lancement de l'exécutable publié

- `dotnet build KoboLibrary.sln -c Release` : **0 erreur, 0 avertissement**.
- `dotnet test ... -c Release` : **338/338 tests réussis**, 0 échec, 0 ignoré.
- Publication autonome `win-x64` :
  `artifacts\publish\KoboLibrary-1.0.0-win-x64` — 404 fichiers, 142,4 Mo,
  0 PDB.
- Exécutable publié `KoboLibrary.exe` lancé réellement (fenêtre « KoboLibrary »
  ouverte, fermeture propre code de sortie 0) : aucun fichier créé dans le
  dossier publié (404 avant/après), SHA-256 de `library.db` inchangé
  (`2319527e15f950dde709e089cf33b632206504ff19dd29071bb0ec7bc1f4a6d0`),
  SHA-256 de `D:\.kobo\KoboReader.sqlite` inchangé, aucun sidecar créé. Le
  diagnostic réel ci-dessus a été exécuté sur les mêmes données via une copie
  de la base (pour ne jamais ouvrir SQLite directement sur `D:` ni créer de
  sidecar) et l'énumération réelle des fichiers de `D:`.

## 8. Limites et garanties maintenues

- `DeviceWritesAllowed=false` ; aucune écriture dans `KoboReader.sqlite` ;
  Nickel reste seul à intégrer les nouveaux fichiers lors de son scan USB.
- Les livres existants ne sont jamais déplacés, réécrits ou supprimés.
- Une correspondance probable (métadonnées, empreinte textuelle ou secondaire)
  n'est jamais traitée comme une présence physique et n'est jamais copiée.
- La reconnaissance « intégré Nickel » n'est constatée qu'après une nouvelle
  lecture indépendante du volume (entrée `ContentType=6` pointant vers le
  fichier physique) ; une copie vérifiée reste affichée « intégration Nickel
  non encore constatée » tant que ce constat n'a pas eu lieu.
