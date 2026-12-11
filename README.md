# Rental Co-op (0.2.0)

A BepInEx 5 mod that lets two or more people play through Rental together, and adds save states to the game. Every player is their own Umi; the story, the items and the monster are shared.

## Install

Every player needs the same version of the mod.

1. Install BepInEx 5 (Mono, x64) for Rental. If you use Rai Pal, installing any Unity mod on Rental (for example Everyone) already does this.
2. Download the latest zip from the [Releases page](https://github.com/puppygirlstink/rentalcoop/releases) and unzip it, then copy the `RentalCoop` folder (containing `RentalCoop.dll`) into `BepInEx/plugins/`.
   With Rai Pal that is `%APPDATA%\raicuparta\rai-pal\data\installed-mods\<number>\bepinex\BepInEx\plugins\`.
3. Start the game. A line at the bottom of the screen lists the keys: F6 menu, F5 quick save, F9 quick load.

## Play

Press **F6** to open the menu.

- **Host with Steam**: opens a friends-only Steam lobby. Use "Invite friends..." in the menu. Friends accept the invite (or use Join Game on you in their friends list) while Rental is running with the mod.
- **Host direct connection**: listens on TCP port 27420 (change it in `BepInEx/config/rentalcoop.cfg`). Friends type `your-address:27420` and press Join. Works on a LAN, over a VPN such as Tailscale or Hamachi, or with the port forwarded.

Players who join are brought into the host's world as it is at that moment.

## Save states

Rental has no saving of its own. The mod adds it, in single player and in co-op.

- **F5** quick saves, **F9** quick loads. The F6 menu also has four numbered slots.
- A save holds the area, the story flags, which objects are present, visible and usable, the items found, the monster's timer, the camera and where Umi stands.
- You cannot save during a conversation, while the monster is out, or in the menus and endings.
- In co-op only the host can load, and everyone loads with them.
- Saves are files in `BepInEx/config/RentalCoop-saves`. The keys can be changed in `BepInEx/config/rentalcoop.cfg`.

## What is shared

- Other players appear as Umi, with walking animation, facial expressions and a name tag.
- Moving between areas: when one player goes through a door to another area, everyone goes.
- Story progress (the dialogue system's flags), so an item picked up or a conversation finished by one player counts for all.
- World changes made by dialogue (objects taken, characters appearing or leaving) and the ritual objects placed in the shrine.
- The monster: only the host's timer summons it, and it appears for everyone at the same moment and place.
- The ending cutscene starts for everyone.

## What stays personal

- Dialogue text and choices are shown only to the player who started the conversation.
- Hiding spots, camera angles, sounds and the interaction prompt.
- The menus before the game starts (language, title screen).

## Known limits

- If the host leaves, the session ends.
- Players can walk through each other.
- If two players are in the same conversation at the same time, each sees it through on their own; its effects are applied once.
- A player who is in the middle of a conversation when the group changes area is pulled along and the conversation is cut off.
- Running Everyone at the same time works, but you will see both its avatar and the co-op Umi for the same friend.

## Build

Needs the .NET 8 SDK.

```
dotnet build RentalCoop.csproj -c Release -p:GameDir="<Rental install folder>" -p:BepInExCore="<BepInEx/core folder>"
```

The output is `bin/Release/RentalCoop.dll`.

## How it works

Rental keeps its story in Yarn Spinner. The mod patches three places with Harmony and mirrors them between players: `GameManager.TransitionToScene` (area changes), the variable store's `SetValue` (story flags), and `DialogueRunner.HandleCommand` (the dialogue commands that change the world, listed in `World.WorldCommands`). Interactions that change the world without a dialogue command are mirrored by object path. A save state (`SaveStates.cs`) is a snapshot of the story flags plus the active/enabled state of every scene object; loading reloads the scene and re-applies it, and the same snapshot is what a joining player receives. The host relays all messages and is the only one whose `BeastManager` timer runs.

`src/Dev.cs` has environment-variable switches used for testing: a scene/dialogue dump, a scripted two-instance sync check and a save/load round trip.
