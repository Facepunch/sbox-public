# Gotchas: Borealis Envmap и `EnvmapProbe` (`sbox-public`)

Подводные камни, выявленные при расследовании `#12873`, реализации исправлений и верификации форка `nifigaprikolno/sbox-public` (`feat/envmap-fixes-reprojection`).

---

## 1. Vulkan image layout transitions при каскадном даунсэмпле (`CubeCapture.Filter`)

- **Ловушка:** при каскаде `j - 1 -> j` уровни `0..Mips - 2` переводятся `General -> ShaderRead` перед биндингом `cubeViews[i - 1]` в `DownsampleInput`. После завершения цикла в layout `General` остаётся **только** `Mips - 1`, а `0..Mips - 2` уже в `ShaderRead`.
- **Последствие:** общий барьер `General -> CopySource` на все mips вызывает ошибки Vulkan validation layers.
- **Правило:** переводить `0..Mips - 2` как `ShaderRead -> CopySource`, а `Mips - 1` отдельно как `General -> CopySource`. Уничтожать все временные views (`cubeViews[0..Mips-2]` и `mips[1..Mips-1]`) через `gpu.Destroy`.
- **Репроекция (`D_PASS == 2`):** mip 0 целевого куба переводится `ShaderRead -> General` под UAV `DownsampleOutput` и обратно `General -> ShaderRead` перед `Filter`; `filterSource` держится в `ShaderRead`.

---

## 2. Зеркальная конвенция `EnvmapProbe` (`WorldTransform.WithScale( -1 )`) и `SlangRequest` matrix layout

- **Ловушка A (`WithScale( -1 )`):** `EnvmapProbe` в режиме `Realtime` использует зеркальный трансформ `WorldTransform.WithScale( -1 )` и инвертированные границы `new BBox( -Bounds.Maxs, -Bounds.Mins )`. Полярность `get_dir` (`envmap_filtering.slangh`), `SceneCamera.CubeRotations` и `TextureCube` должна точно соответствовать этому пространству.
- **Ловушка B (`-matrix-layout-column-major`):** `SlangRequest` компилирует шейдеры с `-matrix-layout-column-major` и `-force-glsl-scalar-layout`. Байт-представление row-major `System.Numerics.Matrix4x4` в C# читается в Slang как транспонированный column-major `float4x4`, поэтому в `ReprojectStaleFaces` применяется умножение `mul( mat, float4( v, w ) )` (`WorldToCubeMatrix` и `CurCubeToWorld = curWorldToCube.Inverted`). Это отличается от `BinnedEnvMap.WorldToLocal`, где матрица вручную транспонируется в `float4x3` для `mul( vec, mat )`.
- **Правило:** при любом изменении cbuffer-матриц проверять конвенцию умножения (`mul( mat, vec )` vs `mul( vec, mat )`) и знак `WithScale( -1 )` / `new BBox( -Bounds.Maxs, -Bounds.Mins )`.

---

## 3. Компактные `R11G11B10F` кубы (`into != destination`): порядок `CopyIn`, `SnapshotMip0` и `CopyFace`

- **Ловушка:** для компактного формата `CubeCapture.CompactFormat` (`R11G11B10F`) рендер и фильтрация идут в промежуточный `RGBA16F` work-куб (`into != destination`).
- **Последствия при нарушении порядка:**
  - без `CopyIn( destination, into, 0, 1 )` при `faceMask != 0x3Fu` work-куб содержит устаревшие или чужие данные на нерендеримых гранях;
  - если делать `SnapshotMip0( into ) -> filterSource` **после** `CopyFace`, свежеотрендеренные грани перезапишут mip 0 до репроекции и не совпадут с `PrevFaceTransforms[0..5]`.
- **Правило:** строгий порядок: (1) `CopyIn` при `into != destination && faceMask != 0x3Fu` -> (2) `SnapshotMip0` -> (3) `CopyFace` только для масочных граней -> (4) `ReprojectStaleFaces` на `~faceMask & 0x3Fu` -> (5) `Filter` -> (6) `CopyOut`.

---

## 4. Деструктивный `target.Clear( Color.Red )` в `EnvmapProbe.RenderCubemap`

- **Ловушка:** старый `target.Clear( Color.Red )` перед каждым обновлением уничтожал все 6 граней предыдущего захвата.
- **Последствие:** при `FacesPerUpdate < 6` необновлённые грани и источник для репроекции превращались в сплошной красный цвет.
- **Правило:** очищать `_dynamicTexture.Clear( Color.Transparent )` ровно один раз в `CreateTexture()` при аллокации, и принудительно захватывать все 6 граней (`0x3F`) на первом захвате (`!_hasInitialCapture`).

---

## 5. Контракт теста `CubeCaptureTests.AfterFaceSeesItsFaceInTheCube` (DDGI bake hook)

- **Ловушка:** тест при `afterFace != null` проверяет наличие красного `(1, 0, 0, 1)` на ещё не отрендеренных гранях `i + 1` (`Assert.AreEqual( 1f, Read( handle, 0, i + 1 )[0], 0.01f )`).
- **Последствие:** безусловное удаление `ClearMip0( into )` в `CubeCapture.Render` сломает тест и контракт DDGI-захвата.
- **Правило:** вызывать `ClearMip0( into )` в `CubeCapture.Render` строго при `afterFace is not null && faceMask == 0x3Fu`, и пропускать в обычных и частичных захватах.

---

## 6. `NormalizeCubeBrightness`: отмена `TintColor` и пересвет до `32×`

- **Ловушка A (отмена `TintColor`):** `SampleEnvironmentMapLevel` (`environment_map.slangh`) уже домножает выборку на `TintColor` (`EnvMapColor`). Использование его в `flMeasured` делило яркость на `TintColor`, отменяя затемнение вплоть до потолка `32×`.
- **Ловушка B (`ContactHardening` + `flMax`):** `ContactHardening` (по умолчанию `true`) сдвигает `vSpecLevel` на резкие mips `0..2`, но `flMax` вычислялся по исходному `vRoughness.x`, усиливая блики до `32×`.
- **Правило:** измерять `flMeasured` нетонированным `SampleEnvMapLevel`, а в `NormalizeCubeBrightness` передавать `flEffectiveRoughness = saturate( vSpecLevel.x * vSpecLevel.x )` (включая DDGI-ветку).

---

## 7. Ненормализованный `vReflectionLocal` в `lerp` — в двух файлах (`lighting.slangh` и `classes/env_map.slangh`)

- **Ловушка:** параллакс-проекция возвращает локальную точку пересечения длиной `100–5000`, а `vNormalLocal` — единичный вектор. Без нормализации вклад нормали в `lerp(..., vNormalLocal, vSpecLevel.x)` падает ниже `1%`, плюс возможен `normalize( 0 ) = NaN`.
- **Важно:** этот паттерн присутствовал **в двух местах** — `game/core/shaders/sbox/lighting.slangh` (`CalculateIndirectLighting`, оба specular lobe) и `game/core/shaders/sbox/classes/env_map.slangh:42` (`EnvMap.From`).
- **Правило:** оба места исправлены через `NormalizeSafe` с fallback на `vNormalLocal` / `vNormalCubemapLocal` при нулевом векторе. При рефакторинге envmap-сэмплинга держать оба пути синхронными.

---

## 8. Slang/Borealis compute dispatch, `D_PASS` и `EnvmapReprojection_t`

- **`ShaderDrawer.Dispatch`:** в Borealis `Dispatch` принимает общее число потоков и сам делит на `[numthreads]` с округлением вверх (`(x + gx - 1) / gx`). Поэтому для `D_PASS == 2` с `[numthreads( 8, 8, 1 )]` вызывается `drawer.Dispatch( list, filter, attributes, size, size, 6 )`.
- **Хвостовые треды в `FilterCubemapFast`:** обязателен guard `if ( mip_level <= 0 ) return;` после `AdjustIdAndMipLevel( id, mip_level )`.
- **Cbuffer `EnvmapReprojection_t` (`Pack = 4`, 496 байт, смещения `0..492`):** передаётся через `attributes.SetData( "EnvmapReprojection_t", reprojectionBuffer )`. Структура `CubeCapture.ReprojectionConstants` сейчас `private` в `CubeCapture.cs` и не включена в `HandFilledConstants.All` — учитывать при добавлении глобальных проверок hand-filled cbuffer-структур.

---

## 9. `QuickFirstCaptures` refinement при `FacesPerUpdate < 6`

- **Ловушка:** при включённом `EnvmapScheduler.QuickFirstCaptures` первый захват пробы выполняется без теней солнца и мелких объектов, после чего планируется уточняющий захват (`refiningQuick`).
- **Последствие:** если уточняющий захват уважает `FacesPerUpdate < 6`, необновлённые грани останутся в «быстром» качестве на несколько циклов.
- **Правило:** `EnvmapScheduler.Capture` передаёт `forceFullCapture: refiningQuick` в `envmap.RenderCubemap(...)`, гарантируя полную перерисовку всех 6 граней при уточнении.

---

## 10. Строгая сборка: `TreatWarningsAsErrors`, `[Obsolete]` `BBox`, CS1591 и `[Expose]`

- **`BBox` конструктор:** `new BBox( center, size )` помечен `[Obsolete]` и ломает сборку под `TreatWarningsAsErrors`. Использовать `BBox.FromPositionAndSize( center, size )` или `new BBox( mins, maxs )`.
- **CS1591 XML-документация:** все новые `public` типы и перегрузки в `Borealis.Backend` (`CubeCapture.ReprojectionSetup`, перегрузки `Render`/`FinishFaces`) обязаны иметь XML-комментарии.
- **Публичный API allow-list (`Sandbox.Compiling`):** `EnvmapProbe` уже помечен атрибутом `[Expose]`, поэтому добавление `FacesPerUpdate` и `ReprojectStaleFaces` не потребовало изменений в `engine/Sandbox.Compiling/Compiler/Access/Rules/`. Для новых незаэкспоженных типов по-прежнему требуется регистрация в allow-list.

---

## 11. Локальная сборка требует `.NET 11 SDK` и `Setup.bat`

- **Ловушка:** на текущей машине установлены только `.NET 8/9/10` SDK и рантайм `.NET 11.0.1` (из поставки s&box); `game/bin/win64/slang.dll` отсутствует до запуска `Setup.bat`.
- **Проявление:** `dotnet build engine/Tools/SboxBuild/SboxBuild.csproj --no-restore` завершается с `NETSDK1045: The current .NET SDK does not support targeting .NET 11.0`.
- **Правило:** перед финальной компиляцией, `SboxBuild test` и `SboxBuild format --verify` установить `.NET 11 SDK` и выполнить `.\Setup.bat`.

---

## 12. Двойной сдвиг параллакса при движении, аллокации на кадр и Readback кубмап

- **Двойной сдвиг при репроекции:** так как `D_PASS == 2` перезаписывает устаревшие грани прямо в `mip 0` куба (`CurrentCubeTransform`), сохранение их прежних поз в `_faceCaptureTransforms` вызывало суммирование сдвигов на следующих кадрах (`(P1 - P0) + (P2 - P0)`). При `ReprojectStaleFaces == true` все 6 поз `_faceCaptureTransforms` обновляются в `currentCubeTx`; старые позы по отдельности хранятся только при `ReprojectStaleFaces == false`.
- **Zero-alloc перенос поз:** вместо выделения `new Transform[6]` каждый кадр в `EnvmapProbe` и `SceneBridge.Cube` используется value-type структура `FaceTransforms` (`F0..F5`).
- **Vulkan ReShade layer и `ReadSourceOf`:**
  - `ReShade64.dll` (неявный слой Vulkan) падает с кодом `1114` в `dotnet test`, вызывая ошибку валидации в `GpuTest.DestroyDevice`. Для тестовых прогонов отключать через `$env:VK_LOADER_LAYERS_DISABLE='~implicit~'`.
  - В `EnvmapCaptureDrawingTests` вызов `scene.PrepareSceneForRendering()` обязателен после `scene.PreRender()`, чтобы `AmbientLight` попал в `SceneWorld.AmbientLightColor`.
  - `BorealisVulkanRenderBackend.ReadSourceOf` должен проверять `(texture.DrawnByView || texture.Depth == 6)`, чтобы `GetPixels` передавал реальный `rendered.Layout` (`ShaderRead`) вместо `null` (`Undefined -> CopySource`).
