"""End-to-end test of the sidecar pipe protocol without the game.

Starts two sidecar processes (host + client), speaks the same line protocol the Lua bridge uses,
hosts a password-protected server, discovers it over LAN, joins it, streams poses both ways and
lands a validated punch. Usage: python -I pipe_harness.py <path-to-HaymakerMP.Sidecar.exe> <gamedir> <workdir>
"""
import os, subprocess, sys, time, math

exe, gamedir, work = sys.argv[1], sys.argv[2], sys.argv[3]


class Game:
    def __init__(self, tag):
        self.tag = tag
        self.dir = os.path.join(work, tag)
        os.makedirs(self.dir, exist_ok=True)
        name = f"HMPTest_{tag}_{os.getpid()}"
        self.proc = subprocess.Popen([exe, "--pipe", name, "--gamedir", gamedir, "--moddir", self.dir])
        for _ in range(100):
            try:
                self.w = open(rf"\\.\pipe\{name}_in", "wb", buffering=0)
                break
            except OSError:
                time.sleep(0.1)
        else:
            raise SystemExit(f"{tag}: sidecar pipe never appeared")
        time.sleep(0.05)
        self.r = open(rf"\\.\pipe\{name}_out", "rb", buffering=0)
        self.buf = b""
        self.events = []
        self.status = None
        self.objects = {}
        self.remotes = {}
        self.servers = []
        self.me = None

    def readline(self):
        while b"\n" not in self.buf:
            chunk = self.r.read(4096)
            if not chunk:
                raise SystemExit(f"{self.tag}: pipe closed")
            self.buf += chunk
        line, self.buf = self.buf.split(b"\n", 1)
        return line.decode()

    def frame(self, *cmds):
        self.w.write(("".join(c + "\n" for c in cmds) + ".\n").encode())
        self.remotes = {}
        listing = None
        while True:
            line = self.readline()
            if line == ".":
                break
            t = line.split(" ")
            if t[0] == "S":
                self.status = t
            elif t[0] == "R":
                self.remotes[int(t[1])] = t
            elif t[0] == "O":
                self.objects[int(t[1])] = (int(t[2]), int(t[-1]))
            elif t[0] == "M":
                self.me = t
            elif t[0] == "E":
                self.events.append(t)
            elif t[0] == "B":
                listing = (listing or []) + [t]
        if listing is not None:
            self.servers = listing
        return self

    def close(self):
        self.w.close(); self.r.close()
        try:
            self.proc.wait(5)
        except subprocess.TimeoutExpired:
            self.proc.kill()


def pose(rx, ry, rz, rhand=None, rvel=(0, 0, 0)):
    head = (rx, ry, rz + 170)
    lh = (rx + 20, ry + 25, rz + 120)
    rh = rhand or (rx + 20, ry - 25, rz + 120)
    q = (0, 0, 0, 1)
    f = lambda v: " ".join(f"{x:.3f}" for x in v)
    return f"P {f((rx, ry, rz))} 0 {f(head)} {f(q)} {f(lh)} {f(q)} {f(rh)} {f(q)} 0 0 0 {f(rvel)} 0"


def pump(games, seconds, until=None, cmds=None):
    end = time.time() + seconds
    while time.time() < end:
        for g in games:
            g.frame(*(cmds.get(g.tag, []) if cmds else []))
        if until and until():
            return True
        time.sleep(1 / 72)  # game frame rate
    return False


def check(cond, msg):
    print(("PASS " if cond else "FAIL ") + msg)
    if not cond:
        global failed
        failed = True


failed = False
host, cli = Game("host"), Game("client")
try:
    host.frame("HOST Harness%20Arena 4 secret 3 1 1 LvHotelLobby 5 27790")
    check(any(e[1] == "HOSTING" for e in host.events), "host started")
    pump([host], 0.5)
    check(host.status[1] == "host", f"host state = {host.status[1]}")

    # Browser: LAN discovery should find it.
    cli.frame("REFRESH")
    found = pump([host, cli], 5, until=lambda: any("Harness" in s[2] for s in cli.servers), cmds={"client": ["LIST"]})
    check(found, f"LAN browser found server ({len(cli.servers)} listed)")
    row = next((s for s in cli.servers if "Harness" in s[2]), None)
    if row:
        check(row[4] == "1" and row[5] == "4" and row[9] == "1" and row[11] == "1",
              f"row players=1/4 pw=1 compatible=1 ping={row[6]}ms -> {row[1]}")
    addr = row[1] if row else "127.0.0.1%3A27790"

    # Wrong password first.
    cli.frame(f"JOIN {addr} nope Harness%20Arena")
    pump([host, cli], 4, until=lambda: any(e[1] == "REJECT" for e in cli.events))
    check(any(e[1] == "REJECT" and "password" in e[2].lower() for e in cli.events), "wrong password rejected")

    cli.frame(f"JOIN {addr} secret Harness%20Arena")
    ok = pump([host, cli], 5, until=lambda: cli.status[1] == "client" and host.status[4] == "2")
    check(ok, f"client joined (client={cli.status[1]} host players={host.status[4]})")
    cid = int(cli.status[2])

    held = "20 0 100 0 0 0 1 0 0 0 1"
    rest = "20 0 100 0 0 0 1 0 0 0 2"
    host.frame(f"OA 8 0 TestBat {held}")
    check(pump([host, cli], 2, until=lambda: any(e[1] == "OBJ" for e in cli.events)), "shared bat announced")
    cli.frame(f"OS 8 {held}")
    check(pump([host, cli], 1, until=lambda: cli.objects.get(8) == (0, 1)), "guest receives contested grab correction")
    host.frame(f"OS 8 {rest}")
    check(pump([host, cli], 1, until=lambda: cli.objects.get(8) == (0, 2)), "guest receives release")
    cli.frame(f"OS 8 {held}")
    check(pump([host, cli], 1, until=lambda: host.objects.get(8) == (cid, 1)), "host sees guest take released bat")

    # Pose streaming both ways at 72 fps for 1.5 s; client walks +X.
    t0 = time.time()
    jitter = []
    last = None
    while time.time() - t0 < 1.5:
        x = 300 + (time.time() - t0) * 100
        cli.frame(pose(x, 0, 0).rsplit(" ", 1)[0] + " 192"); host.frame(pose(0, 0, 0))
        if cid in host.remotes:
            rx = float(host.remotes[cid][6])
            if last is not None:
                jitter.append(rx - last)
            last = rx
        time.sleep(1 / 72)
    check(cid in host.remotes and 0 in cli.remotes, "both sides see the other's pose")
    check(int(host.remotes[cid][-1]) == 192, "fourth fighter preset reaches host")
    back = sum(1 for d in jitter if d < -0.5)
    check(back == 0, f"remote motion monotonic (no snaps backwards; {len(jitter)} samples)")
    check(abs(last - (300 + 150 - 6)) < 25, f"interpolated position ~{last:.0f} (sent up to 450, 60 ms default delay)")

    # Client punches host in the head: hand at host's face moving 900 cm/s.
    fist = (8, 0, 160)
    for _ in range(30):
        cli.frame(pose(60, 0, 0, rhand=fist, rvel=(-900, 0, 0))); host.frame(pose(0, 0, 0))
        time.sleep(1 / 72)
    ttime = int(cli.remotes[0][5])
    cli.frame(f"H 0 1 0 {fist[0]} {fist[1]} {fist[2]} -900 0 0 {ttime} 0")
    pump([host, cli], 2, until=lambda: any(e[1] == "DMG" for e in host.events))
    dmg = [e for e in host.events if e[1] == "DMG"]
    check(len(dmg) == 1 and dmg[0][3] == "0", f"host received exactly one DMG event on itself: {dmg[0][2:9] if dmg else None}")
    pump([host, cli], 0.5)
    check(host.me and float(host.me[1]) < 100, f"host health now {host.me[1] if host.me else '?'}")

    for dest in ("LvOctagon", "LvHotelLobby"):
        host.frame("MAP " + dest)
        check(pump([host, cli], 3, until=lambda: cli.status[6] == dest), "follow host to " + dest)
        pump([host, cli], 0.25)
        check(not cli.remotes and not host.remotes, "no old poses during travel")
        cli.frame(pose(100, 0, 0))
        host.frame(pose(0, 0, 0))
        check(pump([host, cli], 2, until=lambda: cid in host.remotes and 0 in cli.remotes), "poses resume")

    cli.frame("LEAVE")
    pump([host, cli], 2, until=lambda: host.status[4] == "1")
    check(host.status[4] == "1", "host sees client leave")
    cli.frame(f"JOIN {addr} secret Harness%20Arena")
    check(pump([host, cli], 4, until=lambda: cli.status[1] == "client" and host.status[4] == "2"), "rejoin")
finally:
    host.close(); cli.close()
print("RESULT:", "FAIL" if failed else "ALL PASS")
sys.exit(1 if failed else 0)
