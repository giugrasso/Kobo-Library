# Synchronisation des métadonnées et des couvertures vers la liseuse

**Date : 22 décembre 2026** — étend la synchronisation physique (« Synchroniser
la sélection » / « Tout synchroniser » dans `KoboSyncWindow`) aux livres
**déjà présents** sur la liseuse.

## Objectif

Appliquer les métadonnées bibliographiques et la couverture de la bibliothèque
locale aux livres de la liseuse Kobo, qu'ils viennent d'être copiés ou qu'ils
soient déjà présents :

- titre, auteur(s), ISBN, série, tome, langue, éditeur, date, description
  (dans l'EPUB) ;
- titre, auteur, série, numéro de tome (dans la base `content` de la liseuse) ;
- couverture (intégrée à l'EPUB **et** dans les caches d'affichage Kobo).

Les données de lecture (progression, `ReadStatus`, dernière lecture, signets,
annotations, mots du dictionnaire) ne sont **jamais** modifiées. Aucun livre
n'est déplacé ni supprimé.

## Mécanisme (et pourquoi pas l'écriture WAL directe)

L'écriture directe `OpenForWrite` + WAL externe du lot A a corrompu la base
lors de l'essai réel du 19/12/2026 (`docs/kobo-rapport-premiere-ecriture-reelle.md`).
Elle reste **interdite** (`KoboContentWriter` non câblé, `DeviceWritesAllowed`
toujours `false`, `PushMetadata`/`KoboMetadataSynchronizer`/`KoboCoverSynchronizer`
lèvent toujours `NotSupportedException`).

La synchronisation métadonnées/couverture utilise trois voies :

1. **Base Kobo (`content.Title`, `Attribution`, `Series`, `SeriesNumber`)** :
   via `KoboReplacementWriter` (writer de remplacement contrôlé déjà présent) —
   copie de travail indépendante, `sqlite3_backup`, sauvegarde vérifiée
   obligatoire avant chaque remplacement, refus si sidecars/détenteur Windows/
   schéma non `Known`/intégrité en échec, un seul `File.Move(overwrite:true)`,
   contrôles après remplacement, journal local `KoboWriteJournal`. Le livre
   est identifié par son `ContentID` ; la vérification ISBN utilise `IsbnKey`
   (les identifiants `calibre:…`/UUID/ASIN de la colonne ISBN ne sont plus
   pris pour des ISBN).
2. **Fichier EPUB de la liseuse** : `EpubMetadataWriter` produit une nouvelle
   archive (OPF réécrit + couverture locale intégrée, `mimetype` en premier),
   l'original étant **d'abord sauvegardé sur le PC** dans
   `KoboBackups\EpubOriginals\…`. Le fichier est écrit en `.part-…` dans le
   même dossier, vérifié (relecture `EpubService` + SHA-256), puis remplacé
   atomiquement.
3. **Caches de couverture Kobo** : les fichiers `.kobo-images/…/<ImageId> - N3_*.parsed`
   sont des JPEG (observé le 22/12/2026 : `N3_FULL` 1072×1448 niveaux de gris,
   `N3_LIBRARY_FULL` 355×479, `N3_LIBRARY_GRID` 149×201). La couverture locale
   est redimensionnée aux dimensions exactes de chaque cache existant
   (`KoboCoverImageRenderer`, WPF Imaging), l'original est sauvegardé dans
   `KoboBackups\CoverCacheOriginals\…`, puis le cache est remplacé
   atomiquement. Aucune écriture n'est faite si le livre n'a pas encore de
   cache (intégration Nickel non encore constatée) : Nickel le générera à
   partir de l'EPUB mis à jour.
4. **Nouveaux EPUB copiés** : après la copie vérifiée (taille + SHA-256), les
   métadonnées/couverture locales sont intégrées dans le fichier de la
   liseuse (`EpubMetadataWriter`) avant le scan Nickel — la source locale
   n'est jamais modifiée.

## Plan préalable

`KoboMetadataCoverSyncService.BuildPlan` (lecture seule) compare, pour chaque
livre local rattaché à un fichier physiquement présent (par `KoboContentId`
ou par identité binaire SHA-256) :

- `Title`/`Attribution`/`Series`/`SeriesNumber` de la base Kobo (en
  respectant la règle « ne jamais effacer avec une valeur locale vide ou
  placeholder ») ;
- les métadonnées et la couverture relues dans l'EPUB de la liseuse ;
- les caches de couverture `.kobo-images` (rendu comparé bit à bit).

Le récapitulatif de synchronisation affiche les compteurs (métadonnées base,
EPUB, couvertures) et la confirmation est demandée avant toute écriture.
Même sans nouveau fichier à copier, la synchronisation s'exécute si seules des
métadonnées/couvertures doivent être mises à jour.

## Sauvegardes et retour arrière

Avant toute écriture réelle, des sauvegardes sont créées dans
`Documents\KoboLibrary\KoboBackups\` (dossier PC, jamais sur la liseuse) :

- `KoboReader-<date>.sqlite` + manifeste SHA-256 (writer de remplacement,
  vérifiée avant utilisation) ;
- `EpubOriginals\<date>-\…\<fichier>.epub` (fichier EPUB original de la
  liseuse) ;
- `CoverCacheOriginals\<date>-\…\<cache>.parsed` (caches JPEG originaux).

Restauration base : `KoboBackupService.RestoreVerifiedBackup` (sur copie
vérifiée, puis remplacement de `KoboReader.sqlite` liseuse éteinte/déconnectée
selon la procédure habituelle). Les fichiers EPUB/caches peuvent être recopiés
depuis leur dossier de sauvegarde.

## Validation du 22/12/2026 (Clara BW `P365692007761`, DbVersion 176)

- Validation complète sur **copie** de la base réelle + EPUB/caches réels :
  plan détecte auteur/série/tome + EPUB + 3 caches ; application : intégrité
  `ok`, progression 99 %/`ReadStatus` 2 conservés, sauvegardes créées ;
  `KoboReader.sqlite` réel inchangé pendant ce test.
- Test réel sur **un seul livre** (« Le Pumpkin Spice Café ») :
  - avant : `Attribution='Marion Schwartz'`, `Series=''`, caches
    `N3_FULL`/`N3_LIBRARY_FULL`/`N3_LIBRARY_GRID` d'origine ;
  - après : base `Author='Laurie Gilmore'`, `Series='Dream Harbor'`, `Volume='1'`,
    progression 99 %/`ReadStatus` 2/`DateLastRead` inchangés, `integrity_check=ok`,
    aucun sidecar `-wal/-shm/-journal` ; EPUB relu avec les mêmes
    métadonnées + couverture locale ; 3 caches mis à jour ; sauvegardes
    `KoboBackups\KoboReader-20261222-213242-267.sqlite(+manifeste)`,
    `EpubOriginals\…`, `CoverCacheOriginals\…` créées ;
  - SHA-256 de la base avant `94aac0a6…` → après `b69541b8…` (remplacement
    attendu) ; **à confirmer par l'utilisateur après éjection USB et
    reconnexion** que Nickel affiche bien le nouvel auteur/série/couverture.
- Suite complète : **356 tests réussis / 356**, build Release 0 erreur /
  0 avertissement. Nouveaux tests : `EpubMetadataWriterTests` (5),
  `KoboMetadataCoverSyncTests` (4).

## Corrections après le premier test réel (22/12/2026)

- **Couvertures** : ne remplacer la couverture de l'EPUB que si la couverture
  locale a une résolution (aire en pixels) au moins égale à la couverture
  existante. Les couvertures téléchargées « enrichies » de certains livres
  sont des miniatures 128×198 : elles dégradaient les couvertures d'origine
  haute résolution et s'affichaient agrandies sur fond noir. Cinq livres
  concernés (`L'intruse`, `La psy`, `La locataire`, `La prof`, `Le dîner`) :
  la couverture existante est conservée et un avertissement est affiché dans
  le plan. Les caches `.kobo-images` ne sont réécrits que si la couverture
  est réellement remplacée.
- **Séries** : la base Kobo réelle possède aussi `SeriesNumberFloat` (numéro
  de série numérique utilisé par Nickel pour l'affichage/tri ; les livres du
  store ont p. ex. 32, 4, 3 alors que `SeriesNumber` est le texte « 32 »).
  Le writer de remplacement met désormais à jour `SeriesNumberFloat` quand la
  colonne existe (sans l'ajouter à la liste blanche générale des lots
  historiques), et le plan détecte un écart sur cette colonne.
- **Caches à moitié écrits** : après un débranchement/rebranchement pendant
  l'import Nickel, certains `.parsed` peuvent rester incomplets (contenu
  d'autres fichiers, taille inchangée). Ce n'est pas une corruption produite
  par l'application : après restauration des originaux sauvegardés, laisser
  l'import Nickel se terminer complètement avant de rebrancher.
- Validation du 22/12/2026 : originaux restaurés depuis `KoboBackups`,
  synchronisation corrigée rejouée (8 livres `SeriesNumberFloat` mis à jour,
  17 EPUB réécrits sans dégrader les couvertures, 0 cache modifié),
  livre factice `ZZ Test KoboLibrary` (« Auteur Factice », série
  `Série Factice` n° 2, couverture rayée magenta/cyan/jaune 600×900) copié
  sur la liseuse pour vérification visuelle après import Nickel.
  Suite : **358 tests réussis / 358**.

## Corrections après le deuxième essai (22/12/2026)

- **« 17 livres sur 17 en conflits »** : `KoboPlacement` comparait le fichier
  de la liseuse (OPF/couverture réécrits par la synchronisation) au fichier
  local octet pour octet et classait la destination occupée en `Conflict`.
  Désormais, si les chapitres sont identiques (empreinte textuelle
  `TextSha256` et nombre de chapitres égaux), le livre est classé
  `AlreadyPresentStructural` (« Déjà présent — contenu identique », détail
  « métadonnées/couverture locales intégrées ») — plus de faux conflit après
  une synchronisation métadonnées/couverture.
- **Séries Calibre dans l'EPUB** : `EpubService.ReadSeries` lisait la valeur
  d'élément de `<meta name="calibre:series">` mais pas l'attribut `content`
  utilisé par Calibre (`<meta name="calibre:series" content="…"/>`) ; les
  deux formes sont lues.
- **Livre factice** reconstruit en EPUB 2 valide (OPF 2 + `toc.ncx` +
  couverture JPEG 600×900 rayée + métadonnées série Calibre et
  `belongs-to-collection`) ; ses 3 caches de couverture ont été générés comme
  JPEG valides aux dimensions Kobo.
- **Import Nickel interrompu** : après rebranchement trop précoce, la base
  ne contenait aucune ligne pour le livre factice et 47 caches sur 48
  étaient à moitié écrits (non-JPEG). Caches valides restaurés pour les
  17 livres ; laisser l'import Nickel se terminer complètement avant de
  rebrancher. Suite : **360 tests réussis / 360**.

## Correction OPF (22/12/2026, troisième essai)

- Le sérialiseur XML produisait `<opf:metadata>` / `<opf:meta>` quand
  `xmlns:opf` était déclaré sur `<metadata>` (attributs `opf:role`, `opf:scheme`).
  Nickel n'a pas indexé le livre factice et a supprimé ses caches : l'OPF est
  désormais normalisé (retrait du préfixe `opf:` des **balises** uniquement :
  `<metadata>`, `<meta>`, `<manifest>`… restent dans le namespace OPF par
  héritage du namespace par défaut). Test ajouté : aucun `<opf:` dans l'OPF
  réécrit.
- Les 17 EPUB de la liseuse ont été réécrits avec l'OPF normalisé (couvertures
  d'origine conservées, caches valides restaurés) et le livre factice a été
  reconstruit à partir d'un vrai EPUB Calibre valide (backup de `La psy.epub`)
  réécrit par `EpubMetadataWriter` (titre `ZZ Test KoboLibrary`, auteur
  `Auteur Factice`, série `Série Factice` n° 2, couverture rayée 600×900).
  Vérification : 0 OPF avec préfixe `opf:` restant.

## Séries : colonne `SeriesID` (22/12/2026)

Kobo/Nickel ne lit pas les séries depuis les EPUB sideloadés : la page
« Séries » regroupe les livres via la colonne `content.SeriesID` (Calibre y
écrit le nom de la série, ou réutilise un `SeriesID` existant pour la même
série). `Series`, `SeriesNumber` et `SeriesNumberFloat` seuls ne suffisent pas.
Le writer de remplacement met désormais aussi à jour `SeriesID` (= nom de la
série, uniquement si la colonne existe), et le plan détecte cet écart.
Appliqué le 22/12/2026 aux 8 livres à série (`Dream Harbor` ×5, `Mariposa` ×2,
`La femme de ménage` ×1), intégrité ok, aucun sidecar.

Note couvertures : l'affichage « plus petite sur fond noir » correspond aux
couvertures sources dont le rapport largeur/hauteur est plus étroit que le
cadre Kobo (355×479, rapport 0,741) — Kobo les incruste sur fond noir
(comportement d'origine, visible aussi sur les anciens caches Kobo). Les
couvertures étroites (Dream Harbor, etc.) sont concernées ; les normaliser
imposerait un recadrage/étirement de l'image de couverture.

## Séquence en deux passes (validée le 22/12/2026)

Nickel **réimporte** les EPUB modifiés à la connexion suivante et réinitialise
alors `Series`, `SeriesNumber`, `SeriesNumberFloat` et `SeriesID` (il ne lit pas
les séries dans les EPUB sideloadés, seulement Title/Attribution/etc.). La
séquence qui fonctionne sur la Clara BW :

1. Synchronisation complète (nouveaux fichiers + EPUB + base). Les séries sont
   écrites en base mais seront réinitialisées par l'import Kobo.
2. Éjecter, débrancher, **laisser Kobo importer/mettre à jour** (les livres
   apparaissent, le livre factice est indexé avec sa couverture).
3. Rebrancher puis **relancer la synchronisation** : le plan ne contient plus
   que des mises à jour de métadonnées de base (`epub=False`, `cover=False`) ;
   Series, SeriesNumber, SeriesNumberFloat et SeriesID sont réécrits **sans
   modifier les EPUB**, donc Kobo ne les réinitialise plus.
4. **Éteindre complètement la liseuse puis la rallumer** avant la deuxième
   synchronisation (un simple débranchement/rebranchement ne suffit pas :
   Nickel garde son état en mémoire), rebrancher, puis lancer la deuxième
   passe (base uniquement). Éjecter, rebrancher : les séries sont visibles
   (vérifié : `Dream Harbor`, `Mariposa`, `La femme de ménage`). Un
   redémarrage complet après la deuxième passe conserve les séries.

## Couvertures normalisées et rappel de seconde passe (23/12/2026)

- **Normalisation des couvertures** : `KoboCoverImageRenderer.NormalizeToFrame`
  recadre la couverture par **recadrage centré** au rapport du cadre Kobo
  (355×479 ≈ 0,741), sans déformation, et **agrandit l'image à au moins
  1072×1447** (résolution écran de la Clara BW) : Nickel génère la vignette en
  rendant `cover.xhtml` (`max-width/max-height: 100 %`), qui **n'agrandit
  jamais** une image plus petite que l'écran — d'où des couvertures affichées
  en petit sur fond noir (observé : 380×513 → 127×170 dans la vignette, 1/3).
  La couverture locale n'est retenue que si sa résolution est au moins égale à
  la couverture existante (miniatures 128×198 ignorées) ; sinon la couverture
  existante est normalisée. La couverture normalisée est intégrée dans l'EPUB
  et les caches `.kobo-images` sont réécrits remplis. Les images < 32 px ne
  sont pas retraitées.
- **Rappel automatique de la seconde passe** : paramètre local
  `kobo_sync_second_pass_pending` (`SettingsRepository.KoboSyncSecondPassPending`).
  Dès qu'une synchronisation modifie un fichier/EPUB, le drapeau est posé et
  la fenêtre Kobo affiche « ⚠ UNE SECONDE PASSE EST REQUISE… » ; après l'import
  Nickel et rebranchement, la synchronisation suivante ne contient que des
  métadonnées de base (`epub=False`, `cover=False`), réapplique les séries et
  efface le drapeau. Le récapitulatif distingue « mise à jour base uniquement
  — pas de réimport Kobo ».
- **Livre factice** supprimé de la liseuse le 23/12/2026 : 57 lignes `content`
  (dont chapitres) et 56 `volume_shortcovers` supprimées sur copie de travail,
  intégrité ok, remplacement contrôlé, fichier EPUB + 3 caches `.parsed`
  supprimés. Les 17 couvertures ont été normalisées (17 EPUB + 13 caches
  réécrits ; 4 livres sans cache seront régénérés par Nickel à l'import).
  Suite : **361 tests réussis / 361**.

## Limites et risques résiduels

- `KoboReplacementWriter` reste le writer de remplacement contrôlé : les
  contrôles Windows ne prouvent pas que Nickel (firmware Linux) a libéré la
  base ; faire la synchronisation liseuse branchée en USB sans Nickel actif et
  conserver les sauvegardes. En cas d'anomalie : restaurer la sauvegarde
  vérifiée.
- Les caches `.kobo-images` sont observés (JPEG, dimensions) mais leur
  régénération par Nickel n'est pas garantie à 100 % : si Nickel réécrit ses
  caches au prochain scan, il les régénérera depuis l'EPUB mis à jour.
- L'écriture de `ReadStatus`/progression/couvertures via d'autres mécanismes
  (lot B/C historiques) reste hors périmètre.
