# Coop locale pour No Rest for the Wicked : documentation

Deux joueurs dans le même monde, sur un seul PC, en écran partagé et hors ligne, avec deux manettes.

Cette documentation couvre l'installation, l'utilisation, les réglages et le dépannage. Le fonctionnement interne est décrit dans [DAT.md](DAT.md). English version: [../en/DOCUMENTATION.md](../en/DOCUMENTATION.md).

Les messages des scripts et les journaux du mod sont en anglais.

## 1. Ce que fait le projet

| Fonction | État |
|---|---|
| Coop à 2 joueurs dans le même monde, hors ligne | testée en jeu |
| Une manette par joueur, utilisables en même temps | testée en jeu |
| Progression conservée pour les deux joueurs | testée en jeu |
| Tir allié activable ou non | testé en jeu |
| Délai d'entrée du joueur 2 réglable | compilé, pas encore testé en jeu |
| Réglages de son séparés par joueur | compilé, pas encore testé en jeu |
| Quitter directement depuis la partie sans blocage | compilé, pas encore testé en jeu |
| Inviter le joueur 2 dans la maison du joueur 1 | testé en jeu |
| 3 ou 4 joueurs | prévu par le code, jamais testé |

Le projet ne contourne pas Steam : il faut posséder le jeu, et Steam doit être lancé. Il ne sert pas en ligne.

## 2. Prérequis

- Windows 10 ou 11.
- No Rest for the Wicked acheté et installé avec Steam, en version **buildid 22928553**. Avec une autre version, l'installation s'arrête sans rien modifier.
- [Nucleus Co-op](https://nucleus-coop.github.io/), extrait dans un dossier fixe, par exemple `C:\Games\NucleusCoop`.
- Deux manettes XInput (type Xbox).
- Environ 10 Go de mémoire vive par copie du jeu.
- Internet, pour l'installation et la première recompilation seulement.

## 3. Installation

1. Extraire le dossier à un endroit fixe, par exemple `C:\nrftw-local`, hors du dossier du jeu. S'il est déplacé ensuite, relancer `Install.cmd`.
2. Double-cliquer sur `Install.cmd`. Il trouve le jeu et Nucleus, ou demande où ils sont, puis télécharge BepInEx (chargeur de mods) et contrôle son empreinte.
3. Lancer le jeu **une fois, seul, par Steam**. Ce premier démarrage dure plusieurs minutes. Attendre le menu principal, puis quitter.
4. Double-cliquer sur `Create-characters.cmd`. Dans chaque fenêtre, créer un personnage et finir ou passer le prologue. Avec le joueur 1, entrer aussi une fois dans un royaume.
5. Quitter les deux jeux, puis fermer Nucleus.

## 4. Jouer

1. Double-cliquer sur `Play-coop.cmd`.
2. Dans Nucleus, choisir l'écran partagé, glisser une manette sur chaque zone, puis cliquer sur Play.
3. Attendre : les personnages se chargent seuls, puis le joueur 2 rejoint le monde du joueur 1. Garder la fenêtre noire ouverte.
4. Pour finir, quitter chaque jeu par le menu principal, le joueur 2 en premier, puis fermer Nucleus.

Le personnage utilisé est le dernier joué de chaque côté. Le monde est toujours celui du joueur 1 : le dernier royaume qu'il a choisi dans le menu du jeu.

À la fin, la fenêtre noire remet la configuration en état, copie les journaux et affiche `RESULT=OK`, ou `RESULT=FAILED` avec la première cause.

## 5. Réglages

### En haut de `Play-coop.cmd` (clic droit, Modifier)

| Réglage | Valeurs | Défaut | Effet |
|---|---|---|---|
| `FRIENDLY_FIRE` (tir allié) | `yes`, `no` | `no` | Les joueurs peuvent se blesser ou non |
| `PLAYER2_DELAY` (délai du joueur 2) | 0 à 600 | 45 | Secondes d'attente du joueur 2 au menu. Même à 0, il attend que le joueur 1 soit en jeu |

Ne pas modifier ce fichier pendant une session.

### Dans le jeu

- Activer le son en arrière-plan dans les deux fenêtres, sinon seule la fenêtre active a du son.
- Désactiver les tutoriels : leurs fenêtres bloquent les commandes.

### Configuration avancée du plugin

Le plugin lit `<jeu>\BepInEx\config\nrftw.local.cfg`, et `nrftw.local.instN.cfg` pour la fenêtre N. Le lanceur réécrit ces derniers à chaque session, puis les remet en état. Les modifier à la main est donc rarement utile.

| Section | Clé | Défaut | Rôle |
|---|---|---|---|
| General | `Mode` | `Off` | `Off` : le plugin ne change rien. `Log` : il journalise, et les fonctions hors ligne sont permises. `Local` : il force en plus le solo |
| General | `SilenceNetwork` | `true` | Hors ligne, coupe le trafic réseau résiduel du jeu |
| General | `SilenceCrashReports` | `true` | Hors ligne, n'envoie pas les rapports d'erreur |
| Instance | `DataStoreBase` | vide | Dossier absolu qui contient `inst1`, `inst2` |
| Instance | `IndependentInput` | `true` | La manette répond même si la fenêtre n'est pas active |
| Instance | `GamepadSlot` | `-1` | Emplacement de la manette (0 à 3). `-1` : numéro de la fenêtre moins 1. `-2` : pas de manette |
| Coop | `LocalCoop` | `false` | Active la coop locale |
| Coop | `LocalCoopHost` | `false` | Cette fenêtre héberge le relais |
| Coop | `LocalCoopPort` | `47015` | Port du relais |
| Coop | `LocalCoopFriendlyFire` | `true` | Tir allié. Doit être identique dans toutes les fenêtres |
| Coop | `LocalCoopAllowLan` | `false` | Accepte les adresses privées du réseau local. Jamais essayé entre deux PC |

## 6. Sauvegardes

- Les personnages et royaumes de coop sont dans `%USERPROFILE%\AppData\LocalLow\Moon Studios\NoRestForTheWicked\NrftwLocal-Instances\inst1` et `inst2`.
- Ils sont séparés de la progression habituelle, en ligne ou non.
- Avant chaque session, `Saves\` et `DataStore\` (la progression habituelle) sont copiés dans `backups\`.
- **Les sauvegardes de coop ne sont pas copiées automatiquement.** Pour les protéger, copier le dossier `NrftwLocal-Instances`, jeu fermé.

## 7. Recompiler le mod

`mod\NrftwLocal\bin\Release\NrftwLocal.dll` est le seul binaire créé par ce projet. Son code source complet est dans `mod\NrftwLocal`. Les autres fichiers sont des scripts lisibles.

1. Faire d'abord les étapes 1 à 3 de l'installation : la compilation utilise des fichiers que BepInEx génère au premier lancement du jeu.
2. Fermer le jeu, puis double-cliquer sur `Rebuild.cmd`.
3. S'il manque, accepter le téléchargement du compilateur de Microsoft (SDK .NET 8.0.428, environ 280 Mo). Il reste dans `tools\bin`, rien n'est installé dans Windows.

Le script compile, compare le résultat à la DLL livrée, garde celle-ci dans `mod\NrftwLocal\shipped`, puis installe la nouvelle. Si la compilation échoue, le mod installé ne change pas.

Les mêmes sources et les mêmes fichiers de BepInEx donnent une DLL identique à l'octet près. Sur un autre PC, une différence reste possible, car BepInEx y génère ses propres fichiers de référence.

En ligne de commande : `tools\recompile.ps1 -NoInstall` compile sans installer, et `-AcceptDownload` évite la question.

### Commande de compilation

`Rebuild.cmd` lance cette commande pour vous. Pour la lancer soi-même, installer le SDK .NET 8.0.428 ou plus récent (série 8.0), faire l'étape 1 ci-dessus, puis ouvrir PowerShell dans le dossier du projet. Remplacer `GameDir` par le dossier du jeu :

```powershell
dotnet build mod\NrftwLocal -c Release -p:GameDir="C:\Program Files (x86)\Steam\steamapps\common\NoRestForTheWicked"
```

Le résultat est `mod\NrftwLocal\bin\Release\NrftwLocal.dll`. Cette commande compile seulement : `tools\deploy-mod.ps1` installe ensuite le mod dans le jeu.

### Contrôler la DLL

`NrftwLocal.dll.sha256`, à côté de la DLL, contient l'empreinte SHA-256 de la DLL livrée. Les deux commandes doivent afficher la même valeur (majuscules ou minuscules, peu importe) :

```powershell
(Get-FileHash mod\NrftwLocal\bin\Release\NrftwLocal.dll -Algorithm SHA256).Hash
Get-Content mod\NrftwLocal\bin\Release\NrftwLocal.dll.sha256
```

Cela montre que le fichier n'a pas été modifié ni abîmé. Ce n'est pas une signature numérique : elle ne prouve pas qui a fait le fichier, et Windows considère toujours la DLL comme non signée.

## 8. Scripts

| Fichier | Rôle |
|---|---|
| `Install.cmd` | Installe BepInEx, le plugin et l'entrée Nucleus |
| `Create-characters.cmd` | Ouvre les deux jeux sans coop |
| `Play-coop.cmd` | Lance une session de coop, puis la contrôle |
| `Rebuild.cmd` | Recompile le plugin depuis les sources |
| `Uninstall.cmd` | Retire tout sauf les sauvegardes |
| `tools\nucleus-coop.ps1 -Restore` | Remet la configuration en état après une session interrompue |
| `tools\coop-check.ps1` | Contrôle la dernière session d'après ses journaux |
| `tools\offline-status.ps1` | Indique si le mode hors ligne est actif |

### Ce que fait chaque lanceur

Chaque fichier `.cmd` lance seulement des scripts PowerShell du dossier `tools\`, sans droits administrateur, et s'arrête à la première erreur.

- **`Install.cmd`** : trouve le jeu et Nucleus, contrôle la version du jeu, télécharge BepInEx et contrôle son empreinte, ajoute BepInEx et le plugin au dossier du jeu, ajoute le handler et l'entrée du jeu dans Nucleus, puis crée les dossiers vides des sauvegardes de coop.
- **`Create-characters.cmd`** : même préparation qu'une session de coop, mais les fenêtres restent au menu et ne sont pas reliées entre elles.
- **`Play-coop.cmd`** : vérifie que Steam est lancé et que le jeu et Nucleus sont fermés, copie les sauvegardes habituelles, active le mode hors ligne, écrit les réglages de chaque fenêtre, puis ouvre Nucleus. Quand Nucleus se ferme, il remet les réglages, coupe le mode hors ligne et contrôle la session à partir des journaux.
- **`Rebuild.cmd`** : compile le plugin depuis son code source, le compare à celui livré, puis l'installe si le jeu est fermé.
- **`Uninstall.cmd`** : retire l'entrée et le handler de Nucleus, le plugin, BepInEx et les réglages par joueur, puis compare le dossier du jeu à l'inventaire fait à l'installation.

Si une session a été interrompue, `Play-coop.cmd` et `Create-characters.cmd` remettent d'abord en état les réglages restés en place.

## 9. Dépannage

| Problème | Solution |
|---|---|
| « Unsupported game version » (version du jeu non prise en charge) | Le jeu a été mis à jour. Il faut une nouvelle version du mod |
| « The game has not been started with the mod yet » (jeu pas encore lancé avec le mod) | Lancer le jeu une fois par Steam, attendre le menu, quitter |
| Le mod ne se charge pas, `winhttp.dll` a disparu du dossier du jeu | L'antivirus a pu l'isoler. Vérifier son historique, puis relancer `Install.cmd` |
| Une manette ne répond pas | La brancher avant d'ouvrir Nucleus, puis la glisser sur sa zone |
| Pas de son dans une fenêtre | Activer le son en arrière-plan dans les options de cette fenêtre |
| Une fenêtre se fige en quittant | Attendre 90 secondes : le mod ferme alors le jeu. Ensuite, quitter plutôt par le menu principal |
| « The settings of the previous session were not restored » (session précédente non remise en état) | Normal après un arrêt forcé. Le script s'en occupe, jeu fermé |
| `coop-check` signale « the game's physics grid is full » (grille physique pleine) | Défaut connu du jeu. Relancer la partie pour éviter un plantage |
| Le jeu solo démarre hors ligne sans raison | Fermer le jeu, puis lancer `tools\nucleus-coop.ps1 -Restore` |

Les journaux utiles sont `<jeu>\BepInEx\LogOutput*.log` (mod) et `re-output\runs\` (copies de chaque session). Ils peuvent contenir des noms de personnages : les relire avant de les partager.

## 10. Désinstaller

Fermer le jeu et Nucleus, puis double-cliquer sur `Uninstall.cmd`. Le script retire le mod, BepInEx, l'entrée Nucleus et les réglages de son par joueur, puis compare le dossier du jeu à son état d'origine. Les sauvegardes de coop restent.

## 11. Mentions

Projet non officiel, sans lien avec Moon Studios. L'archive ne contient aucun fichier du jeu, ni BepInEx, ni Nucleus.
