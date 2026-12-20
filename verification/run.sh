#!/bin/sh
set -eu
cd "$(dirname "$0")/.."
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
chmod +x verification/fakecli verification/fakegame
mcs -r:System.Web.Extensions Automation.cs AutomationTests.cs -out:"$work/tests.exe"
mono "$work/tests.exe" "$PWD/verification/fakecli"
mcs -r:System.Web.Extensions Automation.cs verification/gamecheck.cs -out:"$work/game.exe"
mono "$work/game.exe" "$PWD/verification/fakegame"
