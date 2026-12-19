# Analyse du mécanisme d'écriture sur KoboReader.sqlite — audit, incident, Calibre, architecture recommandée

**Date : 19 décembre 2026.** Mission d'investigation technique consécutive à
l'incident documenté dans `docs/kobo-rapport-premiere-ecriture-reelle.md`
(commit `a8a195f`).

**Périmètre respecté pendant cette mission :**

- **Aucune écriture** sur la base réelle de la liseuse (aucun `UPDATE`, aucun
  renommage, aucun remplacement, aucun `wal_checkpoint`, aucun changement de
  `journal_mode` sur `D:\.kobo\KoboReader.sqlite`).
- `DeviceWritesAllowed` reste **`false`** ; `KoboContentWriter` n'est appelé que
  par les tests et les harnais hors dépôt.
- Toutes les expérimentations ont porté sur des **copies locales vérifiées**, des
  **bases synthétiques** et des **simulations deux processus** dans des dossiers
  temporaires isolés (harnais `kobo-sim`, hors dépôt — voir §9).
- Le montage USB de la liseuse **n'est pas** traité comme un système de fichiers
  réseau : c'est un montage masse de stockage USB (cf. §3), et les sémantiques
  de verrouillage observées sont celles de Windows sur volume amovible.

---

## Sommaire des conclusions

1. **Le code du lot A est correct en soi, mais son modèle d'accès est
   architecturalement incompatible** avec le cycle de vie de `KoboReader.sqlite`
   sur ce firmware : il écrit dans la base de la liseuse en laissant la
   transaction committée dans un **WAL externe** que le firmware traite à son
   redémarrage dans des conditions que nous ne contrôlons pas et ne pouvons pas
   observer (§1, §2, §3).
2. **L'incident du 19/12/2026 n'est pas reproductible en cas propre** : nos
   simulations montrent qu'une écriture externe + fermeture de l'écrivain
   intègre et supprime le WAL normalement (§9, S1). La corruption observée
   résulte d'un **entrelacement** entre notre WAL et l'état que le firmware a
   traité au démarrage — hypothèse étayée, non preuve absolue (§2.3, §7.3).
   **Le WAL n'est pas une cause unique identifiée** ; c'est la combinaison
   « commit externe dans un WAL préexistant sale + traitement firmware au
   démarrage » qui est suspectée.
3. **Calibre ne copie pas aveuglément** : il ouvre la base de la liseuse en
   direct et n'utilise la copie locale que si l'ouverture échoue (erreur d'E/S) ;
   il n'écrit dans `content` que pour les livres **qu'il gère lui-même** ; il
   désactive l'édition de base dès que la version du firmware dépasse sa version
   supportée « to prevent corruption » (§4, §11).
4. **Architecture recommandée : remplacement contrôlé par fichier indépendant**
   (§6) — toutes les modifications sont appliquées sur une copie de travail PC,
   consolidées en fichier unique, puis le fichier appareil n'est remplacé que si
   la base est diagnostiquée fermée, en une seule opération atomique qui échoue
   proprement si la base est détenue. **Aucun WAL externe n'est jamais laissé sur
   la liseuse.**
5. Cette architecture **ne rend l'écriture pas « sûre » au sens absolu** : elle
   la rend contrôlée, réversible et soumise à des conditions préalables
   explicites (§7, §10). Aucune activation sans validation utilisateur.

---

## 1. Diagnostic de l'implémentation actuelle

### 1.1 Chemin exact de `PushMetadata` (reconstitué depuis le code)

`KoboContentWriter.PushMetadata` (`KoboLibrary/Services/Kobo/KoboContentWriter.cs`,
lignes 73–228) déroule la séquence suivante :

| Étape | Code | Lignes |
|---|---|---|
| Lien Kobo existant exigé | `book.KoboContentId` non vide | 75–78 |
| Périphérique vérifié | `_connections.EnsureDevicePresent(device)` | 84 |
| **Ouverture EN ÉCRITURE** | `_connections.OpenForWrite(device)` | 85 |
| Contrôle d'intégrité **avant** | `CheckIntegrityOrFail(connection)` | 87 |
| Lot de journal ouvert | `_journal.StartBatch(...)` | 99 |
| Re-vérification `ContentID` (`ContentType='6'`) | `ReadCurrentValues` | 103–112 |
| Contrôle ISBN (si les **deux** côtés le renseignent) | `KoboBookMatcher.IsbnKey` | 114–123 |
| Diff sur liste blanche `Title/Attribution/Series/SeriesNumber` | `ComputeChanges` | 127 |
| **Sauvegarde vérifiée obligatoire** | `_backup.CreateVerifiedBackup(device)` | 137 |
| Transaction + `UPDATE … WHERE ContentID = $id AND ContentType='6'` (une seule instruction) | `BeginTransaction` / `ExecuteNonQuery` | 149–161 |
| `changed == 1` sinon rollback | | 169–178 |
| `Commit` | | 180 |
| Journal local (une entrée par colonne) | `_journal.AddEntry` | 186–191 |
| Contrôle d'intégrité **après** + périphérique revérifié | | 198–199 |

`OpenForWrite` (`KoboConnectionManager.cs`, lignes 112–143) ouvre une connexion
`Mode=ReadWrite`, `Pooling=false`, `DefaultTimeout = WriteBusyTimeoutSeconds`
(30 **secondes**, ligne 103) directement sur `device.DatabasePath`
(`D:\.kobo\KoboReader.sqlite`).

`CreateVerifiedBackup` (`KoboBackupService.cs`, lignes 88–182) ouvre une
**seconde connexion** `OpenReadOnly` sur le **même fichier appareil** (ligne 105)
et fait `source.BackupDatabase(destination, …)` (ligne 109, API `sqlite3_backup`)
vers le PC, puis manifeste sidecar + `integrity_check` sur la copie.

### 1.2 Faits d'audit vérifiés dans le code

- **Le code ne définit jamais `journal_mode`** : `KoboDatabaseInspector` le **lit**
  (diagnostic) mais aucun chemin applicatif ne fait `PRAGMA journal_mode=…`.
  L'écriture **hérite du mode WAL inscrit dans l'en-tête persistant** du fichier
  (la Clara BW est en `journal=wal`, prouvé par `kobo-diag/resultat.txt`,
  relevé du 19/12/2026 **avant** toute écriture : `journal=wal`, fichiers
  `KoboReader.sqlite-wal` et `KoboReader.sqlite-shm` présents sur la liseuse).
- **Le code n'appelle jamais `wal_checkpoint`** : après `Commit` (ligne 180), la
  transaction reste dans le WAL ; la fusion dans le fichier principal est déléguée
  au comportement de fermeture de SQLite — qui, en présence d'une autre connexion
  ouverte (Nickel), n'est pas garanti immédiate.
- **Aucun renommage ni remplacement du fichier appareil** sur le chemin
  d'écriture : `OpenForWrite` ouvre le fichier tel quel ; il n'existe aucun
  `File.Move`/`File.Replace` sur `device.DatabasePath` dans `KoboContentWriter`,
  `KoboConnectionManager` ou `KoboBackupService`.
- **Deux connexions simultanées** pendant la sauvegarde : l'écrivain
  (`OpenForWrite`, ligne 85) **et** la source de sauvegarde (`OpenReadOnly`,
  `KoboBackupService.cs` ligne 105) ciblent le **même fichier**. En mode WAL,
  une lectrice ne bloque pas l'écrivain — c'est légitime — mais cela confirme
  que notre processus cohabite avec d'autres détenteurs possibles du fichier.
- Les garanties du lot A (liste blanche, re-vérification, sauvegarde vérifiée,
  intégrité avant/après, `changed==1`, journal, restauration ciblée) sont
  **réellement implémentées** et testées (`KoboWriteTests`, 21 tests). L'audit ne
  relève **aucun bug** dans ce mécanisme.

### 1.3 Notre code modifie-t-il le même objet fichier que Nickel ?

**Oui.** Le chemin d'écriture ouvre directement
`D:\.kobo\KoboReader.sqlite` en `ReadWrite` ; il n'y a ni copie intermédiaire, ni
renommage, ni remplacement. Toute transaction committée par `PushMetadata` atterrit
dans le WAL de **ce même fichier** que Nickel (ou tout service Kobo) peut tenir
ouvert pendant la connexion USB. Il n'existe aucune frontière entre notre écriture
et l'objet fichier que le firmware utilise au démarrage.

### 1.4 Verdict de l'audit

Le problème du lot A n'est pas un défaut de programmation mais un **choix
d'architecture** : écrire **dans** la base de la liseuse et laisser le firmware
traiter un WAL produit externalement. Les simulations (§9) montrent que ce chemin
ne présente aucune anomalie **entre nos mains**, mais que son issue **après
redémarrage** dépend entièrement du firmware — c'est précisément ce que
l'incident a révélé être destructeur (§2).

---

## 2. L'incident du 19/12/2026 — reconstitution et explication

### 2.1 Chronologie factuelle

Source : `docs/kobo-rapport-premiere-ecriture-reelle.md` (tous les SHA-256 et
messages cités provient de ce rapport).

| Moment | Fait |
|---|---|
| Avant écriture | intégrité `ok` ; `-wal`/`-shm` **déjà présents** sur la liseuse (`journal=wal`, relevé `kobo-diag`) ; SHA principal `6BBB2C1E…004D` |
| 12:50 | `PushMetadata` : `Title` « La psy » → « La psy [TEST] », `SyncId b921f3a9…`, **succès** ; intégrité avant/après `ok` ; **SHA principal inchangé** ; modification entièrement dans le WAL (4 224 o) |
| Éjection propre + redémarrage physique | le titre affiché est **inchangé** (« La psy ») — la modification **n'a pas persisté** |
| Diagnostic après redémarrage | sidecars `-wal`/`-shm` **disparus** ; principal modifié à 13:56 (SHA `1D513ABB…1AE7`) ; **`integrity_check` en échec de façon constante** : « 2nd reference to page », « Rowid 50 out of order », « overflow list length is 2 but should be 3 », pages « never used » ; titre revenu à « La psy » ; colonnes de progression (`DateLastRead`, `ReadStatus`, `___PercentRead`, …) modifiées **par la liseuse elle-même** ; une 18ᵉ ligne fantôme en requête (corruption B-tree), la liseuse affiche correctement 17 livres |
| Restauration globale (validation explicite utilisateur) | base corrompue préservée comme preuve (copie PC SHA `290D7D8B…37255` + renommage `KoboReader.sqlite.corrompu-20261219-132118`) ; restauration via `RestoreVerifiedBackup` ; SHA restauré `E45CBC19…CA80` = **identique à la sauvegarde** ; intégrité `ok`, 17 livres, titre d'origine |

### 2.2 Ce que les simulations apportent

Le harnais `kobo-sim` (§9) a rejoué les mécanismes SQLite/WAL concernés sur des
bases synthétiques. Résultats de référence (`kobo-sim/resultats.txt`) :

- **S1 (cas propre)** : une connexion tenante (simulant Nickel) ouverte pendant
  qu'une seconde connexion écrit et commit, puis se ferme → **le WAL est intégré
  au principal et les sidecars supprimés**, même avec la connexion tenante
  ouverte ; la nouvelle valeur persiste ; le SHA du principal change.
  **→ L'incident n'est PAS ce cas propre** : son chemin normal de
  checkpoint-à-la-fermeture a été perturbé.
- **S7a** : un WAL laissé par un processus **tué brutalement** survit sur disque
  et est **récupéré à la réouverture** (la transaction surviv). Le WAL externe
  n'est donc pas intrinsèquement perdant.
- **S7b** : réappliquer un WAL d'une lignée (1) sur un principal **divergent**
  (lignée 2) → retour **silencieux** à la lignée 1, `integrity_check` **ok** sur
  une petite base. **→ Sur une base réelle (2 329 lignes `content`, ~3,7 Mo) dont
  le firmware écrit en parallèle, cet entrelacement peut produire une corruption
  B-tree structurelle** — le mécanisme est démontré, la corruption exacte de
  l'incident (entrelacement plus chaotique) n'est pas reproductible proprement en
  local (§7.3).

### 2.3 Explication retenue (hypothèse étayée, non preuve absolue)

La reconstitution la plus cohérente avec **tous** les faits observés :

1. Au moment de notre écriture, la liseuse avait un **état WAL/-shm préexistant
   sale** (sidecars présents, `journal=wal`, relevé `kobo-diag`) — Nickel (ou un
   service Kobo) avait laissés des frames non checkpointées, ou tenait la base
   avec son propre état en mémoire.
2. Notre `PushMetadata` a committé sa transaction **dans ce WAL** (4 224 o), le
   fichier principal restant inchangé — comportement SQLite attendu.
3. Au redémarrage, le firmware a **traité ce WAL** : les sidecars ont disparu, le
   principal a été modifié (13:56) — mais le traitement a **entrelacé** les pages
   de notre WAL avec l'état que le firmware avait lui-même en mémoire/disque
   (il a réécrit des colonnes de progression au même moment — preuve qu'il
   écrivait activement). Le titre a été annulé (le firmware a réécrit la ligne
   depuis son propre état) et la structure B-tree corrompue.
4. La corruption observée (« 2nd reference to page », « Rowid 50 out of order »,
   « overflow list length is 2 but should be 3 ») est typique d'un **entrelacement
   de pages** entre deux lignées d'écriture, pas d'une écriture unique mal
   formée.

### 2.4 Ce que nous ne pouvons PAS affirmer

- **Que le WAL est la cause unique.** Le WAL est le vecteur, pas la cause seule :
  S1/S7a montrent qu'un WAL externe est normal et récupérable. La cause est la
  **combinaison** (WAL externe + état préexistant sale + traitement firmware au
  démarrage concurrent de ses propres écritures).
- **Le mécanisme interne exact du firmware.** Sans instrumentation firmware, le
  point 3 ci-dessus reste une reconstruction cohérente, pas une observation de
  l'intérieur.
- **Que le montage USB Kobo équivaut à un système de fichiers réseau.** C'est un
  montage masse de stockage USB ; les verrous Windows observés (§9, probe P1) sont
  ceux d'un volume local amovible.
- **Que « la base était verrouillée par Nickel » au moment de l'écriture.** Notre
  ouverture `ReadWrite` a **réussi** (l'écriture a abouti) — si Nickel avait détenu
  un verrou exclusif, l'ouverture aurait échoué. Nickel pouvait tenir une connexion
  **lecture** ou un WAL non checkpointé, sans verrou exclusif.

---

## 3. Cycle de vie de `KoboReader.sqlite` côté Nickel

### 3.1 Ce qui est observé (faits)

| Observation | Source |
|---|---|
| `journal=wal` persistant (en-tête du fichier) | `kobo-diag/resultat.txt`, 19/12/2026 |
| `-wal` et `-shm` **présents avant toute écriture de notre part** | idem (lignes 6, 9) |
| La liseuse réécrit des colonnes de progression **au démarrage** (`DateLastRead`, `FirstTimeReading`, `ChapterIDBookmarked`, `ReadStatus`, `___PercentRead`, `TimeSpentReading`) | rapport incident §5 |
| Les sidecars **disparaissent** au redémarrage et le principal est modifié | rapport incident §5 |
| `DbVersion` 176, famille `kobo-content-v176`, `content` à 101 colonnes | `docs/kobo-rapport-schema.md` |
| Montage USB = masse de stockage (`KOBOeReader (D:)`) | `KoboDeviceDetector` ; Calibre : `class KOBO(USBMS)` (`driver.py` ligne 187) |

### 3.2 Ce qui est inconnu (non vérifiable de l'extérieur)

- **Quand exactement** Nickel (ou un service Kobo) ouvre et ferme la base pendant
  la connexion USB.
- Si Nickel fait un **checkpoint** à l'éjection ou à la déconnexion.
- Comment le firmware **traite un WAL écrit externalement** au démarrage
  (checkpoint complet ? relecture depuis son propre état ? gestion des
  `-shm`/verrous ?).
- Si le firmware **tolère** des commits externes dans son WAL.

### 3.3 Conséquence pour l'architecture

Toute architecture d'écriture doit postuler :

1. la base **peut être détenue ouverte** par Nickel à tout moment pendant la
   connexion USB ;
2. le firmware **traitera le WAL au démarrage** dans des conditions que nous ne
   contrôlons pas ;
3. nous ne pouvons pas observer ni forcer le cycle de vie de Nickel depuis le PC.

**Conclusion :** il ne faut **jamais laisser une transaction externe en attente
dans le WAL de la liseuse**. Toute solution doit produire un fichier appareil
**complet, consolidé et vérifié côté PC**, et ne l'installer que lorsque la base
appareil est diagnostiquée fermée (§6).

---

## 4. Analyse du mécanisme Calibre (`db.py` + `driver.py`)

Sources : `calibre/devices/kobo/db.py` (récupéré le 19/12/2026, analyse intégrale
ci-dessous) et le pilote Kobo unifié de calibre (`driver.py`, ~5 000 lignes,
téléchargé et analysé ; numéros de ligne cités vérifiés). Les réponses précises
aux dix questions de la mission sont en **§11**.

### 4.1 `db.py` — la classe `Database`

Trois éléments structurent l'accès à la base :

- **`kobo_db_lock = RLock()`** — verrou réentrants **process-wide**. Le commentaire
  du code est explicite : « Any plugins not running in the device thread must
  acquire this lock before trying to access the Kobo database. » Il protège contre
  les accès concurrents **internes à Calibre** (threads/plugins), **pas** contre
  un processus externe comme KoboLibrary.
- **`Database.__init__`** — tente une **connexion directe** sur la base de la
  liseuse (`apsw.Connection(path_on_device)`). **Seulement en cas d'`apsw.IOError`
  (erreur d'E/S à l'ouverture)**, il copie la base dans un fichier temporaire
  persistant (`PersistentTemporaryFile`, suffixe `-kobo-db.sqlite`) — **et le
  `-wal` s'il existe** — puis se connecte à cette copie et pose
  `needs_copy = True`. **Le repli copie n'est donc PAS systématique** : en
  conditions normales, Calibre travaille **directement sur la base de la liseuse**.
- **`__enter__` / `__exit__`** — `__enter__` prend `kobo_db_lock` et ouvre une
  connexion sur `dbpath` (la base directe, ou la copie). `__exit__` ferme la
  connexion et, **si `needs_copy` et aucune exception**, appelle `copy_db` pour
  réécrire le résultat sur la liseuse.

### 4.2 `copy_db` — la procédure de réécriture (ordre et justification)

```python
def copy_db(conn, dest_path):
    conn.cache_flush()                                   # 1. vider le cache apsw
    conn.wal_checkpoint(mode=SQLITE_CHECKPOINT_TRUNCATE) # 2. intégrer TOUT le WAL au principal
    with TemporaryDirectory() as tdir:
        tempdb = os.path.join(tdir, 'temp.sqlite')
        with closing(apsw.Connection(tempdb)) as dest, dest.backup('main', conn, 'main') as b:
            while not b.done: b.step()                   # 3. sqlite3_backup → fichier neuf
        shutil.move(tempdb, dest_path)                   # 4. remplacement de la destination
        twal, dwal = wal_path(tempdb), wal_path(dest_path)
        if os.path.exists(twal): shutil.move(twal, dwal) # 5. gestion du -wal
        else: os.remove(dwal)                            #    (move ou suppression)
```

L'ordre est **délibéré** : le checkpoint `TRUNCATE` (étape 2) intègre d'abord
toutes les transactions WAL dans le fichier principal (validé par notre
simulation S5 : WAL → 0 octet, données intégrées au principal), de sorte que la
copie Backup (étape 3) ne dépend plus d'aucun sidecar ; le `shutil.move` (étape 4)
remplace ensuite la destination d'un bloc. **Calibre ne laisse donc jamais un WAL
externel subsister : il consolide avant de réécrire.** C'est le principe que notre
architecture reprend (§6, étape 7) — avec des gardes supplémentaires.

### 4.3 `driver.py` — ce que Calibre écrit dans `content`

- **`CAN_SET_METADATA = ['collections']`** (ligne 210) : le framework générique de
  Calibre ne sait définir que les **collections** comme « métadonnée » pour Kobo.
  Titre/auteur/série ne sont écrits que par des chemins dédiés, **réservés aux
  livres que Calibre gère lui-même** :
  - `set_core_metadata` (ligne 4030, `UPDATE content SET …` ligne 4082), appelé à
    l'**envoi** d'un livre (lignes 3339 et 3343) ;
  - `set_series` (ligne 3976) ;
  - `___FileSize` (lignes 3723–3726, `UPDATE content SET ___FileSize = ? WHERE
    ContentId = ? AND ContentType = 6`) ;
  - le tout gardé par `book.application_id is not None` (ligne 3326) : **les livres
    sideloadés non envoyés par Calibre sont ignorés** (ligne 3254 :
    `if book.application_id is None: continue`).
- **Suppression** : `DELETE FROM content WHERE ContentID = ? AND Accessibility = 1
  AND …` (ligne 2858), gardée par `modify_database_check('delete_books')`
  (ligne 745) — limitée aux livres téléchargés (non empruntés) et gérés.
- **Insertion** : `driver.py` ne contient **aucun `INSERT INTO content`** (seuls
  `INSERT INTO ShelfContent` ligne 3846 et `INSERT INTO "main"."Shelf"` ligne 3884
  existent). L'insertion des lignes `content` des livres envoyés passe par un
  mécanisme générique **hors de ce fichier** — non audité ici (limite assumée,
  §7.5). Cela renforce la consigne « ne pas copier aveuglément Calibre » : une
  partie de son chemin d'insertion nous est inaccessible dans les fichiers analysés.
- **Collections** : tables `Shelf`/`ShelfContent`, mises à jour via
  `update_device_database_collections` (gardes `modify_database_check` lignes
  1130/3152), uniquement pour les livres à `application_id`.
- **ReadStatus/progression** : lus pour la synchronisation ; écrites (ligne 1193
  `set_readstatus`) pour les livres gérés, derrière les mêmes gardes.

### 4.4 `modify_database_check` — le garde-fou de version (lignes 933–950)

```python
if self.dbversion > self.supported_dbversion:
    if not opts.extra_customization[self.OPT_SUPPORT_NEWER_FIRMWARE]:
        raise UserFeedback(..., 'database editing is disabled, to prevent corruption.')
```

Si le firmware a poussé la base **au-delà** de la version que Calibre connaît
(`supported_dbversion = 170`, ligne 200), Calibre **désactive toute édition de
base par défaut** — explicitement « to prevent corruption ». **Notre Clara BW est
en `DbVersion` 176 > 170** : avec le calibre actuel, l'édition de base serait
désactivée par défaut. Calibre refuse donc d'écrire une base qu'il ne maîtrise
pas — principe que notre politique `Known`/`Incompatible`/`Unknown`
(`KoboSchemaAdapter`) applique de façon plus stricte.

### 4.5 Ce que Calibre ne fait PAS (et pourquoi c'est important pour nous)

- Il **n'écrit jamais les métadonnées de livres sideloadés non gérés** (notre cas
  « La psy » est hors de son périmètre — c'est précisément pour cela que notre
  besoin n'est pas couvert par Calibre).
- Il **ne laisse jamais de WAL externe** : il consolide (`TRUNCATE`) avant de
  réécrire (§4.2).
- Il **n'invente pas le schéma** : garde de version + désactivation par défaut.
- Son repli copie **ne se déclenche que sur erreur d'E/S** — il ne « protège » pas
  systématiquement contre une base détenue ; il constate que la base est
  inaccessible et travaille sur une copie.

---

## 5. Comparaison des architectures d'accès

Cinq architectures candidates ont été étudiées (la candidate « remplacement
contrôlé par fichier indépendant » en détail en §6).

### 5.1 Accès direct (lot A actuel) — ÉCARTÉ

Écrire directement dans la base de la liseuse (`OpenForWrite` + transaction +
commit dans le WAL).

- **Pour** : simplicité ; aucune copie ; latence minimale.
- **Contre (prouvé par l'incident)** : laisse une transaction externe dans le WAL
  que le firmware traite au démarrage dans des conditions non contrôlées ;
  cohabitation avec une base que Nickel peut tenir ouverte ; aucune frontière avec
  l'objet fichier du firmware.
- **Verdict** : ÉCARTÉ pour les métadonnées. C'est le chemin qui a corrompu la
  base (§2).

### 5.2 Copie temporaire locale (repli Calibre) — INSPIRANT, INSUFFISANT SEUL

Copier la base sur le PC, travailler dessus, réécrire (`copy_db`).

- **Pour** : consolidation avant réécriture (aucun WAL externe) ; travail hors de
  la base appareil.
- **Contre** : le repli de Calibre ne se déclenche **que sur erreur d'E/S** ; la
  réécriture (`shutil.move`) suppose que le fichier appareil est **remplaçable** —
  or si Nickel le détient, le move échoue (Windows) ou, pire, réussit pendant que
  Nickel écrit. Calibre n'a ni diagnostic « base fermée », ni SHA de contrôle, ni
  manifeste, ni re-vérification de l'état entre copie et réécriture.
- **Verdict** : le principe de consolidation est repris (§6 étape 7), mais les
  gardes de Calibre sont insuffisantes pour notre contexte.

### 5.3 Remplacement contrôlé par fichier indépendant — RECOMMANDÉ (§6)

Construire un fichier **complet et consolidé** côté PC, ne remplacer le fichier
appareil que si la base est diagnostiquée **fermée**, en une seule opération
atomique qui échoue proprement si la base est détenue.

- **Pour** : aucun WAL externe sur la liseuse ; remplacement atomique ; échec
  propre si la base est ouverte (Windows refuse le move sur fichier détenu) ;
  réversible (sauvegarde vérifiée) ; fenêtre de concurrence minimale.
- **Contre** : nécessite un diagnostic « base fermée » heuristique (§7.2) ;
  fenêtre de concurrence résiduelle détection→remplacement (§7.1).
- **Verdict** : **RECOMMANDÉ**, sous conditions préalables (§10).

### 5.4 Fermeture propre côté Kobo — IRRECEVABLE

Demander à la liseuse de fermer la base avant d'écrire.

- **Pour** : éliminerait totalement le risque de concurrence.
- **Contre** : **impossible depuis le PC** sans cooperation du firmware. Nickel
  n'expose aucune API de fermeture de base sur le montage USB masse de stockage.
  Aucun mécanisme ne nous permet de savoir si Nickel a fermé sa connexion.
- **Verdict** : IRRECEVABLE (non implémentable).

### 5.5 Composant sur la liseuse — ÉCARTÉ

Exécuter du code sur la Clara BW pour écrire dans la base depuis l'intérieur.

- **Pour** : contrôle total du cycle de vie (on pourrait fermer la base soi-même).
- **Contre** : exige une **modification du firmware** (interdite par le cahier des
  charges) ; risque opérationnel élevé ; non réversible proprement.
- **Verdict** : ÉCARTÉ.

### 5.6 Technique MobileRead de renommage du fichier ouvert — ÉTUDIÉE, NON IMPLÉMENTÉE

Principe (sémantique POSIX/inodes) : renommer le fichier **pendant** qu'un
processus le tient ouvert — le descripteur suit l'objet renommé — puis déposer un
nouveau fichier à l'ancien nom. Le processus旧 continue d'écrire dans l'objet
**orphelin**, indépendamment du nouveau fichier.

**Nos simulations (S2, S3) :**

- **S2a** : sous **Windows**, une connexion SQLite **empêche le renommage**
  (`File.Move` échoue — modes de partage). La technique MobileRead cible le
  descripteur **côté appareil** (Linux), invisible pour Windows.
- **S2b** : avec un descripteur autorisant le partage `Delete`, le renommage
  réussit ; l'ancien descripteur référence l'objet renommé, le nouveau fichier est
  indépendant.
- **S3** : après remplacement, les écritures de l'ancien descripteur atterrissent
  dans **l'orphelin** et sont **perdues** pour quiconque rouvre le nouveau nom.

**Pourquoi non implémenté :** la technique supposerait de contrôler le
descripteur de **Nickel côté liseuse** — que nous n'avons pas depuis le PC. Et son
effet démontré (S3) est la **perte silencieuse** des écritures de l'ancien
détenteur : si Nickel tenait la base et continuait d'écrire (progression de
lecture, par exemple) dans l'orphelin, ces données seraient perdues sans erreur.
**Inacceptable sans preuve** du comportement de Nickel. Étudiée, documentée, non
implémentée.

### 5.7 Tableau comparatif

| Critère | Accès direct (lot A) | Copie temp. (Calibre) | **Remplacement contrôlé** | Fermeture côté Kobo | Composant liseuse |
|---|---|---|---|---|---|
| WAL externe laissé sur la liseuse | **Oui** (cause de l'incident) | Non (consolidé) | **Non** (consolidé) | Non | Non |
| Concurrence avec Nickel | **Oui, non maîtrisée** | Partielle | **Minimisée (fenêtre + échec propre)** | Éliminée | Éliminée |
| Réversibilité | Sauvegarde vérifiée | Non (pas de manifeste) | **Sauvegarde vérifiée + journal** | — | — |
| Implémentable depuis le PC | Oui | Oui | **Oui** | **Non** | Non (firmware) |
| Prouvé sûr sur ce firmware | **Non (incident)** | Non testé | **Non testé (à valider §10)** | — | — |
| Verdict | ÉCARTÉ | Inspirant | **RECOMMANDÉ** | Irrrecevable | ÉCARTÉ |

---

## 6. Architecture recommandée — remplacement contrôlé par fichier indépendant

### 6.1 Principes

1. **Jamais d'écriture dans la base appareil** : toute modification est appliquée
   sur une **copie de travail PC**.
2. **Jamais de WAL externe sur la liseuse** : le fichier installé est **consolidé**
   (fichier unique, sans sidecar) avant replacement.
3. **Remplacement uniquement sur base diagnostiquée fermée**, en **une seule**
   opération atomique qui **échoue proprement** si la base est détenue.
4. **Réversibilité totale** : sauvegarde vérifiée (manifeste + SHA-256) avant toute
   opération ; journal `KoboWriteJournal` ; pistes de restauration ciblée et globale.
5. **Aucune activation** tant que les conditions du §10 ne sont pas validées
   explicitement par l'utilisateur.

### 6.2 Les 12 étapes

| # | Étape | Détail | Point de rupture |
|---|---|---|---|
| 1 | **Détection et préconditions** | Périphérique présent ; schéma `Known` (`KoboSchemaAdapter`) ; `integrity_check` ok ; `DbVersion` relevé ; aucun lot en cours. | Abort si une précondition échoue — aucune écriture. |
| 2 | **Sauvegarde vérifiée** | `KoboBackupService.CreateVerifiedBackup` : `sqlite3_backup` depuis une connexion `ReadOnly` → PC ; manifeste sidecar + SHA-256 + `integrity_check` sur la copie. | Abort si sauvegarde impossible — **aucune écriture sans sauvegarde vérifiée**. |
| 3 | **Diagnostic « base fermée »** | Sidecars `-wal`/`-shm` **absents** ; SHA-256 du principal **== SHA de la sauvegarde** ; `mtime` stable échantillonné deux fois. Consigné dans le journal. | Si sidecars présents ou SHA divergent → abort (la base évolue ou est détenue). Heuristique — voir §7.2. |
| 4 | **Copie de travail sur PC** | Nouveau `sqlite3_backup` (connexion `ReadOnly`) → fichier de travail local, indépendant de l'appareil. | — |
| 5 | **Application des changements sur la copie** | Liste blanche `Title/Attribution/Series/SeriesNumber` ; re-vérification `ContentID` (`ContentType='6'`) + ISBN ; une seule `UPDATE … WHERE ContentID = $id AND ContentType='6'` ; transaction ; `changed == 1` sinon rollback. | Rollback si `changed != 1` ou erreur. |
| 6 | **Vérification de la copie** | `integrity_check` ok ; relecture des valeurs modifiées ; **diff des autres colonnes identique à l'avant-état**. | Abort si anomalie — appareil non touché. |
| 7 | **Consolidation en fichier unique** | `wal_checkpoint(TRUNCATE)` sur la copie de travail (validé par S5) → fichier principal complet, **aucun sidecar à porter**. | — |
| 8 | **Empreinte finale** | SHA-256 + taille de la copie consolidée ; SHA ancien conservé pour comparaison. | — |
| 9 | **Ré-vérification de l'état appareil** | Sidecars **toujours absents** ; SHA appareil **inchangé** depuis l'étape 2. | Si changé → abort et **reprise depuis l'étape 2** (la base a évolué entre-temps). |
| 10 | **Remplacement atomique** | `File.Move(copieTravail, devicePath, overwrite: true)` — **une seule** opération. Si le fichier appareil est détenu (Nickel a ré-ouvert), **Windows refuse → `IOException` → abort, appareil intact**. | Abort si le move échoue — appareil intact. |
| 11 | **Contrôles après remplacement** | Ouverture appareil en `ReadOnly` ; `integrity_check` ; relecture des valeurs ; SHA appareil **== étape 8**. | Si anomalie → alerte utilisateur + piste de restauration (étape 12). |
| 12 | **Journalisation, rapport, rollback** | `KoboWriteJournal` (lot + entrées par colonne) ; message utilisateur ; sauvegarde vérifiée **conservée** ; rollback = `RestoreColumns` ciblée (si valeurs inchangées depuis) ou `RestoreVerifiedBackup` globale (validation utilisateur). | — |

### 6.3 Ce que change par rapport au lot A

- **Suppression de l'écriture directe** : `OpenForWrite` n'est plus utilisé pour
  écrire sur l'appareil ; il ne reste que des ouvertures `ReadOnly` (sauvegarde,
  diagnostic, contrôles).
- **Ajout du diagnostic « base fermée »** (étapes 3 et 9) et du **remplacement
  atomique** (étape 10) — absents du lot A.
- **Conservation** de tout le mécanisme de garde du lot A : liste blanche,
  re-vérification `ContentID`/ISBN, sauvegarde vérifiée, `changed==1`, journal,
  intégrité avant/après, restauration ciblée.
- Le code du lot A (`KoboContentWriter`) **n'est pas supprimé** : il reste comme
  référence et pour les tests ; le nouveau writer implémente les 12 étapes et ne
  sera appelée que derrière `DeviceWritesAllowed` une fois validé (§10).

### 6.4 Points de rupture et aborts (résumé)

Chaque étape 1, 2, 3, 5, 6, 9, 10, 11 a un point de rupture explicite menant à un
**abort propre** (appareil intact ou rollback) ou à une **reprise contrôlée**
(étape 9 → retour étape 2). Aucun chemin ne laisse l'appareil dans un état
intermédiaire non documenté.

---

## 7. Risques et limites

### 7.1 Fenêtre de concurrence détection→remplacement

Entre l'étape 9 (ré-vérification « base fermée ») et l'étape 10 (move), Nickel
peut théoriquement ré-ouvrir la base. La fenêtre est **minimisée** (opérations
immédiatement consécutives, move en une seule instruction) mais **non nulle**. Si
Nickel ré-ouvre **et écrit** avant notre move, notre move écraserait une base en
cours d'écriture — même classe de risque que l'incident, mais à bien plus petite
échelle. **Atténuation** : le move échoue si la base est détenue au moment du move
(Windows) ; le risque résiduel est celui d'un ré-ouverture **et** écriture dans
l'intervalle — non éliminable sans contrôle du cycle de vie Nickel (§5.4).

### 7.2 La détection « base fermée » est heuristique

Les critères de l'étape 3 (sidecars absents, SHA stable, `mtime` stable) ne
**prouvent pas** que Nickel a fermé sa connexion : une connexion lecture idle ne
laissait pas de sidecar dans tous les cas, et le SHA ne change que si le principal
est réécrit. C'est le meilleur diagnostic **observable** depuis le PC, pas une
certitude. **Atténuation** : critères combinés + ré-vérification à l'étape 9 +
move atomique qui échoue si la base est détenue.

### 7.3 La corruption de l'incident n'est pas reproductible localement

S7b démontre le **mécanisme** (WAL d'une lignée réappliqué sur un principal
divergent → retour silencieux à l'ancienne lignée, intégrité ok sur une petite
base), mais la **corruption B-tree structurelle** de l'incident (entrelacement de
pages sur une base de 3,7 Mo avec écritures firmware concurrentes) n'a pas pu être
reproduite proprement en local. L'hypothèse §2.3 reste une **reconstruction
cohérente**, pas une preuve. **Conséquence** : l'architecture §6 doit être validée
par protocole réel (§10), pas seulement par simulations.

### 7.4 Risque résiduel si Nickel ré-ouvre la base

Voir §7.1. En complément : si le move réussit mais que Nickel avait déjà ré-ouvert
la base **en mémoire** avant le move, Nickel pourrait écrire par-dessus notre
fichier après coup. Non éliminable sans instrumenter le firmware. **Atténuation** :
contrôles après remplacement (étape 11) + redémarrage de la liseuse pendant la
validation (§10) + sauvegarde vérifiée conservée.

### 7.5 Limites de l'audit Calibre

- Le chemin d'**insertion** des lignes `content` (livres envoyés) n'est **pas dans
  `driver.py`** (aucun `INSERT INTO content` dans le fichier analysé) — mécanisme
  générique hors périmètre de cette mission (§4.3).
- Le chemin exact des **couvertures** n'a pas été audité en profondeur : les
  couvertures sont écrites comme **fichiers** sur la liseuse (`safe_image_id`,
  lignes 723/1322/3449) et supprimées avec le livre (lignes 3069–3070) ; `ImageId`
  est **lu** depuis `content` (lignes 602/2600) mais aucun `UPDATE … SET ImageId`
  n'a été trouvé dans `driver.py`.
- Ces limites ne changent pas les conclusions (Calibre ne touche pas les
  métadonnées sideloadées, ne laisse pas de WAL externe, se garde par version),
  mais justifient la consigne **« ne pas copier aveuglément Calibre »**.

### 7.6 Ce que cette architecture NE garantit PAS

- Elle ne garantit **pas** que le firmware acceptera le fichier remplacé sans
  réclamation (le firmware pourrait refuser une base « trop neuve » ou réindexer —
  à vérifier en validation réelle §10).
- Elle ne garantit **pas** l'absence totale de perte de données de progression si
  Nickel détient la base pendant le remplacement (risque résiduel §7.1/§7.4).
- Elle ne rend **pas** le lot C (`ReadStatus`) acceptable : seules les valeurs
  0/1/2 ont été observées ; le lot C reste interdit.
- Elle ne supprime **pas** la nécessité d'une validation réelle (§10).

---

## 8. Plan d'implémentation

### Phase 0 — Validation de ce document (CONDITION PRÉALABLE)

L'utilisateur valide l'architecture §6 et les conditions §10. **Aucune écriture
réelle avant cette validation.** `DeviceWritesAllowed` reste `false`.

### Phase 1 — Tests synthétiques A–H dans `KoboLibrary.Tests`

Portage des scénarios du harnais `kobo-sim` (hors dépôt) vers la suite de tests
existante, sur bases synthétiques (`KoboDatabaseBuilder`), sans appareil (détail
§9). Critère de succès : **8 tests verts**, chacun avec SHA-256 avant/après et
`integrity_check`.

### Phase 2 — Implémentation du writer « remplacement contrôlé »

Nouvelle classe (ex. `KoboControlledReplacementWriter`) implémentant les 12 étapes
§6.2, en réutilisant `KoboConnectionManager` (ouvertures `ReadOnly`),
`KoboBackupService` (sauvegarde vérifiée), `KoboWriteJournalRepository` (journal)
et `KoboSchemaAdapter` (garde de schéma). **Jamais appelée par l'UI** ;
`DeviceWritesAllowed` reste `false`. Tests unitaires sur bases synthétiques +
simulation deux processus.

### Phase 3 — Reprise du harnais de validation réelle

Adaptation du harnais `kobo-ecrite` (hors dépôt) pour piloter le nouveau writer
avec double confirmation (`etat` lecture seule puis `ecrire --confirme`), selon le
protocole §10.

### Phase 4 — Validation réelle (protocol §10) et décision d'activation

Exécution du protocole sur la Clara BW avec l'utilisateur présent. **Activation
(`DeviceWritesAllowed = true`) uniquement après validation explicite de
l'utilisateur** des résultats.

### Garde-fous transverses

- Toute nouvelle table/colonne passe par une migration incrémentale (`Migrate`).
- Aucune écriture sur les caches de couvertures ni sur `ReadStatus` avant
  observations complètes (règles projet).
- Les messages utilisateur restent en français, via `MessageBox`.

---

## 9. Tests synthétiques A–H

### 9.1 Harnais de simulation `kobo-sim` (résultats obtenus)

Harnais hors dépôt (`C:\Users\giugr\AppData\Local\Temp\opencode\kobo-sim\`),
**uniquement des dossiers temporaires locaux, jamais la liseuse**. Sortie de
référence : `kobo-sim/resultats.txt`. Résultats résumés (tous **conformes aux
attentes**) :

| Scé. | Objet | Résultat |
|---|---|---|
| **S1** | Écriture externe + connexion tenante ouverte (cas propre) | Après fermeture de l'écrivain, WAL **intégré au principal et sidecars supprimés** ; valeur persiste ; SHA principal changé. L'incident n'est **pas** ce cas propre. |
| **S2a** | Renommage pendant connexion SQLite ouverte (Windows) | **ÉCHOUÉ** (partages Windows) — la technique MobileRead cible le descripteur côté appareil (Linux). |
| **S2b** | Renommage avec descripteur `FileShare.Delete` | **Réussi** ; ancien descripteur suit l'objet renommé ; nouveau fichier indépendant. |
| **S3** | Écrivain obsolète après remplacement | Écritures de l'ancien descripteur **perdues** dans l'orphelin ; le nouveau nom ne les contient pas. |
| **S4** | Copie avec / sans WAL non checkpointé | Sans WAL : transaction **perdue** ; avec WAL : **préservée** ; intégrité de la copie avec WAL `ok`. |
| **S5** | `wal_checkpoint(TRUNCATE)` | WAL → 0 o, données **intégrées au principal** (SHA changé), valeur lue. |
| **S6** | API Backup et transaction non committée | Backup **exclut** la transaction non committée (ancienne valeur) ; l'inclut après `Commit`. Backup **sur la connexion écrivain elle-même → « database is locked »** (code 5) : le backup doit partir d'une **autre** connexion. |
| **S7a** | WAL laissé par processus tué + réouverture | Transaction **récupérée** à la réouverture (survit). |
| **S7b** | WAL lignée 1 réappliqué sur principal divergent (lignée 2) | Retour **silencieux** à la lignée 1 ; `integrity_check` **ok** sur petite base — mécanisme de risque de remplacement démontré. |
| **probe P1** | Opérations fichier sur fichier détenu par connexion SQLite | `File.OpenRead`/`File.Move` **échouent** ; `File.Open(RW, share RW)` réussit. |
| **probe P2** | Descripteur `FileShare.Read` fuité | Ouverture SQLite réussit mais `UPDATE` **échoue code 8** (`SQLITE_READONLY`) — cause racine des premiers échecs du harnais, corrigée. |

### 9.2 Suite de tests à porter dans `KoboLibrary.Tests` (A–H)

Chaque test : base synthétique (`KoboDatabaseBuilder`), dossier temporaire isolé,
**SHA-256 avant/après**, **`integrity_check`**, assertions explicites. Aucun
appareil réel.

| Test | Correspondance | Assertion principale |
|---|---|---|
| **A** | S1 | Écriture externe + connexion tenante : après fermeture de l'écrivain, WAL intégré/supprimé, valeur persiste, SHA changé, intégrité ok. |
| **B** | S2a/S2b | Renommage d'un fichier détenu : `IOException` sous Windows avec connexion SQLite ; réussit avec descripteur `FileShare.Delete` ; indépendance ancien/nouveau démontrée. |
| **C** | S3 | Écrivain obsolète après remplacement : marqueur présent dans l'orphelin, **absent** du nouveau nom (perte silencieuse documentée). |
| **D** | S6 | Backup API : exclut la transaction non committée, l'inclut après commit ; backup sur la connexion écrivain → erreur code 5. |
| **E** | S7a | Processus tué avec WAL : réouverture récupère la transaction ; intégrité ok. |
| **F** | S4 | Copie sans WAL → transaction perdue ; copie avec WAL → préservée ; intégrité de la copie avec WAL ok. |
| **G** | S7b | WAL lignée 1 sur principal divergent → retour lignée 1, intégrité ok (documente le risque de remplacement). |
| **H** | Intégration des 12 étapes §6.2 | Pipeline complet sur base synthétique : sauvegarde → copie de travail → `UPDATE` → consolidation → remplacement → vérification. SHA appareil == attendu, intégrité ok, valeurs appliquées, autres colonnes identiques, sauvegarde restaurable. |

**Note de portage :** le harnais `kobo-sim` utilise des sous-processus
(`Process.Start`) pour E/G ; le portage dans xUnit conservera cette approche
(sous-processus `dotnet` ou assembly de test rejouée) ou remplacera « processus tué »
par une fermeture brutale équivalente — à trancher à la Phase 1.

---

## 10. Conditions préalables à la validation réelle

**Aucune écriture réelle sur la liseuse tant que TOUTES les conditions suivantes
ne sont remplies :**

1. **Ce document validé explicitement par l'utilisateur** (architecture §6,
   risques §7).
2. **Tests A–H portés et verts** dans `KoboLibrary.Tests` (Phase 1) — synthétiques,
   sans appareil.
3. **Nouveau writer implémenté** (Phase 2), **jamais appelé par l'UI** ;
   `DeviceWritesAllowed` reste `false`.
4. **Pistes de restauration répétées** sur base synthétique (restauration ciblée
   `RestoreColumns` + restauration globale `RestoreVerifiedBackup`).
5. **Protocole de validation réelle** (Phase 3/4), exécuté avec l'utilisateur
   présent :
   - un **seul livre**, **une seule colonne** (`Title`) ;
   - appareil dans un état « base fermée » **documenté** (sidecars absents, SHA
     relevé) ;
   - **sauvegarde vérifiée** avec manifeste prise avant l'opération ;
   - remplacement suivi du **redémarrage de la liseuse** ;
   - vérification après redémarrage : `integrity_check` ok, **17 livres sideloadés**
     intacts, titre appliqué, **aucune perte de progression/signets** ;
   - base corrompue éventuelle **préservée comme preuve** (non supprimée).
6. **Validation explicite de l'utilisateur** des résultats avant toute activation
   (`DeviceWritesAllowed = true`) ou toute extension (autre colonne, autre livre,
   lots B/C).

**Rappel des interdits toujours en vigueur :** pas d'écriture sur les caches de
couvertures ; pas de `ReadStatus` (lot C — seules 0/1/2 observées) ; pas de
modification firmware ; respect de l'éjection USB.

---

## 11. Réponses précises aux dix questions sur le mécanisme Calibre

**Q1. Calibre ouvre-t-il la base de la liseuse en direct, et dans quel cas
uniquement ?**

Oui, par défaut. `Database.__init__` (`db.py`) tente une connexion **directe**
(`apsw.Connection(path_on_device)`) et pose `needs_copy = False` en cas de succès.
Le chemin de copie locale ne se déclenche **que** sur `apsw.IOError` (erreur d'E/S
à l'ouverture). En conditions normales, Calibre travaille donc directement sur la
base de la liseuse.

**Q2. Que fait `kobo_db_lock = RLock()` et contre quoi protège-t-il réellement ?**

Un verrou réentrant **process-wide**. Commentaire du code : « Any plugins not
running in the device thread must acquire this lock before trying to access the
Kobo database. » Il sérialise les accès **internes à Calibre** (threads/plugins
concurrents) vers la même connexion/fichier. Il **ne protège pas** contre un
processus externe (KoboLibrary, Nickel) — il ne couvre que le processus Calibre
lui-même.

**Q3. Quand le mécanisme de copie locale (`needs_copy`) se déclenche-t-il, et que
copie-t-il exactement ?**

Uniquement quand l'ouverture directe lève `apsw.IOError`. Il copie alors le fichier
**principal** dans un `PersistentTemporaryFile` (suffixe `-kobo-db.sqlite`) **et le
fichier `-wal` s'il existe** (`shutil.copy2`), puis se connecte à cette copie et
pose `needs_copy = True`. Tout le travail ultérieur se fait sur la copie PC.

**Q4. `copy_db` : détail des opérations et justification de l'ordre.**

1. `cache_flush()` (vidage du cache apsw, si version récente) ;
2. `wal_checkpoint(TRUNCATE)` — **intègre toutes les transactions WAL au principal
   et tronque le WAL à zéro** (validé par notre S5) ;
3. `sqlite3_backup` (API `dest.backup('main', conn, 'main')`) vers un fichier neuf
   `temp.sqlite` dans un `TemporaryDirectory` ;
4. `shutil.move(tempdb, dest_path)` — remplace la destination ;
5. gestion du `-wal` : s'il existe côté temporaire, `shutil.move` vers la
   destination ; sinon `os.remove` du WAL de destination.

L'ordre est délibéré : **checkpoint d'abord** (la copie ne dépend plus d'aucun
sidecar), **move ensuite** (remplacement de la destination). Appelé dans `__exit__`
uniquement si `needs_copy` **et aucune exception** — le résultat de la copie PC est
donc réécrit sur la liseuse. **Calibre ne laisse jamais de WAL externe subsister.**

**Q5. `CAN_SET_METADATA = ['collections']` : que cela implique-t-il sur les
métadonnées que Calibre écrit ?**

Le framework générique de Calibre ne sait définir que les **collections** comme
métadonnée pour Kobo. Titre/auteur/série ne sont écrits que par des chemins dédiés
(`set_core_metadata` ligne 4030, `set_series` ligne 3976, `___FileSize` lignes
3723–3726), **réservés aux livres que Calibre gère lui-même** — gardés par
`book.application_id is not None` (ligne 3326) ; les livres sideloadés non envoyés
par Calibre sont **ignorés** (ligne 3254). **Notre cas (« La psy », sideloadé) est
donc hors du périmètre de ce que Calibre écrit.**

**Q6. Comment Calibre insère-t-il et supprime-t-il des livres dans `content` ?**

- **Suppression** : `DELETE FROM content WHERE ContentID = ? AND Accessibility = 1
  AND …` (ligne 2858), gardée par `modify_database_check('delete_books')`
  (ligne 745) — limitée aux livres téléchargés (non empruntés) et gérés ;
  `delete_via_sql` (lignes 648/3016) supprime aussi les fichiers image associés.
- **Insertion** : `driver.py` ne contient **aucun `INSERT INTO content`** (seuls
  `INSERT INTO ShelfContent` ligne 3846 et `INSERT INTO "main"."Shelf"` ligne 3884).
  L'insertion des lignes `content` des livres envoyés passe par un mécanisme
  générique **hors de ce fichier** — non audité (limite §7.5).

**Q7. Comment Calibre gère-t-il les collections (Shelf/ShelfContent) et ReadStatus ?**

- **Collections** : tables `Shelf`/`ShelfContent` ; mises à jour via
  `update_device_database_collections` (gardes `modify_database_check` lignes
  1130/3152) ; insertion `ShelfContent` ligne 3846, `Shelf` ligne 3884 ; uniquement
  pour les livres à `application_id`. C'est la seule « métadonnée » que
  `CAN_SET_METADATA` autorise.
- **ReadStatus/progression** : **lus** pour la synchronisation ; écrits
  (`set_readstatus`, ligne 1193) pour les livres gérés, derrière les mêmes gardes
  de version et d'`application_id`.

**Q8. Que fait `modify_database_check` et pourquoi ce garde-fou existe-t-il ?**

Lignes 933–950 : si `self.dbversion > self.supported_dbversion` (`170` pour KOBO,
ligne 200) et que l'utilisateur n'a pas activé l'option « support newer firmware »,
Calibre lève `UserFeedback` : « database editing is disabled, to prevent
corruption. » Autrement dit, **Calibre désactive toute édition de base dès que le
firmware a poussé la base au-delà de sa version connue**, plutôt que de risquer une
corruption. **Notre Clara BW est en DbVersion 176 > 170** : avec le calibre actuel,
l'édition serait désactivée par défaut. Principe que notre politique
`Known`/`Incompatible`/`Unknown` (`KoboSchemaAdapter`) applique plus strictement.

**Q9. Calibre écrit-il des couvertures dans la base de la liseuse ?**

Les couvertures sont écrites comme **fichiers** sur la liseuse (chemins construits
via `safe_image_id`, lignes 723/1322/3449) et supprimées avec le livre (lignes
3069–3070 `_delete_images`). La colonne `ImageId` de `content` est **lue** (lignes
602/2600), mais **aucun `UPDATE … SET ImageId`** n'a été trouvé dans `driver.py`.
Le chemin d'insertion exact d'une nouvelle ligne `content` (et de son `ImageId`)
est hors du fichier analysé (limite §7.5). Calibre n'utilise pas d'« écriture WAL
externe » pour les couvertures : tout passe par les mêmes connexions gardées.

**Q10. Que faut-il réutiliser de Calibre pour KoboLibrary, et que ne faut-il surtout
pas copier ?**

**Réutiliser :**
- l'ordre **checkpoint `TRUNCATE` puis backup puis move** de `copy_db` (validé par
  S5/S6) — repris à l'étape 7 de notre architecture ;
- la discipline de **verrou process-wide** (notre `SemaphoreSlim` d'import et la
  sérialisation des opérations Kobo vont dans le même esprit) ;
- le **garde-fou de version** (`modify_database_check`) — notre `KoboSchemaAdapter`
  (`Known`/`Incompatible`/`Unknown`) est plus strict ;
- le principe **« ne toucher que ce que l'on gère »** (livres à `application_id`).

**Ne PAS copier :**
- l'**écriture directe** dès que l'ouverture réussit — notre incident prouve que le
  WAL externe n'est pas sûr sur ce firmware (§2) ;
- le **repli `needs_copy` tel quel** — il ne se déclenche que sur erreur d'E/S et
  réécrit sans diagnostic « base fermée », sans SHA de contrôle, sans manifeste ni
  re-vérification de l'état ; notre architecture ajoute ces gardes (§6) ;
- tout chemin qui **présumerait** une connaissance complète du schéma Kobo — notre
  politique conservatrice (lecture gardée par `PRAGMA table_info`, refus en cas de
  colonne utile manquante) doit être maintenue.

---

*Fin du document. Aucune écriture réelle n'a été effectuée sur la liseuse pendant
cette mission ; `DeviceWritesAllowed` reste `false` ; la phase lecture seule reste
validée. Toute suite est soumise à la validation explicite de l'utilisateur (§10).*