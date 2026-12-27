# Glossary

- **page server**: The PRWatch program that serves the web app, its API and the notifications from the state the worker gives it, with no access to a factory root, Claude, git or gh.
- **worker**: The PRWatch program that does everything that needs the Mac: polling the roots, the repository checks, the Claude review runs, and the settings, status and request files.
