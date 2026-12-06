# 073 Per-root lastPoll in the status

As the user watching more than one factory root, I want each root to show when it was last polled, so that I can see that one root has stopped polling while the other still runs.

Category: ux

## What

Keep a lastPoll per root kind (claude, game) and return it in the status next to the existing global lastPoll; show it in each root row of the web app. A root whose poll fails keeps its old lastPoll and its rootErrors entry. Tests wait for the lastPoll of each root instead of the global one.

## Why

Since #51 (job 573) every root good poll sets the single global lastPoll, so a root that has stopped polling is hidden as long as the other root still polls. review-code 2 of job 573 left this open because it changes the status shape.

## Notes

From job 573-multi-factory-roots, review-code round 1 nit 2.
