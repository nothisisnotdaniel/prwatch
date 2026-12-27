# Glossary

- **page server**: The PRWatch program that serves the web app, its API and the notifications from the state the worker gives it, with no access to a factory root, Claude, git or gh.
- **Pairing**: Making a worker known to a page server once, by a matching code, so that its public key is accepted from then on.
- **Tag**: The label with a machine's name that shows on a pull request on GitHub which machine is reviewing it.
- **worker**: The PRWatch program that does everything that needs the Mac: polling the roots, the repository checks, the Claude review runs, and the settings, status and request files.
