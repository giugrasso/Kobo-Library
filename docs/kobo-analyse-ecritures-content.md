# Analyse technique — écritures dans la table `content` (lot A)

**Date : 19 décembre 2026** — prolonge `docs/kobo-rapport-ecriture.md`
(préparation validée) et repose sur le schéma réel observé le 19/12/2026 sur
une Kobo Clara BW (DbVersion 176, famille `kobo-content-v176`,
`docs/kobo-rapport-schema.md`).

**État : RIEN N'EST ACTIVÉ SUR LA LISEUSE.** Ce document est l'analyse
préalable exigée avant tout `UPDATE` (cahier des charges « Dernière revue
avant activation du lot A », point 2). Le mécanisme correspondant
(`KoboContentWriter`) est développé et testé sur copies synthétiques, mais
n'est appelé que par les tests — jamais par l'interface.
`DeviceWritesAllowed` reste `false`.

---

## 1. Périmètre : tables et colonnes concernées

**Seule la table `content` est écrite**, et uniquement pour les ouvrages
(`ContentType = '6'`). Les tables `Bookmark`, `WordList`, `Shelf`,
`ShelfContent`, `shortcover_page`, etc. ne sont JAMAIS touchées par le lot A.

Liste blanche stricte (`KoboContentWriter.AllowedColumns`) — quatre colonnes,
toutes `TEXT`, toutes observées sur la vraie base :

| Colonne | Source locale (`Book`) | Rôle sur la liseuse |
|---|---|---|
| `Title` | `Title` | Titre affiché (liste, fiche, recherche) |
| `Attribution` | `Author` | Auteur affiché |
| `Series` | `Series` | Nom de la série |
| `SeriesNumber` | `VolumeNumber` | Numéro dans la série |

**Toute colonne hors liste blanche est refusée** par le mécanisme (tests
`RestaurationHorsPerimetreOuSansJournalRefusee`,
`EcritureNeToucheQueLesColonnesDeLaListeBlanche`). Sont notamment hors
périmètre, de façon permanente :

- colonnes de lecture : `___PercentRead`, `ReadStatus`, `DateLastRead`,
  `TimeSpentReading`, `LastTimeStartedReading`, `ChapterIDBookmarked`,
  `ParagraphBookmarked`, `BookmarkWordOffset`, `ReadStateSynced` (lot C,
  distinct et non activé) ;
- colonnes d'images : `ImageId`, `ImageUrl`, `ShortCoverKey`,
  `NumShortcovers` (lot B, non activé) ;
- colonnes internes au firmware : `___SyncTime`, `___UserID`,
  `SyncConflictType`, `AnnotationsSyncToken`, `___FileOffset`,
  `___FileSize`, `VolumeIndex`, `Depth`, `DateModified`, `ExternalId`,
  `WorkId`, `PublicationId`, `EntitlementId`, etc.

## 2. Clé utilisée dans le `WHERE`

```sql
UPDATE content SET <colonnes> = $paramètres
WHERE ContentID = $contentId AND ContentType = '6';
```

- **`ContentID`** est la clé primaire de `content`
  (index automatique `sqlite_autoindex_content_1`) : l'`UPDATE` ne peut
  viser qu'une seule ligne.
- **`ContentType = '6'`** est rejoint dans le `WHERE` : si la ligne a changé
  de nature entre la vérification et l'écriture (par exemple transformée en
  objet non-livre), l'`UPDATE` ne modifie rien → le contrôle du nombre de
  lignes (section 4) déclenche le rollback.
- **Re-vérification obligatoire du `ContentID` avant toute écriture**
  (`ReadCurrentValues`) : la ligne doit exister avec `ContentType = '6'`, et
  si les deux côtés renseignent un ISBN, celui-ci doit correspondre après
  normalisation (`KoboBookMatcher.IsbnKey` : chiffres + X, ponctuation
  ignorée). Sinon : « édition différente » — refus, aucune écriture. Un
  `ContentID` introuvable ou renommé = refus (« supprimé, déplacé ou
  renommé »), jamais de réécriture à l'aveugle.

## 3. Contraintes, index et triggers observés

Faits relevés sur la vraie base (rapport d'inspection du 19/12/2026) :

- **Index sur `content`** : `sqlite_autoindex_content_1` (clé primaire
  `ContentID`) et `content_bookid_index` (colonne `BookID`). Aucun index ne
  couvre `Title`, `Attribution`, `Series` ou `SeriesNumber` : écrire ces
  colonnes ne met pas à jour d'index secondaire — aucun déclenchement
  d'indexation supplémentaire n'est attendu.
- **Trigger** : le seul trigger de la base est `kobo_plus_asset_cleanup`
  (table `KoboPlusAssets`, sans rapport avec `content`). **Aucun trigger ne
  cible `content`** : un `UPDATE` de `content` ne déclenche aucun code
  firmware côté SQLite.
- **Contraintes** : `ContentID` est la clé primaire (unicité + index
  automatique). Les quatre colonnes écrites sont `TEXT` sans contrainte
  `NOT NULL` observée. Les drapeaux `NOT NULL` / clé primaire de chaque
  colonne seront confirmés colonne par colonne par le harnais
  `kobo-diag` (`StudyWriteAnalysis` : `PRAGMA table_info` complet avec
  drapeaux, `index_list`/`index_info`, définitions de triggers,
  `foreign_key_list`) à la prochaine connexion de la liseuse — aucune
  hypothèse non observée n'est utilisée en attendant.
- **Pas de clé étrangère entrante documentée sur ces colonnes** : `Bookmark`
  référence `ContentID` (index `bookmark_content`), mais la valeur de
  `ContentID` n'est jamais modifiée par le lot A — les signets restent donc
  intacts par construction (testé : `DonneesDeLectureEtAnnotationsIntactes`).

## 4. Effets potentiels sur les colonnes internes Kobo

- **`___SyncTime`** (horodatage de synchronisation interne) : le mécanisme ne
  l'écrit jamais. Risque résiduel inconnu : le firmware pourrait le mettre à
  jour seul après une modification de métadonnées (comportement non observable
  sur une copie — voir section 7).
- **`SyncConflictType`** : jamais écrit. Si le sync en ligne détecte un
  écart entre la liseuse et le compte Kobo, c'est le firmware qui décide ;
  KoboLibrary ne force jamais une résolution.
- **`BookTitle`** : colonne distincte de `Title` présente sur la vraie base
  (utilisée par le catalogue interne). Le lot A n'écrit que `Title` —
  `BookTitle` n'est jamais modifié. Conséquence possible : affichage
  incohérent `BookTitle`/`Title` après modification, non vérifiable sur une
  copie (section 7) ; à observer sur la vraie liseuse après activation.
- **`titleKana` / `attributionKana` / `seriesKana`** (colonnes d'affichage
  japonais) : jamais écrites. Pour un ouvrage japonais, une modification de
  `Title` sans mise à jour des colonnes `*Kana` pourrait affecter l'affichage
  — hors périmètre du lot A, documenté ici pour information.
- **`DateModified`** : jamais écrit par le mécanisme (le firmware seul le
  gère).

## 5. Colonnes obligatoires

Aucune colonne `NOT NULL` observée parmi les quatre écrites. Le mécanisme
n'écrit que des valeurs non nulles issues de la bibliothèque locale
(`Book.Title`/`Author` sont des chaînes jamais nulles ; `Series`/
`VolumeNumber` peuvent être vides — une valeur vide efface la colonne, ce
qui est le comportement voulu pour « retirer la série »). Les drapeaux
`NOT NULL` réels seront confirmés par `StudyWriteAnalysis` avant activation.

## 6. Risques liés à la synchronisation Kobo en ligne

- Une modification locale de `Title`/`Attribution`/`Series`/`SeriesNumber`
  peut être **écrasée ou signalée en conflit** par la synchronisation en
  ligne du firmware si l'ouvrage est acheté/téléchargé depuis le compte Kobo
  (les métadonnées « source » viennent alors du serveur). Ce comportement est
  celui du firmware, non contrôlable par KoboLibrary.
- Pour les ouvrages **sideloadés** (ajoutés par USB), les métadonnées
  affichées proviennent de la base locale : la modification est attendue
  stable. C'est le cas d'usage principal de KoboLibrary.
- KoboLibrary n'écrit jamais `___SyncTime`, `SyncConflictType` ni
  `ReadStateSynced` : il ne force jamais la résolution d'un sync. En cas de
  conflit détecté par le firmware, la restauration ciblée
  (`KoboContentWriter.RestoreColumns`) permet de revenir en arrière — et
  refuse d'écraser une colonne modifiée depuis (section « restauration » du
  rapport lot A).

## 7. Comportement après redémarrage et réindexation

- **Redémarrage** : les colonnes écrites sont des valeurs persistées dans la
  base SQLite ; un redémarrage de la liseuse ne peut pas les effacer (testé
  sur copie : `ValeursPersisteesApresReouvertureDeLaBase`).
- **Réindexation** : le firmware Kobo reconstruit son catalogue à partir de
  `content`. Une réindexation ne recopie pas les métadonnées depuis une
  source externe pour les ouvrages sideloadés. Testé sur copie simulée
  (modification de la progression + `VACUUM` complet :
  `PersistanceApresReindexationSimulee`) : `Title`/`Attribution` persistent.
- **Limite assumée** : le comportement exact du firmware après une
  réindexation réelle (rafraîchissement de l'affichage, gestion de
  `BookTitle`, recalcul éventuel de colonnes dérivées) **n'est pas
  vérifiable sur une copie** — il sera constaté sur la vraie liseuse après
  activation, avec sauvegarde vérifiée et restauration ciblée disponibles.

## 8. Garanties du mécanisme (`KoboContentWriter`)

Récapitulatif des garde-fous implémentés et testés (voir
`KoboLibrary.Tests/KoboWriteTests.cs`) :

1. **Liste blanche** de colonnes (section 1) — toute autre colonne refusée.
2. **Re-vérification du `ContentID`** avant écriture (section 2) : existence,
   `ContentType = '6'`, ISBN cohérent — sinon refus.
3. **Sauvegarde vérifiée obligatoire** (`KoboBackupService`) avant toute
   écriture : sans sauvegarde, aucune écriture.
4. **`PRAGMA integrity_check` avant et après** écriture.
5. **Nombre de lignes modifiées = 1 exactement**, sinon rollback complet
   (testé via trigger `RAISE(IGNORE)` : `NombreDeLignesInattenduProvoqueUnRollback`).
6. **Transaction avec rollback** sur toute erreur, y compris échec au milieu
   de l'instruction (testé via trigger `RAISE(ABORT)` :
   `EchecAuMilieuDeLaTransactionAnnuleLEcriture`) et déconnexion en cours
   d'opération.
7. **Journal local complet** (tables `KoboWriteBatches` /
   `KoboWriteJournal`, migration v9) : `ContentID`, anciennes/nouvelles
   valeurs par colonne, date, version `DbVersion`, identifiant de
   synchronisation, résultats des contrôles — écrit APRÈS le commit appareil,
   donc seulement pour les écritures réellement effectuées.
8. **Restauration ciblée** (`RestoreColumns`) : remet les valeurs d'avant
   KoboLibrary pour les colonnes demandées uniquement ; refuse une colonne
   dont la valeur actuelle diffère de celle écrite par KoboLibrary
   (modifiée depuis — jamais d'écrasement) ; la restauration est elle-même
   journalisée. Aucune restauration globale de la base n'est jamais émise.
9. **Aucune écriture si rien ne change** (diff local ↔ liseuse sur la liste
   blanche) : pas de sauvegarde, pas d'`UPDATE`, lot « succès — aucune
   modification nécessaire ».

## 9. Ce que cette analyse ne peut pas couvrir

- Drapeaux `NOT NULL` / clé primaire réels de chaque colonne de `content`
  (à confirmer par `StudyWriteAnalysis` à la prochaine connexion).
- Effets du firmware après une modification réelle de métadonnées
  (rafraîchissement affichage, `BookTitle`, colonnes dérivées).
- Comportement du sync en ligne du compte Kobo sur métadonnées modifiées.

Ces trois points sont reportés dans `docs/kobo-rapport-lot-a.md` (rapport
final, conditions d'activation) et seront constatés sur la vraie liseuse —
uniquement après validation explicite de l'utilisateur.