# Validation expérimentale locale de l'architecture de remplacement contrôlé

**Date : 19 décembre 2026** — prolonge `docs/kobo-analyse-mecanisme-ecriture.md`
(commit `e1c5fc8`) et `docs/kobo-rapport-premiere-ecriture-reelle.md`
(commit `a8a195f`).

**Objet :** réaliser, **avant toute implémentation applicative**, les tests
synthétiques A–H prévus par le rapport, les scénarios multiprocessus obligatoires
et l'étude des mécanismes Windows de détection d'un fichier détenu par un autre
processus.

**Périmètre strictement respecté :**

- **Aucune écriture, aucun accès même en lecture à la Kobo réelle (`D:`)** : le
  harnais ne crée et n'utilise que des fichiers dans des dossiers temporaires
  sur `C:`.
- **Aucune modification du writer applicatif** (`KoboContentWriter`,
  `KoboConnectionManager`, `KoboBackupService` inchangés).
- **`DeviceWritesAllowed` reste `false`** ; aucune activation.
- Toutes les expériences sont synthétiques (bases SQLite créées par le harnais,
  schéma simplifié : table `content` à 7 colonnes, `DbVersion` 176, mode WAL) et
  rejouables.

---

## 1. Verdict et principaux enseignements

1. **Les tests A–H du rapport sont réalisés et conformes** (processus séparés,
   identités, PIDs, SHA-256, sidecars, `integrity_check` mesurés). Le pipeline
   nominal en 12 étapes **réussit** ; les sept variantes de refus (détenteur
   SQLite, détenteur brut `rw`/`rwd`, sidecar WAL, cible modifiée par un tiers,
   manifeste absent, copie de travail altérée) **refusent sans que le writer ne
   modifie la cible**.
2. **Cinq corrections/confirmations importantes pour l'architecture** (§3, §4) :
   - **Le SHA-256 du backup n'est PAS égal au SHA-256 de la source** (ex.
     source `00A3AA591D3F58CF…`, backup `2AD620759549CA4C…`). L'étape 3 du
     rapport qui exigeait « SHA principal == SHA backup » est **fausse** ; il faut
     comparer le principal à son **SHA relevé avant l'opération (snapshot)**.
   - **Une connexion `ReadOnly` sur une base WAL laisse des sidecars** après
     fermeture (`-wal` 0 o, `-shm` 32 768 o), alors qu'une connexion
     **`ReadWrite` sans écriture les nettoie**. Les diagnostics/backups doivent
     utiliser `ReadWrite` sans écriture (ou un nettoyage RW encadré), sinon ils
     faussent le diagnostic « base fermée ».
   - **Une connexion tenante active empêche le checkpoint** à la fermeture de
     l'écrivain : WAL 4 152 o conservé, principal inchangé ; seul l'écrivain de
     la **dernière** connexion déclenche l'intégration. Le « cas propre » est
     donc celui où la fermeture dernière connexion intègre ; l'incident réel
     (sidecars traités par le firmware au redémarrage) reste anormal.
   - **Un seul `File.Move(src, cible, overwrite: true)` échoue dès que la cible
     est détenue** sous Windows (`UnauthorizedAccessException`,
     HResult `0x80070005`), y compris par un descripteur autorisant
     `FileShare.Delete` ; `File.Replace` et `File.Delete` échouent aussi
     (`0x80070020` ou `0x80070005`). En revanche, **renommer la cible** avec un
     descripteur partageant `Delete` réussit (le descripteur suit l'ancien
     objet) et `File.Delete` en différé réussit : d'où la règle **jamais de
     renommage préalable, jamais de suppression préalable, uniquement le
     remplacement atomique unique**.
   - **Aucun mécanisme Windows ne peut prouver que Nickel a libéré la base** :
     Nickel s'exécute dans le firmware Linux de la liseuse ; ses descripteurs ne
     sont pas des handles Windows. Le Restart Manager identifie parfaitement les
     PIDs des processus **Windows** détenteurs (tous types), mais est aveugle au
     côté appareil. Le diagnostic « base fermée » reste **heuristique** et doit
     être **conservateur** (§4).
3. **Recommandation finale** : architecture localement validée **sous conditions
   de sécurité strictes** (§5–§6). Les corrections du point 2 du §1 doivent être intégrées
   dans le futur writer ; la validation sur la Clara BW réelle reste une étape
   séparée, soumise aux conditions du rapport §10 et à une décision explicite de
   l'utilisateur.

---

## 2. Protocole, harnais et reproductibilité

- **Harnais** : `kobo-validation` (console .NET 10, `Microsoft.Data.Sqlite`
  10.0.16), hors dépôt, dans
  `C:\Users\giugr\AppData\Local\Temp\opencode\kobo-validation\`
  (`Program.cs`, `kobo-validation.csproj`).
- **Exécution** :
  `dotnet run --project ...\kobo-validation\kobo-validation.csproj` →
  crée un dossier `C:\Users\giugr\AppData\Local\Temp\kobo-validation-<guid>\`
  (jamais `D:`), exécute P-clean, P, A, B, C, D, E, F, G, O, H.
- **Sortie de référence de ce rapport** : dossier
  `…\kobo-validation-58f738c098694e8092ec2d97c79078f7\`, recopié dans le dossier
  du harnais sous `resultats.txt` (519 lignes) et `mesures.tsv` (131 lignes :
  1 en-tête + 130 mesures). Chaque mesure porte : scénario, étape, chemin,
  existence, taille, SHA-256 complet, identité `VolumeSerial:FileIndexHigh+Low`,
  mtime UTC, PID observateur, note.
- **Sous-processus réels** : `sqlite <db> rw|ro|idle|tx-open <titre>|kill-write
  <titre>`, `raw <fichier> rw|rwd|none|read r|rw`, `ecrire <db> <titre>`,
  `lire`, `integrite`, `colonnes`. Chaque processus imprime son PID et, pour
  les descripteurs bruts, l'identité de son handle (`GetFileInformationByHandle`).
- **Identité de fichier** : via `CreateFileW` accès 0 partage 7 (ou
  `FILE_READ_ATTRIBUTES`) + `GetFileInformationByHandle` → numéro de volume +
  index (identité stable à travers un renommage, nouvelle pour un nouveau
  fichier). Exemple de format : `D6C00CC1:000E0000000EC223`.
- **Contenus lus** : lus par chaque processus (`@valeur`, `@lire`, `@colonnes`,
  `@contenu`) et/ou par ouverture SQLite indépendante.
- **Reproductibilité** : les SHA-256 du banc synthétique sont déterministes pour
  une même séquence (initial `00A3AA591D3F58CF…`, backup `2AD620759549CA4C…`,
  travail consolidé après `Title='La psy [TEST]'` `6F5CBBB7163C60ED…`) ; les
  **PIDs, identités, chemins horodatés et GUID varient** à chaque exécution — les
  valeurs citées ci-dessous sont celles de l'exécution de référence.
- **Limite de traçabilité** : le harnais est conservé hors dépôt (comme
  `kobo-sim`) ; le portage dans `KoboLibrary.Tests` n'est pas fait dans cette
  mission (aucune modification du writer).

---

## 3. Scénarios testés et résultats reproductibles

### 3.1 P-clean — effets de nos propres ouvertures de diagnostic

Base synthétique WAL fermée proprement (16 384 o, SHA `00A3AA591D3F58CF…`,
`wal=absent`, `shm=absent`). Après chaque ouverture, on relève le SHA principal,
les tailles de `-wal`/`-shm` et `integrity_check` :

| Ouverture par le harnais | SHA principal | `-wal` / `-shm` après fermeture | Constat |
|---|---|---|---|
| `Mode=ReadOnly` + `SELECT Title` | inchangé | **0 o / 32 768 o** | sidecars laissés |
| `Mode=ReadOnly` + `PRAGMA integrity_check` | inchangé | **0 o / 32 768 o** | sidecars laissés |
| `Mode=ReadOnly` source de `BackupDatabase` | inchangé | **0 o / 32 768 o** | sidecars laissés |
| `Mode=ReadWrite` ouvert/fermé sans requête | inchangé | absent / absent | propre |
| `Mode=ReadWrite` + `SELECT Title` | inchangé | absent / absent | propre |
| `Mode=ReadWrite` + `PRAGMA integrity_check` | inchangé | absent / absent | propre |
| `Mode=ReadWrite` source de `BackupDatabase` | inchangé | absent / absent | propre |

Deux faits supplémentaires établis par ces cas :

- **Le backup a un SHA différent de la source** dans tous les cas :
  source `00A3AA591D3F58CF…`, copie `2AD620759549CA4C…` (le `sqlite3_backup`
  reconstruit l'en-tête / la disposition des pages ; titre et intégrité restent
  corrects — « La psy », `ok`). L'égalité SHA source/backup ne doit pas servir
  de contrôle.
- **`ReadOnly` n'est pas neutre** pour le diagnostic « sidecars absents » :
  nos propres lectures de contrôle peuvent fabriquer les sidecars qu'on
  interpréterait à tort comme un signe d'activité de Nickel.

### 3.2 A — Écriture directe pendant qu'un processus tient la connexion active

- **Chemin** : `…\a\KoboReader.sqlite` (16 384 o, identité de référence
  `D6C00CC1:000E0000000EC223`, SHA initial `00A3AA591D3F58CF…`).
- **Processus tenant** (`sqlite rw`, PID `23460`, connexion ouverte et
  engagée par un SELECT) : `identity=D6C00CC1:000E0000000EC223`,
  `wal=0 o`, `shm=32 768 o`, valeur « La psy ».
- **Second processus écrivain** (`ecrire`, PID `22484`) : transaction + COMMIT
  de `Title='La psy [TEST]'`, puis fermeture.
- **Après COMMIT + fermeture de l'écrivain, tenant actif** :
  `wal=4 152 o`, `shm=32 768 o`, **SHA principal inchangé
  (`00A3AA591D3F58CF…`)**. Le tenant lit `@valeur La psy [TEST]` ; un nouveau
  processus (PID `21112`) lit `La psy [TEST]`, `integrity=ok`.
- **Fermeture du tenant (dernière connexion)** : `wal=absent`, `shm=absent`,
  SHA principal `FAF3C310AC2C50EC…` (changé) ; réouverture (PID `20380`) :
  `La psy [TEST]`, `integrity=ok`.
- **A2 — perte des sidecars** : après arrêt brutal du tenant (`wal=4 152 o`,
  `shm=32 768 o`), suppression des sidecars → principal SHA `00A3AA591D3F58CF…`
  inchangé, valeur `La psy`, `integrity=ok` (transaction perdue).
- **Enseignement** : une connexion active engagée empêche le checkpoint à la
  fermeture de l'écrivain ; seul l'écrivain de la dernière connexion intègre le
  WAL. C'est le comportement normal observé ; l'incident réel (WAL traité par le
  firmware au redémarrage avec inversion de titre et corruption) reste distinct.

### 3.3 B — Refus quand une connexion SQLite tient le fichier

- **Chemin** : `…\b\KoboReader.sqlite`, identité `D6C00CC1:000E0000000EC23B`,
  SHA `00A3AA591D3F58CF…` ; tenant `sqlite rw` PID `30868` (wal 0 o, shm
  32 768 o, valeur « La psy »).
- Toutes les opérations de remplacement échouent :
  - `File.Move(principal → principal.ancien)` : `IOException` `0x80070020` ;
  - `File.Replace(source → principal, backup)` : `IOException` `0x80070020` ;
  - `File.Move(source → principal, overwrite:true)` : `UnauthorizedAccessException`
    `0x80070005` ;
  - `File.Delete(principal)` : `IOException` `0x80070020` ;
  - `Directory.Move(dossier parent)` : `IOException` `0x80070005`.
- **État après** : identité et SHA inchangés, tenant lit « La psy », Restart
  Manager = `pid=30868`, `integrity_check=ok`.

### 3.4 C — Descripteur survivant au renommage ; divergence et identité ancienne

**C1 — fichier binaire/textuel** (`…\c1\cible.bin`, 16 o, identité initiale
`D6C00CC1:00090000000EC23E`) :

- Détenteur brut PID `15188`, `FileShare.ReadWrite | FileShare.Delete`,
  accès `ReadWrite` ; identité de handle = identité initiale.
- `File.Move(cible → cible.ancien)` **RÉUSSI** ; recréation de `cible` =
  « NOUVEAU-FICHIER-PC » : `cible` identité `D6C00CC1:000E0000000EC243`
  (**≠ initiale**), `cible.ancien` identité `D6C00CC1:00090000000EC23E`
  (**= initiale**).
- Écriture du détenteur via son handle : `cible.ancien` contient
  `CONTENU-ORIGINAL|MARQUE-ANCIEN-DESCRIPTEUR` (SHA ancien
  `68E1A4DA6733F2FD…`, SHA cible `EC6C4A24CC9E3AA2…`). Le détenteur relit
  `@contenu CONTENU-ORIGINAL|MARQUE-ANCIEN-DESCRIPTEUR` ; `cible` ne contient
  pas la marque.
- `File.Delete(cible.ancien)` **RÉUSSI** (suppression différée) : `ancien`
  n'existe plus dans le répertoire, mais le détenteur lit encore ses octets ;
  après fermeture du détenteur, l'objet disparaît ; `cible` reste intacte.

**C2 — base SQLite remplacée mais tenue sous son ancienne identité**
(`…\c2\KoboReader.sqlite`, 16 384 o, identité initiale
`D6C00CC1:000E0000000EC244`) :

- Détenteur brut PID `21144` sur la base (`rwd`, ReadWrite) ; identité de
  handle = `D6C00CC1:000E0000000EC244`.
- `File.Move(base → base.ancien)` **RÉUSSI** ; nouvelle base SQLite
  indépendante créée sous le nom d'origine (titre `version-PC`) : identité
  `D6C00CC1:00130000000EC24A` (**≠ ancienne**), `integrity=ok` ; ancienne
  (`base.ancien`) conserve `D6C00CC1:000E0000000EC244`, sans sidecar.
- Le détenteur écrit dans l'ancien objet (taille 16 407 o, marque
  `ECRITURE-ANCIEN-NICKEL` présente dans `base.ancien`, absente de `cible`) ;
  un nouveau processus (PID `32868`) lit la nouvelle base : `version-PC`,
  `integrity=ok`.
- **Restart Manager** : sur `base.ancien` → `pid=21144` ; sur le nouveau
  chemin `base` → `aucun`.
- `File.Delete(base.ancien)` pendant qu'il est tenu : **RÉUSSI** (différé) ;
  la nouvelle base reste `integrity=ok`, titre `version-PC` ; après fermeture
  du détenteur, `base.ancien` reste absent.

### 3.5 D — API Backup : transaction non committée et backup sur la connexion écrivain

- Base `…\d\KoboReader.sqlite` ; écrivain A PID `13028` en transaction ouverte
  non committée (`Title='non-commite'`).
- Backup depuis une **connexion séparée** pendant la transaction : copie
  `…\d\backup-pendant-tx.sqlite` (identité `D6C00CC1:00100000000EC257`),
  titre **« La psy »** (non committée exclue), `integrity=ok`, SHA
  `2AD620759549CA4C…`.
- Après `commit` de A : copie `…\d\backup-apres-commit.sqlite` (identité
  `D6C00CC1:00120000000EC25D`), titre **« non-commite »**, `integrity=ok`.
- Backup sur la **connexion écrivain elle-même** avec transaction ouverte :
  **ÉCHEC code SQLite 5** — « database is locked ».

### 3.6 E — WAL laissé par un processus tué ; réouverture

- Base `…\e\KoboReader.sqlite` (SHA initial `00A3AA591D3F58CF…`, identité
  `D6C00CC1:001D0000000EC256`) ; processus `kill-write` PID `12044` : écrit
  `ecrit-puis-tue`, COMMIT, puis est tué (`Kill(true)`).
- **Après arrêt brutal** : principal SHA `00A3AA591D3F58CF…` inchangé,
  `wal=4 152 o`, `shm=32 768 o`.
- **Réouverture ReadOnly** (PID `27692`) : lit `ecrit-puis-tue`,
  `integrity=ok`, mais `wal=4 152 o` reste, SHA principal inchangé (pas de
  checkpoint en lecture seule).
- **Réouverture/fermeture ReadWrite sans écriture** : lit `ecrit-puis-tue`,
  `integrity=ok`, `wal=absent`, `shm=absent`, SHA principal
  `103383938B600AEE…` (changé : le WAL récupéré est intégré).

### 3.7 F — Copie indépendante avec WAL non checkpointé ; avec/sans WAL ; consolidation

- Source `…\f\source\KoboReader.sqlite` issue d'un `kill-write`
  (`dans-le-wal`) : principal 16 384 o SHA `00A3AA591D3F58CF…`,
  `wal=4 152 o`, `shm=32 768 o`, identité `D6C00CC1:000E0000000EC276`.
- **Copie SANS le WAL** (`…\f\sans-wal\KoboReader.sqlite`, identité
  `D6C00CC1:000E0000000EC27D`) : titre **« La psy »** (transaction perdue),
  `integrity=ok`, SHA `00A3AA591D3F58CF…`.
- **Copie AVEC le WAL, sans `-shm`** (`…\f\avec-wal\KoboReader.sqlite`,
  identité `D6C00CC1:000E0000000EC283`, `wal=4 152 o`, `shm=absent`,
  principal SHA `00A3AA591D3F58CF…`) : lue par un nouveau processus (PID
  `19480`) → **« dans-le-wal »**, `integrity=ok`.
- **Consolidation** `PRAGMA wal_checkpoint(TRUNCATE)` sur la copie :
  `wal=absent`, `shm=absent`, valeur **« dans-le-wal »**, `integrity=ok`,
  SHA `A0B5886DC3B87830…` (intégré, changé).
- C'est la procédure de référence pour produire une copie indépendante
  exploitable : copie avec `-wal` → lecture/contrôle → `TRUNCATE` → fichier
  unique sans sidecar.

### 3.8 G — WAL d'une lignée réappliqué sur un principal divergent

- Initial commun : SHA `00A3AA591D3F58CF…`.
- **Lignée 1** (`…\g\a\KoboReader.sqlite`) : écriture `lignee-1` committée dans
  le WAL par processus tué → principal SHA `00A3AA591D3F58CF…` inchangé,
  `wal=4 152 o` (SHA WAL `46FE0F5997163644…`, sauvegardé sous
  `…\g\wal-lignee1.bin`).
- **Lignée 2** (`…\g\b\KoboReader.sqlite`) : écriture `lignee-2` + `VACUUM`,
  fermeture propre → principal divergent SHA `7FD9386537013127…`,
  `wal=absent`, `shm=absent`, titre « lignee-2 », `integrity=ok`.
- Après nos lectures `ReadOnly` de diagnostic, `-wal` 0 o / `-shm` 32 768 o
  réapparaissent (cf. §3.1) : ils sont supprimés explicitement avant
  l'expérience (ils venaient de nos lectures, pas de la lignée 2).
- WAL de lignée 1 copié sous le nom de la base B → lecture ReadOnly (PID
  `33268`) : titre **`lignee-1`**, `integrity=ok` ; principal B toujours
  `7FD9386537013127…`, `wal=4 152 o`.
- Réouverture/fermeture ReadWrite : titre **`lignee-1`**, `integrity=ok`,
  `wal=absent`, `shm=absent`, principal SHA **`733EEEB716AC7C02…`** (≠ lignée
  2). **La lignée 2 a été silencieusement remplacée par la lignée 1** ;
  l'intégrité reste `ok` sur cette petite base (le mécanisme est démontré, la
  corruption B-tree de l'incident réel n'est pas reproduite).

### 3.9 O — Ordres de fermeture et réouverture après « redémarrage »

- **O1 (écrivain fermé en premier, tenant ouvert)** : tenant PID `33492`,
  écrivain PID `17952` (`O1`) : après fermeture écrivain `wal=4 152 o`, SHA
  principal `00A3AA591D3F58CF…` inchangé, tenant lit `O1` ; fermeture du
  tenant → `wal=absent`, `shm=absent`, SHA `41DC84D897E7FAF8…` changé ;
  réouverture PID `10640` : `O1`, `integrity=ok`.
- **O2 (tenant fermé en premier, écrivain encore ouvert)** : tenant PID
  `33360`, écrivain PID `2416` ; après COMMIT `wal=4 152 o`, principal
  inchangé ; fermeture du tenant → **WAL toujours 4 152 o**, principal
  inchangé (l'écrivain détient encore la connexion) ; fermeture de
  l'écrivain → `wal=absent`, `shm=absent`, SHA `B5490F09F76AF4DF…` changé ;
  réouverture PID `28488` : `O2`, `integrity=ok`.
- **O3 (arrêt brutal des deux)** : `wal=4 152 o`, `shm=32 768 o` ;
  réouverture PID `24536` : `O3`, `integrity=ok`.

### 3.10 H — Pipeline contrôlé en 12 étapes et variantes de refus

**H[nominal] — réussite complète.** Chemin cible
`…\h\nominal\KoboReader.sqlite` (identité initiale
`D6C00CC1:00140000000EC2B2`, SHA `00A3AA591D3F58CF…`, `integrity=ok`,
sidecars absents, SHA inchangé après diagnostic) :

| Étape | Résultat mesuré |
|---|---|
| 1 Préconditions | préconditions ok, sidecars absents, SHA inchangé après diagnostic (connexion RW sans écriture) |
| 2 Sauvegarde vérifiée | `…\h\nominal\sauvegardes\KoboReader-20261219-162232-124.sqlite`, identité `D6C00CC1:00100000000EC2B4`, SHA `2AD620759549CA4C…`, titre « La psy », `integrity=ok` |
| 3 Diagnostic base fermée | sidecars absents, SHA cible `00A3AA591D3F58CF…`, mtime stable ; **SHA backup `2AD620759549CA4C…` ≠ SHA cible** |
| 4 Copie de travail | `…\h\nominal\KoboReader.sqlite.nouveau`, identité `D6C00CC1:000E0000000EC2B9` (≠ cible), SHA `2AD620759549CA4C…` |
| 5 Application des changements | `Title` : `La psy` → `La psy [TEST]` ; `ContentType=6; Attribution=Freida McFadden; Series=Serie test; SeriesNumber=1; ReadStatus=0` **inchangés** |
| 6 Vérification copie | `integrity=ok`, colonnes conformes, `wal=absent`, `shm=absent` |
| 7 Consolidation `TRUNCATE` | `wal=absent`, `shm=absent` |
| 8 Empreinte finale | SHA `6F5CBBB7163C60ED…`, taille 16 384 o, `integrity=ok`, sidecars absents |
| 9 Ré-vérification cible | sidecars absents, SHA cible inchangé, SHA travail inchangé |
| 10 Remplacement atomique | **RÉUSSI** : identité cible `D6C00CC1:000E0000000EC2B9` (= identité travail avant), SHA cible `6F5CBBB7163C60ED…` (= travail) |
| 11 Post-vérification | `integrity=ok`, `Title=La psy [TEST]`, autres colonnes identiques, `wal=absent`, `shm=absent` |
| 12 Journal | lot `H-nominal`, colonne `Title`, avant `La psy`, après `La psy [TEST]`, état `succes`, sauvegarde conservée |

**H — variantes de refus (toutes refusent, cible non modifiée par le writer) :**

| Variante | Condition observée | Résultat | État cible après refus |
|---|---|---|---|
| `detenu-sqlite` | teneur SQLite PID `9624` avant étape 10 ; Restart Manager `pid=9624` | `File.Move(overwrite)` → `UnauthorizedAccessException` `0x80070005` ; REFUS étape 10 | SHA `00A3AA591D3F58CF…`, identité `D6C00CC1:00140000000EC2BA` inchangés, `integrity=ok`, lecteur détenteur « La psy » |
| `detenu-raw-rw` | teneur brut `rw` PID `9960` ; Restart Manager `pid=9960` | même échec `0x80070005` ; REFUS étape 10 | inchangée (SHA/identité), `integrity=ok` |
| `detenu-raw-rwd` | teneur brut `rwd` (`Share.Delete`) PID `1712` ; Restart Manager `pid=1712` | même échec `0x80070005` ; REFUS étape 10 | inchangée, `integrity=ok` |
| `sidecar-wal` | écriture préalable PID `16328` (`en-attente`), `wal=4 152 o`, principal `00A3AA591D3F58CF…` inchangé | REFUS étape 3 (`sidecar -wal/-shm présent`) ; backup pris `titre=en-attente`, SHA `61B35B02450E9461…` | principal inchangé jusqu'à la fermeture du détenteur ; valeur `en-attente` lisible via WAL ; `integrity=ok` |
| `sha-divergent` | tiers PID `28692` écrit `evolution-nickel` avant étape 9 → SHA cible `BD93E6C4E223FD08…` ≠ snapshot | REFUS étape 9 (`SHA du principal modifié depuis le snapshot`) | cible conservée avec `Title=evolution-nickel`, `integrity=ok` (le writer n'a pas touché) |
| `backup-manifeste` | manifeste de sauvegarde absent | REFUS étape 2 (`sauvegarde non vérifiée`) | SHA `00A3AA591D3F58CF…`, identité `D6C00CC1:00110000000EC428` inchangés, `integrity=ok` |
| `travail-modifie` | copie de travail altérée après empreinte (`X` ajouté) | REFUS étape 9 (`SHA de la copie de travail modifié`) | cible SHA `00A3AA591D3F58CF…`/identité inchangés, `integrity=ok` |

### 3.11 Couverture des scénarios obligatoires

| Scénario obligatoire | Test(s) / preuve |
|---|---|
| Un processus ouvre la base et conserve sa connexion | A (tenant PID `23460`), B (PID `30868`), O (PIDs `33492`, `33360`), P (`sqlite-rw`, `sqlite-ro`, `sqlite-idle`, `sqlite-tx`) |
| Un deuxième processus tente une écriture | A écrivain PID `22484` (`La psy [TEST]`), O1 écrivain PID `17952` (`O1`), O2 écrivain PID `2416` |
| Le premier processus conserve son descripteur après renommage | C1 PID `15188` (handle reste `…00090000000EC23E`), C2 PID `21144` (handle reste `…000E0000000EC244`) |
| Un nouveau fichier est créé sous le nom d'origine | C1 nouvelle `cible` identité `…000E0000000EC243` (`NOUVEAU-FICHIER-PC`) ; C2 nouvelle base SQLite identité `…00130000000EC24A` (`version-PC`, `integrity=ok`) |
| Les deux processus écrivent dans leurs fichiers respectifs | C1 : détenteur ajoute `|MARQUE-ANCIEN-DESCRIPTEUR` dans l'ancien, la cible ne la contient pas ; C2 : détenteur écrit `ECRITURE-ANCIEN-NICKEL` dans l'ancien, nouvelle base reste `version-PC` |
| Un remplacement est tenté alors qu'un processus détient encore l'ancien fichier | B (toutes opérations échouent), P (overwrite échoue `0x80070005` sur tous types), H `detenu-*` ; cas de risque C1/C2 (ancien descripteur vers objet orphelin) |
| Un WAL contenant des transactions non checkpointées est présent | A (`wal=4 152 o`), E (`wal=4 152 o`), F source (`wal=4 152 o`), H `sidecar-wal` |
| Une copie indépendante est créée et consolidée | F (copie avec WAL sans `-shm`, puis `TRUNCATE` → SHA `A0B5886DC3B87830…`, `integrity=ok`) ; H étapes 2/4/7 |
| Les connexions sont fermées dans différents ordres | O1 (écrivain d'abord), O2 (tenant d'abord), O3 (arrêt brutal des deux), A |
| La base est rouverte après simulation d'un redémarrage | A (réouverture PID `20380`), E (réouverture PIDs `27692`/`26780`), O1/O2/O3, G (réouverture RW après WAL réappliqué) |

---

## 4. Point bloquant — détection de Nickel et mécanismes Windows

### 4.1 Matrice observée des types de détenteurs (processus séparés)

Légende : **OK** = opération réussie ; **ÉCHEC** = refusée (sharing / accès) ;
`err33` = `ERROR_LOCK_VIOLATION` ; `err32` = partage empêchant même l'ouverture
du parent. « Sidecars » = état pendant que le détenteur est ouvert.

| Détenteur (PID ex.) | OpenRead | Open RW partage RW | Exclusive | LockFileEx entier | Restart Manager | Renommer cible | Overwrite `File.Move` | Delete cible | Sidecars | Le détenteur peut écrire |
|---|---|---|---|---|---|---|---|---|---|---|
| `sqlite-rw` 12992 | ÉCHEC | OK | ÉCHEC | ÉCHEC err33 | pid 12992 | ÉCHEC | ÉCHEC `0x80070005` | ÉCHEC | wal 0 / shm 32 768 | Oui (`@ok`) |
| `sqlite-ro` 5232 | **OK** | OK | ÉCHEC | ÉCHEC err33 | pid 5232 | non testé | non testé | non testé | wal 0 / shm 32 768 | Non (code 8 `readonly`) |
| `sqlite-idle` 21436 (connexion ouverte sans requête) | ÉCHEC | OK | ÉCHEC | **verrou ACQUIS** | pid 21436 | non testé | non testé | non testé | **absent / absent** | Oui (crée alors le WAL) |
| `sqlite-tx` 2292 (transaction non committée) | ÉCHEC | OK | ÉCHEC | ÉCHEC err33 | pid 2292 | non testé | non testé | non testé | wal 0 / shm 32 768 | n/a (tx ouverte) ; `BEGIN IMMEDIATE` parent = **ÉCHEC code 5** |
| `raw` `rwd` ReadWrite 5088 | ÉCHEC | OK | ÉCHEC | verrou ACQUIS | pid 5088 | **OK** (chemin renommé) | ÉCHEC `0x80070005` | **OK** (différé) | absent | Oui |
| `raw` `rw` ReadWrite 17656 | ÉCHEC | OK | ÉCHEC | verrou ACQUIS | pid 17656 | ÉCHEC | ÉCHEC `0x80070005` | ÉCHEC | absent | Oui |
| `raw` `none` ReadWrite 25092 | ÉCHEC | ÉCHEC | ÉCHEC | ouverture parent impossible err32 | pid 25092 | ÉCHEC | ÉCHEC `0x80070005` | ÉCHEC | absent | Oui |
| `raw` `rw` Read seul 7244 | **OK** | OK | ÉCHEC | verrou ACQUIS | pid 7244 | ÉCHEC | ÉCHEC `0x80070005` | ÉCHEC | absent | Non (`Stream does not support writing`) |

Compléments observés dans tous les cas :

- `CreateFileW` **accès 0, partage 7** (lecture de métadonnées/identité)
  **RÉUSSIT toujours**, même quand toutes les autres ouvertures échouent
  (détenteur `raw none`). Ce n'est donc **pas** un test de disponibilité.
- `Restart Manager` (`RmGetList`) retourne le **PID + nom d'application** pour
  tous les détenteurs Windows testés, y compris `sqlite-idle` et `raw none`.
- `File.Delete` sur un fichier tenu avec `Share.Delete` réussit en différé :
  le chemin disparaît (`File.Exists = false`) mais le détenteur lit/écrit
  encore l'objet jusqu'à sa fermeture.
- `File.Move(src, cible, overwrite: true)` échoue (`0x80070005`) dans **tous**
  les cas où la cible a un handle ouvert, y compris `raw rwd` (partage Delete).

### 4.2 Distinguer les six notions (et ce que chaque test ne prouve pas)

1. **Fichier ouvert** : un handle existe. Détecté Windows-side par
   l'ouverture exclusive (échoue si un handle Windows existe), par le Restart
   Manager (donne le PID) et indirectement par `OpenRead` si le partage est
   incompatible. **Non détecté** par une ouverture RW avec partage RW (elle
   réussit contre `sqlite-rw`, `sqlite-ro`, `sqlite-idle`, `raw rw`, `raw rwd`)
   ni par l'accès 0 (toujours réussi). Un fichier ouvert n'est donc ni « fermé
   pour nous », ni « non modifiable par nous » : en A/O, un second processus a
   écrit via SQLite pendant que le tenant était ouvert.
2. **Fichier verrouillé** : verrou de plage d'octets (OS) ou verrou SQLite.
   `LockFileEx` échoue `err33` contre `sqlite-rw`/`sqlite-ro`/`sqlite-tx` mais
   **réussit** contre `sqlite-idle` et tous les détenteurs bruts : il ne détecte
   que les verrous effectivement posés, pas les handles ouverts. À l'inverse,
   un verrou acquis ne prouve pas l'absence d'un détenteur. Côté SQLite,
   `BEGIN IMMEDIATE` (busy_timeout 0) échoue code 5 seulement contre une
   transaction d'écriture ouverte (`sqlite-tx`) ; il réussit contre un tenant
   en lecture ou une connexion idle.
3. **Connexion SQLite active** :
   - `sqlite-rw` engagée : handle sur le principal + `-wal`/`-shm` (0 / 32 768 o),
     verrou de fichier (LockFileEx err33), handle détecté par RM ; lecture par
     un autre processus OK ; écriture SQLite possible par un autre processus
     (sérialisée par SQLite).
   - `sqlite-ro` : handle + sidecars (0 / 32 768 o), LockFileEx err33, RM ;
     `OpenRead` d'un tiers réussit ; écritures du tenant refusées code 8 ; à la
     fermeture **les sidecars restent** (0 / 32 768 o).
   - `sqlite-idle` : `Open()` sans requête tient déjà le handle principal (RM le
     voit, `OpenRead` échoue, ouverture exclusive échoue) mais **aucun sidecar**
     et **aucun verrou SQLite/OS** ; la première requête crée les sidecars.
   - `sqlite-tx` : comme une connexion engagée + verrou d'écriture visible par
     `BEGIN IMMEDIATE` code 5 d'un autre processus.
4. **Processus qui conserve un descripteur** : après renommage (C1/C2) ou
   suppression différée, le handle reste attaché à l'**objet/identité
   d'origine** ; le processus continue de lire et d'écrire cet objet. Le
   Restart Manager retrouve le PID via le **chemin renommé** (`base.ancien` →
   `pid=21144`) et ne voit **rien** sur le nouveau chemin `base` (`aucun`).
5. **Processus qui peut encore écrire** : capacité propre au détenteur
   (`sqlite-rw` oui, `sqlite-ro` non code 8, `raw rw` oui, `raw read` non,
   `raw none` oui) ; et capacité d'un **autre** processus : `File.Open(RW,
   partage RW)` réussit contre tous les détenteurs sauf `raw none` ; en A/O, un
   second processus ouvre SQLite et committait pendant que le tenant était
   ouvert (WAL), sans erreur. Donc « ouverture en écriture réussie » et «
   fichier apparemment libre » ne signifient pas « base fermée par Nickel ».
6. **Fichier remplacé mais toujours ouvert sous son ancienne identité** :
   l'identité de fichier change pour le nouveau chemin (C1 :
   `…0EC243` vs `…0EC23E` ; C2 : `…0EC24A` vs `…0EC244` ; H nominal :
   `…0EC2B9` travail → même identité sur la cible après move) tandis que le
   handle de l'ancien détenteur conserve l'ancienne identité. Les écritures de
   l'ancien détenteur vont dans l'objet orphelin (C1/C2/G), invisibles sous le
   nouveau nom ; `File.Delete` différé réussit mais l'objet survit dans le
   handle. C'est pourquoi **un remplacement ne doit jamais commencer par un
   renommage ou une suppression de la cible** : sur Windows, le `Move`
   overwrite échoue face au handle détenu ; une approche rename-puis-recopie
   réussirait avec `Share.Delete` et produirait exactement cette perte
   silencieuse.

### 4.3 Mécanismes étudiés et limites

| Mécanisme | Ce qu'il voit | Limites / pièges |
|---|---|---|
| Modes de partage `CreateFile` / `.NET File.Open` | conflits avec les handles **Windows** | `OpenRead` échoue ou réussit selon le partage du détenteur (`sqlite-ro` et `raw read` : OK) ; `Open RW` réussit contre presque tous ; accès 0 réussit toujours ; côté appareil (Nickel), aucun de ces conflits n'est visible depuis Windows. |
| Ouverture exclusive (`FileShare.None`) | la présence d'un handle Windows (tous types) | échoue aussi à cause d'antivirus/indexeurs ; réussit quand **seul** Nickel (côté firmware) détient la base ; ne prouve rien. |
| `LockFileEx` (plage entière, échec immédiat) | verrous de plage d'octets | ne voit pas `sqlite-idle` ni les descripteurs bruts (verrou acquis) ; ne voit pas les connexions lecture pure ; ne prouve pas l'absence de handle. |
| SQLite `BEGIN IMMEDIATE` / verrouillage SQLite | transaction d'écriture active (code 5) | réussit contre connexion idle ou lectrice ; ne détecte pas la présence d'une connexion ; dépend du `busy_timeout`. |
| `File.Move` overwrite / `File.Replace` / `File.Delete` | disponibilité au remplacement/suppression au sens Windows | `Move overwrite` échoue `0x80070005` si cible ouverte (bon garde-fou) ; `File.Replace` échoue `0x80070020` ; `Delete` et renommage **réussissent** si `Share.Delete` (danger : jamais s'en servir comme test). |
| Restart Manager (`RmGetList`) | PIDs des processus **Windows** ayant des handles/sections sur le chemin | aveugle aux processus hors Windows (Nickel) ; le chemin doit exister ; dépend des droits ; fenêtre de course entre l'appel et l'action ; ne voit pas un fichier supprimé en différé (`chemin inexistant`). |
| Énumération de handles (`NtQuerySystemInformation`/Sysinternals Handle) | handles Windows par processus (non utilisée ici) | mêmes limites Windows-only, privilèges requis, coût, fragilité ; ne voit pas Nickel. |
| Identité de fichier (`GetFileInformationByHandle` : volume + index) | identité stable, détection renommage vs nouveau fichier, comparaison avant/après remplacement | ne renseigne pas sur les autres détenteurs ; index peut être réutilisé par le FS après suppression (comparer aussi SHA/taille). |
| Sidecars `-wal` / `-shm` | trace visible de connexions SQLite WAL / restes | présence possible par nos propres diagnostics `ReadOnly`, par des restes, ou par Nickel ; **absence non probante** (connexion idle, fermée ou lecture sans WAL) ; à traiter comme un signal parmi d'autres. |

### 4.4 Limite fondamentale : Windows local ≠ Nickel dans le firmware Kobo

- Les expériences ci-dessus sont réalisées sur **NTFS local (`C:`)**, avec des
  processus Windows concurrents : les violations de partage Windows
  (`0x80070020`, `0x80070005`) sont appliquées par le gestionnaire d'E/S de
  Windows entre **handles Windows**.
- **Nickel s'exécute sur la liseuse (firmware Linux)** ; son accès à la base
  n'est pas un handle Windows visible : aucun outil Windows (Restart Manager,
  énumération de handles, ouverture exclusive, `LockFileEx`) ne peut le voir.
  La liseuse est montée en **masse de stockage USB** (ce n'est pas un système
  de fichiers réseau) : les opérations `File.Move`/`Delete` sur `D:` sont
  exécutées par le firmware via USB MSC, dont le comportement vis-à-vis d'une
  base ouverte par Nickel est **inconnu et non testé ici** (nous n'avons pas
  touché `D:`).
- **Conséquence** : une « base fermée » ne peut jamais être **prouvée** depuis
  le PC. Le diagnostic ne peut être qu'heuristique et **conservateur** ; le
  test de remplacement doit être un **échec propre** si les signaux sont
  mauvais, et la validation réelle devra être encadrée par le protocole §10 du
  rapport d'analyse.

### 4.5 Stratégie de détection conservatrice proposée

À appliquer par le futur writer (non implémenté ici) :

1. **Aucune sonde `ReadOnly` sur la base appareil** pendant la phase de
   diagnostic/remplacement : utiliser des connexions `ReadWrite` **sans
   écriture** (vérifiées : SHA/principal inchangés, aucun sidecar laissé sur
   base fermée). Si une lecture `ReadOnly` a déjà eu lieu (outils externes,
   ancienne version), considérer les sidecars présents comme suspects et
   refuser.
2. **Séquence de diagnostic avant remplacement** :
   - refuser si la base est absente/illisible ou `integrity_check` (via RW sans
     écriture) ≠ `ok` ;
   - refuser si `-wal` ou `-shm` existe (même 0 o) au moment du diagnostic ;
   - relever **snapshot** : SHA-256 complet du principal, taille, identité
     (volume + index), mtime UTC ; **ne comparer jamais au SHA du backup**
     (différent par construction), seulement au snapshot ;
   - refaire deux prélèvements espacés (p. ex. ≥ 1 s) et refuser si SHA,
     taille, mtime, identité ou existence/taille des sidecars ont changé ;
   - exécuter le **Restart Manager** sur le principal, `-wal`, `-shm` : si un
     PID est listé (autre que le processus courant), refuser ; si l'API
     échoue/est indisponible, refuser par prudence (ou traiter comme un signal
     « non sûr ») ; noter que cela ne couvre que les processus Windows ;
   - tenter une ouverture exclusive (lecture/écriture, partage `None`) puis la
     fermer immédiatement : si elle échoue → refuser ; **si elle réussit, cela
     ne prouve pas que Nickel est fermé** (signal Windows seulement) ;
   - vérifier que la cible est sur un volume local/amovible accessible et que
     le fichier de travail sera créé sur **le même volume que la cible**
     (un `Move` inter-volume n'est pas atomique : refuser si seul un autre
     volume est disponible).
3. **Sauvegarde vérifiée** avant toute modification : source RW sans écriture
   (ou RO suivie d'une remise en état RW et d'un nouveau diagnostic sidecars),
   `sqlite3_backup`, manifeste + SHA + `integrity_check` sur la copie ;
   conserver le SHA de la sauvegarde pour le manifeste, mais contrôler la cible
   contre le **snapshot**.
4. **Copie de travail sur le PC** (même volume que la cible pour le futur
   fichier déposé) : `sqlite3_backup` depuis une connexion RW sans écriture ;
   appliquer la liste blanche + re-vérification `ContentID`/`Type`/ISBN +
   `changed == 1` ; vérifier l'intégrité et les colonnes non modifiées en RW
   sans écriture ; consolider en fichier unique (`wal_checkpoint(TRUNCATE)` ou
   s'assurer qu'aucun sidecar ne persiste) ; relever SHA/taille/identité du
   fichier de travail ; **re-vérifier l'empreinte du travail juste avant le
   move**.
5. **Dernière porte avant remplacement** : re-contrôler snapshot cible
   (SHA/identité/mtime), sidecars absents, Restart Manager sans détenteur,
   travail intact ; toute anomalie → **refus** (aucune tentative de « forcer »).
6. **Remplacement unique** : `File.Move(travail, cible, overwrite: true)` —
   **jamais** de renommage/suppression préalables, jamais de copie par-dessus,
   jamais de retrait des sidecars. Si le move échoue → abandon, cible intacte.
7. **Post-vérification** : identité cible = identité du travail avant move,
   SHA cible = SHA travail final, `integrity_check=ok`, relecture des colonnes
   (Title modifié, autres identiques) en RW sans écriture ; si échec → alerte
   utilisateur, restauration ciblée/globale depuis la sauvegarde vérifiée
   conservée ; jamais de succès silencieux.
8. **Journalisation** : lot + entrées par colonne, sauvegarde conservée,
   motif de refus tracé.

---

## 5. Conditions de sûreté dégagées

Un remplacement est **sûr dans le cadre local testé** lorsque toutes les
conditions suivantes sont réunies :

1. La cible est **fermée côté Windows** (aucun handle Windows : Restart Manager
   vide, ouverture exclusive réussie, aucun processus détenteur) — condition
   nécessaire mais non suffisante vis-à-vis de Nickel (§4.4).
2. **Aucun sidecar** `-wal`/`-shm` n'est présent, et nos propres diagnostics ne
   d'en créent pas (connexions RW sans écriture ; vérifié P-clean).
3. Le **snapshot** de la cible (SHA, taille, identité, mtime) est stable sur
   deux prélèvements, et reste identique juste avant le remplacement ; toute
   évolution par un tiers (Nickel, autre outil) → refus.
4. Une **sauvegarde vérifiée** (manifeste, SHA, intégrité, titre lisible) existe
   et est conservée ; le SHA du backup n'est pas exigé égal à celui de la
   source.
5. La **copie de travail** est un fichier indépendant, consolidé, sans sidecar,
   intégrité `ok`, colonnes non ciblées identiques, SHA verrouillé et
   re-vérifié juste avant le move ; elle est sur le **même volume** que la
   cible.
6. Le remplacement est un **seul `File.Move(..., overwrite: true)`**, sans
   renommage/suppression préalables ; l'échec du move laisse la cible intacte.
7. La **post-vérification** confirme identité/SHA/intégrité/valeurs ; en cas
   d'anomalie, la sauvegarde reste la voie de restauration.

Ces conditions sont **nécessaires** ; elles ne sont **pas suffisantes** pour
affirmer que Nickel a libéré la base sur la vraie liseuse : cette preuve
n'existe pas depuis le PC (§4.4) et devra passer par le protocole réel §10.

---

## 6. Cas dans lesquels le writer doit refuser d'agir

| # | Condition | Comportement attendu |
|---|---|---|
| 1 | Liseuse absente, base absente/illisible, erreur d'E/S | Refus immédiat, aucune écriture, journal d'échec |
| 2 | Schéma `Unknown`/`Incompatible` ou `integrity_check` initial ≠ `ok` | Refus |
| 3 | `-wal` ou `-shm` présent (même 0 o) au diagnostic ou apparaissant en cours | Refus (ne jamais supprimer un sidecar appareil) |
| 4 | Restart Manager liste un PID (tous types testés) ou API indisponible/erreur | Refus |
| 5 | Ouverture exclusive en échec | Refus (retarder/retenter après disparition du détenteur) |
| 6 | SHA/taille/identité/mtime de la cible changés entre snapshot et remplacement (variante `sha-divergent`) | Refus, nouvelle sauvegarde/snapshot |
| 7 | Sauvegarde impossible, manifeste absent, intégrité de la sauvegarde en échec (`backup-manifeste`) | Refus |
| 8 | Copie de travail altérée (SHA ≠ empreinte), sidecar résiduel, intégrité en échec, colonnes inattendues (`travail-modifie`) | Refus ; cible jamais touchée |
| 9 | `changed != 1` sur l'UPDATE (règle lot A) ou erreur SQLite en cours | Rollback/refus |
| 10 | Volume de travail différent du volume cible (ou volume non local/atomique) | Refus |
| 11 | `File.Move` overwrite échoue (détenteur SQLite, brut, ou tout handle Windows : `0x80070005`) | Abandon, cible intacte (variantes `detenu-*`) |
| 12 | Post-vérification en échec (identité/SHA/intégrité/colonnes) | Alerte + restauration depuis la sauvegarde vérifiée ; ne jamais annoncer succès |
| 13 | Toute ambiguïté ou impossibilité de vérifier un signal (ex. diagnostic non concluant) | Refus conservateur |

---

## 7. Limites des simulations

- **Pas de Nickel réel** : les détenteurs sont des processus Windows locaux ;
  les conflits de partage NTFS ne reproduisent pas le comportement du firmware
  Linux sur le montage USB MSC de `D:`. La détection de Nickel côté appareil
  n'est pas démontrable depuis le PC.
- **Base synthétique** : 16 384 o, une ligne `content` à 7 colonnes, `DbVersion`
  176 ; la base réelle fait ~3,7 Mo, 101 colonnes, 2 329 lignes. Les mécanismes
  SQLite/WAL sont les mêmes, mais la corruption B-tree de l'incident n'a pas été
  reproduite ; G montre seulement le remplacement silencieux de lignée avec
  `integrity=ok` sur petite base.
- **Pas de validation inter-volume** : le volume `H:` disponible était un
  partage réseau (`\\192.168.199.202\hdd`), sur lequel SQLite n'a pas pu créer
  de base (`SQLite Error 526`) ; il n'a pas servi. La règle « fichier de
  travail sur le même volume que la cible » reste donc à valider sur un volume
  local amovible (Type de `D:` FAT32 non testé).
- **Pas de test sur la vraie Clara BW**, ni de coupure d'alimentation pendant
  le remplacement, ni d'antivirus/indexeur réel, ni de volume FAT32/exFAT ;
  pas de test de `File.Move` via USB MSC.
- **Restart Manager** : testé sur `C:` (NTFS local) ; son comportement sur le
  chemin `D:` (volume amovible) n'a pas été testé ; il ne voit dans tous les
  cas pas Nickel.
- **Effets `ReadOnly` sur les sidecars** mesurés sur `C:` NTFS ; à revérifier
  sur le volume de la liseuse.
- **Harnais hors dépôt** : aucune modification du writer, aucun test ajouté à
  `KoboLibrary.Tests` ; les résultats sont rejouables à partir du dossier du
  harnais, mais PIDs/identités/SHA des WAL peuvent varier d'une exécution à
  l'autre (SHA des bases synthétique de référence stables).

---

## 8. Recommandation finale

1. **L'architecture « remplacement contrôlé par fichier indépendant » est
   validée au niveau local (harnais)** : le pipeline nominal en 12 étapes
   réussit, produit la base attendue (identité/SHA/intégrité/colonnes), et
   toutes les variantes de refus laissent la cible intacte. Les scénarios
   multiprocessus obligatoires sont couverts et reproductibles.
2. **Corriger l'architecture avant toute implémentation** avec les constats
   empiriques :
   - remplacer le contrôle « SHA principal == SHA backup » par « SHA principal
     == SHA du snapshot pré-opération » (le backup diffère par construction) ;
   - utiliser des connexions **ReadWrite sans écriture** pour les diagnostics,
     backups et vérifications sur base fermée (ou un encadrement RW explicite),
     afin de ne pas créer de sidecars qui contaminent la détection ;
   - intégrer les **portes de refus conservatrices** du §4.5/§6 et la règle
     d'un **unique `File.Move` overwrite** (jamais de renommage/suppression
     préalables, pas de copie par-dessus) ;
   - exiger un fichier de travail **sur le même volume** que la cible ;
   - conserver la sauvegarde vérifiée et la post-vérification systématique.
3. **Ce que ces expériences ne prouvent pas** : que Nickel a libéré la base
   pendant la connexion USB. Le Writer réel devra rester inactif
   (`DeviceWritesAllowed = false`) ; la prochaine étape est le portage des tests
   A–H dans `KoboLibrary.Tests` (Phase 1) puis l'implémentation du nouveau
   writer (Phase 2) derrière les conditions préalables du rapport d'analyse
   §10. **Aucune écriture réelle sur la Kobo sans validation explicite de
   l'utilisateur.**

---

*Harnais et sorties de référence (hors dépôt) :
`C:\Users\giugr\AppData\Local\Temp\opencode\kobo-validation\`
(`Program.cs`, `resultats.txt`, `mesures.tsv`, `sortie-execution.txt`).
Aucune écriture sur la Kobo réelle ; `DeviceWritesAllowed` reste `false` ; le
writer applicatif n'a pas été modifié.*
