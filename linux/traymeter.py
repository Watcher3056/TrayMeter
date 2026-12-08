#!/usr/bin/env python3
"""TrayMeter for Linux.

CPU, GPU, RAM, disk and network as live graphs in the tray (X11 and Wayland),
an optional desktop widget, and the top-3 programs behind every graph.

Works with any StatusNotifier tray: KDE Plasma, GNOME (AppIndicator extension,
preinstalled on Ubuntu), Xfce, Cinnamon, MATE, Budgie, LXQt, Sway/Hyprland
with Waybar, and others.

Needs Python 3.8+, PyGObject (GTK 3, cairo) and Ayatana AppIndicator.
Optional: gtk-layer-shell, so the desktop widget stays under windows on
Wayland (KDE, Sway, Hyprland...).
"""

import argparse
import ctypes
import ctypes.util
import glob
import json
import math
import os
import shutil
import signal
import subprocess
import sys
import tempfile
import time

VERSION = "1.2.0"

CPU, GPU, RAM, DISK, NET = range(5)
COUNT = 5
SHORT = ["CPU", "GPU", "RAM", "DISK", "NET"]
IDS = ["cpu", "gpu", "ram", "disk", "net"]
MENU_NAMES = ["CPU — processor", "GPU — graphics", "RAM — memory",
              "Disk — read & write", "Network — download & upload"]
UNITS = ["%", "%", "%", "MB/s", "Mbit/s"]
METRIC_RGB = [(76, 194, 255), (108, 203, 95), (196, 146, 255), (255, 188, 66), (255, 122, 168)]
SECOND_RGB = (235, 235, 235)
HOT_RGB = (255, 99, 99)
INK = (255, 255, 255)
HOT_AT = 90.0
HIST_LEN = 64
WINDOW_SEC = 5.0          # top-3 is a 5-second average
HINT = "Click: system monitor · Right-click: menu\nDrag to move"
DEBUG = bool(os.environ.get("TRAYMETER_DEBUG"))


def debug(*args):
    if DEBUG:
        print("[traymeter]", *args, file=sys.stderr, flush=True)


def is_rate(m):
    return m >= DISK


def clamp(v):
    return max(0.0, min(100.0, float(v)))


def read_text(path):
    try:
        with open(path, "rb") as f:
            return f.read().decode("utf-8", "replace")
    except OSError:
        return None


def pid_dirs():
    try:
        return [n for n in os.listdir("/proc") if n.isdigit()]
    except OSError:
        return []


def fmt_rate(v):
    if v < 0.05:
        return "0"
    if v < 10:
        return "%.1f" % v
    if v < 10000:
        return "%d" % round(v)
    return "%dk" % round(v / 1000)


# ------------------------------------------------------------------ GPU sources

class Nvml:
    """NVIDIA: utilization from libnvidia-ml (comes with the driver)."""

    class _Util(ctypes.Structure):
        _fields_ = [("gpu", ctypes.c_uint), ("memory", ctypes.c_uint)]

    def __init__(self):
        self.ok = False
        self.handles = []
        try:
            lib = ctypes.CDLL(ctypes.util.find_library("nvidia-ml") or "libnvidia-ml.so.1")
            if lib.nvmlInit_v2() != 0:
                return
            count = ctypes.c_uint(0)
            if lib.nvmlDeviceGetCount_v2(ctypes.byref(count)) != 0:
                return
            for i in range(count.value):
                h = ctypes.c_void_p()
                if lib.nvmlDeviceGetHandleByIndex_v2(i, ctypes.byref(h)) == 0:
                    self.handles.append(h)
            self.lib = lib
            self.ok = bool(self.handles)
        except (OSError, AttributeError):
            pass

    def busy(self):
        best = None
        for h in self.handles:
            u = Nvml._Util()
            if self.lib.nvmlDeviceGetUtilizationRates(h, ctypes.byref(u)) == 0:
                best = max(best or 0, u.gpu)
        return best


class DrmClients:
    """GPU time per program from /proc/<pid>/fdinfo (Linux 5.19+: amdgpu, i915, xe, nouveau, ...).

    Gives per-program GPU for the top-3 and, without NVIDIA/AMD counters, the total as well:
    busiest engine across all programs, the way Windows Task Manager counts it."""

    def __init__(self):
        self.fds = {}             # pid -> [fd]
        self.scanned = 0.0
        self.prev = {}            # (pid, client, engine) -> ns
        self.prev_t = None
        self.found = False

    def _rescan(self):
        fds = {}
        for d in pid_dirs():
            base = "/proc/%s/fd" % d
            try:
                names = os.listdir(base)
            except OSError:
                continue          # other users' programs: not readable, skip
            for fd in names:
                try:
                    if os.readlink(base + "/" + fd).startswith("/dev/dri/"):
                        fds.setdefault(int(d), []).append(fd)
                except OSError:
                    pass
        self.fds = fds
        self.scanned = time.monotonic()

    def sample(self):
        now = time.monotonic()
        if now - self.scanned > 10:
            self._rescan()
        cur, capacity, seen = {}, {}, set()
        for pid, fds in self.fds.items():
            for fd in fds:
                txt = read_text("/proc/%d/fdinfo/%s" % (pid, fd))
                if not txt or "drm-engine-" not in txt:
                    continue
                info = {}
                for line in txt.splitlines():
                    k, _, v = line.partition(":")
                    info[k.strip()] = v.strip()
                client = (info.get("drm-pdev", ""), info.get("drm-client-id", "%d/%s" % (pid, fd)))
                if client in seen:
                    continue
                seen.add(client)
                for k, v in info.items():
                    if k.startswith("drm-engine-capacity-"):
                        capacity[(client[0], k[20:])] = max(1, int(v.split()[0] or 1))
                    elif k.startswith("drm-engine-"):
                        try:
                            cur[(pid, client, k[11:])] = int(v.split()[0])
                        except (ValueError, IndexError):
                            pass
        total, by_pid = None, {}
        if self.prev_t is not None and cur:
            dt = now - self.prev_t
            engines, per = {}, {}
            for key, ns in cur.items():
                old = self.prev.get(key)
                if old is None or dt <= 0:
                    continue
                pid, client, eng = key
                pct = max(0.0, (ns - old) / (dt * 1e9) * 100.0) / capacity.get((client[0], eng), 1)
                ek = (client[0], eng)
                engines[ek] = engines.get(ek, 0.0) + pct
                pk = (pid, ek)
                per[pk] = per.get(pk, 0.0) + pct
            for (pid, _), pct in per.items():
                by_pid[pid] = max(by_pid.get(pid, 0.0), pct)
            if engines:
                total = min(100.0, max(engines.values()))
                self.found = True
        self.prev, self.prev_t = cur, now
        return total, by_pid


# ------------------------------------------------------------------ system readings

class Metrics:
    def __init__(self):
        self.cpu = self.gpu = self.ram = 0.0
        self.disk_r = self.disk_w = self.net_d = self.net_u = 0.0
        self.ram_used_gb = self.ram_total_gb = 0.0
        self.gpu_by_pid = {}
        self._cpu = self._disk = self._net = self._t = None
        self.nvml = Nvml()
        self.busy_files = sorted(glob.glob("/sys/class/drm/card[0-9]*/device/gpu_busy_percent"))
        self.drm = DrmClients()
        self.direct_gpu = self.nvml.ok or bool(self.busy_files)
        self.sample(True)

    @property
    def gpu_ok(self):
        return self.direct_gpu or self.drm.found

    def sample(self, want_drm):
        now = time.monotonic()
        dt = now - self._t if self._t else 0.0
        self._t = now

        st = read_text("/proc/stat")
        if st:
            v = [int(x) for x in st.split("\n", 1)[0].split()[1:9]]
            idle, total = v[3] + v[4], sum(v)
            if self._cpu and total > self._cpu[0]:
                d = total - self._cpu[0]
                self.cpu = clamp(100.0 * (d - (idle - self._cpu[1])) / d)
            self._cpu = (total, idle)

        mi = read_text("/proc/meminfo")
        if mi:
            kv = {}
            for line in mi.splitlines():
                k, _, rest = line.partition(":")
                parts = rest.split()
                if parts:
                    kv[k] = int(parts[0])
            total = kv.get("MemTotal", 0)
            avail = kv.get("MemAvailable", kv.get("MemFree", 0))
            if total:
                self.ram_total_gb = total / 1048576.0
                self.ram_used_gb = (total - avail) / 1048576.0
                self.ram = clamp(100.0 * (total - avail) / total)

        disk = self._disk_bytes()
        if disk and self._disk and dt > 0:
            self.disk_r = max(0, disk[0] - self._disk[0]) / dt / 1048576.0
            self.disk_w = max(0, disk[1] - self._disk[1]) / dt / 1048576.0
        self._disk = disk

        net = self._net_bytes()
        if net and self._net and dt > 0:
            self.net_d = max(0, net[0] - self._net[0]) * 8 / dt / 1e6
            self.net_u = max(0, net[1] - self._net[1]) * 8 / dt / 1e6
        self._net = net

        g = None
        if self.nvml.ok:
            g = self.nvml.busy()
        if g is None and self.busy_files:
            vals = [int(read_text(f) or -1) for f in self.busy_files]
            vals = [x for x in vals if x >= 0]
            g = max(vals) if vals else None
        if want_drm:
            total, self.gpu_by_pid = self.drm.sample()
            if g is None:
                g = total
        if g is not None:
            self.gpu = clamp(g)

    @staticmethod
    def _disk_bytes():
        txt = read_text("/proc/diskstats")
        if not txt:
            return None
        r = w = 0
        for line in txt.splitlines():
            f = line.split()
            if len(f) < 10:
                continue
            name = f[2]
            if name.startswith(("loop", "ram", "zram", "dm-", "md", "sr", "fd")):
                continue
            if not os.path.exists("/sys/block/" + name):   # partitions aren't in /sys/block
                continue
            r += int(f[5]) * 512
            w += int(f[9]) * 512
        return r, w

    @staticmethod
    def _net_bytes():
        txt = read_text("/proc/net/dev")
        if not txt:
            return None
        rx = tx = 0
        for line in txt.splitlines()[2:]:
            name, _, rest = line.partition(":")
            name = name.strip()
            if name == "lo" or name.startswith(("veth", "docker", "br-", "virbr")):
                continue
            f = rest.split()
            if len(f) >= 9:
                rx += int(f[0])
                tx += int(f[8])
        return rx, tx


class History:
    def __init__(self):
        self.h = [[[0.0] * HIST_LEN for _ in range(2 if is_rate(m) else 1)] for m in range(COUNT)]
        self.now = [[0.0] * (2 if is_rate(m) else 1) for m in range(COUNT)]
        self.scale = [1.0 if is_rate(m) else 100.0 for m in range(COUNT)]
        self.newest = 0
        self.ram_used = self.ram_total = 0.0
        self.gpu_ok = True

    def set(self, m, a, b=0.0):
        self.now[m][0] = a
        self.h[m][0][self.newest] = a
        if is_rate(m):
            self.now[m][1] = b
            self.h[m][1][self.newest] = b

    def push(self, x):
        self.newest = (self.newest + 1) % HIST_LEN
        self.set(CPU, x.cpu)
        self.set(GPU, x.gpu)
        self.set(RAM, x.ram)
        self.set(DISK, x.disk_r, x.disk_w)
        self.set(NET, x.net_d, x.net_u)
        self.ram_used, self.ram_total, self.gpu_ok = x.ram_used_gb, x.ram_total_gb, x.gpu_ok
        self.update_scales()

    def update_scales(self):
        # rates have no 100%: scale to the busiest moment on screen, rounded to 1-2-5
        for m in (DISK, NET):
            top = max(1.0, max(max(s) for s in self.h[m]))
            p = 10 ** math.floor(math.log10(top))
            self.scale[m] = next((f * p for f in (1, 2, 5, 10) if f * p >= top), 10 * p)

    def hot(self, m):
        return not is_rate(m) and self.now[m][0] >= HOT_AT

    def main(self, m):
        if m == GPU and not self.gpu_ok:
            return "–"
        if is_rate(m):
            return fmt_rate(self.now[m][0] + self.now[m][1])
        return "%d" % round(self.now[m][0])

    def label(self, m):
        if is_rate(m):
            return "%s↓ %s↑" % (fmt_rate(self.now[m][0]), fmt_rate(self.now[m][1]))
        return self.main(m) + "%"

    @staticmethod
    def demo():
        import random
        rnd = random.Random(5)
        h = History()
        for i in range(HIST_LEN):
            h.newest = i
            r = rnd.random()
            h.set(CPU, max(1, min(99, 22 + 14 * math.sin(i * 0.7) + r * 12)))
            h.set(GPU, max(1, min(99, 64 + 9 * math.sin(i * 0.3) + r * 6)))
            h.set(RAM, 51 + r)
            h.set(DISK, 60 + r * 90 if i % 17 < 4 else r * 2, 18 + r * 12 if i % 11 < 2 else r)
            h.set(NET, 4 + 22 * abs(math.sin(i * 0.2)) + r * 5, 0.6 + r)
        h.set(CPU, 23)
        h.set(GPU, 67)
        h.set(RAM, 52)
        h.set(DISK, 12.4, 0.4)
        h.set(NET, 18.6, 1.2)
        h.ram_used, h.ram_total = 29.1, 56
        h.update_scales()
        return h


# ------------------------------------------------------------------ per-program (top-3)

INTERPRETERS = {"python", "python3", "node", "java", "bash", "sh", "perl", "ruby", "wine", "wine64-preloader", "electron"}


class Procs:
    """Cumulative counters make the average free: (now - 5 s ago) / 5 s IS the 5-second average.
    Programs are read every 5 s, and every second while a top-3 card is open."""

    def __init__(self):
        self.hz = os.sysconf("SC_CLK_TCK")
        self.page = os.sysconf("SC_PAGE_SIZE")
        self.ncpu = os.cpu_count() or 1
        self.snaps = []          # [(t, {pid: (name, ticks, io, private_bytes)})]
        self.gpu_snaps = []      # [(t, {pid: pct})]
        self.names = {}
        self.cache = {}
        self.net = (0.0, {})

    def due(self, live):
        if not self.snaps:
            return True
        return time.monotonic() - self.snaps[-1][0] >= (0.9 if live else WINDOW_SEC - 0.1)

    @property
    def ready(self):
        return len(self.snaps) >= 2

    def name_of(self, pid, comm):
        key = (pid, comm)
        name = self.names.get(key)
        if name is None:
            name = comm
            try:
                exe = os.path.basename(os.readlink("/proc/%d/exe" % pid)).replace(" (deleted)", "")
                if exe and exe.rstrip("0123456789.") not in INTERPRETERS:
                    name = exe
            except OSError:
                pass
            if len(self.names) > 4000:
                self.names.clear()
            self.names[key] = name
        return name

    def sample(self, gpu_by_pid=None):
        t = time.monotonic()
        procs = {}
        for d in pid_dirs():
            st = read_text("/proc/%s/stat" % d)
            if not st:
                continue
            l, r = st.find("("), st.rfind(")")
            f = st[r + 2:].split()
            try:
                ticks = int(f[11]) + int(f[12])
            except (IndexError, ValueError):
                continue
            pid = int(d)
            priv = 0
            sm = read_text("/proc/%s/statm" % d)
            if sm:
                s = sm.split()
                priv = max(0, int(s[1]) - int(s[2])) * self.page
            io = None
            txt = read_text("/proc/%s/io" % d)
            if txt:
                rb = wb = 0
                for line in txt.splitlines():
                    if line.startswith("read_bytes:"):
                        rb = int(line.split()[1])
                    elif line.startswith("write_bytes:"):
                        wb = int(line.split()[1])
                io = rb + wb
            procs[pid] = (self.name_of(pid, st[l + 1:r]), ticks, io, priv)
        self.snaps.append((t, procs))
        while len(self.snaps) > 2 and t - self.snaps[1][0] >= WINDOW_SEC:
            self.snaps.pop(0)
        if gpu_by_pid is not None:
            self.gpu_snaps.append((t, dict(gpu_by_pid)))
            while len(self.gpu_snaps) > 1 and t - self.gpu_snaps[0][0] > WINDOW_SEC + 0.5:
                self.gpu_snaps.pop(0)
        self.cache = {}

    def values(self, m):
        if m == NET:
            t = time.monotonic()
            if t - self.net[0] > 3:
                self.net = (t, self.connections())
            return self.net[1]
        if m in self.cache:
            return self.cache[m]
        res = {}
        if self.snaps:
            t_last, last = self.snaps[-1]
            if m == RAM:
                for pid, p in last.items():
                    res[p[0]] = res.get(p[0], 0.0) + p[3] / 1073741824.0
            elif m in (CPU, DISK):
                for pid, p in last.items():
                    for t_old, old_procs in self.snaps[:-1]:
                        old = old_procs.get(pid)
                        if old is None or old[0] != p[0]:
                            continue
                        secs = t_last - t_old
                        if secs < 0.5:
                            break
                        if m == CPU:
                            v = (p[1] - old[1]) / self.hz / secs / self.ncpu * 100.0
                        elif p[2] is not None and old[2] is not None:
                            v = (p[2] - old[2]) / secs / 1048576.0
                        else:
                            break
                        res[p[0]] = res.get(p[0], 0.0) + max(0.0, v)
                        break
            elif m == GPU and self.gpu_snaps:
                n = len(self.gpu_snaps)
                for _, snap in self.gpu_snaps:
                    for pid, pct in snap.items():
                        p = last.get(pid)
                        if p:
                            res[p[0]] = res.get(p[0], 0.0) + pct / n
        self.cache[m] = res
        return res

    def connections(self):
        """Network: per-program speed isn't available without root, so count open connections."""
        inodes = set()
        for path in ("/proc/net/tcp", "/proc/net/tcp6"):
            txt = read_text(path) or ""
            for line in txt.splitlines()[1:]:
                f = line.split()
                if len(f) < 10 or f[3] != "01":            # ESTABLISHED
                    continue
                remote = f[2].split(":")[0]
                if remote.endswith("7F") or remote.strip("0") in ("", "1"):   # 127.x / ::1 / 0.0.0.0
                    continue
                inodes.add(f[9])
        res = {}
        if not inodes:
            return res
        last = self.snaps[-1][1] if self.snaps else {}
        for d in pid_dirs():
            base = "/proc/%s/fd" % d
            try:
                fds = os.listdir(base)
            except OSError:
                continue
            n = 0
            for fd in fds:
                try:
                    tgt = os.readlink(base + "/" + fd)
                except OSError:
                    continue
                if tgt.startswith("socket:[") and tgt[8:-1] in inodes:
                    n += 1
            if n:
                p = last.get(int(d))
                name = p[0] if p else (read_text("/proc/%s/comm" % d) or "?").strip()
                res[name] = res.get(name, 0) + n
        return res

    def top3(self, m):
        floor = {RAM: 0.001, NET: 0.5, DISK: 0.01}.get(m, 0.1)
        items = sorted(self.values(m).items(), key=lambda kv: (-kv[1], kv[0]))
        return [(name, v) for name, v in items if v >= floor][:3]


def fmt_value(m, v):
    if m == RAM:
        return "%.1f GB" % v if v >= 1 else "%d MB" % round(v * 1024)
    if m == DISK:
        return fmt_rate(v) + " MB/s"
    if m == NET:
        return "%d conn." % round(v)
    return ("%.1f%%" % v) if v < 10 else ("%d%%" % round(v))


HEADERS = ["CPU — top programs", "GPU — top programs", "RAM — top programs",
           "DISK — top readers & writers", "NET — most connections"]


# ------------------------------------------------------------------ drawing (cairo)

def load_cairo():
    global cairo
    import cairo  # noqa: F401  (python3-cairo / python-cairo)


def set_rgb(ctx, c, a=1.0):
    ctx.set_source_rgba(c[0] / 255.0, c[1] / 255.0, c[2] / 255.0, a)


def rounded(ctx, x, y, w, h, r):
    r = max(0.1, min(r, w / 2.0, h / 2.0))
    ctx.new_sub_path()
    ctx.arc(x + w - r, y + r, r, -math.pi / 2, 0)
    ctx.arc(x + w - r, y + h - r, r, 0, math.pi / 2)
    ctx.arc(x + r, y + h - r, r, math.pi / 2, math.pi)
    ctx.arc(x + r, y + r, r, math.pi, 1.5 * math.pi)
    ctx.close_path()


# Labels and numbers use a narrow font, like Bahnschrift Condensed on Windows: the first one installed wins.
CONDENSED = ["Roboto Condensed", "Barlow Semi Condensed", "Ubuntu Condensed", "DejaVu Sans Condensed",
             "Noto Sans Condensed", "Liberation Sans Narrow"]
_number_font = None


def number_font():
    global _number_font
    if _number_font is None:
        _number_font = "Sans"
        try:
            out = subprocess.run(["fc-list", ":", "family"], capture_output=True, text=True, timeout=5).stdout
            families = {f.strip() for line in out.splitlines() for f in line.split(",")}
            _number_font = next((f for f in CONDENSED if f in families), "Sans")
        except (OSError, subprocess.SubprocessError):
            pass
    return _number_font


def text_fit(ctx, text, x, top, cap_h, max_w, color, alpha=1.0, center=None, bold=True):
    """Draw text whose height is exactly cap_h, squeezed sideways if wider than max_w. Returns the width."""
    ctx.save()
    ctx.select_font_face(number_font(), cairo.FONT_SLANT_NORMAL, cairo.FONT_WEIGHT_BOLD if bold else cairo.FONT_WEIGHT_NORMAL)
    ctx.set_font_size(100)
    xb, yb, w, h, _, _ = ctx.text_extents(text)
    if w <= 0 or h <= 0:
        ctx.restore()
        return 0.0
    sy = cap_h / h
    sx = sy if max_w <= 0 or w * sy <= max_w else max_w / w
    if center is not None:
        x = center - w * sx / 2.0
    ctx.translate(x, top)
    ctx.scale(sx, sy)
    ctx.move_to(-xb, -yb)
    ctx.text_path(text)
    ctx.restore()
    set_rgb(ctx, color, alpha)
    ctx.fill()
    return w * sx


def plain_text(ctx, text, x, y, size, color, alpha=1.0, bold=False, max_w=0, right=None):
    ctx.select_font_face("Sans", cairo.FONT_SLANT_NORMAL, cairo.FONT_WEIGHT_BOLD if bold else cairo.FONT_WEIGHT_NORMAL)
    ctx.set_font_size(size)
    if max_w > 0 and ctx.text_extents(text)[4] > max_w:
        while len(text) > 1 and ctx.text_extents(text + "…")[4] > max_w:
            text = text[:-1]
        text += "…"
    adv = ctx.text_extents(text)[4]
    ctx.move_to(right - adv if right is not None else x, y)
    set_rgb(ctx, color, alpha)
    ctx.show_text(text)
    return adv


def graph_points(series, newest, n, scale, x, w, top, span):
    pts = []
    L = len(series)
    for j in range(n):
        v = series[(newest - (n - 1 - j)) % L]
        f = min(1.0, max(0.0, v / scale))
        pts.append((x + j * w / (n - 1), top + span - f * span))
    return pts


def fill_area(ctx, pts, bottom, color, alpha):
    ctx.move_to(pts[0][0] - 1, bottom + 1)
    for p in pts:
        ctx.line_to(*p)
    ctx.line_to(pts[-1][0] + 1, bottom + 1)
    ctx.close_path()
    set_rgb(ctx, color, alpha)
    ctx.fill()


def stroke_line(ctx, pts, color, alpha, width):
    ctx.move_to(*pts[0])
    for p in pts[1:]:
        ctx.line_to(*p)
    ctx.set_line_width(width)
    ctx.set_line_join(cairo.LINE_JOIN_ROUND)
    set_rgb(ctx, color, alpha)
    ctx.stroke()


def marker(ctx, m, s, x, top, cap, color):
    """R / W for disk, ▼ / ▲ for network. Returns its width."""
    if m == DISK:
        return text_fit(ctx, "R" if s == 0 else "W", x, top + cap * 0.25, cap * 0.75, cap, color)
    sz, cy = cap * 0.62, top + cap / 2.0
    if s == 0:
        ctx.move_to(x, cy - sz * 0.38); ctx.line_to(x + sz, cy - sz * 0.38); ctx.line_to(x + sz / 2, cy + sz * 0.42)
    else:
        ctx.move_to(x, cy + sz * 0.38); ctx.line_to(x + sz, cy + sz * 0.38); ctx.line_to(x + sz / 2, cy - sz * 0.42)
    ctx.close_path()
    set_rgb(ctx, color)
    ctx.fill()
    return sz


def draw_tray_icon(m, hist, s=64):
    """The compact card (as on Windows by the tray): dark tile, coloured name, big number, history behind.
    The tile is dark on any panel, light or dark, so it always looks the same."""
    surf = cairo.ImageSurface(cairo.FORMAT_ARGB32, s, s)
    ctx = cairo.Context(surf)
    c = HOT_RGB if hist.hot(m) else METRIC_RGB[m]
    rounded(ctx, 0.5, 0.5, s - 1, s - 1, s * 0.16)
    set_rgb(ctx, (30, 32, 37), 235 / 255.0)
    ctx.fill_preserve()
    ctx.save()
    ctx.clip()
    top, span = s * 0.10, s * 0.90 - 1
    pts = graph_points(hist.h[m][0], hist.newest, 32, hist.scale[m], 0, s - 1.0, top, span)
    fill_area(ctx, pts, s, c, 80 / 255.0)
    stroke_line(ctx, pts, c, 220 / 255.0, max(1.0, s / 26.0))
    if is_rate(m):
        stroke_line(ctx, graph_points(hist.h[m][1], hist.newest, 32, hist.scale[m], 0, s - 1.0, top, span),
                    SECOND_RGB, 180 / 255.0, max(1.0, s / 32.0))
    mx = s * 0.10
    text_fit(ctx, SHORT[m], mx, s * 0.09, s * 0.19, s - 2 * mx, METRIC_RGB[m])
    if not is_rate(m):
        text_fit(ctx, hist.main(m), mx, s * 0.40, s * 0.46, s - 2 * mx, HOT_RGB if hist.hot(m) else INK)
    else:
        for i in (0, 1):
            t, cap = s * (0.39 if i == 0 else 0.70), s * 0.22
            sc = METRIC_RGB[m] if i == 0 else SECOND_RGB
            w = marker(ctx, m, i, mx, t, cap, sc)
            text_fit(ctx, fmt_rate(hist.now[m][i]), mx + w + s * 0.04, t, cap, s - 2 * mx - w - s * 0.04, sc)
    ctx.restore()
    rounded(ctx, 0.5, 0.5, s - 1, s - 1, s * 0.16)
    set_rgb(ctx, METRIC_RGB[m], 110 / 255.0)
    ctx.set_line_width(1)
    ctx.stroke()
    return surf


DESK_W, DESK_PAD, DESK_ROW = 300, 12, 46


def desk_size(on):
    return DESK_W, int(2 * DESK_PAD + sum(on) * DESK_ROW)


def draw_desktop(ctx, hist, on, hover_row=-1, hover=False):
    """The desktop widget: one row per graph (label, number(s), history)."""
    w, h = desk_size(on)
    rounded(ctx, 0.5, 0.5, w - 1, h - 1, 14)
    set_rgb(ctx, (22, 24, 28), 200 / 255.0)
    ctx.fill_preserve()
    set_rgb(ctx, (255, 255, 255), (80 if hover else 38) / 255.0)
    ctx.set_line_width(1)
    ctx.stroke()
    rows = []
    row = 0
    for m in range(COUNT):
        if not on[m]:
            continue
        y0 = DESK_PAD + row * DESK_ROW
        rows.append((m, y0))
        c = HOT_RGB if hist.hot(m) else METRIC_RGB[m]
        gx, gy, gw, gh = 104.0, y0 + 5.0, w - 104.0 - 14.0, DESK_ROW - 10.0
        rounded(ctx, gx, gy, gw, gh, 6)
        set_rgb(ctx, METRIC_RGB[m], (55 if m == hover_row else 30) / 255.0)
        ctx.fill_preserve()
        ctx.save()
        ctx.clip()
        top, span = gy + 3, gh - 3
        pts = graph_points(hist.h[m][0], hist.newest, 60, hist.scale[m], gx, gw, top, span)
        fill_area(ctx, pts, gy + gh, c, 105 / 255.0)
        stroke_line(ctx, pts, c, 1.0, 1.5)
        if is_rate(m):
            stroke_line(ctx, graph_points(hist.h[m][1], hist.newest, 60, hist.scale[m], gx, gw, top, span),
                        SECOND_RGB, 200 / 255.0, 1.3)
        ctx.restore()
        x = 16.0
        lw = text_fit(ctx, SHORT[m], x, y0 + 5, 8.5, 60, METRIC_RGB[m])
        if not is_rate(m):
            if m == RAM:
                text_fit(ctx, "%.1f / %.0f GB" % (hist.ram_used, hist.ram_total), x + lw + 5, y0 + 5, 8.5,
                         gx - x - lw - 12, INK, 150 / 255.0)
            nw = text_fit(ctx, hist.main(m), x, y0 + 19, 20, 62, HOT_RGB if hist.hot(m) else INK)
            text_fit(ctx, "%", x + nw + 2, y0 + 28, 11, 14, INK, 150 / 255.0)
        else:
            text_fit(ctx, UNITS[m], x + lw + 5, y0 + 6, 7.5, gx - x - lw - 12, INK, 150 / 255.0)
            for s in (0, 1):
                top = y0 + (18.5 if s == 0 else 32.0)
                sc = METRIC_RGB[m] if s == 0 else SECOND_RGB
                mw = marker(ctx, m, s, x, top, 10.5, sc)
                text_fit(ctx, fmt_rate(hist.now[m][s]), x + mw + 4, top, 10.5, gx - x - mw - 14, sc)
        row += 1
    return rows


CARD_W, CARD_PAD, CARD_HEAD, CARD_ROW = 280, 12, 22, 24


def card_size(hint):
    lines = len(hint.split("\n"))
    return CARD_W, int(CARD_PAD + CARD_HEAD + 3 * CARD_ROW + lines * 15 + 8 + CARD_PAD * 0.6)


def draw_card(ctx, m, rows, ready, hint):
    """Top-3 card. rows: [{name, value, y, alpha, target_y}] (animated positions)."""
    w, h = card_size(hint)
    bg, ink, dim, c = (38, 38, 40), (240, 240, 240), (160, 160, 165), METRIC_RGB[m]
    rounded(ctx, 0.5, 0.5, w - 1, h - 1, 8)
    set_rgb(ctx, bg)
    ctx.fill_preserve()
    set_rgb(ctx, (70, 70, 74))
    ctx.set_line_width(1)
    ctx.stroke()
    y = float(CARD_PAD)
    set_rgb(ctx, c)
    ctx.arc(CARD_PAD + 4, y + 9, 4, 0, 2 * math.pi)
    ctx.fill()
    plain_text(ctx, HEADERS[m], CARD_PAD + 13, y + 14, 13, ink, bold=True)
    y += CARD_HEAD
    top = y
    if not rows:
        plain_text(ctx, "Nothing notable right now" if ready else "Collecting data…", CARD_PAD, y + 15, 12.5, dim)
    mx = max([r["value"] for r in rows] + [1e-9])
    ctx.save()
    ctx.rectangle(0, top, w, 3 * CARD_ROW)
    ctx.clip()
    # falling rows first; a row climbing the ranking slides over the one it passes
    for r in sorted(rows, key=lambda r: (1 if r["target_y"] < r["y"] - 0.01 else 0, -r["y"])):
        a = max(0.0, min(1.0, r["alpha"]))
        if a < 0.01:
            continue
        ry = top + r["y"] * CARD_ROW
        set_rgb(ctx, bg, a)
        ctx.rectangle(CARD_PAD - 4, ry - 2, w - 2 * CARD_PAD + 8, CARD_ROW)
        ctx.fill()
        if r["target_y"] < r["y"] - 0.01:
            set_rgb(ctx, c, a * 22 / 255.0)
            ctx.rectangle(CARD_PAD - 4, ry - 2, w - 2 * CARD_PAD + 8, CARD_ROW)
            ctx.fill()
        plain_text(ctx, r["name"], CARD_PAD, ry + 13, 12.5, ink, a, max_w=w - 2 * CARD_PAD - 84)
        plain_text(ctx, fmt_value(m, r["value"]), 0, ry + 13, 12.5, ink, a, bold=True, right=w - CARD_PAD)
        frac = r["value"] / 100.0 if m in (CPU, GPU) else r["value"] / mx
        set_rgb(ctx, c, a * 45 / 255.0)
        ctx.rectangle(CARD_PAD, ry + 17.5, w - 2 * CARD_PAD, 2.5)
        ctx.fill()
        set_rgb(ctx, c, a)
        ctx.rectangle(CARD_PAD, ry + 17.5, (w - 2 * CARD_PAD) * max(0.02, min(1.0, frac)), 2.5)
        ctx.fill()
    ctx.restore()
    y = top + 3 * CARD_ROW + 3
    set_rgb(ctx, (62, 62, 66))
    ctx.move_to(CARD_PAD, y + 0.5)
    ctx.line_to(w - CARD_PAD, y + 0.5)
    ctx.stroke()
    y += 5
    for line in hint.split("\n"):
        plain_text(ctx, line, CARD_PAD, y + 11, 11, dim)
        y += 15


def draw_logo(ctx, s):
    set_rgb(ctx, (32, 34, 40))
    ctx.arc(s / 2.0, s / 2.0, s * 0.55, 0, 2 * math.pi)
    ctx.fill()
    bw, gap = s * 0.15, s * 0.06
    x0, y0, bh = (s - (3 * bw + 2 * gap)) / 2, s * 0.22, s * 0.56
    for i, v in enumerate((0.55, 0.8, 0.4)):
        x = x0 + i * (bw + gap)
        set_rgb(ctx, (255, 255, 255), 55 / 255.0)
        ctx.rectangle(x, y0, bw, bh)
        ctx.fill()
        set_rgb(ctx, METRIC_RGB[i])
        ctx.rectangle(x, y0 + bh * (1 - v), bw, bh * v)
        ctx.fill()


# ------------------------------------------------------------------ settings, autostart, launcher

CONFIG_DIR = os.path.join(os.environ.get("XDG_CONFIG_HOME") or os.path.expanduser("~/.config"), "traymeter")
AUTOSTART = os.path.join(os.environ.get("XDG_CONFIG_HOME") or os.path.expanduser("~/.config"), "autostart", "traymeter.desktop")
DEFAULTS = {"metrics": ["cpu", "gpu", "ram"], "desktop": False, "numbers": False, "desk_pos": None}


def load_settings():
    s = dict(DEFAULTS)
    try:
        with open(os.path.join(CONFIG_DIR, "settings.json")) as f:
            s.update(json.load(f))
    except (OSError, ValueError):
        pass
    return s


def save_settings(s):
    try:
        os.makedirs(CONFIG_DIR, exist_ok=True)
        tmp = os.path.join(CONFIG_DIR, "settings.json.tmp")
        with open(tmp, "w") as f:
            json.dump(s, f, indent=1)
        os.replace(tmp, os.path.join(CONFIG_DIR, "settings.json"))
    except OSError:
        pass


def autostart_on():
    return os.path.exists(AUTOSTART)


def set_autostart(on):
    if on:
        exe = shutil.which("traymeter") or os.path.abspath(sys.argv[0])
        os.makedirs(os.path.dirname(AUTOSTART), exist_ok=True)
        with open(AUTOSTART, "w") as f:
            f.write("[Desktop Entry]\nType=Application\nName=TrayMeter\nExec=%s\nIcon=traymeter\n"
                    "X-GNOME-Autostart-enabled=true\nNoDisplay=false\n" % exe)
    elif os.path.exists(AUTOSTART):
        os.remove(AUTOSTART)


def runtime_dir():
    """Where the app talks to the panel modules (GNOME extension, Plasma widget)."""
    base = os.environ.get("XDG_RUNTIME_DIR")
    return os.path.join(base, "traymeter") if base else os.path.join(tempfile.gettempdir(), "traymeter-%d" % os.getuid())


EXT_UUID = "traymeter@watcher3056.github.io"
PLASMOIDS = {"6": "io.github.watcher3056.traymeter", "5": "io.github.watcher3056.traymeter.plasma5"}
DATA_DIRS = [os.path.join(os.environ.get("XDG_DATA_HOME") or os.path.expanduser("~/.local/share"))] + \
    (os.environ.get("XDG_DATA_DIRS") or "/usr/local/share:/usr/share").split(":")


def installed(rel):
    return any(os.path.isdir(os.path.join(d, rel)) for d in DATA_DIRS if d)


def desktop_env():
    return os.environ.get("XDG_CURRENT_DESKTOP", "").upper()


def plasma_widget_id():
    return PLASMOIDS["5" if os.environ.get("KDE_SESSION_VERSION") == "5" else "6"]


def panel_module_installed():
    d = desktop_env()
    if "GNOME" in d:
        return installed("gnome-shell/extensions/" + EXT_UUID)
    if "KDE" in d:
        return installed("plasma/plasmoids/" + plasma_widget_id())
    return False


PLASMA_ADD = """
var id = "%s", TRAY = "org.kde.plasma.systemtray", found = false, target = null;
panels().forEach(function (p) { p.widgets().forEach(function (w) { if (w.type == id) found = true; }); });
panels().forEach(function (p) { if (!target) p.widgets().forEach(function (w) { if (w.type == TRAY) target = p; }); });
if (!target && panels().length) target = panels()[0];
function tray() { var t = null; target.widgets().forEach(function (w) { if (w.type == TRAY) t = w; }); return t; }
if (!found && target) {
  var t = tray(), g = t ? t.geometry : null, ours;
  // drop it on the tray's leading edge, so it lands right before the tray (scripts can't reorder in Plasma 5)
  if (g && g.width > 0) ours = target.addWidget(id, g.x + 1, g.y + 1, 10, 10);
  else ours = target.addWidget(id);
  if (t && t.index >= 0 && ours.index > t.index) ours.index = t.index;    // Plasma 6.6+: reorder if it landed after
}
print((found ? "present" : (target ? "added" : "no panel")) + (g ? " by the tray at " + g.x + "," + g.y : ""));
"""


def setup_panel_module(settings):
    """First run on GNOME or KDE: turn on the compact cards in the panel (once; the user may turn them off)."""
    if settings.get("panel_setup_done") or not panel_module_installed():
        return
    d = desktop_env()
    try:
        if "GNOME" in d:
            # via the setting, so it also sticks when GNOME Shell only finds the new extension at the next login
            src = Gio.SettingsSchemaSource.get_default()
            if not (src and src.lookup("org.gnome.shell", True)):
                return
            gs = Gio.Settings.new("org.gnome.shell")
            on = list(gs.get_strv("enabled-extensions"))
            if EXT_UUID not in on:
                gs.set_strv("enabled-extensions", on + [EXT_UUID])
            has_off = gs.props.settings_schema.has_key("disabled-extensions")   # unknown keys abort the app
            off = list(gs.get_strv("disabled-extensions")) if has_off else []
            if EXT_UUID in off:
                gs.set_strv("disabled-extensions", [u for u in off if u != EXT_UUID])
            Gio.Settings.sync()
            debug("GNOME extension enabled")
        elif "KDE" in d:
            bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
            res = bus.call_sync("org.kde.plasmashell", "/PlasmaShell", "org.kde.PlasmaShell", "evaluateScript",
                                GLib.Variant("(s)", (PLASMA_ADD % plasma_widget_id(),)), GLib.VariantType("(s)"),
                                Gio.DBusCallFlags.NONE, 10000, None)
            debug("Plasma widget: %s" % res.unpack()[0].strip())
        else:
            return
        settings["panel_setup_done"] = True
        save_settings(settings)
    except Exception as e:
        debug("panel setup failed: %s" % e)


MONITORS = ["gnome-system-monitor", "plasma-systemmonitor", "ksysguard", "xfce4-taskmanager",
            "mate-system-monitor", "lxqt-taskmanager", "lxtask", "missioncenter", "resources"]


def open_system_monitor():
    for name in MONITORS:
        path = shutil.which(name)
        if path:
            subprocess.Popen([path], start_new_session=True)
            return
    for term in ("x-terminal-emulator", "gnome-terminal", "konsole", "xfce4-terminal", "foot", "alacritty", "xterm"):
        path = shutil.which(term)
        if path:
            tool = shutil.which("htop") or shutil.which("top")
            subprocess.Popen([path, "-e", tool], start_new_session=True)
            return


# ------------------------------------------------------------------ the app (GTK)

def load_gtk():
    global Gtk, Gdk, GLib, Gio, AppIndicator, LayerShell
    import gi
    gi.require_version("Gtk", "3.0")
    gi.require_version("Gdk", "3.0")
    from gi.repository import Gtk, Gdk, GLib, Gio  # noqa: F401
    AppIndicator = None
    for ns in ("AyatanaAppIndicator3", "AppIndicator3"):
        try:
            gi.require_version(ns, "0.1")
            AppIndicator = __import__("gi.repository." + ns, fromlist=[ns])
            break
        except (ValueError, ImportError):
            pass
    LayerShell = None
    try:
        gi.require_version("GtkLayerShell", "0.1")
        from gi.repository import GtkLayerShell as LayerShell  # noqa: F401
    except (ValueError, ImportError):
        pass


def load_css():
    """The top-3 card draws its own rounded background: no tooltip frame around it."""
    css = (b"tooltip, tooltip.background { background-color: transparent; background-image: none;"
           b" border: none; box-shadow: none; padding: 0; margin: 0; } tooltip * { padding: 0; margin: 0; }")
    provider = Gtk.CssProvider()
    provider.load_from_data(css)
    Gtk.StyleContext.add_provider_for_screen(Gdk.Screen.get_default(), provider, Gtk.STYLE_PROVIDER_PRIORITY_APPLICATION)


def clear_window(_w, ctx):
    ctx.set_source_rgba(0, 0, 0, 0)
    ctx.set_operator(cairo.OPERATOR_SOURCE)
    ctx.paint()
    ctx.set_operator(cairo.OPERATOR_OVER)
    return False


class CardAnim:
    """Top-3 card: new numbers arrive with each sample; rows glide to their places (~0.3 s)."""

    def __init__(self, app):
        self.app = app
        self.m = -1
        self.rows = []
        self.visible = False
        self.area = Gtk.DrawingArea()
        w, h = card_size(HINT)
        self.area.set_size_request(w, h)
        self.area.connect("draw", self.on_draw)
        self.area.connect("map", lambda *_: self._set_visible(True))
        self.area.connect("unmap", lambda *_: self._set_visible(False))
        self.timer = None
        self.last = 0.0

    def _set_visible(self, v):
        self.visible = v

    def show_for(self, m):
        if m != self.m:
            self.m = m
            self.rows = []
            self.retarget(instant=True)

    def retarget(self, instant=False):
        if self.m < 0:
            return
        tops = self.app.procs.top3(self.m)
        names = set()
        for i, (name, v) in enumerate(tops):
            names.add(name)
            r = next((r for r in self.rows if r["name"] == name), None)
            if r is None:
                r = {"name": name, "value": v, "y": float(i) if instant else i + 0.5, "alpha": 1.0 if instant else 0.0}
                self.rows.append(r)
            r["target"], r["target_y"], r["target_alpha"] = v, float(i), 1.0
        for r in self.rows:
            if r["name"] not in names:
                r["target_alpha"] = 0.0
                r["target_y"] = max(r["y"], 2.5)
        if instant:
            for r in self.rows:
                r["y"], r["alpha"], r["value"] = r["target_y"], r["target_alpha"], r["target"]
        elif self.timer is None:
            self.last = time.monotonic()
            self.timer = GLib.timeout_add(16, self.step)
        self.area.queue_draw()

    def step(self):
        now = time.monotonic()
        f = 1.0 - math.exp(-max(0.001, now - self.last) / 0.09)
        self.last = now
        moving = False
        for r in list(self.rows):
            r["y"] += (r["target_y"] - r["y"]) * f
            r["alpha"] += (r["target_alpha"] - r["alpha"]) * f
            r["value"] += (r["target"] - r["value"]) * f
            if r["target_alpha"] == 0 and r["alpha"] < 0.03:
                self.rows.remove(r)
                continue
            if abs(r["target_y"] - r["y"]) > 0.005 or abs(r["target_alpha"] - r["alpha"]) > 0.01 \
                    or abs(r["target"] - r["value"]) > max(0.005, abs(r["target"]) * 0.002):
                moving = True
            else:
                r["y"], r["alpha"], r["value"] = r["target_y"], r["target_alpha"], r["target"]
        self.area.queue_draw()
        if not moving:
            self.timer = None
        return moving

    def on_draw(self, _w, ctx):
        if self.m >= 0:
            draw_card(ctx, self.m, self.rows, self.app.procs.ready, HINT)
        return True


class Desk:
    """Desktop widget: under the windows (X11: keep-below; Wayland: layer-shell where the desktop supports it)."""

    def __init__(self, app):
        self.app = app
        self.win = w = Gtk.Window(type=Gtk.WindowType.TOPLEVEL)
        w.set_title("TrayMeter")
        w.set_decorated(False)
        w.set_resizable(False)
        w.set_skip_taskbar_hint(True)
        w.set_skip_pager_hint(True)
        w.set_accept_focus(False)
        w.set_app_paintable(True)
        screen = w.get_screen()
        visual = screen.get_rgba_visual()
        self.rgba = visual is not None and screen.is_composited()
        if self.rgba:
            w.set_visual(visual)
        self.layer = False
        dw, dh = desk_size(app.on)
        pos = app.settings.get("desk_pos")
        if LayerShell is not None and is_wayland() and layer_shell_supported():
            LayerShell.init_for_window(w)
            LayerShell.set_layer(w, LayerShell.Layer.BOTTOM)
            LayerShell.set_namespace(w, "traymeter")
            LayerShell.set_anchor(w, LayerShell.Edge.TOP, True)
            LayerShell.set_anchor(w, LayerShell.Edge.LEFT, True)
            try:
                LayerShell.set_keyboard_mode(w, LayerShell.KeyboardMode.NONE)
            except AttributeError:
                LayerShell.set_keyboard_interactivity(w, False)
            if not pos:
                pos = [monitor_width() - dw - 24, 48]
            self.margin = list(pos)
            LayerShell.set_margin(w, LayerShell.Edge.LEFT, int(pos[0]))
            LayerShell.set_margin(w, LayerShell.Edge.TOP, int(pos[1]))
            self.layer = True
        else:
            w.set_type_hint(Gdk.WindowTypeHint.UTILITY)
            w.set_keep_below(True)
            w.stick()
            if not pos:
                pos = [monitor_width() - dw - 24, 48]
            w.move(int(pos[0]), int(pos[1]))
            w.connect("configure-event", self.on_configure)
        self.area = Gtk.DrawingArea()
        self.area.set_size_request(dw, dh)
        self.area.add_events(Gdk.EventMask.BUTTON_PRESS_MASK | Gdk.EventMask.BUTTON_RELEASE_MASK |
                             Gdk.EventMask.POINTER_MOTION_MASK | Gdk.EventMask.ENTER_NOTIFY_MASK |
                             Gdk.EventMask.LEAVE_NOTIFY_MASK)
        self.area.connect("enter-notify-event", lambda _w, ev: self.hover_at(ev.x, ev.y))
        self.area.connect("draw", self.on_draw)
        self.area.connect("button-press-event", self.on_press)
        self.area.connect("button-release-event", self.on_release)
        self.area.connect("motion-notify-event", self.on_motion)
        self.area.connect("leave-notify-event", self.on_leave)
        if self.layer:
            # tooltips don't work on layer surfaces: show the card as its own overlay, clicks pass through it
            self.pop = self.make_popup()
        else:
            self.area.set_has_tooltip(True)
            self.area.connect("query-tooltip", self.on_tooltip)
        w.add(self.area)
        self.rows = []
        self.hover_row = -1
        self.press = None
        self.dragging = False
        w.show_all()

    def make_popup(self):
        p = Gtk.Window(type=Gtk.WindowType.TOPLEVEL)
        p.set_decorated(False)
        p.set_app_paintable(True)
        p.set_accept_focus(False)
        visual = p.get_screen().get_rgba_visual()
        if visual is not None:
            p.set_visual(visual)
        LayerShell.init_for_window(p)
        LayerShell.set_layer(p, LayerShell.Layer.OVERLAY)
        LayerShell.set_namespace(p, "traymeter-card")
        LayerShell.set_anchor(p, LayerShell.Edge.TOP, True)
        LayerShell.set_anchor(p, LayerShell.Edge.LEFT, True)
        try:
            LayerShell.set_keyboard_mode(p, LayerShell.KeyboardMode.NONE)
        except AttributeError:
            LayerShell.set_keyboard_interactivity(p, False)
        p.connect("draw", clear_window)
        p.connect("realize", lambda w: w.get_window().input_shape_combine_region(cairo.Region(), 0, 0))
        p.add(self.app.card.area)
        return p

    def update_popup(self, m):
        if m < 0:
            self.pop.hide()
            return
        self.app.card.show_for(m)
        y0 = next((y for mm, y in self.rows if mm == m), 0)
        cw, _ = card_size(HINT)
        x, y = self.margin
        if x >= cw + 8:
            px, py = x - cw - 8, y + y0 - 8          # to the left of the hovered row
        else:
            px, py = x, y + desk_size(self.app.on)[1] + 8   # below the widget
        LayerShell.set_margin(self.pop, LayerShell.Edge.LEFT, int(px))
        LayerShell.set_margin(self.pop, LayerShell.Edge.TOP, int(max(0, py)))
        self.pop.show_all()

    def resize(self):
        self.area.set_size_request(*desk_size(self.app.on))
        self.win.resize(*desk_size(self.app.on))

    def on_draw(self, _w, ctx):
        if self.rgba:
            ctx.set_source_rgba(0, 0, 0, 0)
            ctx.set_operator(cairo.OPERATOR_SOURCE)
            ctx.paint()
            ctx.set_operator(cairo.OPERATOR_OVER)
        self.rows = draw_desktop(ctx, self.app.hist, self.app.on, self.hover_row, self.hover_row >= 0)
        return True

    def row_at(self, y):
        for m, y0 in self.rows:
            if y0 <= y < y0 + DESK_ROW:
                return m
        return -1

    def on_tooltip(self, _w, _x, y, _kb, tooltip):
        m = self.row_at(y)
        debug("tooltip query at y=%d -> row %d" % (y, m))
        if m < 0:
            return False
        self.app.card.show_for(m)
        tooltip.set_custom(self.app.card.area)
        return True

    def on_motion(self, _w, ev):
        if self.press is not None and ev.state & Gdk.ModifierType.BUTTON1_MASK:
            dx, dy = ev.x_root - self.press[2], ev.y_root - self.press[3]
            if not self.dragging and abs(dx) + abs(dy) > 6:
                self.dragging = True
                if not self.layer:
                    self.win.begin_move_drag(1, int(ev.x_root), int(ev.y_root), ev.time)
            if self.dragging and self.layer:
                # layer surfaces can't be moved by the compositor: move the margins with the pointer
                self.margin[0] = max(0, self.margin[0] + ev.x - self.press[0])
                self.margin[1] = max(0, self.margin[1] + ev.y - self.press[1])
                LayerShell.set_margin(self.win, LayerShell.Edge.LEFT, int(self.margin[0]))
                LayerShell.set_margin(self.win, LayerShell.Edge.TOP, int(self.margin[1]))
            return True
        self.hover_at(ev.x, ev.y)
        return False

    def hover_at(self, x, y):
        m = self.row_at(y)
        if m != self.hover_row:
            debug("hover row %d (pointer %d,%d)" % (m, x, y))
            self.hover_row = m
            self.area.queue_draw()
            if self.layer:
                self.update_popup(m)
        return False

    def on_leave(self, *_):
        if self.layer:
            self.pop.hide()
        if self.hover_row != -1:
            self.hover_row = -1
            self.area.queue_draw()

    def on_press(self, _w, ev):
        if ev.button == 1:
            self.press = (ev.x, ev.y, ev.x_root, ev.y_root)
            self.dragging = False
            if self.layer:
                self.pop.hide()
        elif ev.button == 3:
            self.app.popup_menu(ev)
        return True

    def on_release(self, _w, ev):
        if ev.button == 1:
            if self.dragging and self.layer:
                self.app.settings["desk_pos"] = [int(self.margin[0]), int(self.margin[1])]
                save_settings(self.app.settings)
            elif not self.dragging:
                open_system_monitor()
            self.press = None
            self.dragging = False
        return True

    def on_configure(self, *_):
        x, y = self.win.get_position()
        if [x, y] != self.app.settings.get("desk_pos"):
            self.app.settings["desk_pos"] = [x, y]
            self.app.save_later()
        return False

    def destroy(self):
        if self.layer:
            self.pop.remove(self.app.card.area)
            self.pop.destroy()
        self.win.destroy()


def is_wayland():
    d = Gdk.Display.get_default()
    return d is not None and "Wayland" in type(d).__name__


def layer_shell_supported():
    try:
        return LayerShell.is_supported()
    except AttributeError:
        return "GNOME" not in os.environ.get("XDG_CURRENT_DESKTOP", "")


def monitor_width():
    d = Gdk.Display.get_default()
    try:
        return d.get_monitor(0).get_geometry().width
    except Exception:
        return 1280


class Indicator:
    """One tray icon per graph (StatusNotifier via Ayatana AppIndicator)."""

    def __init__(self, app, m):
        self.app, self.m = app, m
        self.ind = AppIndicator.Indicator.new("traymeter-" + IDS[m], "utilities-system-monitor",
                                              AppIndicator.IndicatorCategory.HARDWARE)
        self.ind.set_icon_theme_path(app.runtime)
        self.ind.set_title("TrayMeter " + SHORT[m])
        self.menu, self.rows, self.checks = app.build_menu(m)
        self.ind.set_menu(self.menu)
        try:
            self.ind.set_secondary_activate_target(self.rows[0])   # middle click
        except Exception:
            pass
        self.update(0)
        self.ind.set_status(AppIndicator.IndicatorStatus.ACTIVE)

    def update(self, flip):
        h = self.app.hist
        name = "traymeter-%s-%d" % (IDS[self.m], flip)   # a new name each time, so trays don't cache the old picture
        path = os.path.join(self.app.runtime, name + ".png")
        draw_tray_icon(self.m, h).write_to_png(path)
        self.ind.set_icon_full(path, "%s %s" % (SHORT[self.m], h.label(self.m)))   # a full path: KDE ignores theme paths
        if self.app.settings.get("numbers", True):
            # A label that never changes is never re-sent, and some trays (GNOME) miss the first one:
            # an invisible character that comes and goes makes every update reach the tray.
            self.ind.set_label(h.label(self.m) + ("​" if flip else ""), "100%" if not is_rate(self.m) else "99.9↓ 99.9↑")
        else:
            self.ind.set_label("", "")

    def hide(self):
        self.ind.set_status(AppIndicator.IndicatorStatus.PASSIVE)

    def show(self):
        self.ind.set_status(AppIndicator.IndicatorStatus.ACTIVE)


class App:
    def __init__(self, args):
        self.settings = load_settings()
        if args.metrics:
            self.settings["metrics"] = [x.strip().lower() for x in args.metrics.split(",")]
        if args.desktop:
            self.settings["desktop"] = True
        self.metrics = Metrics()
        self.procs = Procs()
        self.hist = History()
        self.runtime = runtime_dir()
        os.makedirs(self.runtime, exist_ok=True)
        self.live_until = 0.0
        self.panel_host = False
        self.flip = 0
        self.syncing = False
        self.save_pending = False
        self.indicators = {}
        self.desk = None
        self.card = CardAnim(self)
        load_css()
        self.no_tray = AppIndicator is None
        if self.no_tray:
            print("TrayMeter: no AppIndicator library found, showing the desktop widget only.", file=sys.stderr)
            self.settings["desktop"] = True
        self.tick()
        self.apply()
        GLib.timeout_add(1000, self.tick)
        GLib.timeout_add(3000, lambda: setup_panel_module(self.settings) and False)

    @property
    def on(self):
        on = [IDS[m] in self.settings["metrics"] for m in range(COUNT)]
        if not self.metrics.gpu_ok:
            on[GPU] = False          # no GPU counters here (e.g. a VM): hide it
        if not any(on):
            on[CPU] = True
        return on

    # ----- data
    def tick(self):
        self.read_commands()
        live = self.card.visible or time.monotonic() < self.live_until
        due = self.procs.due(live)
        self.metrics.sample(want_drm=(not self.metrics.direct_gpu) or due)
        self.hist.push(self.metrics)
        if due:
            self.procs.sample(self.metrics.gpu_by_pid)
            self.update_menu_rows()
            if self.card.visible:
                self.card.retarget()
        self.flip ^= 1
        for ind in self.indicators.values():
            ind.update(self.flip)
        if self.desk is not None:
            self.desk.area.queue_draw()
        self.write_state()
        host = self.panel_alive()
        if host != self.panel_host:
            self.panel_host = host
            debug("panel module %s" % ("active: hiding tray icons" if host else "gone: showing tray icons"))
            self.apply()
        return True

    # ----- the panel modules (GNOME extension, Plasma widget) draw from this file
    def write_state(self):
        h, on, n = self.hist, self.on, 32
        metrics = {}
        for m in range(COUNT):
            if not on[m]:
                continue
            hist = [[round(series[(h.newest - (n - 1 - j)) % HIST_LEN], 2) for j in range(n)] for series in h.h[m]]
            metrics[IDS[m]] = {
                "main": h.main(m), "hot": h.hot(m), "rate": is_rate(m), "scale": h.scale[m], "hist": hist,
                "now_text": [fmt_rate(v) for v in h.now[m]] if is_rate(m) else [h.main(m)],
                "header": HEADERS[m],
                "top": [[name, fmt_value(m, v), round(v, 3)] for name, v in self.procs.top3(m)],
            }
        state = {"v": 1, "time": time.time(), "on": [IDS[m] for m in range(COUNT) if on[m]], "metrics": metrics,
                 "ready": self.procs.ready, "panel": not self.settings.get("prefer_tray", False),
                 "settings": {"desktop": bool(self.settings.get("desktop")), "autostart": autostart_on()}}
        try:
            tmp = os.path.join(self.runtime, "state.json.tmp")
            with open(tmp, "w") as f:
                json.dump(state, f, separators=(",", ":"))
            os.replace(tmp, os.path.join(self.runtime, "state.json"))
        except OSError:
            pass

    def panel_alive(self):
        if self.settings.get("prefer_tray"):
            return False
        try:
            return time.time() - os.path.getmtime(os.path.join(self.runtime, "panel.alive")) < 3.5
        except OSError:
            return False

    def read_commands(self):
        path = os.path.join(self.runtime, "commands")
        work = path + ".work"
        try:
            os.replace(path, work)
            with open(work) as f:
                lines = f.read().splitlines()
            os.remove(work)
        except OSError:
            return
        for line in lines:
            p = line.split()
            if not p:
                continue
            debug("command: %s" % line)
            if p[0] == "live":
                self.live_until = time.monotonic() + 2.5
            elif p[:2] == ["toggle", "desktop"]:
                self.set_option("desktop", not self.settings.get("desktop"))
            elif p[:2] == ["toggle", "metric"] and len(p) > 2 and p[2] in IDS:
                i = IDS.index(p[2])
                self.toggle_metric(i, not self.on[i])
            elif p[:2] == ["toggle", "autostart"]:
                set_autostart(not autostart_on())
                self.sync_checks()
            elif p[0] == "monitor":
                open_system_monitor()
            elif p[0] == "tray":
                self.set_option("prefer_tray", True)
            elif p[0] == "panel":
                self.set_option("prefer_tray", False)
            elif p[0] == "quit":
                Gtk.main_quit()

    # ----- what is shown
    def apply(self):
        on = self.on
        if not self.no_tray:
            show_tray = not self.panel_host
            # GNOME, Xfce, Budgie and Unity put each new icon to the LEFT of the previous ones:
            # create them backwards there, so they read CPU, GPU, RAM... from left to right.
            desk_env = os.environ.get("XDG_CURRENT_DESKTOP", "").upper()
            order = range(COUNT - 1, -1, -1) if any(d in desk_env for d in ("GNOME", "XFCE", "UNITY", "BUDGIE", "PANTHEON")) else range(COUNT)
            for m in order:
                if on[m] and show_tray:
                    if m not in self.indicators:
                        self.indicators[m] = Indicator(self, m)
                    else:
                        self.indicators[m].show()
                elif m in self.indicators:
                    self.indicators[m].hide()
        if self.settings.get("desktop") and self.desk is None:
            self.desk = Desk(self)
        elif not self.settings.get("desktop") and self.desk is not None:
            self.desk.destroy()
            self.desk = None
        elif self.desk is not None:
            self.desk.resize()
        self.sync_checks()

    # ----- menu (one per tray icon, all kept in sync)
    def build_menu(self, m):
        menu = Gtk.Menu()
        head = Gtk.MenuItem(label=HEADERS[m])
        head.set_sensitive(False)
        menu.append(head)
        rows = []
        for _ in range(3):
            it = Gtk.MenuItem(label="Collecting data…")
            it.connect("activate", lambda *_: open_system_monitor())
            menu.append(it)
            rows.append(it)
        menu.append(Gtk.SeparatorMenuItem())
        checks = {}

        def check(label, key, handler):
            it = Gtk.CheckMenuItem(label=label)
            it.connect("toggled", lambda w: None if self.syncing else handler(w.get_active()))
            checks[key] = it
            return it

        menu.append(check("Desktop widget", "desktop", lambda v: self.set_option("desktop", v)))
        menu.append(check("Numbers next to icons", "numbers", lambda v: self.set_option("numbers", v)))
        graphs = Gtk.MenuItem(label="Graphs")
        sub = Gtk.Menu()
        for i in range(COUNT):
            sub.append(check(MENU_NAMES[i], "metric-%d" % i, lambda v, i=i: self.toggle_metric(i, v)))
        graphs.set_submenu(sub)
        menu.append(graphs)
        mon = Gtk.MenuItem(label="Open system monitor")
        mon.connect("activate", lambda *_: open_system_monitor())
        menu.append(mon)
        menu.append(check("Start at login", "autostart", lambda v: (set_autostart(v), self.sync_checks())))
        if panel_module_installed():
            panel = Gtk.MenuItem(label="Show as cards in the panel")
            panel.connect("activate", lambda *_: (self.set_option("prefer_tray", False), setup_panel_module(dict(self.settings, panel_setup_done=False))))
            menu.append(panel)
        menu.append(Gtk.SeparatorMenuItem())
        quit_ = Gtk.MenuItem(label="Quit TrayMeter")
        quit_.connect("activate", lambda *_: Gtk.main_quit())
        menu.append(quit_)
        menu.show_all()
        return menu, rows, checks

    def all_checks(self):
        for ind in self.indicators.values():
            yield ind.checks
        if getattr(self, "popup", None) is not None:
            yield self.popup[2]

    def sync_checks(self):
        self.syncing = True
        try:
            on = self.on
            for checks in self.all_checks():
                checks["desktop"].set_active(bool(self.settings.get("desktop")))
                checks["numbers"].set_active(bool(self.settings.get("numbers", True)))
                checks["autostart"].set_active(autostart_on())
                for i in range(COUNT):
                    it = checks["metric-%d" % i]
                    it.set_active(on[i])
                    if i == GPU and not self.metrics.gpu_ok:
                        it.set_sensitive(False)
                        it.set_label(MENU_NAMES[i] + " (not detected)")
        finally:
            self.syncing = False

    def update_menu_rows(self):
        for m, ind in self.indicators.items():
            tops = self.procs.top3(m)
            for i, it in enumerate(ind.rows):
                if i < len(tops):
                    it.set_label("%s — %s" % (tops[i][0], fmt_value(m, tops[i][1])))
                    it.show()
                elif i == 0:
                    it.set_label("Nothing notable right now" if self.procs.ready else "Collecting data…")
                    it.show()
                else:
                    it.hide()

    def set_option(self, key, value):
        self.settings[key] = value
        save_settings(self.settings)
        self.apply()
        self.tick()

    def toggle_metric(self, i, value):
        ids = [x for x in self.settings["metrics"] if x != IDS[i]]
        if value:
            ids.append(IDS[i])
        if not ids:
            self.sync_checks()
            return
        self.settings["metrics"] = [x for x in IDS if x in ids]
        save_settings(self.settings)
        self.apply()

    def popup_menu(self, ev):
        if getattr(self, "popup", None) is None:
            self.popup = self.build_menu(CPU)
            self.sync_checks()
        self.popup[0].popup_at_pointer(ev)

    def save_later(self):
        if not self.save_pending:
            self.save_pending = True

            def flush():
                self.save_pending = False
                save_settings(self.settings)
                return False
            GLib.timeout_add(800, flush)


# ------------------------------------------------------------------ self-test / pictures

def self_test(outdir):
    """Headless check for packages and CI: readings, top-3, and the pictures (no display needed)."""
    load_cairo()
    os.makedirs(outdir, exist_ok=True)
    m, p, h = Metrics(), Procs(), History()
    for _ in range(3):
        time.sleep(1)
        m.sample(True)
        h.push(m)
        p.sample(m.gpu_by_pid)
    print("TrayMeter %s self-test" % VERSION)
    print("cpu %.1f%%  gpu %s  ram %.1f%% (%.1f/%.1f GB)  disk R %.2f W %.2f MB/s  net down %.2f up %.2f Mbit/s"
          % (m.cpu, ("%.1f%%" % m.gpu) if m.gpu_ok else "n/a", m.ram, m.ram_used_gb, m.ram_total_gb,
             m.disk_r, m.disk_w, m.net_d, m.net_u))
    for i in range(COUNT):
        print("  %s: %s" % (HEADERS[i], " | ".join("%s %s" % (n, fmt_value(i, v)) for n, v in p.top3(i)) or "-"))
    demo = History.demo()
    for i in range(COUNT):
        draw_tray_icon(i, demo).write_to_png(os.path.join(outdir, "icon-%s.png" % IDS[i]))
    on = [True] * COUNT
    w, hh = desk_size(on)
    surf = cairo.ImageSurface(cairo.FORMAT_ARGB32, w, hh)
    draw_desktop(cairo.Context(surf), demo, on, CPU, True)
    surf.write_to_png(os.path.join(outdir, "desktop.png"))
    cw, ch = card_size(HINT)
    surf = cairo.ImageSurface(cairo.FORMAT_ARGB32, cw, ch)
    rows = [{"name": n, "value": v, "y": float(i), "alpha": 1.0, "target_y": float(i)}
            for i, (n, v) in enumerate([("firefox", 11.6), ("code", 6.2), ("steam", 2.4)])]
    draw_card(cairo.Context(surf), CPU, rows, True, HINT)
    surf.write_to_png(os.path.join(outdir, "card.png"))
    surf = cairo.ImageSurface(cairo.FORMAT_ARGB32, 256, 256)
    draw_logo(cairo.Context(surf), 256)
    surf.write_to_png(os.path.join(outdir, "logo.png"))
    tray = "missing"
    try:
        load_gtk()
        tray = "ok (%s)" % AppIndicator.__name__.split(".")[-1] if AppIndicator else "missing"
    except Exception as e:  # no display is fine here
        tray = "gtk error: %s" % e
    print("tray library: %s; layer-shell: %s; number font: %s" % (tray, "yes" if globals().get("LayerShell") else "no", number_font()))
    ok = m.ram_total_gb > 0 and p.ready and globals().get("AppIndicator") is not None
    print("RESULT: %s" % ("OK" if ok else "FAIL"))
    return 0 if ok else 1


def single_instance(runtime):
    import fcntl
    os.makedirs(runtime, exist_ok=True)
    f = open(os.path.join(runtime, "lock"), "w")
    try:
        fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except OSError:
        return None
    return f


def main():
    ap = argparse.ArgumentParser(prog="traymeter", description="CPU, GPU, RAM, disk and network in the tray and on the desktop.")
    ap.add_argument("--version", action="version", version="TrayMeter " + VERSION)
    ap.add_argument("--desktop", action="store_true", help="show the desktop widget")
    ap.add_argument("--metrics", help="graphs to show this time, e.g. cpu,gpu,ram,disk,net")
    ap.add_argument("--self-test", metavar="DIR", help="check readings and draw sample pictures into DIR, then exit")
    args = ap.parse_args()
    if args.self_test:
        sys.exit(self_test(args.self_test))
    lock = single_instance(runtime_dir())
    if lock is None:
        print("TrayMeter is already running.")
        return
    load_cairo()
    load_gtk()
    if not Gtk.init_check(sys.argv[:1])[0]:
        sys.exit("TrayMeter: can't open the display. Start it from your desktop session.")
    App(args)
    signal.signal(signal.SIGINT, signal.SIG_DFL)
    GLib.unix_signal_add(GLib.PRIORITY_DEFAULT, signal.SIGTERM, Gtk.main_quit)
    Gtk.main()


if __name__ == "__main__":
    main()
