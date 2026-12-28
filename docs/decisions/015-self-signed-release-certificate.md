# 015 Sign releases with a self-signed certificate

Status: accepted
From: PRWatch #141, 2026-12-28

## Context

Ad-hoc signed builds get a new identity with every update, so macOS can ask for file access again and PRWatch hangs until someone is at the Mac. ControlRoom already signs with a self-made certificate.

## Decision

PRWatch releases are signed with one self-signed code-signing certificate named PRWatch Release, valid for about 10 years. There is no Apple Developer ID and no notarization.
