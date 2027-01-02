# ShaderGraph

Double-click a graph or function in the Asset Browser, or choose **Tools > ShaderGraph**. The start screen offers blank graphs, reusable functions and six editable templates. Recent files show project-relative paths so you can distinguish graphs with the same name. You can also drop one or more `.shdrgrph` or `.shdrfunc` files onto the canvas. Each file opens in its own tab. Dropping an open file selects its existing tab and preserves unsaved edits.

**File > New From Template** creates an editable Textured Surface, Rim Light, Weathered Metal, Line, Sprite or Screen Tint graph. MCP clients can pass the same names to `shadergraph_create_from_template`.

- **Line** uses the Line Renderer's color and alpha gradient. Set **Line Texture** on the material and assign it under **Texturing** on the Line Renderer. Use **Texturing > Scroll** to move the texture along the line.
- **Sprite** draws a texture on a quad using the model tint and texture alpha. For a sprite sheet, set **Columns** and **Rows** on Flipbook and choose a zero-based **Frame** on the material. The Sprite Renderer component uses its own shader.

Right-click empty space to open the node picker. With nodes selected, right-click empty space to see actions for the selection. **Shift+A** opens the picker either way.

Right-click a node to add its type to **Favourites**. Open the node picker with an empty search to see favourites and the five most recent types. **Edit > Arrange Selection** lays out, aligns or distributes selected cards in one undo step. **Straighten Wires** aligns the sockets along the first selected incoming wire of each visible card.

Use **Ctrl+O** to open another file or choose **File > Recent Files** for the full list. Use **Ctrl+P** to search open tabs by filename or folder. An asterisk before a tab name marks unsaved changes. Hover over a shortened name to see the full path.

Legacy graphs and functions that use built-in nodes convert in memory. Projects with custom C# nodes need to [update those nodes](#adding-a-node-in-c) first. **Ctrl+S** saves the new graph format and writes the sibling `.shader` for surface and post-process graphs. **File > Save All Open Graphs** saves functions before generating shaders for their callers.

**If game code uses generated C# surfaces, update those references when you resave.** For example, `Surfaces.Rock` becomes `Surfaces.Graph_Rock_<hash>`, and a vector property named `Tint` becomes `g_vTint`. The hash comes from the project-relative shader path so graphs in different folders can share a filename. Moving or renaming a graph can change the class name again. Check the `public struct` and field names in the generated `.shader` for the exact identifiers. Existing `.vmat` parameter keys stay the same.

In a function, **View > Find Function Usages** lists saved project assets that call it directly or through another function. Choose a result to open it. MCP exposes the same search through `shadergraph_find_usages`. Saving a function regenerates the affected shaders from saved graphs, including closed callers. Unsaved tabs keep their edits. If an existing shader differs from the previous generated version, the rebuild skips it and logs a warning.

The graph owns its generated shader. Saving restores a missing shader. If another editor changes either file while the tab is open, ShaderGraph stops before overwriting the conflicting edit. Use **Save As** to keep your graph under a new name, or review the files on disk and reopen the graph. Opening a graph accepts the current shader as the version the next save can replace.

For post-process graphs, click empty canvas space to edit **Color** and **Alpha** in Properties. If an input is connected, **Show source** selects the node supplying its value.

## Example material

Open [Weathered Copper](Examples/weathered-copper.shdrgrph) and adjust **Weathering** from 0 to 1. Bare copper is smooth and reflective. The green patina is rougher and covers the metal. The material uses procedural noise and needs no textures.

- Double-click **Patina Mask** to see how coarse patches and fine pitting combine. Follow the wires from **Group Input** on the left to **Group Output** on the right. Double-click **Patina** on Group Output to preview the mask.
- Return with **Alt+Up** and open **Copper Finish**. Follow the three wires from **Patina** on Group Input. The same mask changes the base color, raises roughness and reduces metalness. Choose **Graph output** to see the finished material.
- Select a group or click empty space inside it to rename its pins in Properties. Clear a name to restore the automatic label. Drag from **Add Input** to a free child input, or from a node output to **Add Output**. You can also choose either action in Properties. When you group nodes that already use the same outside source, they share one input. Drag an existing Group Input pin to another free child input to feed both from the same source. Alt+click a child input to remove just that branch. Drag a Group Output pin to a different node output to change its source. Use the swap button in Properties to replace a socket. Disconnect external wires before removing a pin. MCP clients can use `shadergraph_inspect_group`, `shadergraph_set_group_pin`, `shadergraph_link_group_input` and `shadergraph_replace_group_pin`.

## Editing

Double-click the title in Properties or press **F2** to rename a node. Press **Enter** to accept or **Escape** to cancel. Saving or switching tabs also accepts the edit. The colored badge beside a custom name identifies the underlying operation. Clear the title to restore automatic naming. A title never renames a material parameter. For example, **Break up the edges** is the Lerp node that mixes the two scales of noise. MCP clients can use `shadergraph_set_title`.

Local groups share their name and **Description** across all linked instances. Edit either field in Properties on any instance. Hover over a group or shader function to read its description. For a shader function, click empty space in its graph to edit **Description**. The Add Node tooltip shows it below the function name.

Nodes grow and shrink with their titles, sockets and values. Hover over a shortened title to read the full name and operation. Hover over an inline value to see the full precision. Click to open the control, then drag a number or click it to type.

The Edit menu and toolbar tooltips name the next **Undo** or **Redo** action in the active tab. A continuous drag creates one history step.

Search for **Color** to add an opaque white HDR color. Click its swatch to open the color picker. The first socket returns RGBA and the four sockets below it expose individual channels. Connect the first socket to **Albedo** for the surface color and **A** to **Opacity** for transparency. Choose **Masked** or **Translucent** to use opacity.

Click the value beside the first output on **Float**, **Float 2**, **Float 3** or **Float 4** to edit it on the canvas. You can also edit these values in Properties. Changes update the preview without recompiling.

Use **Int**, **Int2** or **Int3** for signed counts and indices. Name the node or add it from the Blackboard to expose an integer material parameter. Values and slider bounds use whole numbers. Graph arithmetic still uses floating point, so divide two counts to get a fraction.

Drop one or more image assets onto the canvas to create texture samplers in a single undo step. ShaderGraph detects cubemaps automatically. Select a texture node to browse mounted images, paste a texture path or set the fallback color in Properties. Right-click the image field to copy its path or clear it. Enter a parameter name and press Enter to expose material settings. Escape cancels the text edit.

Early shader functions used named constants as inputs. ShaderGraph restores these inputs and keeps their defaults and connections. If a graph uses individual channels of an input, they share a **Split Vector** node.

**File > Save and Open Shader** saves the graph and opens the sibling shader in the default application for `.shader` files. This uses the saved versions of referenced functions. Use **File > Copy Shader Source** to inspect the generated code with unsaved function edits, without changing any files. Both actions are available for surface and post-process graphs.

**Ctrl+Tab** and **Ctrl+Shift+Tab** cycle through open documents. **Ctrl+W** closes the active tab. **Ctrl+G** groups the selection. Double-click a group or press **Alt+Down** to enter it. **Alt+Up** returns to its parent. **Ctrl+Shift+G** ungroups the selection. **Edit > Extract Selection to Function** creates a reusable `.shdrfunc` and connects a call in the original graph. To replace an existing function, select its file and confirm replacement. Save or discard any unsaved edits to that function first. Extraction keeps the group's pin names, order and shared inputs. An unplugged input can become a function argument when all its destinations have the same numeric default. Connect it first if they need different defaults or implicit coordinates.

**File > Recover Unsaved Graph** lists local copies from interrupted sessions, newest first. **Clear Unsaved Graphs...** permanently deletes the listed copies after confirmation. Open tabs and their current checkpoints are unaffected. The first save of a recovered tab asks where to keep it, including when saving all tabs or closing the tab. The tab keeps its undo history and the original recovery file stays untouched. Every five seconds, ShaderGraph snapshots tabs with completed, unsaved edits under the project's `.sbox/ShaderGraph/Recovery` folder. Saving, undoing to the saved state or explicitly discarding a tab clears its current session checkpoint. If the folder is temporarily unavailable, the next checkpoint retries the write. A recovery copy preserves the graph, including groups and wiring. Undo history belongs to the editing session.

Press **Ctrl+F** to find a node by title, type, group path or parameter key. **Tab** switches between all nodes and parameters. Use **Up** and **Down** to choose a result, **Enter** to focus it and **Escape** to cancel. Click an ancestor in the toolbar to jump back. Each group remembers its own view and selection while the tab is open. Reopening an unchanged graph restores the last group and canvas view, along with the preview camera.

**View > Snap Nodes to Grid** aligns new and dragged nodes to the canvas grid across all tabs. The node you grab snaps, preserving the rest of the selection’s spacing. Existing positions stay untouched until you move them. The editor remembers this preference separately from wire routing.

**View > Grid-Aligned Wires** switches all tabs between curves and right angles. Drag a middle segment to adjust a bend. Double-click the segment to reset it or press **Escape** during a drag to cancel. A wire running back toward the left can be adjusted at both ends and across the middle. Each move is a single layout edit and leaves the generated shader unchanged. The editor remembers the wire style, window size and dock layout. **View > Restore Default Layout** brings both docks back.

Vector constants show each number beside its output socket. Click a number to edit that channel or select the node to edit the whole vector in Properties. With the Color control selected, click the swatch in the header to open the color picker.

Press **F** to frame the selection or the whole graph when nothing is selected. When you zoom out too far to read the labels, the canvas shows an overview. Hover a card to see its name, drag to move or select cards, or double-click one to zoom in. Drag an empty part of a comment to move it and its contents. Zoom in to read the note or resize its frame.

Drag between sockets to connect nodes. The status bar explains incompatible connections. **Alt+click** a connected input to disconnect it.

Select nodes and press **Shift+C** or choose **Edit > Comment Selection** to frame them. Drag the frame to move everything inside, including nested comments. Click a node or wire to edit it as usual, or **Shift+drag** inside a frame to box-select nodes. Right-click the heading for the comment menu. Press **Shift+A** inside a frame to add a node. Press **F2** to rename a comment. Edit its color and multiline description in Properties.

**Shrink** fits a new frame to the selected nodes as you move them. Growing a frame over another node leaves that node independent. To detach nodes without moving them, select them and choose **Remove from Comment** from the right-click menu or press **Alt+P**. A selected frame keeps its contents. Drag a detached node outside and back in to reattach it. With **Shrink** off, drag the lower-right corner to resize manually. **Escape** cancels the drag. Empty notes created with **Add Node > Comment** and older comments without a Shrink setting use manual sizing.

Right-click a wire to preview its source, disconnect it or **Insert Reroute**. Drag the middle of the reroute to guide the wire around other nodes. Press **F2** to name it or add a comment in Properties. Right-click the reroute and choose **Dissolve Reroute** to keep every destination connected to the original source. **Delete** removes the connections too.

Right-click a node for actions on the current selection. Right-clicking another node selects it first. Unavailable commands dim automatically. The output node stays in place when you group or delete a selection.

Right-click empty space or press **Shift+A** over the canvas to search for a node at the pointer. The toolbar's **Add Node** button starts at the center of the view. If a node would cover another one, the editor finds a nearby free row. Drag a wire onto empty space to add and connect a compatible node in one step. Type to narrow the list and use **Up** and **Down** to choose a match, then press **Enter** to add it.

MCP clients can call `shadergraph_list_parameters` with the graph path. The result includes the current revision, node IDs, names, binding keys, material groups and priorities. Pass the IDs to `shadergraph_inspect_nodes` to read the current values and limits. A renamed function input keeps its original key for callers.

Release the mouse to finish a drag or press **Escape** to cancel it. Canvas shortcuts and clipboard commands are available again as soon as the drag ends.

With the canvas focused, use **Ctrl+A** to select all nodes on this level. **Ctrl+C** copies selected nodes and **Ctrl+X** cuts them. **Ctrl+V** pastes near the pointer, including into another tab or group. Internal wires and nested groups travel with the selection. The graph output stays in its document. **Ctrl+D** places a copy on a nearby free row, preserving the spacing and wires between selected nodes. The canvas pans to show the copy if needed and keeps your zoom level.

Select multiple nodes to change shared numeric inputs, vectors or colors in **Properties**. A field marked **Mixed** has different values across the selection. Editing one vector component leaves the other components unchanged on every node. Connected inputs are excluded. Drag a component label to adjust all selected values in one undo step.

Use **Ctrl+Z** to undo and **Ctrl+Y** or **Ctrl+Shift+Z** to redo. A numeric drag in the inspector or a socket editor counts as one edit.

Use `shadergraph_insert_reroute` with the destination node, input and canvas coordinates. For a group input, use the child node and port from `inputPins`. All branches of a shared group input stay together. Pass the returned node ID to `shadergraph_set_reroute_comment` or `shadergraph_dissolve_reroute`.

Use `shadergraph_set_wire_bend` with the destination node, input and segment. For a forward wire, `Middle` measures rightward from 12 graph units beyond the output. On a returning wire, `Exit` uses the same origin, `Entry` measures leftward from 12 units before the input (negative), and `Across` measures down from the output (positive). Omit `offset` to restore automatic routing. Inspect the input's `wireBends` to read its saved offsets.

MCP clients can inspect an input's `replacementOutputs` with `shadergraph_inspect_node` and pass the desired output name to `shadergraph_connect`.

## Preview

Open the output menu in the Preview toolbar for these actions.

- **Preview Material** loads a saved `.vmat` that uses this graph's shader, including its material overrides and static switches. You can also drop it onto the model. Choose **Graph output** to resume live editing.
- **Compare with Current Frame** freezes the left side. Change the graph and drag across the preview to move the divider. Choose **Stop Comparing** to release the snapshot.
- **Inspect Pixels** samples a clicked pixel as linear RGBA, including HDR values. The second row shows the world-space normal of the intersected mesh triangle. Normal maps can change the shading independently.
- **Bake Texture** writes a new square PNG at 256, 512, 1024, 2048 or 4096 pixels. A surface bakes the selected output or albedo over one UV tile. Values are linear and quantized to eight bits. Post-process graphs capture the scene with the effect applied.

Use `shadergraph_render` for an image response or `shadergraph_bake` for a new file in project Assets. Both accept a graph path, optional node ID and output name, size in pixels and time in seconds. Render defaults to the model. Set `tile` to true for a flat capture. Neither operation changes the open tab's preview.

The Preview toolbar shows the active output. Select a node and open the output menu to inspect a socket, including a disconnected output. Hover a socket to trace its wires and see the source type in the status bar. Constants also show the value of the selected channel. Double-click an output or a connected input to preview the source directly. Choose **Graph output** to return to the final result.

Drag a wire into empty space to search for a compatible node. From a texture input, choose **Reroute** to lay out the wire before connecting a source. The reroute accepts only the texture type required by that input. Connect the texture before adding a **Function Output** from the reroute or extracting a selection that turns the wire into a function input or output.

The picker checks the inputs that feed **Append Vector**, even through math nodes and reroutes. If only one channel fits, choosing a Float 3 connects X. Use **Split Vector** to choose a different channel.

Once a vector or texture preview is ready, switching between its channels updates the view without compiling another shader. This also works on Split Vector and through reroutes.

Opening an asset starts with the shader its preview needs. Opaque, masked and translucent surfaces share one shader. Switching blend modes changes the material state and inspecting a socket keeps the same shader. The welcome screen prepares post-processing first, then surfaces. For supported graphs, wiring a node or changing the preview target updates a small table of operations and inputs on the GPU. Value edits made in one frame share one upload. The first use on a machine can still take time while the engine populates its shader and graphics pipeline caches.

Images, cube maps, triplanar textures and color ramps share the same preview budget. On the shared shader, changing the filter or address mode updates the preview without recompiling. Each texture uses one value slot and each distinct sampler uses one more. Textures with identical sampler settings share that slot.

Reusable functions with supported numeric inputs and outputs share the live preview shader, including nested calls. Transmission, bent normals and both second-specular inputs also update on the shared shader. Wrapped subsurface scattering, Custom Slang, project-defined nodes and unsupported resource layouts use a dedicated preview shader. So do graphs that need more than 126 operation and value slots. These graphs can take longer to update when their structure changes. The editor keeps the last valid preview while compiling. Saving and **Check graph** always use the regular compiler.

Use the model menu in Preview to compare the material on a sphere, cube, plane, cylinder, capsule or torus. Choose **Custom Model...** to browse local, mounted or cloud models. You can also drop a model onto Preview to check its geometry and UVs. ShaderGraph saves the relative model path in the graph. Changing the model is undoable and leaves shader code unchanged. Drag to orbit, scroll to zoom or double-click the model to frame it. **Ctrl-drag horizontally** to turn the model under the lights while keeping the same face in view. **Reset model rotation** in the preview toolbar restores its orientation and keeps your orbit and zoom. The settings button opens scene controls under the toolbar and leaves the Properties selection alone.

Use **Compare** to make a 0 or 1 mask, or **Branch** to choose between two values. Both let you adjust A, B and the comparison live. Combine masks with **AND**, **OR**, **XOR**, **NAND**, **NOR** and **NOT**. Zero is false and every nonzero value is true.

Click empty canvas space or select **Surface Output** to edit **Shading Model** and **Blend Mode** in Properties.

Click the value next to an unconnected input to open its editor. Drag a number horizontally to adjust it, or click and type to replace it. While typing, drag the axis letter to adjust the value. You can also edit these values in Properties. MCP clients can use `shadergraph_reset_input` to clear an override.

Numeric constants, unplugged numeric inputs and Color Ramp edits update the preview through material attributes. On **Color Ramp**, **Factor** samples the gradient from 0 to 1. A vector input uses its first channel. Add, move, recolor or remove stops, adjust opacity and switch between linear and stepped blending without recompiling. The preview reads the exact stop times and values from a small floating-point texture. The saved shader embeds the authored stops directly and needs no ramp texture.

Read `gradient` with `shadergraph_inspect_node` and pass it to `shadergraph_set_color_ramp` or `shadergraph_build_nodes`. Each `color` stop pairs a time `t` with a color `c`. Use a color name, hex swatch or four RGBA components. Each `alpha` stop pairs `t` with opacity `a`. Choose `Linear` or `Stepped` for `blend`. The gradient replaces both sets of stops. To change just one stop, edit it in the returned gradient and send the whole gradient back.

In a function, press **Shift+A** and choose **Function Input** to add an argument. Drag from an input socket into empty space and choose **Function Input** to match the socket width and connect it. Drag from an output into empty space and choose **Function Output** to return its value. These actions are available at the top level of a function.

Choose **Float** through **Float4**, **Bool**, **Int**, **Int2** or **Int3** on function inputs and outputs. Integer ports truncate fractions toward zero. Boolean ports treat any nonzero value as true. Arithmetic uses floating-point values between nodes.

Set **Step** on a floating-point function input to control the increment for its default and each caller. Zero uses the default precision.

Select a **Function Input** and set **Section** in Properties to group it on the calling node. Give related inputs the same section name. Leave it empty for inputs that should always be visible. MCP clients can use `shadergraph_set_function_input_section`.

Select an input to edit its name, type and shared default in Properties. Select Function Result or clear the selection to rename, resize, map or remove outputs. Renaming preserves existing connections in callers.

A function output can preview as Albedo, Roughness or another material channel. If no connected output is mapped, the preview uses the first connected output in priority order as Albedo.

MCP clients can use `shadergraph_set_function_preview_channel` with the stable output key and a channel from `availablePreviewChannels`. Omit the channel to clear the assignment.

To resize a numeric socket through MCP, use `shadergraph_set_function_input_width` with the input node ID or `shadergraph_set_function_output_width` with the stable output key. Both keep the existing numeric type unless you pass `kind`. Use `Float` with width 1-4, `Int` with width 1-3 or `Bool` with width 1. For example, `kind: "Int", width: 2` gives Int2. Converting a texture port to a numeric type requires an explicit `kind`.

The MCP creation and add-input tools accept numeric types and default to Float. Declare texture inputs in the editor. The `shadergraph_add_function_output` tool inherits the source type when you omit `width` and `kind`. Always omit both for texture sources.

Editing a reusable function updates open caller previews before you save, including nested calls. Changing a texture's **Default color** updates previews without regenerating the shader. An assigned image still takes priority. Changing a public default updates calls that inherit it. Wires and explicit overrides keep their values.

You can switch tabs while a shader compiles. Tabs that generate the same shader share the compile and keep their own values and textures. Closing a tab or changing its output cancels pending work once no other tab needs it.

You can keep dragging while a shader compiles. The preview applies the latest values when the new material arrives. Switches and dropdowns such as **Clamp** and **Blend Mode** update live. A switch that enables a pixel-only feature still triggers validation in callers that use it for vertex displacement. Rewiring or changing the socket layout rechecks affected graphs in the background. Connecting a separate Float or vector of the same width to a numeric socket can reuse the current preview shader, even through reroutes. The last valid preview stays visible on error.

### Finding and fixing issues

Click **Check graph** in the status bar or choose **View > Graph Problems** (**Ctrl+Shift+M**) to check the current graph and its functions, including unsaved changes. The preview keeps the last working shader visible when compilation fails.

Click a problem to jump to the affected node and socket, even inside a group. **Properties** offers repairs for broken connections, invalid settings and unreadable values. Use **Reset** on a damaged constant, gradient or input to restore its default. You can also click an **Invalid** socket value to reset it. Undo restores the original data. Hover over a message for details or use the copy button to copy the full report.

`shadergraph_validate` checks graph generation and mounted texture paths without loading images. `shadergraph_compile` also loads uncached images to check dimensions and compiles the shader in Borealis. Check `compiled` for success. Both commands return errors before warnings, with the affected asset, node and socket when known. A successful compile can still have warnings.

## Blackboard and shader statistics

Open **View > Blackboard** or click the sliders beside Find. The blackboard lists named parameters from the whole graph, including groups. Filter by name, binding key or group. Click a name to find its declaration and edit it in Properties. Use **Add** to create a parameter in the current group. In a function, create inputs at the root.

Drag a parameter name onto the graph, click its link button or copy and paste the declaration in the same graph to place another use. Double-click a reference to return to the declaration. References follow renames. Use **Ctrl+D** to create an independent parameter. Duplicate it together with its references to redirect the new copies. To remove a parameter, remove its references first or select them together. Function inputs use their existing wired sockets.

- A texture reference has its own coordinates, filter and wrap settings. For example, sample Detail at two UV scales and blend the results. Both reads share one image binding.
- To receive an image in a reusable function, name its texture and set **Texture Source** to **Caller**. Give a texture of the same dimension in the top-level material the same binding name. All calls use that texture. The function keeps its own sampler and UVs. Its local image supplies the standalone preview and the fallback when the caller has no match. Renaming a binding across files requires updating both names.
- A named surface Branch or Boolean with **Render attribute** off offers **Switch Mode**. **Dynamic** keeps the choice uniform. **Static** generates Borealis `[Specialize]` so the pixel pipeline can fold the unused branch. Use it for expensive alternatives with few combinations. Each combination can require another pipeline. The editing preview always uses a live switch.

Click the chart in the status bar or choose **View > Shader Statistics** to check the current shader without saving. Function graphs report their preview. The **Switch combinations** count gives the upper bound for independent static switches per pixel pass. Each additional static switch doubles that bound. The counts describe generated source before GPU optimization. Material samples exclude scene buffers and count each site once per emitted function body. The Borealis timer includes queueing and cache lookup. It measures compilation, not GPU draw time.

### Texture wires and function ports

Drag **Texture** into empty space and choose **Reroute** to route the image without sampling it. **Result** carries the sampled color.

In a shader function, drop a texture wire on empty space and choose **Function Output**. Drag from a texture input to create a **Function Input**, or choose **Texture2D**, **TextureCube**, **Texture3D** or **Texture2DArray** in Properties. Connect **Preview Input** to test a texture inside the function. Each caller supplies its own matching texture.

Drag the handles on **Function Output** to reorder the sockets. Existing connections follow the socket names.

### Pass a different texture to each function call

1. In a function, give a 2D texture or cubemap a name and set **Texture Source** to **Input**. The name appears on every call. Renaming the input keeps its wires.
2. In the calling graph, connect a matching image's **Texture** output to that socket. Use **Result** when you want the sampled color instead. The function controls where and how to sample the image.
3. Leave a socket empty to use the function's own image. Set **Texture Source** to **Local** to keep that image private.

MCP can set `TextureSource` with `shadergraph_set_choice`. Use `shadergraph_inspect_node` on the call to get the stable input key and `textureKind`, then use `shadergraph_connect` with the source output `Texture`.

### Preview and edit operations

- Right-click an operation and choose **Show Node Preview** to see its first output on the card. Double-click an output to see it in the main preview.
- Open **Preview settings** to pause, change speed or scrub **Time (s)**. Scrubbing pauses the clock. The main preview and visible node previews share the tab's clock. The saved shader uses game time.
- Turn off **Auto compile** to defer wiring changes until you press **Refresh**. Values already bound to the displayed shader remain live.
- Press **M** on a connected single-output operation to pass its first connected input through. Press **M** again to restore it. This changes the saved shader.
- Drop a disconnected operation onto a wire to insert it. **Replace Node** maps connected sockets by name, then by position, and carries over compatible numeric overrides.
- Use **Edit > Select Unused on This Level** to inspect disconnected branches. **Remove Unused in Document** also checks inside groups. It keeps parameter declarations, function inputs, comments and groups. Undo restores the removed nodes together.

MCP offers `shadergraph_mute`, `shadergraph_insert_on_wire`, `shadergraph_replace_node`, `shadergraph_find_unused` and `shadergraph_remove_unused`. Replacement returns the new node ID.

## Surface materials

**Ambient Light Color** reads the current view's flat ambient light, including **Color Ambient Light** and the Sun's legacy **Sky Color**. **Color** is linear RGB before probe lighting. **Blend** ranges from 0 for probes to 1 for flat ambient light. The Preview dock uses its own scene lighting.

Choose **File > Create Material** to save the graph and create a new `.vmat` using its shader defaults. Existing materials keep their overrides. MCP provides `shadergraph_create_material`.

Use **Boolean** for a material checkbox or constant mask. Connect it to **Select** to choose between two values. A zero condition selects False. **Blend Material Layers** instead fades multiple surface channels together using one mask. Connect only the channels you need.

Choose **Advanced** under Shading Model for subsurface masking, RGB transmission, a tangent-space bent normal and a second specular lobe. Unconnected extensions do not add lighting code.

Click **Subsurface**, **Lighting** or **Specular** to show or hide its inputs. Folded sections keep their connections and draw wires to the heading. Hold a wire over a heading to open it, then drop it on the input. **Blend Material Layers** uses the same controls for **Layer A** and **Layer B**.

- **Per Light** adds RGB for each light to the standard shading. For example, multiply **Light Info → Color** by **Attenuation** and **Visibility** to include falloff and shadows. Use **Direction** for a world-space lighting calculation and **Sun** to distinguish the directional light from local lights.
- **Composite Lighting** sets the final color after lighting. Start with **Shaded Color** to keep the lit result. An RGB wire preserves the shaded alpha. Connect RGBA to replace it too.

The **Per Light** branch runs once per light affecting the pixel. Sharing a node with Albedo does not cache its result across passes. A shared texture is sampled again for every light, so keep expensive work in the surface or composite branch. This branch uses the surface UV gradients for 2D samples and mip zero for cubemaps. Nodes that need screen derivatives, including Bump, triplanar, volume, array and Scene Color samples, cannot feed **Per Light**.

Use Graph output in the Preview dock to see these branches. You can use **Light Info** and **Shaded Color** inside shader functions, including nested calls. Connect a return that reads Light Info to **Per Light** and one that reads Shaded Color to **Composite Lighting**. Use separate returns if a function needs both passes.

**Custom Slang** accepts one function in Properties or via `shadergraph_set_slang`. Click outside the field to apply the signature. Disconnect a wired socket before removing it.

Return `bool`, `float` through `float4` or `int` through `int3` for a single **Result** socket. For multiple outputs, declare a `void` function with named `out` parameters of those types. Assign each output on every path. The graph calls the function once even when several outputs are connected.

```hlsl
void Bands( float2 UV, float Scale, bool Flip, out float3 Color, out float Mask )
{
    Mask = step( 0.5, frac( UV.x * Scale ) );
    if ( Flip ) Mask = 1.0 - Mask;
    Color = float3( UV, Mask );
}
```

Inputs accept the same types plus `Texture2D`, `TextureCube`, `Texture3D` and `Texture2DArray`. An unwired `float2 UV` uses mesh UVs. A zero mask means false. Connect a matching **Texture** output to pass the resource directly.

Custom Slang reads the source texture in previews. Material image processors run when the texture is built. For a matching preview of an inverted sample, set **Processor** to **None** and use `1.0 - sampleColor` in the function, or pass the texture node's sampled **Result** into a `float4` input.

**Texture Array** samples a 2D array using UV coordinates and a zero-based **Slice**. Each reference can choose its own coordinates and slice. Supply the array by its render attribute name at runtime.

Connect the **Texture** output of a sampler or a Blackboard reference to a matching node to reuse its image.

- **Texture LOD**, **Texture Cube LOD**, **Volume Texture LOD** and **Texture Array LOD** sample a specific **Mip Level**. Zero is full resolution. Unconnected mip levels range from 0 to 11 for volumes and 0 to 15 for other textures. Each node has its own coordinates and sampler settings. You can use these nodes in Position Offset.
- **Texture2D Size**, **Texture Cube Size**, **Volume Texture Size** and **Texture Array Size** return the selected mip's dimensions in pixels, the size of one texel in UV units and the total number of levels. The array version also returns **Elements**. **Depth** on a volume counts slices at the chosen mip. For a one-pixel horizontal offset, add **Texel Width** to U.

Both operations use whole mip levels. A wired fraction rounds down and levels outside the available chain clamp to the closest level.

**Volume Texture** samples a 3D texture at UVW coordinates. With no wire it samples halfway through the volume using the mesh UVs. Supply the named texture as a render attribute at runtime. The image and default color are for preview.

The **Normal** socket takes a tangent-space normal. Connect a normal map through **Transform Normal** with decoding enabled, then adjust **Normal Strength**. A strength of 0 flattens the surface, 1 preserves the original and larger values exaggerate the relief.

For post-process effects such as lens distortion, use **Decode Normal** to unpack a linear RGB sample without a mesh.

**Position Offset** moves vertices in world space. To animate a flag along its local axes, connect the displacement through **Transform Direction** with **Object** as the input space and **World** as the output space. The offset rotates with the model and follows skinning. Its length is in world units. Use **Tangent** to work along the mesh's UV axes and normal.

**Render Face** defaults to **Dynamic**, so each material can enable **Render Backfaces**. Choose **Front** or **Both** to fix the setting for every material using this shader. Masked materials expose **Alpha Test Reference** (default 0.5), and translucent materials can enable **Additive Blend**. In **Dynamic** mode the preview has its own **Backfaces** toggle.

Enter a **Name** on a numeric constant or Branch to expose it. A named Branch becomes a switch. Clear its name to restore the comparison. Enable **Render attribute** to supply the value from code. Through MCP, read `material.name` and `material.attribute` with `shadergraph_inspect_node` and set both with `shadergraph_set_material_parameter`. Names must remain unique after shader prefixes are applied and spaces and punctuation are removed.

Use `shadergraph_repair_material_settings` to remove malformed settings while keeping valid group names, sort orders and custom fields.

### Recipes for the node picker

- **Weathered brick** — Connect **Brick Texture** to **Bump** through Height, then wire Normal to the surface normal. Use the same mask to blend mortar and brick colors. Feed the same coordinates from **Mapping** into both nodes so the relief follows the pattern.
- **Snow and moss** — Start with **Direction Mask**. Use **Value Noise 3D** with World Position to break up the boundary, then use **Height Mask** to control the transition between two material layers.
- **Glowing edges** — Connect Facing from **Layer Weight** to Strength on **Emission**. Use **Blackbody** for the color and connect the result to the surface emission input.
- **Color grading** — Use **Exposure** for stops of light and **RGB Curves** for individual channels. **Float Curve**, **Vector Curve** and **RGB Curves** use cubic Bezier controls. Start and End set the output at zero and one. Low and High shape the transition between them. The defaults pass values in that range through unchanged.
- **Screen effects** — In a post-process graph, connect **Scene Edges** to a blend factor to outline objects or use **Scene Blur**, **Scene Sharpen** or **Chromatic Aberration** as the color source. Each samples the original scene. Connect **Twirl**, **Lens Distortion** or **Pixelate** to Coords to change where it samples.

### Animated and relief textures

**Flipbook** selects a frame from a rectangular sprite sheet. Set Columns and Rows, multiply Time by the playback rate in frames per second and connect it to Frame. Connect Result to the texture coordinates. Frame zero starts at the top left. Negative frames wrap backwards.

**Parallax UV** offsets surface textures from one height sample. Sample the height map at the original UVs, connect its red channel to Height and route Result to the color and normal samplers. Pivot defaults to mid-gray. Scale sets depth in UV units. The offset is limited at grazing angles.

## Screen coordinates and scene depth

**Scene Color** reads the scene behind a surface or the input to a post-process effect. **Width** and **Height** give the dimensions of the viewport or post-process input in texels. **Texel Width** and **Texel Height** give the UV offset for one pixel along each axis of **Coords**. A surface uses translucent blending while it contains a Scene Color node. Remove the last one to restore its previous blend mode.

**Screen Coordinate** starts in **UV** mode with the top left at (0, 0) and the bottom right at (1, 1). Choose **Center** for a gradient from -1 to 1 across each axis, **Tiled** for repeating squares that keep their shape as the view resizes, or **Pixel** for render target coordinates. **Screen Position** also provides a projective **Raw** output. Divide its XY by its own W to recover viewport UVs.

Leave **Pixel Position** on **Depth** empty to sample the current pixel. To sample elsewhere, connect **Screen Position** XY or **Screen Coordinate** in **Pixel** mode and add an offset in pixels. **Raw** reads the depth buffer directly. **Eye** gives distance along the camera's forward axis in world units, matching **Linear Depth**. **Linear 0-1** divides that distance by the far plane distance and clamps it to the range 0 to 1.

Through MCP, use `shadergraph_set_choice` with `CoordinateMode` (`UV`, `Center`, `Tiled`, `Pixel`) or `DepthMode` (`Raw`, `Eye`, `Linear01`).

## Authoring through MCP

Use `shadergraph_list_parameters` to find a declaration and pass its node ID as `parameter` to `shadergraph_add_reference`. Optional `group`, `x` and `y` work as for `shadergraph_add_node`. A reference reports `parameterSource` through `shadergraph_inspect_node`. Set `SwitchMode` to `Static` or `Dynamic` and `TextureSource` to `Local` or `Caller` with `shadergraph_set_choice`. The result of `shadergraph_compile` includes `statistics`.

`shadergraph_inspect` reports the graph's `domain` (Surface, PostProcess or Function). Its `undo` and `redo` fields name the available actions. Pass the path and current revision to `shadergraph_undo` or `shadergraph_redo`. Each returns the next revision. A single `shadergraph_build_nodes` call is one undo step.

Use `shadergraph_duplicate_nodes` without offsets to place the copies in a free row, preserving the spacing between selected nodes. To choose the position yourself, pass `offsetX` and `offsetY` in graph units. If you provide just one, the other defaults to 32.

An open tab shares history with the editor. Undo and redo leave any draft in the tab until you call `shadergraph_save`. On closed files, each action updates the graph and its generated shader together. The session keeps history for the eight most recently edited closed files and hands it to the tab when you open one. History requires a matching file revision and clears on tool reload. Undoing an extraction restores the caller and leaves the reusable function asset in place.

In `shadergraph_build_nodes`, set `material` on a new node or an update to expose a numeric constant, texture or Branch. For example, give a Float3 a `material.name` of `Ice Tint`, a `material.group` of `Surface` and a `material.priority` of 5. Set `material.attribute` to true for a render attribute. Omitted fields keep their values. An empty name removes the binding. You can swap two names in one batch. A duplicate name or an unknown node field rejects the entire batch.

Use `shadergraph_set_material_group` with a graph path, edit revision and node ID to set `group`, `priority` or both. Inspect the node's `material` fields to read them back.

Use `shadergraph_set_parameter_control` with `Auto`, `Slider` or `Color`. A slider accepts `minimum` and `maximum`. Set `axis` to `X`, `Y`, `Z` or `W` to edit one component. Omit it to apply the supplied limits to all components. The same fields work on creation and updates in `shadergraph_build_nodes`. Read `constant.ranges` through `shadergraph_inspect_node` for the limits of each axis. Uniform sliders also report `constant.minimum` and `constant.maximum`.

Use `shadergraph_set_parameter_step` with the graph path, edit revision, node ID and step. Zero restores the default increment. Exposed Float through Float4 parameters carry their step into the Material Editor. The generated material also exposes color pickers and ranges shared by all components.

To add a comment through MCP, add a `CommentNode` and pass its ID to `shadergraph_set_comment`. Supply any combination of `title`, `description`, `color` and `shrink`. Set `size` only when Shrink is off. You can pass `shrink: false` in the same call. Each dimension can range from 64 to 10,000 canvas units. Omitted fields keep their current values.

1. Call `shadergraph_create` with a project asset path such as `shaders/tint.shdrgrph`. Keep the returned `revision` and `output` node ID. For an existing graph, `shadergraph_inspect` with `includeNodes: false` returns both IDs in a compact response. Pass `output` to `shadergraph_inspect_node` for its sockets.
2. For socket-aware discovery, call `shadergraph_node_types` with the graph path, node ID and an input or output name. Each match includes the socket to connect on the new node.
3. Call `shadergraph_build_nodes` with that path and revision. For a solid tint, add a node with key `tint`, type `Float3` and values `[0.2, 0.4, 0.8]`. In the same call, connect `from: tint` to the returned output node ID with input `Albedo`. The response maps `tint` to its permanent node ID. A node can also specify socket defaults in `inputs`, enum selections in `choices` and boolean settings in `toggles`. To edit existing nodes together, pass an `updates` map keyed by permanent node ID. Each entry accepts the same `values`, `inputs`, `choices` and `toggles` as a new node. Use `resetInputs` to clear overrides on several sockets in the same batch. The whole batch is one undo step.
4. Call `shadergraph_inspect_nodes` with both permanent IDs to inspect their sockets and values together. Call `shadergraph_compile` with the path to check the final shader in Borealis.
5. Pass the latest edit revision to `shadergraph_save`. MCP edits to a dirty editor tab join its undo history and stay in memory until saved. If inspection returns a `pendingEdit` message, inspect again after the gesture finishes.

When a texture has no image, **Default color** supplies its fallback. Use `shadergraph_set_texture_default` with a color name, hex RGBA or four comma-separated RGBA floats. The graph keeps the full precision of the material default and converts it to bytes when creating the texture.

A texture supplied through a render attribute still uses the selected image or fallback color in the preview. Post-process textures always use render attributes.

Through MCP, set `textureName` and `textureAttribute` together with `shadergraph_build_nodes`, or call `shadergraph_set_material_parameter` with the name and `attribute` flag. Read back `material.attribute` with `shadergraph_inspect_node`.

Texture nodes expose `ImageFormat` and `ColorSpace` in Properties and through `shadergraph_set_choice`. Image format controls material cooking. Source images can use BC7, DXT1, DXT5 or RGBA8888. An existing compiled texture keeps its own format.

## Adding a node in C#

**Porting a custom node?** The old `ShaderNode` and `BaseNode` subclasses and their `GraphCompiler` callbacks are no longer supported. Replace each class with a factory such as the one below. Use `[ShaderNode( "MyOldNode" )]` with the original asset type and keep socket keys stable so existing graphs can reconnect their wires.

Add a public, parameterless static factory to an editor class and annotate it with `[ShaderNode]`. ShaderGraph discovers the factory through `EditorTypeLibrary` after hotload. The node picker, MCP catalog, inspector and compiler all use its declaration.

The built-in **Degrees to Radians** node is a complete example of wrapping a Slang intrinsic.

```csharp
[ShaderNode( IsPure = true ), Title( "Degrees to Radians" ), Category( "Math" )]
public static ShaderIntrinsic Radians() => new( "radians", [new( "Degrees", 1 )] );
```

The method name is the asset type stored in the graph. Keep it stable when changing a display title. If you rename the method, specify the existing asset type in `[ShaderNode( "Radians" )]`. Socket names are saved in wires too. Use `ShaderInput.Label` to change a socket's display text while keeping its key. See [VectorMath.cs](Code/Nodes/VectorMath.cs).

### Declaring the shader

Use `ShaderIntrinsic` for a built-in operation with one to three numeric operands. By default the operand width follows the wiring. Set `OperandWidth` when Slang requires a particular vector size, or `ScalarResult` when the result is always scalar.

Use `[ShaderNode( Domain = NodeDomain.Surface )]` for operations that require mesh data. The picker and compiler use the same restriction.

Use `ShaderFunction` for a typed expression or a longer Slang body. Its arguments are the declared output width, the input sockets, the function body, and an optional Slang dependency (a module to import or a stock .slangh header to include). For example, the built-in color mix declares its two RGB inputs and a scalar factor in one place.

```csharp
[ShaderNode, Category( "Color" )]
public static ShaderFunction MixColor() => new( 3,
	[ShaderInput.Rgb( "A" ), ShaderInput.Rgb( "B", "1" ), new( "Factor", 1, "0.5" )],
	"return lerp( A, B, saturate( Factor ) );" ) { Channels = "RGB" };
```

Use `ShaderInput.Texture` to require a `Texture2D`, `TextureCube`, `Texture3D` or `Texture2DArray` resource. The optional `output` name adds a socket that forwards that same resource. For example, this node returns the aspect ratio as **Result** and passes the original image through **Texture**. Using only **Texture** skips the aspect ratio calculation.

```csharp
[ShaderNode, Category( "Texture" )]
public static ShaderFunction ImageAspect() => new( 1,
	[ShaderInput.Texture( "Image", ShaderTextureType.Texture2D, output: "Texture" )],
	"uint w, h; Image.GetDimensions( w, h ); return float( w ) / h;" );
```

Use `ShaderInput.Uv()` for a coordinate input that defaults to the primary UVs. Use `ShaderInput.Description` to explain an input's units or expected range. Outputs use the node summary by default. For a node with several outputs, use `OutputDescriptions = new() { ["X"] = "Radius from the center.", ["Y"] = "Angle in turns." }` to describe each one. The canvas, group pins and MCP share these descriptions. See **Polar Coordinates** in [PatternNodes.cs](Code/Nodes/PatternNodes.cs).

Each socket declares its component count and unplugged default. A numeric default supplies the inspector control and its live preview value. Set `IsIndex = true` for non-negative whole numbers such as a frame index or cell count. Set `DragStep` for a drag increment that still permits fractional typed values. Both keep wired expressions at full precision. Use `new ShaderInput( "Axis", [0, 0, 1] )` to declare a three-component socket pointing along Z. A function socket can also use a Slang expression such as `i.Uv` for an unplugged coordinate input. The compiler emits one helper per reachable function type, even when several nodes use it. See [PatternNodes.cs](Code/Nodes/PatternNodes.cs).

Use `ShaderInput.Rgb( "Tint", "1" )` for a white RGB input with an HDR color picker. For a colored default, use `new ShaderInput( "Tint", [1, 0.5f, 0] ) { IsRgb = true }`. Both forms expose the color semantics to MCP.

Add `Choice = new ShaderChoice<WavePattern>( "Pattern" )` to give a function an enum setting. The function receives the selected option index as an integer after its socket arguments. The canvas menu and Properties use the enum's display metadata. A change updates the preview through a uniform and the saved shader uses a constant. MCP uses the enum member name.

Use `Channels = "RGB"` to expose individual color channels alongside the vector output, or `"XY"` for a two-component coordinate. The canvas and MCP discover the sockets from the declaration. Each shader stage evaluates the vector once for all connected channels.

If the Slang body calls `ddx`, `ddy`, or `fwidth`, declare `UsesScreenDerivatives = true`. This gives the shader its derivative flag and lets the picker exclude the node from vertex-stage inputs such as Position Offset. See **Antialiased Step** in [PatternNodes.cs](Code/Nodes/PatternNodes.cs).

### Checking a new node

1. Search the canvas picker by title, alias, or a term from the factory's XML summary. The summary also appears as the description in MCP discovery. For MCP, call `shadergraph_node_types` with a matching `filter` and the graph `path`.
2. Pass the node ID to `shadergraph_compile` to preview it. Preview compilation and MCP wiring both infer a sole output such as `Factor`, or use `Result` when present. Supply the output key to choose a particular socket.
3. Wire the node into the graph output and compile the whole graph. Exercise its unplugged defaults and wired inputs. For a surface graph, save and inspect the sibling `.shader` to check the final generated code.
