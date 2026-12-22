# Rapport final — lot A (écriture des métadonnées bibliographiques)

**Date : 19 décembre 2026** — prolonge `docs/kobo-rapport-ecriture.md`
(préparation technique validée) et `docs/kobo-analyse-ecritures-content.md`
(analyse des écritures dans `content`).

**État : RIEN N'EST ACTIVÉ SUR LA LISEUSE.** `DeviceWritesAllowed` reste
`false` ; `KoboMetadataSynchronizer.Push`, `KoboCoverSynchronizer.Push` et
`KoboSyncService.PushMetadata` lèvent toujours `NotSupportedException`. Le
mécanisme d'écriture du lot A (`KoboContentWriter`) est développé, testé sur
copies synthétiques et **n'est appelé que par les tests** — jamais par
l'interface. L'activation n'interviendra qu'après validation explicite de
l'utilisateur (section 5).

**Mise à jour du 19/12/2026 (diagnostic réel)** : la Clara BW a été connectée
et la phase de diagnostic réelle a été exécutée de bout en bout (copie
vérifiée avec manifeste, `StudyWriteAnalysis` sur la copie,
`KoboRealDatabaseWriteTests` réellement exécuté et réussi, base de la liseuse
vérifiée inchangée par SHA-256). Détail en **section 7**. Les conditions 1,
2, 5 et 7 de la checklist (section 2) étaient satisfaites.

> **AVERTISSEMENT — lot A NON ACTIVABLE en l'état (19/12/2026, postérieur à
> ce rapport).** La première écriture réelle contrôlée sur la Clara BW (un
> seul livre, une seule colonne `Title`, sauvegarde vérifiée) a réussi côté
> base mais n'a pas persisté après redémarrage, et **la base de la liseuse a
> été structurellement corrompue par le traitement du WAL par le firmware**
> (`integrity_check` en échec) ; la base a été restaurée depuis la sauvegarde
> vérifiée d'avant écriture. Conclusion du rapport
> `docs/kobo-rapport-premiere-ecriture-reelle.md` : **l'approche d'écriture
> par WAL externe n'est PAS sûre pour la liseuse ; le lot A ne doit PAS être
> activé.** La validation de ce rapport ne suffit donc plus : une nouvelle
> approche d'écriture (sans WAL externe) doit être conçue, testée sur copie
> réelle puis validée par l'utilisateur. `DeviceWritesAllowed` reste `false` ;
> la phase lecture seule reste la seule validée.

---

## 1. Ce qui a été fait (cahier des charges « Dernière revue avant activation du lot A »)

### Point 1 — Sauvegardes

- **Stockage sur le PC** : `Documents\KoboLibrary\KoboBackups` (jamais sur la
  liseuse). Dossier configurable (tests).
- **Chaque sauvegarde vérifiée porte un manifeste sidecar JSON**
  (`<fichier>.manifest.json`, écrit en dernier et atomiquement) :
  empreinte **SHA-256**, **taille** en octets, **date UTC**, version
  **DbVersion** de la base sauvegardée, résultat du contrôle d'intégrité.
- **Écriture atomique** : la copie est produite dans un fichier temporaire
  (`.part-…`) puis déplacée sous son nom définitif daté unique — un crash en
  cours de copie ne laisse jamais un nom définitif partiel, et
  **une sauvegarde vérifiée n'est jamais écrasée ni supprimée
  automatiquement** (seuls les fichiers que la méthode vient de créer sont
  supprimés en cas d'échec).
- **Vérification** (`VerifyBackup`) : présence + empreinte SHA-256 comparée
  au manifeste + `PRAGMA integrity_check`. **Sans manifeste, une sauvegarde
  n'est pas considérée comme vérifiée** (crash possible en cours de
  création) et une restauration est refusée.
- **Restauration testée sur une copie** (`RestoreVerifiedBackup`) : la
  sauvegarde est re-vérifiée, puis recopiée via `sqlite3_backup` vers une
  destination distincte, puis contrôlée. Testée sur copie jetable
  (`KoboBackupTests.RestaurationTesteeSurUneCopie`) ; la sauvegarde d'origine
  n'est jamais modifiée.
- **Survie aux crash** : une sauvegarde vérifiée est un fichier sur disque —
  testée après « redémarrage » complet de l'application
  (`SauvegardeVerifieeSurviteAuRedemarrageDeApplication`) ; un fichier sans
  manifeste (crash entre copie et manifeste) n'est jamais exploitable
  (`SauvegardeSansManifesteNestPasVerifiee`).

### Point 2 — Analyse des écritures dans `content`

Voir `docs/kobo-analyse-ecritures-content.md` (détail complet). Synthèse :

- **Seule la table `content` est écrite**, uniquement pour `ContentType = '6'`.
- **Liste blanche stricte** : `Title`, `Attribution`, `Series`,
  `SeriesNumber` — rien d'autre n'est jamais écrit (colonnes de lecture,
  images, internes firmware : hors périmètre permanent).
- **`WHERE ContentID = $contentId AND ContentType = '6'`** : `ContentID` est
  la clé primaire (index automatique), l'UPDATE ne peut viser qu'une ligne.
- **Re-vérification du ContentID avant tout UPDATE** : la ligne doit exister
  en tant que livre, et si les deux côtés renseignent un ISBN, il doit
  correspondre (`KoboBookMatcher.IsbnKey`) — sinon « édition différente »,
  refus. Jamais d'UPDATE à l'aveugle.
- **Nombre de lignes modifiées = 1 exactement**, sinon rollback complet
  (testé : trigger `RAISE(IGNORE)`).
- **Aucun trigger ne cible `content`** sur le schéma observé (seul trigger de
  la base : `kobo_plus_asset_cleanup`, autre table) ; aucun index ne couvre
  les quatre colonnes écrites. Drapeaux `NOT NULL`/PK réels **confirmés le
  19/12/2026** par `kobo-diag --copier` (`StudyWriteAnalysis` exécuté sur la
  copie vérifiée) : `Title`, `Attribution`, `Series`, `SeriesNumber` — aucun
  `NOT NULL`, aucun défaut, `pk=0` ; aucun index ne les couvre ; aucune clé
  étrangère sur `content` (section 7).
- **Intégrité `PRAGMA integrity_check` avant et après** écriture ;
  **transaction avec rollback** sur toute erreur (échec au milieu d'une
  instruction testé via trigger `RAISE(ABORT)` ; déconnexion en cours
  d'opération testée).

### Point 3 — Journal de modifications et retour arrière

- **Migration v9** de la base locale : tables `KoboWriteBatches` (un lot par
  opération : identifiant de synchronisation, appareil, version DbVersion,
  date de début/fin, statut, message, intégrité avant/après) et
  `KoboWriteJournal` (une ligne par colonne modifiée : `ContentID`,
  **ancienne valeur**, **nouvelle valeur**, colonne, date, version DbVersion,
  identifiant de synchronisation, résultat des contrôles).
- Le journal local est écrit **après le commit appareil** : il ne contient que
  des écritures réellement effectuées.
- **Restauration ciblée** (`KoboContentWriter.RestoreColumns`) : remet les
  valeurs d'avant KoboLibrary pour les colonnes demandées uniquement —
  **jamais de restauration globale de la base**. Conservateur : une colonne
  dont la valeur actuelle diffère de celle écrite par KoboLibrary est
  **refusée** (modifiée depuis — jamais d'écrasement). La restauration est
  elle-même journalisée ; une seconde restauration ne réécrit pas la valeur
  intermédiaire (parcours complet du journal, testé).
- Le journal n'est jamais effacé : il reste consultable pour l'audit.

### Point 4 — Tests d'intégration

Sur copies **synthétiques** du schéma observé (`KoboDatabaseBuilder`,
famille `kobo-content-v176`), tous exécutés par `dotnet test` :

| Scénario exigé | Test |
|---|---|
| Modification de titre | `ModificationDeTitreEcritEtJournalisee` |
| Modification d'auteur | `ModificationDauteurEcriteSeule` |
| Modification de série et numéro de tome | `ModificationDeSerieEtNumeroDeTome` |
| Plusieurs modifications sur un même livre | `PlusieursModificationsSurUnMemeLivre` |
| Échec au milieu d'une transaction | `EchecAuMilieuDeLaTransactionAnnuleLEcriture` (trigger `RAISE(ABORT)`) |
| Rollback | `NombreDeLignesInattenduProvoqueUnRollback` (trigger `RAISE(IGNORE)`) |
| Déconnexion simulée | `LiseuseDeconnecteeEcritureInterrompue` |
| Base verrouillée | `BaseVerrouilleeEcritureRefusee` (verrou EXCLUSIVE, reprise après libération) |
| Redémarrage et réouverture de la base | `ValeursPersisteesApresReouvertureDeLaBase` |
| Persistance après réindexation simulée | `PersistanceApresReindexationSimulee` (progression modifiée + `VACUUM`) |
| Conservation de toutes les autres colonnes | `EcritureNeToucheQueLesColonnesDeLaListeBlanche` + `DonneesDeLectureEtAnnotationsIntactes` |
| Refus : ContentID introuvable / non-livre / ISBN différents / livre non lié | `ContentIDIntrouvableEcritureRefusee`, `LigneQuiNestPlusUnLivreRefusee`, `IsbnDifferentsEcritureRefusee`, `LivreNonLieAEcritureRefusee` |
| Restauration ciblée (+ seconde restauration, refus si valeur modifiée depuis, hors périmètre, sans journal) | `RestaurationCibleeRemetLaValeurDOrigine`, `SecondeRestaurationNeRecreasePasLaValeurIntermediaire`, `RestaurationRefuseeSiLaValeurAChangeDepuis`, `RestaurationHorsPerimetreOuSansJournalRefusee` |
| Sauvegardes (manifeste complet, non écrasement, altération détectée, crash, restauration sur copie) | `KoboBackupTests` (8 tests) |

Sur **copie de la vraie base** (`KoboRealDatabaseWriteTests`) : écriture +
conservation de toutes les colonnes + données de lecture/annotations +
restauration ciblée, sur une **copie temporaire** de la fixture — la fixture
d'origine n'est jamais modifiée (SHA-256 vérifié avant/après).

**Ce test a été réellement exécuté le 19/12/2026** sur la copie réelle créée
par le harnais `--copier` (`Samples/kobo/KoboReader.sqlite`, présente et
vérifiée) : livre « Celle qui sait » (`ContentType = 6`), titre modifié puis
restauré par restauration ciblée, toutes les autres colonnes et les tables
`Bookmark`/`WordList` intactes, fixture d'origine au SHA-256 identique
avant/après. **Réussi.** Conformément au cahier des charges, un saut n'aurait
pas compté comme un succès — le test s'est bien joué (section 7).

### Point 5 — Conditions d'activation

Voir section 2.

## 2. Conditions d'activation du lot A — checklist

L'activation (passage de `DeviceWritesAllowed` à `true` + câblage UI + levée
des `NotSupportedException`) n'aura lieu que si TOUTES les conditions sont
remplies :

| # | Condition | État à ce jour |
|---|---|---|
| 1 | Copie réelle et vérifiée présente (`Samples/kobo/KoboReader.sqlite`, via `kobo-diag --copier`) | **FAITE le 19/12/2026** — copie via `sqlite3_backup`, manifeste sidecar, `KoboBackupService.VerifyBackup` réussi (empreinte + intégrité ok, DbVersion 176) |
| 2 | Tests d'intégration sur la copie réelle passants (`KoboRealDatabaseWriteTests`) | **FAITS le 19/12/2026** — réellement exécutés (pas ignorés) et réussis ; fixture SHA-256 identique avant/après ; suite complète 226/226, 0 ignoré |
| 3 | Tests d'intégration sur copies synthétiques passants | FAITS (voir section 1, point 4) |
| 4 | Contrôle d'intégrité réussi (`integrity_check` avant/après chaque opération) | Implémenté, testé et rejoué sur la copie réelle |
| 5 | Mécanisme de restauration validé (restauration ciblée testée, sauvegarde restaurable sur copie) | FAIT sur copies synthétiques **et rejoué sur la copie réelle** (restauration ciblée du titre, section 7) |
| 6 | Aucune modification des données de lecture et annotations | Testé (colonnes de lecture + `Bookmark`/`WordList` instantanés avant/après) et rejoué sur la copie réelle |
| 7 | Analyse des écritures complétée (`docs/kobo-analyse-ecritures-content.md`) | FAITE — `StudyWriteAnalysis` rejoué le 19/12/2026 **sur la copie** (section 7) : aucun `NOT NULL`, aucun index ni trigger couvrant les colonnes écrites |
| 8 | Validation explicite de l'utilisateur de ce rapport | **EN ATTENTE — insuffisante en l'état** : l'écriture réelle du 19/12/2026 (`docs/kobo-rapport-premiere-ecriture-reelle.md`) a corrompu la base de la liseuse (WAL externe) ; lot A NON ACTIVABLE tant qu'une nouvelle approche n'est pas conçue, testée et validée |

**Conditions 1 et 2 satisfaites le 19/12/2026.** Le mécanisme reste toutefois
hors de portée de l'interface et `DeviceWritesAllowed` vaut `false` :
l'activation n'interviendra qu'après validation explicite de l'utilisateur
(condition 8).

## 3. Risques qui ne peuvent PAS être vérifiés sur une copie

Documentés ici conformément au cahier des charges ; à constater sur la vraie
liseuse après activation (avec sauvegarde vérifiée et restauration ciblée
disponibles) :

1. **Synchronisation Kobo en ligne** : une modification locale de
   métadonnées peut être écrasée ou signalée en conflit par le sync du
   firmware si l'ouvrage provient du compte Kobo. Comportement non
   observable sur une copie. Mitigation : ouvrages sideloadés = cas
   d'usage principal ; restauration ciblée disponible ; KoboLibrary n'écrit
   jamais `___SyncTime`/`SyncConflictType` (ne force jamais un sync).
2. **Réindexation réelle du firmware** : le comportement exact après
   réindexation (rafraîchissement de l'affichage, colonne `BookTitle` distincte
   de `Title`, colonnes dérivées éventuelles) n'est pas vérifiable sur une
   copie. La persistance en base est certaine (tests), l'affichage reste à
   constater.
3. **Contraintes réelles non observées** : drapeaux `NOT NULL`/PK de chaque
   colonne de `content` (101 colonnes sur la vraie base) — **confirmés le
   19/12/2026** par `StudyWriteAnalysis` sur la copie réelle (section 7) :
   aucune contrainte `NOT NULL`, aucun défaut et `pk=0` sur les quatre
   colonnes du lot A ; aucun index ni trigger ne les couvre. Le risque
   restait théorique de toute façon : un `NOT NULL` inattendu aurait fait
   échouer l'UPDATE proprement (rollback), jamais d'écriture partielle.
4. **Effets du firmware sur les colonnes internes après modification**
   (`___SyncTime`, `BookTitle`, `*Kana`) : non observables sur une copie.
5. **Redémarrage réel de la liseuse** après écriture : la persistance en
   base est testée (réouverture + `VACUUM`), le redémarrage physique de la
   Clara BW reste à constater.

## 4. Tests effectués (à ce jour)

- Build applicatif : 0 erreur / 0 avertissement.
- Suite complète : voir comptage en fin de ce rapport (section 6).
- Harnais `kobo-diag` (hors dépôt) : `StudyWriteAnalysis` **exécuté le
  19/12/2026 sur la copie vérifiée** (drapeaux `table_info`,
  `index_list`/`index_info`, triggers, `foreign_key_list` sur `content`) —
  résultats en section 7. Le mode `--copier` du harnais a par ailleurs été
  adapté : la copie porte désormais un manifeste sidecar vérifié par
  `KoboBackupService.VerifyBackup`, et `StudyWriteAnalysis` y est exécutée
  exclusivement (jamais sur la liseuse en mode `--copier`).

## 5. Procédure d'activation prévue (après validation)

1. ~~Connexion de la liseuse → `kobo-diag --copier` (fixture vérifiée) +
   `StudyWriteAnalysis` (contraintes réelles)~~ — **FAIT le 19/12/2026**
   (section 7) ;
2. ~~`dotnet test --filter "FullyQualifiedName~KoboRealDatabase"` sur la copie
   réelle (lecture seule ET écriture/restauration sur copie temporaire)~~ —
   **FAIT le 19/12/2026**, 2 tests réussis (section 7) ;
3. Revue de ce rapport avec l'utilisateur ; **validation explicite** ;
4. Activation : `DeviceWritesAllowed` → `true` (uniquement si les conditions
   de la section 2 sont toutes vertes), câblage de l'UI sur
   `KoboContentWriter.PushMetadata` avec sauvegarde vérifiée, test sur la
   vraie liseuse avec sauvegarde et restauration ciblée disponibles, puis
   constat des risques de la section 3.

## 6. Comptage des tests

Dernière course complète (`dotnet test`, 19/12/2026, après la phase de
diagnostic réel) :

- **Suite complète : 226 tests, 226 réussis, 0 échec, 0 ignoré** (xUnit).
- Décompte des **30 tests ajoutés par cette phase** (196 avant → 226) :
  - `KoboWriteTests` : **21** tests (écriture, garde-fous, rollback,
    déconnexion, verrou, réouverture, réindexation simulée, conservation des
    colonnes/données de lecture, restauration ciblée) — tous exécutés sur
    copies synthétiques, tous réussis.
  - `KoboBackupTests` : **8** tests (manifeste complet, non écrasement,
    vérification, altération détectée, survie au redémarrage, restauration
    sur copie, dossier par défaut sur le PC) — tous réussis.
  - `KoboRealDatabaseWriteTests` : **1** test sur la fixture réelle —
    **réellement exécuté le 19/12/2026** (fixture présente) et réussi, avec
    fixture au SHA-256 identique avant/après. Il compte désormais pleinement
    comme réussi : **les 226 tests ont tous été effectivement vérifiés**.
- Harnais `kobo-diag --copier` (19/12/2026) : copie réelle vérifiée
  (manifeste + `VerifyBackup`), `StudyWriteAnalysis` sur la copie, base de la
  liseuse SHA-256 inchangée (section 7).

**Conséquence sur l'activation** : toutes les conditions techniques de la
section 2 sont satisfaites. Le lot A reste **bloqué par la seule condition 8**
(validation explicite de l'utilisateur de ce rapport) ; aucune écriture sur la
liseuse n'est possible avant cette validation, `DeviceWritesAllowed` valant
`false`.

## 7. Diagnostic réel du 19/12/2026 — Clara BW connectée

### 7.1 Préconditions vérifiées

| Précondition | Constat |
|---|---|
| Liseuse connectée et identifiée | Lecteur **D:** `KOBOeReader`, amovible, 12,3 Go — `D:\.kobo\KoboReader.sqlite` présent (3 789 824 octets) |
| Référence SHA-256 de la base réelle enregistrée **avant** toute opération | `6BBB2C1E1418421E80EBAAB075E91B9FC601D7B0B1A1A947E1684B97E300004D` (aucun sidecar `-wal`/`-shm` à ce moment) |
| Build applicatif propre | 0 erreur / 0 avertissement (applicatif + harnais) |
| Harnais adapté | Mode `--copier` : la copie porte désormais un **manifeste sidecar** vérifié par `KoboBackupService.VerifyBackup`, et `StudyWriteAnalysis` y est exécutée **exclusivement** (jamais sur la liseuse en mode `--copier`) |

### 7.2 Copie vérifiée (`kobo-diag --copier`)

- Snapshot via `sqlite3_backup` depuis une connexion **lecture seule** de la
  base de la liseuse → `Samples\kobo\KoboReader.sqlite` (fixture jetable,
  ignorée par Git).
- `PRAGMA integrity_check` sur la copie : **ok** (contrôle avant écriture de
  la fixture ; toute copie non vérifiée est supprimée).
- **Manifeste sidecar** `KoboReader.sqlite.manifest.json` (même format que
  `KoboBackupService`) : SHA-256
  `e45cbc1979068ad92ee7f5146b68860a8cfacbd87d66e157e5beddd16226ca80`,
  3 789 824 octets, **DbVersion 176**, intégrité `ok`, date UTC.
- Vérification par le service applicatif lui-même
  (`KoboBackupService.VerifyBackup`) : **« Sauvegarde vérifiée : empreinte et
  intégrité ok (DbVersion 176) »** — aucun contournement possible (échec =
  exception, phase arrêtée).
- Empreinte SHA-256 de la fixture recalculée indépendamment : **identique au
  manifeste**.

### 7.3 `StudyWriteAnalysis` — exécutée exclusivement sur la copie

Base analysée : `C:\Temp\Kobo-Library\Samples\kobo\KoboReader.sqlite` (la
liseuse n'a jamais été la cible de cette analyse en mode `--copier`).

- **Drapeaux `table_info(content)`** — colonnes du lot A :
  - `Title` (TEXT) : NOT NULL=non, défaut=(aucun), pk=0
  - `Attribution` (TEXT) : NOT NULL=non, défaut=(aucun), pk=0
  - `Series` (TEXT) : NOT NULL=non, défaut=(aucun), pk=0
  - `SeriesNumber` (TEXT) : NOT NULL=non, défaut=(aucun), pk=0
- **Index de `content`** : `content_bookid_index` (unique=False,
  `[BookID]`) et `sqlite_autoindex_content_1` (unique=True, origine `pk`,
  `[ContentID]`). **Aucun index ne couvre les quatre colonnes écrites.**
- **Triggers** : un seul trigger dans toute la base —
  `kobo_plus_asset_cleanup` sur `KoboPlusAssetGroup` (autre table).
  **Aucun trigger ne cible `content`.**
- **Clés étrangères de `content`** : aucune.
- **Conclusion** : un `UPDATE … WHERE ContentID = $id AND ContentType = '6'`
  ciblé sur la clé primaire n'a **aucun effet de bord SQLite attendu** —
  hypothèse de conception confirmée sur le schéma réel.

### 7.4 Tests sur la copie réelle

- `KoboRealDatabaseTests.CopieDeLaBaseReelleLectureSeuleSuccesEtFichierInchange`
  : **réussi** — schéma Known (`kobo-content-v176`, DbVersion 176), 27 états
  de lecture importés en lecture seule, fichier inchangé.
- `KoboRealDatabaseWriteTests.EcritureEtRestaurationCibleesSurUneCopieDeLaBaseReelle`
  : **réussi** (réellement exécuté, pas ignoré) — livre « Celle qui sait »
  (`ContentType = 6`), titre modifié (« … (test lot A) »), 1 colonne mise à
  jour, sauvegarde vérifiée créée, journal local complet, **restauration
  ciblée** réussie, toutes les autres colonnes de la ligne et les tables
  `Bookmark`/`WordList` inchangées, fixture d'origine au SHA-256 identique
  avant/après.
- Suite complète : **226/226 réussis, 0 échec, 0 ignoré**.

### 7.5 Anomalies et observations relevées (aucune correction appliquée)

1. **Nouvelles valeurs ReadStatus observées** : `0` (24 livres), `1` (2
   livres), `2` (1 livre) — jusqu'ici seule la valeur `0` avait été relevée.
   `1` coexiste avec une progression de 0 % (« La boulangerie du pain
   d'épices… », incohérence déjà signalée) et `2` avec 100 % (« La psy »).
   **Aucune correspondance n'est inventée** ; la valeur 1/2 ne débloque rien
   (lot C toujours interdit — étude ReadStatus à documenter avant toute
   écriture de statut de lecture).
2. **25 conflits d'import « date appareil absente ou invalide »** + 1
   conflit de cohérence : comportement attendu et déjà connu de la politique
   pure (`KoboReadingPolicy`) — valeurs appliquées sans référence temporelle,
   jamais d'écrasement. Sans impact sur le lot A.
3. **Sidecars `-wal`/`-shm` apparus sur la liseuse** pendant l'opération
   (`KoboReader.sqlite-wal` 0 octet, `KoboReader.sqlite-shm` 32 Ko) : artefacts
   WAL éphémères créés par l'ouverture **lecture seule** d'une base en mode
   WAL — le fichier principal est inchangé (SHA-256 + `LastWriteTime`
   identiques à la référence d'avant opération).

### 7.6 Vérification finale — la liseuse n'a pas été modifiée

| Contrôle | Résultat |
|---|---|
| SHA-256 de `D:\.kobo\KoboReader.sqlite` après l'ensemble des opérations | `6BBB2C1E…004D` — **identique à la référence d'avant opération** |
| `LastWriteTime` du fichier principal | inchangé (11:52:28, antérieur aux opérations) |
| Fixtures `Samples\kobo` après les tests | SHA-256 identique au manifeste — les tests ont travaillé sur une copie temporaire, la fixture n'a jamais été ouverte en écriture |
| Dépôt Git | arbre de travail propre (`Samples/` ignoré) ; aucune modification de code applicatif pendant le diagnostic |
| `DeviceWritesAllowed` | toujours `false` — inchangé |
| `KoboContentWriter` | appelé uniquement par les tests (sur copie temporaire) — jamais sur la base réelle |
| Méthodes `Push` | toujours `NotSupportedException` — jamais activées |

### 7.7 Limites de cette phase

- Les écritures ont été testées sur une **copie** de la vraie base : les
  effets réels du firmware après écriture sur la liseuse (réindexation,
  sync en ligne, affichage) restent les risques non vérifiables sur copie
  documentés en section 3.
- La fixture reflète l'état de la base au 19/12/2026 11:59 UTC ; une
  modification de la liseuse entretemps rendrait la fixture obsolète (le
  harnais la recopie et la revérifie à chaque `--copier`).
- `StudyWriteAnalysis` confirme le schéma **observé** (famille
  `kobo-content-v176`) ; un autre firmware Could présenter un schéma différent
  (la politique conservatrice `KoboSchemaAdapter` refuse alors toute
  opération).

**Prochaine étape : validation explicite de l'utilisateur de ce rapport
(condition 8). Aucune activation du lot A avant cette validation.**