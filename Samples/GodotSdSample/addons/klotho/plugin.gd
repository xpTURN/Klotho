# plugin.gd
@tool
extends EditorPlugin

const MENU_LABEL := "Klotho: Convert DataAsset JSON -> bytes"
const NAVMESH_MENU := "Klotho: Export FPNavMesh"
const STATICCOLLIDER_MENU := "Klotho: Export Static Colliders"
const VISUALIZER_MENU := "Klotho: NavMesh Visualizer"
const STATICVIEWER_MENU := "Klotho: Static Collider Viewer"
var _tool         # KlothoDataAssetConvertTool (C# [Tool][GlobalClass]) — requires the C# assembly built once.
var _context_menu # KlothoJsonContextMenu (C# [Tool][GlobalClass])
var _vis          # GodotFPNavMeshVisualizer (C# [Tool][GlobalClass]) — owns the 3D overlay + dock.
var _scviewer     # GodotFPStaticColliderViewer (C# [Tool][GlobalClass]) — dock + overlay, no forwarding (wire-only).

func _enter_tree() -> void:
    _tool = KlothoDataAssetConvertTool.new()
    add_tool_menu_item(MENU_LABEL, Callable(self, "_on_convert"))
    add_tool_menu_item(NAVMESH_MENU, Callable(self, "_export_navmesh"))
    add_tool_menu_item(STATICCOLLIDER_MENU, Callable(self, "_export_static_colliders"))

    _context_menu = KlothoJsonContextMenu.new()
    _context_menu.Init(_tool)
    add_context_menu_plugin(EditorContextMenuPlugin.ContextMenuSlot.CONTEXT_SLOT_FILESYSTEM, _context_menu)

    # NavMesh visualizer: controller owns the dock + 3D overlay. Force-forwarding is required
    # because the tool is data-driven (no selected node).
    _vis = GodotFPNavMeshVisualizer.new()
    _vis.Init(self)
    add_tool_menu_item(VISUALIZER_MENU, Callable(self, "_toggle_visualizer"))
    set_input_event_forwarding_always_enabled()
    set_force_draw_over_forwarding_enabled()
    # _handles() is intentionally NOT overridden — force lists are _handles-independent,
    # and overriding it on this shared plugin would claim to edit every selected object.

    # Static collider viewer: dock + 3D overlay only (wire-only) — needs no input/draw forwarding.
    _scviewer = GodotFPStaticColliderViewer.new()
    _scviewer.Init(self)
    add_tool_menu_item(STATICVIEWER_MENU, Callable(self, "_toggle_static_viewer"))

func _exit_tree() -> void:
    remove_tool_menu_item(MENU_LABEL)
    remove_tool_menu_item(NAVMESH_MENU)
    remove_tool_menu_item(STATICCOLLIDER_MENU)
    remove_context_menu_plugin(_context_menu)
    remove_tool_menu_item(VISUALIZER_MENU)
    remove_tool_menu_item(STATICVIEWER_MENU)
    if _can_run(_vis):
        _vis.Shutdown()
    if _can_run(_scviewer):
        _scviewer.Shutdown()
    _tool = null
    _context_menu = null
    _vis = null
    _scviewer = null

func _on_convert() -> void:
    if _can_run(_tool):
        _tool.ConvertSelected()

func _export_navmesh() -> void:
    var region = null
    for n in EditorInterface.get_selection().get_selected_nodes():
        if n is NavigationRegion3D:
            region = n
            break
    if region == null:
        push_error("[Klotho] Select a NavigationRegion3D in the scene.")
        return
    var exporter = GodotFPNavMeshExporter.new()
    exporter.ExportNavMesh(region)

func _export_static_colliders() -> void:
    var exporter = GodotFPStaticColliderExporter.new()
    exporter.ExportStaticColliders()

func _toggle_visualizer() -> void:
    if _ensure_ready(_vis):
        _vis.ToggleActive()

func _toggle_static_viewer() -> void:
    if _ensure_ready(_scviewer):
        _scviewer.ToggleActive()

func _forward_3d_gui_input(camera, event) -> int:
    if _can_run(_vis) and _vis.IsActive():
        return _vis.HandleInput(camera, event)
    return AFTER_GUI_INPUT_PASS

func _forward_3d_force_draw_over_viewport(overlay) -> void:
    if _can_run(_vis) and _vis.IsActive():
        _vis.DrawLabels(overlay)

func _process(delta) -> void:
    if _can_run(_vis):
        _vis.OnProcess(delta)

# False while the editor has failed to unload the C# assemblies: the tools are non-null placeholders then, and every
# call into them is a script error. A later build that reloads makes them callable again.
func _can_run(tool) -> bool:
    if tool == null:
        return false
    var script = tool.get_script()
    return script != null and script.can_instantiate()

# A C# reload shuts the tools down (OnBeforeSerialize), so one is set up again when its menu is used.
func _ensure_ready(tool) -> bool:
    if not _can_run(tool):
        return false
    if not tool.IsReady():
        tool.Init(self)
    return true
