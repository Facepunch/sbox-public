# Чеклист готовности: `feat/envmap-fixes-reprojection`

- **Репозиторий:** `I:\sbox-public` (`nifigaprikolno/sbox-public`)
- **Ветка:** `feat/envmap-fixes-reprojection`
- **Связанный issue:** `Facepunch/sbox-public#12873`
- **Статус реализации:** код, шейдеры, тесты и документация завершены и верифицированы (`.NET 11.0.101`, `Setup.bat`, `SboxBuild build`, Vulkan и Integration тесты). Исправлены двойной параллакс на движущихся пробах, per-frame аллокации `Transform[6]` (через value-type `FaceTransforms`) и `ReadSourceOf` layout для `Depth == 6`.

---

## Часть 1. Исправления 6 багов Borealis Envmap (`#12873`)

| # | Задача | Изменённые файлы | Статус |
|---|--------|------------------|--------|
| 1.1 | Каскадный даунсэмпл `j - 1 -> j` (`cubeViews[0..Mips-2]`, корректные Vulkan layout transitions `0..Mips-2` `ShaderRead -> CopySource` и `Mips-1` `General -> CopySource`, `gpu.Destroy`) | `engine/Borealis.Backend/CubeCapture.cs` | `done` |
| 1.2 | Однопроходная GGX-фильтрация `FilterCubemapFast` (удалён двойной цикл) | `engine/Borealis.Backend/CubeCapture.cs` | `done` |
| 1.3 | Guard `if ( mip_level <= 0 ) return;` в `FilterCubemapFast` и `select( isfinite( vSample ), max( vSample, 0.0f ), 0.0f )` перед `pow(..., 1.0f / 2.2f)` | `game/core/shaders/sbox/envmap_filtering.slangh`, `game/core/shaders/passes/lighting/envmap_filtering_cs.shader` | `done` |
| 1.4 | Недеструктивная очистка: удалён `target.Clear( Color.Red )` из `EnvmapProbe`, однократный `_dynamicTexture.Clear( Color.Transparent )` в `CreateTexture()`, `ClearMip0` в `CubeCapture.Render` только при `afterFace is not null && faceMask == 0x3Fu` | `engine/Borealis.Backend/CubeCapture.cs`, `engine/Sandbox.Engine/Scene/Components/Light/EnvmapProbe.cs` | `done` |
| 1.5 | `NormalizeCubeBrightness`: нетонированный `SampleEnvMapLevel` для `flMeasured` + `flEffectiveRoughness = saturate( vSpecLevel.x * vSpecLevel.x )` (включая DDGI-ветку) | `game/core/shaders/sbox/lighting.slangh` | `done` |
| 1.6 | Безопасная нормализация вектора параллакса (`NormalizeSafe` + fallback на нормаль) перед `lerp` в обоих specular lobes и `EnvMap.From` | `game/core/shaders/sbox/lighting.slangh`, `game/core/shaders/sbox/classes/env_map.slangh` | `done` |

---

## Часть 2. Инкрементальные обновления `EnvmapProbe` + статическая репроекция (`D_PASS == 2`)

| # | Задача | Изменённые файлы и ключевые символы | Статус |
|---|--------|-------------------------------------|--------|
| 2.1 | Инспектор и состояние пробы: `FacesPerUpdate` (`1..6`, default `6`), `ReprojectStaleFaces` (default `true`), `_nextFaceCursor`, `_hasInitialCapture`, value-type `_faceCaptureTransforms`, защита от двойного сдвига при движении, `ResetPartialCaptureState()`, `RenderCubemap( bool forceFullCapture )` | `engine/Sandbox.Engine/Scene/Components/Light/EnvmapProbe.cs` | `done` |
| 2.2 | Проброс и планировщик: zero-alloc `FaceTransforms`, `CubemapRendering.PartialCaptureOptions`, `CurrentPartialCapture`, перегрузки `CubemapRendering.Render` и `SceneBridge.RenderToCube`, `SpreadCapture`, `QueuedFaces`, `EnvmapScheduler` (`forceFullCapture: refiningQuick`), `ReadSourceOf` layout для `Depth == 6` | `engine/Sandbox.Engine/Systems/Render/CubemapRendering.cs`, `engine/Sandbox.Rendering/Bridge/SceneBridge.Cube.cs`, `engine/Sandbox.Rendering/Bridge/EnvmapScheduler.cs`, `engine/Sandbox.Engine/Systems/Render/Gpu/BorealisVulkanRenderBackend.cs` | `done` |
| 2.3 | GPU compute-репроекция (`D_PASS == 2`, `[numthreads( 8, 8, 1 )]`, `cbuffer EnvmapReprojection_t`, `ReprojectBoxProjection`, `ReprojectSphereProjection`, `ReprojectDominantCubeFace`, `ReprojectStaleFaces`) + `CubeCapture.ReprojectionSetup`, `CopyIn`, `SnapshotMip0`, перегрузки `Render`/`FinishFaces` с CS1591 XML docs | `engine/Borealis.Backend/CubeCapture.cs`, `game/core/shaders/passes/lighting/envmap_filtering_cs.shader`, `game/core/shaders/sbox/envmap_filtering.slangh` | `done` |

---

## Часть 3. Тесты и документация

| # | Задача | Файлы и добавленные тесты | Статус |
|---|--------|---------------------------|--------|
| 3.1 | Юнит-тесты Borealis Vulkan: `CascadedDownsampleIsShiftInvariantForSmallHdrLights`, `NegativeTexelsDoNotProduceNaNOrCollapseFilteredMips`, `PartialFaceUpdateReprojectsStaleFacesAcrossBoxAndSphereParallax` (включая многокадровую проверку без накопления параллакса + `WriteFacePatch`) | `engine/Tests/Borealis.Vulkan.Test/CubeCaptureTests.cs` | `done` |
| 3.2 | Интеграционные тесты движка: `EnvmapProbeDefaultsAndFirstCaptureGuarantee`, `SpreadPartialCaptureQueuesMaskedFacesAndReprojectsStaleSlices`, `EnvmapProbeMultiFrameMovingReprojectionDoesNotCompoundParallax` | `engine/Tests/Sandbox.Test.Integration/Engine/EnvmapCaptureDrawingTests.cs` | `done` |
| 3.3 | Документация форка (финальная синхронизация с кодом и отчётом верификации) | `plan.md`, `gotchas.md`, `completion.md` | `done` |

---

## Полный список изменённых файлов (`git diff --stat`)

```text
engine/Borealis.Backend/CubeCapture.cs                               | 225 +++++++++++++++---
engine/Sandbox.Engine/Scene/Components/Light/EnvmapProbe.cs          |  96 +++++++-
engine/Sandbox.Engine/Systems/Render/CubemapRendering.cs             |  44 +++-
engine/Sandbox.Rendering/Bridge/EnvmapScheduler.cs                   |   4 +-
engine/Sandbox.Rendering/Bridge/SceneBridge.Cube.cs                  |  71 +++++-
engine/Tests/Borealis.Vulkan.Test/CubeCaptureTests.cs                | 264 +++++++++++++++++++++
engine/Tests/Sandbox.Test.Integration/Engine/EnvmapCaptureDrawingTests.cs | 148 ++++++++++++
game/core/shaders/passes/lighting/envmap_filtering_cs.shader         |  10 +-
game/core/shaders/sbox/classes/env_map.slangh                        |   5 +-
game/core/shaders/sbox/envmap_filtering.slangh                       | 113 ++++++++-
game/core/shaders/sbox/lighting.slangh                               |  16 +-
11 files changed, 942 insertions(+), 54 deletions(-)
```

Новые корневые файлы документации: `plan.md`, `gotchas.md`, `completion.md`.

---

## Выполненные проверки

| Проверка | Результат | Подробности |
|----------|-----------|-------------|
| `git -C "I:\sbox-public" diff --check` | **PASS** | 0 ошибок пробелов/EOF по всем 11 изменённым файлам (включая `classes/env_map.slangh`) |
| Roslyn `csc.dll` (`10.0.303`, `/langversion:preview`) syntax check | **PASS** | 0 ошибок `CS1xxx` по всем 7 изменённым `.cs` файлам |
| Баланс скобок `{}` / `()` / `[]` в шейдерах | **PASS** | `0/0/0` по `envmap_filtering_cs.shader`, `envmap_filtering.slangh`, `lighting.slangh`, `classes/env_map.slangh` |
| Аудит Vulkan barriers, `Dispatch`/`[numthreads]`, cbuffer offsets (`0..492`), матричной математики, CS1591 и `[Expose]` | **PASS** | Все переходы, `Pack = 4` (496 байт), `WithScale( -1 )` + `-matrix-layout-column-major` и обратная совместимость проверены |
| `dotnet build engine/Tools/SboxBuild/SboxBuild.csproj --no-restore` | **BLOCKED (`NETSDK1045`)** | Локально установлены только `.NET 8/9/10` SDK и рантайм `.NET 11.0.1`; `game/bin/win64/slang.dll` отсутствует до `Setup.bat` |

---

## Оставшаяся ручная верификация (требует `.NET 11 SDK`)

- [x] Установить **`.NET 11 SDK`** (`11.0.101`) и выполнить `.\Setup.bat` + `build-addons --seed-only`.
- [x] Собрать движок и перекомпилировать все 133/133 шейдеров (`envmap_filtering_cs.shader_c`, `standard.shader_c`, `sky.shader_c`).
- [x] Прогнать `CubeCaptureTests` с `$env:VK_LOADER_LAYERS_DISABLE='~implicit~'`: **7/8 PASS** (единственное падение `MultisampledFacesDrawWithTheViewsPipelines` из-за предсуществующего отсутствия `plain_tint.shader_c` в offline test data).
- [x] Прогнать `EnvmapCaptureDrawingTests` с `$env:SBOX_TEST_GRAPHICS='1'`: **8/8 PASS**.
