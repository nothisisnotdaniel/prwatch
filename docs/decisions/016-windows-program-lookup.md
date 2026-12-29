# 016 Find programs on Windows in fixed folders or at a path set by command

Status: accepted
From: PRWatch #148, 2026-12-29

## Context

On the Mac PRWatch looks for python3, git and gh only in a fixed list of folders, so that a program of the same name from another folder is never started. Windows has no such common folders for every way of installing, and the user's PATH can be changed by any program that the user runs.

## Decision

On Windows PRWatch looks for python, git and gh in a fixed list of their usual install folders. A program that is installed elsewhere is set once with the `paths` command on the worker's machine, as record 011 says for the other paths. PRWatch never looks in the user's PATH.
