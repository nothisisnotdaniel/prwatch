# PRWatch backlog

`/factory next --project PRWatch` runs the first open item, checks it off and records the job id.
Each item is a user story in its own file under `backlog/`, numbered `NNN-slug.md`; the line links it as `#N`.
The order of the lines is the priority. Add items with `python3 factory/tools/job.py add --project PRWatch '<json>'`
(or by hand: write the story file first, then the line), and keep a number once it is given.
Each story has one `Category: <name>` line after its story sentence, one of: feature, bug, security, ux, ui, tidy-up, test, ci, docs.
`- [?]` items are follow-ups the factory proposed: change `[?]` to `[ ]` to approve one, or delete the line and its file.
`- [h]` items are tasks for you. `(after: #3)` waits until item 3 is done; `(after: Times#5)` names another project's item.
- [x] [#1](backlog/001-app-skeleton-on-the-roomkit-core.md) App skeleton on the RoomKit core → 419-app-skeleton-roomkit.bf29a276d8174f69ad61ab80f72c8298
- [x] [#2](backlog/002-settings-and-status-file.md) Settings and status file (after: #1) → 421-settings-status-file.48ccee759b2f4905b1ee027461afa8e9
- [x] [#3](backlog/003-watcher-loop.md) Watcher loop (after: #2) → 422-watcher-loop.e53dfd362cf04acca992b1b60dd36c2e
- [x] [#4](backlog/004-headless-claude-runner.md) Headless claude runner (after: #3; factory#61) → 423-headless-claude-runner.4541c8db4c7748da877aaebbf92c84dd
- [x] [#5](backlog/005-token-brake.md) Token brake (after: #4) → 424-token-brake.486949e398f74eacafdcc4e6dceba0e1
- [x] [#6](backlog/006-consent-merge-and-cancel-requests.md) Consent, Merge and Cancel requests (after: #3) → 425-consent-merge-requests.d848652104824497849170322e175f66
- [x] [#7](backlog/007-web-app-ui.md) Web app UI (after: #2; #5; #6) → 426-web-app-ui.c82fa5db37484371aec59d93c2dd41e6
- [x] [#8](backlog/008-release-workflow-and-v0-1-0.md) Release workflow and v0.1.0 (after: #1) → 427-release-workflow.0cba18d4252349ddbd7fa28e2394eb26
- [x] [#9](backlog/009-install-at-login-and-auto-update.md) Install at login and auto-update (after: #7; #8) → 428-install-login-autoupdate.a596cf0b74a0402cb519bfe12ad1b796
- [x] [#10](backlog/010-create-the-github-repo-nothisisnotdaniel-prwatch.md) Create the GitHub repo nothisisnotdaniel/prwatch and push develop
- [x] [#34](backlog/034-switch-prwatch-to-roomkit-0-1.md) Switch PRWatch to RoomKit 0.1.0 from the roomkit repo → 432-roomkit-github-packages.9be0ff12fcfa4691be4c66d09b589556
- [x] [#50](backlog/050-skip-the-ci-tests-for-backlog.md) Skip the CI tests for backlog and lessons changes (after: factory#85) → 522-ci-skip-backlog-lessons.4ee6b3e3fa134dbb8a992d6132aa3bd5
- [x] [#42](backlog/042-keep-the-login-state-after-an.md) Keep the login state after an error run that had an auth result → 565-keep-login-state-error.1c7af590af0144a6869052476eb29e98
- [x] [#11](backlog/011-test-prwatch-end-to-end-with.md) Test PRWatch end to end with a real PR (after: #9)
- [x] [#61](backlog/061-run-the-attestation-check-from-release.md) Run the attestation check from release.yml's header on a release and on a develop prerelease
- [h] [#60](backlog/060-add-a-signing-certificate-for-prwatch.md) Add a signing certificate for PRWatch releases and prereleases
- [x] [#56](backlog/056-check-that-a-pr-is-reviewed.md) Check that a PR is reviewed while the Mac is locked
- [x] [#12](backlog/012-verify-the-roomkit-package-signature-in.md) Verify the RoomKit package signature in CI (after: #1) → 430-roomkit-signature-ci.0c91bd8ba359453e94f1e4c8273d544b
- [x] [#13](backlog/013-build-the-headless-allow-list-per.md) Build the headless allow-list per PR
- [x] [#14](backlog/014-decide-whether-the-projects-setting-filters.md) Decide whether the projects setting filters factory PRs (after: #3) → 433-projects-filter-factory-prs.89a797ae58af4ecbbdfe5ffee4d07514
- [x] [#15](backlog/015-report-a-clean-exit-that-races.md) Report a clean exit that races the poll timeout as success → 436-poll-clean-exit-race.ee8d9b0d25a84c40a393b4ab960d21a7
- [x] [#16](backlog/016-stop-a-test-from-changing-process.md) Stop a test from changing process-wide environment variables → 437-test-env-hook.76d2e56cfedd4e1a8085d51d667af006
- [x] [#17](backlog/017-set-needs-login-only-for-auth.md) Set needs_login only for auth failures, not for timeouts → 439-needs-login-auth-only.7a04b79dac2a45bbbd35f48f71acc60d
- [x] [#18](backlog/018-kill-the-claude-process-when-the.md) Kill the claude process when the status update fails after start → 442-kill-on-status-fail.bfff1b19358e4e3a87b1f0780f6e3808
- [x] [#19](backlog/019-stop-the-output-reads-when-a.md) Stop the output reads when a run is killed → 443-kill-stops-output-reads.911bda1e867a4b8180bb97b4414ebba9
- [x] [#21](backlog/021-catch-every-write-error-when-saving.md) Catch every write error when saving the ledger and the status → 444-catch-save-write-errors.5aec37763d074f9a863e4e85ce4dfb99
- [x] [#22](backlog/022-show-a-new-request-in-the.md) Show a new request in the status even when a poll lands mid-write → 445-request-status-race.d41650a57c8844e382f5342710b46d83
- [x] [#23](backlog/023-write-request-json-without-a-check.md) Write request.json without a check-then-write symlink window → 448-request-write-symlink.f200b8eab1294bad99e5e46bb94227ed
- [x] [#24](backlog/024-make-sure-job-py-pr-request.md) Make sure job.py pr request always consumes request.json → 449-request-always-consumed.97a3ea214ef14befa45d79a528b16db8
- [x] [#25](backlog/025-decide-how-long-an-armed-consent.md) Decide how long an armed Consent or Merge button stays armed → 454-armed-button-timeout.c7183f7d8b3747aea4d2821279eec761
- [x] [#26](backlog/026-show-a-short-sent-text-after.md) Show a short sent text after a Consent, Merge or Cancel tap → 456-sent-text-after-tap.6a99ea8eb9f44c33bccb854ff592618b
- [x] [#27](backlog/027-check-the-tap-area-of-the.md) Check the tap area of the on/off switch on the iPhone
- [x] [#28](backlog/028-drop-the-unneeded-checkout-in-the.md) Drop the unneeded checkout in the release job → 457-drop-release-checkout.835d19cc90b24dca9a12534f081c7e21
- [x] [#29](backlog/029-verify-the-release-tarball-independently-of.md) Verify the release tarball independently of the build job's hash → 458-verify-release-hash.2627d768c70142ccbf0f691f91a4bd9f
- [x] [#30](backlog/030-tidy-the-publish-output-flag-in.md) Tidy the publish output flag in release.yml → 460-tidy-publish-output.9c937950ada44a4c8ae7861db388a73b
- [x] [#31](backlog/031-keep-a-live-review-s-update.md) Keep a live review's update lock when a second instance starts → 461-keep-live-update-lock.792106e26c9f4022947e469c2f0a3397
- [x] [#32](backlog/032-note-why-the-roomkit-feed-tests.md) Note why the RoomKit check tests need bash → 462-note-bash-tests.eb792df3d9d245b7ba3839d8c89969b3
- [x] [#35](backlog/035-put-prwatch-on-tailscale-and-add.md) Put PRWatch on Tailscale and add it to the iPhone home screen (after: #34)
- [x] [#36](backlog/036-keep-the-stored-github-packages-token.md) Keep the stored GitHub Packages token behind a keychain prompt → 463-keychain-packages-token.4e560a74f8f841ecb20dc079832e8f2d
- [x] [#37](backlog/037-check-the-roomkit-package-hash-in.md) Check the RoomKit package hash in restore.sh → 464-roomkit-hash-restore.f1b9289632ba4ff18dc592751a82a095
- [x] [#38](backlog/038-count-lines-exactly-in-restore-sh.md) Count lines exactly in restore.sh's token file check → 465-token-file-lines.bdc19d014a0b4ab0ae9c223f3ccc447a
- [x] [#39](backlog/039-test-the-factory-pr-filter-with.md) Test the factory PR filter with an empty projects list → 466-empty-projects-tests.db5cc0a14ab14624affcad9db58d47be
- [x] [#40](backlog/040-skip-the-poll-tree-kill-after.md) Skip the poll tree kill after the process has exited → 467-poll-kill-after-exit.6f47681007d64fe68e901d0d1bbcb7b8
- [x] [#41](backlog/041-cover-both-empty-values-for-each.md) Cover both empty values for each name in the runner environment tests → 468-runner-env-empty-tests.906a6828bd92479ea5626a3e4a7306e2
- [ ] [#46](backlog/046-compare-the-full-file-mode-in.md) Compare the full file mode in the release tarball check
- [ ] [#48](backlog/048-say-when-restore-sh-can-t.md) Say when restore.sh can't reach the keychain, not only that the prompt was denied
- [x] [#49](backlog/049-show-factory-job-pull-requests-with.md) Show factory job pull requests with their job and reused reviews (after: factory#77) → 552-pr-job-labels.331ca0a7492d496a9c7ae9616c6a52e9
- [x] [#51](backlog/051-watch-more-than-one-factory-root.md) Watch more than one factory root → 573-multi-factory-roots.9cd3781d2405488da77b15c66209a40f
- [x] [#52](backlog/052-count-a-review-run-without-a.md) Count a review run without a finished round as failed and allow Review again → 504-failed-review-runs.00fba8c60fbc4907ae5762a32bb84226
- [x] [#53](backlog/053-keep-pr-reviews-working-while-the.md) Keep PR reviews working while the keychain is locked → 497-review-while-locked.11e81b4c16f8443099b5b6ea6f24dae6
- [x] [#54](backlog/054-make-the-auto-merge-setting-decide.md) Make the auto-merge setting decide whether a clean trusted PR merges (after: factory#128) → 556-automerge-setting-gate.6c89226b574b4bef987ce58b48719f13
- [ ] [#55](backlog/055-say-when-gh-s-login-failed.md) Say when gh's login failed instead of that the repository can't be reached
- [?] [#57](backlog/057-check-the-opened-file-descriptor-when.md) Check the opened file descriptor when reading files without following links
- [x] [#58](backlog/058-merge-a-release-pull-request-only.md) Merge a release pull request only on a tap (after: factory#112; #49; #54) → 560-release-pr-merge-tap.49457f381673433a8c671987ede508c4
- [x] [#59](backlog/059-prereleases-on-every-develop-commit.md) Prereleases on every develop commit → 509-develop-prereleases.9e5dff63fa10493b87132aa4f9787e84
- [ ] [#62](backlog/062-let-a-headless-review-read-its.md) Let a headless review read its job records for review reuse (after: factory#77)
- [ ] [#63](backlog/063-show-a-factory-pull-request-that.md) Show a factory pull request that needs rework (after: factory#79)
- [x] [#64](backlog/064-offer-merge-for-a-round-whose.md) Offer Merge for a round whose only findings are nits (after: factory#171) → 572-nit-only-merge-tap.bae8861ab772451ca0251833a4bb2398
- [ ] [#65](backlog/065-show-on-the-pr-row-when.md) Show on the PR row when the brake holds a Merge or Cancel tap
- [x] [#66](backlog/066-test-a-trusted-auto-merge-by.md) Test a trusted auto-merge by hand after the release with #54 (after: #54; factory#128)
- [ ] [#67](backlog/067-watch-factory-pull-requests-into-develop.md) Watch factory pull requests into develop
- [?] [#68](backlog/068-install-updates-automatically-switch-in-prwatch.md) Install updates automatically switch in PRWatch settings
- [?] [#69](backlog/069-let-a-nits-only-round-count.md) Let a nits-only round count as clean
- [?] [#70](backlog/070-let-a-merge-tap-pass-the.md) Let a Merge tap pass the runs-per-hour brake
- [x] [#71](backlog/071-auto-merge-a-trusted-round-whose.md) Auto-merge a trusted round whose only findings are low-severity nits (after: factory#177; #64) → 576-low-nit-automerge-start.0d87be3152a349a18a5393a06ed144a3
- [ ] [#72](backlog/072-require-passed-tests-before-offering-merge.md) Require passed tests before offering Merge
- [ ] [#73](backlog/073-per-root-lastpoll-in-the-status.md) Per-root lastPoll in the status
- [x] [#74](backlog/074-pin-the-game-pr-argv-and.md) Pin the /game pr argv and permission lists so game PR reviews can start → 574-game-pr-argv-pin.ffac1183f92c4657a4af9a9935112c07
- [ ] [#75](backlog/075-say-on-the-game-root-that.md) Say on the game root that low-nit rounds still need the Merge tap
