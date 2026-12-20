# Synchronisation des nouveaux livres et état de lecture — version finale

**Date : 20 décembre 2026.** La synchronisation reste **strictement en lecture
seule vis-à-vis de `KoboReader.sqlite`** : aucun `UPDATE`/`INSERT`/`DELETE`,
`DeviceWritesAllowed=false`, aucun appel à `KoboReplacementWriter` ni
`KoboContentWriter`, aucun remplacement de base.

## 1. Règles définitives de synchronisation

- **Les livres déjà présents sur la Kobo restent à leur emplacement actuel** :
  aucune réorganisation, aucun déplacement, aucune suppression. La notion
  « à réorganiser » a été retirée du plan et de l'interface.
- **Les nouveaux livres** (aucun candidat fiable) sont copiés dans
  `KoboLibrary/Author/[Series/]Book/Book.epub` sur le volume Kobo.
- **Aucune écriture dans `KoboReader.sqlite`** : Nickel importe les nouveaux
  fichiers lors de son scan USB normal (débranchement/rebranchement).
- Les correspondances ambiguës **ne bloquent plus l'envoi des autres nouveaux
  livres** : seuls les « Nouveaux » sont copiés, les autres catégories restent
  informatives à examiner.

## 2. Empreintes EPUB (`EpubFingerprintService`, lecture seule)

Calculées sans jamais modifier le fichier source (`FileShare.ReadWrite` +
archive ZIP en lecture) :

- **A. Binaire** : SHA-256 du fichier EPUB complet → reconnaît exactement le
  même fichier.
- **B. Structurelle complète** : ouverture ZIP, SHA-256 de chaque ressource
  **décompressée**, chemins normalisés triés (ordinal) → SHA-256 global
  déterministe. Indépendante de l'ordre des entrées ZIP, des dates ZIP et de
  la compression ; inclut **toutes** les ressources, notamment l'OPF, les
  images et les chapitres.
- **B'. Structurelle secondaire** : même calcul en excluant uniquement les
  ressources explicitement variables documentées :
  `META-INF/calibre_bookmarks.txt` et `iTunesMetadata.plist`. L'OPF, les images
  et les chapitres restent toujours inclus (aucune exclusion arbitraire en
  bloc).
- **C. Textuelle** : chapitres XHTML/HTML (`.xhtml`, `.html`, `.htm`) ; texte
  extrait, espaces et fins de ligne normalisés, sérialisation XML ignorée sans
  supprimer le texte ; hash par chapitre + hash global trié. Indice secondaire,
  jamais une preuve absolue.

## 3. Ordre de rapprochement (`KoboPlacement.Build`)

Pour chaque livre local, les empreintes sont comparées aux fichiers réels des
livres physiquement présents sur la liseuse (catalogue classifié + fichiers
sondés) et à la destination cible :

1. **SHA-256 binaire identique** → `AlreadyPresentBinary` — **« Déjà présent »**.
2. **Empreinte structurelle complète identique** → `AlreadyPresentStructural` —
   **« Déjà présent — contenu identique »** (conteneur ZIP différent).
3. **Empreinte structurelle secondaire identique** → `ProbableMatch` —
   **« Correspondance probable »** (correspondance forte à examiner selon les
   exclusions documentées).
4. **Empreinte textuelle identique** → `ProbableMatch` — **« Correspondance
   probable »** (non certaine).
5. **Métadonnées / lien Kobo** (ContentID connu, ISBN, nom de fichier,
   titre+auteur, titre proche) : critères complémentaires uniquement →
   **`Ambiguous`** si aucun contenu ne concorde ; jamais de fusion automatique
   sur un titre identique.

Le contenu identique a toujours priorité sur les différences de titre,
d'auteur ou de nom de fichier. Plusieurs candidats au même niveau → **Ambigu**
(conflit de correspondance). Aucun candidat → **Nouveau**. Destination déjà
occupée par un contenu différent ou collision de noms entre livres locaux →
**Conflit** (jamais d'écrasement). Volume inaccessible ou EPUB local
invalide/illisible → **Impossible**.

L'idempotence est assurée même avant le scan Nickel : si le fichier cible
existe déjà avec le même binaire ou le même contenu structurel, le livre est
classé « Déjà présent » / « contenu identique » et n'est pas recopié.

## 4. Envoi de fichiers (`KoboFileSyncService`)

- Copie uniquement les entrées `NewToSend` exécutables.
- Validation EPUB avant copie, copie `.part-…` puis `File.Move(overwrite:false)`,
  vérification SHA-256 de la copie, nettoyage du temporaire en cas d'échec.
- Jamais d'écrasement, jamais de suppression, arrêt propre sur déconnexion USB.
- Journalisation locale `envoi-fichiers` dans l'historique.

## 5. Interface

- Récapitulatif : **Nouveaux livres / Déjà présents / Contenus identiques /
  Correspondances probables / Ambigus / Conflits / Impossibles**.
- Boutons « ⇅ Synchroniser la sélection » et « ⇅ Tout synchroniser » reliés :
  récapitulatif + confirmation explicite, barre de progression globale,
  progression détaillée par livre, résultat final.
- La synchronisation s'exécute dès qu'il existe des nouveaux livres non
  ambigus, sans exiger la résolution des autres catégories.
- Bandeau lecture seule et bouton « Exécuter les transferts vers la liseuse
  (indisponible) » conservés ; l'onglet « Préparation transferts » reste
  indicatif.

## 6. État de lecture (inchangé, conservé de `857adba`)

Affichage « Non lu — 0 % », « En cours — N % », « Terminé — 100 % » (une
progression nulle avec date/temps/statut est « En cours — 0 % »), barre de
progression, filtres Non lus/En cours/Terminés, tri par état, date de dernière
lecture et temps total dans l'aperçu. Source = `KoboReadingState` importé de la
liseuse (référence), aucune valeur inventée.

## 7. Tests

- `EpubFingerprintTests` (8) : binaire identique/déterminisme, compression ZIP
  différente, dates ZIP différentes, OPF différent, chapitres différents,
  couvertures différentes, ressource variable documentée, normalisation
  textuelle.
- `KoboSyncFeatureTests` : libellés/filtre/tri état de lecture, nommage/chemin,
  reconnaissance par empreintes (binaire, structurelle, textuelle, multiple,
  métadonnées), collision de noms et de destination, synchronisation partielle
  malgré des ambigus, idempotence, EPUB invalide, déconnexion USB.

## 8. Limites restantes

- Les livres déjà présents ne sont **jamais déplacés** (règle définitive) ;
  leur emplacement actuel est conservé.
- L'intégration au catalogue Nickel (création/mise à jour des lignes
  `content`/chapitres/ressources) reste assurée par le scan USB de Nickel ;
  l'application n'écrit pas `KoboReader.sqlite`.
- Une correspondance textuelle ou secondaire n'est jamais traitée comme une
  certitude : elle reste « Correspondance probable » et n'est pas copiée.
- Le lien local ↔ `ContentID` d'un nouveau livre n'est posable qu'après le scan
  Nickel (diagnostic suivant).
