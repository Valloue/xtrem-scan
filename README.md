# Xtrem Scan

Application Windows pour scanner depuis une imprimante, à la résolution réellement exposée par le pilote. App de la suite Xtrem (C# · WinUI 3 · .NET 8 · x64, non empaquetée).

Le dépôt public [Valloue/xtrem-scan](https://github.com/Valloue/xtrem-scan) contient le code de l’application, ce `README.md`, `CHANGELOG.md` et le script de l’installeur (`Installer/XtremScan.iss`). Il ne contient pas (fichiers gardés sur le poste de développement, ignorés par git) :

- `PROJECT_CONTEXT.md`, `docs/`, `CLAUDE.md`, `.claude/`, `equipe/`, `.vscode/` (suivi du projet et outils)
- `tools/`, `run.bat`, `BUILD-SETUP.bat` (scripts de compilation et de publication)
- `web/` (manifeste `versions.json` et installeurs)
- `tests/`
- `Installer/Output/`, les dossiers de compilation (`bin/`, `obj/`, `artifacts/`) et les `.exe`
- `.env` et tout secret

L’installeur publié est sur https://xtrem.valloue.fr/xtremscan/downloads/ (**0.11.0**).

## Prérequis

- Windows 10/11 x64.
- .NET SDK **9.0.319** ou un SDK 9.0 plus récent, quelle que soit sa bande (9.0.4xx…) : `global.json` le fixe avec `rollForward: latestFeature` ; l’app cible `net8.0-windows10.0.19041.0`.
- Inno Setup 6 pour l’installeur (`BUILD-SETUP.bat`).
- git.

Les paquets NuGet (Windows App SDK, CommunityToolkit.Mvvm, Serilog, Tesseract…) sont restaurés au premier build (liste détaillée : `docs/DEPENDENCIES.md`, sur le poste de développement seulement).

## Compiler et lancer

```bat
dotnet build XtremScan.sln -c Debug -p:Platform=x64
run.bat
```

`run.bat` lance l’exe déjà compilé (`src\XtremScan\bin\x64\Debug\net8.0-windows10.0.19041.0\win-x64\XtremScan.exe`) ; il ne compile pas. Tests locaux, hors `.sln` : `dotnet test tests\XtremScan.Tests`.

## Installeur

```bat
BUILD-SETUP.bat
```

Script du poste de développement (hors du dépôt public, comme `run.bat`). Il contrôle les jetons et les versions, publie en Release x64 auto-contenu, signe, compile le Setup Inno puis met à jour `web/downloads/versions.json` (SHA-256). La mise en ligne passe par une procédure du poste de développement (`/compiler_publier`, hors du dépôt public), jamais à la main.

## Données locales

Tout ce que l’app garde est sous `%LOCALAPPDATA%\Xtrem\XtremScan\` : `settings.json`, `document\` (brouillon PDF), `preview\` (aperçus, vidé au démarrage), `logs\`, `updates\`. Les données d’une version 0.11.x (`%LOCALAPPDATA%\XtremScan\`) sont copiées une fois au premier lancement.

## Documentation

Sur le poste de développement seulement (hors du dépôt public) :

- `PROJECT_CONTEXT.md` : où on en est, prochaine étape.
- `docs/TODO.md` : tâches ouvertes et questions.
- `docs/INDEX.md` : toutes les autres fiches.
