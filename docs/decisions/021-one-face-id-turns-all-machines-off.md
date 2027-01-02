# 021 One Face ID prompt turns all machines off

Status: accepted
From: PRWatch #157, 2026-12-31

## Context

Each worker checks a signature itself, so turning off several machines could need one prompt per machine.

## Decision

"Turn all off" asks for Face ID once. The one signature covers the off action, every machine it is meant for and a one-time challenge from each of their workers. Each worker checks it itself and refuses one that has expired or was already used, as for one machine (record 014). This is decided but not built yet: #157 builds it. A machine that has devices but not the one that signed stays on, and the page names it. A Mac that never had a device registered is still switched off with the token alone; once it had one, it needs Face ID for good, even after its last device is removed (record 020). A Windows PC always needs Windows Hello (record 018).
