#!/usr/bin/env python3
"""Runs a published skyfi-forwarder on a serial port that is a pseudo-terminal, plays the mount at its other end, and
asks for the firmware over UDP. Then the cable is pulled, and is back under another device name. What the unit tests
cannot see: the native binary, the operating system's serial driver and sockets, and SIGTERM.

    python3 tests/smoke.py <path to skyfi-forwarder>

Linux only: Windows has no pseudo-terminal that is a COM port, and on macOS nobody has tried it.
"""

import os
import select
import signal
import socket
import subprocess
import sys
import tempfile
import time
import tty

DEADLINE_SECONDS = 30
ANSWERS = {b":e1\r": b"=042723\r", b":f1\r": b"=101\r"}


def main(program: str) -> int:
    with tempfile.TemporaryDirectory() as folder:
        return run(program, os.path.join(folder, "by-id"))


def run(program: str, name: str) -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
        probe.bind(("127.0.0.1", 0))
        address = probe.getsockname()

    mount, port = plug_in(name)
    # The port is named and the rate is not, so the forwarder has to ask for the mount first.
    forwarder = subprocess.Popen([program, name, "--listen", f"{address[0]}:{address[1]}", "--verbose"])
    client = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        for is_back in (False, True):
            if is_back:
                before = os.ttyname(port)
                os.close(mount)
                os.close(port)
                mount, port = plug_in(name)
                if os.ttyname(port) == before:
                    print("FAILED: no premise, the adapter is back under its old device name")
                    return 1
            for command, answer in ANSWERS.items():
                reply = ask(client, address, mount, forwarder, command)
                if reply != answer:
                    print(f"FAILED{' after the cable was pulled' if is_back else ''}: {command!r} was answered {reply!r}, not {answer!r}")
                    return 1
    finally:
        client.close()
        forwarder.send_signal(signal.SIGTERM)
        try:
            code = forwarder.wait(timeout=10)
        except subprocess.TimeoutExpired:
            forwarder.kill()
            code = None
    if code != 0:
        print(f"FAILED: after SIGTERM it ended with {code}, not 0" if code is not None else "FAILED: SIGTERM did not end it")
        return 1
    print("passed")
    return 0


def plug_in(name: str):
    """A new device with a link to it, as udev keeps in /dev/serial/by-id. While a program has the old device open, the new one gets another number, as a USB adapter does."""
    mount, port = os.openpty()
    tty.setraw(port)
    if os.path.lexists(name):
        os.unlink(name)
    os.symlink(os.ttyname(port), name)
    return mount, port


def ask(client, address, mount, forwarder, command):
    """Sends the command as a client does, again every half second, and answers as the mount until the reply is here."""
    deadline = time.monotonic() + DEADLINE_SECONDS
    received = b""
    send_next = 0.0
    while time.monotonic() < deadline:
        if forwarder.poll() is not None:
            raise SystemExit(f"FAILED: the forwarder ended with {forwarder.returncode}")
        if time.monotonic() >= send_next:
            client.sendto(command, address)
            send_next = time.monotonic() + 0.5
        readable, _, _ = select.select([mount, client], [], [], 0.5)
        if mount in readable:
            received += os.read(mount, 256)
            while b"\r" in received:
                line, received = received.split(b"\r", 1)
                os.write(mount, ANSWERS.get(line + b"\r", b"!0\r"))
        if client in readable:
            return client.recvfrom(256)[0]
    return None


if __name__ == "__main__":
    sys.exit(main(sys.argv[1]))
