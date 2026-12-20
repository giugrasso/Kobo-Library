# Synchronisation des nouveaux livres, catalogue physique et état de lecture

**Mise à jour : 21 décembre 2026** (mission corrective 6/11). La
synchronisation reste **strictement en lecture seule vis-à-vis de
`KoboReader.sqlite`** : aucun `UPDATE`/`INSERT`/`DELETE`, `DeviceWritesAllowed=false`,
aucun appel à `KoboReplacementWriter` ni `KoboContentWriter`, aucun
remplacement de base. Seuls les **nouveaux fichiers** sont copiés sur le
volume ; Nickel les intègre lors de son scan USB.

## 1. Catalogue physique réel (source unique du comptage)

`KoboCatalogService.ReadCatalog` énumère le **système de fichiers** du volume
Kobo (hors dossier système `.kobo`, `System Volume Information`,
`$RECYCLE.BIN`) pour tous les `.epub`, `.kepub.epub` et `.kepub` réellement
présents. Pour chacun : chemin complet, chemin relatif, nom, extension,
taille, SHA-256 binaire, empreintes EPUB (binaire, structurelle complète,
structurelle secondaire, textuelle) et lisibilité.

`KoboCatalogReadResult` sépare :

- `PhysicalBooks` : fichiers réellement présents sur le volume — **seule
  source de `PhysicalCount` / `PresentCount`** ;
- `KoboDatabaseBooks` (`Books`) : entrées `ContentType=6` de la base ;
- `MatchedBooks` : correspondances entrée de base ↔ fichier physique
  (indexées / reconnues par Nickel) ;
- `OrphanedEntries` : entrées `file://` sans fichier physique correspondant
  (références obsolètes) ;
- `UnindexedFiles` : fichiers physiques sans entrée correspondante dans la
  base (intégration Nickel non encore constatée) ;
- `RemoteBooks` : références sans chemin fichier (UUID distantes / non
  téléchargées) ;
- `Technical` : contenus `ContentType=9`/`899`/inconnus, exclus.

Aucun fichier physique n'est compté deux fois, même si plusieurs lignes SQL
pointent vers le même fichier (signalé « doublon de base » dans le rapport de
diagnostic, sans double comptage). Les entrées SQL orphelines ou distantes ne
sont **jamais** comptées comme livres physiques.

`KoboCatalogDiagnostic.BuildReport` produit un rapport texte lecture seule
comparant les trois sources (fichiers physiques, base Kobo, reconnaissance
Nickel) livre par livre ; il est affiché dans l'onglet **Diagnostic** de
`KoboSyncWindow` et peut être enregistré en `.txt` sur le PC.

## 2. Empreintes EPUB (`EpubFingerprintService`, lecture seule)

Calculées sans jamais modifier le fichier source (`FileShare.ReadWrite` +
archive ZIP en lecture) :

- **A. Binaire** : SHA-256 du fichier EPUB complet → reconnaît exactement le
  même fichier.
- **B. Structurelle complète** : ouverture ZIP, SHA-256 de chaque ressource
  **décompressée**, chemins normalisés triés (ordinal) → SHA-256 global
  déterministe. Indépendante de l'ordre des entrées ZIP, des dates ZIP et de
  la compression ; inclut **toutes** les ressources (OPF, images, chapitres).
- **B'. Structurelle secondaire** : même calcul en excluant uniquement les
  ressources explicitement variables documentées :
  `META-INF/calibre_bookmarks.txt` et `iTunesMetadata.plist`.
- **C. Textuelle** : chapitres XHTML/HTML (`.xhtml`, `.html`, `.htm`), texte
  extrait normalisé (espaces, fins de ligne, sérialisation XML) ; indice
  secondaire, jamais une preuve absolue.

## 3. Ordre de rapprochement (`KoboPlacement.Build`)

Le rapprochement porte **uniquement sur les fichiers physiques réels** du
volume et sur la destination cible. Les entrées SQL orphelines ou distantes ne
sont jamais des candidats.

1. **Destination déjà occupée** : même binaire → `AlreadyPresentBinary` ;
   même structure complète → `AlreadyPresentStructural` ; contenu différent →
   `Conflict` (jamais d'écrasement).
2. **SHA-256 binaire identique** à un fichier physique → `AlreadyPresentBinary`
   (« Déjà présent »).
3. **Empreinte structurelle complète identique** → `AlreadyPresentStructural`
   (« Déjà présent — contenu identique »).
4. **Empreinte textuelle identique** → `ProbableMatch` (« Correspondance
   probable »).
5. **Empreinte structurelle secondaire identique** → `ProbableMatch`.
6. **Métadonnées fortes sur les seuls fichiers physiques indexés** :
   - identifiant Kobo connu relié à un fichier physique présent → 85 ;
   - ISBN identique + auteur compatible → 80 ;
   - titre normalisé identique + auteur compatible → 70 ;
   - titre proche (préfixe/inclusion au mot près) + auteur compatible → 60 ;
   - deux ISBN renseignés et différents → jamais une correspondance
     (« édition différente »).
   Un meilleur candidat unique → `ProbableMatch` (jamais assimilé à une
   présence physique, jamais copié). Plusieurs candidats crédibles de même
   niveau → `Ambiguous`.
7. **Aucun candidat** → `NewToSend` (« Nouveau », seul état copié).

Les correspondances probables ou ambiguës **ne bloquent jamais l'envoi des
autres nouveaux livres**. Un livre local sans correspondance physique reste
« Nouveau » même si une entrée SQL orpheline ou distante porte ses métadonnées
ou son ancien `kobo_content_id`. Collision de noms entre livres locaux,
destination occupée par un contenu différent → `Conflict` ; volume
inaccessible ou EPUB local invalide → `Impossible`.

## 4. Envoi de fichiers et cycle de synchronisation

`KoboFileSyncService.Synchronize` copie uniquement les entrées `NewToSend`
exécutables :

1. validation EPUB avant envoi ;
2. copie dans `<cible>.part-<guid>` ;
3. vérification **taille + SHA-256** du fichier temporaire ;
4. `File.Move(temp, destination, overwrite:false)` (jamais d'écrasement) ;
5. **relecture indépendante du fichier final** : présence, taille et SHA-256
   doivent correspondre à la source, sinon la copie est annulée/supprimée et
   signalée en échec ;
6. résultat explicite : **« Copié sur la liseuse — intégration Nickel non
   encore constatée »** (jamais « intégré Nickel »), avec SHA-256 et taille ;
7. journal local `envoi-fichiers` dans l'historique (résumé + détail par
   fichier copié/échoué, mention explicite « intégration Nickel non encore
   constatée »).

États distingués :

| État | Où il est constaté |
|---|---|
| **Copié sur la liseuse** | résultat de copie vérifié (taille + SHA-256) |
| **Intégration Nickel non encore constatée** | fichier dans `UnindexedFiles` après relecture indépendante |
| **Reconnu par Nickel / indexé dans la base Kobo** | `MatchedBooks` (entrée `ContentType=6` ↔ fichier physique présent) |
| **Présent dans le catalogue KoboLibrary** | `PhysicalBooks` (fichier réel énuméré sur le volume) |
| **Échec de copie** | `KoboFileSyncItemResult.Success=false`, `OutcomeLabel="Échec de copie"` |

Après une copie, `KoboSyncWindow` relance une lecture seule indépendante : les
fichiers copiés y apparaissent présents physiquement et non indexés. Après
déconnexion/rebranchement et nouveau « Diagnostic + import », un fichier
indexé par Nickel passe dans `MatchedBooks` ; le nombre de livres physiques
reste égal au nombre de fichiers réels du volume. Arrêt propre sur
déconnexion USB, jamais de suppression d'un livre existant.

## 5. Interface (`KoboSyncWindow`)

- Synthèse permanente : livres locaux, livres physiquement présents sur la
  Kobo, indexés base/Nickel, non indexés (intégration Nickel non encore
  constatée), nouveaux à envoyer, déjà présents (binaires / contenu
  identique), probablement identiques, conflits, ambigus, impossibles ;
- onglet **Catalogue liseuse** : compteur principal = fichiers physiques
  réels ; filtres « Fichiers physiques (tous) », « Indexés dans la base Kobo
  (reconnus Nickel) », « Fichiers non indexés (intégration Nickel non
  constatée) », « Entrées sans fichier physique (orphelines) », « Références
  distantes / sans fichier local », « Contenus techniques (exclus) » ;
- onglet **Diagnostic** : rapport texte complet + bouton « Enregistrer le
  rapport… » ;
- boutons « ⇅ Synchroniser la sélection » et « ⇅ Tout synchroniser » :
  récapitulatif, confirmation, progression, résultat détaillé ; seuls les
  nouveaux livres sont copiés ; aucune résolution manuelle n'est imposée pour
  les références obsolètes/distantes ;
- bandeau mis à jour : synchronisation **lecture seule pour la base**, copie
  de nouveaux EPUB disponible, aucune écriture dans `KoboReader.sqlite`,
  intégration Nickel jamais annoncée avant constat après reconnexion ;
- onglet « Préparation transferts » conservé à titre indicatif (ancien plan
  issu de la base, aucune écriture) ; bouton d'exécution toujours désactivé.

## 6. État de lecture (conservé de `857adba`)

Affichage « Non lu — 0 % », « En cours — N % », « Terminé — 100 % » (une
progression nulle avec date/temps/statut est « En cours — 0 % »), barre de
progression, filtres Non lus/En cours/Terminés, tri par état, date de dernière
lecture et temps total dans l'aperçu. Source = `KoboReadingState` importé de
la liseuse (référence), aucune valeur inventée.

## 7. Validation réelle et tests

- Données réelles du 21/12/2026 (détail : `docs/kobo-rapport-diagnostic-6-11.md`) :
  6 fichiers physiques réels sur `D:`, 27 entrées `ContentType=6` (17
  orphelines + 10 distantes), 0 match, 6 non indexés, 2 302 contenus
  techniques exclus ; plan sur les 17 livres locaux : **6 déjà présents
  (binaires) + 11 nouveaux exécutables, 0 ambigu, 0 conflit** ; SHA-256 de
  `D:\.kobo\KoboReader.sqlite` inchangé, aucun sidecar créé.
- `KoboPhysicalCatalogTests` (5) : scénario 6 physiques/11 entrées SQL,
  doublons de base vers un même fichier, cycle copie vérifiée ↔ reconnaissance
  Nickel, relecture après reconnexion sans doublon, métadonnées fortes
  probables/ambiguës non bloquantes.
- `EpubFingerprintTests` (8), `KoboSyncFeatureTests` (adaptés),
  `KoboCatalogClassificationTests`, `KoboCatalogTests`.
- **Suite complète : 338 tests réussis / 338** (0 échec, 0 ignoré).

## 8. Limites restantes

- Nickel reste seul à créer les lignes `content`/chapitres/ressources lors de
  son scan USB ; l'application n'écrit jamais `KoboReader.sqlite`.
- Les livres déjà présents ne sont **jamais déplacés** ni supprimés ; une
  réorganisation n'est pas effectuée.
- Une correspondance textuelle, secondaire ou métadonnées reste « probable »
  ou « ambiguë » : jamais assimilée à une présence physique, jamais copiée.
- `DeviceWritesAllowed=false` : les écritures bibliographiques, couvertures et
  données de lecture dans la base Kobo restent désactivées.
