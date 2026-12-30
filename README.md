# WE'VE GONE TO PLAID!!! (BETA)

![WE'VE GONE TO PLAID!!! Beta. Faster RimWorld 1.7: map making, loading and play](About/Preview.png)

**A performance mod for RimWorld 1.7.** It speeds up making maps, loading and saving, and playing large colonies. Fights, raids, mood, work and weather follow the same rules as before. The mod gets to the answers with less work.

> **Back up your saves first.** This mod is a beta. It can have bugs, and a bug can damage a save. Before you turn it on, copy your whole Saves folder to another place:
>
> `%USERPROFILE%\AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios\Saves`

> **AI generated, human directed.** The code, text and pictures were made with AI (Claude). A human decided what to build and tested it in the game.

## Requirements

| | |
|---|---|
| **RimWorld** | 1.7 |
| **Required** | [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=2009463077) |
| **Optional** | [Better Map Sizes](https://steamcommunity.com/sharedfiles/filedetails/?id=2099101052), only for maps larger than the game offers |

## Results

Measured on one fast PC (i9-14900KS, 64 GB of memory, RTX 4090), with earlier versions and hardly any other mods. Other PCs will give other numbers.

### Making a new map

| Map size | Without | With the mod | Faster |
|---|---:|---:|---:|
| 250 x 250 | 3.7 s | 1.8 s | **2x** |
| 400 x 400 | 11.5 s | 4.5 s | **2.5x** |
| 1000 x 1000 | 7 min 40 s | 8 to 11 s | **over 40x** |

### Huge maps

Only measured with the mod. 7000 x 7000 is the largest map tested. Some kinds of land take longer and need more memory.

| Map size | Ready after | Memory needed |
|---|---:|---:|
| 2000 x 2000, rainforest | 22 s | 9 GB |
| 4000 x 4000, ice | about 40 s | 16 GB |
| 7000 x 7000, forest | about 2 min 30 s | 38 GB |

### Playing

Ticks per second at top speed. More is better.

|   | Without | With the mod | Faster |
|---|---:|---:|---:|
| Colony of 350 | 50 | 243 | **5x** |
| Fight with 1,050 people | 20 | 77 | **4x** |
| Fight with 1,750 people | 8 | 44 | **5.5x** |
| Large fire | 70 | 253 | **3.5x** |

### A very large save

A 1000 x 1000 map with 350 colonists and about 545,000 things on it.

|   | Without | With the mod | Faster |
|---|---:|---:|---:|
| Loading it | 84 to 91 s | 3 to 4 s | **over 20x** |
| Saving it | 1.9 s | 0.5 s | **4x** |
| Slowest moment in play | 1.1 to 1.6 s | 0.03 s | **over 30x** |

### Memory on a 1000 x 1000 map

|   | Without | With the mod | Saved |
|---|---:|---:|---:|
| New map | 8 GB | 3.5 GB | **56% less** |
| Colony of 350 | 20.1 GB | 4.4 GB | **78% less** |
| Fight with 1,750 people | 21.4 GB | 6.4 GB | **70% less** |

New map: the most it took while making it. The others: at the end of the test. Loading that colony takes up to 10.6 GB for a moment, instead of 20.1 GB.

Small colonies gain too, about a third less time per tick with 50 colonists. On a fast PC the game already runs at its top speed there, so you will notice it less.

## What it speeds up

- **Making maps:** plants, rock, ruins, rivers, lava, caves and rooms
- **Loading and saving:** saves are read in pieces and written in the background
- **Finding the way:** walking costs and walled-off places are remembered
- **Hauling, storage and bills:** full or distant storage is passed over, and stock is counted once
- **People and animals:** checks that can't have a new answer yet are skipped
- **Biome mods:** the plants of many added biomes, and the landforms of Geological Landforms
- **Making people:** names, traits, genes, skills, clothes and weapons are picked from tables, for raids, visitors and new maps
- **Fights and fires:** targets, light from fires, and smoke
- **Drawing:** parts of the map that didn't change are not drawn up again
- **Memory:** fewer throwaway objects, and most of an old game is let go when you leave it
- **Very big maps:** solid rock, empty tiles and the ground take much less memory
- **Turrets:** a turret with nobody in range doesn't search for a target

## How it works

The mod uses Harmony to change about 600 functions of the game. The main ideas:

- **Bitmaps instead of searches.** Questions such as "can anything grow here?" are stored as one bit per tile, so 64 tiles are answered with one look.
- **Work only where something changed.** Light, weather, walking costs and pictures are brought up to date from a list of changes, not by going over the whole map.
- **All processor cores where it is safe.** Large jobs, above all map making, are divided so that no two cores write to the same place.
- **Several numbers at a time.** Noise, distances and smoke use the processor's vector instructions (AVX2), with a slower way for processors that don't have them.
- **The same seed, the same map.** The random numbers for map making don't depend on how many cores the PC has.
- **Checked against the game.** Many of the faster answers can be compared with the game's own while it runs.

## Other mods

More than 100 mods are **compatible**. About 200 more are still **in testing**: their code was looked at, but they have not been played with for long enough. The [full list with links](COMPATIBILITY.md) has all of them.

A window at the main menu shows your mods in three colors: red (not tested or not compatible), yellow (in testing) and blue (compatible). The mod recognizes when another mod was updated since it was looked at, and then does not count it as compatible any more.

### Mods with work of their own

These mods get special treatment, so they run better together with this one. All of them are still in testing.

| Mod | What is done for it |
|---|---|
| [As above, So below II](https://steamcommunity.com/sharedfiles/filedetails/?id=3776015553) | Maps with many levels are made faster and take less memory. Ways between levels are found faster. Turrets only look at levels they can see, rain and snow show on every level, and workbenches use things from other levels. |
| [Vehicle Framework](https://steamcommunity.com/sharedfiles/filedetails/?id=3014915404) | The ways of vehicles take less memory: over 2 GB less on a 1000 x 1000 map with 50 kinds of vehicles. The ways are the same. |
| [VehicleRaid Framework](https://steamcommunity.com/sharedfiles/filedetails/?id=3667863988) | Less throwaway memory while a map is made |
| [Vehicle Map Framework](https://steamcommunity.com/sharedfiles/filedetails/?id=3426502333) | Checking who has reserved something is faster |
| [Combat Extended](https://steamcommunity.com/sharedfiles/filedetails/?id=3495749827) | Choosing targets is faster, and so is the start of the game |
| [Map Preview](https://steamcommunity.com/sharedfiles/filedetails/?id=2800857642) | Previews use the same fast parts as a real map |
| [Geological Landforms](https://steamcommunity.com/sharedfiles/filedetails/?id=2773943594) | Its landforms are made faster |
| [Biomes! Caverns](https://steamcommunity.com/sharedfiles/filedetails/?id=2969748433) | Mushrooms in the caves of new maps are placed faster |
| [Vanilla Landmarks Expanded](https://steamcommunity.com/sharedfiles/filedetails/?id=3656316229), [Alpha Biomes](https://steamcommunity.com/sharedfiles/filedetails/?id=1841354677) | Mountains of jadeite or chocolate are made faster |
| [Vanilla Factions Expanded - Empire](https://steamcommunity.com/sharedfiles/filedetails/?id=2938820380) | A search through all rooms of a new map is shorter |
| [\[LTO\] Colony Groups](https://steamcommunity.com/sharedfiles/filedetails/?id=2345493945) | Its groups are shown in the colonist bar instead of this mod's |

**Slow steps while playing are shortened:** [Integrated Implants](https://steamcommunity.com/sharedfiles/filedetails/?id=3223443793), [Milira Race](https://steamcommunity.com/sharedfiles/filedetails/?id=3256974620), [Pick Up And Haul - Continued](https://steamcommunity.com/sharedfiles/filedetails/?id=3526273433), [Mechanoid Repurposing](https://steamcommunity.com/sharedfiles/filedetails/?id=3799572082), [Big and Small - Framework](https://steamcommunity.com/sharedfiles/filedetails/?id=2925432336)

**Slow steps at the start are shortened:** [Adaptive Storage Framework](https://steamcommunity.com/sharedfiles/filedetails/?id=3033901359), [Custom Weapons Expanded](https://steamcommunity.com/sharedfiles/filedetails/?id=3560528949), [Alpha Implants](https://steamcommunity.com/sharedfiles/filedetails/?id=3275091331), [Armor Platform Framework](https://steamcommunity.com/sharedfiles/filedetails/?id=3793330491), [The Dead Man's Switch - Synthriada](https://steamcommunity.com/sharedfiles/filedetails/?id=3835512735), [Exosuit Framework](https://steamcommunity.com/sharedfiles/filedetails/?id=3352894993), [Character Editor](https://steamcommunity.com/sharedfiles/filedetails/?id=1874644848)

Most of this can be switched off in the settings. If a mod's code looks different than expected, it is left alone.

### For modders

Everything the mod knows about other mods is in [`ModCompat.cs`](Source/ModCompat.cs), in [`ModCompatPeople.cs`](Source/ModCompatPeople.cs) for new people and in [`ModCompatMaps.cs`](Source/ModCompatMaps.cs) for landforms. To add a mod, add its changes to the table there. A change that isn't in the table makes this mod keep out of that piece of the game. The shortened steps are in [`ModPlay.cs`](Source/ModPlay.cs), [`ModStarts.cs`](Source/ModStarts.cs) and [`ModStarts2.cs`](Source/ModStarts2.cs).

## What you will notice

- **People asleep in ancient caskets** are only made when a casket is opened or attacked, on maps over 500 x 500. **Before you remove the mod, click "Fill the ... caskets whose people are still asleep now" in its settings, wait for the message that all of them were filled, and save.** Without that their caskets are empty.
- **New people** are other people than without the mod, picked by the same rules and nearly the same chances. Their clothes are a little warmer and plainer. The parents of brothers and sisters among strangers are only a note in the save until one of them joins you.
- **Rescue:** somebody who found no way to a bed looks again after an in-game hour, or a few seconds after a wall or a rock went away. Your own orders always count at once.
- **Seeds give other maps.** With the mod, a seed gives the same map every time, but not exactly the map you would get without it.
- **The colonist bar changes from 30 colonists on.** Portraits become one button for each group. You can turn this off in the settings. If [LTO] Colony Groups is loaded, its groups are shown instead.
- **Only with As above, So below II:** a turret under a roof doesn't shoot at levels above it. Without this mod it sometimes could, through a gap next to the roof.
- **A "Performance benchmark" button on the main menu.** It does nothing until you click it.
- **Many settings.** Most parts of the mod can be switched off one by one.

## Not tested

- The newest parts in a real game: the changes to turrets, and rain, smoke and workbenches on very large maps, were so far only checked outside the game
- Playing for a long time together with many other mods
- Mods that are not on the [compatibility list](COMPATIBILITY.md)
- Playing without some of the expansions
- Average and older PCs
- Removing the mod from a running colony

## Installing from GitHub

1. Click **Code**, then **Download ZIP**, and unpack it.
2. Rename the unpacked folder to `WeveGoneToPlaid` and put it in RimWorld's `Mods` folder.
3. Install Harmony, then turn on Harmony and this mod in the game's mod list. Harmony goes first.

The mod itself is `1.7/Assemblies/WeveGoneToPlaid.dll`. It is built from the code in `Source`.

## Building it yourself

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download), RimWorld 1.7 and the Harmony mod. Run these from the top folder, with the paths of your own PC:

```
mkdir refs
dotnet run --project Tools/OpenGame -- "C:\Program Files (x86)\Steam\steamapps\common\RimWorld\Assembly-CSharp.dll" refs\Assembly-CSharp.dll Tools\OpenGame\members.txt
dotnet build Source -c Release -p:RimWorldDir="C:\Program Files (x86)\Steam\steamapps\common\RimWorld" -p:HarmonyDll="path\to\0Harmony.dll"
```

If the second command says STOPPED, your game is another version than the one this code was made for, and the mod can't be built for it.

That tool makes a copy of the game's main file in which the private parts the mod reads are visible to the compiler. **Never share that copy or anything else in `refs`:** it is RimWorld's own code. The `.gitignore` file keeps it out of the repository.

## Test it on your PC

The mod has a built-in benchmark. It builds the same test colony from the same seed, once without the mod's changes and once with them, and compares the two. It uses its own test games. A save that a test didn't make itself is never written over or deleted.

1. Turn on only Harmony and this mod, start the game and stay at the main menu.
2. Click **Performance benchmark** at the top left.
3. Set **Map size** to 250 and **Runs each way** to 1.
4. Click one of these. Each button says about how long it takes:
   - **Run the A/B benchmark:** making a new map, and playing a small colony
   - **Colony stress test A/B:** 25, 50, 100, 200 and 350 colonists. This is where the mod helps most. On a slower PC, change the colony test sizes to `25,50,100` first.
5. Leave the PC alone until a window says "Benchmark finished". Moving windows or watching a video changes the numbers.

The window shows the result. It is also saved here:

```
%USERPROFILE%\AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios\WeveGoneToPlaid\BenchmarkReport.txt
```

"The maps were NOT all the same" is normal when the mod is compared with the base game: a few plants stand in other places.

## Questions, feedback and problems

- **Questions, ideas, or how it runs on your PC:** write in [Discussions](https://github.com/Q-collateral/WEVEGONETOPLAID/discussions).
- **Something is broken:** open an [issue](https://github.com/Q-collateral/WEVEGONETOPLAID/issues/new/choose). The form asks for your mod list, what you were doing and the file `Player.log`.

You find the log here. Copy it before you start the game again, because each start writes over it:

```
%USERPROFILE%\AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios\Logs
```

**The log can contain the name of your Windows account.** Replace it before you post the file.

## Support my modding

I make free mods for games. If you like them, you can [support my modding on Ko-fi](https://ko-fi.com/q10137). It's entirely up to you, and everything stays free either way.

## License and credit

The mod is shared under the [Apache License 2.0](LICENSE). You may use it, change it and share it, also in your own mods. When you do, keep the license and the [NOTICE](NOTICE) file with it, and say which files you changed.

**Please also credit Q-collateral** on your mod's page and link back here.

The code is AI generated, and no copyright is claimed on the parts that can't have one.

This covers the mod's own code only, not RimWorld or Harmony.

## About RimWorld

RimWorld belongs to Ludeon Studios. This is an unofficial mod, and it isn't made or supported by them. You need your own copy of the game.
