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
  officielles sans clé. La requête initiale est l'ISBN du livre s'il est
  connu, sinon « titre auteur ». Une requête de 10 ou 13 chiffres est
  cherchée par ISBN. Les résultats sélectionnés remplissent les champs de
  la fiche (l'utilisateur valide ensuite avec « Enregistrer ») ; les champs
  non fournis par le fournisseur ne sont jamais effacés. Un fournisseur en
  panne (réseau, quota, délai) ne bloque pas les résultats des autres.
  Seuls titre/auteur/ISBN sont envoyés — jamais le fichier EPUB.

## Limites de ce prototype
- Les auteurs et séries ne sont pas encore normalisés (texte brut en base),
  et les corrections de la fiche ne sont pas encore réécrites dans une copie
  de l'EPUB (ce sera fait à l'export/transfert).
- Les fournisseurs de métadonnées ne renvoient pas la série ni le tome, et
  la couverture fournisseur n'est pas encore téléchargée dans la
  bibliothèque (la couverture locale reste affichée).
- Aucun accès à la Kobo ni modification de `KoboReader.sqlite` à ce stade.

## Prochaines étapes
1. Télécharger la couverture choisie depuis le fournisseur de métadonnées.
2. Implémenter une synchronisation Kobo avec sauvegarde préalable de la base SQLite.
