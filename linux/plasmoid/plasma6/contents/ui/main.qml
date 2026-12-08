// TrayMeter for Plasma 6: compact cards in the panel. The TrayMeter app measures and writes
// $XDG_RUNTIME_DIR/traymeter/state.json every second; this widget only draws it.
import QtQuick
import QtQuick.Layouts
import org.kde.plasma.plasmoid
import org.kde.plasma.core as PlasmaCore
import org.kde.plasma.plasma5support as P5Support
import org.kde.kirigami as Kirigami

PlasmoidItem {
    id: root
    property var st: null          // the app's latest state
    property var shown: []         // which graphs have cards; changes only when the user toggles one
    property int hovered: -1
    readonly property var ids: ["cpu", "gpu", "ram", "disk", "net"]
    readonly property bool lightPanel: Kirigami.Theme.backgroundColor.hslLightness > 0.5
    readonly property string dir: '"${XDG_RUNTIME_DIR:-/tmp}/traymeter"'

    // the cards are the widget itself (no popup), as Plasma does for panel-only widgets
    preferredRepresentation: fullRepresentation
    Plasmoid.backgroundHints: PlasmaCore.Types.NoBackground
    toolTipMainText: ""
    toolTipSubText: ""

    function sh(cmd) { exec.connectSource(cmd + " # " + Date.now() + Math.random()) }
    function send(c) { sh("mkdir -p " + dir + " && echo '" + c + "' >> " + dir + "/commands") }
    function show(s) {
        if (s && !root.st)
            console.log("[traymeter] reading the app's state")
        root.st = s
        var on = s ? s.on : []
        if (on.join(",") !== root.shown.join(","))
            root.shown = on
    }

    P5Support.DataSource {
        id: exec
        engine: "executable"
        onNewData: function (source, data) {
            disconnectSource(source)
            if (source.indexOf("state.json") < 0)
                return
            try {
                var s = JSON.parse(data["stdout"])
                root.show(Date.now() / 1000 - s.time < 5 && s.panel !== false ? s : null)   // stale: the app isn't running
            } catch (e) {
                root.show(null)
            }
        }
    }
    Timer {
        interval: 1000
        running: true
        repeat: true
        triggeredOnStart: true
        // the heartbeat tells the app to hide its tray icons; "live" asks for every-second top-3 while hovered
        onTriggered: root.sh("mkdir -p " + root.dir + "; echo kde > " + root.dir + "/panel.alive; "
                             + (root.hovered >= 0 ? "echo live >> " + root.dir + "/commands; " : "")
                             + "cat " + root.dir + "/state.json")
    }

    fullRepresentation: Grid {
        id: grid
        readonly property bool vertical: Plasmoid.formFactor === PlasmaCore.Types.Vertical
        columns: vertical ? 1 : Math.max(1, root.shown.length)
        spacing: 2
        Layout.minimumWidth: vertical ? -1 : implicitWidth
        Layout.preferredWidth: vertical ? -1 : implicitWidth
        Layout.minimumHeight: vertical ? implicitHeight : -1
        Layout.preferredHeight: vertical ? implicitHeight : 40
        Repeater {
            model: root.shown
            delegate: Item {
                id: cardItem
                width: grid.vertical ? grid.width : 34
                height: grid.vertical ? 40 : grid.height
                property string at: ""
                Timer {   // where each card is (used by the automated tests)
                    interval: 2000; running: true; repeat: true
                    onTriggered: {
                        var p = cardItem.mapToGlobal(cardItem.width / 2, cardItem.height / 2)
                        var a = Math.round(p.x) + " " + Math.round(p.y)
                        if (a !== cardItem.at) { cardItem.at = a; console.log("[traymeter] card " + modelData + " " + a) }
                    }
                }
                Card {
                    anchors.fill: parent
                    metric: root.ids.indexOf(modelData)
                    d: root.st ? root.st.metrics[modelData] : null
                    hover: mouse.containsMouse
                    light: root.lightPanel
                }
                PlasmaCore.ToolTipArea {
                    anchors.fill: parent
                    mainItem: Tip {
                        metric: root.ids.indexOf(modelData)
                        d: root.st ? root.st.metrics[modelData] : null
                        ready: root.st ? root.st.ready : false
                        textColor: Kirigami.Theme.textColor
                    }
                    MouseArea {
                        id: mouse
                        anchors.fill: parent
                        hoverEnabled: true
                        acceptedButtons: Qt.LeftButton
                        onContainsMouseChanged: root.hovered = containsMouse ? index : (root.hovered === index ? -1 : root.hovered)
                        onClicked: root.send("monitor")
                    }
                }
            }
        }
    }

    Plasmoid.contextualActions: [
        PlasmaCore.Action { text: "Desktop widget"; checkable: true; checked: !!(root.st && root.st.settings.desktop); onTriggered: root.send("toggle desktop") },
        PlasmaCore.Action { text: "CPU"; checkable: true; checked: root.shown.indexOf("cpu") >= 0; onTriggered: root.send("toggle metric cpu") },
        PlasmaCore.Action { text: "GPU"; checkable: true; checked: root.shown.indexOf("gpu") >= 0; onTriggered: root.send("toggle metric gpu") },
        PlasmaCore.Action { text: "RAM"; checkable: true; checked: root.shown.indexOf("ram") >= 0; onTriggered: root.send("toggle metric ram") },
        PlasmaCore.Action { text: "Disk"; checkable: true; checked: root.shown.indexOf("disk") >= 0; onTriggered: root.send("toggle metric disk") },
        PlasmaCore.Action { text: "Network"; checkable: true; checked: root.shown.indexOf("net") >= 0; onTriggered: root.send("toggle metric net") },
        PlasmaCore.Action { text: "Start at login"; checkable: true; checked: !!(root.st && root.st.settings.autostart); onTriggered: root.send("toggle autostart") },
        PlasmaCore.Action { text: "Open System Monitor"; onTriggered: root.send("monitor") },
        PlasmaCore.Action { text: "Show as tray icons instead"; onTriggered: root.send("tray icons") },
        PlasmaCore.Action { text: "Quit TrayMeter"; onTriggered: root.send("quit") }
    ]
}
