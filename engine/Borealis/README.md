# Borealis

s&box's C# scene renderer. Everything the game, editor and panel apps draw goes through it.

Borealis owns render objects, visibility, lighting and frame recording. It draws through a device its host supplies
(`GpuDevice`, `GpuContext`); in s&box that is [Borealis.Backend](../Borealis.Backend/) on
[Borealis.Vulkan](../Borealis.Vulkan/). It knows nothing about GameObjects, cameras or native scene views: [Sandbox.Rendering](../Sandbox.Rendering/README.md)
mirrors scenes into it. Keep engine and tool integration in that bridge.

Dedicated servers, headless apps and content workers draw nothing.

## Layout

| Folder | What |
| --- | --- |
| [World](World/) | `RenderWorld`, `RenderObject`, `CustomObject`. |
| [World/Objects](World/Objects/) | Meshes, lights, envmaps, decals and their `RenderMesh` data. |
| [World/Environment](World/Environment/) | Scene lighting, light probe volumes, fog settings, 3D skybox. |
| [Culling](Culling/) | Spatial tree, frustum and screen-size culling. |
| [Pipeline](Pipeline/) | Views, frames, targets, collection, preparation, recording, view environment, shared passes. |
| [Pipeline/Features](Pipeline/Features/) | `RenderFeature`s: meshes, aggregates, clustered light/probe/decal binning. |
| [Pipeline/Layers](Pipeline/Layers/) | Render passes and their resource dependencies. |
| [Pipeline/Shadows](Pipeline/Shadows/) | Shadow views, culled and prepared like the main view; contact shadows. |
| [Pipeline/Fog](Pipeline/Fog/) | Volumetric fog and the fog constants. |
| [Shadows](Shadows/) | `ShadowMapper`: shadow allocation, caching, time slicing. |
| [Gpu](Gpu/) | The device contract (`GpuDevice`, `GpuContext`, resources), uploads, transform buffers. |
| [Diagnostics](Diagnostics/) | Stats, debug views, profiler zones. |

Public types are in `Borealis`; internals also use `.Features`, `.Culling`, `.Shadows` and `.Gpu`
(imported by [Assembly.cs](Assembly.cs)). Shared math such as `Matrix3x4` lives in Sandbox.System.

## A frame

`RenderSystem.Render( world, view, target )` renders into a `ViewTarget`:

1. **Collect** – query the tree, test bounds and screen size, group visible objects by feature.
2. **Prepare** – pick LODs, sort runs, pack lights, write transforms. Shadow views are collected and prepared the same way.
3. **Setup** – resolve GPU resources, upload constants and buffers.
4. **Draw** – record the needed layers and submit them in order.

Collect and Prepare are CPU-only, so they test without a GPU.

Layers are a plain list in [RenderSystem.Layers.cs](Pipeline/RenderSystem.Layers.cs). Each declares `Reads` and `Writes`
(`FrameResources`); planning drops producers nobody reads, unless `HasSideEffects`. `Reads` defaults to `Untracked`, a
scheduling barrier – declare real inputs (or `None`) to allow overlap.

With `RenderHost.AsyncCompute`, `FrameRecorder` runs consecutive `SupportsAsyncCompute` passes (contact shadows, AO) on
the compute queue beside independent graphics work such as shadow maps, and inserts the waits from the declared
resources. Large frames record in parallel, one context per recording thread; small frames stay serial.

## Connections

- [ManagedScene](../Sandbox.Engine/Systems/Render/ManagedScene/) – convars, scene-change notifications, shutdown.
  The bridge registers through [EngineHooks.cs](../Sandbox.Rendering/EngineHooks.cs).
- [Graphics.IFrameView](../Sandbox.Engine/Systems/Render/Graphics.FrameView.cs) – the view camera effects and custom
  drawing use. Don't assume a native scene view exists.
- [RenderTools.def](../Definitions/engine/Render/RenderTools.def) / [rendertools.cpp](../../src/engine2/sbox/rendertools.cpp) –
  native helpers the bridge uses to read native draw and light state.

## Build and test

From the repo root. Close BorealisLab first; it locks `game/bin/managed`.

```powershell
dotnet run --project engine/Tools/SboxBuild/SboxBuild.csproj -- build --skip-native
dotnet test -c Release --no-build engine/Tests/Borealis.Test
dotnet test -c Release engine/Tests/Borealis.Vulkan.Test
dotnet run --project engine/Tools/SboxBuild/SboxBuild.csproj -- borealis-render-tests
```

- **Borealis.Test** – headless device that records what frames submit. Tests that prepare frames use
  `[DoNotParallelize]` (`ShadowMapper` and `Application.FrameCount` are static).
- **Borealis.Vulkan.Test** – real Vulkan, fresh device per test, validation checked at shutdown. Tests that install a
  render host or prepare frames derive from `RenderGpuTest` and run serially.
- **Render tests** – BorealisLab captures the lab presets on Lavapipe and compares them with
  [GoldenTruth/Borealis](../Tests/GoldenTruth/Borealis/). `-golden-truth-update` approves new images.

Look at the captures. A passing comparison can mean both sides drew nothing – turn the feature off once to check the
test notices.

## BorealisLab

From `game/`:

```powershell
bin/managed/borealislab.exe
bin/managed/borealislab.exe -construct -real
```

The first opens a 1920x1080 window with every lab preset listed and a VSync switch; Left/Right step presets. The
second times Construct's frames on Borealis.Vulkan (`-map ident` for another map). Warm up before measuring. Add a preset to `LabPresets` for each new
feature.

## Debugging

- Frame plan: the dev tools' Rendering tab (`DebugOverlay.ScenePlan`) – layers, dependencies, segments, timings.
- Debug views: `r_managed_debug_lod`, `r_managed_debug_cull`, `r_managed_debug_shadows`
  ([DebugViews.cs](Diagnostics/DebugViews.cs)).
- Profiler zones: [Zones.cs](Diagnostics/Zones.cs).

For wrong pixels, check pass constants, resource dependencies, object flags and shader modes first. Missing constants
usually fail silently.

## Conventions

- **No steady-state allocation.** Pool per-view state by stable identity. No LINQ, iterators, capturing lambdas or
  string formatting in hot paths. `PipelineTests.CollectAndPrepareDoNotAllocate` enforces it.
- **Resolve GPU resources in Setup**, not Collect or Prepare.
- **Workers** read prepared state and write only their own context and lists. Warm caches before dispatch. Main-thread
  work goes through `RenderFeature.CanRecordOffMainThread`.
- **Passes are self-contained.** Bind targets, viewport and view constants with `BeginPass`/`BindFrame`; use
  `SetPassCombo` for pass-local shader choices. Never rely on the previous pass's state.
- **GPU structs** match shader layouts exactly. Skinning writes the vertex cache (`GpuContext.AllocateVertexCache`)
  before draws submit.
- **Lifetimes.** Dispose owned GPU resources before shutdown. `GpuDevice.MaterialFromShader` materials are shared – don't
  destroy them.
- **Interop.** Native helpers go through `rendertools` and `.def` bindings; never hand-edit generated interop.
- **Ports** cite the native function or file they came from.
- **Style.** Engine math types (`Vector3`, `Matrix`, `Rotation`), not `System.Numerics`. `Vector3 ==` is approximate;
  use `Equals` for exact checks. Match the surrounding code: tabs, spaces inside parentheses, camelCase private fields,
  `s_` thread-statics. Warnings are errors and public members need docs.

## Extending

**Object type:** derive `RenderObject` in `World/Objects/` (override `SizeCulled` to skip the size tree), add a
`RenderFeature` in `Pipeline/Features/` with shadow support, register it in `RenderSystem` (light binning stays
first), sync it from Sandbox.Rendering, add a lab preset.

**Layer:** add it in `Pipeline/Layers/`, place it in `RenderSystem.Layers.cs`, declare `Reads`/`Writes` and let
planning cull it rather than duplicating reader checks in `IsNeeded`. New mesh run lists go in `MeshRuns` and
`MeshRenderFeature.Lists.cs` with a `ClassifierTests` case.

**Bridge state:** preserve native flags, layer membership, material overrides and camera attributes. Read native
draw state rather than re-deriving it, and notify the mirror from every setter.
