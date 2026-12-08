// TrayMeter for GNOME: compact cards in the top bar, drawn like the Windows version.
// The TrayMeter app does the measuring and writes $XDG_RUNTIME_DIR/traymeter/state.json every second;
// this extension only draws it. While it runs, the app keeps its own tray icons hidden.

import GLib from 'gi://GLib';
import Gio from 'gi://Gio';
import St from 'gi://St';
import Clutter from 'gi://Clutter';
import Pango from 'gi://Pango';
import PangoCairo from 'gi://PangoCairo';
import * as Main from 'resource:///org/gnome/shell/ui/main.js';
import * as PanelMenu from 'resource:///org/gnome/shell/ui/panelMenu.js';
import * as PopupMenu from 'resource:///org/gnome/shell/ui/popupMenu.js';
import {Extension} from 'resource:///org/gnome/shell/extensions/extension.js';

const IDS = ['cpu', 'gpu', 'ram', 'disk', 'net'];
const SHORT = ['CPU', 'GPU', 'RAM', 'DISK', 'NET'];
const MENU_NAMES = ['CPU — processor', 'GPU — graphics', 'RAM — memory', 'Disk — read & write', 'Network — download & upload'];
const COLORS = [[76, 194, 255], [108, 203, 95], [196, 146, 255], [255, 188, 66], [255, 122, 168]];
const SECOND = [235, 235, 235];
const HOT = [255, 99, 99];
const WHITE = [255, 255, 255];
const FONT = 'Roboto Condensed, Barlow Semi Condensed, Ubuntu Condensed, DejaVu Sans Condensed, Sans';
const CARD_W = 34;
const HINT = 'Click: System Monitor · Right-click: menu';
const decoder = new TextDecoder();

function rgba(cr, c, a = 1) {
    cr.setSourceRGBA(c[0] / 255, c[1] / 255, c[2] / 255, a);
}

function rounded(cr, x, y, w, h, r) {
    r = Math.max(0.1, Math.min(r, w / 2, h / 2));
    cr.newSubPath();
    cr.arc(x + w - r, y + r, r, -Math.PI / 2, 0);
    cr.arc(x + w - r, y + h - r, r, 0, Math.PI / 2);
    cr.arc(x + r, y + h - r, r, Math.PI / 2, Math.PI);
    cr.arc(x + r, y + r, r, Math.PI, 1.5 * Math.PI);
    cr.closePath();
}

// Text whose height is exactly `cap`, squeezed sideways if wider than maxW (as in the app).
function fitText(cr, text, x, top, cap, maxW, color, alpha = 1, bold = true) {
    const layout = PangoCairo.create_layout(cr);
    layout.set_font_description(Pango.FontDescription.from_string(`${FONT} ${bold ? 'Bold' : ''} 100px`));
    layout.set_text(String(text), -1);
    const [ink] = layout.get_pixel_extents();
    if (ink.width <= 0 || ink.height <= 0)
        return 0;
    const sy = cap / ink.height;
    const sx = maxW > 0 && ink.width * sy > maxW ? maxW / ink.width : sy;
    cr.save();
    cr.translate(x, top);
    cr.scale(sx, sy);
    cr.translate(-ink.x, -ink.y);
    rgba(cr, color, alpha);
    PangoCairo.show_layout(cr, layout);
    cr.restore();
    return ink.width * sx;
}

function plainText(cr, text, x, y, px, color, alpha = 1, bold = false, maxW = 0, right = null) {
    const layout = PangoCairo.create_layout(cr);
    layout.set_font_description(Pango.FontDescription.from_string(`Sans ${bold ? 'Bold' : ''} ${px}px`));
    layout.set_text(String(text), -1);
    if (maxW > 0) {
        layout.set_width(maxW * Pango.SCALE);
        layout.set_ellipsize(Pango.EllipsizeMode.END);
    }
    const [, logical] = layout.get_pixel_extents();
    cr.moveTo(right !== null ? right - logical.width : x, y - logical.height * 0.78);
    rgba(cr, color, alpha);
    PangoCairo.show_layout(cr, layout);
}

function line(cr, series, scale, x, w, top, span) {
    const n = series.length;
    const pts = [];
    for (let j = 0; j < n; j++) {
        const f = Math.min(1, Math.max(0, series[j] / scale));
        pts.push([x + j * w / Math.max(1, n - 1), top + span - f * span]);
    }
    return pts;
}

function marker(cr, m, s, x, top, cap, color) {
    if (m === 3)
        return fitText(cr, s === 0 ? 'R' : 'W', x, top + cap * 0.25, cap * 0.75, cap, color);
    const sz = cap * 0.62, cy = top + cap / 2;
    if (s === 0) {
        cr.moveTo(x, cy - sz * 0.38); cr.lineTo(x + sz, cy - sz * 0.38); cr.lineTo(x + sz / 2, cy + sz * 0.42);
    } else {
        cr.moveTo(x, cy + sz * 0.38); cr.lineTo(x + sz, cy + sz * 0.38); cr.lineTo(x + sz / 2, cy - sz * 0.42);
    }
    cr.closePath();
    rgba(cr, color);
    cr.fill();
    return sz;
}

// The compact card, as on Windows by the tray. Designed at 40 px tall and scaled to the bar.
function drawCard(cr, w, h, m, d, hover, light) {
    const ch = Math.min(40, h - 4), y0 = (h - ch) / 2, s = ch / 40, cw = w - 4, x0 = 2;
    const c = d.hot ? HOT : COLORS[m];
    rounded(cr, x0 + 0.5, y0 + 0.5, cw - 1, ch - 1, 6 * s);
    if (light)
        rgba(cr, [30, 32, 37], 235 / 255);
    else
        cr.setSourceRGBA(1, 1, 1, (hover ? 36 : 18) / 255);
    cr.fillPreserve();
    cr.save();
    cr.clip();
    const top = y0 + 4 * s, span = ch - 4 * s - 1;
    const p0 = line(cr, d.hist[0], d.scale, x0, cw - 1, top, span);
    cr.moveTo(p0[0][0] - 1, y0 + ch + 1);
    for (const p of p0) cr.lineTo(p[0], p[1]);
    cr.lineTo(p0[p0.length - 1][0] + 1, y0 + ch + 1);
    cr.closePath();
    rgba(cr, c, 65 / 255);
    cr.fill();
    const stroke = (pts, col, a, lw) => {
        cr.moveTo(pts[0][0], pts[0][1]);
        for (const p of pts.slice(1)) cr.lineTo(p[0], p[1]);
        rgba(cr, col, a);
        cr.setLineWidth(lw);
        cr.stroke();
    };
    stroke(p0, c, 200 / 255, Math.max(1, 1.2 * s));
    if (d.rate)
        stroke(line(cr, d.hist[1], d.scale, x0, cw - 1, top, span), SECOND, 170 / 255, Math.max(1, s));
    cr.restore();
    const mx = x0 + 4 * s, inner = cw - 8 * s;
    fitText(cr, SHORT[m], mx, y0 + 5 * s, 7 * s, inner, COLORS[m]);
    if (!d.rate) {
        fitText(cr, d.main, mx, y0 + 17 * s, 16 * s, inner, d.hot ? HOT : WHITE);
    } else {
        for (let i = 0; i < 2; i++) {
            const t = y0 + (i === 0 ? 16 : 28.5) * s, cap = 9 * s;
            const sc = i === 0 ? COLORS[m] : SECOND;
            const mw = marker(cr, m, i, mx, t, cap, sc);
            fitText(cr, d.now_text[i], mx + mw + 1.5 * s, t, cap, inner - mw - 1.5 * s, sc);
        }
    }
}

// The top-3 card (same look as in the app and on Windows).
const TIP_W = 280, TIP_PAD = 12, TIP_HEAD = 22, TIP_ROW = 24;

function drawTip(cr, w, h, m, d, ready) {
    const bg = [38, 38, 40], ink = [240, 240, 240], dim = [160, 160, 165], c = COLORS[m];
    rounded(cr, 0.5, 0.5, w - 1, h - 1, 8);
    rgba(cr, bg);
    cr.fillPreserve();
    rgba(cr, [70, 70, 74]);
    cr.setLineWidth(1);
    cr.stroke();
    let y = TIP_PAD;
    rgba(cr, c);
    cr.arc(TIP_PAD + 4, y + 9, 4, 0, 2 * Math.PI);
    cr.fill();
    plainText(cr, d.header, TIP_PAD + 13, y + 14, 13, ink, 1, true);
    y += TIP_HEAD;
    const rows = d.top || [];
    if (!rows.length)
        plainText(cr, ready ? 'Nothing notable right now' : 'Collecting data…', TIP_PAD, y + 15, 12.5, dim);
    const max = Math.max(1e-9, ...rows.map(r => r[2]));
    rows.forEach((r, i) => {
        const ry = y + i * TIP_ROW;
        plainText(cr, r[0], TIP_PAD, ry + 13, 12.5, ink, 1, false, w - 2 * TIP_PAD - 84);
        plainText(cr, r[1], 0, ry + 13, 12.5, ink, 1, true, 0, w - TIP_PAD);
        const frac = m <= 1 ? r[2] / 100 : r[2] / max;
        rgba(cr, c, 45 / 255);
        cr.rectangle(TIP_PAD, ry + 17.5, w - 2 * TIP_PAD, 2.5);
        cr.fill();
        rgba(cr, c);
        cr.rectangle(TIP_PAD, ry + 17.5, (w - 2 * TIP_PAD) * Math.max(0.02, Math.min(1, frac)), 2.5);
        cr.fill();
    });
    y += 3 * TIP_ROW + 3;
    rgba(cr, [62, 62, 66]);
    cr.moveTo(TIP_PAD, y + 0.5);
    cr.lineTo(w - TIP_PAD, y + 0.5);
    cr.stroke();
    plainText(cr, HINT, TIP_PAD, y + 16, 11, dim);
}

export default class TrayMeterExtension extends Extension {
    enable() {
        this._dir = GLib.build_filenamev([GLib.get_user_runtime_dir(), 'traymeter']);
        this._state = null;
        this._hover = -1;
        this._cards = [];
        this._button = new PanelMenu.Button(0.5, 'TrayMeter', false);
        this._box = new St.BoxLayout({style_class: 'traymeter-box', y_expand: true});
        this._button.add_child(this._box);
        // runs before PanelMenu.Button's own handler: left click = System Monitor, right click = menu
        this._button.connect('event', (_a, ev) => this._onEvent(ev));
        Main.panel.addToStatusArea(this.uuid, this._button, 0, 'right');

        this._tip = new St.DrawingArea({width: TIP_W, height: TIP_PAD + TIP_HEAD + 3 * TIP_ROW + 26, visible: false, reactive: false});
        this._tip.connect('repaint', a => {
            const cr = a.get_context();
            const [w, h] = a.get_surface_size();
            if (this._state && this._hover >= 0)
                drawTip(cr, w, h, this._hover, this._state.metrics[IDS[this._hover]], this._state.ready);
            cr.$dispose();
        });
        Main.layoutManager.addTopChrome(this._tip);

        this._timer = GLib.timeout_add(GLib.PRIORITY_DEFAULT, 1000, () => {
            this._tick();
            return GLib.SOURCE_CONTINUE;
        });
        this._tick();
    }

    disable() {
        GLib.source_remove(this._timer);
        this._timer = 0;
        Main.layoutManager.removeChrome(this._tip);
        this._tip.destroy();
        this._tip = null;
        this._button.destroy();
        this._button = null;
        this._cards = [];
    }

    _tick() {
        try {
            GLib.mkdir_with_parents(this._dir, 0o700);
            GLib.file_set_contents(`${this._dir}/panel.alive`, `gnome ${Date.now()}`);   // tells the app to hide its tray icons
            const [ok, bytes] = GLib.file_get_contents(`${this._dir}/state.json`);
            this._state = ok ? JSON.parse(decoder.decode(bytes)) : null;
            if (this._state && Date.now() / 1000 - this._state.time > 5)
                this._state = null;                                    // the app isn't running
        } catch (e) {
            this._state = null;
        }
        this._button.visible = this._state !== null;
        if (!this._state)
            return;
        const on = this._state.on.map(id => IDS.indexOf(id));
        if (on.join() !== this._cards.map(c => c.m).join())
            this._rebuild(on);
        for (const c of this._cards) {
            c.area.queue_repaint();
            const [x, y] = c.area.get_transformed_position();
            const [w, h] = c.area.get_transformed_size();
            const at = `${Math.round(x + w / 2)} ${Math.round(y + h / 2)}`;
            if (at !== c.at) {                   // where each card is (used by the automated tests)
                c.at = at;
                console.log(`[traymeter] card ${IDS[c.m]} ${at}`);
            }
        }
        if (this._hover >= 0) {
            this._send('live');                  // every-second top-3 while the tip is open
            this._tip.queue_repaint();
        }
    }

    _rebuild(on) {
        this._box.destroy_all_children();
        this._cards = on.map(m => {
            const area = new St.DrawingArea({width: CARD_W, y_expand: true, reactive: true, track_hover: true});
            area.connect('repaint', a => {
                const cr = a.get_context();
                const [w, h] = a.get_surface_size();
                const d = this._state && this._state.metrics[IDS[m]];
                if (d)
                    drawCard(cr, w, h, m, d, a.hover, false);   // GNOME's top bar is dark
                cr.$dispose();
            });
            area.connect('notify::hover', a => this._setHover(a.hover ? m : -1, a));
            this._box.add_child(area);
            return {m, area};
        });
    }

    _setHover(m, area) {
        this._hover = m;
        if (m < 0) {
            this._tip.hide();
            return;
        }
        const [x, y] = area.get_transformed_position();
        const [, h] = area.get_transformed_size();
        const mon = Main.layoutManager.primaryMonitor;
        const tx = Math.max(mon.x + 8, Math.min(x + CARD_W / 2 - TIP_W / 2, mon.x + mon.width - TIP_W - 8));
        this._tip.set_position(Math.round(tx), Math.round(y + h + 6));
        this._tip.show();
        this._tip.queue_repaint();
    }

    _onEvent(ev) {
        if (ev.type() !== Clutter.EventType.BUTTON_PRESS)
            return Clutter.EVENT_PROPAGATE;
        if (ev.get_button() === 1) {
            this._send('monitor');
            return Clutter.EVENT_STOP;
        }
        this._setHover(-1, null);
        this._buildMenu();
        return Clutter.EVENT_PROPAGATE;      // the button opens its menu
    }

    _buildMenu() {
        const menu = this._button.menu;
        menu.removeAll();
        const s = this._state || {on: [], settings: {}};
        const add = (label, cmd, active = null) => {
            const it = active === null ? new PopupMenu.PopupMenuItem(label) : new PopupMenu.PopupSwitchMenuItem(label, active);
            it.connect('activate', () => this._send(cmd));
            menu.addMenuItem(it);
        };
        add('Desktop widget', 'toggle desktop', !!s.settings.desktop);
        const graphs = new PopupMenu.PopupSubMenuMenuItem('Graphs');
        MENU_NAMES.forEach((name, i) => {
            const it = new PopupMenu.PopupSwitchMenuItem(name, s.on.includes(IDS[i]));
            it.connect('activate', () => this._send(`toggle metric ${IDS[i]}`));
            graphs.menu.addMenuItem(it);
        });
        menu.addMenuItem(graphs);
        add('Start at login', 'toggle autostart', !!s.settings.autostart);
        menu.addMenuItem(new PopupMenu.PopupSeparatorMenuItem());
        add('Open System Monitor', 'monitor');
        add('Show as tray icons instead', 'tray icons');
        add('Quit TrayMeter', 'quit');
    }

    // Settings live in the app: hand it a one-line command.
    _send(cmd) {
        try {
            const f = Gio.File.new_for_path(`${this._dir}/commands`);
            const out = f.append_to(Gio.FileCreateFlags.NONE, null);
            out.write_all(new TextEncoder().encode(`${cmd}\n`), null);
            out.close(null);
        } catch (e) {
            logError(e, 'TrayMeter');
        }
    }
}
