// One compact card, as on Windows by the tray: tile, history graph, coloured name, big number.
// Designed at 40 px tall and scaled to the panel. Works in Plasma 5 (Qt 5) and Plasma 6 (Qt 6).
import QtQuick 2.15

Item {
    id: card
    property int metric: 0
    property var d: null
    property bool hover: false
    property bool light: false
    readonly property var colors: [[76, 194, 255], [108, 203, 95], [196, 146, 255], [255, 188, 66], [255, 122, 168]]
    readonly property var shorts: ["CPU", "GPU", "RAM", "DISK", "NET"]
    readonly property string fontName: "Roboto Condensed"
    readonly property real ch: Math.min(40, height - 4)
    readonly property real s: ch / 40
    readonly property real y0: (height - ch) / 2
    readonly property bool rate: d ? d.rate : false

    function rgb(c, a) { return Qt.rgba(c[0] / 255, c[1] / 255, c[2] / 255, a === undefined ? 1 : a) }
    function css(c, a) { return "rgba(" + c[0] + "," + c[1] + "," + c[2] + "," + (a === undefined ? 1 : a) + ")" }

    onDChanged: graph.requestPaint()
    onHoverChanged: graph.requestPaint()
    onWidthChanged: graph.requestPaint()
    onHeightChanged: graph.requestPaint()

    Canvas {
        id: graph
        anchors.fill: parent
        onPaint: {
            var ctx = getContext("2d")
            ctx.reset()
            if (!card.d)
                return
            var d = card.d, s = card.s, ch = card.ch, y0 = card.y0, x0 = 2, cw = width - 4
            var c = d.hot ? [255, 99, 99] : card.colors[card.metric]
            var r = 6 * s
            ctx.beginPath()
            ctx.moveTo(x0 + r, y0)
            ctx.arcTo(x0 + cw, y0, x0 + cw, y0 + ch, r)
            ctx.arcTo(x0 + cw, y0 + ch, x0, y0 + ch, r)
            ctx.arcTo(x0, y0 + ch, x0, y0, r)
            ctx.arcTo(x0, y0, x0 + cw, y0, r)
            ctx.closePath()
            ctx.fillStyle = card.light ? card.css([30, 32, 37], 235 / 255) : "rgba(255,255,255," + ((card.hover ? 36 : 18) / 255) + ")"
            ctx.fill()
            ctx.save()
            ctx.clip()
            var top = y0 + 4 * s, span = ch - 4 * s - 1
            function pts(series) {
                var n = series.length, out = []
                for (var j = 0; j < n; j++) {
                    var f = Math.min(1, Math.max(0, series[j] / d.scale))
                    out.push([x0 + j * (cw - 1) / Math.max(1, n - 1), top + span - f * span])
                }
                return out
            }
            function stroke(p, colour, lw) {
                ctx.beginPath()
                ctx.moveTo(p[0][0], p[0][1])
                for (var k = 1; k < p.length; k++) ctx.lineTo(p[k][0], p[k][1])
                ctx.strokeStyle = colour
                ctx.lineWidth = lw
                ctx.lineJoin = "round"
                ctx.stroke()
            }
            var p0 = pts(d.hist[0])
            ctx.beginPath()
            ctx.moveTo(p0[0][0] - 1, y0 + ch + 1)
            for (var i = 0; i < p0.length; i++) ctx.lineTo(p0[i][0], p0[i][1])
            ctx.lineTo(p0[p0.length - 1][0] + 1, y0 + ch + 1)
            ctx.closePath()
            ctx.fillStyle = card.css(c, 65 / 255)
            ctx.fill()
            stroke(p0, card.css(c, 200 / 255), Math.max(1, 1.2 * s))
            if (d.rate)
                stroke(pts(d.hist[1]), card.css([235, 235, 235], 170 / 255), Math.max(1, s))
            ctx.restore()
            // ▼ / ▲ markers for network
            if (d.rate && card.metric === 4) {
                for (var t = 0; t < 2; t++) {
                    var cap = 9 * s, ty = y0 + (t === 0 ? 16 : 28.5) * s, sz = cap * 0.62, cy = ty + cap / 2, mx = x0 + 4 * s
                    ctx.beginPath()
                    if (t === 0) { ctx.moveTo(mx, cy - sz * 0.38); ctx.lineTo(mx + sz, cy - sz * 0.38); ctx.lineTo(mx + sz / 2, cy + sz * 0.42) }
                    else { ctx.moveTo(mx, cy + sz * 0.38); ctx.lineTo(mx + sz, cy + sz * 0.38); ctx.lineTo(mx + sz / 2, cy - sz * 0.42) }
                    ctx.closePath()
                    ctx.fillStyle = t === 0 ? card.css(card.colors[4]) : card.css([235, 235, 235])
                    ctx.fill()
                }
            }
        }
    }

    // Text items, not canvas text: crisp at any scale. pixelSize = cap height / 0.72 (Roboto's cap ratio).
    Text {
        x: 2 + 4 * card.s
        y: card.y0 + 5 * card.s - 0.27 * font.pixelSize
        width: card.width - 4 - 8 * card.s
        text: card.shorts[card.metric]
        color: card.rgb(card.colors[card.metric])
        font.family: card.fontName
        font.bold: true
        font.pixelSize: Math.max(4, 7 * card.s / 0.72)
        fontSizeMode: Text.HorizontalFit
        minimumPixelSize: 4
    }
    Text {
        visible: !card.rate
        x: 2 + 4 * card.s
        y: card.y0 + 17 * card.s - 0.27 * font.pixelSize
        width: card.width - 4 - 8 * card.s
        text: card.d ? card.d.main : ""
        color: card.d && card.d.hot ? card.rgb([255, 99, 99]) : "white"
        font.family: card.fontName
        font.bold: true
        font.pixelSize: Math.max(6, 16 * card.s / 0.72)
        fontSizeMode: Text.HorizontalFit
        minimumPixelSize: 6
    }
    Repeater {
        model: card.rate ? 2 : 0
        Text {
            readonly property real lead: card.metric === 3 ? 0 : 9 * card.s * 0.62 + 1.5 * card.s
            x: 2 + 4 * card.s + lead
            y: card.y0 + (index === 0 ? 16 : 28.5) * card.s - 0.27 * font.pixelSize
            width: card.width - 4 - 8 * card.s - lead
            text: card.d ? (card.metric === 3 ? (index === 0 ? "R " : "W ") : "") + card.d.now_text[index] : ""
            color: index === 0 ? card.rgb(card.colors[card.metric]) : card.rgb([235, 235, 235])
            font.family: card.fontName
            font.bold: true
            font.pixelSize: Math.max(4, 9 * card.s / 0.72)
            fontSizeMode: Text.HorizontalFit
            minimumPixelSize: 4
        }
    }
}
