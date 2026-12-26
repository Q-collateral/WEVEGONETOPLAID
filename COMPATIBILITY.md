# Mod compatibility

315 mods were looked at on 26 December 2026, for version 0.9.4 and RimWorld 1.7.5041. **314 of them should work together with this mod.** One has to wait: see below.

## How this was checked

1. All code of these mods was read by a program that lists every place where a mod changes the game: 9,800 changes.
2. Where a mod changes something that this mod does faster, that change was looked at one by one.
3. The answers are in three files of this mod: [`ModCompat.cs`](Source/ModCompat.cs), [`ModCompatPeople.cs`](Source/ModCompatPeople.cs) for new people and [`ModCompatMaps.cs`](Source/ModCompatMaps.cs) for landforms. They say for each change why it doesn't matter, or what is done so that it still works.
4. The 1,000 changes nearest to this mod's were put into the game's code together with this mod's changes, without the game running. Then plants, rocks, rooms, weather, drawing and storage were compared with the game's own way. Nothing was different. The 48 landforms of Geological Landforms and Biomes! Caverns and the plants of 39 added biomes were checked the same way. About 140 of the 1,000 changes can't run without the whole game, so those were only read.

**What wasn't done:** the 315 mods have not been played together with this version. A mod marked with * was played in one short test with an earlier version (156 mods, a colony of 150 people, 1,200 ticks and two raids).

This page is about this mod and one other mod at a time. It doesn't say that all of these mods work with each other.

## What happens with a mod that isn't here

If another mod changes a piece of the game that this mod does faster, and this mod doesn't know that change, this mod keeps out of that piece. The other mod works, and that piece is as fast as in the game.

## Has to wait

| Mod | Why |
|---|---|
| As above, So below II * | It puts up to 16 levels on top of each other. That needs work of its own. Until then, parts of this mod switch off beside it. |

## Works together, with a note

| Mod | Note |
|---|---|
| Achtung! * | Some short cuts in what people do each tick are off. Use this one or Achtung! Expanded, not both. |
| Achtung! Expanded | Some short cuts in what people do each tick are off. Use this one or Achtung!, not both. |
| Biomes! Caverns * | In caverns, beauty is asked of the game tile by tile. |
| Biomes! Framework * | Its own ore and cave plants are kept. Its islands and caverns are worked out by this mod, with the same result. |
| Biomes! Prehistoric * | Its choice of plants is kept. |
| Combat Extended * | Short cuts for wounds are left to the game, so its own changes count. |
| Field Tents * | On a map with a tent on it, rooms are put together the game's way. |
| Geological Landforms * | Its landforms are worked out on all cores, with the same result. Its roofs, ore and biome borders are kept. |
| Hospitality (Continued) * | Its rules for guest beds are asked. Guests and what they carry are left to the game. |
| Humanoid Alien Races * | New people are made by this mod, with the rules of each species. Species with genes of their own get those from the game. |
| Implant Salvage * | Its storage rule for bodies with implants is asked. |
| [LTO] Colony Groups * | Its groups are shown at the top of the screen, and the group buttons of this mod stay off. |
| Map Preview * | Previews are drawn the way they are without this mod. The real map gets everything. |
| ReGrowth 2 | Tiles near the view that can glitter in the cold are left to the game. |
| Replace Stuff * | Use this one or Replace Stuff - Continued, not both. |
| Replace Stuff - Continued | Use this one or Replace Stuff, not both. |
| Vanilla Furniture Expanded - Factory | Rot on its conveyors is counted. |
| Vehicle Framework * | Its second view, which follows a vehicle that takes off, is drawn too. |
| Vehicle Map Framework * | Its storage in vehicles is searched as well. The small maps in vehicles are drawn the game's way, and "carry something on the way" is left to the game. |

### Mods that change how new people are made

This mod still makes new people itself beside these mods. What they do before and after each step still runs, and their rules for each species are kept in this mod's tables. Only some people are left to the game, and only for the step in question: synthetic bodies, species with genes or skills of their own, some bosses, and bodies that can't wear everything. Vanilla Skills Expanded gives out the skills itself.

Outside the game, with Humanoid Alien Races and 34 more of these mods, one new person took about 0.8 thousandths of a second instead of 5.2. The people were of the same sorts as without this mod, except for small differences in clothes and relatives that this mod always makes.

- Alpha Genes
- Alpha Memes
- Armor Platform Framework *
- Big and Small - Framework *
- Combat Extended *
- Custom Weapons Expanded *
- Customize Weapon *
- Dark Ages : Beasts and Monsters
- EBSG Framework *
- Eccentric Tech - Foxy's Armory 2.0
- Exosuit Framework *
- Fortified Features Framework *
- Humanoid Alien Races *
- [MAP]机械族机械师 Mechanoid Mechanitor (1.7) *
- Tabula Rasa *
- The Dead Man's Switch - Synthetic Become Human
- The Dead Man's Switch - Synthriada *
- Thrumborn
- Vanilla Expanded Framework *
- Vanilla Psycasts Expanded *
- Vanilla Skills Expanded
- WVC - Xenotypes and Genes *
- Xenotype: Arcn *

## Works together, and changes some of the same game code

98 mods.

- Adaptive Storage Framework
- Advanced Mechanitor Implants/Equipment *
- Alpha Biomes *
- Alpha Books
- Alpha Genes
- Alpha Memes
- Altered Carbon 2: ReSleeved
- Ancot Library *
- Apex Mechanoids *
- Archotech Weaponry (Continued) *
- Armor Platform Framework *
- [AV] Framework *
- Better Map Sizes *
- Big and Small - Framework *
- Character Editor *
- Custom Weapons Expanded *
- Customize Weapon *
- Dark Ages : Beasts and Monsters
- [DG]More Door Variants
- Dubs Bad Hygiene *
- EBSG Framework *
- Eccentric Tech - Foxy's Armory 2.0
- Eeri Alien Race
- Emergency Force Field
- Exosuit Framework *
- Follow the Vein
- Fortified Features Framework *
- Gene Data Center
- Hemophage Warcasket
- Hospitality - Invite to Stay *
- Integrated Implants *
- Interaction Bubbles
- [MAP]机械族机械师 Mechanoid Mechanitor (1.7) *
- Mechanoid Hive Style *
- Mechanoid Repurposing *
- Mechanoid Upgrades *
- Medic Warcasket
- Medieval Overhaul *
- Milira Race *
- Milira Tech: Milian Modification *
- More Mechanoids (Continued) *
- More Phytokin Xenotypes *
- Overlord Warcasket
- [qsx] Insectoids: Lore Realized *
- ReBuild: Doors and Corners
- ReplaceLib *
- ReSplice: Charmweavers
- ReSplice: Core
- Rimsenal Xenotype Pack - Dioktri *
- RIMSPARTAN-II Augmentation Procedures(边缘斯巴达二期强化手术) *
- Roo's Minotaur Xenotype *
- Roo's Satyr Xenotype *
- RunAndGun - Continued *
- [sbz] Archotech Brain *
- Shipcracker Warcasket
- Tabula Rasa *
- The Dead Man's Switch *
- The Dead Man's Switch - Legion *
- The Dead Man's Switch - Power Armor Expanded *
- The Dead Man's Switch - Synthetic Become Human
- The Dead Man's Switch - Synthriada *
- The Dead Man's Switch-Assistance Combat Mech II
- The Relic - Digital Soul Chip
- Thrumborn
- Toxin Warcasket
- Unique Melee Weapons
- Unique Weapons Unbound
- Vanilla Anomaly Expanded - Insanity
- Vanilla Apparel Expanded — Accessories
- Vanilla Expanded Framework *
- Vanilla Fishing Expanded
- Vanilla Food Variety Expanded
- Vanilla Furniture Expanded - Security
- Vanilla Genetics Expanded
- Vanilla Gravship Expanded - Chapter 1
- Vanilla Gravship Expanded - Chapter 2
- Vanilla Ideology Expanded - Memes and Structures
- Vanilla Ideology Expanded - Splits and Schisms
- Vanilla Landmarks Expanded
- Vanilla Psycasts Expanded *
- Vanilla Psycasts Expanded - Puppeteer
- Vanilla Quests Expanded - Ancients
- Vanilla Quests Expanded - Drone Factory
- Vanilla Races Expanded - Highmate
- Vanilla Races Expanded - Hussar
- Vanilla Races Expanded - Insector
- Vanilla Races Expanded - Lycanthrope
- Vanilla Ranching Expanded
- Vanilla Skills Expanded
- Vanilla Social Interactions Expanded
- Vanilla Traits Expanded
- Vanilla Vehicles Expanded *
- Vanometric Generator
- Vehicle Physics *
- VehicleRaid Framework *
- WooTech Industries
- WVC - Xenotypes and Genes *
- Xenotype: Arcn *

## Works together, no shared game code found

197 mods.

- Advanced Mechanoids *
- Alpha Animals
- Alpha Animals Retextured
- Alpha Armoury
- Alpha Crafts
- Alpha Genes Facial Animation
- Alpha Implants *
- Alpha Mechs *
- Alpha Prefabs
- Alpha Props - Parks and Gardens
- Alpha Skills
- Ancient Mech Armors *
- Archotech Expanded Prosthetics *
- Archotech Genetics *
- Archotech+ (Continued) *
- Arsenal - Orbital Security *
- Arsenal - The Juggernaut
- [AV] Kosmian Xenotype *
- Beliar Xenotype *
- Big and Small - Genes & More *
- Big and Small - More Xenotypes *
- Big and Small - Races
- Big and Small - Unique Weapons
- Big and Small - Visible Pants Framework *
- Big and Small - Weapons
- Big and Small Furniture
- Biomes! Bees *
- Biomes! Core *
- Biomes! Fossils *
- Biomes! Islands *
- Biomes! Oasis *
- Biomes! Polluted Lands *
- Bionic modularity
- Biotech Mechanoid Retexture *
- Cash Register (Continued) *
- Colony Groups Hotkeys
- Combat Extended Armors
- Combat Extended Armory *
- Combat Extended Attachments *
- Combat Extended Guns
- Combat Extended Melee *
- Compatibility Patch for Integrated Implants and Bionic Modularity
- Crypto Bionics [Forked]
- Cyberpunk 2020 Traits and Backstories *
- D-FunctionalAmmunition Library
- Det's Xenotypes - Avaloi *
- Det's Xenotypes - Boglegs *
- Det's Xenotypes - Brawnum *
- Det's Xenotypes - Buzzers *
- Det's Xenotypes - Half-foot *
- Det's Xenotypes - Keshig *
- Det's Xenotypes - Stoneborn *
- Det's Xenotypes - Venators *
- Eccentric Tech - Core *
- Expanded Prosthetics and Organ Engineering - Forked *
- Faction - Orbiters *
- Fairy Xenotype *
- Features Gap Fix *
- Geist Xenotype *
- HALO - UNSC Faction [Continued] + All Patches
- Harmony
- Highborn Xenotype *
- Hospitality: Casino *
- Hospitality: Spa *
- Hospitality: Storefront *
- Hospitality: Vending machines *
- Impact Weaponry - Reloaded
- Integrated Implants - Crypto Bionics Modular Compatibility
- Integrated Implants - EPOE Modular Compatibility *
- Interaction Bubbles Performance Patch
- Kabouter Xenotype *
- Korg Xenotype *
- [KT] Drop Pod Retexture
- Machines of War
- Map Vehicles *
- Mechanitor's Weapons *
- Mechanoid Invaders
- Mechanoid Upgrades - Anomaly *
- Mechanoid Upgrades - Archotech *
- Mechlink Reinforcement *
- Medieval Adventures: Implants *
- Milira Race Gene Patch
- Mine Sight *
- More Archotech Implants *
- More Vanilla Biomes *
- Nephilim Xenotype Reborn *
- Odyssey Additions *
- Pesky's Bulwark Xenotype *
- Pesky's Petrikin Xenotype *
- Phase Weaponry
- Pick Up And Haul - Continued
- Psion Xenotype
- Psychic ♛ Implants *
- ReGrowth: Boiling
- ReGrowth: Extinct Animals
- Rimsenal - Augmented Vanilla Pack *
- Rimsenal - Security Pack *
- Rimsenal Faction Pack - Spacer *
- Rimsenal Xenotype Pack - Askbarn *
- Rimsenal Xenotype Pack - Harana *
- Rimsenal Xenotype Pack - Zohar *
- Roo's Faun Xenotype *
- [sbz] Mechanoid Bench *
- [sbz] Neat Storage
- Seraphim Xenotype Reborn *
- Smarter Construction
- Starlet Xenotype *
- Storage Priorities
- [SYR] Processor Framework - Legacy Edition *
- Technical map Vehicles
- Techwear *
- The Dead Man's Switch - Additional Upgrades
- The Dead Man's Switch - Advanced Rifles 2 *
- The Dead Man's Switch - AncientCorps *
- The Dead Man's Switch - Medium Caliber Multi-Purpose AutoCannon Program *
- The Dead Man's Switch - MobileDragoon *
- The Dead Man's Switch - Motorized *
- The Dead Man's Switch - Renegade Clan *
- The Dead Man's Switch - Synthetic *
- The Dead Man's Switch-AutoCannon Series II
- Utility Columns (Continued)
- Vachunter Pack
- VacSlipsuit *
- Van's Ogrok Xenotype *
- Vanilla Animals Expanded
- Vanilla Animals Expanded — Endangered
- Vanilla Animals Expanded — Royal Animals
- Vanilla Animals Expanded — Waste Animals
- Vanilla Apparel Expanded
- Vanilla Armour Expanded
- Vanilla Arsenal
- Vanilla Brewing Expanded
- Vanilla Brewing Expanded - Coffees and Teas
- Vanilla Chemfuel Expanded
- Vanilla Cooking Expanded
- Vanilla Cooking Expanded - Haute
- Vanilla Cooking Expanded - Stews
- Vanilla Cooking Expanded - Sushi
- Vanilla Fishing Expanded - Fishing Treasures AddOn
- Vanilla Furniture Expanded
- Vanilla Furniture Expanded - Architect
- Vanilla Furniture Expanded - Art
- Vanilla Furniture Expanded - Farming
- Vanilla Furniture Expanded - Medical Module
- Vanilla Furniture Expanded - Power
- Vanilla Furniture Expanded - Production
- Vanilla Furniture Expanded - Props and Decor
- Vanilla Furniture Expanded - Spacer Module
- Vanilla Helixien Gas Expanded
- Vanilla Ideology Expanded - Anima Theme
- Vanilla Ideology Expanded - Dryads
- Vanilla Ideology Expanded - Hats and Rags
- Vanilla Ideology Expanded - Icons and Symbols
- Vanilla Ideology Expanded - Relics and Artifacts
- Vanilla Ideology Expanded - Sophian Style
- Vanilla Nutrient Paste Expanded
- Vanilla Outposts Expanded
- Vanilla Persona Weapons Expanded
- Vanilla Plants Expanded
- Vanilla Plants Expanded - Flowers
- Vanilla Plants Expanded - More Plants
- Vanilla Plants Expanded - Mushrooms
- Vanilla Plants Expanded - Succulents
- Vanilla Psycasts Expanded - Hemosage
- Vanilla Psycasts Expanded - Runesmith
- Vanilla Quests Expanded - Cryptoforge
- Vanilla Quests Expanded - Deadlife
- Vanilla Quests Expanded - The Generator
- Vanilla Races Expanded - Archon
- Vanilla Races Expanded - Custom Icons
- Vanilla Races Expanded - Genie
- Vanilla Races Expanded - Phytokin *
- Vanilla Races Expanded - Pigskin
- Vanilla Races Expanded - Sanguophage
- Vanilla Races Expanded - Saurid
- Vanilla Races Expanded - Starjack *
- Vanilla Races Expanded - Waster
- Vanilla Recycling Expanded
- Vanilla Storytellers Expanded - Igor Invader (Continued) *
- Vanilla Vehicles Expanded - Tier 3 *
- Vanilla Vehicles Expanded - Upgrades *
- Vanilla Weapons Expanded
- Vanilla Weapons Expanded - Bioferrite
- Vanilla Weapons Expanded - Coilguns
- Vanilla Weapons Expanded - Frontier
- Vanilla Weapons Expanded - Grenades
- Vanilla Weapons Expanded - Heavy Weapons
- Vanilla Weapons Expanded - Laser
- Vanilla Weapons Expanded - Makeshift
- Vanilla Weapons Expanded - Non-Lethal
- Vanilla Weapons Expanded - Quickdraw
- Vanilla Weapons Expanded - Tribal
- Verse Xenotypes - Core Worlders
- VVE - Deconstructable Vehicles Junk *
- Wilhelm's Cybernetica Cohort
- World Feature Highlighter *
- ZeroCostImplants *

## Played with an earlier version, not looked at again

- Combat Extended Armors (Unofficial Patch)
- Combat Extended Guns (Unofficial Patch)
- Hospitality zh-pack

## Not tested

- Fast, Faster, Fastest Map Generation: it also speeds up map making, so use one or the other
- Every mod that is not on this page

## Found a problem?

Open an issue with the log file and your mod list. Please try once without this mod first, to see whether the problem goes away.
