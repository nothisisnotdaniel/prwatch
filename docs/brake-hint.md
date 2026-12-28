# Brake hint on a PR row

While the token brake holds, a Review, Merge or Cancel tap waits like any other run: no tap passes the brake
(job 874; the pass option of #70 was dropped). The PR row says so, so the tap does not look lost.

## When it shows

`GET /api/prs` gives each PR `brakeWait`, `null` or `{"action": "<review|merge|cancel>", "until": <ISO 8601 or
null>}`. It is set only when all of these hold:

- `status.brake.holding` is true;
- the PR's `request` is exactly `review`, `merge` or `cancel`;
- `requestUnused` is false, and `PrRules.IsRequestUsed` is false (no run was handed the request for this head
  since the tap, and the tap named the PR's head);
- `requestExpired` is `null`: an expired tap has a line of its own ([Signed requests](signed-requests.md));
- the PR is not `baseRefused` with a `review` or `merge` request (a refused base starts nothing; its base line
  says why). A `cancel` request of a refused-base PR keeps the hint.

`until` is `status.brake.until`, or `null` when the brake has no known end. The hint goes away once the brake
lifts or the run starts. No rule reads `brakeWait`; it only shows what the brake already does, and nothing of it
is logged.

## The texts

`app.js` builds the line from fixed texts only and appends it with `element()` (`textContent`), class
`pr-request pr-brake`, in place of the "… requested, waiting for the next poll." line:

- `<Review|Merge|Cancel> waits for the brake until HH:MM`, the time as local, zero-padded `HH:MM` from
  `formatBrakeClock(until)` (the status line keeps the date of a weekly brake);
- `<Review|Merge|Cancel> waits for the brake.` when `until` is `null` or invalid.

The brake's reason is not named on the row; the status line names it.
