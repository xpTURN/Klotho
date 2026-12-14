# Runs the steps Tools/check-godot-editor-reload.sh writes to res://probe_cmd ("<number> <step>") and prints the state
# of the Klotho editor tools after each one. It calls the functions behind the menu items and the docks' own buttons.
@tool
extends EditorPlugin

const CMD := "res://probe_cmd"
const KLOTHO := "res://addons/klotho/plugin.gd"
const KLOTHO_CFG := "klotho"

var _busy := false

func _process(_delta) -> void:
    if _busy or not FileAccess.file_exists(CMD):
        return
    var line := FileAccess.get_file_as_string(CMD).strip_edges()
    if line.is_empty():
        return
    DirAccess.remove_absolute(ProjectSettings.globalize_path(CMD))
    _busy = true
    var parts := line.split(" ")
    _run(parts[1])
    # Two frames: a freed node leaves the tree at the end of the frame.
    await get_tree().process_frame
    await get_tree().process_frame
    print("[probe] %s %s: %s" % [parts[0], parts[1], _state()])
    _busy = false

func _run(step: String) -> void:
    var klotho = _klotho(get_tree().root)
    match step:
        "nav": klotho._toggle_visualizer()
        "sc": klotho._toggle_static_viewer()
        "load":
            _load("NavMeshData", "res://probe.NavMeshData.bytes")
            _load("StaticColliders", "res://probe.StaticColliders.bytes")
        "convert":
            EditorInterface.select_file("res://probe.json")
            klotho._context_menu.call("OnConvert", PackedStringArray(["res://probe.json"]))
        "off": EditorInterface.set_plugin_enabled(KLOTHO_CFG, false)
        "on": EditorInterface.set_plugin_enabled(KLOTHO_CFG, true)

# nav / sc: docks of each tool in the editor. overlays / surfaces: the temporary meshes under the edited scene.
func _state() -> String:
    var overlays := 0
    var surfaces := 0
    var scene := EditorInterface.get_edited_scene_root()
    if scene == null:
        return "no edited scene"
    for n in scene.get_children():
        if n is MeshInstance3D and n.owner == null and not n.is_queued_for_deletion():
            overlays += 1
            surfaces += n.mesh.get_surface_count() if n.mesh else 0
    var tools := "off"
    var klotho = _klotho(get_tree().root)
    if klotho != null:
        if klotho._vis == null or klotho._scviewer == null:
            tools = "missing"
        elif klotho._vis.get_script().can_instantiate() and klotho._scviewer.get_script().can_instantiate():
            tools = "live"
        else:
            tools = "dead"
    return "nav=%d sc=%d overlays=%d drawn=%s tools=%s" % [
        _docks("NavMeshData").size(), _docks("StaticColliders").size(), overlays, "yes" if surfaces > 0 else "no", tools]

# A dock is found by the placeholder of its path field: a second copy of a dock gets another node name.
func _docks(kind: String) -> Array:
    return get_tree().root.find_children("*", "LineEdit", true, false).filter(
        func(e): return e.placeholder_text.begins_with("res://") and e.placeholder_text.contains(kind))

func _load(kind: String, path: String) -> void:
    for field in _docks(kind):
        field.text = path
        var dock = field.get_parent()
        for b in dock.find_children("*", "Button", true, false):
            if b.text == "Load":
                b.pressed.emit()
                break

func _klotho(node):
    for c in node.get_children(true):
        if c is EditorPlugin and c.get_script() != null and c.get_script().resource_path == KLOTHO:
            return c
        var found = _klotho(c)
        if found != null:
            return found
    return null
