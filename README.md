# Civic Service Traffic

[한국어](README.ko.md) · [Paradox Mods](https://mods.paradoxplaza.com/mods/170617/Windows)

Civic Service Traffic helps hearses reach buildings, prioritizes garbage and mail dispatch, and helps emergency vehicles get through road traffic in Cities: Skylines II. Install the mod and load your city to start using it.

## Install and check a request

Add Civic Service Traffic to your active Paradox Mods playset and load a new or existing city. The published Windows package includes Harmony. The source-build tools below are only needed when building your own copy. Use one copy of the mod in a playset. [Paradox Mods](https://mods.paradoxplaza.com/mods/170617/Windows)

For example, select a building with a garbage warning and let the simulation run. **Awaiting dispatch** means a request exists. If the panel shows **Backlog warning · awaiting collection request**, the mod has seen the backlog but has yet to identify a dedicated request for it. Once a vehicle appears, use **Follow vehicle** to see where it is. For a **Shared route**, the truck can visit other buildings before this one.

## Public service requests

Select a building and expand **Public service requests** at the top of its info panel. Available since version 2.2.0, this section lists hearse and ambulance requests by citizen, along with garbage collection, mail collection and delivery, fire response, police response, and patrol requests. It includes requests for extensions attached to the main building. Select a mailbox to see its collection request. The panel displays Korean when the game language is Korean and English for other languages. Changing the language updates an open panel.

- **Request first seen** shows the in-game time when the mod first observed a request. The game does not record when an ordinary service request was filed. For requests already active in an older save, the history starts at the first observation after the update and carries over when you save and reload. Mail has separate timestamps for outgoing collection and incoming delivery backlogs.
- **Awaiting dispatch**, **Facility assigned**, and **Vehicle assigned** show how far the request has progressed. When the mod identifies a vehicle, the panel shows its map coordinates and straight-line distance to the building. Select **Follow vehicle** to move the camera to it.
- Garbage and mail vehicles can serve several buildings on a **Shared route**. The mod matches the route reservation recorded at the building with the request number and lists a request shared by a main building and an extension only once. The panel shows the route's request time and failures separately from any backlog observed at the selected building. It identifies a route vehicle when the request is active on that vehicle or appears in its dispatch queue. The game chooses the vehicle's next stop.
- **Dispatch failures** is the game's failure count. The panel records when that count last increased and when the mod observed a pathfinding failure. If the count was already positive at the first observation, the time of the earlier failure is unknown.
- While the section is expanded, building status and vehicle positions refresh about once per second. The mod samples request history every 64 simulation ticks, so a request that starts and ends between samples can be missed.

## Garbage and mail

- A garbage backlog warning raises the building's collection priority.
- Mail dispatch compares the game's existing requests using the share of each building's or mailbox's storage capacity occupied by the backlog and the time it has waited. With equal wait times, the fuller site takes priority. At equal fill levels, the site that has waited longer goes first. Six in-game hours of waiting carry the same weight as a full storage capacity.
- Outgoing collection and incoming delivery have separate wait times. When the backlog for one direction falls, its timer restarts. These observations are saved with the city. An older save starts counting at its first observation.
- Priority affects facility dispatch queues, requests assigned to vehicles, and an empty vehicle's search for its next destination. Service districts, vehicle availability, and road access also affect dispatch.
- When hearse dispatch repeatedly fails or a garbage warning persists, the mod checks additional road access points for the affected building.

## Emergency vehicles

Ambulances, fire engines, and police cars responding to emergencies can pass through ordinary road vehicles and proceed past stop and yield controls. This also applies to ambulances taking critically ill patients to hospital. The game's usual driving rules still apply to pedestrians, trains, and closed level crossings.

## Compatibility, saves and troubleshooting

- The release targets Windows game version 1.7.0f1. It hooks the game's facility dispatch, pathfinding, and road navigation. If a problem appears only with another mod that changes the same systems, try the same save in a playset containing just Civic Service Traffic and compare the same building. A positive failure count alone does not identify the cause.
- Civic Service Traffic tracks citizen hearse requests. Cemetery Transfers runs separate trips between cemeteries and crematoria, so those trips do not appear as citizen requests in this panel.
- If a request stays at **Awaiting dispatch**, check that a facility serves the district and has an available vehicle and a road route to the site. If the panel itself is missing, check the active playset and the game's `Player.log` for `[CivicServiceTraffic] Loaded`.
- To remove the mod, keep a separate save, disable it in the playset, and restart the game. For a manual installation, close the game and remove its mod folder. The mod saves its first-seen times, observed failures, and mail backlog timers with the city. Keep the original save if you want to restore that history later. Removing the mod does not undo collections or deliveries already completed.

## Build, verify and install locally

Use Windows, PowerShell 7, a local installation of Cities: Skylines II, and Node.js for the UI checks. The mod was built and verified against game version 1.7.0f1. Run the commands below from the repository root. If the game is outside the default Steam directory, pass `-GamePath` with the game directory to each PowerShell command.

Download `Harmony.2.2.2.0.zip` from the official release, then open the enclosed `Lib.Harmony.2.2.2.nupkg` as a ZIP archive and extract it. The example assumes the extracted package is in a folder named `Lib.Harmony.2.2.2` next to the repository. The build checks the SHA-256 hash of `lib/net48/0Harmony.dll` and includes the package's original `LICENSE` in the output as `0Harmony-LICENSE.txt`. It also copies the notices for MonoMod.Common 22.6.3.1 and Mono.Cecil 0.11.4, which are merged into that DLL. [Official Harmony 2.2.2 release](https://github.com/pardeike/Harmony/releases/tag/v2.2.2.0) · [Third-party notices](THIRD-PARTY-NOTICES.txt)

```powershell
pwsh -File ./build.ps1 -HarmonyPackageDirectory ../Lib.Harmony.2.2.2
pwsh -File ./verify-collection.ps1
pwsh -File ./verify-emergency.ps1
pwsh -File ./verify-history.ps1
pwsh -File ./verify-status.ps1
```

To install the local build, close the game and copy the entire `dist/CivicServiceTraffic` folder into `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods`.
