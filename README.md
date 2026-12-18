# KoboLibrary — prototype 0.1

Application Windows WPF en .NET 8. Interface sombre inspirée des bibliothèques de jeux vidéo.

## Prérequis
- Windows 10/11
- .NET 8 SDK
- Visual Studio 2022 avec la charge de travail « Développement Desktop .NET »

## Lancer
1. Ouvrir `KoboLibrary.sln` dans Visual Studio.
2. Restaurer/charger le projet.
3. Démarrer avec F5.

Ou depuis un terminal dans le dossier du projet :
```powershell
dotnet run --project .\KoboLibrary\KoboLibrary.csproj
```

## Fonctionnalités présentes
- Première fenêtre avec barre latérale, recherche et tri.
- Import multiple de fichiers EPUB.
- Copie des EPUB dans `Documents\KoboLibrary`.
- Détection des doublons de noms de fichiers et renommage simple.

## Limites de ce prototype
- Les métadonnées EPUB ne sont pas encore lues : le nom de fichier sert provisoirement de titre.
- Les couvertures sont des placeholders.
- La bibliothèque n'est pas encore persistée en base SQLite.
- Aucun accès à la Kobo ni modification de `KoboReader.sqlite` à ce stade.

## Prochaines étapes
1. Lire `META-INF/container.xml`, le fichier OPF et la couverture intégrée de chaque EPUB.
2. Persister les livres dans SQLite.
3. Ajouter un écran de correction des métadonnées et de gestion Auteur/Série/Tome.
4. Ajouter les fournisseurs de métadonnées via des API officielles.
5. Implémenter une synchronisation Kobo avec sauvegarde préalable de la base SQLite.
