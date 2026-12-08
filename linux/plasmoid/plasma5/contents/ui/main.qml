// TrayMeter for Plasma 5: compact cards in the panel. The TrayMeter app measures and writes
// $XDG_RUNTIME_DIR/traymeter/state.json every second; this widget only draws it.
import QtQuick 2.15
import QtQuick.Layouts 1.15
import org.kde.plasma.plasmoid 2.0
import org.kde.plasma.core 2.0 as PlasmaCore

Item {
    id: root
    property var st: null          // the app's latest state
    property var shown: []         // which graphs have cards; changes only when the user toggles one
    property int hovered: -1
    readonly property var ids: ["cpu", "gpu", "ram", "disk", "net"]
    readonly property bool lightPanel: PlasmaCore.Theme.backgroundColor.hslLightness > 0.5
    readonly property string dir: '"${XDG_RUNTIME_DIR:-/tmp}/traymeter"'

    Plasmoid.preferredRepresentation: Plasmoid.compactRepresentation
    Plasmoid.backgroundHints: PlasmaCore.Types.NoBackground
    Plasmoid.toolTipMainText: ""
    Plasmoid.toolTipSubText: ""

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

    PlasmaCore.DataSource {
        id: exec
        engine: "executable"
        onNewData: {
            disconnectSource(sourceName)
            if (sourceName.indexOf("state.json") < 0)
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

    Plasmoid.compactRepresentation: Grid {
        id: grid
        readonly property bool vertical: plasmoid.formFactor === PlasmaCore.Types.Vertical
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
                        textColor: PlasmaCore.Theme.textColor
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

    Component.onCompleted: {
        plasmoid.setAction("desktop", "Desktop widget")
        plasmoid.setAction("cpu", "CPU")
        plasmoid.setAction("gpu", "GPU")
        plasmoid.setAction("ram", "RAM")
        plasmoid.setAction("disk", "Disk")
        plasmoid.setAction("net", "Network")
        plasmoid.setAction("autostart", "Start at login")
        plasmoid.setAction("monitor", "Open System Monitor")
        plasmoid.setAction("tray", "Show as tray icons instead")
        plasmoid.setAction("quit", "Quit TrayMeter")
    }
    function action_desktop() { send("toggle desktop") }
    function action_cpu() { send("toggle metric cpu") }
    function action_gpu() { send("toggle metric gpu") }
    function action_ram() { send("toggle metric ram") }
    function action_disk() { send("toggle metric disk") }
    function action_net() { send("toggle metric net") }
    function action_autostart() { send("toggle autostart") }
    function action_monitor() { send("monitor") }
    function action_tray() { send("tray icons") }
    function action_quit() { send("quit") }
}
