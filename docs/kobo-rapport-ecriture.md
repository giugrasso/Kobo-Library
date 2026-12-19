# Rapport technique — préparation de la phase d'écriture Kobo

**Date : 19 décembre 2026** — prolonge `docs/kobo-rapport-schema.md`
(inspection du schéma réel, Clara BW, DbVersion 176).
**État : RIEN N'EST ACTIVÉ SUR LA LISEUSE.** `DeviceWritesAllowed` reste
`false` ; `KoboMetadataSynchronizer.Push`, `KoboCoverSynchronizer.Push` et
`KoboSyncService.PushMetadata` lèvent toujours `NotSupportedException`. Ce
rapport décrit les changements préparés à la suite d'une relecture technique
en 7 points, les risques résiduels et les tests effectués. L'activation de
la phase d'écriture n'interviendra qu'après validation explicite de
l'utilisateur.

---

## 1. Sauvegarde et WAL — garanties et limites (point 1)

**Décision : la copie de fichiers (principal + `-wal` + `-shm`) est
supprimée de `KoboConnectionManager`.** Une copie effectuée pendant que la
liseuse écrit n'est PAS cohérente, quel que soit le soin apporté aux
fichiers satellites : les trois fichiers ne sont pas figés atomiquement et
un checkpoint concurrent produit un état impossible à réparer. Ce repli
n'est jamais une garantie — il ne doit jamais être réintroduit.

Tableau des méthodes de lecture/snapshot, avec garanties et limites réelles :

| Méthode | Garantie | Limite |
|---|---|---|
| Ouverture directe `Mode=ReadOnly` + `Pooling=False` | SQLite lit la base telle qu'elle est à l'instant de l'ouverture, en appliquant lui-même le WAL (pages non checkpointées lues depuis `-wal`) | Si la liseuse écrit PENDANT la lecture, les pages peuvent mélanger deux états ; l'USB d'une liseuse Kobo peut refuser l'ouverture lecture seule quand `-wal`/`-shm` sont verrouillés. **Dans ce cas : interruption**, jamais de repli par copie |
| `sqlite3_backup` (API `BackupDatabase`) | Snapshot **cohérent** : WAL pris en compte par SQLite elle-même, copie page à page sous contrôle. SEULE méthode de snapshot approuvée (`KoboBackupService`, sauvegardes datées et vérifiées) | Suppose que la connexion source puisse s'ouvrir — si l'ouverture échoue, le snapshot est impossible et l'opération est interrompue |
| Copie `File.Copy` de principal + `-wal` + `-shm` | **AUCUNE** | REFUSÉE et supprimée du code. Voir ci-dessus |

Comportement en cas d'échec d'ouverture : nouvelle exception
`KoboDeviceAccessException` (même famille que
`KoboDeviceDisconnectedException`) — message français explicite, opération
interrompue, aucune copie de repli produite, aucune tentative en boucle.
`KoboBackupService` rattrape cette exception, supprime la sauvegarde
partielle qu'il avait créée (la sienne uniquement) et retourne un échec
sans l'annoncer comme valide.

## 2. Conflits de progression et d'annotations (point 2)

**« Le plus récent gagne » à l'aveugle est abandonné.** La politique de
résolution est pure (`KoboReadingPolicy`, testée sans périphérique) :

| Situation | Décision | Effet |
|---|---|---|
| Première importation, date appareil fiable | `Applied` | Valeur importée |
| Première importation, date appareil absente/invalide | `Uncertain` | Importée mais signalée `uncertain` + conflit enregistré |
| Date appareil strictement plus récente (comparaison fiable) | `Applied` | Valeur appareil appliquée, conflits du type levés (`resolved = 1`, consultables) |
| Date appareil plus ancienne | `Conflict` | **Valeur stockée conservée**, conflit enregistré |
| Date absente/invalide des DEUX côtés, ou dates égales avec valeurs différentes | `Uncertain` | **Valeur stockée conservée**, conflit enregistré |

Règles dérivées :

- **Horodatages fiables uniquement** : `TryParseKoboDate` accepte seulement
  les formats OBSERVÉS sur la vraie base — ISO 8601 UTC avec `Z`
  (`content.DateLastRead`), roundtrip « O » (horodatages applicatifs) et
  SQLite `yyyy-MM-dd HH:mm:ss[.fff]` (`Bookmark.DateModified`). Toute autre
  forme (`31/12/2026`, texte libre…) = non fiable, jamais devinée.
- **Origence et dates conservées** : chaque état/annotation porte
  `device_updated_at` (date liseuse), `imported_at` (date locale) et
  `first_seen_at` (première détection) ; les valeurs locale et appareil sont
  toutes deux enregistrées dans la table des conflits.
- **Table `KoboSyncConflicts`** (migration v8) : `content_id`, `book_id`,
  `kind`, `title`, `local_value`, `device_value`, `local_date`,
  `device_date`, `reason`, `detected_at`, `resolved`. Types de conflits
  (`KoboConflictKinds`) : `progression`, `annotation`, `lien`,
  `coherence`. Rien n'est effacé : un conflit résolu reste consultable.
- `KoboReadingState` gagne `sync_status` (`synced` / `conflict` /
  `uncertain`), `conflict_reason`, `first_seen_at`.
- **UI** : les conflits sont présentés à l'utilisateur (`KoboSyncWindow`,
  ligne « ⚖ Conflit — … »), jamais résolus automatiquement ; l'historique
  journalise les conflits (statut `warning`).

## 3. Identification local ↔ liseuse — matcher v2 (point 3)

`KoboBookMatcher` réécrit ; seuil d'auto-lien relevé de 80 à **90** :

| Critère | Score | Effet |
|---|---|---|
| Identifiant Kobo (`KoboContentId`) déjà connu sur l'ouvrage | 100 | **Le lien existant fait foi — jamais relinké**, même si un autre candidat semble meilleur |
| ISBN identique des deux côtés (comparaison `IsbnKey` : chiffres + X, ponctuation ignorée) | 100 | Auto-lien |
| ISBN différents des deux côtés | 40 | **Suggestion uniquement — « édition différente »** : jamais d'association automatique, même si titre et auteur correspondent |
| Nom de fichier identique (base de nom, collision absente des DEUX côtés) | 90 | Auto-lien |
| Nom de fichier identique mais collision de base de nom (plusieurs fichiers localisés ou appareil portant le même nom) | 85 | Suggestion uniquement |
| Titre + auteur normalisés identiques | 80 | **Suggestion uniquement** — deux ouvrages distincts peuvent porter le même titre/auteur ; aucune association définitive sans garantie supplémentaire |
| Titre seul | 50 | Suggestion |

Garanties supplémentaires :

- **`.kepub.epub` ET `.epub` gérés des deux côtés** : `FileNameStem`
  (ContentID appareil) et `LocalFileNameStem` (fichier local) retirent
  l'extension dans l'ordre « `.kepub.epub` » puis « `.epub` » — un fichier
  importé tel quel (`Mon livre.kepub.epub`) se compare au ContentID
  sideloadé d'un autre (`Mon livre.epub`).
- **Collision croisée** : deux ouvrages locaux revendiquant le même livre
  de la liseuse → tous les liens automatiques de ce groupe sont déclassés
  en suggestions (« collision … association manuelle requise »).
- **Garde de conservation du lien** (`KoboSyncService`) : si un auto-lien
  propose un `ContentID` différent de l'identifiant Kobo déjà connu, le lien
  existant est conservé et un conflit de type `lien` est enregistré et
  présenté — jamais de relinkage silencieux.

## 4. Valeurs ReadStatus (point 4) — lacune documentée

Faits observés sur la vraie base (19/12/2026) : **seule la valeur `0` a été
relevée**, sur des livres à 0 % de progression (non lus). Aucun autre
couplage ReadStatus ↔ `___PercentRead` n'est observé, donc :

- **aucune table de correspondance n'est inventée** : la valeur `0` est
  traitée comme « non commencé » (seul cas étayé) ; toute autre valeur sera
  importée telle quelle, sans interprétation ;
- la cohérence ReadStatus ↔ `___PercentRead` est **signalée, jamais
  corrigée** (`KoboReadingPolicy.CheckCoherence`) : `percentRead ≥ 100` avec
  `ReadStatus = 0`, ou `percentRead = 0` avec `ReadStatus ≠ 0`, lèvent un
  avertissement « incohérence apparente, à vérifier » + conflit de type
  `coherence`. Les valeurs sont conservées intactes ;
- le harnais de diagnostic (`kobo-diag`) comporte maintenant
  `StudyReadStatus` : distribution complète ReadStatus (livres
  ContentType = 6), min/max de progression par valeur, échantillons des
  livres avec progression réelle — à rejouer à la prochaine connexion de la
  liseuse pour compléter l'observation.

**Lacune résiduelle assumée** : tant que seule la valeur 0 est observée,
toute écriture future de ReadStatus sur la liseuse est interdite (batch C,
plus bas).

## 5. Annotations — préservation intégrale (point 5)

- Les colonnes `Hidden` et `VolumeID` de `Bookmark` sont désormais lues
  (défensivement, via `PRAGMA table_info`) et **préservées telles quelles**
  dans `KoboAnnotations` (colonnes `hidden`, `volume_id`, migration v8) —
  un signet masqué sur la liseuse reste masqué, un `VolumeID` distinct du
  `ContentID` n'est jamais reconstruit ni deviné.
- Conservation testée : `BookmarkID`, `VolumeID`, `ContentID`, position
  (`StartContainerPath`, `StartOffset`), `Type`, citation, note, couleur,
  dates. Un signet masqué avec `VolumeID` distinct est couvert par un test
  dédié (`SignetMasqueConserveHiddenEtVolumeId`).
- **Aucun DELETE n'est jamais émis** vers la liseuse ni vers la base locale
  pour les annotations : un livre déplacé, renommé ou ré-importé ne perd
  aucune annotation (clé = `BookmarkID` de la liseuse).
- Politique de dates identique à la progression (section 2) : annotation
  appareil plus ancienne → version stockée conservée + conflit `annotation`.
- Les tests couvrent des bases synthétiques avec signets, surlignages,
  annotations et signets masqués (`KoboDatabaseBuilder.AddBookmark` avec
  paramètres `hidden` et `volumeId`).

## 6. Couvertures — étude, aucune écriture (point 6)

Faits observés sur la vraie base (rappel du rapport schéma + inspection) :

- Tables existantes : `shortcover_page`, `volume_shortcovers` (avec index
  `volume_shortcovers_shortcoverId`) ; **aucune table `image`** ;
- `content.ImageId` = GUID (observed) ; `ShortCoverKey` = NULL ;
  `NumShortcovers` = 0 ; `ImageUrl` = NULL sur les échantillons sideloadés ;
- les caches d'images vivent sous `.kobo` sur la clé (à recenser précisément
  à la prochaine connexion).

**Décision : aucune écriture n'est activée sur les caches de couvertures ni
sur ces tables.** Une écriture en base ne garantit pas le rafraîchissement
de l'affichage sur l'appareil : le firmware possède sa propre chaîne de
rafraîchissement (ImageId/ImageUrl côté base, caches gérés par lui). Le
harnais `StudyCovers` recense à la prochaine connexion : tables et colonnes,
nombre de lignes, échantillons, agrégats `content` (ImageId/ShortCoverKey/
NumShortcovers/ImageUrl non vides) et fichiers image sous `.kobo` — avant
toute décision d'écriture (batch B).

## 7. Lots d'écriture prévus — A, B, C (point 7)

Chaque lot aura ses tests dédiés, sa sauvegarde vérifiée et son rollback.
**Aucun n'est activé.** L'ordre de validation commence par les tests sur une
copie de la vraie base (`Samples/kobo/KoboReader.sqlite`, ignoré par Git,
copié via `sqlite3_backup` vérifié par le harnais en mode `--copier` ;
`KoboRealDatabaseTests` le teste en lecture seule et vérifie le SHA-256
avant/après ; il passe silencieusement si la copie est absente).

| Lot | Périmètre | Préconditions | Risques résiduels |
|---|---|---|---|
| **A — métadonnées bibliographiques** | Écriture de titre/auteur/série corrigés dans `content` (colonnes observées), jamais de suppression | Validation de ce rapport ; sauvegarde vérifiée avant ; `integrity_check` avant/après ; transaction avec rollback ; conflit de lien résolu côté utilisateur | Colonnes à synchronisation interne inconnues (`___SyncTime`, `SyncConflictType`…) : l'écriture pourrait être annulée par le sync firmware Kobo |
| **B — couvertures** | Envoi d'une couverture vers la liseuse | Étude `StudyCovers` complétée sur la vraie base ; chaîne de rafraîchissement du firmware identifiée | Cache `.kobo` non documenté ; affichage possibly non rafraîchi sans action firmware |
| **C — données de lecture** | Écriture de progression/ReadStatus vers la liseuse | Distribution ReadStatus observée au-delà de la valeur 0 (harnais) ; règle de conflit validée côté utilisateur | ReadStatus non documenté au-delà de 0 (section 4) — écriture interdite tant que la lacune n'est pas comblée |

Procédure commune à chaque lot : détection périphérique → `integrity_check`
→ sauvegarde datée et vérifiée → écriture en transaction (rollback en cas
d'échec) → `integrity_check` après → SHA-256 de contrôle → journalisation
dans l'historique. Déconnexion en cours d'opération = interruption propre,
jamais de reprise en boucle.

## 8. Tests effectués (à ce jour)

- **196/196 tests passent** (`dotnet test`), build applicatif 0 erreur /
  0 avertissement. Couverture de la présente phase :
  - `KoboReadingPolicyTests` (pur) : formats d'horodatages acceptés/refusés,
    toutes les décisions d'import (première importation, plus récente, plus
    ancienne, dates invalides, égalité), cohérence ReadStatus ↔ progression ;
  - `KoboSyncTests` : date appareil invalide (rien n'est écrasé), annotation
    appareil plus ancienne (version stockée conservée + conflit), signet masqué
    (`Hidden`/`VolumeID` préservés), incohérence signalée sans correction,
    identifiant Kobo connu jamais relinké (conflit `lien` enregistré),
    idempotence, historique ;
  - `KoboBookMatcherTests` (pur, v2) : ISBN identique, fichier `.kepub.epub`
    local ↔ `.epub` appareil, titre+auteur réduit en suggestion, éditions
    différentes, collisions de noms, collision croisée, identifiant connu
    conservé, égalité de candidats, normalisations ;
  - `BookRepositoryTests` / `SettingsRepositoryTests` : migration v8
    (version 8, table `KoboSyncConflicts`, colonnes `sync_status`,
    `conflict_reason`, `first_seen_at`, `hidden`, `volume_id`) ;
  - `KoboRealDatabaseTests` : lecture seule sur copie de la base réelle +
    SHA-256 inchangé (ignoré tant que la copie est absente).
- Bug trouvé et corrigé en cours de route : réutilisation d'une
  `SqliteCommand` déjà exécutée avec paramètres liés (`ResolveConflicts`) →
  « Must add values for the following parameters » ; corrigé par commande
  dédiée, reproduit puis validé hors application.
- Harnais de diagnostic `kobo-diag` (hors dépôt) : compilation vérifiée ;
  études ReadStatus/couvertures prêtes pour la prochaine connexion ; mode
  `--copier` (sqlite3_backup vérifié → `Samples/kobo/`).

## 9. Ce qui reste à faire avant toute écriture sur la liseuse

1. **Validation explicite de l'utilisateur** de ce rapport ;
2. Reconnexion de la liseuse : rejouer `kobo-diag` (distribution ReadStatus,
   étude couvertures) et `--copier` (fixture `KoboRealDatabaseTests`) ;
3. Compléter la table de correspondance ReadStatus avec les valeurs
   réellement observées — jamais devinées ;
4. Activer le lot A (métadonnées), tester sur copie, puis sur liseuse avec
   sauvegarde vérifiée ; lots B et C ensuite, dans l'ordre.

Tant que ces étapes ne sont pas faites, `DeviceWritesAllowed` vaut `false`
et toute tentative d'écriture lève `NotSupportedException`.