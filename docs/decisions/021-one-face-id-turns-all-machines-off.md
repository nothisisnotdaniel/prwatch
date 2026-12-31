# 021 One Face ID prompt turns all machines off

Status: accepted
From: PRWatch #157, 2026-12-31

## Context

Each worker checks a signature itself, so turning off several machines could need one prompt per machine.

## Decision

"Turn all off" asks for Face ID once. The one signature covers every machine it is meant for, and each worker checks it itself. A machine that has devices but not the one that signed stays on, and the page names it. A machine without any registered device is still switched off with the token alone.
