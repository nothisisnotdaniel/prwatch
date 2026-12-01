# 060 Add a signing certificate for PRWatch releases and prereleases

As the user, I want PRWatch signed with a certificate of mine, so that its releases and prereleases carry the same signing as the other projects.

Category: ci

## What

Create or choose the signing certificate, and add it and its secrets to the PRWatch repository on GitHub, as the other projects have them. This is for the user only: no job may store secrets. Once they are there, add a story for the change in release.yml that signs with them.

## Why

The story of #59 asks for the signing the other projects use, but PRWatch has no certificate, so #59 ships its prereleases like the releases: an ad-hoc signature, SHA256SUMS and a build-provenance attestation. Without the certificate, PRWatch stays ad-hoc signed.

## Notes

Decided by the user on 2026-12-01 during job 509 (#59).
