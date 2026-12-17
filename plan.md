# План работ: исправления Borealis Envmap и инкрементальная репроекция `EnvmapProbe`

## Контекст

- **Форк:** `nifigaprikolno/sbox-public`
- **Ветка:** `feat/envmap-fixes-reprojection`
- **Upstream issue:** `Facepunch/sbox-public#12873`
- **Цель:**
  1. Исправить все 6 подтверждённых багов пайплайна захвата, фильтрации и сэмплинга кубмап в Borealis.
  2. Добавить инкрементальные динамические обновления `EnvmapProbe` (`FacesPerUpdate` `1..6`) с GPU compute-репроекцией необновлённых граней (`D_PASS == 2`) через статическую геометрию параллакса (`Bounds` + `Projection`).

---

## Часть 1. Исправление 6 багов Borealis Envmap (`#12873`)

1. **Каскадный даунсэмпл `j - 1 -> j` в `CubeCapture.Filter`**
   - **Файл:** `engine/Borealis.Backend/CubeCapture.cs`
   - **Проблема:** `DownsampleInput` биндился один раз на `BaseMip = 0, MipCount = 1` для всех уровней `j = 1..6`, из-за чего mip 6 пропускал `99.6%` текселей mip 0 и терял/искажал небольшие HDR-источники света.
   - **Реализация:** создаются временные per-mip `TextureCube` SRV views (`cubeViews[0..Mips-2]`, `BaseMip = m, MipCount = 1, LayerCount = 6`); перед генерацией mip `i` уровень `i - 1` переводится `General -> ShaderRead` и биндится в `DownsampleInput`. После каскада уровни `0..Mips - 2` переводятся `ShaderRead -> CopySource`, а `Mips - 1` — `General -> CopySource`. Все временные `cubeViews` и `mips` уничтожаются через `gpu.Destroy`.

2. **Однопроходная GGX-фильтрация `FilterCubemapFast`**
   - **Файл:** `engine/Borealis.Backend/CubeCapture.cs`
   - **Проблема:** повторный проход цикла `for ( int pass = 0; pass < 2; pass++ )` перефильтровывал уже GGX-отфильтрованные mips `1..6`, вызывая чрезмерное размытие, квадратичный рост overshoot отрицательных весов (`11.3× -> 127.6×`) и 100% деградацию mips `4..6`.
   - **Реализация:** двойной цикл удалён; `FilterCubemapFast` (`D_PASS == 1`) выполняется ровно 1 раз поверх каскадной пирамиды, скопированной в `filterSource`.

3. **Защита от отрицательных/неконечных значений и хвостовых потоков в `envmap_filtering.slangh`**
   - **Файлы:** `game/core/shaders/sbox/envmap_filtering.slangh`, `game/core/shaders/passes/lighting/envmap_filtering_cs.shader`
   - **Проблема:** `pow(..., 1.0f / 2.2f)` на signed `RGBA16F` без проверки знака/конечности генерирует `NaN` или схлопывает тексели в `0`; хвостовые треды workgroup после `AdjustIdAndMipLevel` могли исполняться с `mip_level <= 0`.
   - **Реализация:**
     - в `FilterCubemapFast` сразу после `AdjustIdAndMipLevel( id, mip_level )` добавлен ранний выход `if ( mip_level <= 0 ) return;`;
     - перед `pow( vSample, 1.0f / 2.2f )` добавлена санитизация `vSample = select( isfinite( vSample ), max( vSample, 0.0f ), 0.0f );`.

4. **Недеструктивная очистка кубмапы при захвате**
   - **Файлы:** `engine/Borealis.Backend/CubeCapture.cs`, `engine/Sandbox.Engine/Scene/Components/Light/EnvmapProbe.cs`
   - **Проблема:** `EnvmapProbe.RenderCubemap` вызывал `target.Clear( Color.Red )`, а `CubeCapture.Render` заливал живой mip 0 красным `(1, 0, 0, 1)` перед рендером граней — последующие грани сэмплировали красный цвет, а при частичных обновлениях уничтожались предыдущие грани.
   - **Реализация:**
     - из `EnvmapProbe` удалён `target.Clear( Color.Red )`; `_dynamicTexture.Clear( Color.Transparent )` выполняется один раз при создании в `CreateTexture()`;
     - в `CubeCapture.Render` вызов `ClearMip0( into )` сохранён строго при `afterFace is not null && faceMask == 0x3Fu` (совместимость с DDGI bake hook и тестом `CubeCaptureTests.AfterFaceSeesItsFaceInTheCube`), и пропущен во всех остальных путях.

5. **Исправление `NormalizeCubeBrightness` в `lighting.slangh`**
   - **Файл:** `game/core/shaders/sbox/lighting.slangh` (использует существующий нетонированный `SampleEnvMapLevel` из `game/core/shaders/sbox/environment_map.slangh`)
   - **Проблема:**
     - `flMeasured` использовал тонированный `SampleEnvironmentMapLevel`, отменяя `TintColor` (`EnvMapColor`) вплоть до `32×`;
     - при `ContactHardening` (по умолчанию `true`) `vSpecLevel` опускался к резким mips `0..2`, но `flMax` считался по исходному `vRoughness.x`, давая пересвет до `32×`.
   - **Реализация:**
     - `NormalizeCubeBrightness` измеряет `flMeasured` через нетонированный `SampleEnvMapLevel( vNormalCubemapLocal, 1.0f, tCube ).rgb`;
     - в `CalculateIndirectLighting` передаётся `flEffectiveRoughness = saturate( vSpecLevel.x * vSpecLevel.x )` (включая ветку смешивания с DDGI).

6. **Безопасная нормализация `vReflectionLocal` перед `lerp`**
   - **Файлы:** `game/core/shaders/sbox/lighting.slangh`, `game/core/shaders/sbox/classes/env_map.slangh`
   - **Проблема:** ненормализованный вектор параллакса длиной `100–5000` смешивался через `lerp` с единичным `vNormalLocal` (`length == 1`), снижая вклад нормали до `< 1%` с риском `normalize( 0 ) = NaN`.
   - **Реализация:** в `lighting.slangh` (`CalculateIndirectLighting`, оба specular lobe — основной и `S_TWO_LOBE_SPECULAR`) и в `classes/env_map.slangh` (`EnvMap.From`) применяется `NormalizeSafe` к направлению параллакса и к результату `lerp`, с fallback на `vNormalLocal` / `vNormalCubemapLocal` при нулевой длине.

---

## Часть 2. Инкрементальные обновления `EnvmapProbe` и статическая репроекция (`D_PASS == 2`)

### 1. Свойства и состояние `EnvmapProbe`
- **Файл:** `engine/Sandbox.Engine/Scene/Components/Light/EnvmapProbe.cs`
- Новые свойства инспектора в `[Header( "Realtime Updates" )]`:
  - `FacesPerUpdate` (`[ShowIf( nameof( Mode ), EnvmapProbeMode.Realtime ), Property, Range( 1, 6 ), DefaultValue( 6 )]`, clamp `1..6`) — число граней куба, рендерящихся за цикл обновления.
  - `ReprojectStaleFaces` (`[ShowIf( nameof( Mode ), EnvmapProbeMode.Realtime ), HideIf( nameof( FacesPerUpdate ), 6 ), Property, DefaultValue( true )]`) — GPU-репроекция необновлённых граней с их прошлых поз захвата через статический прокси (`Projection`: `Box` / `Sphere` и `Bounds`).
- Внутреннее состояние пробы:
  - `_nextFaceCursor` — круговой курсор граней (`0..5`);
  - `_hasInitialCapture` — гарантия полного 6-гранного захвата (`0x3F`) при первом рендере, `forceFullCapture` или `FacesPerUpdate >= 6`;
  - `_faceCaptureTransforms` (`CubemapRendering.FaceTransforms` — inline value-type структура для 6 граней без аллокаций в куче) хранит последние позы захвата каждой грани (`WorldTransform.WithScale( -1 )`), сбрасываемые в `ResetPartialCaptureState()` при `OnDisabled()`, выходе из `Realtime` и пересоздании `_dynamicTexture`. Когда `ReprojectStaleFaces == true`, после захвата все 6 поз обновляются в `currentCubeTx` (иначе перепроектированные грани повторно смещались бы с двойным сдвигом на следующем кадре).

### 2. Проброс и планировщик
- **Файлы:**
  - `engine/Sandbox.Engine/Systems/Render/CubemapRendering.cs`
  - `engine/Sandbox.Rendering/Bridge/SceneBridge.Cube.cs`
  - `engine/Sandbox.Rendering/Bridge/EnvmapScheduler.cs`
- `CubemapRendering.PartialCaptureOptions` + `[ThreadStatic] CurrentPartialCapture` + новая перегрузка `CubemapRendering.Render(..., in PartialCaptureOptions)` сохраняют полную обратную совместимость `ISceneRenderer.RenderToCube` и всех существующих вызовов.
- `SceneBridge.Cube.cs` добавляет перегрузку `RenderToCube(..., in PartialCaptureOptions)`, читает `CubemapRendering.CurrentPartialCapture`, маппит `SceneCubemap.ProjectionMode` (`Box -> 0`, `Sphere -> 1`) в `CubeCapture.ReprojectionSetup`, хранит `FaceMask`, `Reprojection` и `RemainingFaces` (`BitOperations.PopCount`) в `SpreadCapture` и корректно учитывает реальное число оставшихся граней в `QueuedFaces` для spread и синхронных захватов.
- `EnvmapScheduler.cs` вызывает `envmap.RenderCubemap( forceFullCapture: refiningQuick )` при уточнении `QuickFirstCaptures`, чтобы ни одна грань не оставалась в быстром качестве при `FacesPerUpdate < 6`.

### 3. GPU Compute-репроекция (`D_PASS == 2`) и API `CubeCapture`
- **Файлы:**
  - `engine/Borealis.Backend/CubeCapture.cs`
  - `game/core/shaders/passes/lighting/envmap_filtering_cs.shader`
  - `game/core/shaders/sbox/envmap_filtering.slangh`
- В `CubeCapture`:
  - `public struct FaceTransforms` (инлайн value-type для 6 поз без аллокаций в куче) и `public struct ReprojectionSetup` (`CurrentCubeTransform`, `PrevFaceTransforms`, `ProjectionMode`: `0 = Box`, `1 = Sphere`, `2 = NoParallax`, `Bounds`);
  - `ReprojectionConstants` (`Pack = 4`, 496 байт) -> `cbuffer EnvmapReprojection_t`;
  - новые перегрузки `Render(..., uint faceMask, ReprojectionSetup? reprojection = null, Action<int, ViewTarget> afterFace = null)` и `FinishFaces(..., uint faceMask, ReprojectionSetup? reprojection = null)` (существующие перегрузки сохранены);
  - для компактного `R11G11B10F` (`into != destination`): `CopyIn` засеивает mip 0 при `faceMask != 0x3Fu`, `SnapshotMip0` копирует прежний mip 0 в `filterSource` **до** `CopyFace`, затем `ReprojectStaleFaces` обновляет устаревшие грани `~faceMask & 0x3Fu`, и `Filter` пересчитывает mips `1..6`.
- В шейдерах:
  - `DynamicCombo( D_PASS, 0..2, Sys( All ) )`, `D_PASS == 2` с `[numthreads( 8, 8, 1 )]` (`drawer.Dispatch(..., size, size, 6)`);
  - `ReprojectBoxProjection`, `ReprojectSphereProjection`, `ReprojectDominantCubeFace`, `ReprojectStaleFaces` с санитизацией `isfinite / max( 0.0f )`.

---

## Тесты

- `engine/Tests/Borealis.Vulkan.Test/CubeCaptureTests.cs`:
  - `CascadedDownsampleIsShiftInvariantForSmallHdrLights`
  - `NegativeTexelsDoNotProduceNaNOrCollapseFilteredMips`
  - `PartialFaceUpdateReprojectsStaleFacesAcrossBoxAndSphereParallax` (плюс многокадровая проверка `pos0 -> pos1Mid -> pos1` без накопления параллакса и хелпер `WriteFacePatch`)
- `engine/Tests/Sandbox.Test.Integration/Engine/EnvmapCaptureDrawingTests.cs`:
  - `EnvmapProbeDefaultsAndFirstCaptureGuarantee`
  - `SpreadPartialCaptureQueuesMaskedFacesAndReprojectsStaleSlices`
  - `EnvmapProbeMultiFrameMovingReprojectionDoesNotCompoundParallax`

---

## Команды сборки, тестов и форматирования

> **Предпосылка:** для локальной сборки и запуска `SboxBuild` требуется установленный **`.NET 11 SDK`** (в `game/bin/dotnet` поставляется только рантайм `.NET 11.0.1`).

```powershell
# 1. Загрузка нативных бинарников (game/bin/win64/, включая slang.dll) и рантайма (game/bin/dotnet)
.\Setup.bat

# 2. Сборка движка и инструментов
dotnet run --project engine/Tools/SboxBuild/SboxBuild.csproj -- build --config Developer

# 3. Запуск тестов (Engine/Integration требуют FACEPUNCH_ENGINE)
$env:FACEPUNCH_ENGINE = "I:\sbox-public\game"
dotnet run --project engine/Tools/SboxBuild/SboxBuild.csproj -- test --filter "TestCategory!=LiveBackend"

# Точечный прогон затронутых тестов
dotnet run --project engine/Tools/SboxBuild/SboxBuild.csproj -- test --filter "FullyQualifiedName~CubeCaptureTests|FullyQualifiedName~EnvmapCaptureDrawingTests"

# 4. Форматирование и проверка стиля перед PR
dotnet run --project engine/Tools/SboxBuild/SboxBuild.csproj -- format
dotnet run --project engine/Tools/SboxBuild/SboxBuild.csproj -- format --verify
```
