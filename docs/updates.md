# Updates block

The Settings panel has its own Updates block below the settings form (`#updates` in `index.html`). It shows the
installed release, the auto-update switch, the channel and interval selects, when the updater last checked, when
the next check is due and the last update result. Every text on it is a fixed text from `UpdateTexts` or
`UpdateFailedReasons` in `app.js`, set through `textContent`.

## Controls

The page loads RoomKit's `GET /api/update` (`current`, `autoUpdate`, `channel`, `updateInterval`, ...). `current`
`dev` shows a development build; a version shows "Installed: PRWatch <version>". When RoomKit refused its
`settings.json` (any of the three values null), the controls stay hidden and "Can't read the update setting."
shows instead.

- "Install updates automatically" (`#auto-update`, `role="switch"`).
- Channel (`#update-channel`): `stable` or `develop` (prereleases).
- Check for updates (`#update-interval`): every 30, 60, 120, 360 or 720 minutes.

Each control saves on change with RoomKit's `POST /api/update/settings` and a body that names only that control
(`{"autoUpdate":true}`, `{"channel":"develop"}`, `{"updateInterval":120}`). A non-OK answer, a failed fetch or an
answer with another value puts the control back to its saved value and shows that control's own fixed text
("Can't change the update setting. Try again.", "... update channel ...", "... update interval ..."). PRWatch never
writes `settings.json` itself; only RoomKit's route does, in the form `scripts/updater.sh` reads
(`{"autoUpdate":B,"channel":"C","updateInterval":N}` and a line break, 0600).

## What an update brings

A release holds both programs, `PRWatch` and `PRWatch.Worker`, in one folder. The updater checks for `PRWatch`, swaps
the whole folder and starts the page server, which starts the worker (`docs/worker-link.md`). So an install that has
only `PRWatch` gets the worker with its next update, with the same login item and no step by the user. When the new
version doesn't answer `/health`, the old folder comes back whole (`ReleaseWorkflowUpdaterTests`).

## Last check and next check

"Last checked <time>" (or "Not checked yet") comes from `lastCheck` of `GET /api/update-result`. The next check is
due at the last check plus the chosen interval; the line adds that the updater wakes every 15 minutes, so a check
can come up to 15 minutes later. A saved interval change moves that line at once.

## GET /api/update-result

Read-only, token-gated like every `/api/` path, `Cache-Control: no-store`, GET only. It answers 200 with exactly:

```json
{"state":"ok","run":"2026-11-25T08:15:00Z","result":"updated","version":"0.2.0","previous":"0.1.0",
 "reason":null,"lastCheck":"2026-11-26T09:18:00Z","folder":null}
```

- `state`: `ok`, `missing` (no `update-result.json`), `folder_not_private` (the data folder is a folder of the user
  but its mode is not exactly 0700) or `refused`. Only `ok` fills `run`, `result`, `version`, `previous` and
  `reason`; otherwise they are null. `lastCheck` is filled on its own (null for `folder_not_private`, as the
  `last-check` read fails the same folder check).
- `folder`: the configured data folder (the token file's folder) as an absolute path, only for
  `folder_not_private`, so the page can name it in its fix; null for every other state.
- `update-result.json` (written by `scripts/updater.sh`): exactly four string keys, `run` (`YYYYMMDDTHHMMSSZ`, sent
  as ISO-8601 UTC), `result` and `version`, plus `previous` for `updated` or `reason` for `update_failed`
  (`check`, `no_answer`, `swap`, `bootstrap_failed`, `rollback_failed`). Versions match
  `^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$`. Anything else (unknown, duplicate or missing keys, another reason,
  a bad pattern, not UTF-8 JSON) is `refused`, and nothing of the file is sent or logged.
- `last-check` (written by the updater): epoch seconds and one line break, at most 16 bytes; null when missing,
  refused, malformed or after the clock's now.

Both files are read by `PrivateFileReader` in `UpdateInfo.cs`: the data folder (the token file's folder) is opened
with `O_NOFOLLOW|O_DIRECTORY` and must be a folder of the user with mode 0700 on the opened descriptor (`fstat`);
the file is opened with `openat` and `O_NOFOLLOW|O_NONBLOCK` and must be a regular file of the user with mode 0600
on its descriptor; `update-result.json` is capped at 4 KiB. The folder is checked in this order: type, owner, mode.
A data folder that passes the no-follow open, the type and the owner check but not the mode check is
`folder_not_private`; a link, another type or owner of the folder, a file of another type, owner or mode, or a
bigger file is `refused`. Every check stays: PRWatch never changes the folder's mode (RoomKit itself refuses a data
folder that is not 0700), and the answer holds no path except `folder` for `folder_not_private`, no mode value
and no file content. The folders above the data folder are followed on purpose: macOS itself puts links on common
paths (`/var` is `private/var`), and a user may keep Application Support on a link, so refusing every link would
refuse working setups. Only the data folder itself and the file are opened no-follow; this route is the exception
to the rule of checking every path component. Nothing on this route writes a file.

## Last result

The page shows `updated` as "Last update: installed <version> (was <previous>) on <time>." and `update_failed` as
"Last update: <version> failed on <time>" plus the fixed text of its reason. The page checks the versions and the
time against the same patterns before it shows them. `missing` shows "Last update: none yet.", `folder_not_private`
"Can't read the last update result: the data folder must be private (mode 0700). Run: chmod 700 '<folder>'" (no full stop after the
closing quote, so a copied line is the command) with `<folder>` the answer's `folder` in single quotes (each `'` written as `'\''`, so a path with a space such as
`Application Support` works when copied). The page shows the path only when it starts with `/`, has at most 1024
characters and no Unicode control or format character (`\p{Cc}`, `\p{Cf}`, for example U+202E or U+200B, so the
shown command reads the same as the one that runs); otherwise it shows "Can't read the last update result: the data
folder must be private (mode 0700). Run chmod 700 on PRWatch's data folder." The text is set through `textContent`.
`refused` and any unknown state show "Can't read the last update result." and a failed load "Can't load the last
update result."
