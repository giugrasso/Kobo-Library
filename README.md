# KoboLibrary — prototype 0.1

Application Windows WPF en .NET 8. Interface sombre inspirée des bibliothèques de jeux vidéo.

## Prérequis
- Windows 10/11
- SDK .NET 8 ou supérieur (le SDK .NET 10 compile la cible `net8.0-windows`)
- Visual Studio 2022 avec la charge de travail « Développement Desktop .NET », ou VS Code

## Lancer
1. Ouvrir `KoboLibrary.sln` dans Visual Studio.
2. Restaurer/charger le projet.
3. Démarrer avec F5.

Ou depuis un terminal à la racine du dépôt :
```powershell
dotnet run --project .\KoboLibrary\KoboLibrary.csproj
dotnet test   # exécute les tests de KoboLibrary.Tests
```

## Fonctionnalités présentes
- Première fenêtre avec barre latérale, recherche et tri.
- Import multiple de fichiers EPUB (copie dans `Documents\KoboLibrary`,
  doublons renommés automatiquement, jamais d'écrasement).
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

## Limites de ce prototype
- Pas encore de fiche ouvrage ni d'édition des métadonnées ; les auteurs
  et séries ne sont pas encore normalisés (texte brut en base).
- Aucun accès à la Kobo ni modification de `KoboReader.sqlite` à ce stade.

## Prochaines étapes
1. Ajouter un écran de correction des métadonnées et de gestion Auteur/Série/Tome.
2. Ajouter les fournisseurs de métadonnées via des API officielles.
3. Implémenter une synchronisation Kobo avec sauvegarde préalable de la base SQLite.
