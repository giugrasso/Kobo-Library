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
- Lecture des métadonnées du fichier OPF : titre, auteurs (multiples),
  série et numéro de tome (OPF 3 « belongs-to-collection » ou métadonnées
  calibre), langue, éditeur, date, description, identifiant.
- Extraction de la couverture déclarée dans le package (EPUB 2 et 3),
  enregistrée dans `Documents\KoboLibrary\Covers` et affichée dans la grille.

## Limites de ce prototype
- La bibliothèque n'est pas encore persistée en base SQLite : la liste des
  livres est reconstruite à chaque import (pas de rechargement au démarrage).
- Pas encore de fiche ouvrage ni d'édition des métadonnées.
- Aucun accès à la Kobo ni modification de `KoboReader.sqlite` à ce stade.

## Prochaines étapes
1. Persister les livres dans SQLite.
2. Ajouter un écran de correction des métadonnées et de gestion Auteur/Série/Tome.
3. Ajouter les fournisseurs de métadonnées via des API officielles.
4. Implémenter une synchronisation Kobo avec sauvegarde préalable de la base SQLite.
