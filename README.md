# Divided Realms Autopilot

![Autopilot for Divided Realms: it levels, raids and sells the loot. You watch.](images/banner.png)

An add-on for [Divided Realms](https://github.com/rambodolphin13/DividedRealms), the offline single-player
**Dark Age of Camelot (DAoC)** built on OpenDAoC. It plays your character for you: it hunts,
levels, raids bosses, runs the Master Level trials, sells the loot, and lets you watch.

It is a set of server scripts. **Nothing in the game client or in the Divided Realms program is changed**, and you can remove it
by deleting two folders.

> **For your own offline, single-player server.** It gives your character things a normal player doesn't have (always full power,
> water breathing, teleports to bosses). Don't use it on a server you share unless everyone there agrees.

<p>
<img src="images/medusa.jpg" width="49%" alt="Spell effects fill the hall as the message says that Medusa is dead">
<img src="images/raid.jpg" width="49%" alt="A Warlock in a green cloak with her raid in the Temple of Twilight">
</p>

*Trial 3.10 on autopilot: Medusa falls, and the raid afterwards.*

## What you need

- Windows and a working Divided Realms install. Start the game once without the autopilot first.
- Built and tested on **DR-dev-0.1q**. Other versions may work. If yours doesn't, see *Something is wrong* below.

## Install

1. **Close the game and stop the server.**
2. **Make a copy of your save:** copy the folder `runtime\data` in your Divided Realms folder to somewhere safe.
3. Download **[the autopilot (zip)](https://github.com/svergg/divided-realms-autopilot/archive/refs/heads/main.zip)**
   and unpack it.
4. In the unpacked folder double-click **`INSTALL AUTOPILOT.cmd`**. When it asks, paste the path of your Divided Realms
   folder (the one with `START DIVIDED REALMS.cmd` in it) and press Enter.
5. Start the game and log in. Type `/autopilot version`. It should answer with *Divided Realms Autopilot 4.0*.

**By hand instead:** copy `scripts\Autopilot` to `runtime\server\scripts\Autopilot`, and `autopilot-hot` to
`runtime\server\autopilot-hot`.

## First steps

| I want to... | Type |
|---|---|
| Level up while I watch | `/autopilot on` |
| Fight whatever I select, with my best spells | `/autopilot fight on` |
| Level a new character the ordinary way: quests, a group of helpers of his level, his own gear and training, long trips on dry land | `/autopilot quester on` / `off` |
| Run behind a Skald instead of riding: he leads, you press FOLLOW once | `/autopilot skald` (`off` = by horse) |
| Midgard: call only trolls as helpers | `/autopilot trolls on` / `off` |
| Raid bosses and trials by itself (level 50) | `/autopilot raider on` |
| RvR by itself (level 50): runs to enemy keeps and towers in New Frontiers with a group of 8, breaks the doors with a ram and takes them | `/autopilot rvr on` (`hunt`, `all`, `skip`, `size 8`, `off`) |
| Invites every gamebot of your realm without a guild into yours, also those that log in later | `/autopilot recruit on` / `off` |
| Stop everything | `/autopilot off` |

**All commands: [COMMANDS.md](COMMANDS.md).**

You can put any of them on your hotbar as a macro: `/macro RAID /autopilot raider on`

## On from the start

- **Power and endurance are always full**, for you and your companions. Off: `/autopilot regen off`
- **Water breathing is always on.** Off: `/autopilot regen breath off`
- **Your hotbar is kept up to date** with your newest spells. The game only reads the hotbar at login, so new spells show after you
  log out for about 15 seconds and back in. Off: `/autopilot bars off`

## Good to know

- **Raids travel light.** Changing zones with 40 companions can crash the game client, so the raid is sent home before a trip and
  a new one is called on arrival.
- The raider leaves out solo trials (companions can't help there) and most puzzle trials. If it gets stuck, it gives up and moves on.
- Best tested: Warlock, Bainshee and Animist. Other classes work by the same rules but have had less play. The Heretic's fight mode
  hasn't been tried in the game yet.
- Bringing your characters from other realms (`/autopilot toon`) is also untested in the game.

## Something is wrong

- **`/autopilot` isn't known:** the `scripts\Autopilot` folder is in the wrong place, or the server wasn't restarted.
- **"Not loaded":** open `runtime\server\logs\autopilot-hot.log`. It lists the compile errors, usually because your Divided Realms
  version is different.
- **It does something odd:** `runtime\server\logs\autopilot-events.log` says what it did and why. Please add the last lines when you
  open an issue.

Please report autopilot problems here, **not** to the Divided Realms project.

## Changing it

The files in `runtime\server\autopilot-hot` are plain C#. Save a change while the server runs and it is compiled and swapped in
within about 15 seconds. If it doesn't compile, the old version keeps running.

## Uninstall

Stop the server and delete `runtime\server\scripts\Autopilot` and `runtime\server\autopilot-hot`.

## Credits

This autopilot stands on the work of many people. Its scripts run inside their server and call their code: without them there would
be nothing to put on autopilot.

| Who | What it builds on |
|---|---|
| [rambodolphin13](https://github.com/rambodolphin13/DividedRealms) | **Divided Realms**, the game this add-on is for: the 1.130 world, the modern classes, companion raids, the Realm Exchange and the Master Level trials that the raider uses. The rule for which zones a realm may teleport to is copied from it |
| [shadowofze](https://github.com/chris4aker/OfflineDAoC-base-files) | **Offline DAoC**, which Divided Realms is built on: the gamebots, companions, launcher and tools (the original repository is closed; the link is chris4aker's copy of the releases) |
| [chris4aker](https://github.com/chris4aker/OfflineDAoC-LivingServer) | **Living Server**: realm raids, keep sieges, bot guilds and the living world |
| [OpenDAoC](https://github.com/OpenDAoC/OpenDAoC-Core) | The server underneath everything |
| [Dawn of Light](https://github.com/Dawn-of-Light/DOLSharp) | The original open-source DAoC server that OpenDAoC grew from |
| DaoC-Code-Bots | The player companions that were added to OpenDAoC |
| [stefanrows](https://github.com/stefanrows/OfflineDAoC), [Nikse77](https://github.com/Nikse77), [lometur](https://github.com/lometur) | Co-op, bot AI fixes and other work that is part of Divided Realms |
| [Eve of Darkness](https://github.com/Eve-of-Darkness/db-public) | Reference data used by Divided Realms |
| Players of the Camelot Herald, Freddyshouse, Uthgard, Eden and Phoenix communities | The class guides and forum posts behind the Bonedancer rotation and training plan |

The autopilot was directed and play-tested by [svergg](https://github.com/svergg) and written with Claude.

Is your work in here and your name missing? Please open an issue and it will be added.

## License

GPL-3.0, like the projects it builds on (see [LICENSE](LICENSE)). It comes with no warranty.

Dark Age of Camelot belongs to its owners. The icon numbers in `autopilot-hot/bars/classic-icons.tsv` come from the game client's own
spell list. This is a free fan project and is not affiliated with or endorsed by the game's owners or by any project above.
