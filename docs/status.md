# Status bar and poll times

The status bar of PRWatch's main page sits below the Limits panel. The page fills it from `GET /api/status` on
every refresh; every text is set through `textContent` with fixed labels, and no time reaches the page other than
through the page's time formatters.

## Lines

In this order:

1. The brake: `Brake: off, reviews can start.`, or `Brake holding: <reason>` with ` until <time>`.
2. `Claude login: <state>`, with the warning colour for `needs_login` or a credential that expires soon.
3. The poll lines (`#status-root-polls`, one `<li>` each):
   - One line per root kind, in `RootKinds` order (`claude`, then `game`), that has a `rootPolls` or a
     `rootErrors` entry: `<RootLabels[kind]> last poll: HH:MM` (24-hour, the browser's time zone, from
     `formatClock`). A kind with only a `rootErrors` entry, or a time the formatter rejects, reads
     `<RootLabels[kind]> last poll: none yet`.
   - When neither map has an entry (no poll has ended yet, or a status of the old shape), one global line as before
     job 882: `Last poll: <date and time>` from `lastPoll`, or `No poll yet.`
   - A single configured root keeps a single line (`Claude last poll: HH:MM`). A root that was just added shows no
     line until its first poll ends, well or not.
   - There is no stale mark: a root whose poll fails keeps its old time here and shows its error in the root
     errors list below.
4. The last error (`lastError`), with the warning colour.
5. The root errors list (`#status-root-errors`): `<RootLabels[kind]> root: <fixed text of the code>` per failed
   root.
6. The skipped projects.

## Poll fields of `status.json` and `/api/status`

- `lastPoll`: the time of the newest good poll of any root, or `null` before the first. Its name, place and
  meaning are as before job 882.
- `rootPolls`: an object keyed by root kind (`claude`, `game`), each value the time of that root's last good poll
  (`yyyy-MM-ddTHH:mm:ss.fffZ`). Before any poll it is `{}`. A good poll of a root sets its entry and `lastPoll` to
  the same time. A failed poll of a root (an invalid root, a non-zero exit, a timeout, invalid output) changes
  neither its entry nor its `rootErrors` code; a root that never polled well has no entry. A root whose path is
  removed from the settings loses its entry at the next poll (`Watcher.DropUnconfigured`), as it loses its
  `rootErrors` entry.
- `rootErrors`: an object keyed by root kind, each value the fixed poll error (`code`, `at`) of that root's last
  failed poll; the next good poll of that root removes it.

On load (`StatusStore.Load`), a `rootPolls` that is not an object, has a key that is not a kind of `RootKinds`, or
has a value that is not a time loads as `{}`, and the rest of the file still loads. A file without `rootPolls`
(the shape before job 882) loads with `{}`.
