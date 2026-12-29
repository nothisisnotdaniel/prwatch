# 012 Register Face ID devices on each machine

Status: accepted
From: PRWatch #134, 2026-12-28

## Context

Several machines can review and merge for one page, and the page server is not trusted.

## Decision

A device is registered on each machine separately, with a command there that shows a matching code. What is registered
is the device's passkey, so a synced one covers all devices that share it
([record 013](013-allow-synced-passkeys.md)). No machine passes a registration on to another one.

Only a command on the machine trusts or removes a device, never the page. Item 134 builds this.

Open: whether removing a device also ends its taps that are still waiting ([record 010](010-waiting-taps.md)). Item
122 has to settle this.
