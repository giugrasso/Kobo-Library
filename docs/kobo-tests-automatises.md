# Tests automatisés — portage de la validation A–H dans KoboLibrary.Tests

**Date : 19 décembre 2026** — prolonge
`docs/kobo-validation-remplacement.md` (commit `2ab130f`) et
`docs/kobo-analyse-mecanisme-ecriture.md` (commit `e1c5fc8`).

**Objet :** porter dans `KoboLibrary.Tests` les scénarios A–H et les protections
essentielles du harnais `kobo-validation`, avant toute implémentation
applicative.

**Périmètre respecté :**

- **Aucun fichier applicatif modifié** : `KoboContentWriter`,
  `KoboConnectionManager`, `KoboBackupService` sont inchangés.
- **`DeviceWritesAllowed` reste `false`** ; aucun writer de remplacement n'a été
  implémenté dans l'application.
- **Aucun accès à `D:` ni à une Kobo réelle** : toutes les bases sont
  synthétiques et créées dans des dossiers temporaires sur `C:`.
- Les seuls ajouts sont :
  - `KoboLibrary.Tests/KoboValidationTestSupport.cs` — support **interne de
    tests** (snapshots, sauvegarde, état de crash simulé, sondes
    identité/Restart Manager, pipeline de test `KoboValidationPipeline`) ;
  - `KoboLibrary.Tests/KoboRemplacementValidationTests.cs` — 20 méthodes de
    test, 27 cas xUnit (théorie de 8 variantes de refus incluse) ;
  - le présent document.
- Le `KoboValidationPipeline` est un **outil de test** vivant dans
  `KoboLibrary.Tests`, jamais référencé par `KoboLibrary`. Ce n'est pas le
  writer de remplacement ; il ne fait qu'exécuter le pipeline de test sur un
  fichier temporaire pour vérifier les garde-fous.

---

## 1. Architecture des tests et services réutilisés

- Projet `KoboLibrary.Tests` (xUnit 2.9.2, `net10.0-windows`), une classe de
  test `IDisposable` par fichier avec racine temporaire unique
  `kobolibrary-validation-tests-<guid>` nettoyée à la fin.
- **Réutilisés** :
  - `KoboDatabaseBuilder` : schéma synthétique Kobo (DbVersion 176, tables
    `content`, `Bookmark`, `WordList`, `DbVersion`, 19 colonnes de `content`) ;
    la base de test y ajoute un livre (`ContentID = 'x'`, titre « La psy »), un
    signet, un mot, `Series`/`SeriesNumber`, puis passe le fichier en mode WAL
    (en-tête persistant) et referme proprement.
  - `KoboConnectionManager.CheckIntegrity` : `PRAGMA integrity_check` via une
    connexion `ReadWrite` sans écriture (les diagnostics de test n'utilisent
    jamais `ReadOnly`, sauf le test P-clean qui prouve justement son effet).
  - `LibraryService.ComputeSha256` n'est pas utilisé pour les fichiers susceptibles
    d'être détenus (il ouvre avec `File.OpenRead`/partage `Read`, en conflit avec
    un détenteur SQLite) : le support de test calcule le SHA-256 avec partage
    `ReadWrite | Delete`, comme le harnais.
- **Non utilisé dans le pipeline de test** : `KoboBackupService` (qui reste
  couvert par les tests existants `KoboBackupTests`, sur bases en journal
  par défaut). Son ouverture source `Mode=ReadOnly` laisse des sidecars
  `-wal`/`-shm` après fermeture sur une base WAL (constat du rapport, reproduit
  par `TestP_BackupIndependant...` et `TestP_DiagnosticReadOnly...`) ; les tests
  de pipeline utilisent donc une sauvegarde `sqlite3_backup` depuis une source
  `ReadWrite` sans écriture, avec manifeste local, conformément aux corrections
  architecturales. Le service applicatif n'a pas été modifié.
- Les variantes de refus sont pilotées par une `[Theory]` sur le helper de test
  `KoboValidationPipeline` ; aucune n'écrit sur l'application ni sur `D:`.

---

## 2. Liste des tests portés

### 2.1 Scénarios A–H du rapport

| Rapport | Test(s) dans `KoboLibrary.Tests` | Vérifie |
|---|---|---|
| **A** | `TestA_EcritureDirecteAvecConnexionTenanteActive_PuisFermetureDerniereConnexion` | Deux connexions SQLite sur base WAL : tenant actif (sidecars 0 / >0), second écrivain committant `La psy [TEST]` → WAL non checkpointé, principal **inchangé**, tenant + nouveau lecteur voient la nouvelle valeur, `integrity_check=ok` ; copie du principal seul → « La psy » (transaction perdue) ; fermeture de la dernière connexion → sidecars disparus, SHA principal changé, valeur persistée |
| **B** | `TestB_RemplacementRenommageSuppressionRefusesQuandConnexionSqliteTientLaBase` | Connexion SQLite engagée : `File.Move` (renommage), `File.Replace`, `File.Move(overwrite:true)`, `File.Delete`, `Directory.Move` échouent (IOException/UnauthorizedAccessException) ; identité et SHA inchangés ; Restart Manager retourne le PID courant ; `OpenRead`/`Exclusive` refusés ; après fermeture plus aucun détenteur, `integrity_check=ok` |
| **C** | `TestC_DescripteurSurvitAuRenommage_EtEcrituresDivergentes` et `TestC_BaseRemplaceeMaisTenueSousAncienneIdentite` | Descripteur `FileShare.ReadWrite\|Delete` : renommage réussi, nouveau fichier sous le nom d'origine (identité différente), ancien objet conserve l'identité initiale ; écritures divergentes (marqueur dans l'ancien, absent du nouveau) ; Restart Manager voit le PID sur l'ancien chemin, pas sur le nouveau ; suppression différée réussie (`File.Exists=false`) mais descripteur toujours lisible ; cas base SQLite : nouvelle base `version-PC` valide, ancien objet corrompu par marqueur sans impact sur la nouvelle base |
| **D** | `TestD_BackupApiExclutTransactionNonCommitee` et `TestD_BackupSurLaConnexionEcrivainEchoueCode5` | `BackupDatabase` depuis une connexion séparée pendant une transaction ouverte → copie « La psy », `integrity=ok` ; après COMMIT → copie « non-commite », `integrity=ok` ; backup sur la connexion qui tient elle-même la transaction → `SqliteException` code 5 (`database is locked`) |
| **E** | `TestE_WalNonCheckpointeRecupereApresArretSimule` | État de crash simulé (principal inchangé + WAL commité sans `-shm`) : lecture ReadOnly → nouvelle valeur `ecrit-puis-tue`, intégrité ok, principal inchangé, WAL conservé ; réouverture ReadWrite sans écriture → valeur récupérée, sidecars supprimés, SHA principal changé |
| **F** | `TestF_CopieAvecOuSansWal_EtConsolidation` | Copie sans WAL → « La psy » ; copie avec WAL sans `-shm` → « dans-le-wal », `integrity=ok`, principal de la copie inchangé ; `PRAGMA wal_checkpoint(TRUNCATE)` → sidecars absents, valeur conservée, intégrité ok, SHA changé |
| **G** | `TestG_WalDuneLigneeReappliqueSurPrincipalDivergent` | Lignée 1 (WAL `lignee-1`), lignée 2 divergente (`lignee-2` + `VACUUM`, `integrity=ok`) ; réapplication du WAL lignée 1 : lecture ReadOnly → `lignee-1` puis réouverture RW → `lignee-1`, intégrité `ok`, principal changé, **lignée 2 silencieusement remplacée** (petite base : pas de corruption B-tree) |
| **H** | `TestH_PipelineNominal_ReussitEtVerifieIdentiteShaIntegriteColonnes`, `TestH_VariantesDeRefus_PreserventLaCible` (8 cas), `TestH_Refus_DiagnosticImpossible_CibleAbsenteOuCorrompue`, `TestH_Refus_VolumeTravailDifferentDeLaCible` | Pipeline en 12 étapes : préconditions, deux snapshots stables, sauvegarde vérifiée + manifeste, copie de travail indépendante, UPDATE liste blanche, colonnes non modifiées et `Bookmark`/`WordList` identiques, consolidation, empreinte, vérification finale, `File.Move` unique, post-vérification identité/SHA/intégrité/colonnes ; variantes de refus : cible non modifiée par le writer (voir §2.3) |

### 2.2 Connexions, WAL, ordres de fermeture, snapshots, sondes Windows

| Test | Vérifie |
|---|---|
| `TestO1_EcrivainFermeEnPremier_TenantPuisDerniereFermeture` | Écrivain fermé, tenant encore ouvert : WAL présent, principal inchangé ; fermeture tenant (dernière connexion) → WAL intégré, sidecars supprimés, SHA changé, valeur relue |
| `TestO2_TenantFermeEnPremier_EcrivainEncoreOuvertPuisFermeture` | Deux connexions engagées ; écrivain committe ; fermeture du **tenant d'abord** → WAL et principal inchangés (écrivain encore ouvert) ; fermeture écrivain → intégration, valeur relue |
| `TestO3_ArretSimuleDesDeuxConnexions_PuisReouverture` | État de crash sans `-shm` (deux connexions disparues) : réouverture ReadOnly lit la valeur, intégrité ok ; réouverture RW récupère |
| `TestP_DiagnosticReadOnlyLaisseSidecars_ReadWriteSansEcritureNenLaissePas` | `ReadOnly` + SELECT + integrity → `-wal` 0 o et `-shm` >0 laissés, SHA principal inchangé ; `ReadWrite` sans écriture → aucun sidecar, SHA/identité inchangés, snapshots égaux |
| `TestP_BackupIndependant_ShaDifferentDeLaSource_EtSidecarsSelonLeModeSource` | Backup source `ReadWrite` : aucun sidecar, source inchangée (snapshot égal), copie indépendante (identité différente), titre/intégrité ok ; **SHA backup ≠ SHA source** (jamais comparé comme condition) ; backup source `ReadOnly` : laisse sidecars (wal 0 o / shm >0) sur la source, SHA source inchangé, backup valide |
| `TestP_DetectionWindows_HandlesRestartManagerEtRenommage` | Fichier libre : RM vide, ouverture exclusive OK. Détenteur `FileShare.ReadWrite` : RM = PID courant, exclusion/exclusive/OpenRead/renommage/suppression refusés, `Open RW` réussit. Détenteur `FileShare.ReadWrite\|Delete` : renommage réussi, RM sur l'ancien chemin = PID, RM sur le nouveau chemin sans le PID, identité ancienne conservée, suppression différée, écriture dans l'ancien invisible du nouveau, **`Move overwrite` sur l'objet tenu échoue même avec Share.Delete**. Connexion SQLite engagée : RM = PID, OpenRead et exclusive refusés ; après fermeture RM vide, exclusive OK |
| `TestSnapshot_DeuxSnapshotsStables_PuisDetecteShaMtimeIdentiteSidecars` | Deux snapshots successifs égaux (taille, SHA, identité, mtime, sidecars, intégrité) ; modification de contenu → SHA différent ; modification mtime seule → mtime différent (SHA/taille/identité égaux) ; remplacement par fichier neuf → identité différente ; sidecar présent → signalé et intégrité non évaluée |

### 2.3 Variantes de refus du pipeline (théorie `TestH_VariantesDeRefus_PreserventLaCible`)

| Variante | Condition | Refus attendu | État de la cible vérifié |
|---|---|---|---|
| `detenu-sqlite` | connexion SQLite ouverte (idle, sans requête) avant la dernière vérification | détenteur Windows détecté (Restart Manager ou ouverture exclusive) | SHA, identité, titre « La psy », `integrity=ok`, aucun sidecar |
| `detenu-raw-rw` | `FileStream` `FileShare.ReadWrite` ouvert avant la dernière vérification | détenteur Windows détecté | idem |
| `detenu-raw-rwd` | `FileStream` `FileShare.ReadWrite\|Delete` ouvert | détenteur Windows détecté | idem |
| `sidecar-wal` | base préparée avec principal + WAL non checkpointé (sans processus vivant) | sidecar `-wal` présent (étape 1) | principal SHA/identité inchangés, `-wal` toujours présent, aucun backup créé |
| `sha-divergent` | modification de la cible par un tiers (`evolution-nickel`) après préparation de la copie de travail | snapshot final divergent | cible garde `evolution-nickel`, identité inchangée, `integrity=ok`, travail non déplacé |
| `backup-manifeste` | manifeste de sauvegarde non écrit | sauvegarde non vérifiée (manifeste absent) | cible strictement inchangée, travail non créé, sauvegarde présente sans manifeste |
| `travail-modifie` | copie de travail altérée (`X` ajouté après empreinte) | SHA copie de travail modifié | cible strictement inchangée, travail altéré non déplacé |
| `snapshot-instable` | cible modifiée entre les deux snapshots initiaux | snapshots instables | cible garde la modification du tiers, identité inchangée, `integrity=ok`, aucun backup créé |

Cas supplémentaires : cible absente ou corrompue (diagnostic impossible → refus,
cible intacte, aucun backup) ; volume de travail différent (gate de volume ou
vérification `DossierMemeVolume` — comparaison `C:` vs `Z:` en pur, et variante
avec fonction de volume niant l'égalité → refus avant toute sauvegarde, cible
strictement inchangée).

---

## 3. Tests non portés et justifications

| Élément du harnais `kobo-validation` | Statut | Justification |
|---|---|---|
| Sous-processus réels (`sqlite`, `raw`, `ecrire`, `lire`) et PIDs distincts | **Non porté tel quel** | Les tests xUnit utilisent des connexions/handles **dans le processus de test** ; Windows applique les mêmes règles de partage entre handles d'un même processus, et le Restart Manager retourne bien le PID courant (vérifié par les tests). Créer un exécutable auxiliaire de test n'était pas demandé ; le comportement multiprocessus (kill d'un processus) est remplacé par la construction de l'état de crash par copie principal + WAL (§3.1). |
| `kill` réel d'un processus écrivain pour laisser un WAL | **Remplacé** | `CreerEtatWalNonCheckpointe` copie principal + WAL pendant qu'une connexion tenante active empêche le checkpoint, puis referme ; l'état obtenu est équivalent octet pour octet à l'état « crash » sans `-shm` (WAL >0, principal inchangé, aucune connexion vivante). Limite : pas de `-shm` résiduel ni de verrou orphelin laissé par le noyau. |
| Matrice complète des 8 types de détenteurs (`sqlite-rw`, `sqlite-ro`, `sqlite-idle`, `sqlite-tx`, `raw-rwd-rw`, `raw-rw-rw`, `raw-none-rw`, `raw-rw-r`) | **Partiellement porté** | Les tests couvrent les états utiles aux protections : libre, `FileShare.ReadWrite`, `FileShare.ReadWrite\|Delete`, SQLite engagée (B/P), SQLite idle (variante `detenu-sqlite`), transaction ouverte avec backup sur la connexion écrivain code 5 (D). Non portés : détenteur brut `FileShare.None`, détenteur brut lecture seule, `sqlite-ro`/`sqlite-tx` isolés, sonde `LockFileEx`, sonde d'ouverture métadonnées accès 0, `BEGIN IMMEDIATE` busy_timeout 0. Ce sont des sondes de laboratoire documentées par le rapport ; les gardes retenues (Restart Manager, ouverture exclusive, sidecars, snapshot) sont testées. |
| Variante `detenu-*` du harnais testant l'échec direct de `File.Move` | **Déplacée** | Dans le pipeline corrigé, le détenteur est refusé **avant** le move par la dernière vérification (Restart Manager/ouverture exclusive) : c'est la correction architecturale demandée. L'échec direct de `File.Move(overwrite:true)` sur cible tenue est testé par B et `TestP_DetectionWindows...` (SQLite et `Share.Delete`). |
| Variante inter-volume réelle (harnais `H:`) | **Non portée** | `H:` était un partage réseau sur lequel SQLite ne s'ouvrait pas (`SQLite Error 526`) ; `D:` (Kobo) est interdit. Le gate de même volume est testé par comparaison de racines (`C:` vs `Z:`) et par injection d'un vérificateur niant l'égalité ; un vrai test sur volume amovible local reste à faire (voir §6). |
| Manifeste JSON du harnais réutilisant `KoboBackupService` | **Remplacé par équivalent de test** | `KoboBackupService` (inchangé) ouvre sa source en `ReadOnly`, ce qui laisse des sidecars sur base WAL ; le pipeline de test écrit un manifeste JSON simple (`sha256`, `taille`, `date_utc`) et vérifie l'intégrité de la copie. Les tests existants `KoboBackupTests` couvrent le service applicatif. |
| Mesures TSV exhaustives (`mesures.tsv`), chemins/PIDs/SHA de chaque étape | **Non porté** | Les tests asservissent les invariants utiles (identités, SHA, taille, mtime, sidecars, intégrité, colonnes, tables auxiliaires) par des `Assert` ; pas de fichier de mesures produit par la suite. |
| Tests sur la vraie Clara BW / Nickel / USB MSC / FAT32 | **Non porté (impossible en test local)** | Voir §6 : conditions restant à valider sur la Kobo réelle. |

---

## 4. Résultats d'exécution

Environnement : Windows, .NET SDK 10.0.405, `KoboLibrary.Tests` (`net10.0-windows`),
xUnit 2.9.2, `Microsoft.Data.Sqlite` 10.0.16. Aucun accès `D:`.

| Commande | Résultat |
|---|---|
| `dotnet build KoboLibrary.sln` | **Réussi** — 0 erreur, 0 avertissement |
| `dotnet test --filter "FullyQualifiedName~KoboRemplacementValidationTests"` | **27 cas réussis / 27** (20 méthodes, théorie de 8 variantes + 19 autres cas), 0 échec, 0 ignoré, ~3 s |
| `dotnet test KoboLibrary.Tests.csproj --no-build` (suite complète) | **253 tests réussis / 253**, 0 échec, 0 ignoré, ~33,3 s |

Détail : les 226 tests existants restent verts ; les 27 nouveaux cas
correspondent aux tests portés (aucun test supprimé ni modifié). Journal
d'exécution conservé hors dépôt :
`C:\Users\giugr\AppData\Local\Temp\opencode\kobo-tests-full.txt` et
`kobo-tests-build.txt`.

---

## 5. Différences avec le harnais initial

1. **Processus** : harnais = sous-processus réels avec PIDs distincts ;
   tests = handles/connexions dans le processus xUnit (mêmes règles de partage
   Windows ; Restart Manager voit le PID du testhost). Pas de kill réel :
   l'état de crash est construit par copie principal + WAL sans `-shm`.
2. **Pipeline** : le harnais orchestrateur `kobo-validation` est remplacé par
   `KoboValidationPipeline`, interne aux tests, qui intègre dès le départ les
   corrections architecturales :
   - diagnostics en `ReadOnly` **jamais utilisés** (sauf test P-clean qui prouve
     leur effet) : connexions `ReadWrite` sans écriture pour snapshots,
     intégrité, colonnes, backup ;
   - comparaison de la cible à son **snapshot** (jamais au SHA de la sauvegarde,
     qui diffère par construction) ;
   - refus si sidecars `-wal`/`-shm`, si un détenteur Windows est détecté
     (Restart Manager ou ouverture exclusive) ou si le diagnostic échoue
     (cible absente/corrompue, erreur Restart Manager) ;
   - deux snapshots stables + dernière vérification juste avant remplacement ;
   - copie de travail sur le même volume que la cible ;
   - un **unique** `File.Move(..., overwrite: true)`, sans renommage ni
     suppression préalables ;
   - vérification systématique après remplacement (identité, SHA, intégrité,
     colonnes, sidecars).
3. **Variantes de refus** : le harnais testait `detenu-*` en tentant le move puis
   en constatant l'échec ; ici la dernière porte refuse **avant** le move
   (détenteur détecté), et l'échec direct du move est testé séparément (B/P).
4. **Schéma** : les tests utilisent le schéma `KoboDatabaseBuilder` (19 colonnes
   `content`, tables `Bookmark`/`WordList`) au lieu du schéma minimal à 7
   colonnes du harnais ; le pipeline nominal vérifie en plus que `Bookmark` et
   `WordList` sont inchangés. Les SHA déterministes du harnais ne sont pas
   utilisés comme constantes : les tests comparent avant/après.
5. **Sauvegarde/manifeste** : équivalent de test (backup RW sans écriture,
   manifeste JSON simple) au lieu de `KoboBackupService` (non modifié) ; le SHA
   du backup est vérifié dans le manifeste et n'est jamais comparé à la source.
6. **Volume** : pas de second volume local réel ; gate testé par racines
   (`C:`/`Z:`) et par fonction injectée.
7. **Sans `-shm` dans l'état de crash simulé** : les états E/F/G/O3 sont
   construits sans `-shm` (le harnais E après kill laissait un `-shm` de
   32 768 o) ; SQLite recrée le `-shm` à la réouverture, les valeurs et
   l'intégrité sont identiques.

---

## 6. Limites des tests Windows

- **Ce ne sont pas des tests de Nickel** : aucun processus Kobo, aucun montage
  USB MSC, aucune base réelle. Les handles testés sont des handles Windows
  locaux (NTFS `C:`), avec les règles de partage Windows ; Nickel (firmware
  Linux) n'est pas visible du Restart Manager ni de l'ouverture exclusive.
- **Pas de test sur FAT32/exFAT ni sur volume amovible** : les comportements de
  partage et de remplacement d'un fichier sur le volume de la liseuse peuvent
  différer ; le test inter-volume réel n'a pas été réalisé.
- **État de crash construit, non provoqué par un vrai kill** : absence de `-shm`
  résiduel et de verrous orphelins éventuels laissés par le noyau.
- **Restart Manager** : testé sur `C:` local et dans le processus de test ; son
  comportement sur `D:` et face aux processus hors Windows n'est pas couvert.
  Les événements entre la dernière vérification et le move restent une fenêtre
  de course (TOCTOU) non éliminée par les tests.
- **Pas d'antivirus/indexeur concurrent**, pas de coupure d'alimentation pendant
  le move, pas de volume réseau.
- **Base synthétique** : petite base (une ligne `content`, `Bookmark`,
  `WordList`), où G garde `integrity=ok` après réapplication d'un WAL
  divergent ; cela **ne prouve pas** l'absence de corruption B-tree sur la base
  réelle de 3,7 Mo / 2 329 lignes.
- **Pas de garantie firmware** : les tests ne transforment pas les constats de
  laboratoire en garantie que le firmware acceptera un fichier remplacé, ni que
  Nickel a libéré ses accès.

---

## 7. Conditions qui restent à valider sur une vraie Kobo

Avant toute écriture réelle et toute activation (`DeviceWritesAllowed=true`) :

1. **Validation utilisateur du rapport de validation** et du présent portage ;
   la suite de tests **ne vaut pas** autorisation d'écriture réelle.
2. **Comportement réel du volume de la liseuse** : mêmes constats de sidecars
   (`-wal`/`-shm`), stabilité SHA/mtime, ouverture exclusive, Restart Manager
   (ou constat de son absence) sur `D:` monté en USB MSC ; validation du
   `PRAGMA journal_mode` réel (WAL) sur la base de la Clara BW.
3. **Sémantique réelle de `File.Move(overwrite:true)`** via USB MSC quand
   Nickel détient la base (échec propre attendu, non démontré sur la liseuse) ;
   aucune garantie que le firmware applique les mêmes règles de partage que
   Windows.
4. **Diagnostic « base fermée »** : deux snapshots stables sur la vraie base
   (grandeur 3,7 Mo, modifications de Nickel/dates de lecture), absence de
   sidecars, et absence de détenteur ; limite reconnue : Nickel n'est pas
   observable depuis le PC.
5. **Sauvegarde sur la vraie base** avec la source `RW` sans écriture (ou
   nettoyage encadré) : vérifier qu'elle ne perturbe pas Nickel et qu'elle ne
   laisse aucun sidecar ; le service `KoboBackupService` actuel restant en
   `ReadOnly`, décider de son adaptation future (hors périmètre de cette
   mission, le service n'a pas été modifié).
6. **Protocole réel** (rapport d'analyse §10) : un seul livre, une seule
   colonne (`Title`), sauvegarde vérifiée préalable, redémarrage physique de la
   liseuse, contrôle de persistance, `integrity_check=ok`, 17 livres sideloadés,
   aucune perte de progression/signets/annotations, restauration ciblée/globale
   disponible, base corrompue éventuelle préservée comme preuve.
7. **Conditions toujours interdites** : pas de `ReadStatus` (lot C), pas de
   caches de couvertures, pas de modification firmware, respect de l'éjection
   USB.

---

## 8. Bilan final

- Le portage A–H + sondes Windows + snapshots + variantes de refus est
  **complet et vert** : 27 nouveaux cas, 253/253 tests de la suite, build
  complet sans erreur ni avertissement.
- Aucun writer applicatif n'a été ajouté ou modifié ; `DeviceWritesAllowed`
  reste `false` ; aucune écriture réelle sur la Kobo n'est autorisée par ce
  travail.
- **La suite de tests est suffisante pour commencer l'implémentation** du
  writer de remplacement contrôlé (Phase 2) comme base de non-régression et de
  spécification exécutable des garde-fous — dans le respect des conditions du
  §7. Elle **n'est pas suffisante** pour valider une écriture réelle sur la
  Clara BW ni pour activer `DeviceWritesAllowed` : cette validation reste
  conditionnée par le protocole réel et une décision explicite de
  l'utilisateur.
