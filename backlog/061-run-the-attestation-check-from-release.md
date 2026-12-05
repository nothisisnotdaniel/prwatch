# 061 Run the attestation check from release.yml's header on a release and on a develop prerelease

As the owner of PRWatch, I want to run the documented attestation command once, so that I know it accepts releases and refuses develop builds.

Category: security
Severity: low

## What

Download the archive of v0.2.0 and of a develop prerelease (for example v0.2.1-develop.4) and run the `gh attestation verify` command from the header of .github/workflows/release.yml on each, with `--source-ref refs/heads/main`. It must pass for v0.2.0 and fail for the prerelease. If either result differs, note the output here and add an item to fix the command.

## Why

Nobody has run the command: no prerelease existed when job 509 was built. Without `--source-ref`, `gh attestation verify --repo` also accepts develop builds.

## Notes

From job 509 (PRWatch#59), decision.md.
