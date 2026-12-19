# Sauvegarde vérifiée et bases WAL — correction de KoboBackupService

**Date : 19 décembre 2026** — complète
`docs/kobo-validation-remplacement.md` (constat P-clean) et
`docs/kobo-writer-remplacement.md`.

## 1. Problème constaté

La validation locale (harnais `kobo-validation`, puis
`KoboRemplacementValidationTests.TestP_DiagnosticReadOnly...` et
`TestP_BackupIndependant...`) a montré qu'une connexion SQLite
**`Mode=ReadOnly`** ouverte sur une base en mode WAL **laisse des sidecars après
sa fermeture** :

- `KoboReader.sqlite-wal` : **0 octet** ;
- `KoboReader.sqlite-shm` : **32 768 octets** ;
- le fichier principal et son SHA-256 restent inchangés.

À l'inverse, une connexion **`Mode=ReadWrite` sans écriture** (aucun
`UPDATE`/`INSERT`/`DELETE`/PRAGMA modifiant), refermée proprement, ne laisse
**aucun sidecar** et ne modifie ni le SHA-256 ni le mtime du principal sur une
base WAL fermée propre.

`KoboBackupService` utilisait `Mode=ReadOnly` dans plusieurs chemins :

| Méthode | Connexion | Effet |
|---|---|---|
| `CreateVerifiedBackup` | source `Mode=ReadOnly` sur la base appareil | laissait `-wal` 0 o + `-shm` 32 Ko sur la source |
| `CreateVerifiedBackup` | vérification de la copie `Mode=ReadOnly` | pouvait laisser des sidecars à côté de la sauvegarde PC |
| `VerifyBackup` | `Mode=ReadOnly` sur la sauvegarde | pouvait laisser des sidecars à côté de la sauvegarde |
| `RestoreVerifiedBackup` | source sauvegarde et vérification destination `Mode=ReadOnly` | pouvait en laisser sur la sauvegarde et sur la copie restaurée |

`KoboBackupTests` existant (8 tests) travaille sur des bases synthétiques en
mode journal par défaut (`DELETE`) : ces tests ne pouvaient pas révéler le
problème. Sur la liseuse (firmware WAL, `journal=wal`), c'est précisément ce qui
s'était produit lors du diagnostic réel du lot A (§7.5 du
`kobo-rapport-lot-a.md` : sidecars `-wal` 0 o / `-shm` 32 Ko apparus après une
ouverture lecture seule).

## 2. Correction appliquée

### 2.1 `KoboConnectionManager.OpenForDiagnostics`

Ajout d'une méthode dédiée `OpenForDiagnostics(KoboDeviceInfo)` :

- `Mode=ReadWrite`, `Pooling=false`, `DefaultTimeout = WriteBusyTimeoutSeconds` ;
- mêmes contrôles et exceptions métier que les autres ouvertures
  (`EnsureDevicePresent`, `KoboDeviceAccessException`, puis
  `KoboDeviceDisconnectedException`) ;
- documentée « **ReadWrite sans écriture** » : ne jamais exécuter
  d'UPDATE/INSERT/DELETE ni de PRAGMA modifiant sur cette connexion ; réservée
  aux diagnostics, sauvegardes et vérifications qui ne doivent laisser aucun
  sidecar.

`OpenReadOnly` et `OpenForWrite` restent inchangées (les autres lectures de
l'application ne sont pas modifiées dans cette mission).

### 2.2 `KoboBackupService`

Toutes ses connexions de diagnostic/vérification utilisent désormais
`ReadWrite` sans écriture :

- `CreateVerifiedBackup` : source via `_connections.OpenForDiagnostics(device)` ;
  la vérification de la copie finale utilise `OpenLocalForDiagnostics(finalPath)`
  (`Mode=ReadWrite`, `Pooling=false`).
- `VerifyBackup` : ouverture de la sauvegarde via `OpenLocalForDiagnostics`.
- `RestoreVerifiedBackup` : source sauvegarde et vérification de la destination
  via `OpenLocalForDiagnostics`.
- `ComputeSha256` ouvre désormais le fichier avec
  `FileShare.ReadWrite | FileShare.Delete` (au lieu de `File.OpenRead`).
- `DeleteOwnFiles` supprime aussi les sidecars éventuels (`-wal`, `-shm`) des
  fichiers **créés par la méthode** (temporaire, copie finale) ; il ne touche
  jamais à une sauvegarde antérieure.
- La vérification de la copie est effectuée et la connexion refermée **avant**
  un éventuel nettoyage en cas d'échec (le fichier n'est pas encore tenu par
  notre propre connexion au moment du `DeleteOwnFiles`).

Le comportement fonctionnel, les messages français et le format du manifeste
(`FileName`, `Sha256`, `SizeBytes`, `CreatedAtUtc`, `DbVersion`,
`IntegrityResult`) sont inchangés. Le SHA de la sauvegarde n'est **jamais**
comparé à celui de la source (ils diffèrent par construction : le backup
reconstruit l'en-tête/la disposition des pages ; le manifeste compare le SHA
réel de la sauvegarde au SHA qu'il a enregistré).

## 3. Garanties démontrées par les tests synthétiques

Nouveaux tests `KoboLibrary.Tests/KoboBackupWalTests.cs` (3 tests), sur base
synthétique WAL (`KoboValidationSupport.CreerBase`, titre « La psy », signet et
mot) dans des dossiers temporaires `C:` uniquement :

1. `SauvegardeBaseWal_NeLaisseAucunSidecarEtSourceInchangee` :
   - `CreateVerifiedBackup` réussit, `Verified=true`, manifeste présent ;
   - source : snapshot avant/après **égal** (taille, SHA-256, identité, mtime,
     intégrité `ok`), aucun `-wal`/`-shm` ;
   - sauvegarde : fichier indépendant (identité différente), `integrity=ok`,
     titre « La psy », aucun sidecar ; SHA sauvegarde ≠ SHA source ;
   - manifeste : SHA = SHA réel de la sauvegarde, taille, `DbVersion` 176,
     intégrité `ok` ;
   - `VerifyBackup` : OK, SHA de la sauvegarde inchangé, aucun sidecar.
2. `RestaurationBackupWal_NeLaisseAucunSidecarSurCopieNiSurSauvegarde` :
   - `RestoreVerifiedBackup` vers une copie synthétique : succès, vérifiée,
     intégrité `ok`, titre « La psy », `Bookmark`/`WordList` identiques à la
     source, aucun sidecar sur la copie ;
   - sauvegarde d'origine : SHA inchangé, aucun sidecar, intégrité `ok`.
3. `SauvegardeApresLectureReadOnly_NettoieLesSidecarsSansModifierLaSource` :
   - une lecture `ReadOnly` préalable laisse `-wal` 0 o + `-shm` >0 (artefact
     reproduit) ;
   - `CreateVerifiedBackup` réussit, nettoie ces sidecars (aucun `-wal`/`-shm`
     restant), source au SHA/identité/taille/mtime inchangés, intégrité `ok`.

Les 8 tests existants `KoboBackupTests` restent verts (aucun modifié) et la
suite complète passe (voir `docs/kobo-writer-remplacement.md` §6).

## 4. Limites et points de vigilance

- **WAL avec transactions non checkpointées et aucun autre détenteur** (état de
  crash : `-wal` > 0, pas de `-shm`, aucune connexion ouverte) : ouvrir la base
  en `ReadWrite` déclenche la **récupération SQLite normale** ; à la fermeture
  de la dernière connexion, SQLite peut intégrer (checkpoint) les transactions
  committées dans le principal et supprimer les sidecars. Le principal est alors
  mis à jour (récupération, pas corruption) et aucun sidecar ne subsiste. Ce
  cas n'est pas un usage nominal de la sauvegarde : le **writer de remplacement
  refuse d'abord toute présence de sidecar** avant toute sauvegarde ; la
  validation réelle devra vérifier le comportement du firmware sur ce point.
- **Base détenue par Nickel** pendant la sauvegarde : notre connexion
  `ReadWrite` n'est pas la dernière à se fermer ; SQLite ne checkpointe pas et
  ne supprime pas les sidecars de Nickel (ils préexistaient). La sauvegarde
  reste cohérente via `sqlite3_backup` ; le writer refuse les sidecars.
- La correction a été validée sur NTFS `C:` (base synthétique). Comportement
  sur FAT32/USB MSC de la liseuse réelle **non testé** (aucun accès à `D:`) ;
  à confirmer lors du protocole de validation réelle.
- `KoboDatabaseInspector.Inspect(device)` utilise toujours `OpenReadOnly` (hors
  périmètre de cette correction) : une inspection lecture seule peut encore
  laisser `-wal` 0 o / `-shm` ; `CreateVerifiedBackup` sait désormais les
  nettoyer sur base fermée propre (test 3). Le writer de remplacement, lui,
  n'utilise jamais `ReadOnly` et refuse tout sidecar préexistant.
- Aucune modification sur une base réelle n'a été effectuée dans cette phase.
