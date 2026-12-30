# NetCheck

Reads UnrealScript and tells you what works offline but won't work online. You forgot to put a variable in the replication block, a function lost its `simulated`, only the server spawns the explosion, things like that.

It also knows a few mistakes that have nothing to do with online play (`--code`), and it finds the source line of the warnings in a game's log (`--log`).

You can use it in three places:

- In UE Explorer, open a package and pick Tools > Check Networking (Ctrl+Shift+N). Right click on a class has it too.
- In VS Code, with the extension from `Tools/NetCheck` of our UT2004 repo. It checks while you type, and has the other two in it as well.
- On the command line, that's this folder. `dotnet build -c Release` makes `bin\Release\net48\netcheck.exe`.

```
netcheck MyMod --base C:\UT2004Source
netcheck MyMod\Classes\MyGun.uc --explain MyGun.Charge
```

`MyMod` is a folder with `Classes\*.uc` in it. `--base` is the folder with the stock source (Core, Engine and so on). It finds that by itself if it's next to your package. Don't skip it, without the parent classes it misses most problems.

`--explain CLASS.NAME` lists every line that uses a variable or calls a function and who gets there: the dedicated server, a player who hosts, the client of the player who owns it, or everybody. Handy when you don't believe what it says.

The other options:

- `--with FOLDER`: another package that uses yours, like the one with your HUD. It gets read, but not reported on.
- `--code`: the other mistakes too. `--only-code` finds just those.
- `--rule NAME`: only this one, see the list below.
- `--no-hints`: only the ones it's surer about.
- `--json`: for editors. `--stdin FILE.uc` reads that file's text from stdin.

Exit code 1 means it found something that's more than a hint, 2 that it couldn't run.

Put `// netcheck: ok` at the end of a line, or in a comment of its own above it, and it stops reporting that line.

## What it finds

| Name | What's wrong |
|---|---|
| `needs-replication` | The server sets a variable and clients use it, but it's never sent |
| `needs-server-function` | Only the player's own game sets it, and the server uses it too |
| `not-in-block` | `ServerDoThis()` or `ClientDoThat()` that isn't in a replication block |
| `call-does-nothing` | A client calls a function that isn't simulated or replicated |
| `lost-simulated` | Simulated in the parent class but not here, so clients run neither of them |
| `needs-simulated` | A function gets sent to the client, but it isn't simulated and the client skips it |
| `exec-does-nothing` | An exec function in a gun that never gets to the server |
| `effect-only-on-server` | Only the server spawns the effect and it's never sent |
| `spawns-twice` | Clients spawn it and get the server's one too |
| `no-game-on-clients` | `Level.Game` on a client |
| `no-local-player` | `GetLocalPlayerController()` on a dedicated server |
| `no-return-value` | Uses what a replicated function returns |
| `no-owner` | Sends a function to the server from an actor that no player owns |
| `never-sent` | A replication block in an actor with `RemoteRole=ROLE_None` |
| `wrong-way` | A variable that should go from the client to the server |
| `dynamic-array` | A dynamic array in the replication block |
| `array-parameter` | An array as parameter of a replicated function |
| `function-condition` | Something like `bNetOwner` in the condition of a function |
| `no-netnotify` | `PostNetReceive()` without `bNetNotify` |
| `too-early` | Uses a replicated variable in `PostBeginPlay()`, it comes in later |
| `rounded-vector` | A direction in a vector, those arrive as whole numbers |
| `struct-member` | Changes one part of a replicated struct |
| `zero-config` | A replicated config variable that's 0 or False on the server |
| `initial-only` | Changes a `bNetInitial` variable later on |
| `not-an-actor` | A replication block in something that isn't an actor |
| `owner-misses-sound` | `PlayOwnedSound()` that only the server gets to. It skips the player who holds the gun |
| `runs-twice` | `PostBeginPlay()` and `PostNetBeginPlay()` both spawn the same things on clients |
| `counts-apart` | Both sides keep count of something, and then only the server changes it |
| `pawn-timer` | A `Timer()` of other players' pawns, it doesn't run on clients |
| `not-in-packages` | Clients don't download this package |

With `--code` it finds these too:

| Name | What's wrong |
|---|---|
| `cut-chain` | A mutator or game rule that doesn't call `Super`, so all the ones after it stop working |
| `missing-super` | Replaces a function like `Destroyed()` without calling the parent's |
| `slow-every-frame` | Goes through all actors, or loads something by name, every frame |
| `dead-exec` | An exec function in a class that the console never asks |
| `endless-loop` | A loop in state code that never sleeps, or one that can't end |
| `default-value` | A value in the defaultproperties that UCC reads wrong without saying so |

## Reading a log

```
netcheck --log C:\UT2004\System\UT2004.log
netcheck --source C:\UT2004\System\XGame.u xPawn
```

The log says `(Function XGame.xPawn.Tick:01A4) Accessed None 'Weapon'`. This finds the piece of code at 01A4 and looks it up in the source, so you get the file and line, and what was None. It finds the packages next to the log, `--packages FOLDER` adds a folder. The source comes from the .uc files if you have them (`--base` says where they are) and else from the package, UCC puts a copy in there. `--source` shows that copy.

It has to be the same package that wrote the log. If it was built again since, it tells you and gives no line. The source can be newer, it looks for the line in there.

On 3,668 places in the packages of UT2004 and Killing Floor it gives the same lines as `Tools/ScriptWhere` in our UT2004 repo, which was tested on a real server.

## How far you can trust it

It works from the code alone. It doesn't know what C++ does with a variable, what a mapper set in the editor, or that nobody uses that gun anymore.

164 random results got checked against the code, from UT2004, KFMod254, Ballistic Weapons, Red Orchestra, Darkest Hour and a pile of ported weapons. Of the 84 it's surer about, 25 were real problems, 48 were true but nobody would notice, and 11 were wrong. Of the 80 hints, 5 were real, 50 harmless and 25 wrong. A good part of the wrong ones is fixed since then, but read what it says before you change something. That goes for the suggested fix too.

It's made for UT2004, Killing Floor and Red Orchestra. UT99, Unreal, Unreal II and UT3 packages work as well, but the rules weren't tried in those games.

It misses things too. With variables taken out of the stock replication blocks one at a time, it noticed 185 of 304. A lot of the rest only matter to C++ code, so you can't see them in the script.

The rules were also tried in a real game, a dedicated server with a client. That test is `Tools/NetCheck/tests/test_proof.py` in the UT2004 repo.
