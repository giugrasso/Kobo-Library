# Validation physique Kobo Clara BW — Phase 3A (volume USB, fichiers temporaires, observation)

**Date : 19 décembre 2026.** Mission de mesures réelles sur la Kobo Clara BW
connectée en USB, sans aucune écriture dans `KoboReader.sqlite` ni dans ses
sidecars, sans sauvegarde applicative sur la base réelle, sans lancement du
writer et sans activation de `DeviceWritesAllowed`.

**Résumé du résultat :** la mission est **réussie** — mesures réelles et
reproductibles obtenues sur le volume de la Clara BW. **Elle ne conclut
aucune sécurité de remplacement de `KoboReader.sqlite`** : au contraire, elle
révèle (1) que le volume est en **FAT32** et que l'identité de fichier y change
lors d'un renommage et d'un `File.Move(overwrite:true)`, ce qui ferait échouer
la vérification d'identité post-remplacement du writer actuel, et (2) que le
firmware **modifie lui-même la base à la reconnexion et au redémarrage**
(taille/SHA changés, sans sidecar laissé à l'observation).

Toutes les heures sont en **UTC** (heure locale = UTC+1). Les journaux complets
des outils temporaires (hors dépôt) sont dans
`C:\Users\giugr\AppData\Local\Temp\opencode\` :
`phase3a-phaseb-results.txt`, `phase3a-phasec-initial.txt`,
`phase3a-phasec-reconnect.txt`, `phase3a-phasec-reboot.txt`,
`phase3a-sqlite-analysis.txt`, `phase3a-sqlite-analysis-reconnect.txt`,
`phase3a-sqlite-analysis-reboot.txt`.

---

## 1. Identification du périphérique

Commande d'identification (lecture seule) exécutée à `2026-12-19T17:51:12+01:00` :

```powershell
Get-CimInstance Win32_DiskDrive | Select Index, Model, SerialNumber, InterfaceType, MediaType, PNPDeviceID
Get-CimInstance Win32_LogicalDisk | Select DeviceID, DriveType, FileSystem, VolumeName, VolumeSerialNumber, Size, FreeSpace
Get-Content -LiteralPath 'D:\.kobo\version' -Raw
```

| Élément | Valeur observée |
|---|---|
| Disque USB | Index `1` — **`Linux File-Stor Gadget USB Device`** |
| Numéro de série disque | **`P365692007761`** |
| Interface / média | `USB` / `Removable Media` |
| Taille disque | `13 250 926 080` octets |
| PNPDeviceID | `USBSTOR\DISK&VEN_LINUX&PROD_FILE-STOR_GADGET&REV_0409\P365692007761&0` |
| Lettre de volume | **`D:`** (constatée ; toujours réidentifiée après reconnexion et redémarrage — jamais supposée) |
| `DeviceID` logique | `D:` — `DriveType=2` (amovible) |
| Nom de volume | **`KOBOeReader`** |
| Numéro de série volume | **`386D48FB`** |
| Contenu `.kobo\version` | **`P365692007761,4.9.77,4.46.23852,4.9.77,4.9.77,00000000-0000-0000-0000-000000000395`** |
| Firmware | **4.9.77**, build **4.46.23852** — identifiant `P365692007761` identique au numéro de série du disque |

**Conclusion d'identification :** le volume FAT32 `KOBOeReader` monté sur `D:`,
série volume `386D48FB`, est bien la **Kobo Clara BW** de l'utilisateur
(firmware 4.9.77 / build 4.46.23852, série `P365692007761`). Aucune autre
lettre n'a été utilisée ; les contrôles après reconnexion et redémarrage ont
réidentifié le même périphérique par série disque/volume (voir §6).

---

## 2. Système de fichiers et caractéristiques du volume

| Caractéristique | Valeur |
|---|---|
| Volume | `KOBOeReader` (`D:\`) |
| Type de lecteur | `DriveType=2` — amovible |
| Système de fichiers | **FAT32** |
| Numéro de série volume | `386D48FB` |
| Capacité totale | **`13 244 137 472`** octets |
| Espace libre initial (Phase A, `16:51:35Z`) | **`13 181 886 464`** octets |
| Espace libre après reconnexion (`16:57:43Z`) | `13 181 845 504` octets (variation de 40 960 octets due à l'activité de la liseuse/reconnexion) |
| Espace libre après redémarrage (`18:00:09Z` local) | `13 181 845 504` octets |
| Disque | `Linux File-Stor Gadget USB Device`, série `P365692007761` |

Points notables observés lors de la Phase B (voir §5) : les fichiers
`File.GetLastWriteTimeUtc` sont arrondis à la **granularité 2 secondes** du
FAT32 (ex. écriture réelle à `16:53:40.785Z` → `LastWriteTimeUtc`
`16:53:42.000Z`) ; `GetFileInformationByHandle` fournit bien une identité pour
les fichiers (volume `386D48FB` + index), mais pas pour le répertoire de test
avec l'ouverture métadonnées accès 0 / partage 7 (`CreateFileW=5`, accès
refusé).

---

## 3. État initial de la base et des sidecars

Base `D:\.kobo\KoboReader.sqlite` (lecture des métadonnées uniquement, aucun
SQLite ouvert) :

| Attribut | Valeur initiale (`2026-12-19T16:51:35Z`) |
|---|---|
| Existence | oui |
| Taille | **`3 789 824`** octets |
| SHA-256 | **`E45CBC1979068AD92EE7F5146B68860A8CFACBD87D66E157E5BEDDD16226CA80`** |
| Dernière modification (UTC) | **`2026-12-19T14:33:24.0000000Z`** |
| Création (UTC) | **`2026-12-19T14:33:25.0000000Z`** |
| Attributs | `Archive` (32) |
| `KoboReader.sqlite-wal` | **absent** (non ouvert) |
| `KoboReader.sqlite-shm` | **absent** (non ouvert) |
| `KoboReader.sqlite-journal` | **absent** (non ouvert) |
| Fichiers de sauvegarde existants sur le volume | aucun fichier de sauvegarde de `KoboReader.sqlite` trouvé à la racine (aucun touché) |

Le SHA-256 initial est **identique à celui de la sauvegarde vérifiée d'avant
écriture du 19/12/2026** (`E45CBC19…CA80`) et à la base restaurée après
l'incident : la base est dans l'état sain restauré. Aucun sidecar n'existe à
l'état initial : les tests de remplacement ne sont pas bloqués par un sidecar.

---

## 4. Résultats des snapshots (Phase A)

Deux relevés espacés d'un peu plus de 10 secondes, hashés par `Get-FileHash`
(ouverture Windows en lecture, aucune ouverture SQLite, aucun sidecar créé) :

| Mesure | Début UTC | Fin UTC | Taille | SHA-256 | LastWriteUtc | Sidecars |
|---|---|---|---|---|---|---|
| **1** | `2026-12-19T16:51:35.9168330Z` | `2026-12-19T16:51:36.1263470Z` | `3 789 824` | `E45CBC19…CA80` | `2026-12-19T14:33:24.0000000Z` | wal/shm/journal absents |
| **2** | `2026-12-19T16:51:46.2682322Z` | `2026-12-19T16:51:46.2762323Z` | `3 789 824` | `E45CBC19…CA80` | `2026-12-19T14:33:24.0000000Z` | wal/shm/journal absents |

Comparaison : `SHA_identique=True`, `Taille_identique=True`,
`Mtime_identique=True`, `EspaceLibre_identique=True`. La base est stable sur
l'intervalle de 10 s ; aucun sidecar n'existe.

Après la Phase B (fichiers temporaires uniquement, base jamais ouverte), contrôle
à `16:53:52Z` : taille `3 789 824`, SHA `E45CBC19…CA80`, mtime
`14:33:24Z`, sidecars absents — la base réelle est **inchangée** par la Phase B.
Une copie locale cohérente a été réalisée à `16:54:20Z` (§7).

---

## 5. Résultats des tests temporaires (Phase B)

Répertoire dédié créé hors `.kobo` :
`D:\KoboLibraryValidation-Phase3A-20261219-165339` (unique, créé par le
harnais, supprimé en fin de test). Harnais console .NET 10 temporaire hors
dépôt (`C:\Users\giugr\AppData\Local\Temp\opencode\phase3a-probe`, **sans
référence SQLite**). Volume au début : `KOBOeReader`, FAT32, `DriveType=2`,
total `13 244 137 472`, libre `13 181 886 464`, `IsReady=true`.

Début `2026-12-19T16:53:40.6851363Z`, fin `2026-12-19T16:53:40.8563725Z`.
Toutes les opérations ci-dessous portent uniquement sur les deux fichiers de
test créés dans ce répertoire (jamais `KoboReader.sqlite` ni ses sidecars).

### 5.1 Création des deux fichiers

| Fichier | Contenu initial documenté | Taille | SHA-256 | Identité | LastWriteUtc | CreationUtc |
|---|---|---|---|---|---|---|
| `phase3a-A.txt` | `KOBO-PHASE3A\|FICHIER=A\|ETAPE=INITIAL\|UTC=2026-12-19T16:53:40.7448573Z\|MARQUEUR=A-INITIAL` | 88 | `9b0a9b3ac19bbb2e444773283f70be6da063fbbf742106d3a2441af254364dae` | `386D48FB:0000000001D82860` | `16:53:42.000Z` (arrondi FAT32) | `16:53:40.740Z` |
| `phase3a-B.txt` | `KOBO-PHASE3A\|FICHIER=B\|ETAPE=INITIAL\|UTC=2026-12-19T16:53:40.7448573Z\|MARQUEUR=B-SOURCE` | 87 | `41152595e83fe1f79c22a190b6871d18250d373ac9993b822a86559cf9999210` | `386D48FB:0000000001D828A0` | `16:53:42.000Z` (arrondi FAT32) | `16:53:40.770Z` |

Création du répertoire : **OK** (identité répertoire non lisible via la sonde
métadonnées : `ERR:CreateFileW=5`).

### 5.2 Lecture et écriture sur A

- Ouverture `FileStream(Open, ReadWrite, FileShare.None)` : succès ;
  lecture initiale = contenu A initial ; écriture de **54 octets** ajoutés :
  `|ECRITURE-A|UTC=2026-12-19T16:53:40.7859687Z|OCTETS=OK` ; `Flush(true)` ;
  taille après = **142 octets** ; relecture via le même flux puis après
  fermeture (`File.ReadAllText`) = contenu complet attendu. **Résultat : OK,
  aucune exception.**
- A après écriture : taille `142`, SHA-256
  `30d4394fee7030fdda4f7b5fdb056c8f9360ed22a736eceb526f0693049defaa`,
  identité **inchangée** `386D48FB:0000000001D82860`, mtime `16:53:42Z`.

### 5.3 SHA-256

- A : `30d4394fee7030fdda4f7b5fdb056c8f9360ed22a736eceb526f0693049defaa`
  (taille 142, identité `…2860`).
- B : `41152595e83fe1f79c22a190b6871d18250d373ac9993b822a86559cf9999210`
  (taille 87, identité `…28A0`).

### 5.4 Déplacement simple dans le même répertoire

`File.Move("phase3a-A.txt" → "phase3a-A-deplace.txt")` : **OK**, aucune
exception.

- Avant : A — taille 142, SHA `30d4394f…`, identité `386D48FB:0000000001D82860`.
- Après : source absente ; destination — taille 142, SHA `30d4394f…` (inchangé),
  contenu identique, `CreationTimeUtc` conservée `16:53:40.740Z`, mtime
  `16:53:42Z`, **identité `386D48FB:0000000001D82900`**.
- **`IdentiteConservee=false`** : sur FAT32, l'identité de fichier change au
  renommage/déplacement dans le même répertoire (contrairement à NTFS).

### 5.5 Remplacement `File.Move(source, destination, overwrite: true)`

Source = `phase3a-B.txt`, destination = `phase3a-A-deplace.txt` (existante).
**Résultat : OK**, aucune exception.

| Élément | Avant | Après |
|---|---|---|
| Destination (`A-deplace`) | taille 142, SHA `30d4394f…`, identité `386D48FB:0000000001D82900` | taille **87**, SHA **`41152595…9210`** (celui de B), identité **`386D48FB:0000000001D82960`** |
| Source (`B`) | taille 87, SHA `41152595…9210`, identité `386D48FB:0000000001D828A0` | **absente** (`File.Exists=false`) |

- Contenu final de la destination : exactement le contenu B attendu
  (`KOBO-PHASE3A|FICHIER=B|…|MARQUEUR=B-SOURCE`) — **conforme**.
- SHA final : `41152595e83fe1f79c22a190b6871d18250d373ac9993b822a86559cf9999210`
  — **conforme**.
- **Identité finale `…2960` ≠ identité destination avant `…2900` et ≠ identité
  source `…28A0`** : sur FAT32, le remplacement crée une nouvelle identité
  (ni conservation de la destination, ni transfert de l'identité de la source).

### 5.6 Nettoyage

Seuls les fichiers de test ont été supprimés : `A` et `B` déjà absents après
déplacement ; `phase3a-A-deplace.txt` supprimé (`ResteExiste=false`) ; le
répertoire vide `D:\KoboLibraryValidation-Phase3A-20261219-165339` supprimé.
Aucun résidu `KoboLibraryValidation*` à la racine `D:\` (vérifié après la
Phase B, puis en fin de mission).

**Note d'exécution :** un premier passage du harnais (répertoire
`…-165313`, `16:53:14Z`) a rapporté une erreur d'outil lors de la relecture
(`IOException 0x80070020`) parce que le harnais appelait `File.ReadAllText`
pendant que son propre `FileStream` était encore ouvert en `FileShare.None` ;
l'écriture avait bien abouti (142 octets). Le harnais a été corrigé (relecture
via le même flux puis après fermeture), le répertoire `…-165313` a été supprimé,
et le passage propre ci-dessus (`…-165339`) est le résultat retenu. Aucune
opération sur la liseuse n'était en cause.

---

## 6. Résultats Restart Manager et ouverture exclusive (Phase C)

Harnais temporaire `phase3a-probe` (aucun SQLite). Sur la base réelle :

- **Restart Manager** (`RmStartSession`/`RmRegisterResources`/`RmGetList`) sur
  `D:\.kobo\KoboReader.sqlite`.
- **Ouverture exclusive en lecture** : `new FileStream(path, FileMode.Open,
  FileAccess.Read, FileShare.None)` — aucun accès en écriture, aucun SQLite ;
  fermée immédiatement.
- Contrôle avant/après : taille, mtime, création, attributs, SHA-256, présence
  des sidecars.

### 6.1 Mesure initiale (`16:53:52Z`)

- Début `2026-12-19T16:53:52.1726762Z`, état avant `16:53:52.1949640Z` :
  taille `3 789 824`, SHA `E45CBC19…CA80`, mtime `14:33:24Z`, création
  `14:33:25Z`, Attributs `Archive`, sidecars absents.
- **Restart Manager** (`16:53:52.2416434Z`) : `Ok=true`, `Error=""`,
  **`Pids=[]` — `AUCUN_PID`**.
- **Ouverture exclusive en lecture** (`16:53:52.2483171Z`) : **RÉUSSIE**,
  `Length=3 789 824`, identité du handle
  `386D48FB:0000000003101300`.
- État après (`16:53:52.3503677Z`) : SHA, taille, mtime, création, attributs
  identiques, sidecars absents. Fin `16:53:52.3504494Z`.

### 6.2 Après éjection propre et reconnexion SANS redémarrage (`16:57:55Z`)

L'utilisateur a éjecté proprement via Windows puis débranché/rebranché sans
redémarrer la liseuse. Réidentification à `16:57:43Z` : même disque
`Linux File-Stor Gadget USB Device`, série `P365692007761`, volume `D:` FAT32
`KOBOeReader`, série `386D48FB`, `.kobo\version` inchangé (4.9.77 /
4.46.23852).

**La liseuse a modifié sa base lors de la reconnexion** :

- Avant reconnexion : taille `3 789 824`, SHA `E45CBC19…CA80`,
  mtime `14:33:24Z`, création `14:33:25Z`.
- Après reconnexion : taille **`3 826 688`** (+36 864 octets), SHA
  **`AEE037D961E63C091737F1E02A71D6BCB4ED014B9F3BCF1D3578F321AEE4C089`**,
  mtime **`2026-12-19T16:57:24.0000000Z`**, création
  `2026-12-19T16:57:25.0000000Z`, Attributs `Archive`, **sidecars absents**.
- Deux relevés stables à 10 s (`16:58:08.680Z` et `16:58:18.800Z`) : SHA,
  taille, mtime identiques, sidecars absents. L'identité de handle de la base
  reste `386D48FB:0000000003101300`.

Mesures Phase C après reconnexion :

- Début `2026-12-19T16:57:55.3579465Z`, état avant `16:57:55.3801056Z` :
  taille `3 826 688`, SHA `AEE037D9…C089`, mtime `16:57:24Z`, création
  `16:57:25Z`, sidecars absents.
- **Restart Manager** (`16:57:55.4317776Z`) : `Ok=true`, `Pids=[]` —
  **`AUCUN_PID`**.
- **Ouverture exclusive en lecture** (`16:57:55.4420337Z`) : **RÉUSSIE**,
  `Length=3 826 688`, identité handle `386D48FB:0000000003101300`.
- État après (`16:57:55.5450650Z`) : identique, SHA inchangé pendant la mesure,
  sidecars absents. Fin `16:57:55.5451476Z`.

### 6.3 Après redémarrage physique de la Kobo (`17:00:20Z`)

L'utilisateur a éjecté proprement, redémarré physiquement la liseuse, puis
rebranché. Réidentification à `17:00:09Z` UTC (18:00:09 locale) : même disque série
`P365692007761`, volume `D:` FAT32 `KOBOeReader`, série `386D48FB`, `.kobo\version`
inchangé.

**La liseuse a de nouveau modifié sa base** :

- Taille **`3 828 736`** (+2 048 octets vs reconnexion), SHA
  **`CCF9238EAB4701F45B6A13577FF1C330EA7D004F941924A8E7C0449B76094530`**,
  mtime et création **`2026-12-19T16:59:50.0000000Z`**, Attributs `Archive`,
  **sidecars absents**.
- Deux relevés stables à 10 s (`17:00:32.029Z` et `17:00:42.144Z`) : SHA,
  taille, mtime identiques, sidecars absents. Identité de handle de la base
  toujours `386D48FB:0000000003101300`.

Mesures Phase C après redémarrage :

- Début `2026-12-19T17:00:20.5746639Z`, état avant `17:00:20.5959981Z` :
  taille `3 828 736`, SHA `CCF9238E…4530`, mtime/création `16:59:50Z`,
  sidecars absents.
- **Restart Manager** (`17:00:20.6420637Z`) : `Ok=true`, `Pids=[]` —
  **`AUCUN_PID`**.
- **Ouverture exclusive en lecture** (`17:00:20.6495348Z`) : **RÉUSSIE**,
  `Length=3 828 736`, identité handle `386D48FB:0000000003101300`.
- État après (`17:00:20.7521611Z`) : identique, SHA inchangé pendant la mesure,
  sidecars absents. Fin `17:00:20.7522386Z`.

### 6.4 Ce que ces tests permettent — et ne permettent pas — de conclure

**Ils permettent de constater, sur ce volume et à ces instants :**

- aucun processus **Windows** ne détenait de handle sur `KoboReader.sqlite`
  d'après le Restart Manager (`AUCUN_PID` aux trois mesures) ;
- une ouverture exclusive **Windows** en lecture de `KoboReader.sqlite` a
  réussi aux trois moments (aucun handle Windows incompatible), sans modifier
  SHA/taille/mtime ni créer de sidecar ;
- aucun sidecar `-wal`/`-shm`/`-journal` n'était présent aux instants observés ;
- la liseuse a néanmoins **modifié sa base** entre l'état initial et la
  reconnexion (+36 864 octets, SHA changé), puis entre la reconnexion et le
  redémarrage (+2 048 octets, SHA changé), **sans laisser de sidecar** à nos
  instants de mesure.

**Ils ne permettent PAS de conclure :**

- **que Nickel a fermé la base** ou libéré ses accès : Nickel s'exécute dans le
  firmware Linux de la liseuse ; le Restart Manager et l'ouverture exclusive
  Windows ne voient que les handles Windows. L'absence de PID Windows et le
  succès de l'ouverture exclusive sont compatibles avec une base que Nickel
  modifie (comme observé à la reconnexion/redémarrage) ;
- qu'un `File.Move(overwrite:true)` sur `KoboReader.sqlite` réussirait ou
  échouerait proprement pendant que Nickel la détient : non testé, interdit
  dans cette phase ;
- que l'absence de sidecar à un instant donné garantit l'absence d'écriture
  firmware ultérieure : les changements de taille/SHA à la reconnexion le
  contredisent ;
- que l'identité de handle `386D48FB:0000000003101300` reste stable dans tous
  les cas de remplacement (les fichiers temporaires FAT32 ont montré le
  contraire au renommage/remplacement).

---

## 7. Analyse SQLite sur copie locale (Phase D)

### 7.1 Méthode de copie (aucune intervention sur la base réelle)

Conditions observées : **aucun sidecar** `-wal`/`-shm`/`-journal`, base stable
sur 10 s. Dans cet état, le fichier principal est complet et cohérent ; la
copie a été réalisée par lecture binaire du seul fichier principal
(`Copy-Item` / lecture Windows) vers `C:`, **sans ouvrir SQLite sur la source**,
**sans copier ni assembler de sidecar**, **sans ouvrir la base en ReadWrite**.
Impact potentiel sur la source : **aucune écriture** ; seule une lecture
binaire a lieu. Pour chaque copie, le SHA de la source a été recalculé avant
et après : identique, et le SHA de la copie est identique à celui de la source.

L'analyse SQLite a été effectuée **uniquement sur les copies locales `C:`**
par un outil console temporaire hors dépôt (`phase3a-sqlite`, qui refuse tout
chemin hors `C:`), en `Mode=ReadWrite` **sans aucune écriture** (aucun UPDATE,
aucun PRAGMA modifiant) ; le SHA de la copie et l'absence de sidecars sont
vérifiés avant/après chaque analyse (`identique=True`, `sidecars=(aucun)`).

### 7.2 Copies réalisées

| Copie | Période / création UTC | Taille | SHA-256 | Source stable | Copie = source |
|---|---|---|---|---|---|
| `C:\Users\giugr\AppData\Local\Temp\opencode\phase3a-copy-20261219-165420.sqlite` (état initial) | copie `16:54:20.167Z`→`16:54:20.275Z` ; création fichier `16:54:20.269Z` | `3 789 824` | `E45CBC1979068AD92EE7F5146B68860A8CFACBD87D66E157E5BEDDD16226CA80` | oui | oui |
| `…\phase3a-copy-reconnect-20261219-165820.sqlite` (après reconnexion) | copie `16:58:29.615Z`→`16:58:29.720Z` ; création `16:58:29.717Z` | `3 826 688` | `AEE037D961E63C091737F1E02A71D6BCB4ED014B9F3BCF1D3578F321AEE4C089` | oui | oui |
| `…\phase3a-copy-reboot-20261219-170045.sqlite` (après redémarrage) | création `17:00:54.401Z` | `3 828 736` | `CCF9238EAB4701F45B6A13577FF1C330EA7D004F941924A8E7C0449B76094530` | oui | oui |

### 7.3 Résultats d'analyse (identiques sur les trois copies)

| Contrôle | Résultat (état initial, reconnexion, redémarrage) |
|---|---|
| `PRAGMA integrity_check` | **`ok`** |
| `PRAGMA journal_mode` | **`wal`** |
| `PRAGMA user_version` | `0` |
| `DbVersion.version` | **`176`** (1 ligne) |
| Tables | **33 tables** : `AbTest, Achievement, Activity, AnalyticsEvents, Authors, BookAuthors, Bookmark, DbVersion, DropboxItem, Event, GDriveItem, KoboPlusAssetGroup, KoboPlusAssets, OverDriveCards, OverDriveCheckoutBook, OverDriveLibrary, Reviews, Rules, Shelf, ShelfContent, SubscriptionProducts, SyncQueue, Tab, Wishlist, WordList, content, content_keys, content_settings, ratings, shortcover_page, user, volume_shortcovers, volume_tabs` |
| `content` | **101 colonnes** — toutes les colonnes clés du schéma `kobo-content-v176` présentes (`ContentID`, `ContentType`, `MimeType`, `Title`, `Attribution`, `ISBN`, `Series`, `SeriesNumber`, `ReadStatus`, `___PercentRead`, `DateLastRead`, `TimeSpentReading`, `ChapterIDBookmarked`, `ParagraphBookmarked`, `BookmarkWordOffset` = `True`) |
| `Bookmark` | **25 colonnes** (`BookmarkID`, `VolumeID`, `ContentID`, …, `Hidden`, `VolumeID`/`ContentID` attendus) |
| `WordList` | **4 colonnes** (`Text`, `VolumeId`, `DictSuffix`, `DateCreated`) |
| `content` lignes totales | **`2 329`** |
| `content` par type | `ContentType=6` : **`27`** ; `ContentType=9` : **`1 190`** ; `ContentType=899` : **`1 112`** |
| Livres `ContentType=6` | **27** dont **17 sideloadés `file://...`** (les autres : identifiants UUID Kobo) |
| `Bookmark` | **`0`** ligne |
| `WordList` | **`0`** ligne |
| `Shelf` / `ShelfContent` | **`0`** / **`0`** ligne |
| Index | `46` |
| Triggers | `1` : `kobo_plus_asset_cleanup` |
| SHA copie avant/après analyse | identique |
| Sidecars copie après analyse | aucun |

Exemples de livres sideloadés retrouvés (parmi 17 `file://...`) : « Le secret
des secrets », « La Ferme des sapins de Noël… », « Le Pumpkin Spice Café… »,
« La boulangerie du pain d'épices… », « La librairie du cinnamon roll… »,
« La maison des pancakes aux fraises… », « Ne le laissez pas entrer »,
« La locataire », « Le boyfriend », « Le dîner », etc. — cohérents avec
l'état restauré après l'incident (17 livres sideloadés, 27 livres au total
dans `content`).

### 7.4 Comparaison avec le dernier rapport connu (`docs/kobo-rapport-schema.md`)

| Élément | Rapport de schéma connu | Mesures Phase 3A | Écart |
|---|---|---|---|
| `DbVersion.version` | `176` | `176` | aucun |
| Famille de schéma | `kobo-content-v176` | colonnes `content` 101 / `Bookmark` 25 / `WordList` 4, même liste | aucun écart de structure |
| `content` lignes | 27 livres, 1190 chapitres, 1112 (899) | 27 / 1190 / 1112 = 2329 | identique |
| `Bookmark` | 0 | 0 | identique |
| `WordList` | 0 | 0 | identique |
| Trigger | `kobo_plus_asset_cleanup` | 1 trigger `kobo_plus_asset_cleanup` | identique |
| Tables | Rapport : « une cinquantaine de tables » (exemples AbTest, Achievement, Activity, …) | 33 tables effectivement listées (mêmes tables clés `content`, `Bookmark`, `WordList`, `DbVersion`, `Shelf`, `ShelfContent`, …) | aucun écart sur les tables du périmètre (comptage global non comparable : « une cinquantaine » était approximatif) |
| Livres `file://` | le rapport ancien mentionnait 4 EPUB sideloadés à une date antérieure | 17 `file://` (état restauré du 19/12, 17 livres) | évolution attendue de la bibliothèque, pas un écart de schéma |

**Conclusion Phase D :** sur les trois états (initial, après reconnexion,
après redémarrage), la structure `content`/`Bookmark`/`WordList`, les compteurs
de lignes, `integrity_check=ok`, `journal_mode=wal` et `DbVersion=176` sont
**conformes au dernier rapport connu et identiques entre eux**. La liseuse a
cependant modifié le fichier (taille/SHA) lors de la reconnexion et du
redémarrage, sans que cela n'apparaisse dans ces compteurs (probablement
tables internes/activité/pages ; cause exacte non déterminée, non analysée
ligne à ligne).

---

## 8. Comparaison NTFS / volume Kobo (FAT32)

| Aspect | NTFS local `C:` (validations `kobo-validation-remplacement`) | Volume Kobo FAT32 `D:` (mesures réelles Phase 3A) |
|---|---|---|
| Cohérence base / intégrité | `integrity_check=ok` | `integrity_check=ok` (sur copies) |
| Lecture / écriture de fichiers | OK | **OK** (A modifié de 88 à 142 octets, relecture conforme) |
| SHA-256 | conforme | **conforme** (fichiers temporaires et copies) |
| Renommage simple même dossier | réussi | **réussi**, contenu/SHA inchangés ; **identité de fichier changée** (`…2860` → `…2900`) |
| `File.Move(source, destination, overwrite:true)` | réussi ; identité de la cible = identité de la source/travail | **réussi**, contenu/SHA de la source conformes, source absente ; **nouvelle identité** (`…2960` ≠ ancienne destination `…2900` et ≠ source `…28A0`) |
| Identité après remplacement | préservée (cible = fichier de travail) | **non préservée** (nouvelle identité à chaque déplacement/remplacement) |
| Timestamps | haute résolution | **granularité FAT32 2 secondes** (`LastWriteTimeUtc` arrondi, ex. 16:53:42 pour écriture 16:53:40.785Z) |
| Métadonnées de répertoire (accès 0/partage 7) | disponible | échec `CreateFileW=5` (accès refusé) pour le répertoire ; fichiers OK |
| Restart Manager sur base réelle | détecte les détenteurs Windows (PIDs) | `AUCUN_PID` Windows aux trois mesures ; **ne voit pas Nickel** |
| Ouverture exclusive lecture | réussit si aucun handle Windows | **réussit** aux trois mesures ; ne prouve pas que Nickel est fermé |
| Sidecars WAL | — | absents aux observations, mais la liseuse modifie la base à la reconnexion/redémarrage |

**Conséquence critique pour le writer actuel :** `KoboReplacementWriter`
exige après remplacement que l'identité de la cible soit égale à l'identité de
la copie de travail avant le move (`VerifyTargetAfterReplacement` /
comparaison d'identité). Sur FAT32, **cette égalité est fausse** lors du
`File.Move(overwrite:true)` (comme le montre `phase3a-B.txt` → `A-deplace.txt`).
Le writer échouerait donc sa vérification post-remplacement sur ce volume même
si le contenu, le SHA et l'intégrité étaient corrects. Aucun changement du
writer n'est fait dans cette mission (règle Git) ; ce point doit être traité
avant toute Phase 3B.

---

## 9. Limites et risques non levés

- **Aucun test de remplacement de `KoboReader.sqlite`** n'a été effectué : les
  tests de fichiers temporaires ne prouvent rien sur le remplacement de la
  base elle-même, ni sur son comportement face à Nickel, ni sur USB MSC.
- **Nickel invisible** : Restart Manager et ouverture exclusive Windows ne
  voient pas le firmware Linux. L'absence de PID et le succès de l'ouverture
  exclusive **ne prouvent pas** que Nickel a fermé la base ; les modifications
  observées à la reconnexion et au redémarrage le démontrent.
- **La liseuse modifie sa base hors de nos opérations** : +36 864 octets à la
  reconnexion, +2 048 octets au redémarrage, SHA changé à chaque fois, sans
  sidecar aux instants d'observation. La cause exacte (tables internes,
  activité, réindexation) n'est pas déterminée ; aucune analyse ligne à ligne
  n'a été faite (non nécessaire et non demandée).
- **Identité FAT32 non stable** : le writer actuel échouerait en
  post-vérification sur ce volume ; un futur choix devra être validé (ne pas
  assouplir un garde-fou sans décision documentée ; ne pas conclure que
  l'identité peut être ignorée sur la vraie liseuse).
- **Granularité temporelle FAT32 2 s** : les comparaisons de mtime doivent en
  tenir compte ; le SHA reste le discriminant fiable.
- **Aucun accès SQLite à la base réelle** (règle respectée) : la copie locale
  initiale a été faite par lecture binaire alors qu'aucun sidecar n'existait et
  que le SHA était stable ; si un sidecar ou une écriture était survenu
  pendant la copie, la copie aurait pu être incohérente (contrôlée ici par
  SHA source avant/après et SHA copie).
- **Copies locales conservées sur `C:`** (`phase3a-copy-…sqlite`) comme traces ;
  aucune modification de la base réelle ni de ses sidecars.
- **Redémarrage/reconnexion effectués par l'utilisateur** : éjection propre
  via Windows uniquement, sans forçage ; aucun démontage forcé de notre côté.
- **Non testés** : verrouillage par Nickel pendant une écriture concurrente,
  éjection pendant un remplacement, coupure d'alimentation, comportement du
  firmware après réception d'un fichier remplacé, ni la restauration réelle.
- **Aucun test de `KoboBackupService`/du writer sur la base réelle** (règles
  respectées).

---

## 10. Conclusion et conditions nécessaires pour passer à la phase suivante

### Conclusion Phase 3A

1. **Périphérique identifié sans ambiguïté** : Kobo Clara BW, disque USB
   `Linux File-Stor Gadget USB Device` série `P365692007761`, volume
   `KOBOeReader` FAT32 monté sur `D:`, série volume `386D48FB`, firmware
   4.9.77 / build 4.46.23852.
2. **Base initiale saine** : `3 789 824` octets, SHA `E45CBC19…CA80`, aucun
   sidecar, deux snapshots stables à 10 s ; SHA identique à la sauvegarde
   restaurée.
3. **Fichiers temporaires FAT32** : lecture, écriture, SHA-256, renommage
   simple et `File.Move(overwrite:true)` **réussissent** ; contenu/SHA finaux
   conformes ; mais **l'identité de fichier change** au renommage et au
   remplacement (différence majeure avec NTFS).
4. **Restart Manager / ouverture exclusive** : sur la base réelle, aucun PID
   Windows (`AUCUN_PID`) et ouverture exclusive en lecture réussie aux trois
   mesures (initiale, après reconnexion, après redémarrage), sans modification
   de SHA ni sidecar ; mais **la liseuse a modifié la base** à la reconnexion
   et au redémarrage (taille/SHA changés, structure et compteurs identiques).
5. **Analyse SQLite sur copies locales** : `integrity_check=ok`,
   `journal_mode=wal`, `DbVersion=176`, schéma `kobo-content-v176`
   (101/25/4 colonnes), 2 329 lignes `content` (27 livres dont 17 sideloadés
   `file://`, 1 190 chapitres, 1 112 `899`), `Bookmark`/`WordList` vides,
   33 tables, 46 index, 1 trigger — **conforme au dernier rapport connu** sur
   les trois états.
6. **La mission est réussie** : mesures réelles reproductibles obtenues, même
   si aucun remplacement de base n'a été tenté (interdit) ; aucun résidu de
   test sur le volume ; aucune modification de la base réelle par nos outils
   (SHA initial inchangé jusqu'à la reconnexion par l'utilisateur ; Phase C
   avant/après identique à chaque mesure).

### Ce que la Phase 3A ne permet pas de conclure

Les tests de fichiers temporaires **ne concluent pas** que le remplacement de
`KoboReader.sqlite` est sûr sur la Kobo. Ils montrent au contraire deux points
bloquants à traiter avant toute Phase 3B :

- **Identité FAT32 non conservée** : le writer actuel échouerait sa
  vérification d'identité après `File.Move(overwrite:true)` sur ce volume ;
  il faut décider/documenter une stratégie conservatrice (sans assouplir les
  autres garde-fous et sans supposer que l'identité vaut preuve).
- **La liseuse modifie la base à la reconnexion/redémarrage** sans sidecar
  résiduel : la fenêtre de stabilité et la détection « base fermée » doivent
  être précisées sur la vraie liseuse (délai de stabilisation, contrôle après
  redémarrage, etc.) avant tout remplacement.

### Conditions nécessaires pour passer à la phase suivante (3B)

1. Validation explicite par l'utilisateur du présent rapport et des mesures.
2. Décision documentée sur le traitement FAT32 de l'identité après
   remplacement (et adaptation testée du writer dans une mission dédiée —
   **interdite dans la présente mission**), sans affaiblir SHA/intégrité/
   colonnes/sidecars/refus.
3. Compréhension/encadrement des modifications firmware à la reconnexion et
   au redémarrage : vérifier la stabilité après reconnexion/redémarrage,
   délais, absence de sidecars, et ne jamais considérer l'absence de PID
   Windows comme preuve de fermeture de Nickel.
4. Protocole réel renforcé : sauvegarde vérifiée préalable (sur la vraie base
   uniquement dans une phase autorisée), un seul livre/une seule colonne,
   redémarrage physique, vérification `integrity_check`, 17 livres
   sideloadés, progression/signets intacts, restauration disponible, arrêt
   immédiat en cas d'anomalie ; aucune activation de `DeviceWritesAllowed`.
5. Aucun changement du writer, de `DeviceWritesAllowed`, du firmware ni des
   lots B/C dans cette Phase 3A (règles respectées).

---

## Annexe — commandes principales exécutées et résultats exacts

| Commande (hôte Windows, PowerShell / outil temporaire) | Résultat |
|---|---|
| `Get-CimInstance Win32_DiskDrive` / `Win32_LogicalDisk` / `Get-Content D:\.kobo\version` | Disque USB `Linux File-Stor Gadget USB Device` série `P365692007761` (removable, USB) ; volume `D:` FAT32 `KOBOeReader` série `386D48FB`, 13 244 137 472 o ; firmware `4.9.77,4.46.23852` |
| Relevés `Get-Item` + `Get-FileHash -Algorithm SHA256` (×2, 10 s) | SHA `E45CBC19…CA80` stable ; taille 3 789 824 ; mtime 14:33:24Z ; sidecars absents |
| `phase3a-probe phaseb D:\KoboLibraryValidation-Phase3A-20261219-165339` | OK : lecture/écriture (142 o), SHA, renommage (identité `…2860`→`…2900`), `File.Move(overwrite:true)` (SHA B `…9210`, identité `…2960`), nettoyage ; sortie complète `phase3a-phaseb-results.txt` |
| `phase3a-probe phasec D:\.kobo\KoboReader.sqlite` (initiale) | RM `AUCUN_PID`, ouverture exclusive lecture **RÉUSSIE** (3 789 824 o, handle `…03101300`), SHA avant/après `E45CBC19…CA80`, sidecars absents |
| Éjection propre + reconnexion par l'utilisateur, puis réidentification + `phase3a-probe phasec` | Volume `D:`/`KOBOeReader`/`386D48FB`/`P365692007761` identique ; base `3 826 688` o SHA `AEE037D9…C089` ; RM `AUCUN_PID` ; ouverture exclusive **RÉUSSIE** ; sidecars absents |
| Éjection propre + redémarrage physique + reconnexion par l'utilisateur, puis réidentification + `phase3a-probe phasec` | Volume identique ; base `3 828 736` o SHA `CCF9238E…4530` ; RM `AUCUN_PID` ; ouverture exclusive **RÉUSSIE** ; sidecars absents |
| `Copy-Item` D:\.kobo\KoboReader.sqlite → `C:\…\phase3a-copy-20261219-165420.sqlite` | Taille 3 789 824 ; SHA source avant/après = SHA copie = `E45CBC19…CA80` ; aucun sidecar |
| `phase3a-sqlite` sur copie initiale | `integrity_check=ok`, `journal_mode=wal`, `user_version=0`, `DbVersion=176`, 33 tables, content 101/Bookmark 25/WordList 4, 2329 lignes (27/1190/1112), 17 `file://`, Bookmark 0, WordList 0, 46 index, 1 trigger, SHA copie inchangé, aucun sidecar ; exit `0` |
| `Copy-Item` (reconnexion) → `C:\…\phase3a-copy-reconnect-20261219-165820.sqlite` + `phase3a-sqlite` | Taille 3 826 688 ; SHA source/copie `AEE037D9…C089` ; mêmes résultats de schéma/compteurs ; exit `0` |
| `Copy-Item` (redémarrage) → `C:\…\phase3a-copy-reboot-20261219-170045.sqlite` + `phase3a-sqlite` | Taille 3 828 736 ; SHA source/copie `CCF9238E…4530` ; mêmes résultats de schéma/compteurs ; exit `0` |
| Contrôle final `D:\` et base | aucun répertoire `KoboLibraryValidation*` résiduel ; base `3 828 736` o SHA `CCF9238E…4530`, mtime/création `16:59:50Z`, sidecars absents à `17:01:34Z` |

**Aucune modification du dépôt dans cette mission autre que le présent document
(et son commit dédié) ; aucun changement du writer, de `DeviceWritesAllowed`,
des lots B/C, ni du firmware.** Aucun push.
