# Installation et démarrage — KoboLibrary 1.0 (Windows 10/11 x64)

## 1. Publication autonome

La version 1.0 est publiée en **dossier autonome `win-x64`**
(`SelfContained=true`, sans fichier unique afin de rester compatible avec WPF
et la bibliothèque native SQLite `e_sqlite3.dll` sans extraction).

Dossier généré par la publication de référence :

```
artifacts\publish\KoboLibrary-1.0.0-win-x64\
```

Il contient notamment `KoboLibrary.exe` et ses dépendances runtime .NET 10 /
WPF / SQLite. **Le runtime .NET n'a pas besoin d'être installé sur le PC
cible.**

Pour distribuer : copier l'intégralité du dossier
`KoboLibrary-1.0.0-win-x64` sur le PC cible (par exemple dans
`C:\Program Files\KoboLibrary\` ou un dossier personnel) puis lancer :

```
KoboLibrary.exe
```

Ne pas déplacer un seul fichier hors du dossier : l'exécutable a besoin des
DLL et dossiers qui l'accompagnent. Aucune installation, aucun service, aucune
écriture dans le dossier de l'application n'est nécessaire.

### Reconstruction de la publication

Prérequis sur le poste de build : SDK .NET 10 (`net10.0-windows`).

```powershell
dotnet clean KoboLibrary.sln
dotnet build KoboLibrary.sln -c Release
dotnet test KoboLibrary.Tests.csproj -c Release
dotnet publish KoboLibrary\KoboLibrary.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishProfile=win-x64 -o artifacts\publish\KoboLibrary-1.0.0-win-x64
```

(Le profil `KoboLibrary\Properties\PublishProfiles\win-x64.pubxml` fixe
`Configuration=Release`, `RuntimeIdentifier=win-x64`, `SelfContained=true`,
`PublishSingleFile=false`, sans symboles de débogage.)

La publication ne contient ni `Samples/`, ni base Kobo réelle, ni sauvegarde
personnelle, ni fichier de test temporaire : uniquement l'application et ses
dépendances.

## 2. Données utilisateur

Les données ne dépendent **jamais** du dossier d'installation. Elles sont
stockées dans le dossier Documents de l'utilisateur (géré par Windows, y
compris s'il est redirigé vers OneDrive) :

```
%USERPROFILE%\Documents\KoboLibrary\
├── library.db        (base SQLite locale : livres, notes, favoris, Kobo, historique)
├── Covers\           (couvertures extraites ou téléchargées)
├── KoboBackups\      (sauvegardes Kobo vérifiées + manifestes — jamais dans l'application)
├── *.epub            (copies gérées des livres importés)
└── ...
```

- **Premier démarrage** : les dossiers `KoboLibrary` et `Covers` et la base
  `library.db` sont créés automatiquement (migrations versionnées v1 → v10,
  transactionnelles).
- **Redémarrage / mise à jour** : remplacer uniquement les fichiers du dossier
  de publication ; `Documents\KoboLibrary` est conservé et rechargé tel quel.
  Aucune réinitialisation automatique n'est effectuée. Les migrations
  incrémentales préservent les ouvrages, notes, favoris, liens Kobo et
  l'historique.
- **Sauvegardes Kobo** : ne jamais supprimer ni écraser les sauvegardes
  existantes ; l'application crée toujours un nom daté unique.
- Il est recommandé de sauvegarder `Documents\KoboLibrary` avant toute mise à
  jour majeure ou manipulation manuelle de `library.db`.

## 3. Utilisation sans / avec la liseuse

- **Sans Kobo** : l'application démarre et la bibliothèque locale est
  entièrement utilisable (import, métadonnées, couvertures, recherche, tri,
  favoris, séries, édition, notes).
- **Avec une Kobo compatible** (lecteur amovible contenant
  `.kobo\KoboReader.sqlite`, ex. Kobo Clara BW) : l'application identifie le
  volume par son libellé, son système de fichiers, son numéro de série et son
  firmware (`.kobo\version`), puis propose la page « Gestion de la liseuse
  Kobo » en **lecture seule pour la base** : diagnostic du schéma, catalogue
  physique réel (fichiers énumérés sur le volume, hors `.kobo`), rapport de
  diagnostic, progression/annotations/mots, comparaison, copie des nouveaux
  EPUB (sans écriture dans `KoboReader.sqlite`), préparation des transferts,
  vérification/test de restauration des sauvegardes PC et historique.
- **Retrait de la liseuse** : les opérations en cours s'interrompent avec un
  message compréhensible ; l'application reste utilisable.

## 4. Sécurité — synchronisation en lecture seule pour la base

L'interface affiche explicitement :

> **Synchronisation Kobo en lecture seule pour la base : la copie de nouveaux
> EPUB est disponible ; aucune écriture dans KoboReader.sqlite — Nickel
> intègre les fichiers au prochain scan USB. L'intégration Nickel n'est jamais
> annoncée avant constat après reconnexion.**

- `DeviceWritesAllowed` reste `false` ; aucun writer (`KoboReplacementWriter`,
  `KoboContentWriter`) n'est appelé ni câblé dans l'interface.
- Les nouveaux EPUB sont copiés dans `KoboLibrary/...` sur le volume (EPUB
  validé, taille + SHA-256 vérifiés après `File.Move`), sans jamais écraser,
  déplacer ni supprimer un livre existant. Une copie vérifiée est annoncée
  « Copié sur la liseuse — intégration Nickel non encore constatée ».
- Le bouton « Exécuter les transferts vers la liseuse » est visible dans
  l'onglet « Préparation transferts » mais **désactivé** avec explication.
- Aucune modification de `KoboReader.sqlite`, aucun remplacement de base,
  aucune suppression de sauvegarde.
- L'absence de sidecars/PID/verrou Windows ne prouve pas que le firmware
  Nickel a fermé la base ; cet avertissement est affiché dans l'application.
