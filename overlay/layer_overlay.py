"""Ferris Sweep layer overlay for Windows.

Shows the active layer of the keyboard on screen while it is held. The
firmware writes "L<n>" to a second USB serial port (enabled by boot.py) when
the layer changes; this program reads that, takes the key labels from the
keymap.json on the keyboard drive, and draws the layer in an always-on-top,
click-through window. Layer 0 (Base) hides it.

    pythonw layer_overlay.py              run (tray icon if pystray is installed)
    python  layer_overlay.py --demo       cycle through the layers, no keyboard needed
    python  layer_overlay.py --autostart on|off
                                          start with Windows (shortcut in Startup)

Options: --port COM7 (skip auto-detection), --keymap path\\to\\keymap.json,
--position bottom|top, --opacity 0.92, --scale 1.0.
"""

import argparse
import ctypes
import json
import os
import queue
import string
import sys
import threading
import time
import tkinter as tk
from ctypes import wintypes

try:
    import serial
    from serial.tools import list_ports
except ImportError:
    serial = None

HERE = os.path.dirname(os.path.abspath(__file__))
REPO_KEYMAP = os.path.join(HERE, '..', 'firmware', 'keymap.json')
ADAFRUIT_VID = 0x239A
NUM_KEYS = 34

# ----------------------------------------------------------------- geometry
# Same as the configurator: QMK ferris/sweep positions, in key units.
COL_Y = [0.93, 0.31, 0, 0.28, 0.42]
GEOM = []
for _r in range(3):
    GEOM += [(c, COL_Y[c] + _r) for c in range(5)]
    GEOM += [(7 + c, COL_Y[4 - c] + _r) for c in range(5)]
GEOM += [(3.5, 3.75), (4.5, 4), (6.5, 4), (7.5, 3.75)]
BOARD_W, BOARD_H = 12, 5
HOMING = {13, 16}  # F and J: the keys with a nub

# ------------------------------------------------------------------- labels
LABEL = {
    'MINS': '-', 'EQL': '=', 'LBRC': '[', 'RBRC': ']', 'BSLS': '\\', 'SCLN': ';', 'QUOT': "'",
    'GRV': '`', 'COMM': ',', 'DOT': '.', 'SLSH': '/', 'EXLM': '!', 'AT': '@', 'HASH': '#',
    'DLR': '$', 'PERC': '%', 'CIRC': '^', 'AMPR': '&', 'ASTR': '*', 'LPRN': '(', 'RPRN': ')',
    'UNDS': '_', 'PLUS': '+', 'LCBR': '{', 'RCBR': '}', 'PIPE': '|', 'COLN': ':', 'DQUO': '"',
    'TILD': '~', 'LABK': '<', 'RABK': '>', 'QUES': '?',
    'ESC': 'Esc', 'TAB': 'Tab', 'ENT': 'Enter', 'SPC': 'Space', 'BSPC': '⌫', 'DEL': 'Del',
    'INS': 'Ins', 'CAPS': 'Caps', 'PSCR': 'PrtSc', 'PAUS': 'Pause', 'SLCK': 'ScrLk', 'NLCK': 'NumLk',
    'LEFT': '←', 'DOWN': '↓', 'UP': '↑', 'RGHT': '→', 'RIGHT': '→', 'HOME': 'Home', 'END': 'End',
    'PGUP': 'PgUp', 'PGDN': 'PgDn',
    'LCTL': 'Ctrl', 'LSFT': 'Shift', 'LALT': 'Alt', 'LGUI': 'Win', 'RCTL': 'Ctrl',
    'RSFT': 'Shift', 'RALT': 'AltGr', 'RGUI': 'Win',
    'MUTE': 'Mute', 'VOLD': 'Vol−', 'VOLU': 'Vol+', 'MPLY': 'Play', 'MPRV': 'Prev',
    'MNXT': 'Next', 'MSTP': 'Stop', 'BRID': 'Bri−', 'BRIU': 'Bri+',
    'MB_LMB': 'LClk', 'MB_RMB': 'RClk', 'MB_MMB': 'MClk', 'MS_UP': 'M↑', 'MS_DOWN': 'M↓',
    'MS_LEFT': 'M←', 'MS_RIGHT': 'M→', 'MW_UP': 'Wh↑', 'MW_DOWN': 'Wh↓',
    'BOOTLOADER': 'Boot', 'RELOAD': 'Reload',
}
for _d in '0123456789':
    LABEL['N' + _d] = _d
MOD_GLYPH = {'LCTL': '^', 'RCTL': '^', 'LSFT': '⇧', 'RSFT': '⇧', 'LALT': '⌥', 'RALT': '⌥',
             'LGUI': '⊞', 'RGUI': '⊞'}
TRNS_NAMES = {'', '_', '__', '___', 'TRNS', 'TRANSPARENT'}
NO_NAMES = {'NO', 'XXX', 'XXXXXXX'}
LAYER_VERBS = {'MO': 'hold', 'TG': 'toggle', 'TO': 'go to', 'DF': 'default', 'TT': 'tap-toggle'}


def split_args(s):
    args, depth, cur = [], 0, ''
    for ch in s:
        depth += (ch == '(') - (ch == ')')
        if ch == ',' and depth == 0:
            args.append(cur.strip())
            cur = ''
        else:
            cur += ch
    if cur.strip():
        args.append(cur.strip())
    return args


def parse(expr):
    """'HT(Z, LSFT)' -> ('HT', ['Z', 'LSFT']). Keyword args are dropped."""
    s = str(expr).strip()
    if s.startswith('KC.'):
        s = s[3:]
    if '(' in s and s.endswith(')'):
        name, inner = s.split('(', 1)
        args = [a for a in split_args(inner[:-1]) if '=' not in a.split('(')[0]]
        return name.strip().upper(), args
    return s.upper(), []


def label_of(expr):
    name, args = parse(expr)
    if name in MOD_GLYPH and args:
        return MOD_GLYPH[name] + label_of(args[0])
    return LABEL.get(name, name)


class Face:
    def __init__(self, main='', sub='', kind='key', layer=None):
        self.main, self.sub, self.kind, self.layer = main, sub, kind, layer


def face_of(expr, layer_names):
    def lname(arg):
        try:
            n = int(arg)
        except ValueError:
            return str(arg)
        return layer_names[n] if n < len(layer_names) else 'Layer %d' % n

    name, args = parse(expr)
    if name in TRNS_NAMES:
        return Face(kind='trns')
    if name in NO_NAMES:
        return Face(kind='no')
    if name == 'HT' and len(args) >= 2:
        hold = parse(args[1])[0]
        return Face(label_of(args[0]), LABEL.get(hold, hold))
    if name == 'LT' and len(args) >= 2:
        return Face(label_of(args[1]), lname(args[0]), 'layer', args[0])
    if name in LAYER_VERBS and args:
        return Face(lname(args[0]), LAYER_VERBS[name], 'layer', args[0])
    return Face(label_of(expr))


# ------------------------------------------------------------------- keymap
def sweep_drives():
    """Root paths of mounted drives whose label starts with SWEEP."""
    found = []
    mask = ctypes.windll.kernel32.GetLogicalDrives()
    for i, letter in enumerate(string.ascii_uppercase):
        if not mask & (1 << i):
            continue
        root = letter + ':\\'
        buf = ctypes.create_unicode_buffer(64)
        if ctypes.windll.kernel32.GetVolumeInformationW(root, buf, 64, None, None, None, None, 0):
            if buf.value.upper().startswith('SWEEP'):
                found.append(root)
    return found


class Keymap:
    def __init__(self, explicit=None):
        self.explicit = explicit
        self.path = None
        self.mtime = None
        self.layers = []

    def candidates(self):
        if self.explicit:
            return [self.explicit]
        return [os.path.join(d, 'keymap.json') for d in sweep_drives()] + [REPO_KEYMAP]

    def refresh(self):
        """Reload if a different file is now the best source, or it changed."""
        for path in self.candidates():
            try:
                mtime = os.path.getmtime(path)
            except OSError:
                continue
            if path == self.path and mtime == self.mtime:
                return
            try:
                with open(path, encoding='utf-8') as f:
                    data = json.load(f)
            except (OSError, ValueError) as e:
                print('could not read', path, '-', e)
                continue
            self.layers = [(l.get('name') or 'Layer %d' % i, list(l.get('keys', [])))
                           for i, l in enumerate(data.get('layers', []))]
            self.path, self.mtime = path, mtime
            print('keymap:', os.path.abspath(path))
            return

    def names(self):
        return [n for n, _ in self.layers]

    def keys(self, n):
        keys = self.layers[n][1] if n < len(self.layers) else []
        return (keys + ['NO'] * NUM_KEYS)[:NUM_KEYS]


# ------------------------------------------------------------------- serial
def parse_state(line):
    """b'L1 31 16' -> (1, {31, 16}): layer, then the positions held down."""
    parts = line.split()
    if not parts or not parts[0].startswith(b'L'):
        return None
    try:
        return int(parts[0][1:]), frozenset(int(p) for p in parts[1:])
    except ValueError:
        return None


def serial_worker(events, port_name, stop):
    """Finds the keyboard's data port and pushes layer numbers into events."""
    def candidates():
        if port_name:
            return [port_name]
        return [p.device for p in list_ports.comports() if p.vid == ADAFRUIT_VID]

    last_port = None
    while not stop.is_set():
        ports = candidates()
        if last_port in ports:  # try the one that worked before first
            ports.remove(last_port)
            ports.insert(0, last_port)
        got_one = False
        for dev in ports:
            if stop.is_set():
                return
            try:
                with serial.Serial(dev, 115200, timeout=0.5) as s:
                    s.dtr = True
                    s.write(b'?')  # ask for the current layer
                    deadline = time.time() + 1.5
                    while not stop.is_set():
                        state = parse_state(s.readline())
                        if state is not None:
                            if not got_one:
                                print('keyboard on', dev)
                                events.put(('connected', dev))
                            got_one, last_port = True, dev
                            events.put(('state', state))
                        elif not got_one and time.time() > deadline:
                            break  # not the data port (probably the REPL console)
            except (serial.SerialException, OSError):
                pass
            if got_one:
                events.put(('disconnected', dev))
                events.put(('state', (0, frozenset())))
                break
        stop.wait(1.0)


# ------------------------------------------------------------------- window
user32 = ctypes.windll.user32
GWL_EXSTYLE = -20
WS_EX_LAYERED = 0x00080000
WS_EX_TRANSPARENT = 0x00000020
WS_EX_TOOLWINDOW = 0x00000080
WS_EX_NOACTIVATE = 0x08000000
WS_EX_TOPMOST = 0x00000008
HWND_TOPMOST = -1
SWP_NOACTIVATE, SWP_SHOWWINDOW = 0x10, 0x40
SPI_GETWORKAREA = 0x0030

user32.GetWindowLongW.restype = ctypes.c_long
user32.SetWindowLongW.argtypes = [wintypes.HWND, ctypes.c_int, ctypes.c_long]
user32.SetWindowPos.argtypes = [wintypes.HWND, wintypes.HWND, ctypes.c_int, ctypes.c_int,
                                ctypes.c_int, ctypes.c_int, ctypes.c_uint]

C = {
    'bg': '#16171c', 'border': '#2e3039', 'key': '#262830', 'key_edge': '#33363f',
    'text': '#eceef3', 'sub': '#8b909c', 'dim': '#565a66', 'accent': '#7aa2f7',
    'held': '#2a3550', 'title': '#eceef3', 'hint': '#6b7080',
    'down': '#7aa2f7', 'down_edge': '#a9c1fb', 'down_text': '#11131a',
    'home': '#332e22', 'home_edge': '#e0b453', 'nub': '#f2c55c',
}


class Overlay:
    def __init__(self, args):
        self.args = args
        self.keymap = Keymap(args.keymap)
        self.events = queue.Queue()
        self.stop = threading.Event()
        self.layer = 0
        self.down = frozenset()
        self.visible = False

        self.root = tk.Tk()
        self.root.withdraw()
        self.root.title('Sweep layer overlay')
        self.root.overrideredirect(True)
        self.root.configure(bg=C['bg'])

        dpi = self.root.winfo_fpixels('1i') / 96.0
        self.s = dpi * args.scale
        self.u = round(62 * self.s)          # one key unit
        self.pad = round(18 * self.s)
        self.head = round(40 * self.s)
        self.w = BOARD_W * self.u + 2 * self.pad
        self.h = BOARD_H * self.u + self.head + self.pad
        self.font_main = ('Segoe UI Semibold', max(8, round(15 * args.scale)))
        self.font_small = ('Segoe UI Semibold', max(7, round(11 * args.scale)))
        self.font_sub = ('Segoe UI', max(6, round(8 * args.scale)))
        self.font_title = ('Segoe UI Semibold', max(8, round(14 * args.scale)))

        self.canvas = tk.Canvas(self.root, width=self.w, height=self.h, bg=C['bg'],
                                highlightthickness=0, bd=0)
        self.canvas.pack()

        # Tk tracks these itself, so they survive when Tk rebuilds the window.
        self.root.attributes('-toolwindow', True)
        self.root.attributes('-topmost', True)
        # Closing it from the taskbar or Alt+F4 must not end the app; quit is in the tray.
        self.root.protocol('WM_DELETE_WINDOW', lambda: None)

        self.root.update_idletasks()
        self.root.deiconify()
        self.root.update()
        self.hwnd = None
        self.restyle()
        # The window stays mapped and is hidden by making it fully transparent:
        # hiding it for real makes Tk re-centre it when it comes back.
        self.root.attributes('-alpha', 0.0)
        self.place()
        self.pin()

    STYLE = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST

    def restyle(self):
        """(Re)apply the click-through, no-taskbar styles. Tk resets the
        extended style now and then (display or DPI changes), which brings
        back a taskbar button and makes the window catch clicks."""
        self.hwnd = int(self.root.wm_frame(), 16)
        ex = user32.GetWindowLongW(self.hwnd, GWL_EXSTYLE)
        if ex & self.STYLE != self.STYLE:
            user32.SetWindowLongW(self.hwnd, GWL_EXSTYLE, ex | self.STYLE)
            return True
        return False

    def watchdog(self):
        try:
            if self.restyle():
                self.place()
                self.pin()
        except tk.TclError:
            return
        self.root.after(1000, self.watchdog)

    # -- layout
    def place(self):
        rect = wintypes.RECT()
        user32.SystemParametersInfoW(SPI_GETWORKAREA, 0, ctypes.byref(rect), 0)
        margin = round(24 * self.s)
        x = rect.left + (rect.right - rect.left - self.w) // 2
        y = rect.top + margin if self.args.position == 'top' else rect.bottom - self.h - margin
        self.x, self.y = x, y
        self.root.geometry('%dx%d+%d+%d' % (self.w, self.h, x, y))
        self.root.update_idletasks()

    def rrect(self, x0, y0, x1, y1, r, **kw):
        pts = [x0 + r, y0, x1 - r, y0, x1, y0, x1, y0 + r, x1, y1 - r, x1, y1,
               x1 - r, y1, x0 + r, y1, x0, y1, x0, y1 - r, x0, y0 + r, x0, y0]
        return self.canvas.create_polygon(pts, smooth=True, **kw)

    def draw(self, n, down=frozenset()):
        cv = self.canvas
        cv.delete('all')
        names = self.keymap.names()
        name = names[n] if n < len(names) else 'Layer %d' % n
        self.rrect(1, 1, self.w - 1, self.h - 1, round(14 * self.s), fill=C['bg'], outline=C['border'])
        cv.create_text(self.pad, self.head // 2 + round(4 * self.s), anchor='w', text=name,
                       fill=C['title'], font=self.font_title)
        cv.create_text(self.w - self.pad, self.head // 2 + round(4 * self.s), anchor='e',
                       text='layer %d' % n, fill=C['hint'], font=self.font_sub)

        base = self.keymap.keys(0)
        keys = self.keymap.keys(n)
        u, gap = self.u, max(2, round(4 * self.s))
        for pos, (gx, gy) in enumerate(GEOM):
            x0 = self.pad + gx * u + gap / 2
            y0 = self.head + gy * u + gap / 2
            x1, y1 = x0 + u - gap, y0 + u - gap
            f = face_of(keys[pos], names)
            fill, edge, color = C['key'], C['key_edge'], C['text']
            if f.kind == 'trns':
                f = face_of(base[pos], names)
                color = C['dim']
                if f.kind == 'layer' and str(f.layer) == str(n):
                    fill, edge, color = C['held'], C['accent'], C['accent']
                    f.sub = 'held'
            elif f.kind == 'no':
                fill, edge = C['bg'], C['key_edge']
            if pos in HOMING and fill in (C['key'], C['bg']):
                fill, edge = C['home'], C['home_edge']
            if pos in down:
                fill, edge, color = C['down'], C['down_edge'], C['down_text']
                if pos in HOMING:
                    edge = C['home_edge']
            self.rrect(x0, y0, x1, y1, round(7 * self.s), fill=fill, outline=edge,
                       width=max(2, round(2 * self.s)) if pos in HOMING else 1)
            if pos in HOMING:  # a little bar like the nub on the keycap
                nx, ny = round(8 * self.s), y1 - round(4 * self.s)
                cv.create_line((x0 + x1) / 2 - nx, ny, (x0 + x1) / 2 + nx, ny,
                               width=max(2, round(2 * self.s)), capstyle='round',
                               fill=C['down_text'] if pos in down else C['nub'])
            if f.kind == 'no' and pos not in down:
                continue
            cx, cy = (x0 + x1) / 2, (y0 + y1) / 2
            font = self.font_main if len(f.main) <= 3 else self.font_small
            if f.sub:
                cv.create_text(cx, cy - round(7 * self.s), text=f.main, fill=color, font=font)
                cv.create_text(cx, y1 - round(10 * self.s), text=f.sub,
                               fill=color if color in (C['accent'], C['down_text']) else C['sub'],
                               font=self.font_sub)
            else:
                cv.create_text(cx, cy, text=f.main, fill=color, font=font)

    # -- show / hide
    def pin(self):
        """Back on top of other topmost windows, in place, without focus."""
        user32.SetWindowPos(self.hwnd, HWND_TOPMOST, self.x, self.y, self.w, self.h,
                            SWP_NOACTIVATE | SWP_SHOWWINDOW)

    def show(self, n, down=frozenset()):
        self.keymap.refresh()
        self.draw(n, down)
        self.pin()
        self.root.attributes('-alpha', self.args.opacity)
        self.visible = True

    def hide(self):
        self.root.attributes('-alpha', 0.0)
        self.visible = False

    def set_state(self, n, down):
        changed_layer = n != self.layer
        self.layer, self.down = n, down
        if n == 0:
            self.hide()
        elif changed_layer or not self.visible:
            self.show(n, down)
        else:
            self.draw(n, down)  # only the pressed keys changed

    def poll(self):
        try:
            while True:
                kind, val = self.events.get_nowait()
                if kind == 'state':
                    self.set_state(*val)
                elif kind == 'quit':
                    self.quit()
                    return
                elif kind == 'preview':
                    self.preview(val)
        except queue.Empty:
            pass
        self.root.after(10, self.poll)

    def preview(self, n):
        self.show(n)
        self.root.after(2500, lambda: self.set_state(self.layer, self.down))

    def quit(self):
        self.stop.set()
        self.root.destroy()

    def run(self):
        self.keymap.refresh()
        if self.args.demo:
            threading.Thread(target=self.demo, daemon=True).start()
        else:
            threading.Thread(target=serial_worker, daemon=True,
                             args=(self.events, self.args.port, self.stop)).start()
        start_tray(self)
        self.root.after(10, self.poll)
        self.root.after(1000, self.watchdog)
        try:
            self.root.mainloop()
        except KeyboardInterrupt:
            pass
        self.stop.set()

    def demo(self):
        """Holds each layer's key and presses a few keys on it, then rests."""
        import random
        while not self.stop.is_set():
            for n in range(1, max(2, len(self.keymap.layers))):
                names = self.keymap.names()
                hold = {p for p, k in enumerate(self.keymap.keys(0))
                        if face_of(k, names).layer == str(n)}
                for p in random.sample(range(NUM_KEYS), 4):
                    self.events.put(('state', (n, frozenset(hold | {p}))))
                    if self.stop.wait(0.45):
                        return
                    self.events.put(('state', (n, frozenset(hold))))
                    if self.stop.wait(0.15):
                        return
                self.events.put(('state', (0, frozenset())))
                if self.stop.wait(0.8):
                    return


# --------------------------------------------------------------------- tray
def start_tray(ov):
    try:
        import pystray
        from PIL import Image, ImageDraw
    except ImportError:
        print('Tip: pip install pystray pillow for a tray icon. Ctrl+C here quits.')
        return

    img = Image.new('RGBA', (64, 64), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    d.rounded_rectangle((4, 10, 60, 54), 10, fill=(38, 40, 48), outline=(122, 162, 247), width=4)
    for i, x in enumerate((14, 28, 42)):
        d.rounded_rectangle((x, 22, x + 9, 31), 2, fill=(236, 238, 243))
        d.rounded_rectangle((x, 36, x + 9, 45), 2, fill=(122, 162, 247) if i == 1 else (236, 238, 243))

    def preview_item(i, name):
        return pystray.MenuItem('%d: %s' % (i, name), lambda: ov.events.put(('preview', i)))

    def layer_items():
        return [preview_item(i, n) for i, n in enumerate(ov.keymap.names()) if i]

    icon = pystray.Icon('sweep-overlay', img, 'Sweep layer overlay', pystray.Menu(
        pystray.MenuItem('Preview layer', pystray.Menu(lambda: layer_items())),
        pystray.MenuItem('Quit', lambda: (ov.events.put(('quit', None)), icon.stop())),
    ))
    threading.Thread(target=icon.run, daemon=True).start()


# ---------------------------------------------------------------- autostart
def autostart(on):
    startup = os.path.join(os.environ['APPDATA'], r'Microsoft\Windows\Start Menu\Programs\Startup')
    lnk = os.path.join(startup, 'Sweep layer overlay.lnk')
    if not on:
        if os.path.exists(lnk):
            os.remove(lnk)
        print('autostart off')
        return
    pyw = os.path.join(os.path.dirname(sys.executable), 'pythonw.exe')
    if not os.path.exists(pyw):
        pyw = sys.executable
    script = os.path.abspath(__file__)
    ps = ("$s=(New-Object -ComObject WScript.Shell).CreateShortcut('{lnk}');"
          "$s.TargetPath='{pyw}';$s.Arguments='\"{script}\"';"
          "$s.WorkingDirectory='{wd}';$s.Save()").format(
        lnk=lnk.replace("'", "''"), pyw=pyw.replace("'", "''"),
        script=script.replace("'", "''"), wd=HERE.replace("'", "''"))
    import subprocess
    subprocess.run(['powershell', '-NoProfile', '-Command', ps], check=True)
    print('autostart on:', lnk)


def main():
    ap = argparse.ArgumentParser(description='Show the Ferris Sweep layer on screen.')
    ap.add_argument('--port', help='serial port of the keyboard data channel, e.g. COM7')
    ap.add_argument('--keymap', help='keymap.json to take labels from (default: keyboard drive)')
    ap.add_argument('--position', choices=('bottom', 'top'), default='bottom')
    ap.add_argument('--opacity', type=float, default=0.92)
    ap.add_argument('--scale', type=float, default=1.0)
    ap.add_argument('--demo', action='store_true', help='cycle through layers without a keyboard')
    ap.add_argument('--autostart', choices=('on', 'off'), help='start with Windows, then exit')
    args = ap.parse_args()

    if args.autostart:
        autostart(args.autostart == 'on')
        return
    if serial is None and not args.demo:
        sys.exit('pyserial is missing: pip install pyserial')
    if not args.demo:
        # One overlay at a time: a second one couldn't open the port anyway.
        global _instance_mutex
        k32 = ctypes.WinDLL('kernel32', use_last_error=True)
        _instance_mutex = k32.CreateMutexW(None, False, 'SweepLayerOverlay')
        if ctypes.get_last_error() == 183:  # ERROR_ALREADY_EXISTS
            print('The overlay is already running.')
            return
    try:
        ctypes.windll.shcore.SetProcessDpiAwareness(2)
    except Exception:
        pass
    Overlay(args).run()


if __name__ == '__main__':
    main()
