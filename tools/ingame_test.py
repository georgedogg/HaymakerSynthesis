"""Scripted remote player for testing against the real game (which hosts via diag_host.flag).

The script runs a second sidecar as a client and joins the in-game host. It then checks that the
host's sandbox item reaches it, and shares an item of its own. Next it walks up to the host's
player and punches it until it is knocked out. Finally it confirms from UE4SS.log that the game
applied damage, ran the knock-out and respawned.
With "mma" as the 6th argument the host runs an MMA server (diag_mma.flag): the script waits for the
round to start, knocks the host out, and checks the fight result and the next fight.
Usage: python -I ingame_test.py <sidecar.exe> <gamedir> <workdir> <UE4SS.log> [punch=1] [mma]
"""
import os, subprocess, sys, time, math, urllib.parse

exe, gamedir, work, log = sys.argv[1:5]
do_punch = len(sys.argv) < 6 or sys.argv[5] != "0"
mma = len(sys.argv) > 6 and sys.argv[6] == "mma"
name = f"HMPIngame_{os.getpid()}"
os.makedirs(work, exist_ok=True)
proc = subprocess.Popen([exe, "--pipe", name, "--gamedir", gamedir, "--moddir", work])
for _ in range(100):
    try:
        w = open(rf"\\.\pipe\{name}_in", "wb", buffering=0); break
    except OSError:
        time.sleep(0.1)
r = open(rf"\\.\pipe\{name}_out", "rb", buffering=0)
buf = b""
events = []


def frame(*cmds):
    global buf
    w.write(("".join(c + "\n" for c in cmds) + ".\n").encode())
    out = []
    while True:
        while b"\n" not in buf:
            buf += r.read(65536)
        line, buf = buf.split(b"\n", 1)
        line = line.decode()
        if line == ".":
            return out
        out.append(line)
        if line.startswith("E "):
            events.append(line)


Q = "0 0 0 1"


def pose(root, head, lh, rh, rvel=(0, 0, 0)):
    f = lambda v: " ".join(f"{c:.1f}" for c in v)
    return f"P {f(root)} 180 {f(head)} {Q} {f(lh)} {Q} {f(rh)} {Q} 0 0 0 {f(rvel)} 0"


def run(seconds, make_cmds=lambda t: [], until=None):
    t0 = time.time(); last = []
    while time.time() - t0 < seconds:
        last = frame(*make_cmds(time.time() - t0))
        if until and until(last):
            return last
        time.sleep(1 / 60)
    return last


def check(label, ok, extra=""):
    print(("PASS " if ok else "FAIL ") + label + (f"  {extra}" if extra else ""))
    return ok


frame("JOIN 127.0.0.1%3A27791 % HMP%20Ingame%20Test")
run(15, until=lambda out: any(l.startswith("S client") for l in out))
state = [l for l in frame() if l.startswith("S ")]
check("joined in-game host", state and state[0].startswith("S client"), state[0][:60] if state else "")
local_id = int(state[0].split()[2]) if state else 1

if mma:
    check("server is in MMA mode", state[0].split()[12] == "1" if state and len(state[0].split()) > 12 else False, state[0][-20:] if state else "")
    mt = run(15, until=lambda out: any(l.startswith("MT 2 ") for l in out))
    mts = [l for l in mt if l.startswith("MT ")]
    check("round 1 started (intro, then fight)", any(l.startswith("MT 2 1 ") for l in mts), mts[0][:80] if mts else "no MT line")
    if mts:
        t = mts[0].split()
        check("fighters are host (red) and us (blue)", t[5] == "0" and t[6] == str(local_id), f"red {t[5]} blue {t[6]}")
else:
    # Host's sandbox item (spawned by the game after its map loaded) should arrive as an announce.
    run(40, until=lambda out: any(e.startswith("E OBJ ") for e in events))
    objs = [e for e in events if e.startswith("E OBJ ")]
    check("received host's sandbox item", bool(objs), objs[0][:110] if objs else "none within 40 s")

# Where is the host?
host = None
for _ in range(120):
    for l in frame():
        if l.startswith("R 0 "):
            t = l.split(); host = dict(time=int(t[5]), root=[float(x) for x in t[6:9]], head=[float(x) for x in t[10:13]], hp=float(t[3]))
    if host: break
    time.sleep(1 / 60)
check("host pose received", host is not None, str(host)[:100])
if not host:
    sys.exit(1)

hx, hy, hz = host["head"]
me_root = (hx + 70, hy, host["root"][2])
me_head = (hx + 70, hy, hz)
idle_l = (hx + 50, hy + 25, hz - 40)
idle_r = (hx + 50, hy - 25, hz - 40)

# Share an item of our own (steel pipe) right next to the host, then wave it about.
oid = local_id * 16777216 + 77 * 65536 + 1
cls = "/Game/External_Content/BP_SteelPipee.BP_SteelPipee_C"
frame(f"OA {oid} 0 {cls} {hx + 30:.1f} {hy + 30:.1f} {hz - 60:.1f} 0 0 0 1 0 0 0 1")
run(1.5, lambda t: [f"OS {oid} {hx + 30 + 20 * math.sin(t * 6):.1f} {hy + 30:.1f} {hz - 60:.1f} 0 0 0 1 0 0 0 1",
                    pose(me_root, me_head, idle_l, idle_r)])
frame(f"OS {oid} {hx + 30:.1f} {hy + 30:.1f} {hz - 60:.1f} 0 0 0 1 0 0 0 2")

punches = 0
if do_punch:
    # Punch the host's head until it's knocked out: hand travels from our shoulder to its face at 9 m/s.
    for punches in range(1, 9):
        for i in range(18):
            k = i / 17
            rh = (hx + 50 - 45 * k, hy, hz - 25 + 20 * k)
            frame(pose(me_root, me_head, idle_l, rh, (-900, 0, 60)))
            time.sleep(1 / 60)
        host_t = next((int(l.split()[5]) for l in frame() if l.startswith("R 0 ")), host["time"])
        frame(f"H 0 1 0 {hx + 6:.1f} {hy:.1f} {hz - 6:.1f} -900 0 60 {host_t} 0", pose(me_root, me_head, idle_l, idle_r))
        run(0.35, lambda t: [pose(me_root, me_head, idle_l, idle_r)])
        if any(e.startswith("E DMG") and e.split()[15] == "1" for e in events):
            break
    dmg = [e for e in events if e.startswith("E DMG")]
    check(f"host took validated damage ({len(dmg)} hits from {punches} punches)", bool(dmg), dmg[-1][:90] if dmg else "")
    check("host knocked out", any(e.split()[15] == "1" for e in dmg))
    if mma:
        res = run(3, lambda t: [pose(me_root, me_head, idle_l, idle_r)], until=lambda out: any(l.startswith("MT 4 ") for l in out))
        mt = [l for l in res if l.startswith("MT 4 ")]
        result = urllib.parse.unquote(mt[0].split()[9]) if mt else ""
        check("fight over: we win by KO", "wins by KO" in result, result)
        ko_at = max(i for i, e in enumerate(events) if e.startswith("E DMG") and e.split()[15] == "1")
        down = [l for l in res if l.startswith("R 0 ")]
        check("host stays down during the result", not any(e.startswith("E STATE 0 100") for e in events[ko_at:])
              and (not down or down[-1].split()[4] == "4"), down[-1][:40] if down else "")
        nxt = run(14, lambda t: [pose(me_root, me_head, idle_l, idle_r)], until=lambda out: any(l.startswith("MT 1 ") for l in out))
        check("next fight starts (rematch with two players)", any(l.startswith("MT 1 1 ") for l in nxt))
        check("host gets up for the next fight", any(e.startswith("E STATE 0 100") for e in events[ko_at:]))
    run(9, lambda t: [pose(me_root, me_head, idle_l, idle_r)],
        until=lambda out: any(e.startswith("E STATE 0 100") for e in events))
    check("host back up with full health", any(e.startswith("E STATE 0 100") for e in events))
    if mma:
        check("told to go to our corner", any(e.startswith(f"E TP {local_id} 1") for e in events))
    k = [l for l in frame() if l.startswith("K ")]
    check("scoreboard counts the knock-out", any(l.split()[1] == str(local_id) and l.split()[2] == "1" for l in k), " | ".join(k))

frame("LEAVE")
time.sleep(1)
w.close(); r.close()
proc.wait(5)
text = open(log, encoding="utf-8", errors="replace").read().splitlines()
mp = [l for l in text if "[HaymakerMP]" in l]
for key in ["hook installed", "hosting", "loaded; test item spawn", "diag: pawn", "avatar created", "shared item",
            "took ", "knocked out", "respawned", "mma:", "tick error", "error", "failed"]:
    hits = [l for l in mp if key in l]
    print(f"log {key!r}: {len(hits)}", (hits[-1].split("[HaymakerMP]")[-1][:150] if hits else ""))
