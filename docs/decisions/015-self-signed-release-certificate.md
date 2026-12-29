# 015 Sign releases with a self-signed certificate

Status: accepted
From: PRWatch #141, 2026-12-28

## Context

Ad-hoc signed builds get a new identity with every update, so macOS can ask for file access again and PRWatch hangs
until someone is at the Mac. ControlRoom already signs with a self-made certificate.

## Decision

PRWatch releases are signed with one self-signed code-signing certificate named PRWatch Release, valid for about 10
years. There is no Apple Developer ID and no notarization.

Item 141 built this, and it starts when the certificate's fingerprint is committed as `signing-cert.sha1` (item 60).
Until then builds stay ad-hoc signed. Afterwards a release without the key, or with another one, stops; it never falls
back to ad-hoc signing.

The private key is kept only in the user's keychain and in the repository's Actions secrets. In the release workflow
only the `Sign` step gets it, but that is no access limit: a workflow run of any branch can read a repository secret, so
anyone with write access can get the key. After a leak, or before it expires, the user makes a new certificate and
commits its fingerprint; macOS then asks once more. `docs/signing.md` has the steps and the limits of this.

The certificate only keeps the app's identity across updates. It doesn't prove where a build came from and replaces no
check of a downloaded release.
