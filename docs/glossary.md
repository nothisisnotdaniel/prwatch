# Glossary

- **Device**: A passkey that a machine trusts for Face ID, under the name given on the page. A synced passkey covers all Apple devices that share it. It is registered on each machine separately.
- **Machine**: A computer that runs a worker, for example the Mac, a PC or a Raspberry Pi. It is known to the page server by its worker's name and key.
- **page server**: The PRWatch program that serves the web app, its API and the notifications from the state the worker gives it, with no access to a factory root, Claude, git or gh.
- **Pairing**: Making a worker known to a page server once, by a matching code, so that its public key is accepted from then on.
- **Tag**: The label with a machine's name that shows on a pull request on GitHub which machine is reviewing or merging it.
- **Waiting tap**: A review, consent or merge tap that the page server keeps because the worker is away. It ends after 24 hours or with a new commit.
- **worker**: The PRWatch program on a machine that does the work there: polling the roots, the repository checks, the Claude review runs, and the settings, status and request files. Each machine runs one.
