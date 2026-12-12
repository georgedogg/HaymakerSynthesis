"""Server visibility against real Steam, with two sidecars on this PC (same Steam account).

Checks: a Public server shows up in the worldwide Steam list; Friends-only and Private servers do not;
a friends-only server refuses a LAN/direct-IP join with a clear message; the Steam friends list can be read.
Steam can't connect an account to itself over P2P, so joining as a friend needs a second account/PC.
Usage: python -I steam_visibility_test.py <HaymakerMP.Sidecar.exe> <gamedir> <workdir>
"""
import os, subprocess, sys, time, urllib.parse

exe, gamedir, work = sys.argv[1:4]


class Car:
    def __init__(self, tag):
        d = os.path.join(work, tag); os.makedirs(d, exist_ok=True)
        name = f"HMPVis_{tag}_{os.getpid()}"
        self.proc = subprocess.Popen([exe, "--pipe", name, "--gamedir", gamedir, "--moddir", d])
        for _ in range(100):
            try:
                self.w = open(rf"\\.\pipe\{name}_in", "wb", buffering=0); break
            except OSError:
                time.sleep(0.1)
        time.sleep(0.05)
        self.r = open(rf"\\.\pipe\{name}_out", "rb", buffering=0)
        self.buf = b""; self.events = []

    def frame(self, *cmds):
        self.w.write(("".join(c + "\n" for c in cmds) + ".\n").encode())
        out = []
        while True:
            while b"\n" not in self.buf:
                self.buf += self.r.read(65536)
            line, self.buf = self.buf.split(b"\n", 1)
            line = line.decode()
            if line == ".": return out
            out.append(line)
            if line.startswith("E "): self.events.append(line)

    def close(self):
        try: self.frame("LEAVE"); self.w.close(); self.r.close(); self.proc.wait(5)
        except Exception: self.proc.kill()


def check(label, ok, extra=""):
    print(("PASS " if ok else "FAIL ") + label + (f"  {extra}" if extra else ""))
    return ok


def listed(browser, server_name, seconds=25):
    """Is a server with this name in the browser's Steam (internet) list?"""
    end = time.time() + seconds
    browser.frame("REFRESH")
    last_refresh = time.time()
    while time.time() < end:
        if time.time() - last_refresh > 6: browser.frame("REFRESH"); last_refresh = time.time()
        for l in browser.frame("LIST"):
            t = l.split(" ")
            if t[0] == "B" and t[12] == "Steam" and urllib.parse.unquote(t[2]) == server_name:
                return True
        time.sleep(0.5)
    return False


host, browser = Car("host"), Car("browser")
time.sleep(2)
st = [l for l in host.frame() if l.startswith("S ")][0].split()
if not check("Steam available in sidecar", st[9] == "1"):
    host.close(); browser.close(); sys.exit(1)

# HOST name max password visibility pvp ff map respawn port chooseMap mode rounds roundSecs ai
for vis, label in [(0, "Public"), (1, "Friends only"), (2, "Private")]:
    nm = f"HMP vis test {label} {os.getpid()}"
    host.frame(f"HOST {urllib.parse.quote(nm)} 4 % {vis} 1 1 LvOctagon 5 27795 1 1 3 120 0")
    time.sleep(1)
    s = [l for l in host.frame() if l.startswith("S ")][0].split()
    check(f"{label}: hosting, visibility reported as {vis}", s[1] == "host" and s[13] == str(vis), " ".join(s[12:15]))
    seen = listed(browser, nm, 25 if vis == 0 else 15)
    check(f"{label}: {'in' if vis == 0 else 'not in'} the worldwide Steam list", seen == (vis == 0))
    if vis == 1:
        # A LAN / direct-IP join must be refused with the friends-only explanation.
        browser.frame("JOIN 127.0.0.1%3A27795 % %")
        end = time.time() + 10
        while time.time() < end and not any(e.startswith("E REJECT") for e in browser.events):
            browser.frame(); time.sleep(0.1)
        rej = [urllib.parse.unquote(e.split(" ", 2)[2]) for e in browser.events if e.startswith("E REJECT")]
        check("Friends only: direct-IP join refused", any("friends-only" in r for r in rej), rej[-1][:90] if rej else "no reject")
    host.frame("LEAVE"); time.sleep(1)

# Friends list (names are not printed).
f = [l for l in host.frame("FRIENDS") if l.startswith("F ")]
check("Steam friends list read", f and f[-1] == "F end", f"{len(f) - 1} friends, {sum(1 for l in f[:-1] if l.split()[3] == '1')} online")

host.close(); browser.close()
