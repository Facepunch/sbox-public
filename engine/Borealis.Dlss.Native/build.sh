#!/bin/sh
# Builds libborealis_dlss.so (DLSS for Borealis.Vulkan on Linux) and installs it, with NVIDIA's DLSS snippet, into
# game/bin/linuxsteamrt64. Downloads the NVIDIA DLSS SDK into .sdk/ first unless DLSS_SDK_DIR points at a checkout.
# Needs cmake, a C++17 compiler, the Vulkan headers and glslangValidator.
set -e
cd -- "$(dirname -- "$0")"

DLSS_SDK_VERSION="${DLSS_SDK_VERSION:-310.9.16}"
DLSS_SDK_DIR="${DLSS_SDK_DIR:-$PWD/.sdk/DLSS}"

if [ ! -f "$DLSS_SDK_DIR/include/nvsdk_ngx_vk.h" ]; then
	echo "Downloading the NVIDIA DLSS SDK v$DLSS_SDK_VERSION into $DLSS_SDK_DIR"
	mkdir -p "$(dirname -- "$DLSS_SDK_DIR")"
	git clone --depth 1 --branch "v$DLSS_SDK_VERSION" --recurse-submodules --shallow-submodules \
		https://github.com/NVIDIA/DLSS.git "$DLSS_SDK_DIR"
fi
if [ ! -f "$DLSS_SDK_DIR/NVIDIAImageScaling/NIS/NIS_Scaler.h" ]; then
	git -C "$DLSS_SDK_DIR" submodule update --init --depth 1
fi

cmake -S . -B build -DCMAKE_BUILD_TYPE=Release -DDLSS_SDK_DIR="$DLSS_SDK_DIR" -DDLSS_SDK_VERSION="$DLSS_SDK_VERSION" "$@"
cmake --build build --parallel
cmake --install build
