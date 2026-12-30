# 019 Windows releases are checked by checksum, not signed

Status: accepted
From: PRWatch #151, 2026-12-30

## Context

A code-signing certificate for Windows costs money every year and needs a verified identity. Without one, Windows may warn about an unknown publisher on the first start.

## Decision

Windows releases are not signed with a certificate. Install and update check the download against the release's SHA256SUMS and refuse it when the checksum is wrong. The README describes the possible warning about an unknown publisher.
