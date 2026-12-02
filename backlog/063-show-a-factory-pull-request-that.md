# 063 Show a factory pull request that needs rework

As the factory owner, I want PRWatch to mark a factory pull request whose review found blocking findings as needs rework, with the command to run, so that I know which job to send back to its builder.

Category: feature

## What

Read the rework key that job.py pr poll now reports for each factory pull request. When it is set, show the pull request as needs rework and show the command /factory rework <id> --from-pr with the job id, ready to copy. PRWatch never starts the rework itself; it may only start /factory pr reviews.

## Why

factory#79 lets a job be reworked from its pull request findings, but nothing tells the user which pull requests need it.
