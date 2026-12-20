# Writer de remplacement contrôlé (Phase 2) — architecture, étapes, garanties et limites

**Date : 19 décembre 2026** — prolonge
`docs/kobo-validation-remplacement.md` (commit `2ab130f`),
`docs/kobo-tests-automatises.md` (commit `344e697`) et
`docs/kobo-analyse-mecanisme-ecriture.md` (commit `e1c5fc8`).

> **Mise à jour du 20 décembre 2026 (compatibilité FAT32)** : l'identité de
> fichier **après** remplacement n'est plus une condition de réussite — elle
> est uniquement tracée dans les étapes (`Information identité : … information
> non bloquante`). Les contrôles post-remplacement ont été **renforcés** :
> taille, SHA-256, `integrity_check`, schéma `Known` + `DbVersion` explicites,
> ligne `content` attendue (colonnes modifiées et non concernées), `COUNT(*)`
> total et nombre de livres `ContentType='6'`, dumps `Bookmark`/`WordList`,
> `journal_mode`, absence de sidecars `-wal`/`-shm`/`-journal`, **re-vérification
> indépendante de la sauvegarde préopération** (fichier, manifeste,
> `VerifyBackup`, chemin distinct de la cible, absence de sidecars), puis
> re-contrôle du SHA-256/taille après diagnostic. L'absence de propriétaire
> Windows / de sidecar / de fenêtre stable reste un indice, pas une preuve de
> fermeture de Nickel. Les validations réelles sur la Clara BW n'ont pas été
> rejouées après cette adaptation.

**État de sécurité : `DeviceWritesAllowed` reste `false`. Le writer de
remplacement n'est câblé sur aucune interface (aucun bouton, aucune commande,
aucun appel depuis `MainWindow`/`KoboSyncWindow`) ; il n'est exercé que par les
tests synthétiques. Son implémentation ne vaut pas autorisation d'écriture sur
une liseuse réelle ; le protocole de validation réelle reste à exécuter.**

---

## 1. Architecture applicative

### 1.1 Contrat (adapté à une future couche MVVM)

Fichier `KoboLibrary/Services/Kobo/KoboReplacementContracts.cs` :

- `IKoboReplacementWriter` : interface unique
  `KoboReplacementOutcome ReplaceMetadata(KoboReplacementRequest request)`,
  destinée à un ViewModel (jamais à un accès direct de la vue).
- `KoboReplacementRequest(Book Book, KoboDeviceInfo Device)` : requête
  immuable, sans opération SQL ni accès fichier.
- `KoboReplacementOutcome` : `Success`, `SyncId`, `Message` (français),
  `ModifiedColumns`, `Steps` (trace complète des étapes), `BackupPath`,
  `FailureCode`, `FailureStep`.
- `KoboReplacementFailureCodes` : codes stables de refus (cible absente,
  sidecars, intégrité, snapshot, détenteur Windows, sauvegarde, manifeste,
  volume, copie de travail, cible modifiée, remplacement, vérification
  après, etc.).
- `KoboReplacementHookContext` (interne, visible uniquement de
  `KoboLibrary.Tests`) : contexte passé aux crochets de test injectés par les
  tests pour simuler les conditions de refus (jamais renseigné par
  l'application).

### 1.2 Implémentation

Fichier `KoboLibrary/Services/Kobo/KoboReplacementWriter.cs` :

- `KoboReplacementWriter : IKoboReplacementWriter` (classe étanche, sans état
  métier persistant ; sérialisation en processus par `SemaphoreSlim`).
- Dépendances injectées par constructeur :
  `KoboConnectionManager`, `KoboBackupService`, `KoboWriteJournalRepository`,
  `KoboSchemaAdapter`, `KoboDatabaseInspector` (les deux derniers optionnels
  avec valeurs par défaut).
- `AllowedColumns` = **la même liste blanche** que le lot A :
  `Title`, `Attribution`, `Series`, `SeriesNumber`.
- `SnapshotStabilityDelay` : délai entre les deux snapshots (défaut 1 s,
  réglable pour les tests).
- Crochets internes de test (`StageHook`, `SameVolumeOverride`) accessibles
  uniquement via `InternalsVisibleTo("KoboLibrary.Tests")` déjà présent dans le
  projet ; ils ne créent aucun contournement en production et ne sont jamais
  utilisés par l'application.

Fichier `KoboLibrary/Services/Kobo/KoboWindowsFileGuard.cs` (interne) :
- `CaptureSnapshot` : taille, SHA-256 (partage
  `ReadWrite | Delete`), identité de fichier (`GetFileInformationByHandle` :
  volume + index), mtime UTC, présence `-wal`/`-shm` — **sans ouvrir SQLite**.
- `FindProcessesUsing` : **Restart Manager** (`rstrtmgr.dll`) ; toute erreur de
  l'API est remontée pour provoquer un refus conservateur.
- `CanOpenExclusive` : ouverture `FileShare.None` (échoue si un handle Windows
  existe).
- `SameVolume` : comparaison des racines de volume.
- Limite rappelée dans le code : ces sondes ne voient que les handles Windows ;
  Nickel (firmware Linux) ne leur est pas visible.

### 1.3 Interaction avec les services existants

- `KoboConnectionManager` : ajout de `OpenForDiagnostics(device)`
  (`ReadWrite`, `Pooling=false`, sans écriture), utilisé par le writer et par
  `KoboBackupService` ; `OpenReadOnly`/`OpenForWrite` inchangées.
- `KoboBackupService` : corrigé pour les bases WAL (voir
  `docs/kobo-backup-wal.md`) — source `ReadWrite` sans écriture, ne laisse
  aucun sidecar ; le writer exige une sauvegarde `Success` + `Verified` +
  vérification indépendante du manifeste, de l'empreinte et de l'intégrité.
- `KoboWriteJournalRepository` : réutilisé sans changement de schéma (migration
  v9). `StartBatch` est appelé avant la sauvegarde (ou par `Fail` pour les
  refus précoces) ; `CompleteBatch` reçoit le statut, l'intégrité avant/après et
  le message contenant la trace complète des étapes et le motif de refus ;
  `AddEntry` enregistre une entrée par colonne après un remplacement réussi.
- `KoboContentWriter` **n'est pas modifié** : le lot A direct reste non activé
  et ne constitue pas le chemin de remplacement. Les lots B et C ne sont pas
  touchés.
- Aucune modification des vues/XAML/`MainWindow`/`KoboSyncWindow`/`App` : le
  writer n'est référencé par aucun fichier d'interface.

---

## 2. Déroulé du writer (correspondance avec les 18 exigences)

| # | Étape et comportement | Refus / code |
|---|---|---|
| 1 | **Validation requête/chemin/cible** : requête non nulle, `Device.DatabasePath` absolu, fichier existant, `Book.KoboContentId` renseigné | `requete-invalide`, `chemin-invalide`, `cible-absente` |
| 2 | **Sidecars** : si `-wal`, `-shm` ou `-journal` existe (même 0 o) **avant toute ouverture SQLite**, refus immédiat ; revérification après chaque diagnostic | `sidecars-presents` |
| 3 | **Diagnostics en ReadWrite sans écriture** : `_connections.OpenForDiagnostics(device)` + `KoboDatabaseInspector.Inspect(connection, null)` ; jamais `Mode=ReadOnly`. Vérification des sidecars après fermeture | `cible-absente`, `cible-inaccessible`, `integrite-en-echec` |
| 4 | **Intégrité SQLite + schéma** : `KoboSchemaAdapter` exige `Known` ; `PRAGMA integrity_check = ok` ; `DbVersion` présente > 0 ; mode journal relevé | `schema-incompatible`, `integrite-en-echec` |
| 5 | **Deux snapshots stables** : snapshot 1 (taille, SHA-256, identité, mtime UTC, sidecars absents), crochet de test interne éventuel, attente `SnapshotStabilityDelay`, snapshot 2 ; refus si l'un des champs diffère, si un sidecar apparaît ou si SHA/identité indisponible | `snapshots-instantanes`, `sidecars-presents` |
| 6 | **Détenteurs Windows** : Restart Manager sur la cible (API en erreur = refus) + ouverture exclusive (`FileShare.None`) ; refus si PID listé ou ouverture exclusive impossible. Contrôle répété juste avant le remplacement | `detenteur-windows` |
| — | **Vérification du livre** : lecture de la ligne `ContentID` avec `ContentType='6'` en RW sans écriture ; refus si absente, ISBN local et cible tous deux renseignés et différents, aucun changement nécessaire = succès sans sauvegarde ni remplacement (comme le lot A). Calcul du diff sur la liste blanche | `contenu-introuvable`, `isbn-different` |
| 7 | **Sauvegarde cohérente** : `KoboBackupService.CreateVerifiedBackup(device)` (SQLite Backup, source RW sans écriture, manifeste atomique) ; la sauvegarde est conservée, jamais supprimée par le writer | `sauvegarde-invalide` |
| 8 | **Vérification indépendante** : fichier de sauvegarde présent, manifeste présent (sinon `manifeste-absent`), `VerifyBackup` (SHA manifeste vs SHA réel de la sauvegarde + intégrité) ; le SHA de la sauvegarde n'est **jamais** comparé à celui de la source ; la ligne sauvegardée est relue et comparée à la cible ; aucun sidecar à côté de la sauvegarde | `manifeste-absent`, `sauvegarde-invalide` |
| 9 | **Copie de travail sur le même volume** : contrôle précoce `SameVolume` cible/travail ; fichier `KoboReader.sqlite.remplacement-<syncId>.tmp` dans le dossier de la cible ; copie par `sqlite3_backup` depuis une connexion RW sans écriture ; identité distincte de la cible exigée | `volume-different`, `copie-travail`, `sidecars-presents` |
| 10 | **Liste blanche + transaction** : sur la copie ouverte en RW, revérification de la ligne/du diff (refus si la cible a changé), lecture des colonnes et des tables `Bookmark`/`WordList`, une seule instruction `UPDATE content SET … WHERE ContentID = $id AND ContentType = '6'` dans une transaction ; `changed == 1` sinon rollback/refus | `cible-modifiee`, `mise-a-jour` |
| 11 | **Vérification des colonnes et tables** : relecture de la ligne après UPDATE ; toutes les colonnes non ciblées strictement identiques, colonnes ciblées aux nouvelles valeurs attendues, `COUNT(*) content` inchangé, dumps triés `Bookmark` et `WordList` identiques ; `PRAGMA integrity_check = ok` | `copie-travail` |
| 12 | **Consolidation** : `PRAGMA wal_checkpoint(TRUNCATE)` sur la copie de travail, fermeture propre, contrôle qu'aucun `-wal`/`-shm` ne subsiste, mode journal de la copie identique à celui de la cible (`wal` conservé) | `copie-travail` |
| 13 | **Dernière vérification avant remplacement** : cible existante, sidecars absents, aucun détenteur Windows (RM + exclusive), snapshot final strictement égal au snapshot initial (taille/SHA-256/identité/mtime/sidecars), copie de travail existante, sans sidecar, SHA-256/taille/identité inchangés depuis l'empreinte, même volume | `cible-modifiee`, `sidecars-presents`, `detenteur-windows`, `copie-travail`, `volume-different` |
| 14 | **Remplacement atomique unique** : `File.Move(workingPath, targetPath, overwrite: true)` — un seul appel ; échec (`IOException`/`UnauthorizedAccessException`) = refus, cible intacte | `remplacement-refuse` |
| 15 | **Aucun renommage ni suppression préalables** : jamais de `File.Move` de la cible, jamais de `File.Delete` de la cible, aucune copie par-dessus, aucun retrait de sidecar appareil | — |
| 16 | **Vérification après remplacement** : absence de `-wal`/`-shm`/`-journal`, **identité post-remplacement informative seulement** (FAT32 la change au move), taille et SHA-256 = empreinte finale, `integrity_check = ok`, schéma `Known` + `DbVersion` = valeurs d'avant, mode journal conservé, ligne `content` = état attendu (colonnes modifiées et non concernées identiques), `COUNT(*) content` et nombre de livres `ContentType='6'` inchangés, `Bookmark`/`WordList` identiques, aucun sidecar après le diagnostic, **sauvegarde préopération re-vérifiée** (fichier + manifeste + `VerifyBackup`, chemin ≠ cible), puis SHA-256/taille re-contrôlés après diagnostic | `verification-apres` |
| 17 | **Journalisation** : chaque étape exécutée est ajoutée à `Steps` et au message du lot `KoboWriteBatches` ; chaque refus ajoute `REFUS [code] (étape) : motif`, statut `echec`, intégrité avant si connue ; succès : statut `succes`, intégrité avant/après `ok`, une entrée `KoboWriteJournal` par colonne modifiée (ancienne/nouvelle valeur, `DbVersion`, `SyncId`) ; une panne de journal local est signalée dans le message sans masquer un échec ou un succès déjà acté | — |
| 18 | **Nettoyage** : en `finally`, suppression **uniquement** du fichier de travail créé et de ses éventuels `-wal`/`-shm`/`-journal` (jamais la cible, jamais la sauvegarde, jamais son manifeste, jamais un fichier préexistant). En cas d'échec après remplacement, la sauvegarde vérifiée reste intacte et restaurable | — |

### 2.1 Codes d'échec et messages

Tous les messages sont en français, préfixés `Refus (étape) : …` en cas de
refus ou décrivant le succès. Le `FailureCode` est destiné aux tests et à une
future couche MVVM ; `FailureStep` nomme l'étape (`validation-chemin`,
`sidecars`, `diagnostic`, `schema`, `integrite`, `snapshots`,
`detenteur-windows`, `verification-livre`, `sauvegarde`,
`verification-manifeste`, `verification-sauvegarde`, `copie-travail`,
`consolidation`, `etat-cible`, `remplacement`, `verification-apres`,
`journalisation`, `deconnexion`, etc.).

---

## 3. Garanties apportées

- **Aucune écriture directe sur la cible** : le fichier cible n'est jamais
  ouvert en écriture SQLite ; les seules opérations sur la cible sont des
  lectures `ReadWrite` sans écriture (diagnostics, snapshots, vérification
  après) et l'unique `File.Move(overwrite:true)` final. Toute modification de
  métadonnées est faite sur la copie de travail temporaire.
- **Aucun WAL externe laissé sur la cible** : consolidation `TRUNCATE` de la
  copie de travail, absence de sidecar contrôlée avant le move et après le
  remplacement ; mode journal préservé.
- **Refus conservateur** : sidecars, snapshots instables, détenteur Windows
  (Restart Manager ou ouverture exclusive impossible), erreur de diagnostic,
  sauvegarde/manifeste invalide, copie altérée, volume différent, cible
  modifiée par un tiers, base absente/corrompue, schéma inconnu/incompatible,
  ISBN différent, ContentID absent, nombre de lignes modifiées ≠ 1, échec du
  move, échec de la vérification après remplacement.
- **Réversibilité** : sauvegarde vérifiée (`KoboBackupService`, manifeste
  SHA-256 + intégrité) créée avant toute préparation de copie de travail et
  conservée ; le test de restauration depuis cette sauvegarde sur une copie
  synthétique vérifie l'ancien titre, l'intégrité, les tables `Bookmark` et
  `WordList` et l'absence de sidecars.
- **Préservation** : liste blanche stricte (`AllowedColumns`), vérification
  avant/après de toutes les colonnes de la ligne `content` (hors colonnes
  modifiées), du nombre de lignes `content` et des tables `Bookmark`/`WordList`
  sur la copie **et** après remplacement.
- **Journalisation** : trace des étapes + entrées par colonne, lots en échec
  et en succès dans `KoboWriteBatches`/`KoboWriteJournal`.
- **Testabilité sans affaiblir la production** : les injections de scénarios
  (`StageHook`, `SameVolumeOverride`) sont `internal` (visibles seulement de
  `KoboLibrary.Tests` via l'attribut `InternalsVisibleTo` existant) et ne sont
  jamais renseignées par l'application. Aucun chemin UI/ViewModel n'existe.

---

## 4. Limites connues (à ne pas transformer en garanties)

1. **Nickel reste invisible** : Restart Manager et l'ouverture exclusive ne
   voient que les handles Windows ; Nickel s'exécute dans le firmware Linux.
   Les snapshots stabilisés, l'absence de sidecars et le succès de l'ouverture
   exclusive sont des indices heuristiques, pas une preuve que Nickel a libéré
   la base. La fenêtre de course entre la dernière vérification et le move
   (TOCTOU) subsiste.
2. **Sémantique USB MSC/FAT32** : l'adaptation FAT32 est implémentée et
   couverte par des tests synthétiques (identité modifiée même contenu →
   succès ; identité différente source/ancienne destination → succès ; SHA
   incorrect, cible absente, tiers, sauvegarde invalidée, sidecar `-journal`
   → refus). Le comportement réel de `File.Move(overwrite:true)` sur le volume
   FAT32 de la liseuse, face à Nickel ou à une éjection USB, n'a pas été
   rejoué sur la Clara BW ; la fermeture de Nickel reste non démontrée.
3. **Échec de vérification après remplacement** : si un tiers altère la cible
   entre le move et la vérification (ou si le firmware agit), le writer
   retourne un échec `verification-apres` et **ne prétend pas au succès** ; la
   base cible peut être dans l'état altéré — la sauvegarde vérifiée conservée
   permet la restauration côpiée/globale (`KoboBackupService`) ; aucune
   restauration automatique de la liseuse n'est implémentée par ce writer.
4. **Pas de validation réelle** : aucune lecture ni écriture sur `D:` ; bases
   synthétiques petites (une ligne `content`, `Bookmark`, `WordList`) ; la
   corruption B-tree réelle de l'incident n'est pas reproduite.
5. **Sauvegarde WAL** : voir `docs/kobo-backup-wal.md` §4 (état de crash avec
   WAL non checkpointé : la connexion RW déclenche la récupération SQLite
   normale ; le writer refuse les sidecars avant toute opération).
6. **Pas de restauration ciblée automatique** : les entrées `KoboWriteJournal`
   sont écrites pour l'audit et une future restauration ciblée, mais
   `RestoreColumns` du lot A n'est pas adapté ici ; le test de restauration
   utilise `KoboBackupService.RestoreVerifiedBackup` sur une copie.
7. **Lots B/C interdits** : seules les quatre colonnes bibliographiques du lot A
   sont modifiables ; `ReadStatus`, progression, annotations, couvertures et
   cache restent hors périmètre.

---

## 5. Tests synthétiques ajoutés

Fichiers ajoutés (aucun test existant supprimé/modifié) :

- `KoboLibrary.Tests/KoboReplacementWriterTests.cs` — **16 tests** :
  1. `Nominal_Succes_PreserveColonnesEtTables_EtRestaurationDepuisSauvegarde` :
     succès complet, identité/SHA/intégrité/mode journal/colonnes non
     modifiées/`Bookmark`/`WordList`, manifeste et SHA sauvegarde ≠ SHA source,
     journal (lot + entrées + étapes), restauration sur copie synthétique sans
     sidecars.
  2. `Nominal_AucuneModificationNeNecessiteNiSauvegardeNiRemplacement`.
  3. `CibleOccupee_ParDescripteurBrut_RefusDetenteurWindows`.
  4. `CibleOccupee_ParConnexionSqliteIdle_RefusDetenteurWindows`.
  5. `SidecarsPresents_RefusAvantTouteOuvertureOuSauvegarde`.
  6. `SnapshotsInstables_RefusSansSauvegarde`.
  7. `SauvegardeInvalide_RefusEtCibleInchangee`.
  8. `ManifesteAbsent_RefusEtCibleInchangee`.
  9. `CopieTravailAlteree_RefusEtNettoyageTemporaire`.
  10. `ModificationTierceDeLaCible_RefusAuSnapshotFinal`.
  11. `VolumeDifferent_RefusSansSauvegarde`.
  12. `CibleAbsente_RefusJournalise`.
  13. `CibleCorrompue_RefusEtFichierInchange`.
  14. `EchecDuRemplacement_CibleIntacte_TemporaireNettoye`.
  15. `EchecVerificationPostRemplacement_RefusEtSauvegardeRestaurable`.
  16. `ContentIdIntrouvable_EtIsbnDifferent_RefusesSansSauvegarde`.
- `KoboLibrary.Tests/KoboBackupWalTests.cs` — **3 tests** (voir
  `docs/kobo-backup-wal.md` §3).
- Les **27 tests** de `KoboRemplacementValidationTests` (spec de
  non-régression A–H) restent verts sans modification ; les 8 tests
  `KoboBackupTests` et les 226 autres tests existants restent verts.

Chaque test de refus vérifie que la cible est préservée (SHA, identité, titre
ou absence de modification par le writer), que la sauvegarde éventuelle n'est
pas supprimée et que le lot journalisé est en `echec` avec la trace `REFUS`.

---

## 6. Résultats exacts de build et de tests

Environnement : Windows, .NET SDK 10.0.405, `net10.0-windows`,
`Microsoft.Data.Sqlite` 10.0.16, xUnit 2.9.2. Aucun accès `D:`/Kobo réelle.

| Commande | Résultat |
|---|---|
| `dotnet build KoboLibrary.sln` | **Réussi — 0 erreur, 0 avertissement** |
| `dotnet test KoboLibrary.Tests.csproj --no-build` (suite complète) | **272 tests réussis / 272**, 0 échec, 0 ignoré, ~33,5 s |
| Dont nouveaux : `KoboReplacementWriterTests` + `KoboBackupWalTests` | **19/19** réussis (16 + 3) |
| Dont non-régression : 253 tests précédents (dont 27 validation A–H, 8 backup, 226 historiques) | **253/253** réussis |

Journaux hors dépôt :
`C:\Users\giugr\AppData\Local\Temp\opencode\kobo-writer-build.txt` et
`kobo-writer-tests.txt`.

---

## 7. État de sécurité et conditions restant à valider

- `DeviceWritesAllowed` reste **`false`** : seule occurrence de code = champ
  `bool DeviceWritesAllowed` de `KoboSchemaAssessment`
  (`KoboSchemaAdapter.Assess` le renseigne toujours `false`) ; aucune autre
  occurrence dans le code applicatif (recherche vérifiée). Le writer contient
  uniquement des commentaires rappelant cet état.
- **Aucun chemin UI** : recherche `KoboReplacementWriter`/`IKoboReplacementWriter`
  dans `KoboLibrary` ne trouve que les fichiers du module Kobo
  (`KoboReplacementContracts.cs`, `KoboReplacementWriter.cs`) et aucune vue,
  fenêtre, `App.xaml.cs` ou ViewModel. `KoboSyncService.PushMetadata`,
  `KoboMetadataSynchronizer.Push` et `KoboCoverSynchronizer.Push` lèvent
  toujours `NotSupportedException` ; `KoboContentWriter` n'est pas modifié.
- Aucune modification des lots B/C ; aucun accès `D:` ni base réelle.
- **Conditions restant à valider sur la vraie Kobo avant toute écriture
  réelle** (aucune n'est satisfaite par cette phase) : validation explicite
  de l'utilisateur des rapports ; comportement réel du volume USB MSC/FAT32
  (sidecars, stabilité, ouverture exclusive, Restart Manager ou son absence,
  sémantique de `File.Move(overwrite:true)`, identité de fichier) ;
  absence de détenteur Nickel non prouvable depuis le PC ; protocole réel
  §10 du rapport d'analyse (un livre, `Title`, sauvegarde vérifiée,
  redémarrage physique, intégrité, 17 livres, progression/signets intacts,
  restauration disponible). **Aucune autorisation d'écriture réelle n'est
  donnée par ce document ni par le code.**
