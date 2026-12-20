# Classification du catalogue Kobo — livres physiques, références et contenus techniques

> **Mise à jour du 21 décembre 2026 — mission corrective 6/11.** Le compteur
> principal « livres physiques » provient désormais exclusivement du système
> de fichiers (`KoboCatalogReadResult.PhysicalBooks`), et non des entrées
> `ContentType=6` de la base. Voir `docs/kobo-rapport-diagnostic-6-11.md` et
> `docs/kobo-synchronisation.md` : les entrées orphelines/distantes ne sont
> plus comptées comme livres physiques ni utilisées comme candidats bloquants.
> Les règles de classification ci-dessous restent valables pour qualifier
> chaque entrée SQL.

**Date : 20 décembre 2026** — prolonge la mission de finalisation
(commit `7949bf1`). Aucun accès à `D:`/Kobo réelle, aucune écriture, aucun
changement de `KoboReader.sqlite`, `DeviceWritesAllowed` reste `false`, aucun
changement du writer de remplacement ni des sauvegardes.

## 1. Faits observés (copie locale `Samples/kobo/KoboReader.sqlite`)

Analyse d'une copie temporaire ouverte en lecture seule (SHA-256 inchangé
avant/après) :

- Table `content` : **101 colonnes** observées, dont `ContentID`,
  `ContentType`, `MimeType`, `BookID`, `ImageId`, `IsDownloaded`,
  `Accessibility`, `DateCreated`, `___FileSize`, `DownloadUrl`, `ContentURL`,
  `IsPurchaseable`, `IsSupported`, `WorkId`.
- Répartition par `ContentType` / `MimeType` :
  - `ContentType=9`, `application/xhtml+xml` : **1 190** entrées (chapitres) ;
  - `ContentType=899`, `application/x-kobo-epub+zip` : **1 112** entrées
    (ressources internes) ;
  - `ContentType=6`, `application/x-kobo-epub+zip` : **27** entrées de livres.
- Les **27** entrées `ContentType=6` se répartissent en :
  - **17** `ContentID` de la forme `file:///mnt/onboard/<Auteur>/<fichier>.kepub.epub`
    avec `IsDownloaded=true`, `IsEncrypted=true`, `___FileSize` > 0,
    `DateCreated` de téléchargement/sideload, `ImageId` dérivé du chemin ;
  - **10** `ContentID` de type identifiant UUID (ex.
    `009086ec-b3e4-4cdc-b430-0a74b82d82d9`), **sans chemin fichier**,
    `IsDownloaded=false`, `___FileSize=0`, `WorkId` renseigné, aucun `file://`.
- Les entrées techniques `9`/`899` ont toutes `BookID` pointant vers le
  `ContentID` `file:///...` d'un livre et `IsDownloaded=1` ; `Accessibility=-1`
  pour toutes les entrées, `DownloadUrl` observé à « false » (non exploité),
  `ContentURL` vide.
- `IsDownloaded` est stocké selon les lignes en texte `true`/`false` (livres)
  ou entier `1` (technique) : lecture tolérante booléenne.

**Interprétation prudente** : sur cette copie, l'absence de `file://` et
`IsDownloaded=false` concernent des entrées de catalogue non téléchargées (ou
retirées/archivées — la base seule ne permet pas de distinguer ces cas). Une
absence de `file://` n'est **jamais** interprétée comme une preuve de
disponibilité cloud ; `IsDownloaded=false` est utilisé uniquement comme preuve
explicite de « non téléchargé » dans la base. Les types `9` et `899` sont
observés comme chapitres/ressources internes, pointant vers un livre parent.

Sur la copie de test `Samples/kobo/` (qui ne contient pas les dossiers de
fichiers `Auteur/...` du volume), la classification de l'application donne :
0 livre physiquement présent, 10 références sans fichier local (toutes
`IsDownloaded=false` → contenu non téléchargé), 17 fichiers introuvables
(références `file://` réelles mais fichiers absents de cette copie), 2 302
contenus techniques exclus. Sur la liseuse réelle où les 17 fichiers
`.kepub.epub` existent sur le volume, ces 17 entrées sont classées « Présent
sur la liseuse » après vérification physique — ce point n'a pas été rejoué sur
`D:` dans cette mission.

## 2. Règles de classification retenues

Implémentation : `Services/Kobo/KoboCatalogClassification.cs`
(`KoboCatalogClassifier`, pur + sondage fichier) et
`Services/Kobo/KoboCatalogService.cs` (lecture seule).

| Situation | Statut | Vérification |
|---|---|---|
| `ContentType=6`, `ContentID` `file:///mnt/onboard/<chemin>` valide, fichier existant, lisible, non vide, extension `.epub`/`.kepub.epub`/`.kepub` | **Présent sur la liseuse** (`PresentOnDevice`) | existence + `FileStream` lecture partagée + taille > 0 + format |
| `ContentType=6`, référence `file:///mnt/onboard/<chemin>` valide mais fichier absent | **Fichier introuvable** (`FileMissing`) | `File.Exists` faux sur le volume |
| `ContentType=6`, sans `file://`, `IsDownloaded=false` explicite | **Contenu distant ou non téléchargé** (`RemoteOrNotDownloaded`) | colonne `IsDownloaded` uniquement ; cloud/archivé non distingué |
| `ContentType=6`, sans `file://`, `IsDownloaded` absent/`null`/`true` | **Référence sans fichier local** (`ReferenceWithoutLocalFile`) | aucun chemin inventé |
| `ContentType=6`, chemin invalide/traversée (`..`), montage non résolu (`/mnt/sd/`, autre `file://`), racine inconnue, cible = dossier, **extension inconnue**, fichier vide ou illisible | **Indéterminé** (`Unknown`) | détail explicite, aucun chemin deviné |
| `ContentType=9` | **Contenu technique** (`Technical`) | chapitre interne, exclu du catalogue utilisateur |
| `ContentType=899` | **Contenu technique** (`Technical`) | ressource interne, exclue du catalogue utilisateur |
| Autre `ContentType` non observé | **Indéterminé** (`Unknown`) dans la liste technique/interne | aucune signification inventée |
| `ContentID` vide | **Indéterminé** | — |

Précisions :

- Les chemins `file:///mnt/onboard/...` sont résolus sous la **racine du
  volume Kobo** (`KoboDeviceInfo.DrivePath`), avec décodage
  `Uri.UnescapeDataString`, séparateurs convertis pour Windows, refus des
  segments `.`/`..`, des caractères interdits Windows et de toute sortie de la
  racine. Une simple ligne SQLite n'est pas une preuve de présence : le fichier
  est réellement sondé.
- Seuls les formats `.epub` et `.kepub.epub`/`.kepub` sont reconnus comme
  livres physiques ; une extension inconnue (ex. `.bin`) laisse le statut
  **Indéterminé** (fichier présent mais format non reconnu).
- Les entrées sans chemin fichier conservent leurs métadonnées, progression,
  dates et annotations ; elles ne sont jamais comptées comme livres installés
  ni associées automatiquement à un EPUB local.
- Aucune entrée n'est supprimée ni modifiée dans la base Kobo.

## 3. Catalogue, interface et compteurs (mis à jour le 21/12/2026)

`KoboCatalogReadResult` expose :

- `PhysicalBooks` : fichiers `.epub`/`.kepub.epub`/`.kepub` réellement énumérés
  sur le volume hors `.kobo` — **source unique de `PhysicalCount`/`PresentCount`** ;
- `KoboDatabaseBooks` (`Books`) : entrées `ContentType=6` classées ;
- `MatchedBooks` : correspondances entrée de base ↔ fichier physique ;
- `OrphanedEntries` : entrées `file://` sans fichier physique ;
- `UnindexedFiles` : fichiers physiques sans entrée base (intégration Nickel non
  encore constatée) ;
- `RemoteBooks` : références sans chemin fichier (distantes/non téléchargées) ;
- `Technical` : entrées non-livres (`ContentType=9`, `899`, autres types),
  exclues du catalogue utilisateur.

Dans `KoboSyncWindow` → onglet **Catalogue liseuse** :

- compteur principal « LIVRES PHYSIQUEMENT PRÉSENTS SUR LA LISEUSE » =
  `PhysicalCount` (fichiers réels, jamais le COUNT SQL) ;
- lignes séparées : indexés dans la base Kobo (reconnus Nickel), non indexés
  (intégration Nickel non encore constatée), entrées orphelines sans fichier
  physique, références distantes/sans chemin, contenus techniques exclus ;
- filtres par source : Fichiers physiques (tous), Indexés dans la base Kobo
  (reconnus Nickel), Fichiers non indexés (intégration Nickel non constatée),
  Entrées sans fichier physique (orphelines), Références distantes / sans
  fichier local, Contenus techniques (exclus) ;
- onglet **Diagnostic** : rapport texte comparant les trois sources et
  exportable en `.txt`.

## 4. Comparaison et préparation des transferts

`KoboLibraryComparisonService` :

- `Matched` : liens connus vers un livre **physiquement présent** uniquement ;
- `MatchedNonPhysical` : liens connus vers une entrée non physique (référence,
  fichier introuvable, indéterminé) — jamais comptés comme EPUB installés ;
- `LocalOnly` : ouvrages locaux sans entrée liée dans le catalogue actuel ;
- `DeviceOnly` : livres physiquement présents non associés ;
- `ReferenceOnly` : références sans fichier local non liées ;
- `UncertainDevice` : fichiers introuvables / indéterminés non liés ;
- `Suggestions` : **uniquement** calculées sur les livres physiquement
  présents — une entrée sans fichier local, un fichier introuvable ou un
  indéterminé ne génère ni auto-lien ni suggestion.

`KoboReadingDataImporter` : les états de lecture, annotations et mots de
**toutes** les entrées sont importés (progression/métadonnées conservées,
y compris pour les références sans fichier local), mais l'auto-lien
`KoboBookMatcher` n'est calculé que sur les entrées `PresentOnDevice`.
`KoboSyncService.LinkBookManually` refuse désormais une entrée non physique
(message explicite « pas un livre physiquement présent »).

`KoboTransferPlanner` (lecture seule) :

- un livre local lié à une entrée non physique produit un élément
  `KindNonPhysicalLink` (aucune action) ;
- avant de proposer un transfert (`KindLocalAbsent`), le plan cherche une
  correspondance existante (fiable ou suggestion) sur les livres physiquement
  présents (`KindExistingCandidate`) puis sur les entrées non physiques
  (`KindReferenceCandidate`, référence sans fichier local ou fichier
  introuvable) : le transfert est alors **suspendu** et l'incertitude
  présentée, sans association automatique ;
- le score 40 de `KoboBookMatcher` (« ISBN différents — édition différente »)
  est explicitement **ignoré** comme correspondance (`KoboSimilarity`) : deux
  ISBN distincts ne bloquent pas un transfert ; un rapprochement prudent
  titre proche (préfixe au mot près = score 70 prioritaire, inclusion au mot
  près = score 60) + auteur compatible est utilisé pour détecter les titres
  locaux abrégés face aux titres complets Kobo (ex. « Le Pumpkin Spice Café »
  vs « Le Pumpkin Spice Café: … ») et éviter les doublons ; les suggestions
  fusionnées import + comparaison sont affichées avec bouton « Associer… »
  (confirmation explicite, écriture locale uniquement) ;
- un même livre local n'apparaît qu'une fois et une entrée candidate n'est pas
  répétée dans les listes « liseuse seule » (prévention des doublons) ;
- les références non liées et entrées incertaines sont listées séparément
  (`KindDeviceReference`, `KindDeviceUncertain`) et jamais présentées comme
  installées ;
- **aucune écriture réelle, aucune suppression automatique, aucun transfert
  exécuté**.

## 5. Tests ajoutés (12)

Fichier `KoboLibrary.Tests/KoboCatalogClassificationTests.cs` :

1. `FileOnboardEpubEtKepubExistants_SontPhysiquementPresents` (EPUB + Kepub) ;
2. `FileOnboardSansFichier_EstFichierIntrouvable` ;
3. `EntreeSansCheminFichier_EstReferenceSansFichierLocalSansCheminInvente`
   (IsDownloaded null/true → référence ; false → non téléchargé établi) ;
4. `ExtensionInconnue_FichierPresentMaisStatutIndetermine` ;
5. `CheminsInvalidesOuMontageNonResolu_StatutIndetermine` (traversée,
   caractères invalides, `/mnt/sd/`, autre montage, racine absente) ;
6. `FichierVideOuDossier_StatutIndetermine` ;
7. `TypesDeContenu_ChapitreRessourceTechniqueEtInconnu` (9, 899, 42) ;
8. `CatalogueClasseTousLesTypesEtNeCompteQueLesLivresPhysiques` (intégration
   SQLite synthétique : 6 livres/références, 2 présents, 2 références non
   physiques, 1 manquant, 1 indéterminé, 3 contenus techniques, SHA inchangé) ;
9. `ReferenceSansFichierLocalNestPasAssocieeAutomatiquementEtProgressionConservee`
   (aucun auto-lien, état de lecture conservé, plan sans transfert, association
   manuelle refusée) ;
10. `ComparaisonSeparePhysiqueReferenceEtIncertainSansSuggererLesReferences` ;
11. `PlanTransfertSuspendLeTransfertSiUnLivrePhysiqueCorrespondDeja`
    (anti-doublon, un seul élément par livre local) ;
12. `PlanTransfertSuspendSiUnFichierReferenceEstIntrouvable`.

Validation réelle du 20/12/2026 sur la Clara BW : voir
`docs/kobo-validation-fonctionnelle-reelle.md` (17 livres physiquement
présents sur 27 entrées `ContentType=6`, 10 références non téléchargées,
0 fichier introuvable, 0 indéterminé, 2 302 contenus techniques ; corrections
du rapprochement `KoboSimilarity`, des ComboBox/TabItem et de l'ISBN à
l'import ; 311 tests verts). Tests supplémentaires associés :
`PlanTransfertIgnoreEditionDifferenteSansCorrespondanceReelle`,
`ComparaisonEtPlanDetectentUnTitreProcheSansAssociationAutomatique`,
`RapprochementTitreProchePrefereLePrefixeAUneSimpleInclusion`.

Tests existants adaptés : `KoboDatabaseBuilder` (colonnes `BookID`,
`DateCreated`, `IsDownloaded`, `Accessibility` ; création automatique des
fichiers factices `file:///mnt/onboard/...` sauf `createLocalFile:false` ;
`AddTechnicalEntry`), `KoboSyncTests.LienKoboConnuJamaisRelieConflitEnregistre`
(livre physiquement présent), `KoboCatalogTests.AssociationManuelle...` (livre
physiquement présent).

## 6. Résultats exacts

| Commande | Résultat |
|---|---|
| `dotnet build KoboLibrary.sln` | **Réussi — 0 erreur, 0 avertissement** |
| `dotnet test KoboLibrary.Tests.csproj --no-build` | **307 tests réussis / 307**, 0 échec, 0 ignoré (~32 s) |

## 7. Ambiguïtés et limites restantes

- **Cloud vs archivé vs supprimé de la mémoire** : pour une entrée sans fichier
  local, `IsDownloaded=false` établit « non téléchargé dans la base » mais ne
  permet pas de distinguer un achat jamais téléchargé, un livre archivé ou une
  entrée retirée de la mémoire. Le statut affiché reste « Contenu distant ou
  non téléchargé » avec ce détail ; aucune conclusion cloud n'est tirée de la
  seule absence de `file://`.
- **Sémantique firmware de `IsDownloaded`** : corrélation observée sur cette
  copie (17 `file://...` à `true`, 10 UUID à `false`), non documentée par Kobo ;
  si une future base utilisait d'autres valeurs, la lecture booléenne tolérante
  renvoie `null` (→ « Référence sans fichier local », pas « non téléchargé »).
- **Copie `Samples/kobo/` sans les fichiers du volume** : les 17 références
  `file://` y sont logiquement « Fichier introuvable » ; la présence physique
  réelle sur la Clara BW n'a pas été vérifiée dans cette mission (aucun accès
  `D:`). Sur la liseuse, la classification interroge réellement le volume.
- **Formats** : seuls `.epub` et `.kepub.epub`/`.kepub` sont reconnus ; PDF ou
  autre format lisible par Kobo reste « Indéterminé » (non compté livre).
  Une extension inconnue n'est jamais comptée comme livre installé.
- **Carte SD externe** (`file:///mnt/sd/...`) non résolue par l'application
  (un seul volume Kobo géré) → statut Indéterminé, pas « manquant ».
- **Noms Linux non représentables sous Windows** (caractères `:*?"<>|`) → statut
  Indéterminé plutôt qu'un chemin transformé silencieusement.
- **Fenêtre de course** : le fichier peut être supprimé/ajouté entre la
  classification et l'affichage ; chaque rafraîchissement (diagnostic) refait
  la vérification, aucune donnée n'est mise en cache.
- **`ContentType` autres que 6/9/899** : non observés, classés Indéterminés dans
  la liste technique/interne, sans interprétation inventée.
