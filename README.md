# AssettoServer — ACGarage edition

English | [Русский](README.ru.md) (DaDoro's fork only)

The AssettoServer of the ACGarage Shutoko servers. It is [DaDoro's Living AI Traffic fork](https://github.com/DaDoro/AssettoServer) (commit `db9b8be`, 2026-10-22) of [AssettoServer](https://github.com/compujuckel/AssettoServer) 0.0.54 with the changes below. DaDoro's AI traffic is kept as it is; the sections marked (ACGarage) describe the additions.

## Changes by ACGarage

Modified by ACGarage since 2026-11-30. Every change is in the git history after `db9b8be`; in short:

- **AI cars yield to players** ([details](#yielding-to-players-acgarage)): an AI car in the passing lane with a player close behind speeds up gradually and moves over one lane, indicating first.
- **AiTraceReport** (`utils/AiTraceReport.exe`): a summary of an `--ai-trace` recording for checking the yielding.
- **Public server without port forwarding** ([details](#public-server-without-port-forwarding-acgarage)): a VPS + WireGuard relay kit in `deploy/relay/`, with setup scripts and tests.
- **CI**: tests on every pull request, a Windows build of every push to `main`, and releases from `v*` tags that AC Garage can download (first: `v0.0.54-acg.1`, 2026-12-01).

Questions about these changes go to the issues of this repository, not to DaDoro or the AssettoServer team.

## Living AI Traffic (DaDoro's fork)

A fork of [AssettoServer](https://github.com/compujuckel/AssettoServer) 0.0.54 with rewritten AI traffic. The goal is traffic that feels alive rather than cars on rails: gaps open and close, lanes move at different speeds, cars change lanes and merge. It is made for weaving through dense highway traffic and is tested on Shutoko Revival Project (SRP).

Everything outside AI traffic is AssettoServer 0.0.54: the same configs and the same plugin API, so plugins for 0.0.54 keep working.

## What's different

- **Car following.** Intelligent Driver Model with the constant-acceleration heuristic (Improved IDM) instead of the vanilla speed logic. Every car gets its own driver: time gap 0.3–0.9 s, acceleration, comfortable braking, desired speed ±5%. Cars brake smoothly, drive in columns and react calmly to cut-ins. Lanes run at different speeds, and 12% of drivers are slower than their lane, so queues form behind them.
- **Lane changes.** MOBIL on top of the following model: cars overtake, keep to the slow lane and need a real gap to move over. Politeness varies per driver, 30% of drivers are aggressive and cut in closer in front of players. Lane changes happen near players, where they can be seen.
- **Merges.** At on-ramps, exits and overlapping lanes cars see the other lane and merge in turns, like a zipper: a car on the ramp picks a gap or waits, cars on the main road let it in. Cars also spawn on on-ramps ahead of players.
- **Spawning.** A car doesn't spawn where the car behind would have to brake for it. Half of the cars spawn in columns behind another car, the rest in gaps.
- **Incidents.** The reaction depends on the impact speed: a light touch means hazards and a short brake, a crash (20 km/h and faster) stops the car with hazards for 5–15 s. Cars go around stopped obstacles (a standing player, a crashed car) by changing lanes and take turns doing it.
- **Visuals.** Front wheels turn along the path the car really drives, including lane changes. An automatic gearbox, engine rpm and throttle make the engine sound right. Works with any car model.
- **From 0.0.55:** AI ignores players on another level (overpasses), headlights by sun altitude, traffic reset on session change.

## Installation

Download `assetto-server-win-x64.zip` from [Releases](../../releases) (Linux builds are there too). AC Garage's server screen downloads the latest release of this edition by default.

Set it up like AssettoServer 0.0.54, see the [AssettoServer documentation](https://assettoserver.org/). To switch an existing 0.0.54 server, replace its server executable with `AssettoServer.exe` of the release. Configs stay the same.

A Windows build of every push to `main` is also on GitHub: Actions → **Test** → the newest run on `main` → artifact `assetto-server-win-x64` (kept for 14 days, needs a GitHub login). You can also build it yourself, see [Building from source](#building-from-source).

### Releasing

Automatic: when a push to `main` passes the **Test** workflow, the **Release** workflow tags it with the next number (`v0.0.54-acg.6` → `v0.0.54-acg.7`), and the **Build** workflow builds Windows and Linux and publishes a normal release marked latest, which AC Garage then downloads. A push that only changes workflows, `docs/`, the relay kit or `*.md` files makes no release.

By hand: push a tag `v*` and **Build** releases it. A tag with `-pre` (for example `v0.0.54-acg.7-pre1`) makes a pre-release, which AC Garage ignores. When the upstream version moves, tag the first release by hand (for example `v0.0.55-acg.1`); the automatic numbering continues from the newest tag.

## Configuration

All fork features are on by default, no config changes are needed. New options are in `AiParams` of `extra_cfg.yml`: `FollowingModel`, `Acc`, `LaneChanges`, `Merges`, `Incidents`, `Visuals`, `EnableDaytimeLights`. A freshly generated `extra_cfg.yml` lists all of them with descriptions. To turn a part off, set for example:

```yaml
AiParams:
  LaneChanges:
    Enabled: false
```

The server log shows what is on at startup:

```
AI traffic: Acc following model, lane changes on, merges on, incidents on, visuals on, headlights by sun
```

Command line options:

| Option | Effect |
|---|---|
| `--ai-vanilla` | AI traffic of AssettoServer 0.0.54, for comparison |
| `--ai-model vanilla` | vanilla car following; lane changes, merges and incidents turn off, visuals stay |
| `--ai-model acc`, `--ai-lane-changes`, `--ai-merges`, `--ai-incidents`, `--ai-visuals` | turn a part on when it is off in `extra_cfg.yml` |
| `--ai-trace <dir>` | record the whole AI traffic to a JSONL file for analysis |

Admin commands for testing traffic: `/where` (your position and the nearest AI spline point), `/tp <x> <z> [km/h]`, `/tppt <point> [km/h]`, `/tpramp [n] [km/h]` (list of on-ramps or teleport ahead of one), `/tpzone <segment> [km/h]`.

## Yielding to players (ACGarage)

Added on top of the fork: an AI car in the passing lane with a player close behind speeds up gradually and moves over one lane once there is a safe gap, indicating first. As in Japan, only the passing lane yields: the lane with no lane on its fast side (an on-ramp lane merging into it doesn't count). Cars in the middle lane of three, in the slow lane and slow drivers don't react. On by default, options are in `AiParams.YieldToPlayers` of `extra_cfg.yml`:

```yaml
AiParams:
  YieldToPlayers:
    Enabled: true
    PassingLaneOnly: true    # false: cars in any lane with a slower lane beside them yield
    TimeGapSeconds: 1.5      # a player closer than this (s at its speed) presses the car
    MinSecondsBehind: 1      # for this long before the car reacts
    BoostKph: 40             # speeds up by at most this much while pressed
    BoostKphPerSecond: 2     # step by step
    MaxSpeedKph: 140         # and not above this
    IncentiveMs2: 1          # extra lane change advantage towards the slow lane
```

It is part of the lane change logic, so it is off whenever `LaneChanges` is off. With `--ai-trace` the events are `yield_start` and `yield_end`.

To check it on a test server, record a trace with `--ai-trace <dir>` and summarise it with `utils/AiTraceReport.exe <dir>` (the newest trace in the folder, or a single file; it also works while the server is running). The report shows how often AI cars yielded and how quickly they moved over, lane changes back towards the passing lane soon after moving over (`--window`, 20 s), lane changes that make a player behind brake harder than 1.5 m/s², and AI cars still above their normal speed after yielding. Every listed case has its spline point (`pt`), which an admin can visit with `/tppt <pt>`.

## Public server without port forwarding (ACGarage)

`deploy/relay/` makes a server on a home PC public without opening any port on the home router: a small VPS (for example Oracle Cloud Always Free) forwards the game and HTTP ports to the PC over WireGuard, and the lobby registration leaves through the VPS too, so players and the lobby only see the VPS address. It has a setup script for an Ubuntu VPS, PowerShell scripts for the Windows PC (tunnel service, firewall, optional auto start with a daily restart) and automated tests. The guide is in Japanese: [deploy/relay/README.md](deploy/relay/README.md).

## Limitations

Tested on SRP only: a highway with left-hand traffic, no intersections. City maps and two-way traffic were not tested.

## Building from source

.NET 8 SDK or newer:

```
dotnet publish --runtime win-x64 -c Release
```

The result is in `out-win-x64/`.

## License

Based on AssettoServer by Niewiarowski and compujuckel. Please don't ask the AssettoServer team for help with this fork's traffic.

AssettoServer is licensed under the GNU Affero General Public License v3.0, see [LICENSE](LICENSE) for more info. The changes of this fork are under the same license, and so are the changes by ACGarage.  
Additionally, you must preserve the legal notices and author attributions present in the server.

```
Copyright (C)  2022 Niewiarowski, compujuckel

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU Affero General Public License as published
by the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU Affero General Public License for more details.

You should have received a copy of the GNU Affero General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.


Additional permission under GNU AGPL version 3 section 7

If you modify this Program, or any covered work, by linking or combining it 
with the Steamworks SDK by Valve Corporation, containing parts covered by the
terms of the Steamworks SDK License, the licensors of this Program grant you
additional permission to convey the resulting work.

Additional permission under GNU AGPL version 3 section 7

If you modify this Program, or any covered work, by linking or combining it 
with plugins published on https://www.patreon.com/assettoserver, the licensors
of this Program grant you additional permission to convey the resulting work.
```
