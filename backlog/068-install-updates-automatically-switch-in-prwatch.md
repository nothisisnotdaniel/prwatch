# 068 Install updates automatically switch in PRWatch settings

As the user, I want to turn on automatic updates in PRWatch itself, so that new releases install without me running the install script.

Category: feature

## What

Add an "Install updates automatically" switch (with the stable/develop channel and the update interval, as ControlRoom offers) to PRWatch's settings page. It writes ~/Library/Application Support/PRWatch/settings.json in exactly the form scripts/updater.sh accepts ({"autoUpdate":true[,"channel":...][,"updateInterval":N]}), private 0600, and shows the installed release and the last update result.

## Why

PRWatch ships RoomKit's updater (#9), but nothing in the app writes the settings.json it reads, so the updater checks every 15 minutes and never installs. v0.3.0 had to be installed by hand on 2026-12-05.

## Notes

ControlRoom has this switch (see ControlRoom/tests/ControlRoom.Server.Tests/AutoUpdateWebAppTests.cs); reuse its form and checks.
