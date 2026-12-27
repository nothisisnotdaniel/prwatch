# Limits panel

The Limits panel sits at the top of PRWatch's main page, above the PR list, and is always visible. It shows why
no review starts right now: each brake's current value and threshold, whether it holds and when it releases, and
every other thing that stops a PR from being picked. The page loads it with `GET /api/limits` on every refresh,
next to `/api/status`.

## Headline

One line names the main reason nothing moves. `Limits.Build` takes the first state that applies:

1. `off`: the settings have `enabled` false.
2. `needs_login`: the Claude login state is `needs_login`.
3. `claude_not_found` / `model_unknown`: the status's `lastError` has that code.
4. `brake`: `TokenBrake.Evaluate` holds at request time; the headline carries its reason, value, threshold and
   `until` (the page shows "Held: 7-day cost $40.13 of $40 until Sat 08:44").
5. `update_lock`: the updater holds `.update.lock`.
6. `running`: a review run holds `.update.lock`.
7. `ready`: none of the above ("Ready").

The headline evaluates the brake at request time, while the watcher uses the brake stored at its last poll, so
between polls the panel can show a brake as released before a run starts.

## Brakes

`TokenBrake.Each` gives one entry per reason in `TokenBrake.Reasons` order:

| Reason | Value | Threshold |
|---|---|---|
| `rate_limited` | none | none |
| `five_hour_usage` | 5-hour utilization × 100 (rounded to 9 digits as compared), `null` without plan usage or after the window reset | `brakeFiveHourPercent` |
| `seven_day_usage` | weekly utilization × 100, as above | `brakeSevenDayPercent` |
| `five_hour_cost` | cost of the runs that ended in the last 5 h | `brakeFiveHourUsd` |
| `seven_day_cost` | cost of the runs that ended in the last 7 days | `brakeSevenDayUsd` |
| `runs_per_hour` | runs that started in (now − 1 h, now] | `brakeRunsPerHour` (1-60, default 3) |

`Evaluate` is built on `Each`: of the holding entries it takes the one with the latest `until` (ties by reason
order).

## Blockers

Listed in this order, each only when it applies: `off`, `needs_login`, `claude_not_found` or `model_unknown`,
`update_lock` (holder `run` or `updater` in `reason`), one `root_error` per root kind whose last poll failed (poll
code in `reason`) and one `skipped` per skipped project (root, project and `SkipStatus` reason such as
`job_active`, `gh_missing` or `no_remote`). With none, `blockers` is `[]`. A holding brake is not a blocker: the
brake list shows it.

## `GET /api/limits`

Behind the bearer like every `/api/` path, `Cache-Control: no-store`. It reads the
worker's state over the link (status with the update lock's holder, ledger entries, settings;
[worker link](worker-link.md)) and the page's `TimeProvider`.

```json
{
  "headline": { "state": "brake", "reason": "seven_day_cost", "value": 40.13, "threshold": 40,
                "until": "2026-12-12T08:44:00.000Z" },
  "brakes": [ { "reason": "rate_limited", "value": null, "threshold": null, "holding": false, "until": null }, … ],
  "blockers": [ { "code": "skipped", "root": "claude", "project": "Times", "reason": "job_active" } ]
}
```

It holds only fixed codes, numbers, times and project names that `/api/status` already serves; never run text,
a run's `reason` or a token.

## Page

`app.js` renders the panel from fixed text maps (`LimitStates`, `LimitBrakes`, `LimitBlockers`, `LockHolders`,
`SkipReasons`, `StatusErrors`) through `textContent` only; project names are capped at 64 characters. Money shows
as `$` plus 2 decimals (the threshold drops a trailing `.00`), percentages as whole numbers, `until` as the local
short weekday and `HH:MM`. The headline reads "Loading…" until the first load; a failed load replaces it with
"Can't load the limits right now." and empties the lists, so no stale "Ready" stays. `off` is shown without the
warning colour, as it is the user's choice. The styles in `prwatch.css` wrap every line (no fixed width) for 320-390 px screens, in
light and dark mode.
