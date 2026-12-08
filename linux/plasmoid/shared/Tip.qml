// The top-3 card shown in Plasma's tooltip (theme colours, so it matches Plasma).
import QtQuick 2.15

Column {
    id: tip
    property int metric: 0
    property var d: null
    property bool ready: false
    property color textColor: "white"
    readonly property var colors: [[76, 194, 255], [108, 203, 95], [196, 146, 255], [255, 188, 66], [255, 122, 168]]
    readonly property color accent: Qt.rgba(colors[metric][0] / 255, colors[metric][1] / 255, colors[metric][2] / 255, 1)
    width: 280
    spacing: 4
    padding: 6

    Row {
        spacing: 6
        Rectangle { width: 8; height: 8; radius: 4; color: tip.accent; anchors.verticalCenter: parent.verticalCenter }
        Text { text: tip.d ? tip.d.header : ""; color: tip.textColor; font.bold: true; font.pixelSize: 13 }
    }
    Text {
        visible: !tip.d || !tip.d.top || tip.d.top.length === 0
        text: tip.ready ? "Nothing notable right now" : "Collecting data…"
        color: tip.textColor
        opacity: 0.6
        font.pixelSize: 12
    }
    Repeater {
        model: tip.d && tip.d.top ? tip.d.top : []
        Item {
            width: tip.width - 12
            height: 24
            readonly property real maxValue: Math.max.apply(null, tip.d.top.map(function (r) { return r[2] }).concat([1e-9]))
            Text { text: modelData[0]; color: tip.textColor; font.pixelSize: 12; width: parent.width - 80; elide: Text.ElideRight }
            Text { text: modelData[1]; color: tip.textColor; font.pixelSize: 12; font.bold: true; anchors.right: parent.right }
            Rectangle { y: 18; width: parent.width; height: 2.5; color: tip.accent; opacity: 0.2 }
            Rectangle {
                y: 18
                height: 2.5
                color: tip.accent
                width: parent.width * Math.max(0.02, Math.min(1, tip.metric <= 1 ? modelData[2] / 100 : modelData[2] / parent.maxValue))
            }
        }
    }
    Text {
        text: "Click: System Monitor · Right-click: menu"
        color: tip.textColor
        opacity: 0.6
        font.pixelSize: 11
    }
}
