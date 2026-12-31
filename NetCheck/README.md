# NetCheck

NetCheck is a static analysis tool for UnrealScript. It finds code that works offline but not online, e.g. variables that are missing from the replication block, functions that lost their `simulated` keyword, and effects that only spawn on the server.

It can also find some common mistakes that are not related to replication (`--code`), and the source lines of script warnings in a game log (`--log`).

You can use NetCheck in:

- UE Explorer: open a package and select Tools > Check Networking (Ctrl+Shift+N). You can also right click a class.
- VS Code: use the extension in `Tools/NetCheck` of our UT2004 repository. It checks your code while you type.
- The command line: run `dotnet build -c Release` in this folder to build `bin\Release\net48\netcheck.exe`.

```
netcheck MyMod --base C:\UT2004Source
netcheck MyMod\Classes\MyGun.uc --explain MyGun.Charge
```

`MyMod` is a folder that contains `Classes\*.uc`. `--base` is the folder with the stock source (Core, Engine, etc.). You don't need this option if the stock source is next to your package. NetCheck misses most problems if it cannot find the parent classes.

`--explain CLASS.NAME` lists every line that uses a variable or calls a function, and who can reach it: the dedicated server, the listen server host, the owning client, or all clients.

Other options:

- `--with FOLDER`: Also reads a package that uses yours, e.g. the one with your HUD. NetCheck does not report problems in this package.
- `--code`: Enables the checks that are not related to replication. Use `--only-code` to disable all other checks.
- `--rule NAME`: Only runs a single check. See the list below.
- `--no-hints`: Hides the less reliable findings.
- `--json`: Prints the findings as JSON. Use `--stdin FILE.uc` to read the contents of that file from stdin.

NetCheck returns exit code 1 if it found any problems other than hints, and 2 if it failed to run.

To suppress a finding, add `// netcheck: ok` to the end of the line or to a separate comment on the line above.

## Checks

| Name | Description |
|---|---|
| `needs-replication` | The server sets a variable that clients use, but it is never replicated |
| `needs-server-function` | Only the owning client sets a variable that the server uses too |
| `not-in-block` | A `ServerX()` or `ClientX()` function without a replication statement |
| `call-does-nothing` | A client calls a function that is neither simulated nor replicated |
| `lost-simulated` | The function is simulated in the parent class but not in this class, so clients run neither version |
| `needs-simulated` | A function is replicated to clients, but clients skip it because it is not simulated |
| `exec-does-nothing` | An exec function in a weapon that never reaches the server |
| `effect-only-on-server` | Only the server spawns the effect, and it is not replicated |
| `spawns-twice` | Clients spawn the actor and also receive the replicated one |
| `no-game-on-clients` | Code that uses `Level.Game` on a client |
| `no-local-player` | Code that uses `GetLocalPlayerController()` on a dedicated server |
| `no-return-value` | Code that uses the return value of a replicated function |
| `no-owner` | A server function in an actor that is not owned by a player |
| `never-sent` | A replication block in an actor with `RemoteRole=ROLE_None` |
| `wrong-way` | A variable that should replicate from the client to the server |
| `dynamic-array` | A dynamic array in the replication block |
| `array-parameter` | A replicated function with an array parameter |
| `function-condition` | A function with a condition such as `bNetOwner` |
| `no-netnotify` | `PostNetReceive()` without `bNetNotify` |
| `too-early` | Code that uses a replicated variable in `PostBeginPlay()`, i.e. before it is received |
| `rounded-vector` | A direction stored in a replicated vector. The engine rounds the components to integers |
| `struct-member` | Code that changes a single member of a replicated struct |
| `zero-config` | A replicated config variable that is 0 or False on the server |
| `initial-only` | Code that changes a `bNetInitial` variable later on |
| `not-an-actor` | A replication block in a class that is not an actor |
| `owner-misses-sound` | `PlayOwnedSound()` in server-only code. This skips the owner of the weapon |
| `runs-twice` | `PostBeginPlay()` and `PostNetBeginPlay()` both spawn the same actors on clients |
| `counts-apart` | Both sides update a counter independently, but only the server applies some of the changes |
| `pawn-timer` | A `Timer()` in a pawn. This does not run for other players' pawns on clients |
| `not-in-packages` | Clients do not download this package |

These checks require `--code`:

| Name | Description |
|---|---|
| `cut-chain` | A mutator or game rule that does not call `Super`, which breaks all mutators or rules after it |
| `missing-super` | A function such as `Destroyed()` that does not call the parent version |
| `slow-every-frame` | Code that iterates over all actors or loads objects by name every frame |
| `dead-exec` | An exec function in a class the console never searches |
| `endless-loop` | A loop without a latent function in state code, or a loop that never ends |
| `default-value` | A value in the defaultproperties that UCC reads incorrectly without printing a warning |

## Log reader

```
netcheck --log C:\UT2004\System\UT2004.log
netcheck --source C:\UT2004\System\XGame.u xPawn
```

Script warnings only contain a bytecode offset, e.g. `(Function XGame.xPawn.Tick:01A4) Accessed None 'Weapon'`. The log reader converts these offsets to a file name and a line number, and shows which expression was None. It searches for the packages next to the log. You can use `--packages FOLDER` to add other folders. It reads the source from the .uc files if they are available (see `--base`), and otherwise uses the source UCC stores in the package. `--source` prints that source.

The package must be the same one that wrote the log. If you have rebuilt it in the meantime, the log reader prints a message instead of a line number. You can edit the .uc files, though.

We compared the log reader with `Tools/ScriptWhere` in our UT2004 repository, which was tested on a real server. The results are identical for 3,668 locations in the UT2004 and Killing Floor packages.

## Known limitations

NetCheck only sees the script code. It does not know what the native code does with a variable, which properties were changed in the editor, or if a class is still in use.

We manually verified 164 random findings in UT2004, KFMod254, Ballistic Weapons, Red Orchestra, Darkest Hour and several weapon ports:

| | Real problems | Correct, but harmless | False positives |
|---|---|---|---|
| Warnings (84) | 25 | 48 | 11 |
| Hints (80) | 5 | 50 | 25 |

We have fixed many of the false positives since then, but you should still verify each finding and each suggested fix before you change your code.

NetCheck also misses some problems. When we removed variables from the stock replication blocks one at a time, it detected 185 of 304. Many of the others are only used in native code.

NetCheck was made for UT2004, Killing Floor and Red Orchestra. It can also read UT99, Unreal, Unreal II and UT3 packages, but we have not tested the checks in those games.

We tested the replication checks in the game with a dedicated server and a client. See `Tools/NetCheck/tests/test_proof.py` in our UT2004 repository.
