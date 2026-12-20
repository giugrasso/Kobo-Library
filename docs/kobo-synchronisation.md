# Synchronisation physique et état de lecture — implémentation et limites

**Date : 20 décembre 2026.** La synchronisation reste **strictement en lecture
seule vis-à-vis de `KoboReader.sqlite`** : aucun `UPDATE`/`INSERT`/`DELETE`,
`DeviceWritesAllowed=false`, aucun appel à `KoboReplacementWriter` ni
`KoboContentWriter`, aucun remplacement de base.

## 1. État de lecture (opérationnel, sans écriture Kobo)

- `KoboReadingDataImporter` (existant) importe `___PercentRead`, `ReadStatus`,
  `DateLastRead`, `TimeSpentReading`, `LastTimeStartedReading` dans la table
  locale `KoboReadingState`.
- Le modèle `Book` expose des propriétés calculées : `ReadingPercentRead`
  (`-1` = inconnu), `ReadingStatusLabel` (« Non lu — 0 % », « En cours — N % »,
  « Terminé — 100 % »), `ReadingProgressValue` (0..100), `IsReadingStarted`
  (un pourcentage nul avec date/temps/statut est bien « commencé »),
  `ReadingStatusKind` (`unread`/`inprogress`/`finished`).
- `BookQuery` : filtres `BookReadFilter` (Tous / Non lus / En cours / Terminés)
  et tri `BookSort.ReadingStatus` (en cours → terminé → non lus).
- `MainWindow` charge les états au démarrage et après chaque synchronisation
  Kobo (`ApplyReadingStates`), affiche barre + libellé sur les vignettes,
  détails (dernière lecture, temps total) dans l'aperçu, et les ComboBox
  filtre/tri. La liseuse reste la source de référence (politique
  `KoboReadingPolicy` : jamais d'écrasement par une valeur moins fiable).

## 2. Placement physique et envoi de fichiers (opérationnel)

- `KoboPlacement` (pur, testé) : chemin cible
  `KoboLibrary/Author/[Series/]Book/Book.epub` — noms de dossiers en anglais
  (`KoboLibrary`, `Author`, `Series`, `Book`), métadonnées conservées dans leur
  langue d'origine ; nettoyage des caractères interdits Windows/FAT32 ;
  extension conservée (dont `.kepub.epub`) ; catégories :
  `NewToSend`, `AlreadyPresent`, `Reorganize`, `Ambiguous`, `Conflict`,
  `Impossible` ; collisions de noms détectées sans écrasement.
- `KoboFileSyncService` (écriture sur le volume uniquement) : copie des seuls
  « nouveaux » livres, idempotente (même SHA = déjà présent), validation de
  l'EPUB avant copie, copie vers `.part-…` puis `File.Move`, vérification
  SHA-256 de la copie, jamais d'écrasement, jamais de suppression, arrêt propre
  en cas de déconnexion USB.
- `KoboSyncService.BuildSyncPlan` / `SynchronizeBooks` orchestrent et
  journalisent localement (`mode=envoi-fichiers`).
- **Intégration Nickel** : aucun SQL sur `KoboReader.sqlite`. L'application
  copie les fichiers et **Nickel les importe au prochain débranchement/
  rebranchement** (mécanisme normal de scan USB de Kobo), ce qui crée/met à
  jour les entrées `content`/chapitres/ressources sans reconstruction manuelle.

## 3. Ce qui reste volontairement bloqué (limite technique de sécurité)

- **Réorganisation des livres déjà présents** (hors `KoboLibrary/`) : déplacer
  le fichier modifierait son `ContentID` `file:///mnt/onboard/...` et orphelinerait
  progression/signets/annotations/chapitres/ressources de Nickel. Sans écriture
  DB validée, ce déplacement est **listé mais non exécuté**.
- **Correspondances ambiguës** (plusieurs candidats, lien vers une entrée non
  physique, titre proche) : jamais copiées ni déplacées automatiquement ;
  intervention manuelle requise.
- **Écriture directe de `KoboReader.sqlite`** : toujours interdite (incident de
  corruption antérieur non démontré, writer non validé, Nickel invisible depuis
  Windows). Aucune synchronisation réussie n'est annoncée sans vérification
  réelle.
- **Association DB après envoi** : le lien local ↔ `ContentID` ne peut être
  posé qu'après le scan Nickel (nouveau diagnostic) ; en attendant, le livre
  reste « non associé » localement.

## 4. Interface

- Boutons « ⇅ Synchroniser la sélection » et « ⇅ Tout synchroniser », compteur
  de sélection, récapitulatif (nouveaux / déjà présents / à réorganiser /
  ambigus / conflits / impossibles), barre de progression globale, progression
  par livre et résultat final (succès/avertissements/erreurs).
- Le bouton « Exécuter les transferts vers la liseuse (indisponible) » de
  l'onglet « Préparation transferts » reste désactivé avec explication ; le
  bandeau « Synchronisation Kobo en lecture seule — … » reste affiché.

## 5. Tests

`KoboLibrary.Tests/KoboSyncFeatureTests.cs` (9 tests) : libellés d'état de
lecture, filtre/tri, nommage/chemin, catégories du plan (dont collision),
envoi idempotent vérifié, collision sans écrasement, EPUB invalide refusé,
déconnexion USB. Suite complète exécutée en Release (voir
`docs/release-1.0-validation.md`).
