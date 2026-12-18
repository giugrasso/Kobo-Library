# Dossier Samples

Déposez ici des fichiers `.epub` réels pour tester l'application.

- Ce dossier est **ignoré par Git** (seul ce README est suivi) : vos EPUB
  ne seront jamais commités.
- Le projet de tests contient un test de fumée (`SamplesEpubTests`) qui lit
  chaque EPUB du dossier via `EpubService` et journalise les métadonnées
  trouvées (titre, auteurs, série, couverture…).

Pour l'exécuter avec le détail de la sortie :

```powershell
dotnet test --logger "console;verbosity=detailed"
```

S'il n'y a aucun EPUB dans le dossier, le test passe silencieusement.