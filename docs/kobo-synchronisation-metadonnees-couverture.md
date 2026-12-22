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
