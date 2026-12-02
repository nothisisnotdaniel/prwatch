# 062 Let a headless review read its job records for review reuse

As the factory owner, I want PRWatch to let a headless /factory pr read the PR job's own records, so that a job PR whose reviews still match can merge without running the reviewers again.

Category: feature

## What

Factory #77 (job 514) added `pr reuse`: a factory job PR whose head, records and owner comment still match is merged on the job's earlier reviews. `prwatch_smoke.allowed_tools(repo, n, job=<id>)` now adds `Read(factory/jobs/<id>/**)` when the PR names a job (the id checked against JOB_ID). Do the same in `ClaudeArgs.AllowedTools`: take the job id from the PR (as `job.py pr job-ids` gives it), add the Read rule only for a valid id, and keep the lists byte-equal to prwatch_smoke.py's (update the test that compares them).

## Why

Without the rule, a headless PRWatch run cannot read the job folder, so `pr reuse` always fails there and every job PR is reviewed twice.

## Notes

Approver of factory job 514 flagged it as out of that job's scope.
