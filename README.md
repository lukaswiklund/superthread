<img src="assets/icon.svg" width="64" height="64" alt="">

# Superthread

A Cities: Skylines mod that makes the simulation use more than one CPU core. In big cities the
simulation thread is the bottleneck: it moves every car and pedestrian one after another while the
other cores idle. This mod spreads that work across the cores, removes a pathfinding throttle and
raises the frame rate.

Measured in a 138k city at speed 3 and 2560×1440 on 8 cores, with and without Superthread and with
about 30 other mods both times:

| | Without | With Superthread |
|---|---|---|
| Frame rate, looking down on the city | 43 FPS | 189 FPS |
| Frame rate, closer in | 27 FPS | 78 FPS |
| Frame rate, street level | 23 FPS | 57 FPS |
| Simulation frames per second | 115 | 240 (full speed) |

The [Superthread website](https://superthread.lukaswiklund.se) has an install guide, benchmarks and
mod compatibility.

## What it does

- **Vehicles and pedestrians on all cores.** Each frame, the vehicles and pedestrians the game
  would step one by one are grouped into 512 m map tiles. Tiles run on a pool of worker threads,
  and no two neighbouring tiles run at the same time, so everything a car or pedestrian reads and
  writes around itself (lanes, nearby vehicles, traffic lights) stays with one thread.
- **Land value and service coverage on all cores.** Each frame the game recalculates one row of its
  land value and coverage grid (two rows with 81 Tiles 2), cell by cell from each cell's own data.
  Those cells are calculated on the worker threads first, and the game's loop then uses the
  results in its usual order. The only shared write, each cell's share of its district's land value,
  runs under the lock below.
- **Lock points.** Anything that reaches further (spawning or releasing objects, buildings'
  vehicle and citizen lists, transfer offers, money, pathfinding requests) runs under one lock,
  so those calls still happen one at a time.
- **Faster rendering.** Each frame the main thread works out which vehicles are visible, where they
  are and how they are turned, one by one. It also goes through every prop and tree of every nearby
  building and road, most of which turn out to be too far away to draw. Worker threads now do that
  while the main thread draws other things, which leaves it only the drawing itself. Hidden buttons
  and panels also stop making the game rebuild its whole interface every frame: their changes wait up
  to 0.1 s.
- **Hidden buttons and panels turned off.** The game updates every button, label and panel each frame,
  also the hidden ones: about 28,000 in the city above, of which 200 were visible. *Turn off hidden
  buttons and panels until they are shown* stops that. This does nothing when FPS Booster is installed.
- **Pathfinding stalls.** The game (and TM:PE) put the simulation thread to sleep whenever a
  pathfinder has a backlog. *Balanced* (default) only backs off when far behind; *Off* never
  sleeps; *Vanilla* keeps the game's behaviour. The mod can also add pathfinding threads.
- **Speed 3 setting.** The game runs speed 3 at 4 simulation frames per 60 Hz tick (up to 240
  frames per second). *Speed 3 runs at* can lower that to 3× speed 1 for a higher rendering frame
  rate, or raise it to 6× or 8× when the CPU can keep up. Every simulated frame also costs the
  main thread, which renders, some work: in a 138k city, 180 simulation frames/s rendered at about 193 FPS,
  240 at about 191 and 258 (the most that city reached at 8×) at about 187.
- **Statistics window.** Press <kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>P</kbd> in a city for
  simulation frames per second, the slowest managers, what runs in parallel, and an A/B benchmark
  that alternates parallel on and off and reports both rates.

## Safety

- Only vanilla AI types whose step was checked are parallel: cars, trucks, buses, taxis,
  trolleybuses, trams, bicycles, city service vehicles, residents, tourists and service workers.
  Trains, ships, planes, large vehicles, animals and AI types from other mods keep running on the
  simulation thread, after the parallel tiles.
- If a mod that was not reviewed patches a method on the hot path of an AI type, that type goes
  back to the simulation thread (listed in the statistics window and `output_log.txt`). The
  reviewed mods are listed under [Compatibility](#compatibility). The option *Also run AI types
  that unknown mods patch in parallel* overrides this.
- The city-wide traffic counters CarAI updates are made atomic.
- Land value and coverage go back to one-by-one when an unreviewed mod patches the cell calculation
  or anything it calls, or when the game's loop stops using the precalculated cells.
- Only the main thread draws. Vehicles close to the camera, vehicles in races and vehicle types with
  drawing code of their own still go through the game's code. So do buildings and roads that have just
  come into view or when only a few are visible, buildings with event billboards or sports team ads in view, and roads whose width or
  tilt Node Controller has changed. When an unreviewed mod patches how vehicles, building props or
  roadside props are drawn, the game draws all of those itself, and it draws everything itself when a
  worker fails.
- Hidden parts of the interface that other mods add to the game's windows are turned off too, and
  those mods' layouts still see them as on. Mods' own kinds of windows stay on, and so does any part
  whose code turns parts on and off itself or opts out of FPS Booster.
- When the parallel simulation is off, or a mod keeps part of it on one thread, a message right
  after loading the city says so and why.

Every option can be changed in game. For the game's own behaviour, turn the parallel options,
*Faster rendering* and *Turn off hidden buttons and panels until they are shown* off, and set
*Speed 3 runs at* to 4×, *When pathfinding falls behind* to *Vanilla* and *Pathfinding threads* to
*Leave as is* (threads already added stay until a restart).

## Compatibility

Confirmed by running these mods together in a 138k-population, 81-tile city: 19 benchmark runs at
speed 2, speed 3 and up to 8× speed 1, with no simulation errors.

- **Reviewed patches on the parallel code** (trusted, so everything stays parallel):
  Traffic Manager: President Edition 11.9.4 (other versions make the AI types it patches run
  one by one), Node Controller Renewal, More Vehicles Renewed, More CitizenUnits, 81 Tiles 2.
- **No patches on the parallel code:** Advanced Stop Selection, Achieve It!, Broken Node Detector,
  Bulldoze It!, CSL Map View, Empty It!, Extra Landscaping Tools, FPS Booster (with Patch Loader),
  FPS Camera, Harmony, Hide Crosswalks: Renewed, Hide It!, Line Color Initializer, Loading Screen Mod
  Revisited, Move It, Network Anarchy, Network Multitool, Parallel Road Tool, Public Transport Info,
  Render It!, Skyve, Stats, Toggleable Whiteness, Traffic Volume, Unified UI, Unlimited Outside
  Connections Revisited.

## Benchmark

Open the statistics window and press *Run A/B benchmark* at the speed you play at. It takes about
2 minutes and is only meaningful when the simulation cannot keep up (the frames per second stay
below what the speed asks for). It reports simulation frames and rendered frames per second for both
modes. Launching the game with `-superthread-bench` (speed 3) or `-superthread-bench=2`
unpauses at that speed and starts it as soon as a city is loaded. Adding `-superthread-profile`
also logs how long the main thread spends in each manager's rendering and each component's update
per rendered frame, for both modes. Results go to `output_log.txt`.

## Contributing

Found a bug, a mod conflict or a slowdown, or have an idea? Please
[create an issue on GitHub](https://github.com/lukaswiklund/superthread/issues) rather than a Steam
comment, so it can be tracked. Check first whether someone has already reported it. For a bug,
include:

- What happened, what you expected and how to reproduce it.
- `output_log.txt` from the session where it happened. Copy it before you start the game again, which
  overwrites it. On Windows it is in `Cities_Data` in the game's folder.
- Your other enabled mods, and what the message after loading the city says, if there is one.
- Whether it still happens after disabling Superthread and restarting the game.

For performance problems, add your CPU, the city's population and the
[benchmark](#benchmark) results.

Pull requests are welcome. For anything larger than a small fix, create an issue first so the
approach can be agreed on. Test the change in a city, and say in the pull request what you tested and
with which mods. Include benchmark results from before and after if it affects performance.

## Building

Requires the .NET SDK and the game. Paths default to a Steam install in
`C:\Program Files (x86)\Steam`; override them in `Directory.Build.props` or with
`-p:SteamLibrary=...`.

```sh
dotnet build src/Superthread -c Release
```

The build copies the mod to `%LOCALAPPDATA%\Colossal Order\Cities_Skylines\Addons\Mods\Superthread`
(skip with `-p:DeployToGame=false`). Enable it in Content Manager → Mods.

`src/Superthread/Parallel/HotMethods.cs` lists the methods each parallel AI type can reach.
Regenerate it after changing `LockPoints.cs` or the AI types in `SafetyPolicy.cs`:

```sh
dotnet run --project tools/HotPaths -- "<game>/Cities_Data/Managed" .
```

## Publishing to the Steam Workshop

The first upload goes through the game, which creates the item and tags it *Mod*:

1. Build with `dotnet build src/Superthread -c Release`, then start the game and open
   Content Manager → Mods → Superthread → *Share*.
2. Click the folder icon in the preview's bottom-right corner. In the folder that opens, copy
   `Content\PreviewImage.png` over the `PreviewImage.png` next to it; the window's preview updates.
3. Enter *Superthread* as the title, untick *Publish Source Code* and press *Publish*. The Steam
   overlay opens on the new item.
4. On the item's page: paste `workshop/description.txt` into the description, add
   [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=2040656402) under required
   items, and set the visibility.
5. Save the item's ID (the `id=` in its URL) to `workshop/item-id.txt` and commit it.

Updates upload a fresh Release build with [SteamCMD](https://developer.valvesoftware.com/wiki/SteamCMD)
(on `PATH`, or set `STEAMCMD`), leaving the title, description, preview and tags as they are:

```sh
pwsh workshop/update.ps1 -SteamUser <name> -ChangeNote "What changed"
```

Don't subscribe to the item on the account you build with: the game would load the subscribed copy
and the one in `Addons\Mods` together.

## License

MIT, see [LICENSE](LICENSE). The history was squashed into one commit when the repository was made
public.
