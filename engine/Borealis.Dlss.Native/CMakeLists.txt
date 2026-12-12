cmake_minimum_required( VERSION 3.20 )
project( borealis_dlss LANGUAGES CXX )
if( POLICY CMP0177 )
	cmake_policy( SET CMP0177 NEW )
endif()

# The NVIDIA DLSS SDK (https://github.com/NVIDIA/DLSS) with its NVIDIAImageScaling submodule
set( DLSS_SDK_DIR "${CMAKE_CURRENT_SOURCE_DIR}/.sdk/DLSS" CACHE PATH "NVIDIA DLSS SDK checkout" )
set( DLSS_SDK_VERSION "310.9.16" CACHE STRING "Version of the DLSS SDK, and of the libnvidia-ngx-dlss.so it ships" )

if( NOT EXISTS "${DLSS_SDK_DIR}/include/nvsdk_ngx_vk.h" )
	message( FATAL_ERROR "No DLSS SDK at ${DLSS_SDK_DIR}: run build.sh, or pass -DDLSS_SDK_DIR=<checkout>" )
endif()
if( NOT EXISTS "${DLSS_SDK_DIR}/NVIDIAImageScaling/NIS/NIS_Scaler.h" )
	message( FATAL_ERROR "The DLSS SDK at ${DLSS_SDK_DIR} has no NVIDIAImageScaling: git submodule update --init" )
endif()

set( CMAKE_CXX_STANDARD 17 )
set( CMAKE_CXX_STANDARD_REQUIRED ON )
if( NOT CMAKE_BUILD_TYPE )
	set( CMAKE_BUILD_TYPE Release )
endif()

find_package( Vulkan REQUIRED COMPONENTS glslangValidator )

# NIS's NVSharpen, compiled to SPIR-V and embedded as kNisSharpenSpv
set( NIS_SPV_HEADER "${CMAKE_CURRENT_BINARY_DIR}/nis_sharpen.spv.h" )
add_custom_command(
	OUTPUT "${NIS_SPV_HEADER}"
	COMMAND Vulkan::glslangValidator -V --target-env vulkan1.1 -S comp
		-I${DLSS_SDK_DIR}/NVIDIAImageScaling/NIS
		--vn kNisSharpenSpv -o "${NIS_SPV_HEADER}"
		"${CMAKE_CURRENT_SOURCE_DIR}/shaders/nis_sharpen.comp"
	DEPENDS shaders/nis_sharpen.comp "${DLSS_SDK_DIR}/NVIDIAImageScaling/NIS/NIS_Scaler.h"
	COMMENT "Compiling NIS NVSharpen to SPIR-V"
	VERBATIM )

add_library( borealis_dlss SHARED src/borealis_dlss.cpp "${NIS_SPV_HEADER}" )
target_include_directories( borealis_dlss PRIVATE
	"${DLSS_SDK_DIR}/include"
	"${DLSS_SDK_DIR}/NVIDIAImageScaling/NIS"
	"${CMAKE_CURRENT_BINARY_DIR}" )
target_include_directories( borealis_dlss SYSTEM PRIVATE ${Vulkan_INCLUDE_DIRS} )
target_compile_definitions( borealis_dlss PRIVATE BOREALIS_DLSS_SDK_VERSION="${DLSS_SDK_VERSION}" )
target_compile_options( borealis_dlss PRIVATE -Wall -Wextra -Wno-unused-parameter -Wno-missing-field-initializers -Wno-deprecated-declarations )

# libnvsdk_ngx.a needs libstdc++ and libdl (DLSS Programming Guide, 5.1.2). libstdc++ goes in statically, so the library
# runs wherever the engine does; only the BorealisDlss*/BorealisUpscalers* exports are visible.
target_link_libraries( borealis_dlss PRIVATE "${DLSS_SDK_DIR}/lib/Linux_x86_64/libnvsdk_ngx.a" ${CMAKE_DL_LIBS} )
target_link_options( borealis_dlss PRIVATE -static-libstdc++ -static-libgcc -Wl,--exclude-libs,ALL -Wl,--no-undefined -Wl,-z,defs
	"-Wl,--version-script=${CMAKE_CURRENT_SOURCE_DIR}/src/exports.map" )
set_property( TARGET borealis_dlss APPEND PROPERTY LINK_DEPENDS "${CMAKE_CURRENT_SOURCE_DIR}/src/exports.map" )
set_target_properties( borealis_dlss PROPERTIES
	CXX_VISIBILITY_PRESET hidden
	VISIBILITY_INLINES_HIDDEN ON
	POSITION_INDEPENDENT_CODE ON )

# Into the engine's native folder, with the DLSS snippet NGX loads from beside it
set( SBOX_NATIVE_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../game/bin/linuxsteamrt64" CACHE PATH "Where the engine's Linux native libraries are" )
install( TARGETS borealis_dlss LIBRARY DESTINATION "${SBOX_NATIVE_DIR}" )
install( FILES "${DLSS_SDK_DIR}/lib/Linux_x86_64/rel/libnvidia-ngx-dlss.so.${DLSS_SDK_VERSION}" DESTINATION "${SBOX_NATIVE_DIR}"
	PERMISSIONS OWNER_READ OWNER_WRITE OWNER_EXECUTE GROUP_READ GROUP_EXECUTE WORLD_READ WORLD_EXECUTE )
