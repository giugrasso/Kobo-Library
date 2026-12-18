AGENTS.md --- KoboLibrary
Objectif du projet
KoboLibrary est une application Windows de gestion de bibliothèque EPUB,
développée en C# avec WPF.

L'application doit permettre de : - importer des fichiers EPUB en les
copiant dans une bibliothèque locale ; - lire et modifier leurs
métadonnées ; - récupérer des métadonnées et couvertures auprès de
fournisseurs externes ; - organiser les ouvrages par auteur, série
(facultative) et titre ; - transférer les livres vers une Kobo Clara BW
; - synchroniser les informations de série avec la base de données de la
liseuse, de manière prudente et vérifiable.

L'interface doit s'inspirer des bibliothèques de jeux vidéo (notamment
Steam), avec une présentation moderne, sombre, visuelle et facile à
parcourir.
Environnement et contraintes
- Système cible : Windows 10/11.
- Langage : C#.
- Interface : WPF / XAML.
- Framework cible actuel : net8.0-windows.
- SDK installé sur le poste de développement : .NET 10 ; le SDK récent
  peut compiler le projet ciblant .NET 8 si le runtime et les
  composants nécessaires sont disponibles.
- IDE : Visual Studio Code.
- Liseuse cible initiale : Kobo Clara BW.
- Stockage local : fichiers EPUB + base de données SQLite.
- Langue de l'interface : français.
Ne change pas le framework cible sans demande explicite. Ne migre pas
vers WinUI, MAUI, Avalonia ou une application web sans validation
préalable.
Principes de développement
1. Préserver les fichiers originaux. L'importation copie les EPUB
   dans la bibliothèque. Ne modifie pas silencieusement le fichier
   source.
2. Pas de perte de données. Toute opération destructive doit être
   explicitement confirmée et, si elle touche la liseuse, précédée
   d'une sauvegarde.
3. Séparer les responsabilités. Éviter de placer la logique métier,
   l'accès aux fichiers, SQLite et les appels réseau dans les fenêtres
   WPF.
4. Privilégier MVVM. Les vues XAML affichent les données ; les
   ViewModels portent l'état de présentation ; les services exécutent
   les opérations métier.
5. Asynchronisme. Les accès disque importants, appels réseau et
   traitements EPUB ne doivent pas bloquer le thread UI.
6. Gestion d'erreurs explicite. Présenter des messages
   compréhensibles en français et conserver les détails techniques
   utiles au diagnostic.
7. Pas de dépendance à Calibre. KoboLibrary doit fonctionner
   indépendamment de Calibre.
8. Code maintenable. Utiliser des noms explicites, des classes
   ciblées et éviter les abstractions prématurées.
9. Compatibilité EPUB. Ne pas supposer que tous les EPUB ont la
   même structure ou des métadonnées complètes.
10. Confidentialité. Ne transmettre aucun fichier EPUB à un service
    externe. Les recherches externes doivent envoyer uniquement les
    informations nécessaires (titre, auteur, ISBN).
Organisation fonctionnelle visée
- Bibliothèque : grille de couvertures, recherche, tri et filtres.
- Importation : sélection multiple de fichiers EPUB, copie dans la
  bibliothèque et détection des doublons.
- Fiche ouvrage : titre, auteurs, série, numéro de tome, ISBN,
  éditeur, date, langue, description et couverture.
- Auteurs : regroupement des ouvrages par auteur.
- Séries : regroupement facultatif avec ordre des tomes.
- Recherche de métadonnées : fournisseurs indépendants et
  activables séparément.
- Kobo : détection du périphérique, comparaison du contenu,
  transfert et synchronisation.
- Paramètres : emplacement de la bibliothèque, fournisseurs,
  préférences et sauvegardes.
Organisation technique recommandée
Conserver la structure existante lorsqu'elle est déjà en place. Faire
évoluer progressivement vers une organisation de ce type :
KoboLibrary/
├── Models/
├── ViewModels/
├── Views/
├── Services/
│   ├── Epub/
│   ├── Metadata/
│   ├── Covers/
│   └── Kobo/
├── Data/
├── Infrastructure/
├── Resources/
└── App.xaml
Responsabilités attendues :
- EpubService : lire la structure EPUB, le package OPF, les
  métadonnées et la couverture intégrée.
- MetadataService : coordonner les fournisseurs de métadonnées et
  normaliser leurs résultats.
- Fournisseurs individuels : encapsuler chaque API externe ; ne pas
  coder de scraping fragile comme mécanisme principal.
- LibraryService : importer, organiser et retrouver les fichiers de
  la bibliothèque.
- Couche Data : accès SQLite, migrations et dépôts de données.
- KoboService : détecter la Kobo, lire son état et gérer les
  transferts.
- ViewModels : commandes et état des vues, sans accès direct aux API
  ou à SQLite.
Règles EPUB et métadonnées
- Un EPUB est un conteneur ZIP ; son fichier META-INF/container.xml
  indique le package document, généralement un fichier OPF.
- Lire les métadonnées depuis l'OPF en respectant les espaces de noms
  XML et les variantes EPUB.
- Gérer les titres, auteurs multiples, identifiants/ISBN, langues,
  éditeurs, descriptions et métadonnées de série lorsqu'elles
  existent.
- La série et le numéro de tome sont facultatifs.
- Ne pas déduire automatiquement une série à partir du nom de fichier
  sans présenter cette déduction comme une suggestion.
- La couverture doit être extraite en respectant la référence déclarée
  dans le package OPF ; prévoir un état sans couverture.
- Échapper et assainir les noms de dossiers et de fichiers issus des
  métadonnées.
- Éviter les collisions de noms et ne jamais écraser un ouvrage
  existant sans confirmation.
- Conserver les métadonnées corrigées dans SQLite. Lors de l'export ou
  du transfert, proposer de les écrire dans une copie de l'EPUB,
  plutôt que de modifier l'original archivé.
Fournisseurs de métadonnées
- Privilégier les API officielles et documentées (par exemple Google
  Books et Open Library).
- Les accès Amazon, FNAC, Rakuten ou autres doivent être évalués selon
  leurs conditions d'utilisation, leur disponibilité et leurs limites.
- Ne pas contourner les protections anti-robots, authentifications ou
  restrictions d'accès.
- Afficher la source des résultats et permettre à l'utilisateur de
  choisir la bonne édition.
- Ne pas remplacer automatiquement des métadonnées validées par
  l'utilisateur.
Règles spécifiques à la Kobo
La base de données de la liseuse, notamment .kobo/KoboReader.sqlite,
est critique.
- Ne jamais modifier cette base pendant que la liseuse est déconnectée
  de façon incorrecte ou qu'une autre application y accède.
- Avant toute écriture SQLite, créer une sauvegarde datée et vérifier
  qu'elle est exploitable.
- Utiliser des transactions SQLite et annuler la transaction en cas
  d'erreur.
- Ne jamais supprimer ou reconstruire la base de données
  automatiquement.
- Ne pas supposer que les champs ou schémas SQLite sont identiques
  entre toutes les versions du firmware : inspecter le schéma réel.
- Distinguer le transfert du fichier EPUB de l'enregistrement de ses
  métadonnées dans la base Kobo.
- Vérifier l'importation et l'indexation du livre par la liseuse avant
  de synchroniser les informations de série.
- Ne pas promettre la prise en charge d'une opération Kobo tant
  qu'elle n'a pas été testée sur une Clara BW réelle.
- Prévoir un mode diagnostic en lecture seule avant d'activer les
  modifications.
- Respecter les mécanismes d'éjection et de déconnexion USB.
Interface et expérience utilisateur
- Interface en français.
- Thème sombre par défaut, avec possibilité d'ajouter un thème clair.
- Navigation latérale : Tous les livres, Récemment ajoutés, Favoris,
  Auteurs, Séries.
- Présentation visuelle en grille avec couvertures, titre, auteur et
  série.
- Recherche réactive et tri explicite.
- États vides utiles : expliquer comment importer des livres.
- Indiquer clairement les opérations en cours, leur progression et
  leur résultat.
- Les erreurs doivent proposer une action corrective lorsque c'est
  possible.
- Prévoir l'accessibilité clavier et des tailles de texte lisibles.
Qualité et validation
Après chaque modification significative :
1. Exécuter dotnet restore.
2. Exécuter dotnet build.
3. Corriger toutes les erreurs de compilation introduites.
4. Ajouter ou mettre à jour des tests pour la logique métier lorsque
   c'est pertinent.
5. Tester les cas limites : EPUB invalide, métadonnées absentes,
   auteurs multiples, doublons, couverture manquante, chemin
   inaccessible et périphérique déconnecté.
6. Ne pas déclarer une fonctionnalité terminée si elle n'a pas été
   compilée et testée.
Ne pas masquer les avertissements ou désactiver les nullable references
pour faire disparaître artificiellement les problèmes.
Conventions de travail pour les agents
Avant de modifier le code :
- examiner la structure et les fichiers existants ;
- identifier les conventions déjà utilisées ;
- proposer des changements limités et cohérents ;
- préserver les fonctionnalités existantes.
Lors d'une modification :
- fournir les fichiers complets ou un diff clair ;
- ne pas remplacer des fichiers sans nécessité ;
- expliquer les commandes à exécuter dans le terminal VS Code ;
- signaler toute dépendance NuGet ajoutée et sa raison ;
- ne jamais prétendre avoir exécuté une compilation ou un test si cela
  n'a pas été réellement fait.
Priorités actuelles
État du prototype : importation simple des EPUB et première interface
WPF.

Ordre de développement prévu :
1. Lire les métadonnées OPF et extraire les couvertures.
2. Ajouter SQLite et la persistance de la bibliothèque.
3. Créer la fiche ouvrage et l'édition des métadonnées.
4. Organiser les livres par auteur, série et numéro de tome.
5. Ajouter la recherche multi-fournisseurs.
6. Ajouter les fonctions Kobo avec sauvegarde et diagnostic.
7. Ajouter les tests, journaux et mécanismes de récupération.
