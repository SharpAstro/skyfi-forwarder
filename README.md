SkyFi forwarder
===============

[![CI/CD](https://github.com/SharpAstro/skyfi-forwarder/actions/workflows/dotnet.yml/badge.svg)](https://github.com/SharpAstro/skyfi-forwarder/actions/workflows/dotnet.yml)

Makes a Sky-Watcher mount on a serial cable reachable over the network, as a SynScan WiFi adapter (SkyFi) does. It takes
the commands that arrive on UDP port 11880, hands them to the mount one at a time, and sends each reply to whoever asked.
It is for whatever talks to such an adapter: the SynScan app, EQMOD and INDI over UDP, or
[TianWen](https://github.com/SharpAstro/tianwen). Give the client the address of the computer this runs on.

- **It finds the mount by itself**, on whichever serial port that is, at 9600 or 115200 baud.
- **It carries on after trouble**: a mount that is off or does not answer, a cable that is pulled, a client that goes away.
  [What happens then](#when-something-goes-wrong).
- **It keeps stray and late commands from the mount.** Only what has the form of a mount command reaches it, and one that
  waited for more than 2 seconds is dropped, so the mount does not start to move because its cable was put back.
- **There is nothing to install.** It is a native program of about 4 MB (on Linux and macOS with a small library beside it),
  made to be left running on a small computer at the mount. There are builds for Windows (x64, ARM), 64-bit Linux (x64, ARM)
  from Debian 12, Raspberry Pi OS 12 or Ubuntu 22.04 on, and macOS 12 or later (Apple silicon).

**How far it is tested:** every change is, with TianWen's driver as the client and a simulated mount. Of the builds, CI runs
only the Linux ones on a serial port, a pseudo-terminal. It asks the Windows x64 and macOS ones no more than their version, and
never starts the Windows ARM one. Version 2 has not been on a real mount yet, nor been tried with the SynScan app, EQMOD or INDI.

## Use

Take the archive for your computer from the [releases](https://github.com/SharpAstro/skyfi-forwarder/releases) (the one for
macOS can appear there some time after the others), unpack it, keep its files together, and run:

```
skyfi-forwarder                          # look for the mount on every serial port
skyfi-forwarder COM3                     # on this port, at 9600 or 115200 baud, whichever it answers at
skyfi-forwarder COM3 9600                # exactly so, without asking the mount anything first
```

| Option | |
|---|---|
| `--listen address[:port]` | Listen on one address only. The default is every address, port 11880. On Linux and macOS a client can then no longer find the mount by itself and needs the address. |
| `--timeout ms` | How long the mount may take to answer a command, 400 by default. Keep it shorter than your program waits before it sends a command again. |
| `-v`, `--verbose` | Show every command and reply. |

What you leave out is found by asking for the mount's firmware version (`:e1`), which moves nothing. Looking on every port
opens the ports of other devices too, and opening one resets some boards, so **name the port when there is more on this
computer than the mount**. On Linux take its name from `/dev/serial/by-id/`, which is the adapter's own. `/dev/ttyUSB0` is only
the first number that was free: an adapter that was pulled out and put back can be `/dev/ttyUSB1`, and is then not found again.
Two adapters of one kind that have no serial number share one name there, so take theirs from `/dev/serial/by-path/`, which
names the socket.
Give the rate as well for a controller that restarts when its port is opened (an Arduino-based one, say): it is not ready
to be asked.

On Linux the user has to be allowed to open the port, which usually means the group `dialout`.

**Whoever can reach the port can move the telescope.** The protocol has no password, here as in the original adapter. Use it
on a network you trust, or limit it with `--listen` or a firewall.

### As a service

`/etc/systemd/system/skyfi-forwarder.service`, with the archive unpacked in `/opt/skyfi-forwarder` and the name of your own
adapter (`ls /dev/serial/by-id`):

```ini
[Unit]
Description=SkyFi forwarder
After=network.target

[Service]
ExecStart=/opt/skyfi-forwarder/skyfi-forwarder /dev/serial/by-id/usb-FTDI_FT232R_USB_UART_A50285BI-if00-port0
DynamicUser=yes
SupplementaryGroups=dialout
Restart=on-failure
RestartSec=5

[Install]
WantedBy=multi-user.target
```

## When something goes wrong

| | |
|---|---|
| The mount is off, or its cable is out | It keeps trying, and goes on when the mount is there, under another port name too if none was given. |
| The mount does not answer | The client gets nothing, as from the adapter, and the next command is sent. A late reply that is there by then is dropped, not taken for that command's. After ten silent commands in a row the port is opened again. |
| A client repeats its last command, which is still under way | It is sent and answered once. |
| A command waited for more than 2 seconds | It is dropped: a mount must not start to move because its cable was put back. |
| Another mount is found in place of the one that was lost, and no port was named | It is refused until the forwarder is started again, if it is another model or has another firmware. Two mounts that are alike in both cannot be told apart, so name the port when there are two. |
| Something else arrives on the port | It never reaches the mount. The one thing answered here is the SynScan app's question for the WiFi adapter's mode. |
| The port is taken, or the network fails for good | The program ends with exit code 1, for a service manager to start again. |

## Since version 1

The arguments are the same. Version 1 took the first serial port when it was given none, hung or ended when the mount did not
answer or its cable was pulled, and passed on to the mount whatever arrived.

## Build and test

```bash
dotnet build
dotnet test --project src/SkyFi.Forwarder.Tests                       # in memory, milliseconds
dotnet run --project src/SkyFi.Forwarder.EndToEnd -- -explicit only   # TianWen's Skywatcher driver, over UDP, to its simulated mount
dotnet publish src/SkyFi.Forwarder -c Release -r linux-arm64          # the native program; needs that platform's linker
python3 tests/smoke.py <the published program>                        # Linux: the program on a pseudo-terminal
```

With the [Serial.Lib](https://github.com/SharpAstro/Serial.Lib) clone beside this one the build uses its source; add
`-c Release -p:UseLocalSerialLib=false` to build against the package, as CI does.

The program knows only where a frame of the protocol starts and ends
([Sky-Watcher's description](https://inter-static.skywatcher.com/downloads/skywatcher_motor_controller_command_set.pdf)).
What the frames mean is between the client and the mount. TianWen.Lib, which does know, is used by the end-to-end tests
only: linked into the program it would make a download of a few megabytes one of 50.

## License

MIT, see [LICENSE](LICENSE). [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) names what is linked into the program.
