# Rapport — Première écriture réelle contrôlée (lot A) sur Kobo Clara BW

**Date : 19 décembre 2026** — prolonge `docs/kobo-rapport-lot-a.md` (rapport
final du lot A) et `docs/kobo-rapport-ecriture.md` (préparation technique).

**Objet :** première opération d'écriture **réelle** sur la liseuse de
l'utilisateur, dans le cadre strict du lot A — un seul livre sideloadé, une
seule colonne (`Title`), une seule opération, avec sauvegarde vérifiée,
transaction, journal et restauration ciblée possible.

**Verdict : l'écriture a réussi côté base, mais n'a PAS persisté après
redémarrage, et la base de la liseuse a été structurellement corrompue par le
traitement du WAL par le firmware. La base a été restaurée depuis la sauvegarde
vérifiée d'avant écriture (validation explicite de l'utilisateur) ; elle est de
nouveau saine (`integrity_check` ok, 17 livres sideloadés, titre d'origine).**

**Conséquence : l'approche d'écriture par WAL externe n'est PAS sûre pour la
liseuse. Le lot A ne doit PAS être activé. La phase lecture seule est validée.**

---

## 1. Périmètre respecté

Conformément au cahier des charges, **une seule** opération a été effectuée :

| Élément | Valeur |
|---|---|
| Livre cible | « La psy » — Freida McFadden (sideloadé, lié au livre local #35) |
| `ContentID` | `file:///mnt/onboard/McFadden, Freida/psy, La - Freida McFadden.kepub.epub` |
| `ContentType` | `6` |
| ISBN | aucun (contrôle ISBN **ignoré** — exige que les **deux** ISBN soient présents et différents) |
| Colonne écrite | **`Title` uniquement** (liste blanche ; `Attribution`/`Series`/`SeriesNumber` conservés) |
| Ancienne valeur | `La psy` |
| Nouvelle valeur | `La psy [TEST]` |

**Interdits respectés :** aucune écriture `Attribution`/`Series`/`SeriesNumber`,
couvertures, progression/`ReadStatus`/signets/annotations/surlignages, plusieurs
livres, synchronisation en masse, colonnes firmware, tables `Bookmark`/`WordList`,
lots B/C, ni écriture automatique. **Aucun changement de code applicatif** :
l'opération a été pilotée par un harnais hors dépôt (`kobo-ecrite`) appelant
directement `KoboContentWriter`, avec double confirmation (`etat` lecture seule
puis `ecrire --confirme`). `DeviceWritesAllowed` est resté `false` et
l'interface n'a jamais appelé `KoboContentWriter`.

---

## 2. Matériel et contexte

| Élément | Valeur |
|---|---|
| Liseuse | Kobo Clara BW — `KOBOeReader (D:)`, `D:\.kobo\KoboReader.sqlite` |
| Firmware | **4.9.77** (build 4.46.23852, fichier `P365692007761`) |
| `DbVersion` | **176** |
| Schéma | **`Known`**, famille `kobo-content-v176` |
| État avant écriture | intégrité `ok`, 0 lot d'écriture en cours, 17 livres sideloadés |

---

## 3. Sauvegarde préalable

Une sauvegarde vérifiée a été créée **avant** l'écriture (mécanisme
`KoboBackupService.CreateVerifiedBackup` : `sqlite3_backup` + `integrity_check`
+ manifeste sidecar JSON écrit en dernier et atomiquement) :

- **Fichier :** `Documents\KoboLibrary\KoboBackups\KoboReader-20261219-125016.sqlite`
- **SHA-256 :** `E45CBC1979068AD92EE7F5146B68860A8CFACBD87D66E157E5BEDDD16226CA80`
- **Manifeste :** présent, intégrité `ok`, `DbVersion` 176, 2329 lignes `content`.
- Une **seconde** sauvegarde vérifiée du mécanisme (prise juste avant l'UPDATE) :
  `KoboReader-20261219-125016 (2).sqlite`, même SHA-256. **Les deux sont
  conservées et n'ont jamais été supprimées.**

---

## 4. Écriture et contrôles après écriture (réussis)

`KoboContentWriter.PushMetadata` a renvoyé **succès**, `SyncId`
`b921f3a9a94d41978fc49c788b8fbb5c`, **une seule colonne modifiée : `Title`**.

Contrôles effectués juste après l'écriture (tous passés) :

- Seule la colonne `Title` a changé ; toutes les autres identiques.
- Titre lu en base : « La psy [TEST] ».
- `Bookmark` intact, `WordList` intacte — **mais ces tables sont vides sur cette
  liseuse** (SHA-256 d'une chaîne vide `E3B0C442…B855`) : le contrôle prouve
  seulement que l'écriture n'y a ajouté aucune ligne, **pas** la préservation de
  signets existants (il n'y en a pas).
- Journal : `Title` « La psy » → « La psy [TEST] » consigné
  (`2026-12-19T12:50:16Z`).
- Lot : statut **`succes`**, intégrité **avant** `ok`, **après** `ok`.

**Observation importante :** le SHA-256 du fichier **principal**
`KoboReader.sqlite` est **inchangé** après l'écriture
(`6BBB2C1E1418421E80EBAAB075E91B9FC601D7B0B1A1A947E1684B97E300004D`, identique à
la référence d'avant expérimentation). La modification réside **entièrement dans
le sidecar WAL** (`KoboReader.sqlite-wal`, 4 224 octets) — comportement SQLite
attendu : la transaction est persistée dans le WAL, pas encore fusionnée dans le
fichier principal. C'est ce que le test de redémarrage devait valider.

---

## 5. Redémarrage et affichage — ANOMALIE

Déconnexion propre via Windows (éjection), puis **redémarrage physique** de la
Clara BW par l'utilisateur.

**Résultat observé : le titre affiché est INCHANGÉ (« La psy »).** La
modification n'a **pas persisté**.

Diagnostic en lecture seule après reconnexion :

- Les sidecars `-wal` et `-shm` ont **disparu** (fusionnés/supprimés par la
  liseuse au démarrage).
- Le fichier principal `KoboReader.sqlite` a été **modifié à 13:56** (SHA-256
  `1D513ABBCE9C75A431262521286D5DDA1DAB6699B8544FFCAE7F6CB841911AE7`, différent
  de la référence `6BBB2C1E…`).
- **`integrity_check` EN ÉCHEC de façon constante** (deux passages) — erreurs
  structurelles B-tree : « 2nd reference to page », « Rowid 50 out of order »,
  « overflow list length is 2 but should be 3 », pages « never used ».
- Le titre est revenu à « La psy » en base.
- Des colonnes de progression ont été modifiées **par la liseuse elle-même**
  pendant le redémarrage (`DateLastRead`, `FirstTimeReading`,
  `ChapterIDBookmarked`, `ReadStatus`, `___PercentRead`, `TimeSpentReading`).
- Le comptage de livres sideloadés est passé de 17 à **18** par requête — il
  s'agit d'une **ligne fantôme** due à la corruption B-tree : la liseuse, elle,
  affiche correctement **17 livres** (vérifié par l'utilisateur : « elle
  fonctionne correctement et je vois 17 livres »).

**Interprétation :** le WAL (qui contenait « La psy [TEST] ») a été traité par
le firmware au démarrage — fusionné dans le fichier principal puis supprimé —
mais le changement de titre a été **annulé** et la base a été **corrompue
structurellement**. L'écriture par WAL externe ne survit donc pas au
redémarrage de la liseuse, et son traitement par le firmware peut corrompre la
base.

---

## 6. Restauration globale (validation explicite de l'utilisateur)

La corruption dépasse le cadre d'une restauration ciblée de colonnes (le titre
était déjà revenu à sa valeur d'origine), et il s'agit d'une **corruption
structurelle**. L'utilisateur a été informé et a **explicitement validé une
restauration globale** depuis la sauvegarde vérifiée d'avant écriture.

Mécanique employée (`kobo-ecrite restaurer-globale --confirme`, s'appuyant sur
`KoboBackupService.RestoreVerifiedBackup`), avec préservation de la base
corrompue comme preuve :

1. **Vérification préalable** de la sauvegarde : existe, manifeste `ok`,
   intégrité `ok`.
2. **Préservation de la base corrompue sur le PC** :
   `C:\Users\giugr\AppData\Local\Temp\opencode\kobo-corrompu-20261219-132118.sqlite`,
   SHA-256 `290D7D8B8F7EA069C89ABA05F59A40E343A5F1A9E1DDB5B1D55E91A4A5637255`.
3. **Renommage de la base corrompue sur la liseuse** (aucune suppression) :
   `KoboReader.sqlite` → `KoboReader.sqlite.corrompu-20261219-132118`.
4. **Restauration** de la sauvegarde vérifiée vers une destination neuve
   `D:\.kobo\KoboReader.sqlite` (re-vérification manifeste + SHA + intégrité,
   copie via `sqlite3_backup`, vérification de la destination après). **Rollback
   du renommage prévu en cas d'échec** (non déclenché).
5. **Contrôles après restauration** : intégrité `ok`, `DbVersion` 176, 17 livres
   sideloadés (`file://`), titre « La psy » d'origine.

**Preuve de fidélité :** le SHA-256 du fichier restauré est
`E45CBC1979068AD92EE7F5146B68860A8CFACBD87D66E157E5BEDDD16226CA80`,
**identique à celui de la sauvegarde vérifiée** — la copie est octet pour octet
fidèle. Un diagnostic `etat` ultérieur confirme : intégrité `ok`, schéma `Known`,
0 lot en cours, **17 livres sideloadés** (retour exact à l'état d'avant
expérimentation).

**Note :** le SHA-256 de la base corrompue au moment de la restauration
(`290D7D8B…`) diffère de celui constaté juste après le redémarrage
(`1D513ABB…`) : la liseuse, restée connectée et fonctionnelle entre les deux,
avait continué à modifier sa base. La copie préservée sur le PC correspond à
l'état au moment de la restauration.

---

## 7. Contrôles réellement effectués vs non réalisés

**Réellement effectués :**

- Préconditions avant écriture : intégrité `ok`, schéma `Known`, 0 lot en cours,
  sonde d'écriture `ok`, livre unique sans ambiguïté.
- Sauvegarde vérifiée préalable (manifeste + SHA-256 + `integrity_check`).
- Écriture `Title` unique via `KoboContentWriter.PushMetadata` (liste blanche,
  re-vérification `ContentID`/`ContentType`, lignes modifiées = 1).
- Contrôles après écriture : seule la colonne `Title` changée, titre lu,
  `Bookmark`/`WordList` intactes, journal, lot `succes`, intégrité avant/après.
- Redémarrage physique et observation de l'affichage sur la liseuse.
- Diagnostic lecture seule post-redémarrage (deux passages, corruption constante).
- Restauration globale depuis la sauvegarde vérifiée, avec contrôles après.

**Non réalisés / limites :**

- **Préservation de signets/annotations existants** : non démontrable — les
  tables `Bookmark` et `WordList` sont **vides** sur cette liseuse.
- **Cause exacte de la corruption** : non prouvée. L'intégrité était `ok` avant
  l'écriture, ce qui rend l'écriture/WAL suspecté, mais le traitement interne du
  firmware n'est pas accessible pour confirmer le mécanisme.
- **État de runtime de la liseuse après restauration** : le fichier sur disque
  est sain et identique à la sauvegarde, mais la liseuse doit relire la base
  (redémarrage) pour confirmer son fonctionnement nominal — à vérifier par
  l'utilisateur.
- **Comportement du firmware** vis-à-vis d'un WAL écrit externalement : non
  documenté de l'intérieur ; seule l'observation empirique est disponible.

---

## 8. Conclusion et risques résiduels

**Conclusion :**

1. L'écriture `Title` via `KoboContentWriter` a fonctionné **côté base** (tous
   les contrôles post-écriture passés), mais **n'a pas persisté** après
   redémarrage : le firmware a annulé le changement.
2. Le traitement du WAL par le firmware au démarrage a **corrompu structurellement**
   la base (`integrity_check` en échec). **L'approche d'écriture par WAL externe
   n'est PAS sûre pour la liseuse.**
3. La sauvegarde vérifiée et le mécanisme de restauration ont **joué pleinement
   leur rôle** : la liseuse est revenue à un état sain et connu, sans perte de
   livres.
4. **Le lot A ne doit PAS être activé.** La phase lecture seule est validée.

**Risques résiduels :**

- La liseuse doit être **redémarrée** pour que le firmware relise la base
  restaurée et confirme son fonctionnement nominal (le fichier sur disque est
  sain et identique à la sauvegarde vérifiée).
- La base corrompue est **conservée comme preuve** à deux endroits (copie PC
  `kobo-corrompu-20261219-132118.sqlite` + renommage sur la liseuse
  `KoboReader.sqlite.corrompu-20261219-132118`). Elle ne doit pas être supprimée
  avant analyse ; sa suppression relève de l'utilisateur.
- `ReadStatus: 2` a été observé sur « La psy » (livre lu à 100 %) — **lot C
  (`ReadStatus`) reste interdit** tant que d'autres valeurs n'ont pas été
  observées de façon fiable.
- Toute nouvelle tentative d'écriture sur la liseuse doit reprendre cette
  expérience comme enseignement : **ne pas réintroduire d'écriture par WAL
  externe sans un mécanisme de fusion/checkpoint maîtrisé et validé.**

---

## 9. État final du dépôt et de la liseuse

- **Aucun changement de code applicatif** dans cette mission ; le présent rapport
  est le premier changement du dépôt.
- `DeviceWritesAllowed` reste `false` ; `KoboContentWriter` n'est appelé que par
  les tests et ce harnais hors dépôt.
- Liseuse : base restaurée, **saine** (`integrity_check` ok), 17 livres
  sideloadés, titre « La psy » d'origine, sauvegardes vérifiées conservées.
- **Aucune deuxième écriture n'a été effectuée.** Le présent rapport est soumis
  à une **nouvelle validation explicite** de l'utilisateur avant toute suite
  (deuxième livre, autre colonne, ou activation générale du lot A).