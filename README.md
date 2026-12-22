# KoboLibrary — version 1.0

Application Windows WPF en .NET 10 (LTS). Interface sombre inspirée des bibliothèques de jeux vidéo.

**Synchronisation Kobo : lecture seule pour la base — la copie de nouveaux EPUB est disponible, sans aucune écriture dans `KoboReader.sqlite` ; Nickel intègre les fichiers au prochain scan USB.**

## Installation Windows (version 1.0)

Publication autonome `win-x64` (Windows 10/11 64 bits, aucun runtime .NET à
installer) : copier le dossier `artifacts\publish\KoboLibrary-1.0.0-win-x64`
et lancer `KoboLibrary.exe`. Les données utilisateur (bibliothèque, `library.db`,
couvertures, sauvegardes) restent dans `Documents\KoboLibrary`, jamais dans le
dossier de l'application. Procédure détaillée, reconstruction de la
publication et règles de mise à jour : `docs/installation-windows.md`.

## Prérequis
- Windows 10/11
- SDK .NET 10 ou supérieur (cible `net10.0-windows`)
- Visual Studio 2022 (17.14+) avec la charge de travail « Développement Desktop .NET », ou VS Code

## Lancer
1. Ouvrir `KoboLibrary.sln` dans Visual Studio.
2. Restaurer/charger le projet.
3. Démarrer avec F5.

Ou depuis un terminal à la racine du dépôt :
```powershell
dotnet run --project .\KoboLibrary\KoboLibrary.csproj
dotnet test   # exécute les tests de KoboLibrary.Tests
```

## Clé API Google Books (optionnelle, recommandée)

Google limite fortement l'accès **anonyme** à son API Books : la recherche
peut répondre « 429 Too Many Requests » (quota épuisé), parfois dès la
première requête. Open Library fonctionne sans clé. Pour lever la limite
Google, crée une clé API personnelle gratuite :

1. Ouvre la [Google Cloud Console](https://console.cloud.google.com/) et
   crée (ou sélectionne) un projet.
2. Active l'API « **Books API** » (bibliothèque d'API → Books API → Activer).
3. « APIs & Services » → « Credentials » → « Create credentials » →
   « API key », puis copie la clé.
4. Dans KoboLibrary : « **⚙ Paramètres** » (barre latérale) → colle la clé
   dans « Clé API Google Books » → « Enregistrer ». La clé est stockée dans
   la base SQLite de la bibliothèque (`library.db`, table `Settings`).

Alternative : la variable d'environnement utilisateur
`KOBO_LIBRARY_GOOGLE_BOOKS_API_KEY` est aussi lue ; si une clé est
enregistrée dans l'application, elle prime sur la variable.

La clé n'est envoyée qu'à `googleapis.com` (jamais avec tes fichiers EPUB)
et reste sur ta machine — elle est stockée en clair dans `library.db`, au
même niveau de confidentialité qu'une variable d'environnement Windows.

## Fonctionnalités présentes
- Fenêtre principale sombre : barre latérale de navigation (« Tous les livres »,
  « Récemment ajoutés » qui trie du plus récent au plus ancien, « Favoris » qui
  filtre les ouvrages marqués — migration SQLite v10, « Auteurs »/« Séries »
  qui regroupent la grille), tableau de bord (nombre de livres, auteurs,
  séries, favoris), recherche élargie (titre, auteur, série, ISBN avec ou sans
  tirets, éditeur, langue, notes), tri et ComboBox lisibles sur thème sombre.
  Un ouvrage se marque comme favori via le menu contextuel de sa vignette ou
  la case « Marquer comme favori » de sa fiche.
- Import multiple de fichiers EPUB (copie dans `Documents\KoboLibrary`,
  doublons renommés automatiquement, jamais d'écrasement). Un EPUB dont le
  **contenu** (empreinte SHA-256) est déjà dans la bibliothèque est refusé,
  même sous un autre nom de fichier : message indiquant l'ouvrage concerné.
  Les livres importés avant cette fonction obtiennent leur empreinte au
  premier import suivant (migration SQLite v4, transparente).
- Lecture des métadonnées du fichier OPF : titre, auteurs (multiples,
  dédupliqués), série et numéro de tome (OPF 3 « belongs-to-collection » ou
  métadonnées calibre), langue, éditeur, date, description, identifiant.
- Extraction de la couverture déclarée dans le package (EPUB 2 et 3),
  enregistrée dans `Documents\KoboLibrary\Covers` et affichée dans la grille.
- Persistance SQLite (`library.db` dans le dossier de la bibliothèque) :
  la collection est rechargée au démarrage de l'application.
- Suppression d'un livre (clic droit sur la vignette) : avec confirmation,
  seul l'enregistrement en base est retiré — les fichiers EPUB et couvertures
  restent dans `Documents\KoboLibrary` (aucune perte de données).
- Fiche ouvrage (double-clic sur la vignette ou clic droit → « Ouvrir la
  fiche… ») : consultation et correction des métadonnées (titre, auteur,
  série, tome, ISBN, langue, éditeur, date, description). Les corrections
  sont enregistrées dans la base SQLite ; le fichier EPUB d'origine n'est
  jamais modifié. Extraction de l'ISBN depuis l'OPF quand il est explicitement
  déclaré (`dc:identifier` avec scheme ISBN), sinon saisie manuelle.
- Vue regroupée : la grille se regroupe par auteur ou par série (ComboBox en
  barre d'outils, ou boutons « Tous les livres / Auteurs / Séries » de la
  sidebar). Les livres sans série connue vont dans « Hors série », toujours
  en dernier ; dans une série, les livres suivent l'ordre de lecture
  (numéro de tome, puis titre).
- Recherche de métadonnées en ligne depuis la fiche ouvrage
  (« Rechercher des métadonnées… ») : Google Books et Open Library, API
  officielles. Google Books accepte une clé API personnelle optionnelle,
  saisie dans « ⚙ Paramètres » et stockée dans la base (voir « Clé API
  Google Books » plus haut) ; sans elle, son quota anonyme peut être épuisé
  (429) et Open Library prend le relais. La requête initiale est l'ISBN du
  livre s'il est connu, sinon « titre auteur ». Une requête de 10 ou 13
  chiffres est cherchée par ISBN. Les résultats sélectionnés remplissent les
  champs de la fiche (l'utilisateur valide ensuite avec « Enregistrer ») ;
  les champs non fournis par le fournisseur ne sont jamais effacés. Un
  fournisseur en panne (réseau, quota, délai) ne bloque pas les résultats
  des autres. Seuls titre/auteur/ISBN sont envoyés — jamais le fichier EPUB.
  Chaque résultat affiche un aperçu de la couverture annoncée par le
  fournisseur (téléchargée en arrière-plan ; en cas d'échec, un glyphe de
  repli s'affiche). Quand Google annonce une série (« seriesInfo », rare), le tome est
  renseigné et le nom de la série récupéré dans un second appel API —
  seulement si la fiche n'a pas déjà de série.
- Téléchargement de la couverture du fournisseur (« 🖼 Couverture » dans la
  fenêtre de recherche, activé quand le résultat annoncé une URL de
  couverture) : l'image est enregistrée dans `Documents\KoboLibrary\Covers`
  (doublons renommés automatiquement, jamais d'écrasement ; plafond 10 Mo).
  Elle n'est appliquée à l'ouvrage que si le même résultat est ensuite
  validé par « Appliquer » ; l'ancien fichier de couverture reste sur disque.
- Paramètres de l'application (« ⚙ Paramètres » dans la sidebar) : clé API
  Google Books, enregistrée dans la base SQLite (`library.db`, table
  `Settings`) ; « Effacer » retire la clé.
- Import d'un dossier d'EPUB (« 📁 Importer un dossier… ») : les EPUB du
  dossier (premier niveau) sont copiés dans la bibliothèque — mêmes règles
  (jamais d'écrasement, source préservée, doublons ignorés) — puis le dossier
  est **surveillé** : tout nouvel EPUB qui y apparaît est importé
  automatiquement, sans action de l'utilisateur. Le dossier choisi est
  mémorisé et la surveillance reprend au démarrage ; « Arrêter la
  surveillance » (pied de page) la coupe et l'oublie.
- Indices d'état sur les vignettes : « ✓ Métadonnées importées » (métadonnées
  appliquées depuis un fournisseur — Google Books / Open Library) et
  « 🖼 Vignette importée » (couverture téléchargée depuis un fournisseur).
  L'import brut d'un EPUB — même avec auteur et couverture lus dans le
  fichier — n'allume aucun badge ; les badges ne s'activent qu'à
  l'enregistrement d'un enrichissement fournisseur.
- Sélection multiple : clic, Ctrl+clic (ajouter/retirer), Maj+clic (plage),
  Ctrl+A (tout), Échap ou clic dans le vide (désélectionner). Dès deux
  sélections, une barre d'actions groupées permet de supprimer (avec
  confirmation) ou d'éditer en commun auteur, série, tome, langue, éditeur et
  date de publication (un champ coché et vide efface la valeur).
- Aperçu sur sélection simple (panneau de droite) : couverture en plus grand,
  métadonnées, résumé et **notes personnelles** éditables avec bouton
  « Enregistrer les notes ». Les notes existent aussi dans la fiche ouvrage
  (champ « Notes », migration SQLite v5).
- **État de lecture importé de la Kobo** (table locale `KoboReadingState`,
  actualisée à chaque diagnostic) : barre de progression et libellé sur chaque
  vignette — « Non lu — 0 % », « En cours — N % », « Terminé — 100 % » (une
  progression nulle avec date/temps/statut est affichée « En cours — 0 % ») ;
  date de dernière lecture et temps total de lecture dans l'aperçu ; **filtres
  Non lus / En cours / Terminés** et **tri par état de lecture** dans la barre
  d'outils. La progression reste consultable sans liseuse ; la liseuse reste la
  source de référence (une valeur locale plus récente n'écrase jamais une
  valeur liseuse fiable).
- **Catalogue physique réel et synchronisation des livres (nouveaux ET déjà
  présents)** : le nombre de livres sur la liseuse est
  énuméré depuis le système de fichiers du volume (`.epub`/`.kepub.epub`, hors
  `.kobo`), jamais déduit des lignes SQL. `KoboCatalogReadResult` distingue
  `PhysicalBooks`, `KoboDatabaseBooks`, `MatchedBooks`, `OrphanedEntries`,
  `UnindexedFiles` et `RemoteBooks` ; le rapport de diagnostic (onglet
  « Diagnostic », export `.txt`) compare fichiers physiques, base Kobo et
  reconnaissance Nickel. Les entrées SQL orphelines/distantes ne sont jamais
  comptées comme livres ni utilisées comme candidats bloquants. Boutons
  « ⇅ Synchroniser la sélection » et « ⇅ Tout synchroniser » : les livres
  **déjà présents restent à leur emplacement actuel** (aucune réorganisation,
  aucun déplacement, aucune suppression) ; les **nouveaux** livres sont copiés
  dans `KoboLibrary/Author/[Series/]Book/Book.epub` (idempotent, jamais
  d'écrasement, EPUB validé, taille + SHA-256 vérifiés après `File.Move`).
  Rapprochement sur les seuls fichiers physiques : SHA-256 binaire → « Déjà
  présent », empreinte structurelle complète → « Déjà présent — contenu
  identique », empreinte textuelle/secondaire ou métadonnées fortes (ISBN ou
  titre normalisé + auteur compatible) → « Correspondance probable », plusieurs
  candidats crédibles → « Ambigu », aucun → « Nouveau ». Une copie vérifiée
  est annoncée « Copié sur la liseuse — intégration Nickel non encore
  constatée » ; Nickel importe les nouveaux fichiers à son prochain scan USB.
  **Synchronisation des métadonnées et couvertures (22/12/2026)** : pour tous
  les livres (y compris déjà présents), la synchronisation met à jour les
  métadonnées bibliographiques de la base Kobo via le writer de remplacement
  contrôlé (`KoboReplacementWriter`, sauvegarde vérifiée obligatoire), réécrit
  métadonnées + couverture dans l'EPUB de la liseuse (original sauvegardé) et
  les caches de couverture `.kobo-images` (originaux sauvegardés) ; les
  données de lecture (progression, ReadStatus, annotations) ne sont jamais
  modifiées. Détail : `docs/kobo-synchronisation-metadonnees-couverture.md`,
  `docs/kobo-synchronisation.md` et `docs/kobo-rapport-diagnostic-6-11.md`.
- **Gestion de la liseuse Kobo (lecture seule pour la base)** — bouton « 📱
  Gestion de la liseuse Kobo… » de la sidebar. Un bandeau explicite indique :
  « Synchronisation Kobo en lecture seule pour la base : la copie de nouveaux
  EPUB est disponible ; aucune écriture dans KoboReader.sqlite — Nickel
  intègre les fichiers au prochain scan USB. L'intégration Nickel n'est jamais
  annoncée avant constat après reconnexion. » ; dans l'onglet « Préparation
  transferts », le bouton « Exécuter les transferts vers la liseuse » est
  visible mais désactivé avec explication. La liseuse branchée (lecteur contenant
  `.kobo\KoboReader.sqlite`) est identifiée sans ambiguïté : volume, système de
  fichiers, numéro de série et firmware lus dans `.kobo\version` (affichés
  dans la page, ou « inconnu » si absents — jamais inventés). La page est
  organisée en onglets : **Vue d'ensemble** (diagnostic, import, suggestions
  d'association avec bouton « Associer… » après confirmation — écriture locale
  uniquement), **Catalogue liseuse** (compteur principal = **fichiers
  physiques réels énumérés sur le volume hors `.kobo`**, jamais le nombre de
  lignes SQL ; indexés dans la base Kobo/reconnus Nickel distingués des
  fichiers non indexés « intégration Nickel non encore constatée » ;
  entrées orphelines sans fichier physique et références distantes/sans chemin
  séparées, jamais comptées comme livres physiques ni bloquantes ; contenus
  techniques `ContentType=9/899` exclus ; filtres par source), **Diagnostic**
  (rapport texte comparant fichiers physiques, base Kobo et reconnaissance
  Nickel, export `.txt`), **Comparaison** (associés physiques, liens vers entrées non physiques,
  locaux seuls, présents uniquement sur la liseuse, références seules,
  incertains, suggestions limitées aux livres physiquement présents),
  **Préparation transferts** (plan indicatif en lecture seule : différences de
  métadonnées, livres absents, liens manquants, transferts suspendus si une
  correspondance existe déjà — livre présent ou référence non physique — pour
  éviter les doublons ; aucune écriture ni envoi exécuté),
  **Sauvegardes PC** (liste des sauvegardes, « Vérifier » et « Tester la
  restauration » sur copie temporaire) et **Historique**. Un avertissement
  rappelle que l'absence de sidecars/PID/verrou Windows ne prouve pas que
  Nickel a fermé la base. La liseuse branchée est inspectée **en lecture
  seule** : version du schéma (`DbVersion`), tables/colonnes réellement
  observées (`PRAGMA table_info`), intégrité, mode journal et fichiers
  `-wal`/`-shm`/`-journal`.
  Si le schéma est reconnu, la **progression de lecture, les signets, les
  annotations et les mots du dictionnaire** sont importés dans la
  bibliothèque locale (migration SQLite v7, enrichie en v8) : une progression
  n'est jamais écrasée sans règle de résolution fiable (dates comparées,
  formats observés uniquement ; en cas de doute la valeur stockée est
  conservée et le conflit présenté à l'utilisateur) ; les annotations sont
  indexées par `BookmarkID` de la liseuse, préservées avec `Hidden` et
  `VolumeID`, et ne sont jamais supprimées si un livre est déplacé, renommé
  ou ré-importé. L'identification locale ↔ liseuse s'appuie sur l'identifiant
  Kobo connu (jamais relinké), l'ISBN, puis le nom de fichier (sideloadé,
  `.epub` ou `.kepub.epub`) — titre+auteur et ISBN différents (éditions
  distinctes) ne produisent que des suggestions affichées, jamais appliquées
  automatiquement. Bouton « 💾 Sauvegarde vérifiée » : copie datée de
  `KoboReader.sqlite` (snapshot cohérent géré par
  SQLite) avec `integrity_check`, dans `Documents\KoboLibrary\KoboBackups`.
  Les sauvegardes existantes ne sont jamais écrasées ; la vérification
  (manifeste, nom/taille, SHA-256, intégrité) et le test de restauration
  s'effectuent sur une copie temporaire et ne modifient jamais l'original ni
  ses éventuels sidecars. Les sauvegardes déjà présentes sur ce poste ont été
  contrôlées le 20/12/2026 : deux vérifiées et restaurables sur copie
  (2 329 livres, DbVersion 176), une sans manifeste conservée non vérifiée —
  voir `docs/kobo-verification-sauvegardes.md`.
  Un badge ⟳ Kobo (état, périphérique, dernière synchro) s'affiche sur les
  vignettes synchronisées ; la fiche ouvrage expose la section « KOBO »
  (état, progression, dernière lecture, annotations). **Aucune écriture sur
  la liseuse** : la phase d'écriture est préparée (lot A — métadonnées
  bibliographiques : mécanisme `KoboContentWriter` avec liste blanche de
  colonnes, journal local des écritures et restauration ciblée, migration
  v9 ; sauvegardes durcies avec manifeste SHA-256 et vérification) mais
  n'est appelée que par les tests — `DeviceWritesAllowed` reste `false` et
  toute tentative côté synchro lève `NotSupportedException`. L'activation
  attend la validation du rapport final `docs/kobo-rapport-lot-a.md`
  (préparation : `docs/kobo-rapport-ecriture.md`, analyse des écritures :
  `docs/kobo-analyse-ecritures-content.md`). Le schéma réellement observé a
  été validé sur une Kobo Clara BW (DbVersion 176) : 27 états de lecture
  importés, base de la liseuse vérifiée inchangée (SHA-256).

## Limites connues de la version 1.0
- Les auteurs et séries ne sont pas encore normalisés (texte brut en base),
  et les corrections de la fiche ne sont pas encore réécrites dans une copie
  de l'EPUB (ce sera fait à l'export/transfert).
- Série et tome : Open Library ne les renseigne jamais ; Google Books ne les
  annonce que rarement (« seriesInfo »). La saisie manuelle dans la fiche
  reste la voie normale.
- La détection de doublon à l'import compare le contenu aux ouvrages présents
  dans la base : un fichier EPUB laissé sur disque après suppression de son
  enregistrement peut être ré-importé (un nouveau doublon sera alors créé).
- Kobo : lecture seule pour l'instant. L'import de la progression, des
  signets, des annotations et des mots fonctionne et a été validé sur une
  Kobo Clara BW réelle (base de la liseuse vérifiée inchangée), mais
  **aucune écriture SQL** n'est possible : le mécanisme du lot A (métadonnées
  bibliographiques) est testé sur copies synthétiques **et sur une copie
  réelle de la base** (diagnostic du 19/12/2026 : `KoboRealDatabaseWriteTests`
  réellement joué et réussi, base de la liseuse vérifiée inchangée), bloqué
  en attente de la validation du rapport `docs/kobo-rapport-lot-a.md`.
  **Validation fonctionnelle réelle du 20/12/2026** (rapport
  `docs/kobo-validation-fonctionnelle-reelle.md`) : sur la Clara BW
  `P365692007761` (D:, firmware 4.9.77 build 4.46.23852), 17 livres
  `.kepub.epub` alors présents, 10 références non téléchargées, 2 302 contenus
  techniques exclus. **Diagnostic réel du 21/12/2026** (rapport
  `docs/kobo-rapport-diagnostic-6-11.md`) après suppression des anciens
  livres et copie de 6 nouveaux EPUB : 6 fichiers physiques réels non indexés
  dans `content`, 27 entrées `ContentType=6` dont 17 orphelines et 10 distantes,
  plan sur 17 livres locaux = 6 déjà présents par SHA-256 + 11 nouveaux
  exécutables, 0 ambigu ; `KoboReader.sqlite` inchangé (SHA-256 identique),
  aucun sidecar créé ; bibliothèque locale non modifiée (copies en lecture
  seule). Corrections antérieures conservées : rapprochement transfert (score
  « édition différente » ignoré, titre proche préfixe/inclusion), ComboBox/
  onglets sombres, libellé périphérique lisible, persistance de l'ISBN OPF à
  l'import.
  Le writer de remplacement contrôlé (fichier de travail indépendant puis
  `File.Move(overwrite:true)`) est adapté à FAT32 : l'identité de fichier
  après remplacement est **informative** (elle change au move sur FAT32),
  tandis que taille, SHA-256, intégrité, schéma/DbVersion, colonnes, comptages
  `content`/livres, `Bookmark`/`WordList`, mode journal, absence de
  `-wal`/`-shm`/`-journal` et sauvegarde/manifeste re-vérifiés restent
  bloquants. Il reste **non câblé à l'interface** et n'est exercé que par les
  tests (identités FAT32 simulées, sauvegarde invalidée, sidecar `-journal`,
  refus SHA/absent/tiers). `DeviceWritesAllowed` reste `false`.
  **Première écriture réelle contrôlée (19/12/2026, rapport
  `docs/kobo-rapport-premiere-ecriture-reelle.md`)** : un seul livre, une
  seule colonne (`Title`), sauvegarde vérifiée — l'écriture a réussi côté
  base mais n'a pas persisté après redémarrage et **la base de la liseuse a
  été structurellement corrompue** par le traitement du WAL par le firmware
  ; base restaurée depuis la sauvegarde vérifiée. Conclusion : **l'approche
  d'écriture par WAL externe n'est PAS sûre ; le lot A ne doit PAS être
  activé en l'état.** La phase lecture seule reste validée. La fermeture de
  Nickel ne peut pas être prouvée depuis Windows (absence de sidecars, de PID
  et de verrou = indices seulement). La synchronisation copie uniquement les
  nouveaux EPUB sur le volume (sans écrire `KoboReader.sqlite`, sans toucher
  aux caches de couvertures ni déplacer/supprimer les livres existants) ; la
  « Préparation transferts » reste un plan indicatif en lecture seule.
  Classification du catalogue : l'absence de `file://`
  n'est jamais interprétée comme une preuve de disponibilité cloud ; seule une
  entrée sans chemin avec `IsDownloaded=false` explicite est signalée
  « Contenu distant ou non téléchargé » (sans distinguer cloud/archivé/
  supprimé) ; sur la copie `Samples/kobo/` sans les fichiers du volume, les
  références `file://` apparaissent logiquement comme « Fichier introuvable ».
  Règles, faits observés et ambiguïtés : `docs/kobo-classification-catalogue.md`.
- La surveillance d'un dossier ne couvre que son premier niveau (sous-dossiers
  ignorés) ; tout EPUB qui y apparaît est importé, sans filtrage par nom.

## Validation de la version 1.0

- Publication autonome `win-x64` : `artifacts\publish\KoboLibrary-1.0.0-win-x64`
  (404 fichiers, 142,3 Mo, sans runtime .NET requis sur le PC cible, sans PDB
  ni données personnelles).
- Build Release : 0 erreur, 0 avertissement ; **338/338 tests réussis** ;
  validation réelle lecture seule du 21/12/2026 (6 livres physiques, 0 indexé,
  6 non indexés, 17 orphelines, 10 distantes, plan 6 déjà présents + 11
  nouveaux, base `D:` SHA-256 inchangée) consignée dans
  `docs/kobo-rapport-diagnostic-6-11.md` ; publication autonome `win-x64`
  reconstruite. Détail : `docs/installation-windows.md` et
  `docs/release-1.0-validation.md` (validation historique du 20/12/2026).

## Prochaines étapes
1. ~~Brancher la liseuse et jouer la préparation du lot A~~ — **FAIT le
   19/12/2026** : `kobo-diag --copier` (copie vérifiée de la base réelle
   dans `Samples/kobo/KoboReader.sqlite`, manifeste + `VerifyBackup`),
   `StudyWriteAnalysis` sur la copie (aucune contrainte `NOT NULL`, aucun
   index ni trigger ne couvre les colonnes du lot A) et
   `KoboRealDatabaseWriteTests` réellement joué et réussi ; base de la
   liseuse vérifiée inchangée (SHA-256). Détail : section 7 de
   `docs/kobo-rapport-lot-a.md`.
2. ~~Vérifier les sauvegardes existantes~~ — **FAIT le 20/12/2026** sur
   copies temporaires, originaux intacts : deux sauvegardes vérifiées
   (manifeste, SHA-256, intégrité, restauration testée : 2 329 livres,
   DbVersion 176) et une sauvegarde sans manifeste conservée non vérifiée
   (`docs/kobo-verification-sauvegardes.md`). Ne jamais supprimer ni écraser
   ces sauvegardes.
3. ~~Faire valider le rapport final du lot A par l'utilisateur puis activer
   les lots d'écriture~~ — **BLOQUÉ** : l'expérience d'écriture réelle du
   19/12/2026 (`docs/kobo-rapport-premiere-ecriture-reelle.md`) a montré que
   l'approche par WAL externe corrompt `KoboReader.sqlite` après redémarrage.
   **Le lot A ne doit PAS être activé en l'état** ; la simple validation de
   `docs/kobo-rapport-lot-a.md` ne suffit plus. Une nouvelle approche
   d'écriture (sans WAL externe) doit être conçue, testée sur copie réelle
   puis validée par l'utilisateur. En attendant, `DeviceWritesAllowed` reste
   `false`, le writer reste non câblé à l'UI et la phase lecture seule reste
   la seule activée. Les lots B (couvertures) et C (données de lecture)
   restent interdits.
   Chaque lot : tests sur une copie de la base réelle d'abord, puis
   sauvegarde datée et vérifiée avant toute écriture, transactions avec
   rollback, contrôles d'intégrité avant/après, journal des écritures et
   restauration ciblée, conflits présentés à l'utilisateur. Les écritures
   sur les caches de couvertures et la lecture/écriture de ReadStatus
   restent interdites tant que les observations correspondantes
   (ReadStatus > 0, chaîne de rafraîchissement des couvertures) n'ont pas
   été faites sur la vraie liseuse.
