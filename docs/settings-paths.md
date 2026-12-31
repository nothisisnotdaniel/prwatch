# The folder paths and the Claude program

The factory roots and the `claude` program change only with a command on the worker's machine. A page that could name
them could make the worker start another program, so the page shows the three values as text beside the command, and the
worker refuses every settings change that names one.

## The command

From `PRWatch/` on the worker's machine, after an install:

```
scripts/launch-agent.sh paths [--claude-root <folder>|none] [--game-root <folder>|none] [--claude-program <file>|none]
```

The script passes the options, each as one argument, to the installed worker: `PRWatch.Worker` of a release install,
else `dotnet PRWatch.Worker.dll`. It refuses a data folder or `server` folder that is a symlink. Without the script run
`PRWatch.Worker paths …` in the app folder; the worker also takes `--TokenFile`, whose folder is the data folder. A
worker from before this command doesn't know it: update PRWatch first.

On Windows run `PRWatch.Worker.exe paths` ([Windows](windows.md)). There it also takes `--python-program`, `--git-program`
and `--gh-program` (`<file>` or `none`), with the same question, checks and exit codes; on the Mac these are unknown options.
A program inside a factory root or behind a link is refused, also when the root is what changes.
`--game-root` with a folder exits 1 with "The Game Factory doesn't work on Windows yet." and changes nothing.

1. Each new path is checked with the worker's own rules (`SettingsRules.IsFactoryRoot`, `IsExecutable`) and must have no
   control or format character and no line or paragraph separator, which could make it look different from what it is.
   A refused path is named by its option. `none` removes a path. Every `/` at the end of a folder is left out, so the
   same folder with one is no change.
2. The command shows the old and the new value of each path that would change (such a character in an old one as `?`)
   and what else changes, then asks `[y/N]`. Only `y`, `Y` or `yes` saves.
3. It reads the file again under the lock. If a path that it showed as old has changed meanwhile, it saves nothing and
   says to run it again. Otherwise it changes only what it showed; every other setting stays as the file has it then.

What else changes with a new folder: that root's `autoMergeTrusted` goes off, and chosen projects or a reviewer mode that
the folder doesn't have go back to every project or the default mode.

| Exit code | When |
|---|---|
| 0 | saved, or the paths are set already (nothing is asked) |
| 1 | a refused path, no `y`, the settings changed meanwhile, the lock or the save failed, or a refusal below |
| 2 | an unknown, repeated or missing option, or one without a value |

It also refuses:

- removing the Claude program or the last root while watching is on: switch watching off first (on Windows only the Claude
  root counts, because nothing starts the Claude program there yet);
- a settings file that is a link, no JSON or has a fault other than the paths given in the same call;
- a missing settings file without `--claude-root`, because the installer's `--FactoryRoot` counts only while there is no
  file.

`PathsCommand` holds all of this. It opens no connection and starts nothing.

## What a page may change

`WorkerLink` decides by where the change came from. `PageConnection` takes that from the connection, never from the
message; a change without an origin counts as remote.

Once a device is registered on the worker's machine, every change needs Face ID, on both kinds of page
([Signed settings](face-id-devices.md#signed-settings)). The table is for an unsigned change before that; the first row
counts for a signed change from any page too. A signed change may hold everything else.

| Page server | Body | Answer |
|---|---|---|
| on this machine | names `claudePath` or a root's `path` (on Windows also `pythonPath`, `gitPath` or `ghPath`), whatever its value and whatever is beside it | `409 paths_only_on_machine` |
| on this machine | anything else | checked and saved as below |
| on another machine | exactly `{"enabled":false}` | saved |
| on another machine | anything else, `{"enabled":true}` and no JSON included | `409 remote_settings` |

So before the first device PRWatch is switched on again after a remote switch-off only on the page of the worker's own
machine (after `PRWatch.Worker disconnect`), or with Face ID once a device is registered.

## The settings file

On Windows the lock is `LockFileEx`, and a settings file or lock that another user owns or may open is refused like a link.

The worker and the command share `prwatch-settings.json` in the data folder. Every save holds an exclusive lock (`flock`)
on `.prwatch-settings.lock` beside it (`0600`, opened without following a link, never deleted; the system frees the lock
when a process dies), reads the file again and writes atomically. After 5 s without the lock nothing is written:
`500 save_failed`, or a fixed text from the command.

`SettingsFile.Read` tells five kinds apart:

| File | A page change | The look every 5 s |
|---|---|---|
| valid | applied to the file's values | used if its values differ from those in memory |
| stale: its only faults are stored paths that are no longer valid, for example on a volume that isn't mounted | a switch-off changes only `enabled` in the file; any other gets `400 invalid_settings` with the path's field | ignored |
| missing | applied to the settings in memory | ignored |
| unusable: no JSON, or any other fault | applied to the settings in memory; the save replaces the file | ignored |
| a link | `500 save_failed` | ignored |

- `{"enabled":false}` is saved without the other checks, so PRWatch can be switched off also when a stored path, project
  or reviewer mode is gone.
- A worker that starts on a stale, unusable or linked file uses the defaults, with watching off, and the status shows
  `settings_unreadable`. That error goes when a valid file is saved or taken up. A stale file is taken up on its own once
  the folder is there again.
- Taking a file up works like a saved change: `SettingsStore.Changed` is raised and the login state is reset. A review
  that is running finishes with the program it started with.
- A file of the old shape (one root, no `roots`) is migrated to `roots.claude` when the worker starts.

## The tests

`PathsCommandTests` (the command, alone and beside a store), `SettingsTests` (each kind of file), `WorkerLinkTests` and
`SignedTapTests` (both origins), `FaceIdSettingsTests` (signed changes), `ScriptTests` (the script's block, with a
stand-in worker and a temporary `HOME`) and `TwoProgramsTests` (the real command beside a running worker).
