# PILOT.md

What a plane can and cannot do in this repo. The node quotes this page whole into the planner, worker and reviewer
briefs, so it stays short. There is no `CLAUDE.md` here: `README.md` says what the program does and how it behaves when
something goes wrong, and each type says why it is built that way. This page holds only what a flight needs to plan,
build, check and land.

## Flight code

This repo's flights are coded `SKY` and the issue number: the flight on issue 2 is `SKY2`, on branch `flight/sky2`.
A further flight on the same issue takes a letter, a to e (`SKY2a`).

## What a plane can and cannot do

- A plane is a git worktree at `<repo>/.claude/worktrees/<code>` on `flight/<code>`. Work and commit only there. Do not
  push, open a PR or merge; the controller lands the flight. Leave nothing uncommitted, and put scratch output
  outside the plane.
- **Never start the program on a real serial port.** Without a port name it opens every one on the machine, the owner's
  other devices among them, and opening one resets some boards. Nothing a leg runs needs that: the tests have their
  serial ports in memory, and the smoke test uses a pseudo-terminal.
- **A plane has no mount.** What a change does on a real one is not known until the owner has tried it: the leg's report
  says so in those words, and never says that it "works" there.
- `SharpAstro.Serial` comes from nuget.org in a plane, as in CI, since the sibling clone is not beside a worktree. A
  change that `Serial.Lib` or `tianwen` must make is its own flight in that repo:
  `pilot follow-up <owner/name> --title ...`, never `gh issue create`.
- Never wait with a job that sleeps or polls: use `pilot leg wait --for-file <path>` and end the turn. Long builds
  and test runs go through `pilot run -- <command>`. The machine is shared, so a job may wait its turn first.

## Build and check

Always `-c Release`, as CI does. Run from the repo root.

```bash
dotnet build -c Release
dotnet test --project src/SkyFi.Forwarder.Tests -c Release --no-build
dotnet run --project src/SkyFi.Forwarder.EndToEnd -c Release --no-build -- -explicit only
```

- Tests are xunit.v3 with Shouldly on Microsoft.Testing.Platform, not VSTest. To narrow a run use
  `--filter-method "*Cable*"` or `--filter-class "*MountConnectorTests"`.
- The unit tests run in memory, in milliseconds: no socket, no serial port, no wait on the real clock. `TestClock` moves
  the time, `FakeNetwork` stands for the network, and a `FakeDevice` on `FakePorts` for the mount and its cable.
- The end-to-end tests are TianWen's SkyWatcher driver, the forwarder and TianWen's simulated mount, over real UDP. They
  need port 11880 on loopback, the only one that driver sends to, so there is one run at a time on a machine. A leg that
  changes how a command or a reply is handled, or a time limit, runs them.
- CI also publishes the native program for five platforms, and runs `tests/smoke.py` on the two that are Linux. That
  needs each platform's linker, so a plane leaves it to CI. The code stays clean for AOT and trimming: no reflection, and
  a warning is an error.

## Rules a change keeps

- The forwarder knows where a frame of the protocol starts and ends, and nothing of what it means. That is between the
  client and the mount.
- It sends nothing of its own but `:e1`, to find the mount, and it repeats nothing: whether a command may go out twice
  only the client can judge.
- Its wait for the mount (`ForwarderOptions.DefaultReplyTimeout`) stays shorter than a client's first try, 500 ms with
  TianWen. Otherwise the client's repeat is dropped, and a stop that got lost waits for the one after that.
- A command that has waited for more than 2 seconds is dropped. A mount must not start to move because its cable was put
  back.
- Package versions live in `Directory.Packages.props`, never in a `.csproj`. The org's packages float within a minor
  (`X.Y.*`).

## Compatibility and release

- **Merging to `main` publishes a GitHub release**: CI builds the program for Windows, Linux and macOS and puts the
  archives in a release `v<Major.Minor>.<run>`. There is no separate release step, so what lands on main ships. There is
  no NuGet package.
- `VersionMajorMinor` in the root `Directory.Build.props` is the only place the version is written. Something new is a
  minor. A break (an argument, an option, what a client gets) is a major.

## How a flight merges

- main has no merge queue, but its ruleset requires **linear history** and refuses force pushes, so a PR lands by
  squash or rebase, never as a merge commit. Take main by a merge (`git fetch origin`, `git merge origin/main`), never
  a rebase, and never push with `--force`. A merge that resolved a conflict cannot be rebased onto main; say so in the
  leg's report, so the PR lands squashed.
- Keep a flight's commits few and each one whole.

## Writing

No em-dashes, and no `--` in their place: a full stop, a comma, a semicolon or parentheses. This holds for prose,
comments and commit messages. Keep existing comments unless they are outdated or wrong.
