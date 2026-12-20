# Phase 3B — Analyse des mutations firmware SQLite et compatibilité FAT32 du writer

**Date : 20 décembre 2026** — prolonge
`docs/kobo-validation-physique-phase-3a.md` (commit `554c1e9`) et
`docs/kobo-writer-remplacement.md` (commit `3609398`).

> **Mise à jour (mission de finalisation, 20 décembre 2026)** : l'adaptation
> FAT32 proposée au §2.2 a depuis été **implémentée** dans
> `KoboReplacementWriter` (identité post-remplacement informative, contrôles
> renforcés : schéma/DbVersion explicites, nombre de livres `ContentType='6'`,
> absence `-journal`, re-vérification de la sauvegarde/manifeste en
> post-remplacement) et les tests de caractérisation ont été convertis en tests
> d'acceptation/refus. Ce document reste le compte rendu de la Phase 3B ; voir
> `docs/kobo-writer-remplacement.md` pour l'état courant. Aucun remplacement
> réel n'a été effectué sur la liseuse ; `DeviceWritesAllowed` reste `false`.

**Périmètre strictement respecté :** aucun accès à `D:` ni à la Kobo réelle
(aucune ouverture SQLite, aucune écriture, aucun accès aux sidecars réels) ;
aucun lancement de `KoboReplacementWriter` contre la Kobo ; aucun changement du
writer applicatif, de `DeviceWritesAllowed`, des lots B/C, du firmware ni de
l'interface. Tous les traitements ont porté sur les **trois copies locales
`C:`** de la Phase 3A et sur des **bases synthétiques** dans des dossiers
temporaires `C:`. Conformément à la décision utilisateur (« Rapport + tests de
caractérisation »), le writer n'est **pas modifié** : les tests ajoutés
caractérisent son comportement actuel et l'adaptation est **proposée** ici pour
validation avant implémentation.

**Outils d'analyse temporaires (hors dépôt, sur `C:`)** :
- `C:\Users\giugr\AppData\Local\Temp\opencode\phase3b-sqlite-diff\` — diff
  binaire des en-têtes/pages, comparaison `sqlite_master`, diff logique de
  toutes les tables, fallback B-tree (dbstat indisponible) ; sortie complète
  `phase3b-sqlite-diff.txt`.
- `C:\Users\giugr\AppData\Local\Temp\opencode\phase3b-inspect\` — longueurs
  des valeurs par colonne et contenu des tables modifiées ; sortie
  `phase3b-inspect.txt`.
- Les trois copies `C:` utilisées (inchangées, SHA vérifié avant/après) :
  - `phase3a-copy-20261219-165420.sqlite` (état initial) — SHA
    `e45cbc1979068ad92ee7f5146b68860a8cfacbd87d66e157e5beddd16226ca80` ;
  - `phase3a-copy-reconnect-20261219-165820.sqlite` (après reconnexion) — SHA
    `aee037d961e63c091737f1e02a71d6bcb4ed014b9f3bcf1d3578f321aee4c089` ;
  - `phase3a-copy-reboot-20261219-170045.sqlite` (après redémarrage) — SHA
    `ccf9238eab4701f45b6a13577ff1c330ea7d004f941924a8e7c0449b76094530`.

---

# 1. Analyse des différences SQLite

## 1.1 Méthode

- Lecture brute des trois fichiers (octets) pour comparer les **pages** de
  taille 1024 o (identifiée dans l'en-tête SQLite) et les champs d'en-tête.
- Ouverture SQLite **uniquement sur les copies `C:`** en `ReadWrite` sans
  écriture (`Pooling=false`), avec vérification SHA avant/après et absence de
  sidecars (`identique=True`, `sidecars=(aucun)` aux trois copies).
- Comparaison de `sqlite_master` (type, nom, table, `rootpage`, SQL).
- Comparaison logique de **toutes les tables** : lignes canoniques
  (type + valeur), clé primaire (ou `rowid`), hash par ligne, hash de table,
  diff des lignes ajoutées/supprimées/modifiées et des colonnes modifiées.
- Tentative de mapping page → objet : `dbstat` **indisponible** dans ce build
  SQLite (`no such table: dbstat`) ; fallback par parcours B-tree des racines
  `sqlite_master` (tables/index) avec chaînes d'overflow. Le mapping est
  partiel (voir §1.5) ; les diff logiques sont, eux, complets.

## 1.2 En-têtes SQLite (3 copies)

| Champ (en-tête SQLite) | Initial | Reconnexion | Redémarrage |
|---|---|---|---|
| Taille fichier | 3 789 824 o | 3 826 688 o | 3 828 736 o |
| `page_size` | 1024 | 1024 | 1024 |
| Pages réelles du fichier | 3701 | **3737** | 3739 |
| `page_count` (en-tête, offset 28..31) | **3701** | **3701** (inchangé !) | **3739** |
| `write_version` / `read_version` | 2 / 2 (WAL) | 2 / 2 | 2 / 2 |
| `schema_format` / `text_encoding` | 4 / 1 (UTF-8) | 4 / 1 | 4 / 1 |
| `change_counter` (offset 24..27) | **1** | **1** (inchangé) | **4** |
| `schema_cookie` (offset 40..43) | 1 | 1 | 1 |
| `freelist_trunk` | **513** | 513 | **3738** |
| `freelist_count` | **19** | 19 | **1** |
| `user_version` | 0 | 0 | 0 |
| SHA-256 de la page 1 (1024 o) | `88d20513cfcf709e…8271` | `88d20513cfcf709e…8271` (identique à l'initial) | `3baf0dd7c7c48063…c3ee` |

**Constat majeur n° 1 :** après la reconnexion, le fichier a **+36 864 octets**
= **36 pages de 1024 o ajoutées** (pages 3702..3737), mais l'en-tête (page 1)
est **strictement identique** à l'initial : `page_count` reste 3701,
`change_counter` reste 1, `freelist` inchangée. Les 36 pages sont **au-delà du
`page_count` logique** et ne sont donc pas visibles dans l'état SQLite logique
(§1.4) ; SQLite rapporte malgré tout `integrity_check=ok`.

**Constat majeur n° 2 :** au redémarrage suivant, la page 1 change
(`change_counter` 1 → 4, `page_count` 3701 → 3739, `freelist_trunk` 513 → 3738,
`freelist_count` 19 → 1), le fichier gagne encore 2 pages (3738, 3739) et les
36 pages ajoutées à la reconnexion sont **intégrées** (35 d'entre elles sont
byte-identiques entre reconnexion et redémarrage, seule la page 3702 diffère).

## 1.3 Diff binaire des pages

| Paire | Pages communes modifiées | Pages ajoutées | Pages supprimées |
|---|---|---|---|
| initial → reconnexion | **0** | **36** (3702–3737) | 0 |
| reconnexion → redémarrage | **38** (1..3702) | **2** (3738, 3739) | 0 |
| initial → redémarrage | **37** (1..3701) | **38** (3702–3739) | 0 |

Liste exacte des **37 pages communes modifiées** entre initial et redémarrage :
`1, 21, 38, 39, 48, 56, 57, 90, 98, 111, 112, 118, 120, 513, 890, 1448, 1803,
1942, 2099, 2341, 2651, 2771, 3176, 3270, 3384, 3567, 3676, 3677, 3678, 3679,
3680, 3686, 3687, 3688, 3689, 3690, 3692`.
Entre reconnexion et redémarrage, ces 37 pages + la page 3702 sont modifiées
(38), et les pages 3703–3737 ne changent pas (elles sont intégrées telles
quelles).

Les 36 pages ajoutées à la reconnexion (3702–3737) commencent par une chaîne de
pointeurs `next = page suivante` (`00 00 0E 76`, `00 00 0E 77`, …, `00 00 00 00`
en 3737) et contiennent des données texte/UTF-16 : ce sont des **pages
d'overflow** (données indexées hors page B-tree), cohérentes avec le format
SQLite ; elles ne sont simplement pas encore référencées par l'en-tête/page 1
utilisée par SQLite avant le redémarrage.

## 1.4 Schéma et diff logique des tables

### Schéma

`sqlite_master` est **identique** entre les trois états : **80 entrées**
(33 tables, 46 index, 1 trigger `kobo_plus_asset_cleanup`, 0 vue), mêmes
`rootpage`, mêmes SQL. Aucun changement de schéma (tables/colonnes/index/
trigger).

### Diff logique (toutes les tables, 33)

- **initial → reconnexion : 0 table modifiée, 33 tables identiques** (SHA/hash
  de chaque table identique). Les 36 pages ajoutées hors `page_count` ne
  changent pas l'état logique lu par SQLite.
- **reconnexion → redémarrage : 4 tables modifiées, 29 identiques** (identique
  aussi pour **initial → redémarrage**).

Détail exact des 4 tables modifiées (valeurs non sensibles ; le jeton
`KoboAccessToken` n'est pas recopié, seuls longueur et hash sont donnés) :

| Table | Lignes | Changement |
|---|---|---|
| `Achievement` | 27 → 27 | **3 lignes modifiées** : `Id=00000000-0000-0000-0000-000000001000` (`PercentComplete 0→100`, `UserId <null>→58f92be0-1998-4b53-aa65-96738e5da56d`, `Checksum e143fa…→a3a39c…`) ; `Id=…1006` (`PercentComplete 20→30`, `Checksum 4deb0f…→67acca…`) ; `Id=…1038` (`PercentComplete 10→15`, `Checksum 2243e5…→cd3782…`) |
| `Activity` | 5 → 6 | **1 ligne ajoutée** : clé `(Id=Qt6Upgrade, Type=Qt6Upgrade)` |
| `Event` | 10 → 11 | **1 ligne ajoutée** : clé `(EventType=0, ContentID="")` ; **1 ligne modifiée** : clé `(EventType=1, ContentID="")` : `EventCount 2→3`, `LastOccurrence 2026-12-18T18:53:45.000→2026-12-19T16:59:38.000`, `ExtraData` (blob binaire) modifié, `Checksum` modifié |
| `user` | 1 → 1 | **1 ligne modifiée** : `UserID=58f92be0-1998-4b53-aa65-96738e5da56d` : `KoboAccessToken` modifié (longueur **1108** identique, SHA-256 préfixe `02fefa048317…` → `9d366b48d751…`), `KoboAccessTokenExpiry 2026-12-18T19:53:39Z→2026-12-19T17:57:17Z` ; toutes les autres colonnes de `user` identiques (`RefreshToken`, `AuthToken`, `SyncContinuationToken`, `Storefront`, etc.) |

**Tables du périmètre lecture — toutes strictement identiques sur les trois
états** (hash de table égal, aucune ligne modifiée) : **`content`** (2 329
lignes), **`Bookmark`** (0 ligne), **`WordList`** (0 ligne). Aucune progression
de lecture, aucun titre, aucun signet/annotation/mot n'a changé dans ces trois
copies.

### Interprétation prudente

- **Démontré par les données** : la reconnexion ajoute 36 pages hors
  `page_count` sans effet logique ; le redémarrage suivant met à jour l'en-tête,
  intègre ces pages et modifie 4 tables de manière ciblée (achievements,
  activité/événements, jeton d'accès/compte). Le contenu bibliographique
  (`content`, `Bookmark`, `WordList`) est inchangé ; l'intégrité SQLite reste
  `ok` ; le schéma est inchangé.
- **Hypothèse non prouvée** sur le mécanisme exact : écriture de pages en deux
  temps (pages de données/overflow ajoutées puis en-tête/racines mis à jour à
  la réouverture suivante) par le firmware ou son moteur SQLite ; aucune
  instrumentation firmware ne permet de confirmer l'ordre exact ni la cause
  (session/synchronisation Kobo, mise à jour d'achievements, renouvellement de
  jeton). On ne peut pas conclure à une « modification fonctionnelle » des
  livres à partir de ces seules pages : les changements fonctionnels
  **prouvés** sont limités aux 4 tables ci-dessus.

## 1.5 Mapping pages → objets (limites)

`dbstat` n'est pas compilé dans ce build SQLite ; le fallback B-tree mappe
2 648/2 649 pages (initial/reconnexion/redémarrage). Pour les pages modifiées
au redémarrage, le mapping confirme :

- page 1 → `sqlite_master` (en-tête + page racine) ;
- `table:Achievement` : pages 21, 98, 120, 3692 ; `index:sqlite_autoindex_Achievement_1` : 111 ;
- `table:user` : 38 ; `table:user (overflow)` : 118 ; `index:sqlite_autoindex_user_1` : 39 ;
- `index:sqlite_autoindex_Activity_1` : 48 ; `index:activity_id_index` : 90 ;
- `table:Tab` : 56 ; `index:sqlite_autoindex_Tab_1` : 57 (pages physiquement
  modifiées alors que le contenu logique de `Tab` est identique — sans doute
  métadonnées/freeblock, aucune modification fonctionnelle prouvée) ;
- `table:Event` : 3687 ; `index:sqlite_autoindex_Event_1` : 890.

Les autres pages modifiées/ajoutées (112, 513, 1448, 1803, 1942, 2099, 2341,
2651, 2771, 3176, 3270, 3384, 3567, 3676–3680, 3686, 3688–3690, 3702,
3738–3739, et les 36 pages ajoutées de reconnexion) n'ont pas pu être
rattachées avec certitude par le fallback (pages d'overflow / de freeblock /
non atteintes par le parcours) **sans `dbstat`** ; leur localisation exacte
(page par page) reste une **limite de l'outil**, pas une incertitude sur le
diff logique (qui est complet et sans ambiguïté grâce aux clés primaires).

---

# 2. Compatibilité FAT32 du writer

## 2.1 Constat physique (Phase 3A) et code actuel

Sur le volume Kobo FAT32 (Phase 3A) :
- `File.Move(source, destination, overwrite:true)` **réussit**, contenu et
  SHA-256 de la source conformes, source absente ;
- mais l'**identité de fichier change** : renommage simple
  `386D48FB:…2860 → …2900` ; remplacement `…2900` (ancienne destination) +
  `…28A0` (source) → `…2960` (nouvelle identité, ni l'une ni l'autre).

Dans `KoboReplacementWriter.ReplaceMetadata` (commit `3609398`), après
`File.Move(workingPath, targetPath, overwrite: true)` :
1. le writer lit l'identité de la cible (`KoboWindowsFileGuard.TryGetIdentity`) ;
2. il **refuse en `PostVerification`** si `afterIdentity != workIdentity`
   (`workIdentity` = identité de la copie de travail avant le move) ;
3. puis `VerifyTargetAfterReplacement` vérifie : existence, taille, SHA-256,
   absence de `-wal`/`-shm`, prénom `PRAGMA integrity_check`, `journal_mode`,
   ligne `content` (colonnes), `COUNT(*) content`, dumps `Bookmark`/`WordList`.

**Conséquence :** sur le volume FAT32 de la Kobo, le writer **échouerait**
aujourd'hui en `PostVerification` après un remplacement pourtant réussi et
correct côté contenu/SHA/intégrité, uniquement à cause de l'identité. C'est le
point bloquant confirmé.

## 2.2 Adaptation proposée (NON implémentée dans cette mission)

**Principe :** l'identité de fichier **après remplacement** ne doit plus être
une **condition de réussite** ; elle devient **informative** (journalisée/
tracée : identité avant, identité après, égalité ou non). Le SHA-256, la
taille, l'intégrité, le schéma, les colonnes, `Bookmark`/`WordList`, les
sidecars et la sauvegarde préopération restent **obligatoires et bloquants** —
aucun de ces contrôles ne doit être affaibli.

### Modification ciblée proposée dans `KoboReplacementWriter`

1. **Supprimer le refus bloquant** sur `afterIdentity != workIdentity` dans
   `ReplaceMetadata` (bloc `PostVerification` « identité de la cible après
   remplacement … différente de la copie de travail »).
2. **Conserver** la lecture d'identité comme **diagnostic informatif**
   (`Steps`/journal : « identité post-remplacement=… ; identique au travail=oui/non
   (information non bloquante ; FAT32 change l'identité au move) »). En cas
   d'identité indisponible, consigner l'information sans faire échouer (les
   contrôles de contenu bloquants restent, eux, exécutés).
3. **Conserver inchangés** les contrôles pré-remplacement : sidecars absents,
   intégrité, schéma Known + DbVersion, deux snapshots stables, détenteur
   Windows (RM + ouverture exclusive), copie de travail même volume, SHA/
   taille du travail, et l'exigence d'identité distincte de la copie de travail
   par rapport à la cible initiale (fichiers coexistants sur le même volume).
4. **Renforcer `VerifyTargetAfterReplacement`** (tous obligatoires) :
   - existence de la cible ; taille attendue ; SHA-256 attendu (empreinte du
     travail consolidé) ;
   - absence de sidecars `-wal`, `-shm` **et `-journal`** avant et après le
     diagnostic SQLite ;
   - `PRAGMA integrity_check = ok` ;
   - **schéma attendu** : ré-évaluation `KoboDatabaseInspector` +
     `KoboSchemaAdapter` = `Known`, `DbVersion` égale à celle relevée avant
     l'opération, structure/colonnes attendues (actuellement implicite via les
     requêtes `content`/`Bookmark`/`WordList` ; à rendre explicite) ;
   - colonnes modifiées aux valeurs attendues (liste blanche uniquement) ;
   - colonnes non concernées strictement identiques ;
   - `Bookmark` et `WordList` strictement identiques, `COUNT(*) content` et
     lignes de `content` conformes ;
   - `journal_mode` conservé ;
   - **vérification de la sauvegarde préopération** : chemin sauvegarde
     présent, manifeste présent, `VerifyBackup` (`Exists + ManifestOk +
     IntegrityOk`) de nouveau valide au moment de la post-vérification, chemin
     sauvegarde ≠ cible ; en cas d'échec de cette vérification post, refus/alerte
     même si le contenu de la cible est correct (la sauvegarde est la voie de
     restauration) ; la sauvegarde n'est jamais supprimée.
5. **Tests à faire évoluer après validation** (aujourd'hui tests de
   caractérisation ci-dessous) : les cas « identité modifiée » et « identité
   différente de la source et de l'ancienne destination » devront attendre
   **succès** (avec vérification que contenu/SHA/intégrité/colonnes/tables sont
   conformes et identité tracée), tandis que SHA incorrect / fichier absent /
   fichier remplacé par un tiers / schéma altéré / sauvegarde invalide /
   sidecar post / colonne altérée restent des **refus** ; ajouter des tests
   pour chaque nouveau contrôle obligatoire.

### Matrice des contrôles post-remplacement (proposée)

| Contrôle | Bloquant ? | état actuel (caractérisé) | après adaptation proposée |
|---|---|---|---|
| Existence cible | Oui | Oui | Oui |
| SHA-256 attendu | Oui | Oui | Oui |
| Taille attendue | Oui | Oui | Oui |
| Intégrité SQLite `ok` | Oui | Oui | Oui |
| Schéma attendu / DbVersion | Oui | implicite (requêtes) | **explicite** |
| Colonnes modifiées attendues | Oui | Oui | Oui |
| Colonnes non concernées identiques | Oui | Oui | Oui |
| `Bookmark` / `WordList` identiques | Oui | Oui | Oui |
| Absence sidecars inattendus | Oui | `-wal`/`-shm` | **`-wal`/`-shm`/`-journal`** |
| Vérification sauvegarde préopération | Oui | avant remplacement | **+ re-vérification post** |
| Identité post = identité travail | **Non** | **Oui (refus FAT32)** | **Non — information seulement** |

## 2.3 Tests de caractérisation ajoutés (writer inchangé)

Ajoutés dans `KoboLibrary.Tests/KoboReplacementWriterTests.cs` (6 `[Fact]`,
helpers existants réutilisés : `KoboValidationSandbox`,
`KoboValidationSupport`, `CreerWriter`, `Livre`, etc. ; **aucun changement du
writer**) :

| Test | Scénario simulé (sur `C:` synthétique) | Comportement actuel constaté |
|---|---|---|
| `FAT32_Caracterisation_IdentiteConservee_Reussit` | NTFS normal : identité après move = identité du travail | **Succès** ; SHA/colonnes/intégrité/sidecars/backup OK |
| `FAT32_Caracterisation_IdentiteModifieeMemeContenu_RefusPostVerification` | après move, cible remplacée par un nouveau fichier de même contenu/SHA/taille (nouvelle identité) : simulation FAT32 | **Refus `verification-apres`** — motif « identité … différente de la copie de travail » ; contenu/SHA/taille/intégrité corrects ; sauvegarde vérifiée conservée ; lot `echec` |
| `FAT32_Caracterisation_IdentiteDifferenteSourceEtAncienneDestination_RefusPostVerification` | nouvelle identité ≠ identité du travail ET ≠ identité de l'ancienne destination | **Refus `verification-apres`** (identité) ; contenu/SHA/intégrité OK |
| `FAT32_Caracterisation_ShaIncorrect_Refuse` | modification en place (identité conservée), SHA faux | **Refus `verification-apres`** — motif SHA-256 ; sauvegarde vérifiée conservée |
| `FAT32_Caracterisation_FichierAbsent_Refuse` | cible supprimée après move | **Refus `verification-apres`** — cible absente |
| `FAT32_Caracterisation_FichierRemplaceParUnTiers_Refuse` | cible remplacée par un fichier tiers (`CONTENU-TIERS`) | **Refus `verification-apres`** — identité différente ; sauvegarde vérifiée |

Les tests 2 et 3 **documentent le blocage FAT32 actuel** (refus alors que tous
les contrôles de contenu sont bons) ; ils devront être inversés en succès
quand l'adaptation §2.2 sera validée et implémentée. Les tests 4–6 vérifient
que les refus de sécurité restent effectifs.

---

# 3. Stabilité firmware — protocole de mesure

## 3.1 Ce que la Phase 3A a montré

- Base stable sur 10 s (`SHA/taille/mtime` identiques) **ne prouve pas** que le
  firmware ne modifiera pas la base ensuite : à la reconnexion suivante, la
  liseuse a ajouté 36 pages ; au redémarrage, elle a intégré/mis à jour la base
  (4 tables modifiées).
- Aucun sidecar n'était présent aux instants observés, y compris pendant/après
  ces modifications firmware.
- Restart Manager Windows : `AUCUN_PID` et ouverture exclusive lecture
  réussie aux trois mesures, **alors même** que le firmware modifiait la base
  à la reconnexion/redémarrage.
- Conclusion : **stabilité observée ≠ base fermée**, **absence de sidecars ≠
  base fermée**, **absence de handles Windows ≠ base fermée**.

## 3.2 Protocole proposé pour caractériser les mutations autonomes

À exécuter **sans aucune écriture ni SQLite sur `D:`**, uniquement en lecture
de métadonnées/SHA et sondes Windows (aucune ouverture des sidecars réels ; au
besoin `-wal`/`-shm`/`-journal` uniquement testés en existence/taille/date).

1. **Identification** : relever disque (modèle/série `P365692007761`), lettre
   réellement montée, volume (`KOBOeReader`, série `386D48FB`, FAT32), contenu
   `.kobo\version` (4.9.77 / 4.46.23852), présence de `.kobo\KoboReader.sqlite`.
   Refuser/arrêter si un identifiant diffère ou si le périphérique est ambigu.
2. **Échantillonnage** : à chaque instant `t` (UTC), relever sans ouvrir la
   base :
   - existence, taille, SHA-256 (lecture partagée), `LastWriteTimeUtc`,
     `CreationTimeUtc`, attributs ;
   - identité `GetFileInformationByHandle` (volume + index) ;
   - existence et tailles/dates de `-wal`, `-shm`, `-journal` **sans les ouvrir** ;
   - Restart Manager (Ok/erreur/PIDs) et ouverture exclusive lecture
     (`FileShare.None`) avec exception éventuelle ;
   - espace libre du volume et heure exacte de début/fin de mesure.
3. **Cadence** : après chaque événement (connexion, reconnexion, redémarrage) :
   au moins **10 s** d'échantillons toutes les 5 s pendant 2 min, puis toutes
   les 30 s pendant 10 min (ou jusqu'à 15 min), en consignant l'heure exacte de
   l'événement physique (éjection propre, débranchement, redémarrage,
   rebranchage). Toute variation (`SHA`, taille, mtime, création, identité,
   sidecars) **remet à zéro** le compteur de stabilité et est journalisée avec
   l'heure.
4. **Journal exploitable** (JSON Lines/CSV) : `timestamp_utc, evenement,
   taille, sha256, mtime_utc, creation_utc, attributs, identite,
   wal_existe/taille/date, shm_existe/taille/date, journal_existe,
   restart_manager_ok/pids/erreur, ouverture_exclusive_ok/exception,
   espace_libre, note`.
5. **Critères de lecture** :
   - **Stabilité observée** = `N` échantillons consécutifs identiques
     (SHA/taille/mtime/identité/attributs/sidecars) sur une durée `T` ; c'est
     une **observation**, pas une preuve de fermeture ;
   - **Absence de sidecars** = constat ponctuel sur les trois chemins ; ne
     signifie pas absence de connexion SQLite (une connexion idle/lecture ne
     laisse pas de sidecar) et ne protège pas d'une écriture firmware
     ultérieure ;
   - **Absence de handles Windows** = RM sans PID + ouverture exclusive
     réussie : ne voit que Windows, pas Nickel (firmware Linux) ;
   - **Fermeture réelle de la base par Nickel** = **non démontrée** par ces
     mesures ; elle nécessiterait une observation interne du firmware ou un
     mécanisme documenté qui n'existe pas. Aucun seuil de stabilité ne doit
     être présenté comme une preuve de fermeture.
6. **Règle d'arrêt du protocole** : si le périphérique change d'identité, si un
   sidecar apparaît de façon persistante, si une variation survient en dehors
   d'un événement connu, ou si l'ouverture exclusive échoue de façon inattendue,
   **s'arrêter et documenter** (jamais forcer, jamais supprimer de sidecar).
7. **Exploitation** : un fenêtre stable ne devient une condition de sûreté
   qu'après décision explicite et en complément des autres contrôles ; elle ne
   remplace jamais le refus sur sidecars, le snapshot SHA/identité, la
   sauvegarde vérifiée et le protocole de validation réelle.

---

# 4. Préparation de la sauvegarde réelle

**Aucune exécution dans cette mission.** Protocole proposé pour une future
séance explicitement validée sur la vraie Kobo (le writer n'est pas concerné ;
aucune écriture `KoboReader.sqlite` n'est faite par la sauvegarde corrigée sur
base fermée propre — voir `docs/kobo-backup-wal.md`).

## 4.1 Préconditions

1. **Validation explicite de l'utilisateur** de la Phase 3A, de ce rapport et
   du protocole de sauvegarde ; aucun lancement automatique.
2. Identification complète : disque série `P365692007761`, volume lettre
   réelle/`KOBOeReader`/`386D48FB`/FAT32, `.kobo\version` 4.9.77/4.46.23852,
   `D:\.kobo\KoboReader.sqlite` présent ; en cas d'ambiguïté : arrêt.
3. `DeviceWritesAllowed=false`, writer non lancé, aucune interface d'écriture
   active ; `KoboBackupService` corrigé (source `OpenForDiagnostics` ReadWrite
   sans écriture, pas de `ReadOnly`, pas de sidecar laissé sur base fermée
   propre).
4. Répertoire de sauvegarde PC (`Documents\KoboLibrary\KoboBackups` ou dossier
   test dédié) existant/inscriptible, espace disque suffisant ; **ne jamais
   écraser ni supprimer** une sauvegarde existante ; nom daté unique + manifeste
   sidecar.
5. État observé de la base : aucun sidecar `-wal`/`-shm`/`-journal` présent
   (métadonnées seulement, sans les ouvrir), base **stable** selon le protocole
   §3 (plusieurs échantillons, SHA/taille/mtime/identité identiques) ; en
   présence d'un sidecar : **ne pas ouvrir SQLite, ne pas copier le principal
   seul, ne pas assembler principal+WAL+SHM — abandonner et documenter**.
6. Aucun autre outil ne doit écrire la base pendant l'opération ; l'utilisateur
   ne manipule pas la liseuse/ne débranche pas pendant la sauvegarde.

## 4.2 Risques de l'ouverture SQLite en `ReadWrite` (correction WAL)

- `KoboBackupService.CreateVerifiedBackup` utilise désormais
  `OpenForDiagnostics` (`Mode=ReadWrite`, `Pooling=false`) et non `ReadOnly`
  (qui laissait `-wal`/`-shm` sur base WAL).
- Sur une base WAL **fermée propre** (aucun sidecar, aucune frame WAL en
  attente) : les tests synthétiques montrent que l'ouverture `ReadWrite` sans
  écriture, le `sqlite3_backup` et la fermeture ne modifient ni SHA, ni taille,
  ni mtime, ni l'identité, et ne laissent aucun sidecar ; c'est la méthode
  retenue.
- Sur une base avec **WAL non checkpointé** (état de crash : `-wal` > 0 sans
  autre détenteur) : ouvrir en `ReadWrite` déclenche la **récupération SQLite
  normale** ; SQLite peut intégrer (checkpointer) les transactions committées
  dans le principal et supprimer les sidecars à la fermeture — le principal
  change. Ce n'est pas une corruption mais une modification ; le protocole
  refuse d'abord tout sidecar, donc ce cas ne doit pas se produire.
- Si **Nickel détient la base** pendant la sauvegarde : notre connexion
  `ReadWrite` n'est pas la dernière à se fermer ; SQLite ne checkpointe pas
  les données de Nickel ; les sidecars préexistants restent (ils ne sont pas
  supprimés/écrasés) ; une lecture concurrente peut refléter un état mêlé si
  le firmware écrit pendant la copie. Le Restart Manager/l'ouverture exclusive
  ne voient pas Nickel : la stabilité observée est une précaution, pas une
  preuve.
- Comportement sur **FAT32/USB MSC** de la liseuse réelle non testé en
  Phase 3A/3B pour l'ouverture SQLite (interdite sur `D:`) ; à confirmer dans
  une séance autorisée, avec critères d'abandon ci-dessous.

## 4.3 Déroulement proposé (après validation uniquement)

1. Relever l'état initial (taille, SHA-256, mtime/création, attributs,
   identité, absence de sidecars, RM, ouverture exclusive lecture) ; consigner
   l'heure UTC.
2. Appeler `KoboBackupService.CreateVerifiedBackup(device)` (source
   `OpenForDiagnostics` sans écriture, `sqlite3_backup` vers fichier temporaire
   `.part-…` puis `File.Move` atomique, vérification d'intégrité de la copie,
   manifeste JSON atomique écrit en dernier).
3. **Vérification indépendante de la sauvegarde** (pas de comparaison au SHA
   source) : fichier présent, manifeste présent, `VerifyBackup` =
   `Exists && ManifestOk && IntegrityOk`, SHA du manifeste = SHA réel du
   fichier de sauvegarde, `DbVersion`/intégrité de la copie cohérentes, SHA
   sauvegarde ≠ SHA source attendu ; aucun sidecar à côté de la sauvegarde.
4. Relire l'état de la source après opération : SHA/taille/mtime/identité/
   attributs, existence des sidecars. La sauvegarde n'est déclarée valide que
   si la source est inchangée et sans nouveau sidecar.
5. Conserver la sauvegarde et son manifeste (jamais les supprimer) ; journaliser
   les résultats et chemins.

## 4.4 Critères d'abandon (immédiat, sans contournement)

- Identité du périphérique/volume/firmware ambiguë ou différente.
- Sidecar `-wal`, `-shm` ou `-journal` présent à un quelconque contrôle.
- Ouverture exclusive lecture en échec ou Restart Manager liste un PID (refus
  conservateur ; ne signifie pas que Nickel est fermé s'il n'y a rien).
- `SHA`/taille/mtime/identité de la source modifiés pendant l'opération,
  sidecar apparu, ouverture SQLite impossible/E/S, déconnexion USB.
- Sauvegarde non vérifiée, manifeste absent, intégrité en échec, SHA manifeste
  divergent, `DbVersion`/contenu inattendus, sauvegarde dupliquée/écrasée,
  espace insuffisant, erreur d'écriture PC.
- Toute impossible à vérifier ou toute incertitude : **abandon conservateur**,
  documenter le blocage ; ne jamais supprimer les sauvegardes existantes ni
  les sidecars réels ; aucun nouvel essai automatique en boucle.

## 4.5 Méthode de restauration (préparée, non exécutée sur la vraie base)

1. **Restauration de validation sur copie synthétique `C:` uniquement** :
   `KoboBackupService.RestoreVerifiedBackup(backupPath, destinationCopy)` —
   re-vérifie manifeste + SHA + intégrité, recopie via `sqlite3_backup` vers
   une destination distincte, contrôle d'intégrité, absence de sidecars ;
   vérifier titre/contenu, colonnes, `Bookmark`/`WordList`, SHA sauvegarde
   d'origine inchangé. Ce test existait déjà et est rejoué par la suite
   (`KoboReplacementWriterTests.Nominal_...` + `KoboBackupWalTests`).
2. **Restauration réelle** : hors de cette mission ; exige une nouvelle
   validation explicite de l'utilisateur, la sauvegarde vérifiée, la
   préservation de la base courante comme preuve (jamais suppression), un
   protocole de remplacement/restauration contrôlé (et non une écriture
   directe par WAL externe), puis redémarrage physique de la liseuse et
   contrôles (`integrity_check`, `DbVersion`, livres, progression/signets).
3. Ne jamais restaurer automatiquement depuis le writer ni écraser une
   sauvegarde existante ; une sauvegarde sans manifeste ou dont le contrôle
   échoue est refusée par `RestoreVerifiedBackup`.

---

# 5. Ce qui est démontré, hypothétique, adaptations et risques

## 5.1 Ce qui est démontré

1. **Différences SQLite exactes** entre les trois copies :
   - `page_size=1024` ; initial `page_count=3701` / 3701 pages ;
   - reconnexion : 36 pages (3702–3737) ajoutées **hors `page_count`**
     (en-tête/page 1 identique, `change_counter=1`, freelist inchangée),
     0 page commune modifiée, **0 table modifiée** (33/33 identiques) ;
   - redémarrage : en-tête mis à jour (`page_count=3739`, `change_counter=4`,
     freelist 19→1), 37 pages communes modifiées + 38 pages ajoutées,
     **4 tables modifiées** (`Achievement` 3 lignes, `Activity` +1 ligne,
     `Event` +1 ligne et 1 modifiée, `user` jeton/expiration) ; 29 tables
     inchangées ; `content`, `Bookmark`, `WordList` **strictement inchangés** ;
   - `sqlite_master` identique (33 tables, 46 index, 1 trigger) ; aucune
     modification de schéma ; `integrity_check=ok` sur les trois copies ;
     copies locales inchangées après analyse (SHA identique, aucun sidecar).
2. **FAT32** : `File.Move(overwrite:true)` fonctionne ; l'identité change au
   renommage et au remplacement (mesures Phase 3A) ; le writer **actuel**
   refuse en `PostVerification` sur identité modifiée même si tout le reste est
   conforme — confirmé par 6 tests de caractérisation synthétiques (22/22
   tests du writer, 278/278 suite complète).
3. **Limites des sondes** : Restart Manager/ouverture exclusive Windows ne
   voient que Windows ; lors de la Phase 3A ils étaient « propres » aux
   instants mesurés alors que le firmware modifiait la base à la
   reconnexion/redémarrage ; une absence de sidecar à un instant donné n'a pas
   empêché ces mutations firmware.

## 5.2 Ce qui reste hypothétique

- Le **mécanisme exact** par lequel le firmware ajoute 36 pages hors
  `page_count` à la reconnexion puis les intègre au redémarrage (écriture
  différée/partielle, ordre de checkpoint, autre mécanisme propriétaire) :
  non prouvé sans instrumentation firmware.
- La **cause fonctionnelle** des mutations `Achievement`/`Activity`/`Event`/
  `user` (raccordement au Kobo store, renouvellement de jeton, achievements,
  événements Qt6Upgrade) : les lignes modifiées sont prouvées, l'intention
  exacte du firmware reste une interprétation plausible.
- Le comportement des pages d'overflow/freeblock non mappées sans `dbstat`
  (localisation page→cellule incomplète) ; le diff logique reste complet.
- La **fermeture réelle de la base par Nickel** : non démontrée, et non
  démontrable depuis le PC avec les mécanismes disponibles.
- La généralité du comportement FAT32/identité à d'autres volumes/firmwares ;
  observé sur cette Clara BW uniquement.

## 5.3 Adaptations nécessaires au writer (proposées, non appliquées)

- Rendre l'identité **post-remplacement informative** (ne plus refuser sur
  `afterIdentity != workIdentity`) ; le SHA-256/taille/intégrité/schéma/
  colonnes/tables/sidecars/backup restent bloquants.
- Ajouter/rendre explicites dans `VerifyTargetAfterReplacement` : contrôle du
  **schéma attendu + DbVersion**, absence de `-journal` (en plus de
  `-wal`/`-shm`), **re-vérification de la sauvegarde préopération** (manifeste
  + `VerifyBackup`) au moment post-remplacement.
- Mettre à jour les tests de caractérisation FAT32 en tests d'acceptation
  (identités modifiées/différentes → succès si tous les contrôles passent), et
  ajouter les tests des nouveaux contrôles bloquants.
- Mettre à jour la documentation (`docs/kobo-writer-remplacement.md`) et le
  journal d'étapes (trace de l'identité avant/après sans blocage).
- **Ne rien implémenter avant validation explicite de cette stratégie**
  (respecté dans cette mission).

## 5.4 Risques toujours non maîtrisés

- **Mutations firmware autonomes** à la reconnexion/redémarrage, y compris
  hors de toute action de KoboLibrary ; une stabilité observée n'exclut pas une
  écriture ultérieure.
- **Nickel invisible** depuis Windows (RM/ouverture exclusive) ; fenêtre de
  course TOCTOU entre dernière vérification et `File.Move` ; sémantique USB
  MSC/FAT32 réelle de `File.Move` sur une base détenue ou en cours d'écriture
  par le firmware non testée.
- **Identité FAT32 non conservée** : si l'adaptation n'est pas faite, le writer
  échouera toujours en post-vérification sur la vraie Kobo ; si elle est mal
  faite, elle pourrait masquer une perte de données — les contrôles SHA/
  intégrité/colonnes/tables doivent rester complets.
- **WAL/SHM** : leur absence observée n'est pas une garantie ; l'ouverture
  `ReadWrite` peut déclencher une récupération/checkpoint sur un état de crash
  avec WAL non checkpointé ; copier le principal seul avec sidecars serait
  incohérent ; assembler principal+WAL+SHM est interdit.
- **Sauvegarde réelle** : le comportement de `OpenForDiagnostics` ReadWrite sur
  USB MSC/FAT32 avec Nickel n'a pas été testé sur la vraie base ; risque de
  modification/lock/sidecar transitoire ; critères d'abandon stricts requis.
- Lots B/C toujours interdits ; aucune écriture réelle testée ; l'absence de
  corruption sur ces copies ne prouve pas l'innocuité d'un remplacement réel.

---

# 6. Conditions minimales pour la suite

## 6.1 Conditions minimales pour envisager une sauvegarde réelle

1. Validation explicite par l'utilisateur de la Phase 3A, de ce rapport et du
   protocole §4 ; séance dédiée, surveillée.
2. Périphérique identifié sans ambiguïté (série/volume/firmware) ; **aucun
   sidecar** `-wal`/`-shm`/`-journal` au contrôle préalable ; fenêtre stable
   selon §3 (plusieurs échantillons SHA/taille/mtime/identité identiques) ;
   aucun PID Windows RM et ouverture exclusive lecture réussie (screening
   seulement, pas preuve Nickel).
3. Writer non lancé, `DeviceWritesAllowed=false`, `KoboBackupService` corrigé
   (source ReadWrite sans écriture, aucun sidecar laissé), sauvegarde PC dans
   un dossier dédié sans écrasement, manifeste + vérification indépendante
   (`VerifyBackup` et SHA), état source avant/après identique, sidecars absents.
4. Critères d'abandon §4.4 appliqués sans contournement ; restauration vers
   une copie synthétique testée et disponible ; sauvegardes existantes
   conservées.

## 6.2 Conditions minimales pour envisager un premier remplacement réel

1. Validation explicite de l'utilisateur **après** implémentation et revue de
   l'adaptation §2.2/§5.3 (identité post-remplacement non bloquante ;
   contrôles schéma/backup/sidecars renforcés) — **non faite dans cette
   mission**.
2. Suite complète verte avec les tests FAT32 inversés en succès attendu et
   tous les tests de refus (SHA incorrect, fichier absent, tiers, sidecar,
   schéma, backup, colonnes) ainsi que les 278 tests existants.
3. Sauvegarde réelle préalable vérifiée (§4) **réussie et toujours
   restaurable** (test de restauration sur copie synthétique avec la même
   sauvegarde), conservée sur PC avec manifeste.
4. Protocole réel strict : un seul livre, une seule colonne (`Title`),
   sauvegarde vérifiée préalable, appareil identifié, stabilité observée,
   sidecars absents, remplacement unique `File.Move(overwrite:true)`, contrôle
   post-remplacement complet (SHA/taille/intégrité/schéma/colonnes/Bookmark/
   WordList/sidecars/backup), puis **redémarrage physique** de la Clara BW et
   vérification : `integrity_check=ok`, `DbVersion=176`, 17 livres sideloadés,
   progression/signets intacts, persistance du titre, sauvegarde conservée.
   Arrêt immédiat et restauration préparée à la moindre anomalie.
5. `DeviceWritesAllowed` reste `false` et aucun câblage UI tant que
   l'utilisateur n'a pas explicitement validé les résultats réels ; lots B/C
   inchangés ; aucune écriture réelle en dehors de cette séance validée.

---

## Annexe — résultats exacts de build et tests (Phase 3B)

| Commande | Résultat |
|---|---|
| `dotnet build KoboLibrary.sln` | **Réussi — 0 erreur, 0 avertissement** |
| `dotnet test KoboLibrary.Tests.csproj --no-build` (suite complète) | **278 tests réussis / 278**, 0 échec, 0 ignoré, ~33,5 s |
| `KoboReplacementWriterTests` (dont 6 tests de caractérisation FAT32 ajoutés) | **22/22** réussis |
| Outil `phase3b-sqlite-diff` sur les 3 copies `C:` | exit `0` ; copies SHA inchangés, sidecars `(aucun)` |
| Outil `phase3b-inspect` sur les 3 copies `C:` | exit `0` |

Nouveaux tests ajoutés : `FAT32_Caracterisation_IdentiteConservee_Reussit`,
`FAT32_Caracterisation_IdentiteModifieeMemeContenu_RefusPostVerification`,
`FAT32_Caracterisation_IdentiteDifferenteSourceEtAncienneDestination_RefusPostVerification`,
`FAT32_Caracterisation_ShaIncorrect_Refuse`,
`FAT32_Caracterisation_FichierAbsent_Refuse`,
`FAT32_Caracterisation_FichierRemplaceParUnTiers_Refuse`.

**Aucun changement applicatif** (writer, interfaces, `DeviceWritesAllowed`,
lots B/C, firmware, UI inchangés) ; seule modification du dépôt : les 6 tests
de caractérisation dans `KoboLibrary.Tests/KoboReplacementWriterTests.cs` et
le présent document. Aucun accès `D:`/Kobo réelle pendant cette mission.
