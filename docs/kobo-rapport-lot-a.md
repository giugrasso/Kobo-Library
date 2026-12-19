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
  les quatre colonnes écrites. Drapeaux `NOT NULL`/PK réels à confirmer par
  `kobo-diag` (`StudyWriteAnalysis`) à la prochaine connexion.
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

**Ce test est conditionné à la présence de `Samples/kobo/KoboReader.sqlite`
(copie réelle via le harnais `--copier`). La copie réelle est ABSENTE à ce
jour (liseuse non connectée) : le test ne s'exécute pas. Conformément au
cahier des charges — « Ne pas considérer un test ignoré comme un test
réussi » — l'activation du lot A reste BLOQUÉE tant que cette étape n'a pas
été jouée.**

### Point 5 — Conditions d'activation

Voir section 2.

## 2. Conditions d'activation du lot A — checklist

L'activation (passage de `DeviceWritesAllowed` à `true` + câblage UI + levée
des `NotSupportedException`) n'aura lieu que si TOUTES les conditions sont
remplies :

| # | Condition | État à ce jour |
|---|---|---|
| 1 | Copie réelle et vérifiée présente (`Samples/kobo/KoboReader.sqlite`, via `kobo-diag --copier`) | **ABSENTE** — liseuse non connectée |
| 2 | Tests d'intégration sur la copie réelle passants (`KoboRealDatabaseWriteTests`) | **NON EXÉCUTÉS** (condition 1 manquante) — un test ignoré n'est pas un succès |
| 3 | Tests d'intégration sur copies synthétiques passants | FAITS (voir section 1, point 4) |
| 4 | Contrôle d'intégrité réussi (`integrity_check` avant/après chaque opération) | Implémenté et testé |
| 5 | Mécanisme de restauration validé (restauration ciblée testée, sauvegarde restaurable sur copie) | FAIT sur copies synthétiques ; à rejouer sur la copie réelle (condition 2) |
| 6 | Aucune modification des données de lecture et annotations | Testé (colonnes de lecture + `Bookmark`/`WordList` instantanés avant/après) |
| 7 | Analyse des écritures complétée (`docs/kobo-analyse-ecritures-content.md`) | FAITE — dont `StudyWriteAnalysis` du harnais à rejouer à la prochaine connexion |
| 8 | Validation explicite de l'utilisateur de ce rapport | **EN ATTENDE** |

**Tant que la condition 1 ou 2 manque, le lot A est bloqué** : le mécanisme
reste hors de portée de l'interface et `DeviceWritesAllowed` vaut `false`.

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
   colonne de `content` (101 colonnes sur la vraie base) à confirmer par
   `StudyWriteAnalysis` ; un `NOT NULL` inattendu sur une colonne écrite
   ferait échouer l'UPDATE proprement (rollback), jamais d'écriture partielle.
4. **Effets du firmware sur les colonnes internes après modification**
   (`___SyncTime`, `BookTitle`, `*Kana`) : non observables sur une copie.
5. **Redémarrage réel de la liseuse** après écriture : la persistance en
   base est testée (réouverture + `VACUUM`), le redémarrage physique de la
   Clara BW reste à constater.

## 4. Tests effectués (à ce jour)

- Build applicatif : 0 erreur / 0 avertissement.
- Suite complète : voir comptage en fin de ce rapport (section 6).
- Harnais `kobo-diag` (hors dépôt) : `StudyWriteAnalysis` ajouté et compilé
  (drapeaux `table_info`, `index_list`/`index_info`, triggers,
  `foreign_key_list` sur `content`) — à rejouer à la prochaine connexion de
  la liseuse.

## 5. Procédure d'activation prévue (après validation)

1. Connexion de la liseuse → `kobo-diag --copier` (fixture vérifiée) +
   `StudyWriteAnalysis` (contraintes réelles) ;
2. `dotnet test --filter "FullyQualifiedName~KoboRealDatabase"` sur la copie
   réelle (lecture seule ET écriture/restauration sur copie temporaire) ;
3. Revue de ce rapport avec l'utilisateur ; **validation explicite** ;
4. Activation : `DeviceWritesAllowed` → `true` (uniquement si les conditions
   de la section 2 sont toutes vertes), câblage de l'UI sur
   `KoboContentWriter.PushMetadata` avec sauvegarde vérifiée, test sur la
   vraie liseuse avec sauvegarde et restauration ciblée disponibles, puis
   constat des risques de la section 3.

## 6. Comptage des tests

Dernière course complète (`dotnet test`, 19/12/2026) :

- **Suite complète : 226 tests, 226 « réussis », 0 échec, 0 ignoré** (xUnit).
- Décompte des **30 tests ajoutés par cette phase** (196 avant → 226) :
  - `KoboWriteTests` : **21** tests (écriture, garde-fous, rollback,
    déconnexion, verrou, réouverture, réindexation simulée, conservation des
    colonnes/données de lecture, restauration ciblée) — tous exécutés sur
    copies synthétiques, tous réussis.
  - `KoboBackupTests` : **8** tests (manifeste complet, non écrasement,
    vérification, altération détectée, survie au redémarrage, restauration
    sur copie, dossier par défaut sur le PC) — tous réussis.
  - `KoboRealDatabaseWriteTests` : **1** test, **conditionné à la fixture
    réelle** `Samples/kobo/KoboReader.sqlite` (absente — liseuse non
    connectée). Il s'achève sur un avertissement explicite et **ne vérifie
    rien** : au sens du cahier des charges (« Ne pas considérer un test
    ignoré comme un test réussi »), **il ne compte PAS comme réussi**. Le
    comptage xUnit de 226 l'inhale donc comme « réussi » alors que, en
    réalité, **225 tests ont effectivement été vérifiés** et l'écriture sur
    copie réelle reste à jouer.

**Conséquence sur l'activation** : la condition 2 de la section 2 (tests sur
copie réelle) n'est **pas** satisfaite. Le lot A reste **bloqué** ; aucune
écriture sur la liseuse n'est possible tant que cette étape n'a pas été
jouée après connexion de la liseuse (`kobo-diag --copier` puis
`dotnet test --filter "FullyQualifiedName~KoboRealDatabaseWriteTests"`).