# Windows

PRWatch builds and runs on Windows x64 from source, for a Claude factory on the same PC. It shows the factory's open pull
requests. Reviews, taps, the Game Factory, a page on another machine, an installer and updates don't work there yet; the
page says "Reviews and actions don't work on Windows yet."

## What you need

- The .NET 10 SDK, Python 3 (64-bit), Git for Windows and the GitHub CLI, logged in (`gh auth status`).
- The factory's folder with `factory/tools/job.py`, on a drive with a letter.
- A classic personal access token from GitHub with only the `read:packages` scope, for the library RoomKit.

## Build

Run these steps in PowerShell as yourself, not as administrator: files that an administrator makes belong to the
administrators, and PRWatch refuses them. Start in PRWatch's folder.

1. Restore the packages. The first line asks for the token without showing it. The token is set for this one
   `dotnet restore` only and removed afterwards, also when the restore fails. `--disable-build-servers` keeps a build
   process with the token in its variables from staying behind. Never write the token to a file in this folder, and
   never set it for your whole account (`setx`, a PowerShell profile).

   ```powershell
   $secret = Read-Host -AsSecureString "Token with only read:packages"
   $user = Read-Host "GitHub user name"
   try {
       $plain = [System.Net.NetworkCredential]::new("", $secret).Password
       $env:NuGetPackageSourceCredentials_github = "Username=$user;Password=$plain"
       dotnet restore --disable-build-servers
   } finally {
       Remove-Item Env:NuGetPackageSourceCredentials_github -ErrorAction SilentlyContinue
       Remove-Variable plain, secret -ErrorAction SilentlyContinue
   }
   ```

2. Check the restored RoomKit package against `roomkit.sha256`. A package that differs is removed, so no build uses it.
   Go on only after "RoomKit is the expected package."

   ```powershell
   $hash, $file = (Get-Content roomkit.sha256 -TotalCount 1) -split "\s+"
   $version = $file -replace "^RoomKit\.|\.nupkg$", ""
   $packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { "$HOME\.nuget\packages" }
   $folder = Join-Path $packages "roomkit\$version"
   $found = (Get-FileHash "$folder\roomkit.$version.nupkg" -Algorithm SHA256 -ErrorAction SilentlyContinue).Hash
   if ($hash -and $found -eq $hash) {
       "RoomKit is the expected package."
   } else {
       Remove-Item $folder -Recurse -Force -ErrorAction SilentlyContinue
       "Stop: RoomKit is missing or not the expected package."
   }
   ```

3. Build. This needs no token.

   ```powershell
   dotnet build --no-restore
   ```

Do steps 1 and 2 again after a RoomKit version bump.

## Start

Set the factory's folder once. The command shows the old and the new value and asks before it saves:

```powershell
.\src\PRWatch\bin\Debug\net10.0\PRWatch.Worker.exe paths --claude-root "C:\path\to\factory"
```

Start PRWatch. This one command starts the page and the worker, and Ctrl+C ends both:

```powershell
.\src\PRWatch\bin\Debug\net10.0\PRWatch.exe
```

Open `http://127.0.0.1:8101` on the same PC. The page asks for the access token; show it with the command below, not with
the one the page names, which is for the Mac. Then switch watching on in Settings.

```powershell
.\src\PRWatch\bin\Debug\net10.0\PRWatch.exe token
```

The page server listens only on this PC, and `PRWatch.Worker.exe connect` is refused.

A settings file copied from another machine that switches watching on with only a Game Factory root counts as faulty as
a whole: the page says that the settings file can't be used, not that the Game Factory doesn't work here.

## Where python, git and gh are looked up

| Program | Usual folders, in this order |
|---|---|
| `python.exe` | `%LOCALAPPDATA%\Programs\Python\Python3*`, `%LOCALAPPDATA%\Python\pythoncore-3.*`, `Python3*` in Program Files; the newest version first |
| `git.exe` | `Git\cmd` in Program Files, `%LOCALAPPDATA%\Programs\Git\cmd` |
| `gh.exe` | `GitHub CLI` in Program Files, `%LOCALAPPDATA%\Programs\GitHub CLI` |

Windows itself names these folders, not a variable. A program that is only on your `PATH`, directly below `C:\` or in
`WindowsApps` (the Store's stand-ins) is never started. When one is missing, no poll starts and the page names it and its
option. Set another place with:

```powershell
.\src\PRWatch\bin\Debug\net10.0\PRWatch.Worker.exe paths --python-program D:\Tools\Python\python.exe
```

| Option | File name |
|---|---|
| `--python-program <file>` | `python.exe` or `python3.exe` |
| `--git-program <file>` | `git.exe` |
| `--gh-program <file>` | `gh.exe` |

The value is a full path with its drive to a file of its own; neither the file nor a folder on the way to it may be a link
or junction (for Scoop, name the version's folder, not `current`). A program inside a factory root is refused, since a job
can replace files there. `none` goes back to the usual folders. Every poll checks this again: a set program that is gone,
behind a link or in a root counts as missing. [Folder paths](settings-paths.md) has the rest of the command.

## How it is protected

For whoever changes the code; each rule stands in for one of the Mac's.

- **System:** `HostSystem` says what PRWatch offers on a system and is injected, so tests on either system show both.
- **Child programs:** the worker gets only `ChildEnvironment.WindowsVariables` and the system folder as `PATH`. The poll
  gets the same variables, `PATHEXT=.EXE`, `PYTHONUTF8=1` and a `PATH` of the folders of git and gh and the system folder
  (`WindowsPrograms`, `PollRunner`). Its working folder is the system folder, never a factory root: `job.py` calls plain
  `git`, and Windows looks for that in the working folder too.
- **Ending:** the worker puts itself into a job object that ends every process in it when the worker is gone, before it
  connects or starts anything; without it the worker exits. The page server puts the worker into a second one, so a page
  server that is killed takes all of them along (`WindowsJob`).
- **Files:** the data folder and each file in it belong to the user, and their access list allows nobody else. One with
  another owner or wider access is refused: not read, not overwritten, not repaired. Files are opened relative to the
  handle of their folder, a symbolic link or junction is opened as itself and refused, and every check asks the opened
  handle (`WindowsFiles`). A check that can't be made counts as refused.
- **Program files:** `WindowsPrograms` opens a program folder by folder without following a link. It compares the path
  that Windows gives for the open file with that of each factory root, in `paths` and at every poll.
- **Roots:** a factory root needs a drive letter; a network path (`\\server\share`) is no root.
- **Other machines:** the worker never looks for a page address file, so one copied from a Mac has no effect.
- **Settings lock:** `LockFileEx` in place of `flock`.
- **Reviews:** the worker itself refuses every tap and starts no check, label claim or `claude`, whatever the page shows.

## Tests on two systems

CI builds and tests on macOS and Windows; a failure in either makes the run red. A test that can't run on a system is
skipped with a reason from `SkipReasons` through an attribute of `PlatformFacts.cs`, for example
`[NotWindowsFact(SkipReasons.UnixFiles)]`. It never returns early, which would count as passed (`PlatformSkipTests`).
`WindowsTwoProgramsTests` runs the start command above with a test factory.

In a Windows test, write files into the data folder with `PrivateFolder`, not `File.WriteAllText`: GitHub's machine runs
as an administrator, so a plain file belongs to the administrators and is refused. Delete a junction on its own
(`Directory.Delete(path, recursive: false)`) before its parent: .NET's recursive delete fails on one.
