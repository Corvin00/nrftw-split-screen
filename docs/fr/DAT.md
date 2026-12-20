# Dossier d'architecture technique (DAT)

Coop locale hors ligne pour No Rest for the Wicked, plugin NrftwLocal 0.9.12.

English version: [../en/TAD.md](../en/TAD.md). Guide d'utilisation : [DOCUMENTATION.md](DOCUMENTATION.md).

## 1. Objet et périmètre

Le jeu ne propose sa coop qu'en ligne, à travers le backend de l'éditeur et Photon. Le projet permet à deux copies du jeu, lancées sur le même PC, de partager un monde sans aucun de ces deux services.

**Dans le périmètre** : coop à 2 joueurs en écran partagé, hors ligne, avec progression conservée.

**Hors périmètre** : le jeu en ligne, tout avantage sur d'autres joueurs, toute session joignable depuis Internet, et tout contournement de la possession du jeu.

## 2. Contraintes

| N° | Contrainte | Conséquence |
|---|---|---|
| C1 | Aucun fichier d'origine du jeu modifié | Ajouts seulement, dans une liste fermée : `BepInEx\`, `dotnet\`, `winhttp.dll`, `doorstop_config.ini`, `.doorstop_version` |
| C2 | DRM Steam intacte | Pas d'émulateur Steam, `steam_api64.dll` non touché, possession vérifiée à chaque lancement |
| C3 | Hors ligne seulement | Les hooks de coop et de silence réseau vérifient le mode hors ligne. Toute connexion Photon est refusée |
| C4 | Progression habituelle protégée | Un dossier de sauvegarde par instance, et copie de sécurité avant chaque session |
| C5 | Réversible | La désinstallation compare le jeu à un inventaire fait avant l'installation |
| C6 | Une seule version du jeu prise en charge | Les scripts contrôlent le buildid 22928553 |

## 3. Contexte technique

| Élément | Valeur |
|---|---|
| Moteur | Unity 6000.1.15, scripts compilés en natif (IL2CPP) |
| Simulation | Photon Quantum : déterministe, chaque client calcule le même monde à partir des mêmes entrées |
| Chargeur de mods | BepInEx 6, build be.794, pour IL2CPP x64 |
| Plugin | C# (.NET 6), Harmony et Il2CppInterop |
| Écran partagé | Nucleus Co-op, avec un handler JavaScript fourni |
| Scripts | Windows PowerShell 5.1 et fichiers `.cmd` |

Le déterminisme est la propriété centrale : le relais n'a pas besoin de simuler le jeu. Il lui suffit de distribuer à chacun les mêmes entrées, dans le même ordre.

## 4. Vue d'ensemble

```mermaid
flowchart LR
    U["Play-coop.cmd"] --> S["nucleus-coop.ps1<br/>prépare et remet en état"]
    S --> N["Nucleus Co-op<br/>fenêtres et manettes"]
    N --> G1
    N --> G2
    subgraph G1["Instance 1 : joueur 1, hôte"]
        Q1["Jeu et simulation"] <--> P1["Plugin"]
        P1 <--> R["Relais<br/>127.0.0.1:47015"]
    end
    subgraph G2["Instance 2 : joueur 2, invité"]
        Q2["Jeu et simulation"] <--> P2["Plugin"]
    end
    P2 <-->|TCP local| R
    G1 --> D1[("inst1")]
    G2 --> D2[("inst2")]
```

Chaque instance exécute le jeu complet. L'instance 1 porte en plus le relais, qui joue le rôle du serveur Photon.

## 5. Composants

### 5.1 Plugin (`mod\NrftwLocal`)

| Fichier | Responsabilité |
|---|---|
| `Plugin.cs` | Point d'entrée, configuration, ordre de mise en place |
| `Instance.cs` | Numéro d'instance, configuration propre, dossier de sauvegarde propre (M6) |
| `InputHooks.cs` | Une manette par instance, lue même sans le focus (M1 à M5) |
| `Coop.cs` | Remplacement du transport Photon, cycle de vie de la session, refus de toute connexion Photon |
| `CoopRelay.cs` | Relais : arrivée, ticks, commandes, cycles de sauvegarde |
| `CoopNet.cs` | Filtre d'adresses (boucle locale, adresses privées sur option) |
| `CoopSpawn.cs` | Apparition de l'arrivant près d'un joueur présent |
| `CoopSaves.cs` | Écriture du royaume de l'hôte, attente des dernières sauvegardes |
| `FriendlyFire.cs` | Tir allié |
| `CoopHouse.cs` | Liste des invités de la maison et des coffres |
| `DeviceSettingsPerInstance.cs` | Réglages de son et d'affichage par instance |
| `NetSilence.cs` | Coupe le trafic résiduel hors ligne (H1 à H5) |
| `SoloGuards.cs` | Garde-fous : session multijoueur bloquée hors coop locale |
| `Pilot.cs`, `AutoContinue.cs` | Pilotage des menus jusqu'à l'entrée en jeu |
| `InputDiag.cs`, `HookUtil.cs` | Diagnostic en lecture seule, outils communs |

### 5.2 Scripts (`tools`)

| Groupe | Scripts |
|---|---|
| Installation | `install-portable`, `install-bepinex`, `deploy-mod`, `install-nucleus-handler`, `nucleus-profile`, `uninstall-mod` |
| Session | `nucleus-coop`, `enable-offline`, `disable-offline`, `offline-status` |
| Sécurité et contrôle | `backup-saves`, `compare-saves`, `coop-check` |
| Construction | `recompile` |
| Bibliothèques | `lib\game-files`, `lib\offline` |

### 5.3 Handler Nucleus (`nucleus\NoRestForTheWicked.js`)

Il lance l'exécutable d'origine avec `--nrftw-instance=N`, place les fenêtres et transmet la manette choisie. Le jeu est déclaré dans Nucleus par un exécutable factice de 70 octets, dans un dossier à part. Nucleus modifie en effet les attributs des fichiers du dossier qu'on lui déclare : le vrai dossier du jeu n'est donc jamais visé.

## 6. Déroulement d'une session

### 6.1 Préparation

1. Contrôles : Steam lancé, jeu et Nucleus fermés, version du jeu, plugin et handler présents.
2. Copie de sécurité de `Saves\` et `DataStore\`.
3. Mode hors ligne : un fichier `config_overrides.csv` est écrit dans LocalLow (`ForceOfflineMode=true` et `DataStorePath`). C'est un mécanisme prévu par le jeu.
4. Configuration de chaque instance, après copie de l'ancienne.
5. Lancement de Nucleus, avec `SteamAppId` dans son seul environnement.

### 6.2 Entrée en jeu

```mermaid
sequenceDiagram
    participant J1 as Instance 1 (hôte)
    participant R as Relais
    participant J2 as Instance 2 (invité)
    J1->>R: StartRequest
    R-->>J1: SimulationStart
    J1->>J1: en jeu, signal « hôte prêt »
    J2->>J2: attend le signal et le délai réglé
    J2->>R: StartRequest
    R->>J1: demande d'instantané
    J1-->>R: instantané du monde
    R-->>J2: SimulationStart, instantané, entrées manquantes
    loop chaque tick (60 par seconde)
        J1->>R: entrées du joueur 1
        J2->>R: entrées du joueur 2
        R-->>J1: entrées confirmées
        R-->>J2: entrées confirmées
    end
```

Sans l'attente du signal « hôte prêt », un invité entré le premier ouvrirait son propre royaume, qui pourrait ensuite remplacer celui de l'hôte.

Si les entrées d'un joueur arrivent trop tard, le relais les remplace pour ne pas bloquer l'autre joueur.

### 6.3 Sauvegarde

1. Chaque simulation produit un cycle de sauvegarde.
2. Le relais compare les sommes de contrôle des participants, puis valide le cycle.
3. Chaque instance écrit son propre personnage : c'est le comportement normal du jeu.
4. L'hôte écrit aussi le royaume. En ligne, seul le backend le ferait, donc le plugin s'en charge avec les fonctions du jeu.

### 6.4 Fin de session

Au départ, le jeu demande une dernière sauvegarde et attend la réponse du relais. Le relais et le canal restent donc ouverts jusque-là.

| Garde-fou | Délai |
|---|---|
| Aucune réponse possible (canal fermé, joueur déjà retiré) | 3 s |
| Réponse absente | 20 s |
| Jeu toujours bloqué | 90 s, puis arrêt forcé du processus |

Ces délais valent pour une sortie directe depuis la partie (version 0.9.9, pas encore essayée en jeu). Ensuite, le script remet les fichiers de configuration dans leur état exact, coupe le mode hors ligne et contrôle le dossier du jeu.

## 7. Interfaces

### 7.1 Canal local

TCP sur `127.0.0.1:47015`, petit-boutiste. Chaque trame contient une longueur (`int32`), un type (`octet`), puis un contenu.

| Type | Nom | Contenu |
|---|---|---|
| 1 | HELLO | numéro d'acteur, version du protocole |
| 2 | EVENT | code, drapeaux, émetteur, cibles, données |
| 3 | PING | horodatage |
| 4 | PONG | horodatage |

EVENT transporte les messages d'origine du jeu. Codes 100 à 103 : Quantum. Codes 7 à 13 : sauvegardes et événements du jeu. Le contenu est lu et écrit avec les sérialiseurs du jeu.

### 7.2 Points d'accroche dans le jeu

| Famille | Cible | Rôle |
|---|---|---|
| K1 à K6 | Connexions Photon | Refusées, quelle que soit l'adresse |
| T1 à T23 | `SessionHandlerOnline`, `Session`, `QuitGame` | Transport, arrivée, départ, journal |
| C0 à C3 | `SaveDataHandler`, `Core` | Persistance du royaume, attente des écritures |
| S1, S2 | `QuantumGame.AddPlayer`, entrées | Point d'apparition, test |
| M1 à M6b | Manettes, menus, dossier de sauvegarde | Séparation des instances |
| D1 à D3 | `PlayerPrefs` | Réglages d'appareil par instance |
| T50 | `DamageAPI.IgnoreDamageRequest` | Tir allié |
| H1 à H5b | HTTP, ping Photon, télémétrie, rapports d'erreur | Silence réseau hors ligne |
| A à C | Royaume et sessions | Garde-fous solo |

Chaque accroche est posée dans un bloc protégé. En cas d'échec, une ligne `hook X FAILED` est écrite dans le journal et le jeu continue.

### 7.3 Synchronisation entre instances

L'événement Windows nommé `Local\nrftw-local-host-ingame-<port>` signale que l'hôte est en jeu. Il disparaît avec le processus de l'hôte.

## 8. Données

| Donnée | Emplacement | Durée de vie |
|---|---|---|
| Sauvegardes de coop | `LocalLow\Moon Studios\NoRestForTheWicked\NrftwLocal-Instances\instN` | Permanente, conservée à la désinstallation |
| Mode hors ligne | `LocalLow\Moon Studios\NoRestForTheWicked\config_overrides.csv` | Une session |
| Configuration du plugin | `<jeu>\BepInEx\config\nrftw.local*.cfg` | Remise en état après chaque session |
| Réglages de son et d'affichage | Registre HKCU, valeurs `DeviceSettings_Key.nrftw-instN` | Retirés à la désinstallation |
| Emplacements du PC | `tools\pc-settings.json` | Permanente |
| Inventaire du jeu d'origine | `tools\game-files-baseline.txt` | Permanente |
| Copies de sécurité | `backups\` | À supprimer à la main |
| Journaux | `<jeu>\BepInEx\LogOutput*.log`, `re-output\runs\` | À supprimer à la main |

## 9. Sécurité

- **Réseau** : le relais n'écoute que sur `127.0.0.1` par défaut. L'option LAN n'accepte que les adresses privées RFC 1918. Une adresse publique est toujours refusée.
- **Pas de chiffrement ni d'authentification** sur le canal local. Ce choix est acceptable sur la boucle locale. Avec l'option LAN, tout appareil du réseau privé pourrait se connecter : ne l'activer que sur un réseau de confiance.
- **Téléchargements** : BepInEx (SHA-256) et le SDK .NET (SHA-512) sont refusés si leur empreinte ne correspond pas.
- **Droits** : aucun droit administrateur. Ni le pare-feu, ni l'antivirus, ni le fichier `hosts`, ni les certificats ne sont modifiés.
- **Politique PowerShell** : les `.cmd` utilisent `-ExecutionPolicy Bypass` pour leur seul processus. Les scripts sont lisibles avant exécution.
- **Données personnelles** : la fabrication de l'archive échoue si un fichier contient le nom d'utilisateur, l'adresse mail ou un identifiant Steam de l'auteur.

## 10. Construction

- Sources : `mod\NrftwLocal\*.cs` et `NrftwLocal.csproj`. SDK fixé par `global.json` (8.0.428).
- Les références viennent de `<jeu>\BepInEx\core` et `interop`. Elles sont générées ou installées sur le PC, jamais livrées.
- Construction déterministe : ni chemin local, ni information git dans la DLL.
- `Rebuild.cmd` enchaîne compilation, comparaison avec la DLL livrée et installation.

Les commentaires citent des numéros `T-xxx` et `D-xxx` (tâches et décisions du projet), et des fichiers `docs/re/…`. Ces notes d'analyse du jeu ne font pas partie de l'archive.

## 11. Vérification

| Contrôle | Résultat |
|---|---|
| Sessions réelles à 2 joueurs, jusqu'à la version 0.9.7 | Synchronisation sans écart ; une session de près de 2 h 30 avec 17 482 comparaisons et 146 sauvegardes sans erreur |
| Installation, session préparée et désinstallation en environnement simulé (0.9.9) | 16 contrôles sur 16 réussis |
| Recompilation en environnement simulé, avec téléchargement réel du compilateur | Réussie, DLL identique à celle livrée |
| Version 0.9.11 en jeu, parties courtes à 2 | Synchronisées sans écart, partage de la maison fonctionnel (conservé après relance) |
| Version 0.9.12 (même code, deux textes de journal traduits) en jeu | Pas encore faite |
| Installation sur un autre PC que celui de développement | Pas encore faite |

`coop-check.ps1` refait les contrôles de synchronisation, de sauvegarde et de réseau après chaque session.

## 12. Limites et risques

| Risque | Effet | Réponse |
|---|---|---|
| Mise à jour du jeu | Accroches invalides | Version contrôlée avant installation et session. Le mod doit être adapté |
| Grille physique du jeu pleine (défaut du jeu, vu dans une session) | Plantage possible | Signalé par `coop-check`. Non corrigé, pour ne pas risquer de désynchroniser les joueurs |
| L'hôte quitte avant l'invité | La dernière sauvegarde de l'invité peut être perdue | Faire quitter l'invité en premier |
| Réglage de simulation différent entre instances | Mondes divergents | Le lanceur écrit la même valeur partout |
| Antivirus | `winhttp.dll` isolé | Action de l'utilisateur, voir le dépannage |
| Plus de 2 joueurs, ou LAN entre deux PC | Comportement inconnu | Jamais testé |

## 13. Décisions

| Décision | Raison |
|---|---|
| Plugin en mémoire plutôt que modification de fichiers ou du fichier `hosts` | Réversible, sans droits administrateur |
| Mode hors ligne du jeu plutôt qu'un faux backend | Déjà prévu par le jeu, rien à émuler |
| Relais dans l'instance 1 plutôt que dans un programme à part | Réutilise les sérialiseurs du jeu, un seul binaire à maintenir |
| Deux processus plutôt que deux joueurs dans un seul | Un seul processus n'était que partiellement faisable |
| Pas d'émulateur Steam | Respect de la DRM |
| Nucleus Co-op pour l'écran partagé | Gère déjà les fenêtres et l'attribution des manettes |

## 14. Glossaire

| Terme | Sens |
|---|---|
| Acteur | Client connecté au relais, numéroté de 1 à 4 |
| DataStore | Dossier où le jeu range personnages et royaumes |
| Hook (accroche) | Code du plugin exécuté avant ou après une fonction du jeu |
| Hôte, invité | Instance 1, qui porte le relais et le monde ; instance 2, qui la rejoint |
| Instance | Une copie du jeu en cours d'exécution |
| Instantané | État complet du monde, envoyé à un arrivant |
| Interop | DLL générées par BepInEx pour appeler le code natif du jeu |
| Royaume | Monde du jeu, avec sa progression |
| Somme de contrôle | Empreinte du monde, comparée entre joueurs pour détecter un écart |
| Tick | Pas de simulation, 60 par seconde |
