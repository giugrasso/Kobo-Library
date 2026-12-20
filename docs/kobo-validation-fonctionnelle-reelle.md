# Validation fonctionnelle réelle de KoboLibrary (Kobo Clara BW)

**Date : 20 décembre 2026** — base de référence : commits `7a8f184`
(classification du catalogue) et `7949bf1` (finalisation). Validation réalisée
avec la **Kobo Clara BW réelle branchée**, en lecture seule, sans transfert,
sans remplacement de base et sans écriture applicative sur `D:`.

> **Distinction des preuves** : ce rapport sépare explicitement
> (1) les **tests automatisés** (`dotnet test`), (2) les **contrôles
> physiques** (sondage réel des fichiers sur `D:` et SHA-256 de la base) et
> (3) les **observations visuelles/UI** (application WPF lancée réellement et
> pilotée par UI Automation, captures d'écran).

---

## 1. Périphérique détecté et contrôles de sécurité

### Périphérique (identifié par série et volume, pas seulement par lettre)

| Élément | Valeur observée | Attendu | Conforme |
|---|---|---|---|
| Volume | `D:\` — `KOBOeReader` — FAT32 — amovible prêt | `D:` / `KOBOeReader` / FAT32 | Oui |
| Fichier `.kobo\version` | `P365692007761,4.9.77,4.46.23852,4.9.77,4.9.77,00000000-…-0395` | Série `P365692007761`, firmware `4.9.77`, build `4.46.23852` | Oui |
| Base `.kobo\KoboReader.sqlite` | 3 833 856 octets, SHA-256 `ce951234d92948132e868d84872f582acd8fdfc3a4e025d9b81f9c9738e67fbd` | — | — |
| Schéma | `DbVersion=176`, famille `kobo-content-v176`, `journal_mode=wal`, `integrity_check=ok` | — | — |
| Sidecars avant mission | `-wal` 0 o (mtime 19:17:16Z), `-shm` 32 768 o (mtime 19:30:40Z), `-journal` absent | — | — |

L'identification correspondait aux attentes avant toute opération ; toutes
les lectures suivantes ont utilisé cette identité.

### Contrôles de sécurité effectués avant et pendant la mission

- `DeviceWritesAllowed` reste `false` (seule occurrence de code = champ de
  `KoboSchemaAssessment`, renseigné `false` par `KoboSchemaAdapter`) ;
  aucune écriture sur la liseuse n'est possible depuis l'UI.
- Aucun chemin applicatif d'écriture sur la Kobo : recherche vérifiée
  (`KoboReplacementWriter`, `ReplaceMetadata`, `IKoboReplacementWriter`,
  `OpenForWrite`, `PushMetadata`) → **aucune référence** dans les fichiers
  d'interface (`*.xaml`, `*.xaml.cs`).
- Services de lecture/diagnostic utilisés : `OpenReadOnly` /
  `KoboBackupService` non appelé, aucun `UPDATE`/`INSERT`/`DELETE`/`DROP`/
  `ALTER` dans `KoboCatalogService`, `KoboSyncService` (hors écriture locale
  de la bibliothèque), `KoboReadingDataImporter` (écritures locales
  uniquement).
- Writer de remplacement : **jamais appelé** ; mécanisme inchangé.
- Sauvegardes existantes : aucun fichier modifié/supprimé ; SHA-256 de
  `KoboReader-20261219-125016.sqlite` toujours
  `e45cbc19…ca80` ; les 3 sauvegardes et leurs manifestes/artefacts sont
  présents avec leurs tailles et dates d'origine.
- `KoboReader.sqlite` sur `D:` : **SHA-256 strictement identique avant/après
  toute la mission** (`ce951234…67fbd`). Aucun `-journal` créé, `-wal` 0 o
  inchangé.
- **Observation honnête sur les sidecars** : `-shm` (32 768 o, taille
  inchangée) a vu sa date de modification rafraîchie par SQLite lors des
  ouvertures `Mode=ReadOnly` (19:30:40Z → 19:49:02Z → 20:20:56Z). Il s'agit
  du fichier d'index WAL existant, pas du fichier principal ; aucune écriture
  applicative ni SQL `INSERT/UPDATE/DELETE` n'a lieu sur `D:`. Cette limite de
  la lecture SQLite d'une base WAL en lecture seule est consignée ci-dessous
  (§8) et ne prouve pas la fermeture de Nickel.

---

## 2. Validation du catalogue physique (contrôles physiques)

Méthode : copie de la base et de ses sidecars dans un dossier temporaire sur
`C:` (aucune ouverture SQLite sur `D:`), puis `KoboDatabaseInspector` +
`KoboCatalogClassifier` avec la racine de volume `D:` : chaque entrée
`ContentType=6` a été résolue sous `D:\` et **le fichier réel a été sondé**
(existence, type, taille, ouverture en lecture partagée, extension).

### Tableau récapitulatif (base réelle du 20/12/2026)

| Catégorie | Nombre |
|---|---:|
| Livres physiquement présents (fichier local confirmé) | **17** |
| Références sans fichier local (total) | **10** |
| — dont contenus non téléchargés établis (`IsDownloaded=false`) | **10** |
| — dont références sans état de téléchargement | **0** |
| Fichiers introuvables (référence `file://` valide, fichier absent) | **0** |
| Indéterminés | **0** |
| Contenus techniques exclus (chapitres `ContentType=9` : 1 190 ; ressources `ContentType=899` : 1 112) | **2 302** |
| Total entrées `ContentType=6` | **27** |

### Comparaison avec la copie de référence (`Samples/kobo/KoboReader.sqlite`)

- La copie de référence contenait déjà **27 entrées `ContentType=6`** :
  17 `ContentID` `file:///mnt/onboard/...` (`IsDownloaded=true`) et 10 UUID
  sans chemin (`IsDownloaded=false`).
- La base réelle a **les mêmes 27 entrées** (17 + 10), mais la vérification
  physique confirme que **les 17 fichiers existent réellement sur `D:`**.
- Sur la copie `Samples/kobo/` (dépourvue des dossiers `Auteur/...`), les 17
  références `file://` étaient logiquement classées « Fichier introuvable » ;
  ce n'était pas l'état réel de la liseuse. **Aucune supposition n'a été
  faite** : les 17 fichiers ont été vérifiés un par un.

### Détail des 17 livres physiquement confirmés

Tous sont des fichiers `.kepub.epub` (format reconnu **Kepub**), lisibles
(`FileStream` lecture partagée), non vides, `IsDownloaded=true` :

| Titre (base Kobo) | Taille vérifiée (octets) | Progression |
|---|---:|---:|
| L'intruse | 368 998 | 0 % |
| La boulangerie du pain d'épices: … | 559 913 | 0 % (dernière lecture 2026-12-18T18:56:43Z, 178 s) |
| La femme de ménage voit tout | 448 195 | 0 % |
| La Ferme des sapins de Noël: … | 643 177 | 0 % |
| La librairie du cinnamon roll: … | 551 717 | 0 % |
| La locataire | 375 928 | 0 % |
| La maison des pancakes aux fraises: … | 523 463 | 0 % |
| La prof | 1 879 187 | 0 % |
| La psy | 317 430 | 100 % (dernière lecture 2026-12-18T16:56:32.154) |
| Le boyfriend | 516 321 | 0 % |
| Le dîner | 258 459 | 0 % |
| Le Pumpkin Spice Café: … | 1 426 654 | 37 % (dernière lecture 2026-12-20T18:16:32Z, 11 843 s) |
| Le secret des secrets | 1 170 472 | 0 % |
| Mariposa Tome 1 | 1 767 638 | 0 % |
| Mariposa Tome 2 | 868 544 | 0 % |
| Ne le laissez pas entrer | 477 072 | 0 % |
| Premier rencard: … | 532 756 | 0 % |

Chemins résolus correctement depuis `file:///mnt/onboard/<Auteur>/<fichier>.kepub.epub`
vers `D:\<Auteur>\<fichier>.kepub.epub` (accents, apostrophes, `&`, `#`,
virgules et espaces préservés).

### 10 entrées sans fichier local

Toutes sont des `ContentID` UUID (ex. `009086ec-b3e4-4cdc-b430-0a74b82d82d9`)
avec `IsDownloaded=false`, `MimeType=application/x-kobo-epub+zip`, aucun
`file://` : « Angle mort », « Bons baisers de Londres », « Celle qui sait »,
« Changer l'eau des fleurs », « How Not to Hurt », « In the Dead of Winter »,
« L'Arbre de Rose », « La Veuve », « Le jour où Rose a disparu », « Patience ».
Elles sont classées **« Contenu distant ou non téléchargé »** (non
téléchargement établi par `IsDownloaded=false` ; cloud/archivé/supprimé non
distingué), ne sont **pas** comptées comme livres installés et ne déclenchent
aucun transfert automatique. Leurs états de lecture et métadonnées sont
conservés (27 états importés au total, dont ces 10 entrées).

### Contenus techniques

2 302 entrées non-livres exclues du catalogue utilisateur : 1 190 chapitres
(`ContentType=9`, `application/xhtml+xml`) et 1 112 ressources internes
(`ContentType=899`, `application/x-kobo-epub+zip`), toutes rattachées par
`BookID` à un livre parent `file:///...`.

---

## 3. Validation de l'interface (observations visuelles / UI Automation)

L'application WPF `KoboLibrary.exe` a été **lancée réellement** (deux
sessions de validation, fermeture propre entre les deux) et pilotée par UI
Automation avec captures d'écran.

### Fenêtre principale

- Barre latérale : « LISEUSE KOBO CONNECTÉE », `KOBOeReader (D:)`,
  `firmware 4.9.77 (build 4.46.23852) · série P365692007761 — synchronisation
  lecture seule.` → **détection et identification visibles et conformes**.
- Bibliothèque locale chargée : 17 livres, 6 auteurs, 3 séries, 0 favori
  (état initial restauré) ; couvertures réelles affichées dans la grille.
- Recherche, tri, regroupement, favoris, menu contextuel et fiche ouvrage
  opérationnels (détail §4).

### Fenêtre « Gestion de la liseuse Kobo »

- Onglet **Vue d'ensemble** après « Diagnostic + import » :
  - Schéma `kobo-content-v176` (DbVersion 176), intégrité ok, journal wal ;
  - 27 états de lecture, 0 annotation, 0 mot importés ;
  - Liens automatiques (livres physiquement présents uniquement) : **10**
    (puis 11 après association manuelle), suggestions : **7** (puis 6) ;
  - Catalogue : **17 livres physiquement présents · 10 références sans
    fichier local (10 non téléchargées) · 0 fichier introuvable · 0
    indéterminé · 2 302 contenus techniques exclus** ;
  - Comparaison : associés 10 (puis 11), liens non physiques 0, locaux seuls
    7 (puis 6), présents seuls 7 (puis 6), références seules 10, incertains 0 ;
  - Préparation des transferts : **21 éléments** (lecture seule, aucune
    exécution) ;
  - Avertissement de cohérence ReadStatus 1 / progression 0 % sur « La
    boulangerie du pain d'épices… » affiché, sans correction automatique ;
  - Mention visible : « Écritures sur la liseuse : refusées (phase lecture
    seule, DeviceWritesAllowed = false) ».
- Identification du périphérique affichée dans la page : volume
  `KOBOeReader (D:) · FAT32`, série `P365692007761`, firmware
  `4.9.77 (build 4.46.23852)`, base `D:\.kobo\KoboReader.sqlite`, et encart
  « LIMITE DE SÉCURITÉ » rappelant que l'absence de sidecars/PID/verrou ne
  prouve pas la fermeture de Nickel.
- Onglet **Catalogue liseuse** :
  - compteur principal **« LIVRES SUR LA LISEUSE : 17 (fichier local
    confirmé) »** ; compteurs séparés « RÉFÉRENCES SANS FICHIER LOCAL : 10
    (dont 10 indiquée(s) non téléchargée(s)) », « FICHIERS INTROUVABLES : 0 »,
    « INDÉTERMINÉS : 0 », « CONTENUS TECHNIQUES EXCLUS : 2302 » ;
  - statuts individuels visibles avec badge et détail (ex. `✓ Présent sur la
    liseuse — L'intruse` avec « Fichier local confirmé (Kepub, 368998
    octets) », chemin relatif, format, `IsDownloaded=true`, progression,
    dates ; `○ Contenu distant ou non téléchargé — Angle mort` avec
    `IsDownloaded=false`) ;
  - progression et dates de dernière lecture affichées (Le Pumpkin Spice Café
    37 % / 2026-12-20T18:16:32Z ; La psy 100 % / 2026-12-18T16:56:32.154) ;
  - filtres testés : **Présents physiquement** → 17 cartes affichées (note
    explicative et compteur inchangés) ; **Contenus techniques (exclus)** →
    note « 2302 entrée(s) — affichage limité aux 300 premières entrées »,
    300 cartes techniques affichées. Les autres filtres (Références sans
    fichier local, Fichiers introuvables, Indéterminés) sont présents et
    alimentés par les mêmes compteurs.
- Onglet **Comparaison** : sections « Associés à un fichier physiquement
  présent (10) », « Locaux sans correspondance liée (7) », « Présents
  physiquement sur la liseuse, non associés (7) », « Références sans fichier
  local (10) — non installées », avec progression, dates, annotations et
  chemins.
- Onglet **Préparation transferts** :
  - après correction du rapprochement : **21 éléments** = 4 différences de
    métadonnées sur des livres associés physiquement + 7 « Correspondance
    possible avec un livre déjà présent — transfert suspendu » (les 7 livres
    locaux non liés correspondent en réalité aux 7 livres physiques non
    associés, ex. « Le Pumpkin Spice Café » → « Le Pumpkin Spice Café: Le
    livre cosy… ») + 10 « Référence de catalogue sans fichier local — non
    installée » ;
  - **aucun transfert proposé** pour un livre local ayant une correspondance
    présente ou une référence existante ; aucun faux candidat « Angle mort »
    (score 40 ISBN différents) ;
  - avant correction, le plan montrait à tort 7 « Référence Kobo sans fichier
    local correspondant — Angle mort » et 22 éléments (défaut corrigé, §5).
- Onglet **Sauvegardes PC** : les 3 sauvegardes existantes sont listées avec
  taille, date, état du manifeste (2 vérifiées, 1 sans manifeste) et boutons
  « Vérifier » / « Tester la restauration » ; aucune sauvegarde modifiée.
- Onglet **Historique** : entrées de diagnostic/import et d'association
  manuelle visibles.
- **Association manuelle locale** testée réellement dans l'UI : clic sur
  « Associer… » pour « La boulangerie du pain d'épices », confirmation
  explicite « Oui » (dialogue rappelant qu'aucune écriture n'est faite sur la
  liseuse), re-diagnostic automatique : liens automatiques 11, associés 11,
  suggestions 6, locaux seuls 6 ; `KoboReader.sqlite` sur `D:` conserva son
  SHA-256 exact. L'opération n'a modifié que la bibliothèque locale (restaurée
  ensuite, §4).

---

## 4. Validation de la bibliothèque locale (observations UI + persistance)

- **Fichiers existants** : les 17 EPUB et 63 couvertures déjà présents n'ont
  pas été modifiés ; leurs couvertures s'affichent dans la grille.
- **Import réel via l'UI** d'un EPUB temporaire
  `ZZ-Test-Validation-KoboLibrary.epub` (créé dans le dossier temporaire,
  contenu unique) :
  - dialogue d'import, résumé « Importation terminée », bibliothèque passée à
    **18 livres / 7 auteurs / 4 séries** ; carte du livre présente ;
  - métadonnées extraites et visibles dans la fiche : titre « Livre de test
    validation », auteur « Auteur Test », série « Serie Test » tome 1,
    langue `fr`, éditeur, date, description ; couverture extraite écrite
    dans `Covers\ZZ-Test-Validation-KoboLibrary.png` (fichier créé) ;
    l'aperçu de la vignette de test (image 1×1 de 68 octets) n'était pas
    rendu — limite de la fixture, les couvertures réelles s'affichent.
  - **Anomalie trouvée** : le champ ISBN de la fiche était vide alors que
    `EpubService.ReadMetadata` lisait bien `9780000000002` → `EpubImportService`
    oubliait de recopier `metadata.Isbn` dans `Book`. **Corrigé** et couvert
    par un test (§5).
- **Recherche** : requête « test validation » → 1 affiché sur 18 ; requête
  « validé » après édition → 1 affiché sur 18 ; requête sur les livres
  existants fonctionnelle.
- **Édition des métadonnées** via la fiche : titre modifié en « Livre de test
  validé », série « Serie Test Modifiée », tome `2`, notes ajoutées,
  case favori cochée puis « Enregistrer » → résumé 18 livres / 7 auteurs /
  4 séries / **1 favori** ; la carte reflète le nouveau titre.
- **Favoris** : bouton « Favoris » → 1 affiché sur 18, carte « Livre de test
  validé » présente.
- **Regroupement Séries** : bouton « Séries » → groupe « Serie Test Modifiée
  #2 » visible avec la carte ; groupes Dream Harbor, La femme de ménage,
  Mariposa, Hors série affichés ; **Tri** : « Récemment ajoutés » sélectionné,
  tri par titre/auteur disponible.
- **Persistance SQLite** : fermeture propre, inspection de la copie de
  `library.db` → `user_version=10`, 18 livres, ligne du livre de test avec
  titre modifié, série/tome, `fav=True`, fichier associé ; puis réouverture
  réelle de l'application → résumé 18 livres / 1 favori, recherche « validé »
  → carte retrouvée, filtre Favoris → 1 affiché. **Persistance confirmée.**
- **Nettoyage / restauration** : après fermeture définitive, le fichier
  `ZZ-Test-Validation-KoboLibrary.epub` et sa couverture créée ont été
  supprimés du dossier bibliothèque, et `library.db` a été restauré depuis la
  copie prise avant la mission → SHA-256
  `b023915a87f36697626af2809ac4c69523210e73fb730710ab16ea7c854f04ae`
  identique à l'état initial, **0 différence** dans la liste des fichiers de
  la bibliothèque. Aucun fichier EPUB existant n'a été modifié.
- **Doublons** : la détection par empreinte SHA-256 est couverte par la suite
  automatisée (`EpubImportServiceTests`, `LibraryServiceTests`) ; aucun
  doublon n'a été créé pendant la validation.

---

## 5. Anomalies rencontrées et corrections réalisées

### A. Rapprochement transfert/comparaison (fonctionnel, corrigé)

1. **Faux candidats « édition différente »** : `KoboTransferPlanner` prenait
   le score 40 de `KoboBookMatcher` (« ISBN différents — édition différente »)
   comme une référence correspondante, suspendant à tort chaque livre local
   avec un message « Référence Kobo sans fichier local correspondant —
   Angle mort ». Correction : `KoboSimilarity.IsDifferentEditionSuggestion`
   ignore explicitement le score 40 (deux ISBN distincts = éditions
   différentes, pas une correspondance).
2. **Doublons potentiels non détectés** : les titres locaux abrégés
   (« La Ferme des sapins de Noël », « Le Pumpkin Spice Café », etc.) ne
   correspondaient pas au titre complet Kobo (score 0 ou 40), le plan aurait
   donc proposé un transfert en double. Correction : rapprochement prudent
   `KoboSimilarity.FindFuzzyCandidate` (titre **préfixe** score 70 prioritaire
   sur simple **inclusion** score 60 + auteur compatible), utilisé par la
   comparaison (suggestions à confirmer) et par le plan (transfert suspendu,
   `KindExistingCandidate` / `KindReferenceCandidate`), sans association
   automatique. Les entrées déjà citées comme candidat ne sont plus répétées
   dans « liseuse seule » ; un livre local n'apparaît qu'une fois.
3. **Compteur de suggestions incohérent** : l'écran affichait le nombre de
   suggestions d'import (1) au lieu des suggestions fusionnées import +
   comparaison (7). Corrigé dans la fenêtre et dans l'historique.

Tests ajoutés : `PlanTransfertIgnoreEditionDifferenteSansCorrespondanceReelle`,
`ComparaisonEtPlanDetectentUnTitreProcheSansAssociationAutomatique`,
`RapprochementTitreProchePrefereLePrefixeAUneSimpleInclusion`.

### B. Interface (visuel, corrigé)

1. **ComboBox clairs/illisibles** sur fond sombre (regroupement, tri, filtre
   catalogue, sélecteur de liseuse) : le template Windows par défaut ignorait
   `Background`/`Foreground`. Correction : template sombre personnalisé dans
   `App.xaml` (bordure, flèche, Popup, items sombres, survol/sélection) —
   vérifié visuellement : « KOBOeReader (D:) », « Sans groupement »,
   « Titre (A-Z) », « Tous les livres (hors technique) » lisibles.
2. **Sélecteur de liseuse affichant le `ToString` technique du record**
   (`KoboDeviceInfo { DrivePath = … }`) : `ToString()` surchargé pour retourner
   `DisplayLabel` et `DisplayMemberPath` retiré — vérifié visuellement.
3. **Onglet sélectionné en blanc** (style clair par défaut) : template
   `TabItem` sombre (`#20384A` sélectionné, texte bleu clair) — vérifié
   visuellement sur les 6 onglets.
4. **Résumé du catalogue chevauchant le filtre** : mise en page en deux
   lignes (résumé pleine largeur, filtre en dessous à droite) — vérifié.
5. **Pied de page principal** : le chemin de bibliothèque et l'état de
   surveillance se chevauchaient ; compteur tronqué sans ellipse quand
   l'aperçu est ouvert. Réorganisation du `DockPanel` (éléments de droite
   réservés d'abord, chemin en dernier avec `TextTrimming`) et
   `TextTrimming`/infobulle sur le compteur.

### C. Import EPUB (fonctionnel, corrigé)

`EpubImportService` omettait `Isbn = metadata.Isbn` lors de la création du
`Book` : l'ISBN lu dans l'OPF était perdu à l'import (constaté dans la fiche
du livre de test). Corrigé ; test de non-régression
`ImportFiles_ConserveLisbnDeclareDansLopf` ajouté.

---

## 6. Résultats du build et des tests automatisés

| Commande | Résultat |
|---|---|
| `dotnet build KoboLibrary.sln` | **Réussi — 0 erreur, 0 avertissement** |
| `dotnet test KoboLibrary.Tests.csproj --no-build` | **311 tests réussis / 311**, 0 échec, 0 ignoré (~32 s) |

Répartition des nouveaux tests depuis `7a8f184` : +3 tests de rapprochement
(plan/comparaison) et +1 test d'import ISBN, soit 311 au total (contre 307 au
commit `7a8f184`). Les 307 tests existants restent verts.

---

## 7. État final / respects des interdictions

- `KoboReader.sqlite` sur `D:` : **SHA-256 inchangé** (`ce951234…67fbd`),
  aucune écriture, aucun remplacement, aucun transfert, aucun test de
  synchronisation réelle, `-journal` absent.
- `DeviceWritesAllowed` reste `false` ; aucun chemin UI n'écrit sur la Kobo ;
  le writer de remplacement n'a pas été appelé.
- Sauvegardes : aucune modification, aucun suppression (SHA de sauvegarde
  vérifiée inchangé).
- Bibliothèque locale restaurée à l'identique (SHA `b023915a…4ae`, 0 fichier
  ajouté/supprimé/modifié).
- Aucun push Git ; commit dédié local.

---

## 8. Limites et ambiguïtés restantes

1. **Fermeture de Nickel non prouvée** : l'absence de `-journal`, de PID
   Windows ou de verrou ne démontre pas que le firmware Linux a fermé la base ;
   l'encart de sécurité reste affiché dans l'application.
2. **Sidecar `-shm` sur `D:`** : la lecture SQLite en `Mode=ReadOnly` d'une
   base WAL existante rafraîchit la date de modification du `-shm` existant
   (32 768 o, taille inchangée). Le fichier principal `KoboReader.sqlite`
   n'est pas modifié (SHA identique) et aucune écriture SQL applicative n'est
   émise. Éliminer radicalement ce effet nécessiterait un autre protocole de
   lecture (snapshot contrôlé) qui n'entre pas dans cette mission ; ce point
   restreint la portée de « aucune écriture » au fichier de base et aux
   données, pas à l'horodatage du sidecar d'index WAL.
3. **Contenus distants / archivés / supprimés** : `IsDownloaded=false` établit
   le non-téléchargement dans la base ; impossible de distinguer sans autre
   preuve un achat jamais téléchargé, un livre archivé ou une entrée retirée
   de la mémoire. Aucun statut cloud n'est affirmé au-delà.
4. **Fixture de test locale** : la couverture 1×1 PNG de 68 octets du fichier
   temporaire n'a pas été rendue par WPF (les couvertures réelles des 17
   livres s'affichent) ; l'ISBN de la fixture n'a pas été re-vérifié dans
   l'UI après correction (couvert par le test automatisé d'import).
5. **Double lecture des métadonnées** : la classification physique exige que
   le volume soit monté et les fichiers lisibles au moment du diagnostic ; un
   débranchement ou une modification par Nickel entre deux rafraîchissements
   modifie l'affichage au diagnostic suivant (aucun cache).
6. **Carte SD externe / autres formats** : `/mnt/sd/` et les extensions autres
   qu'EPUB/Kepub restent « Indéterminé » (non rencontrés sur cette Clara BW).
