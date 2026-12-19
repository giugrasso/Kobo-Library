# Rapport technique — schéma KoboReader.sqlite observé

**Date de l'inspection : 19 décembre 2026**
**Périphérique : Kobo Clara BW — lecteur `D:`, volume « KOBOeReader »**
**Base inspectée : `D:\.kobo\KoboReader.sqlite` (3,7 Mo) — STRICTEMENT EN LECTURE SEULE**

Ce rapport documente le schéma **réellement observé** sur la liseuse de
l'utilisateur, conformément au cahier des charges : aucune écriture n'est
développée avant validation de cette analyse. La phase courante de
KoboLibrary est entièrement en lecture seule ; toute tentative d'écriture sur
la liseuse lève `NotSupportedException`.

---

## 1. État général de la base

| Pragma / mesure | Valeur observée |
|---|---|
| `PRAGMA user_version` | 0 (inutilisé par le firmware Kobo) |
| `DbVersion.version` | **176** |
| `PRAGMA journal_mode` | **wal** |
| `PRAGMA page_size` | 1024 |
| `PRAGMA integrity_check` | ok |
| Fichiers `-wal` / `-shm` sur disque | **présents** (`KoboReader.sqlite-wal`, `KoboReader.sqlite-shm`) |

Conséquences retenues pour l'implémentation :

- La version du firmware **n'est pas** `user_version` (toujours 0) : c'est la
  table `DbVersion` qu'il faut lire. L'adaptateur de schéma
  (`KoboSchemaAdapter`) évalue néanmoins la **structure** (tables/colonnes),
  pas seulement un numéro : plusieurs versions de firmware peuvent partager
  une même famille de colonnes.
- Base en **WAL avec sidecars présents** : copier uniquement le fichier
  principal ne suffit jamais. `KoboConnectionManager` ouvre la base en
  `Mode=ReadOnly` + `Pooling=False` ; si l'ouverture échoue, l'opération est
  **interrompue** (`KoboDeviceAccessException`) — la copie de fichiers
  (principal + `-wal` + `-shm`) prévue initialement en repli a été
  **supprimée** : aucune garantie de cohérence si la base peut être modifiée
  pendant la copie (voir `docs/kobo-rapport-ecriture.md`, point 1).
  `KoboBackupService` utilise l'API de sauvegarde en ligne de SQLite
  (`BackupDatabase`, sqlite3_backup) qui produit un snapshot cohérent en
  gérant lui-même le WAL : seule méthode de snapshot approuvée.

## 2. Tables observées (extrait pertinent)

La base contient une cinquantaine de tables (AbTest, Achievement,
Activity, AnalyticsEvents, Authors, BookAuthors, DropboxItem, Event,
KoboPlusAssets, OverDrive*, Reviews, Rules, Shelf, ShelfContent, User*,
WordList, content, content_keys, content_settings, ratings, …).
Celles utilisées par KoboLibrary :

| Table | Rôle | Lignes observées | Usage KoboLibrary |
|---|---|---|---|
| `content` | Catalogue : livres (ContentType « 6 »), chapitres (« 9 »), éléments de magazine (« 899 ») | 27 livres, 1190 chapitres, 1112 (899) | Lecture : état de lecture, métadonnées, identification |
| `Bookmark` | Signets, surlignages, annotations | 0 | Lecture : import des annotations |
| `WordList` | Mots enregistrés dans le dictionnaire | 0 | Lecture : import des mots |
| `DbVersion` | Version du schéma firmware | 1 ligne (176) | Lecture : version |
| `Shelf` / `ShelfContent` | Étagères de la liseuse | vides | Non utilisé (lecture seule) |
| `Activity` | Journal d'activité interne | — | Non utilisé |

Aucune table `reading_state` ni `entitlement` n'existe sur ce firmware.

### 2.1 Table `content` — 101 colonnes

Colonnes **lues** par KoboLibrary (toutes vérifiées via `PRAGMA table_info`,
jamais présumées) :

| Colonne | Type | Rôle retenu |
|---|---|---|
| `ContentID` | TEXT (clé) | Identification stable du livre sur la liseuse |
| `ContentType` | TEXT | « 6 » = livre (seul type importé), « 9 » = chapitre, « 899 » = autre |
| `Title` | TEXT | Titre |
| `Attribution` | TEXT | Auteur |
| `ISBN` | TEXT | Croisement avec l'ISBN local (match prioritaire) |
| `___PercentRead` | INTEGER | Progression (0–100) |
| `ReadStatus` | INTEGER | État de lecture (0 = non commencé…) |
| `DateLastRead` | TEXT (ISO) | Horodatage de référence pour « le plus récent gagne » |
| `TimeSpentReading` | INTEGER | Temps de lecture cumulé (secondes) |
| `LastTimeStartedReading` | TEXT (ISO) | Repli d'horodatage |
| `ChapterIDBookmarked` | TEXT | Position de lecture (chapitre) |
| `ParagraphBookmarked` | INTEGER | Position de lecture (paragraphe) |
| `BookmarkWordOffset` | INTEGER | Position de lecture (mot) |
| `Series`, `SeriesNumber`, `Publisher`, `ImageId`, `MimeType` | TEXT | Métadonnées observées, non synchronisées en écriture (phase lecture seule) |

Colonnes observées mais **non utilisées** (rôle incertain, à ne jamais
présumer) : `___SyncTime`, `___UserID`, `ReadStateSynced`,
`AnnotationsSyncToken`, `SyncConflictType`, `DateModified`, les colonnes
`*Kana`, `Store*`, etc. Toute écriture future les concernerait directement —
d'où l'exigence de sauvegarde vérifiée et de transactions.

### 2.2 Table `Bookmark` — 25 colonnes

Colonnes **lues** : `BookmarkID` (clé), `VolumeID`, `ContentID`, `Type`
(surlignage/annotation), `Text` (citation), `Annotation` (note de
l'utilisateur), `Color`, `ChapterProgress`, `StartContainerPath`,
`StartOffset`, `DateCreated`, `DateModified`.

Colonnes observées mais non lues : `StartContainerChildIndex`,
`EndContainerPath`, `EndContainerChildIndex`, `EndOffset`,
`ExtraAnnotationData`, `Hidden`, `Version`, `Creator`, `UUID`, `UserID`,
`SyncTime`, `Published`, `ContextString`. `Hidden` notamment : un signet
masqué sur la liseuse doit rester masqué — **tranché depuis** : `Hidden` et
`VolumeID` sont désormais lus et préservés tels quels
(`docs/kobo-rapport-ecriture.md`, point 5).

### 2.3 Table `WordList` — 4 colonnes

`Text`, `VolumeId`, `DictSuffix`, `DateCreated` — toutes lues.

## 3. Identification des livres sideloadés

Les 4 EPUB sideloadés de l'utilisateur apparaissent dans `content` avec :

- `ContentType` = « 6 », `MimeType` = `application/x-kobo-epub+zip`,
  `IsDownloaded` = vrai ;
- `ContentID` = **chemin du fichier sur la liseuse** :
  `file:///mnt/onboard/<dossier auteur>/<fichier>.kepub.epub`
  (le firmware convertit l'EPUB sideloadé en kepub et indexe le chemin) ;
- `ISBN` vide pour les sideloadés (l'ISBN reste donc la piste la plus fiable
  pour les livres achetés, et le nom de fichier pour les sideloadés).

Stratégie d'identification (`KoboBookMatcher`, pur et testé) — **remplacée
par la version 2** (`docs/kobo-rapport-ecriture.md`, point 3) : l'identifiant
Kobo connu n'est jamais relinké, l'ISBN identique des deux côtés = 100, le
nom de fichier unique = 90, les ISBN différents = « édition différente »
(suggestion), le titre+auteur normalisés est réduit à une **suggestion**
(80) sans association automatique, seuil d'auto-lien relevé à 90. La
description ci-dessous (v1) est conservée pour l'historique :

1. **ISBN identique** (les deux côtés renseignent un ISBN) → lien
   automatique (score 100) ;
2. **Nom de fichier** : base du `ContentID` sideloadé = nom du fichier EPUB
   local → lien automatique (score 90) ;
3. **Titre + auteur normalisés** (accents, casse, ponctuation ignorés) →
   lien automatique (score 80) ;
4. **Titre seul** → suggestion affichée à l'utilisateur (score 50), jamais
   appliquée automatiquement.

En v1, l'auto-lien n'intervenait que si le meilleur candidat était **unique**
et ≥ 80. Les égalités et les scores faibles sont présentés à l'utilisateur.

## 4. Données utilisateur observées (anonymisées)

- 27 livres indexés ; 3 avec progression réelle : un roman à 11 %
  (4462 s de lecture), une cosy romance à 0 % (178 s), un thriller à 100 %.
- 0 signet, 0 surlignage, 0 annotation, 0 mot de dictionnaire sur cet
  appareil au moment de l'inspection.
- Les horaires de dernière lecture sont en ISO 8601 UTC
  (`2026-12-18T23:15:44Z`) ; la comparaison « plus récent gagne » se fait
  sur cette chaîne (format stable) avec repli sur `LastTimeStartedReading`.

## 5. Ce que KoboLibrary ne fait jamais (phase courante)

- Aucune écriture dans `KoboReader.sqlite` (connexions `ReadOnly`,
  vérifié par empreinte SHA-256 avant/après sur la vraie base) ;
- Aucune création/suppression/modification de table ou index Kobo ;
- Aucune modification des caches de couvertures (`.kobo-images`,
  `shortcover_page`, `volume_shortcovers`) : leur rôle n'est pas identifié,
  et modifier la base ne garantit pas le rafraîchissement de l'affichage ;
- Aucun ré-essayage en boucle en cas de déconnexion : l'opération est
  interrompue proprement (`KoboDeviceDisconnectedException`) et journalisée.

## 6. Risques identifiés

| Risque | Mitigation en place |
|---|---|
| Schéma différent selon firmware/modèle | Adaptateur par familles (`Known`/`Incompatible`/`Unknown`) ; écritures refusées si schéma inconnu ou incomplet |
| Colonne absente ou renommée | Lectures défensives : chaque colonne n'est lue que si `PRAGMA table_info` la confirme |
| Base verrouillée par le firmware | Ouverture en échec → erreur française claire, aucune écriture tentative |
| Déconnexion USB en cours d'opération | Vérification de présence avant/après lecture ; tout est lu en mémoire avant toute écriture locale |
| Copie WAL incohérente | Sauvegarde via sqlite3_backup (snapshot cohérent) ; ouverture en échec = interruption, la copie principal+wal+shm a été supprimée (aucune garantie de cohérence — `docs/kobo-rapport-ecriture.md`, point 1) |
| Sauvegarde non vérifiée remplaçant une sauvegarde valide | Noms datés uniques jamais écrasés ; `integrity_check` sur la copie ; copie non vérifiée supprimée (seule la sienne) |
| Écrasement d'une progression plus récente | Politique de résolution pure (`KoboReadingPolicy`) : aucune écrasure sans règle fiable (dates comparées, formats observés uniquement) ; valeurs conservées en cas de doute, conflit enregistré et présenté — `docs/kobo-rapport-ecriture.md`, point 2 |
| Perte d'annotations si livre déplacé/renommé/réimporté | Clé = `BookmarkID` de la liseuse, jamais le chemin local ; aucune suppression prévue |
| Base corrompue | `integrity_check` avant exploitation ; refus d'opération si échec |

## 7. Plan d'écriture (pour validation ultérieure)

Non implémenté — activé seulement après validation de ce rapport :

1. Détection du périphérique + contrôle d'intégrité **avant** ;
2. Sauvegarde datée et vérifiée (`KoboBackupService`) ;
3. Contrôle d'intégrité **après** écriture ;
4. Transactions SQLite avec rollback ; fermeture systématique des connexions ;
5. Comparaison préalable local ↔ liseuse : les conflits sont présentés à
   l'utilisateur, jamais résolus automatiquement ;
6. Idempotence : répéter une opération sans changement ne produit aucun
   doublon ni modification inutile ;
7. Couvertures : étude préalable des caches (`.kobo-images`,
   `shortcover_page`) avant toute modification — une écriture en base ne
   garantit pas l'actualisation de l'affichage sur l'appareil.

## 8. Références consultées

- Schéma communautaire : <https://github.com/OGKevin/kobo.koplugin/tree/main/docs/dev/database/kobo>
- Module Kobo de calibre : <https://github.com/kovidgoyal/calibre/tree/master/src/calibre/devices/kobo>
- Analyse SQLite Kobo : <https://boehs.org/node/kobo-sqlite>
- Export Kobo : <https://github.com/eliascotto/export-kobo>
- Sauvegarde SQLite en ligne : <https://www.sqlite.org/backup.html>
- Pragma SQLite : <https://www.sqlite.org/pragma.html>
- Transactions : <https://www.sqlite.org/lang_transaction.html>

Ces sources sont des références communautaires ; elles ne remplacent pas
l'inspection de la base réelle, faite ici le 19/12/2026.
