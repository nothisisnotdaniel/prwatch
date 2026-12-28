# Signed releases

Releases and prereleases can be signed with one self-signed code-signing certificate, `PRWatch Release`. Every version
then has the same identity, so macOS keeps a permission that you granted once, and an update no longer leaves
`PRWatch.Worker` waiting behind a question nobody sees. There is no Apple Developer ID and no notarization.

Signing is off until the certificate's SHA-1 fingerprint is committed as `signing-cert.sha1` at the repository root.
Until then the release workflow only warns, builds stay ad-hoc signed, and nothing checks signatures. A file that is
there but doesn't hold exactly 40 hex characters and at most one line break (or is a link or a folder) always fails: the
release, `install --release` and the updater. It never turns signing off.

## One-time setup

1. Create the certificate in Keychain Access: **Keychain Access > Certificate Assistant > Create a Certificate…**, name
   `PRWatch Release`, Identity Type **Self-Signed Root**, Certificate Type **Code Signing**. Tick "Let me override
   defaults" and set the validity to 3650 days (about 10 years).
2. Under **My Certificates**, select it and export it with its private key: **File > Export Items…**, format Personal
   Information Exchange, name `PRWatch-Release.p12`, with a strong password. Store both as repository secrets:

   ```sh
   base64 -i PRWatch-Release.p12 | gh secret set SIGNING_CERT_P12 --repo nothisisnotdaniel/prwatch
   gh secret set SIGNING_CERT_PASSWORD --repo nothisisnotdaniel/prwatch   # paste the export password
   ```

   Then delete the export right away (`rm PRWatch-Release.p12`). The key stays only in your keychain and in the secret.

   A repository secret is readable by a workflow run of any branch, not only by `release.yml` on `develop` or `main`.
   So anyone with write access to the repository (an agent too) can get the key and its password with a changed
   workflow, and sign a program that macOS takes for `PRWatch.Worker` until you change the certificate.

3. Commit the fingerprint on `develop`:

   ```sh
   security find-certificate -c "PRWatch Release" -Z | awk '/SHA-1 hash:/ { print $3 }' > signing-cert.sha1
   git add signing-cert.sha1 && git commit -m "Sign releases" && git push
   ```

4. After the first signed release, pull `develop` and run `scripts/launch-agent.sh install --release` once. Only this
   gives the updater the fingerprint (`~/Library/Application Support/PRWatch/signing-cert.sha1`).
5. Click **Allow** once when macOS asks for `PRWatch.Worker`, or grant it in **System Settings > Privacy & Security >
   Files and Folders**.

Once the file is committed, `install --release` refuses the older, unsigned releases. A new certificate is a new
identity: it needs steps 1 to 4 again and one more Allow. Delete the old `PRWatch Release` certificate (or rename it)
before you repeat them: `security find-certificate` in step 3 prints only one match, which could be the old one.

If the step `Sign` fails with "no code-signing identity with the fingerprint in signing-cert.sha1", the secret holds
another certificate or was exported without its private key: repeat step 2, or correct the file (step 3).

## Check that the next update doesn't ask

Run this before and after the next update. It must print the same line, and macOS must ask nothing:

```sh
codesign -d -r- "$HOME/Library/Application Support/PRWatch/server/PRWatch.Worker"
```

The line, the designated requirement, names only the program and the certificate, no version and no file hash. macOS ties
the permission to it.

## What is signed and checked

- `macos` job: `Sign` signs the top-level `*.dylib` files and `createdump`, then `PRWatch.Worker`, then `PRWatch`, all with
  the hardened runtime, from a temporary keychain that `Remove signing keychain` always takes away. Only this step gets
  the two secrets. An empty secret or another certificate stops the release.
- `.github/scripts/verify-signature.sh <folder>` runs in `macos` and, on the downloaded build, in `verify`. It refuses a
  file that isn't signed with the certificate or lacks the hardened runtime, a program that is missing or has another
  designated requirement, and any other Mach-O file.
- `verify` rebuilds the release without the secrets, so it can't make the same signature. `compare-release.py --signed`
  lets only the two programs, `createdump` and the top-level `*.dylib` files differ, and only in their signature.
- `install --release` and the updater check `PRWatch`, the libraries and `createdump` (RoomKit's part) and
  `PRWatch.Worker` (the block `prwatch:worker` in both scripts). A refused release changes nothing.

What remains: `verify` can't rebuild the signature, so the entitlements in it rest on the `macos` job. No signature covers
the managed `*.dll` files; the checksum and the build-provenance attestation vouch for the tarball.
