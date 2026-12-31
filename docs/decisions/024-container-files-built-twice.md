# 024 Build the container's files twice

Status: accepted
From: PRWatch #160, 2026-12-31

## Context

The Mac release is built twice on separate machines and comes out only when both builds match. hearth will install the container by itself.

## Decision

The PRWatch files in the container are also built twice on separate machines and must match, or nothing is released. The Linux base below them is not rebuilt: it is held to one exact version instead.
