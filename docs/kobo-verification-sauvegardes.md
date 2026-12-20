# Vérification des sauvegardes Kobo existantes

**Date : 20 décembre 2026** — vérification réalisée sur le PC, sans aucun accès
à la liseuse (`D:` non ouvert, aucun SQLite sur `D:`), sans modification des
originaux.

Dossier contrôlé :
`C:\Users\giugr\OneDrive\Documents\KoboLibrary\KoboBackups`

Méthode : `KoboBackupService` (application) — `ListBackups()`, `VerifyBackup()`
et `VerifyBackupWithRestoreTest()`. La vérification d'intégrité SQLite et le
test de restauration travaillent sur une **copie temporaire** dans le dossier
temporaire système ; les éventuels sidecars présents sont recopiés tels quels
et traités par SQLite lui-même (jamais d'assemblage manuel), l'original n'est
jamais ouvert en écriture ni supprimé.

## Résultats

| Fichier | Taille | Manifeste | SHA-256 (manifeste = réel) | Intégrité | Test de restauration sur copie | Statut |
|---|---|---|---|---|---|---|
| `KoboReader-20261219-125016.sqlite` | 3 789 824 o | présent (`DbVersion 176`, `IntegrityResult ok`) | `e45cbc1979068ad92ee7f5146b68860a8cfacbd87d66e157e5beddd16226ca80` | `ok` | **réussi** — intégrité `ok`, **2 329** lignes `content`, `DbVersion 176` | **Vérifiée** |
| `KoboReader-20261219-125016 (2).sqlite` | 3 789 824 o | présent (`DbVersion 176`, `IntegrityResult ok`) | `e45cbc1979068ad92ee7f5146b68860a8cfacbd87d66e157e5beddd16226ca80` | `ok` | **réussi** — intégrité `ok`, **2 329** lignes `content`, `DbVersion 176` | **Vérifiée** |
| `KoboReader-20261219-002533.sqlite` | 3 789 824 o | **absent** | non vérifiable sans manifeste | non vérifiée | refusé (règle « sans manifeste = non vérifiée ») | **Non vérifiée — conservée** |

Détails des manifestes :

- `KoboReader-20261219-125016.sqlite` : `CreatedAtUtc`
  `2026-12-19T12:50:16.3118084Z`, `SizeBytes` 3 789 824, `DbVersion` 176,
  `IntegrityResult` `ok`.
- `KoboReader-20261219-125016 (2).sqlite` : `CreatedAtUtc`
  `2026-12-19T12:50:16.6367371Z`, `SizeBytes` 3 789 824, `DbVersion` 176,
  `IntegrityResult` `ok`.
- Les deux sauvegardes vérifiées ont le même SHA-256 (même état de base
  sauvegardé deux fois à quelques centièmes de seconde d'intervalle) ; il
  s'agit de l'état initial analysé en Phase 3B
  (`phase3a-copy-20261219-165420.sqlite`, 2 329 lignes `content`).

Artefacts présents à côté des sauvegardes (issus d'anciennes lectures
`ReadOnly`, conservés tels quels sans être supprimés ni modifiés) :

- `-wal` : **0 octet** pour les trois sauvegardes ;
- `-shm` : **32 768 octets** pour les trois sauvegardes.

Contrôle avant/après : noms, tailles et **SHA-256 de tous les fichiers du
dossier (sauvegardes, manifestes et artefacts) strictement identiques**
(`ORIGINAUX INCHANGÉS : oui`).

## Conclusion et conservation

- **Deux sauvegardes vérifiées** sont disponibles et restaurables sur copie :
  `KoboReader-20261219-125016.sqlite` et `KoboReader-20261219-125016 (2).sqlite`
  (manifeste, SHA-256, intégrité SQLite, restauration testée : 2 329 livres,
  `DbVersion 176`).
- La sauvegarde `KoboReader-20261219-002533.sqlite` (sans manifeste) reste
  présente et **n'est pas supprimée** ; elle n'est simplement pas considérée
  comme vérifiée (règle du projet : une sauvegarde sans manifeste n'est ni
  annoncée comme vérifiée ni utilisée pour une restauration).
- **Aucune sauvegarde n'a été écrasée, déplacée ou supprimée.** Toute future
  opération destructive éventuelle devra d'abord créer une **nouvelle**
  sauvegarde vérifiée (nom daté unique + manifeste), conformément à
  `KoboBackupService`.

## Dans l'application

La page « Gestion de la liseuse Kobo » → onglet **Sauvegardes PC** liste les
sauvegardes du dossier, affiche la présence du manifeste, la taille, la date,
la `DbVersion` et propose :

- **Vérifier** : présence, manifeste, nom/taille, SHA-256 et intégrité SQLite
  sur copie temporaire ;
- **Tester la restauration** : vérification complète puis restauration sur une
  copie temporaire PC et contrôle d'intégrité, de `DbVersion` et du nombre de
  lignes `content` — jamais sur l'original ni sur la liseuse.

Aucune écriture sur la liseuse n'est câblée (`DeviceWritesAllowed = false`).
