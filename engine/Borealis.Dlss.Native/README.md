# Borealis.Dlss

NVIDIA DLSS Super Resolution for [Borealis.Vulkan](../Borealis.Vulkan/) on Linux: `libborealis_dlss.so`, built on the
[NVIDIA DLSS SDK](https://github.com/NVIDIA/DLSS) (NGX, Vulkan), with NVIDIA Image Scaling's NVSharpen for sharpening.

[TemporalUpscaler](../Borealis.Backend/Upscalers/TemporalUpscaler.cs) loads it before the engine's own upscaler library
(`borealis_upscalers`, Windows): it exports the same C ABI, so the engine drives it the same way, plus what only it has.

## Build

```sh
engine/Borealis.Dlss.Native/build.sh
```

Needs cmake, a C++17 compiler, the Vulkan headers and `glslangValidator`. The script clones the DLSS SDK (with its
NVIDIAImageScaling submodule) into `.sdk/` unless `DLSS_SDK_DIR` points at a checkout, builds, and installs
`libborealis_dlss.so` and NVIDIA's DLSS snippet `libnvidia-ngx-dlss.so.<version>` into `game/bin/linuxsteamrt64`.
`DLSS_SDK_VERSION` picks the SDK tag (default 310.9.16). libstdc++ is linked in statically; only the
`BorealisUpscalers*`, `BorealisDlss*` and `BorealisFsr3*` symbols are exported.

At run time it needs an NVIDIA RTX GPU and a driver with NGX (`libnvidia-ngx.so`, any driver from 2022 on).

## Settings

| Convar | Menu | What |
| --- | --- | --- |
| `r_upscaling 4` | Upscaler: DLSS | Turns DLSS on. |
| `r_dlss_quality` | DLSS Quality | 0 Ultra Performance, 1 Performance, 2 Balanced, 3 Quality, 4 DLAA. The render size is NVIDIA's for the mode (`NGX_DLSS_GET_OPTIMAL_SETTINGS`). |
| `r_dlss_scale` | DLSS Quality: Custom, DLSS Render Resolution | Render resolution in percent of the display, 33-100; 0 uses `r_dlss_quality`. |
| `r_dlss_sharpness` | Sharpness | NVSharpen after DLSS, 0 (off) to 1. |
| `r_dlss_preset` | DLSS Preset | 0 DLSS's default for the mode, 10 J, 11 K, 12 L, 13 M. |

The video settings store them (`RenderSettings.DlssQuality`, `DlssRenderScale`, `DlssSharpness`, `DlssPreset`) and set the
convars at startup.

## How it works

- `BorealisUpscalersLoad` starts NGX on the engine's device (`NVSDK_NGX_VULKAN_Init_with_ProjectID`, custom engine), with
  the library's folder as NGX's search path for the snippet. `BorealisDlssInstanceExtensions` and
  `BorealisDlssDeviceExtensions` give the extensions NGX needs, which the engine asks for when it makes its device.
- A context makes its DLSS feature on its first dispatch, into the frame's command buffer: render and display size, the
  quality mode (NVIDIA's, or the closest to the ratio for a custom scale), the preset hints, and the engine's inputs:
  HDR colour, motion vectors at render resolution in pixels (previous minus current) that include the jitter, reverse-Z
  depth, auto exposure.
- Each dispatch moves the inputs from General to shader-read layout and back, and evaluates DLSS. With sharpness above 0,
  DLSS writes a display-size RGBA16F image of the context's own and NVSharpen (`shaders/nis_sharpen.comp`, linear HDR
  mode) reads it into the engine's output.
- `BorealisUpscalersCaps` says what the library has: DLSS, its options, and sharpening. FSR3 isn't here: its exports fail
  and the menu's FSR3 falls back as on any system without it.

## Debugging

- `BOREALIS_DLSS_NGX_LOG=1` (2 for verbose) passes NGX's log into the engine's console. NGX always writes its own logs to
  `$XDG_DATA_HOME/sbox/ngx` (`~/.local/share/sbox/ngx`).
- `__NGX_SHOW_INDICATOR=1` draws NVIDIA's on-screen DLSS indicator (DLSS version, preset, sizes).
- `BOREALIS_DLSS_FLIP_JITTER=1` negates the jitter DLSS is told about. The engine's sign is the right one: flipped, a still
  scene in Ultra Performance goes soft and shimmers.
- The engine shuts NGX down before it destroys the device (`TemporalUpscaler.Unload`, `BorealisUpscalersUnload`); NGX torn
  down after the device crashed the process on exit.
- `TemporalUpscalerTests.DlssUpscalesIntoItsOutput` (Borealis.Vulkan.Test) runs DLSS with NIS on an NVIDIA GPU.
- The engine logs each context it makes: `Borealis.Vulkan: DLSS 960x540 -> 1920x1080 (50.0%), mode Performance, preset -`.

## Third-party

This software contains source code provided by NVIDIA Corporation: NVIDIA Image Scaling (`NIS_Scaler.h`, `NIS_Config.h`,
MIT license, compiled in from the DLSS SDK's NVIDIAImageScaling submodule), and links the NGX SDK (`libnvsdk_ngx.a`)
under the NVIDIA RTX SDK license. Neither the SDK nor NVIDIA's DLSS snippet is in this repository: `build.sh` downloads
them from https://github.com/NVIDIA/DLSS. NVIDIA, RTX and DLSS are trademarks of NVIDIA Corporation.
