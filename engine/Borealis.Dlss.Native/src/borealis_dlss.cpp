// Borealis.Dlss: NVIDIA DLSS Super Resolution for Borealis.Vulkan on Linux, through the NGX SDK's Vulkan API, with
// NVIDIA Image Scaling's NVSharpen after it for sharpening (DLSS's own sharpening is gone since DLSS 2.5.1).
//
// It exports the C ABI Borealis.Backend's TemporalUpscaler loads from the engine's upscaler library (the BorealisDlss*
// functions, BorealisUpscalersLoad), so the managed side drives it the same way, plus extensions that only this library
// has (BorealisUpscalersCaps tells which): DLSS render presets, NVIDIA's optimal render sizes per quality mode, arbitrary
// render scales, and NIS sharpening through DispatchInfo.Sharpness. FSR3 isn't here: its exports fail.
//
// Every Vulkan call goes through the vkGetInstanceProcAddr the engine hands over; the library links no Vulkan loader.

#define VK_NO_PROTOTYPES
#include <vulkan/vulkan.h>

#include <nvsdk_ngx_vk.h>
#include <nvsdk_ngx_helpers.h>
#include <nvsdk_ngx_helpers_vk.h>

#include <NIS_Config.h>

#include "nis_sharpen.spv.h"

#include <dlfcn.h>
#include <sys/stat.h>

#include <algorithm>
#include <cerrno>
#include <cmath>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>
#include <vector>

#ifndef BOREALIS_DLSS_SDK_VERSION
#define BOREALIS_DLSS_SDK_VERSION "unknown"
#endif

#define BOREALIS_EXPORT extern "C" __attribute__( ( visibility( "default" ) ) )

namespace
{

// What the managed side passes, laid out as Borealis.Backend's TemporalUpscaler declares them

typedef void ( *MessageFn )( int severity, const char* text );

struct DeviceInfo
{
	uint64_t Instance, PhysicalDevice, Device, GetInstanceProcAddr;
};

struct Image
{
	uint64_t Handle, View;
	int32_t Format;
	uint32_t Width, Height;
};

struct DispatchInfo
{
	uint64_t CommandBuffer;
	Image Color, Depth, MotionVectors, Output;
	float JitterX, JitterY;
	uint32_t RenderWidth, RenderHeight;
	float Sharpness, FrameTimeDeltaMs, CameraNear, CameraFovVertical;
	int32_t Reset;
};

// This library's own

struct DlssCreateInfo
{
	uint32_t StructSize;
	int32_t Quality;  // NVSDK_NGX_PerfQuality_Value, or -1 to choose from the render to display ratio
	int32_t Preset;   // NVSDK_NGX_DLSS_Hint_Render_Preset, 0 for DLSS's default per quality mode
	int32_t Flags;    // NVSDK_NGX_DLSS_Feature_Flags, 0 for the engine's (HDR, low-res jittered motion, reverse Z, auto exposure)
	uint32_t RenderWidth, RenderHeight, DisplayWidth, DisplayHeight;
};

struct DlssOptimal
{
	uint32_t RenderWidth, RenderHeight, MinWidth, MinHeight, MaxWidth, MaxHeight;
};

enum Caps : int
{
	CapFsr3 = 1 << 0,
	CapDlss = 1 << 1,
	CapDlssEx = 1 << 2,  // BorealisDlssCreateEx, BorealisDlssOptimalSettings: presets, quality modes, any render scale
	CapNis = 1 << 3,     // DispatchInfo.Sharpness runs NVIDIA Image Scaling's NVSharpen after DLSS
};

// GUID-like, as NGX asks of a custom engine (DLSS Programming Guide, 5.2.1)
constexpr const char* ProjectId = "5f0c3a1e-7b2d-4c9e-a8f1-3d6b2e9c4a70";
constexpr const char* EngineVersion = "26.12";

constexpr int DefaultFlags = NVSDK_NGX_DLSS_Feature_Flags_IsHDR | NVSDK_NGX_DLSS_Feature_Flags_MVLowRes |
							 NVSDK_NGX_DLSS_Feature_Flags_MVJittered | NVSDK_NGX_DLSS_Feature_Flags_DepthInverted |
							 NVSDK_NGX_DLSS_Feature_Flags_AutoExposure;

// Descriptor sets per context for NIS, rewritten each dispatch: more than the dispatches a context can have in flight (three
// frames, and a view rendered more than once in one)
constexpr uint32_t NisRing = 8;
constexpr uint32_t NisBlockWidth = 32, NisBlockHeight = 32;

struct Vk
{
	PFN_vkGetInstanceProcAddr GetInstanceProcAddr;
	PFN_vkGetDeviceProcAddr GetDeviceProcAddr;
	PFN_vkGetPhysicalDeviceMemoryProperties GetPhysicalDeviceMemoryProperties;
	PFN_vkCmdPipelineBarrier CmdPipelineBarrier;
	PFN_vkCmdBindPipeline CmdBindPipeline;
	PFN_vkCmdBindDescriptorSets CmdBindDescriptorSets;
	PFN_vkCmdPushConstants CmdPushConstants;
	PFN_vkCmdDispatch CmdDispatch;
	PFN_vkCreateImage CreateImage;
	PFN_vkDestroyImage DestroyImage;
	PFN_vkGetImageMemoryRequirements GetImageMemoryRequirements;
	PFN_vkAllocateMemory AllocateMemory;
	PFN_vkFreeMemory FreeMemory;
	PFN_vkBindImageMemory BindImageMemory;
	PFN_vkCreateImageView CreateImageView;
	PFN_vkDestroyImageView DestroyImageView;
	PFN_vkCreateSampler CreateSampler;
	PFN_vkDestroySampler DestroySampler;
	PFN_vkCreateShaderModule CreateShaderModule;
	PFN_vkDestroyShaderModule DestroyShaderModule;
	PFN_vkCreateDescriptorSetLayout CreateDescriptorSetLayout;
	PFN_vkDestroyDescriptorSetLayout DestroyDescriptorSetLayout;
	PFN_vkCreatePipelineLayout CreatePipelineLayout;
	PFN_vkDestroyPipelineLayout DestroyPipelineLayout;
	PFN_vkCreateComputePipelines CreateComputePipelines;
	PFN_vkDestroyPipeline DestroyPipeline;
	PFN_vkCreateDescriptorPool CreateDescriptorPool;
	PFN_vkDestroyDescriptorPool DestroyDescriptorPool;
	PFN_vkAllocateDescriptorSets AllocateDescriptorSets;
	PFN_vkUpdateDescriptorSets UpdateDescriptorSets;
};

struct Context
{
	NVSDK_NGX_Handle* Feature = nullptr;
	NVSDK_NGX_Parameter* Parameters = nullptr;
	int Quality = -1, Preset = 0, Flags = DefaultFlags;
	uint32_t RenderWidth = 0, RenderHeight = 0, DisplayWidth = 0, DisplayHeight = 0;
	bool Failed = false;

	// NIS: DLSS writes here when sharpening, NVSharpen reads it into the output
	VkImage Intermediate = VK_NULL_HANDLE;
	VkDeviceMemory IntermediateMemory = VK_NULL_HANDLE;
	VkImageView IntermediateView = VK_NULL_HANDLE;
	uint32_t IntermediateWidth = 0, IntermediateHeight = 0;
	VkDescriptorPool Pool = VK_NULL_HANDLE;
	VkDescriptorSet Sets[NisRing] = {};
	uint32_t NextSet = 0;
	bool NisFailed = false;
};

// All under Lock: NGX isn't thread safe (5.2.4), and contexts are made, dispatched and destroyed from different threads
std::mutex Lock;
MessageFn Message = nullptr;
Vk vk = {};
VkInstance Instance = VK_NULL_HANDLE;
VkPhysicalDevice PhysicalDevice = VK_NULL_HANDLE;
VkDevice Device = VK_NULL_HANDLE;
bool NgxReady = false;
NVSDK_NGX_Parameter* Capabilities = nullptr;
int Live = 0;

// Every context not yet destroyed: unloading releases what they hold on the device, ahead of the device going
std::vector<Context*> Contexts;

VkSampler NisSampler = VK_NULL_HANDLE;
VkDescriptorSetLayout NisSetLayout = VK_NULL_HANDLE;
VkPipelineLayout NisPipelineLayout = VK_NULL_HANDLE;
VkPipeline NisPipeline = VK_NULL_HANDLE;
bool NisTried = false;

void Say( int severity, const char* format, ... ) __attribute__( ( format( printf, 2, 3 ) ) );
void Say( int severity, const char* format, ... )
{
	char text[1024];
	va_list args;
	va_start( args, format );
	vsnprintf( text, sizeof( text ), format, args );
	va_end( args );

	if ( Message ) Message( severity, text );
	else fprintf( stderr, "Borealis.Dlss: %s\n", text );
}

const char* ResultName( NVSDK_NGX_Result result )
{
	switch ( result )
	{
		case NVSDK_NGX_Result_Success: return "success";
		case NVSDK_NGX_Result_FAIL_FeatureNotSupported: return "feature not supported";
		case NVSDK_NGX_Result_FAIL_PlatformError: return "platform error";
		case NVSDK_NGX_Result_FAIL_FeatureAlreadyExists: return "feature already exists";
		case NVSDK_NGX_Result_FAIL_FeatureNotFound: return "feature not found";
		case NVSDK_NGX_Result_FAIL_InvalidParameter: return "invalid parameter";
		case NVSDK_NGX_Result_FAIL_ScratchBufferTooSmall: return "scratch buffer too small";
		case NVSDK_NGX_Result_FAIL_NotInitialized: return "not initialized";
		case NVSDK_NGX_Result_FAIL_UnsupportedInputFormat: return "unsupported input format";
		case NVSDK_NGX_Result_FAIL_RWFlagMissing: return "storage usage missing on the output";
		case NVSDK_NGX_Result_FAIL_MissingInput: return "missing input";
		case NVSDK_NGX_Result_FAIL_UnableToInitializeFeature: return "unable to initialize feature";
		case NVSDK_NGX_Result_FAIL_OutOfDate: return "out of date (update the NVIDIA driver)";
		case NVSDK_NGX_Result_FAIL_OutOfGPUMemory: return "out of GPU memory";
		case NVSDK_NGX_Result_FAIL_UnsupportedFormat: return "unsupported format";
		case NVSDK_NGX_Result_FAIL_UnableToWriteToAppDataPath: return "unable to write to the app data path";
		case NVSDK_NGX_Result_FAIL_UnsupportedParameter: return "unsupported parameter";
		case NVSDK_NGX_Result_FAIL_Denied: return "denied";
		case NVSDK_NGX_Result_FAIL_NotImplemented: return "not implemented";
		default: return "failed";
	}
}

// UTF-8 (paths on Linux) to the wchar_t (UTF-32) NGX takes, whatever the process's locale: mbstowcs would fail on a
// non-ASCII path (a home folder in Cyrillic) under the C locale. Malformed bytes become U+FFFD.
std::wstring Widen( const std::string& text )
{
	std::wstring wide;
	wide.reserve( text.size() );
	for ( size_t i = 0; i < text.size(); )
	{
		auto c = static_cast<unsigned char>( text[i] );
		int extra = c < 0x80 ? 0 : ( c >> 5 ) == 0x6 ? 1 : ( c >> 4 ) == 0xE ? 2 : ( c >> 3 ) == 0x1E ? 3 : -1;
		uint32_t code = extra == 0 ? c : extra == 1 ? c & 0x1F : extra == 2 ? c & 0x0F : c & 0x07;
		bool valid = extra >= 0 && i + extra < text.size() + ( extra == 0 ? 1 : 0 );
		for ( int k = 1; valid && k <= extra; k++ )
		{
			auto next = static_cast<unsigned char>( text[i + k] );
			if ( ( next & 0xC0 ) != 0x80 ) valid = false;
			else code = ( code << 6 ) | ( next & 0x3F );
		}

		wide.push_back( valid ? static_cast<wchar_t>( code ) : L'\uFFFD' );
		i += valid ? extra + 1 : 1;
	}
	return wide;
}

void MakeDirectories( const std::string& path )
{
	for ( size_t i = 1; i <= path.size(); i++ )
	{
		if ( i == path.size() || path[i] == '/' ) mkdir( path.substr( 0, i ).c_str(), 0755 );
	}
}

// The folder this library is in: the DLSS snippet (libnvidia-ngx-dlss.so.*) ships beside it
std::string LibraryFolder()
{
	Dl_info info = {};
	if ( !dladdr( reinterpret_cast<void*>( &LibraryFolder ), &info ) || !info.dli_fname ) return ".";
	std::string path = info.dli_fname;
	auto slash = path.find_last_of( '/' );
	return slash == std::string::npos ? "." : path.substr( 0, slash );
}

// Where NGX keeps its logs and over-the-air snippets: $XDG_DATA_HOME/sbox/ngx. Made when NGX starts, not when the engine
// only asks for extensions (which it does on every GPU)
std::string DataFolder()
{
	std::string base;
	if ( auto xdg = getenv( "XDG_DATA_HOME" ); xdg && *xdg ) base = xdg;
	else if ( auto home = getenv( "HOME" ); home && *home ) base = std::string( home ) + "/.local/share";
	else base = "/tmp";

	return base + "/sbox/ngx";
}

void NVSDK_CONV OnNgxLog( const char* message, NVSDK_NGX_Logging_Level, NVSDK_NGX_Feature )
{
	if ( !message ) return;
	std::string line = message;
	while ( !line.empty() && ( line.back() == '\n' || line.back() == '\r' ) ) line.pop_back();
	if ( !line.empty() ) Say( 0, "NGX: %s", line.c_str() );
}

// NGX keeps pointers into these, so they live as long as the library
std::wstring SearchPath, AppDataPath;
wchar_t* SearchPaths[1];
NVSDK_NGX_FeatureCommonInfo CommonInfo;

// BOREALIS_DLSS_NGX_LOG=1 (or 2, verbose) passes NGX's own log into the engine's; it always writes its files to DataFolder
NVSDK_NGX_Logging_Level NgxLogLevel()
{
	auto value = getenv( "BOREALIS_DLSS_NGX_LOG" );
	if ( !value || !*value ) return NVSDK_NGX_LOGGING_LEVEL_OFF;
	return atoi( value ) >= 2 ? NVSDK_NGX_LOGGING_LEVEL_VERBOSE : NVSDK_NGX_LOGGING_LEVEL_ON;
}

const NVSDK_NGX_FeatureCommonInfo* FeatureInfo()
{
	if ( SearchPath.empty() )
	{
		SearchPath = Widen( LibraryFolder() );
		SearchPaths[0] = SearchPath.data();
		AppDataPath = Widen( DataFolder() );
	}

	CommonInfo = {};
	CommonInfo.PathListInfo.Path = SearchPaths;
	CommonInfo.PathListInfo.Length = 1;
	auto level = NgxLogLevel();
	if ( level != NVSDK_NGX_LOGGING_LEVEL_OFF )
	{
		CommonInfo.LoggingInfo.LoggingCallback = OnNgxLog;
		CommonInfo.LoggingInfo.MinimumLoggingLevel = level;
	}
	return &CommonInfo;
}

NVSDK_NGX_FeatureDiscoveryInfo Discovery()
{
	auto common = FeatureInfo();
	NVSDK_NGX_FeatureDiscoveryInfo info = {};
	info.SDKVersion = NVSDK_NGX_Version_API;
	info.FeatureID = NVSDK_NGX_Feature_SuperSampling;
	info.Identifier.IdentifierType = NVSDK_NGX_Application_Identifier_Type_Project_Id;
	info.Identifier.v.ProjectDesc.ProjectId = ProjectId;
	info.Identifier.v.ProjectDesc.EngineType = NVSDK_NGX_ENGINE_TYPE_CUSTOM;
	info.Identifier.v.ProjectDesc.EngineVersion = EngineVersion;
	info.ApplicationDataPath = AppDataPath.c_str();
	info.FeatureInfo = common;
	return info;
}

// Names one per line, NUL-terminated; the size that needs, NUL included (what TemporalUpscaler.Names expects)
int WriteNames( const std::vector<std::string>& names, char* out, int capacity )
{
	std::string joined;
	for ( auto& name : names )
	{
		joined += name;
		joined += '\n';
	}

	auto needed = static_cast<int>( joined.size() ) + 1;
	if ( out && capacity > 0 )
	{
		auto count = std::min( capacity - 1, static_cast<int>( joined.size() ) );
		memcpy( out, joined.data(), count );
		out[count] = '\0';
	}
	return needed;
}

int WriteText( const std::string& text, char* out, int capacity )
{
	auto needed = static_cast<int>( text.size() ) + 1;
	if ( out && capacity > 0 )
	{
		auto count = std::min( capacity - 1, static_cast<int>( text.size() ) );
		memcpy( out, text.data(), count );
		out[count] = '\0';
	}
	return needed;
}

bool LoadDeviceFunctions()
{
	auto instanceFn = [&]( const char* name ) { return vk.GetInstanceProcAddr( Instance, name ); };
	auto deviceFn = [&]( const char* name ) { return vk.GetDeviceProcAddr( Device, name ); };

	vk.GetDeviceProcAddr = reinterpret_cast<PFN_vkGetDeviceProcAddr>( instanceFn( "vkGetDeviceProcAddr" ) );
	if ( !vk.GetDeviceProcAddr ) return false;
	vk.GetPhysicalDeviceMemoryProperties = reinterpret_cast<PFN_vkGetPhysicalDeviceMemoryProperties>( instanceFn( "vkGetPhysicalDeviceMemoryProperties" ) );

#define LOAD( name ) vk.name = reinterpret_cast<PFN_vk##name>( deviceFn( "vk" #name ) )
	LOAD( CmdPipelineBarrier );
	LOAD( CmdBindPipeline );
	LOAD( CmdBindDescriptorSets );
	LOAD( CmdPushConstants );
	LOAD( CmdDispatch );
	LOAD( CreateImage );
	LOAD( DestroyImage );
	LOAD( GetImageMemoryRequirements );
	LOAD( AllocateMemory );
	LOAD( FreeMemory );
	LOAD( BindImageMemory );
	LOAD( CreateImageView );
	LOAD( DestroyImageView );
	LOAD( CreateSampler );
	LOAD( DestroySampler );
	LOAD( CreateShaderModule );
	LOAD( DestroyShaderModule );
	LOAD( CreateDescriptorSetLayout );
	LOAD( DestroyDescriptorSetLayout );
	LOAD( CreatePipelineLayout );
	LOAD( DestroyPipelineLayout );
	LOAD( CreateComputePipelines );
	LOAD( DestroyPipeline );
	LOAD( CreateDescriptorPool );
	LOAD( DestroyDescriptorPool );
	LOAD( AllocateDescriptorSets );
	LOAD( UpdateDescriptorSets );
#undef LOAD

	return vk.GetPhysicalDeviceMemoryProperties && vk.CmdPipelineBarrier && vk.CmdDispatch && vk.CreateImage && vk.UpdateDescriptorSets;
}

void DestroyNisPipeline()
{
	if ( !Device ) return;
	if ( NisPipeline ) vk.DestroyPipeline( Device, NisPipeline, nullptr );
	if ( NisPipelineLayout ) vk.DestroyPipelineLayout( Device, NisPipelineLayout, nullptr );
	if ( NisSetLayout ) vk.DestroyDescriptorSetLayout( Device, NisSetLayout, nullptr );
	if ( NisSampler ) vk.DestroySampler( Device, NisSampler, nullptr );
	NisPipeline = VK_NULL_HANDLE;
	NisPipelineLayout = VK_NULL_HANDLE;
	NisSetLayout = VK_NULL_HANDLE;
	NisSampler = VK_NULL_HANDLE;
	NisTried = false;
}

void ShutdownLocked()
{
	DestroyNisPipeline();
	if ( Capabilities )
	{
		NVSDK_NGX_VULKAN_DestroyParameters( Capabilities );
		Capabilities = nullptr;
	}

	if ( NgxReady )
	{
		NVSDK_NGX_VULKAN_Shutdown1( Device );
		NgxReady = false;
	}

	Device = VK_NULL_HANDLE;
	PhysicalDevice = VK_NULL_HANDLE;
	Instance = VK_NULL_HANDLE;
}

// The pipeline NVSharpen runs with, made the first time a context sharpens
bool EnsureNisPipeline()
{
	if ( NisPipeline ) return true;
	if ( NisTried ) return false;
	NisTried = true;

	VkSamplerCreateInfo samplerInfo = { VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO };
	samplerInfo.magFilter = VK_FILTER_LINEAR;
	samplerInfo.minFilter = VK_FILTER_LINEAR;
	samplerInfo.mipmapMode = VK_SAMPLER_MIPMAP_MODE_NEAREST;
	samplerInfo.addressModeU = samplerInfo.addressModeV = samplerInfo.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
	samplerInfo.maxLod = 0.0f;
	if ( vk.CreateSampler( Device, &samplerInfo, nullptr, &NisSampler ) != VK_SUCCESS ) return false;

	VkDescriptorSetLayoutBinding bindings[3] = {};
	bindings[0] = { 1, VK_DESCRIPTOR_TYPE_SAMPLER, 1, VK_SHADER_STAGE_COMPUTE_BIT, &NisSampler };
	bindings[1] = { 2, VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr };
	bindings[2] = { 3, VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr };
	VkDescriptorSetLayoutCreateInfo setInfo = { VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO };
	setInfo.bindingCount = 3;
	setInfo.pBindings = bindings;
	if ( vk.CreateDescriptorSetLayout( Device, &setInfo, nullptr, &NisSetLayout ) != VK_SUCCESS ) return false;

	VkPushConstantRange range = { VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof( NISConfig ) };
	VkPipelineLayoutCreateInfo layoutInfo = { VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO };
	layoutInfo.setLayoutCount = 1;
	layoutInfo.pSetLayouts = &NisSetLayout;
	layoutInfo.pushConstantRangeCount = 1;
	layoutInfo.pPushConstantRanges = &range;
	if ( vk.CreatePipelineLayout( Device, &layoutInfo, nullptr, &NisPipelineLayout ) != VK_SUCCESS ) return false;

	VkShaderModuleCreateInfo moduleInfo = { VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO };
	moduleInfo.codeSize = sizeof( kNisSharpenSpv );
	moduleInfo.pCode = kNisSharpenSpv;
	VkShaderModule module = VK_NULL_HANDLE;
	if ( vk.CreateShaderModule( Device, &moduleInfo, nullptr, &module ) != VK_SUCCESS ) return false;

	VkComputePipelineCreateInfo pipelineInfo = { VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO };
	pipelineInfo.stage = { VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO };
	pipelineInfo.stage.stage = VK_SHADER_STAGE_COMPUTE_BIT;
	pipelineInfo.stage.module = module;
	pipelineInfo.stage.pName = "main";
	pipelineInfo.layout = NisPipelineLayout;
	auto made = vk.CreateComputePipelines( Device, VK_NULL_HANDLE, 1, &pipelineInfo, nullptr, &NisPipeline );
	vk.DestroyShaderModule( Device, module, nullptr );
	return made == VK_SUCCESS;
}

void DestroyIntermediate( Context& context )
{
	if ( context.IntermediateView ) vk.DestroyImageView( Device, context.IntermediateView, nullptr );
	if ( context.Intermediate ) vk.DestroyImage( Device, context.Intermediate, nullptr );
	if ( context.IntermediateMemory ) vk.FreeMemory( Device, context.IntermediateMemory, nullptr );
	context.IntermediateView = VK_NULL_HANDLE;
	context.Intermediate = VK_NULL_HANDLE;
	context.IntermediateMemory = VK_NULL_HANDLE;
	context.IntermediateWidth = context.IntermediateHeight = 0;
}

// The display-size image DLSS writes when NIS sharpens after it, and the context's descriptor sets
bool EnsureNisResources( Context& context, uint32_t width, uint32_t height )
{
	if ( !EnsureNisPipeline() ) return false;

	if ( !context.Pool )
	{
		VkDescriptorPoolSize sizes[3] = {
			{ VK_DESCRIPTOR_TYPE_SAMPLER, NisRing },
			{ VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, NisRing },
			{ VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, NisRing },
		};
		VkDescriptorPoolCreateInfo poolInfo = { VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO };
		poolInfo.maxSets = NisRing;
		poolInfo.poolSizeCount = 3;
		poolInfo.pPoolSizes = sizes;
		if ( vk.CreateDescriptorPool( Device, &poolInfo, nullptr, &context.Pool ) != VK_SUCCESS ) return false;

		VkDescriptorSetLayout layouts[NisRing];
		std::fill( layouts, layouts + NisRing, NisSetLayout );
		VkDescriptorSetAllocateInfo allocateInfo = { VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO };
		allocateInfo.descriptorPool = context.Pool;
		allocateInfo.descriptorSetCount = NisRing;
		allocateInfo.pSetLayouts = layouts;
		if ( vk.AllocateDescriptorSets( Device, &allocateInfo, context.Sets ) != VK_SUCCESS ) return false;
	}

	if ( context.Intermediate && context.IntermediateWidth == width && context.IntermediateHeight == height ) return true;
	DestroyIntermediate( context );

	VkImageCreateInfo imageInfo = { VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO };
	imageInfo.imageType = VK_IMAGE_TYPE_2D;
	imageInfo.format = VK_FORMAT_R16G16B16A16_SFLOAT;
	imageInfo.extent = { width, height, 1 };
	imageInfo.mipLevels = 1;
	imageInfo.arrayLayers = 1;
	imageInfo.samples = VK_SAMPLE_COUNT_1_BIT;
	imageInfo.tiling = VK_IMAGE_TILING_OPTIMAL;
	imageInfo.usage = VK_IMAGE_USAGE_STORAGE_BIT | VK_IMAGE_USAGE_SAMPLED_BIT;
	imageInfo.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
	imageInfo.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
	if ( vk.CreateImage( Device, &imageInfo, nullptr, &context.Intermediate ) != VK_SUCCESS ) return false;

	VkMemoryRequirements requirements;
	vk.GetImageMemoryRequirements( Device, context.Intermediate, &requirements );
	VkPhysicalDeviceMemoryProperties memory;
	vk.GetPhysicalDeviceMemoryProperties( PhysicalDevice, &memory );
	uint32_t type = UINT32_MAX;
	for ( uint32_t i = 0; i < memory.memoryTypeCount && type == UINT32_MAX; i++ )
	{
		if ( ( requirements.memoryTypeBits & ( 1u << i ) ) && ( memory.memoryTypes[i].propertyFlags & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT ) ) type = i;
	}
	if ( type == UINT32_MAX )
	{
		DestroyIntermediate( context );
		return false;
	}

	VkMemoryAllocateInfo allocateInfo = { VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO };
	allocateInfo.allocationSize = requirements.size;
	allocateInfo.memoryTypeIndex = type;
	if ( vk.AllocateMemory( Device, &allocateInfo, nullptr, &context.IntermediateMemory ) != VK_SUCCESS ||
		 vk.BindImageMemory( Device, context.Intermediate, context.IntermediateMemory, 0 ) != VK_SUCCESS )
	{
		DestroyIntermediate( context );
		return false;
	}

	VkImageViewCreateInfo viewInfo = { VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO };
	viewInfo.image = context.Intermediate;
	viewInfo.viewType = VK_IMAGE_VIEW_TYPE_2D;
	viewInfo.format = imageInfo.format;
	viewInfo.subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 };
	if ( vk.CreateImageView( Device, &viewInfo, nullptr, &context.IntermediateView ) != VK_SUCCESS )
	{
		DestroyIntermediate( context );
		return false;
	}

	context.IntermediateWidth = width;
	context.IntermediateHeight = height;
	return true;
}

// What a context holds in NGX and on the device; it dispatches nothing after
void ReleaseContext( Context& context )
{
	if ( context.Feature ) NVSDK_NGX_VULKAN_ReleaseFeature( context.Feature );
	if ( context.Parameters ) NVSDK_NGX_VULKAN_DestroyParameters( context.Parameters );
	context.Feature = nullptr;
	context.Parameters = nullptr;
	if ( Device )
	{
		DestroyIntermediate( context );
		if ( context.Pool ) vk.DestroyDescriptorPool( Device, context.Pool, nullptr );
	}
	context.Pool = VK_NULL_HANDLE;
	context.Failed = true;
}

void DestroyContext( Context* context )
{
	ReleaseContext( *context );
	Contexts.erase( std::remove( Contexts.begin(), Contexts.end(), context ), Contexts.end() );
	delete context;
}

bool IsDepthFormat( int32_t format )
{
	switch ( format )
	{
		case VK_FORMAT_D16_UNORM:
		case VK_FORMAT_X8_D24_UNORM_PACK32:
		case VK_FORMAT_D32_SFLOAT:
		case VK_FORMAT_D16_UNORM_S8_UINT:
		case VK_FORMAT_D24_UNORM_S8_UINT:
		case VK_FORMAT_D32_SFLOAT_S8_UINT: return true;
		default: return false;
	}
}

bool HasStencil( int32_t format )
{
	return format == VK_FORMAT_D16_UNORM_S8_UINT || format == VK_FORMAT_D24_UNORM_S8_UINT || format == VK_FORMAT_D32_SFLOAT_S8_UINT;
}

// What DLSS reads: depth alone for a depth format
VkImageAspectFlags AspectOf( const Image& image )
{
	return IsDepthFormat( image.Format ) ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT;
}

// What a layout change covers: both aspects of a depth-stencil image
VkImageAspectFlags BarrierAspectOf( const Image& image )
{
	return HasStencil( image.Format ) ? VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT : AspectOf( image );
}

NVSDK_NGX_Resource_VK ResourceOf( const Image& image, bool readWrite )
{
	VkImageSubresourceRange range = { AspectOf( image ), 0, 1, 0, 1 };
	return NVSDK_NGX_Create_ImageView_Resource_VK( reinterpret_cast<VkImageView>( image.View ), reinterpret_cast<VkImage>( image.Handle ), range,
		static_cast<VkFormat>( image.Format ), image.Width, image.Height, readWrite );
}

VkImageMemoryBarrier Barrier( VkImage image, VkImageAspectFlags aspect, VkImageLayout from, VkImageLayout to, VkAccessFlags src, VkAccessFlags dst )
{
	VkImageMemoryBarrier barrier = { VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER };
	barrier.srcAccessMask = src;
	barrier.dstAccessMask = dst;
	barrier.oldLayout = from;
	barrier.newLayout = to;
	barrier.srcQueueFamilyIndex = barrier.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
	barrier.image = image;
	barrier.subresourceRange = { aspect, 0, VK_REMAINING_MIP_LEVELS, 0, VK_REMAINING_ARRAY_LAYERS };
	return barrier;
}

// The engine's inputs come in General; DLSS reads them as sampled images (DLSS Programming Guide, 3.4), and they go back
void TransitionInputs( VkCommandBuffer commands, const DispatchInfo& info, bool toRead )
{
	const Image* inputs[3] = { &info.Color, &info.Depth, &info.MotionVectors };
	VkImageMemoryBarrier barriers[3];
	for ( int i = 0; i < 3; i++ )
	{
		auto image = reinterpret_cast<VkImage>( inputs[i]->Handle );
		auto aspect = BarrierAspectOf( *inputs[i] );
		barriers[i] = toRead
			? Barrier( image, aspect, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_ACCESS_MEMORY_WRITE_BIT, VK_ACCESS_MEMORY_READ_BIT )
			: Barrier( image, aspect, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_LAYOUT_GENERAL, VK_ACCESS_MEMORY_READ_BIT, VK_ACCESS_MEMORY_READ_BIT | VK_ACCESS_MEMORY_WRITE_BIT );
	}

	// Broad on NGX's side: its work isn't guaranteed to count as the compute stage
	auto src = VK_PIPELINE_STAGE_ALL_COMMANDS_BIT;
	auto dst = VK_PIPELINE_STAGE_ALL_COMMANDS_BIT;
	vk.CmdPipelineBarrier( commands, src, dst, 0, 0, nullptr, 0, nullptr, 3, barriers );
}

// BOREALIS_DLSS_FLIP_JITTER=1 negates the jitter DLSS is told about, to check the engine's convention: the wrong sign
// leaves still images soft and shimmering
float JitterSign()
{
	static const float sign = [] {
		auto value = getenv( "BOREALIS_DLSS_FLIP_JITTER" );
		return value && *value && *value != '0' ? -1.0f : 1.0f;
	}();
	return sign;
}

// NVIDIA's quality mode for a render scale, for a context made at an arbitrary one: it picks the default preset
int QualityForRatio( float ratio )
{
	if ( ratio >= 0.99f ) return NVSDK_NGX_PerfQuality_Value_DLAA;
	if ( ratio >= 0.62f ) return NVSDK_NGX_PerfQuality_Value_MaxQuality;
	if ( ratio >= 0.54f ) return NVSDK_NGX_PerfQuality_Value_Balanced;
	if ( ratio >= 0.42f ) return NVSDK_NGX_PerfQuality_Value_MaxPerf;
	return NVSDK_NGX_PerfQuality_Value_UltraPerformance;
}

const char* QualityName( int quality )
{
	switch ( quality )
	{
		case NVSDK_NGX_PerfQuality_Value_MaxPerf: return "Performance";
		case NVSDK_NGX_PerfQuality_Value_Balanced: return "Balanced";
		case NVSDK_NGX_PerfQuality_Value_MaxQuality: return "Quality";
		case NVSDK_NGX_PerfQuality_Value_UltraPerformance: return "Ultra Performance";
		case NVSDK_NGX_PerfQuality_Value_UltraQuality: return "Ultra Quality";
		case NVSDK_NGX_PerfQuality_Value_DLAA: return "DLAA";
		default: return "?";
	}
}

char PresetLetter( int preset )
{
	return preset <= 0 ? '-' : static_cast<char>( 'A' + preset - 1 );
}

// Made on the first dispatch, which gives the command buffer NGX records its setup into
bool CreateFeature( Context& context, VkCommandBuffer commands, const DispatchInfo& info )
{
	auto renderWidth = context.RenderWidth ? context.RenderWidth : info.RenderWidth;
	auto renderHeight = context.RenderHeight ? context.RenderHeight : info.RenderHeight;
	auto displayWidth = context.DisplayWidth ? context.DisplayWidth : info.Output.Width;
	auto displayHeight = context.DisplayHeight ? context.DisplayHeight : info.Output.Height;
	if ( !renderWidth || !renderHeight || !displayWidth || !displayHeight ) return false;

	auto quality = context.Quality >= 0 ? context.Quality : QualityForRatio( static_cast<float>( renderWidth ) / displayWidth );

	if ( !context.Parameters && NVSDK_NGX_FAILED( NVSDK_NGX_VULKAN_AllocateParameters( &context.Parameters ) ) ) return false;

	auto parameters = context.Parameters;
	const char* presetHints[] = {
		NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_DLAA,
		NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_Quality,
		NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_Balanced,
		NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_Performance,
		NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_UltraPerformance,
		NVSDK_NGX_Parameter_DLSS_Hint_Render_Preset_UltraQuality,
	};
	for ( auto hint : presetHints ) NVSDK_NGX_Parameter_SetUI( parameters, hint, static_cast<unsigned int>( std::max( 0, context.Preset ) ) );

	NVSDK_NGX_DLSS_Create_Params create = {};
	create.Feature.InWidth = renderWidth;
	create.Feature.InHeight = renderHeight;
	create.Feature.InTargetWidth = displayWidth;
	create.Feature.InTargetHeight = displayHeight;
	create.Feature.InPerfQualityValue = static_cast<NVSDK_NGX_PerfQuality_Value>( quality );
	create.InFeatureCreateFlags = context.Flags;
	create.InEnableOutputSubrects = false;

	auto result = NGX_VULKAN_CREATE_DLSS_EXT1( Device, commands, 1, 1, &context.Feature, parameters, &create );
	if ( NVSDK_NGX_FAILED( result ) )
	{
		Say( 2, "DLSS couldn't be made for %ux%u -> %ux%u (%s): %s (0x%08x)", renderWidth, renderHeight, displayWidth, displayHeight,
			QualityName( quality ), ResultName( result ), static_cast<unsigned>( result ) );
		context.Feature = nullptr;
		return false;
	}

	context.RenderWidth = renderWidth;
	context.RenderHeight = renderHeight;
	context.DisplayWidth = displayWidth;
	context.DisplayHeight = displayHeight;
	context.Quality = quality;
	Say( 0, "DLSS %ux%u -> %ux%u (%.1f%%), mode %s, preset %c", renderWidth, renderHeight, displayWidth, displayHeight,
		100.0f * renderWidth / displayWidth, QualityName( quality ), PresetLetter( context.Preset ) );
	return true;
}

void Sharpen( Context& context, VkCommandBuffer commands, const DispatchInfo& info, float sharpness )
{
	auto width = info.Output.Width, height = info.Output.Height;

	// DLSS's writes (whatever stage NGX's work counts as) before NVSharpen samples them
	auto toRead = Barrier( context.Intermediate, VK_IMAGE_ASPECT_COLOR_BIT, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
		VK_ACCESS_MEMORY_WRITE_BIT, VK_ACCESS_SHADER_READ_BIT );
	vk.CmdPipelineBarrier( commands, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, 0, 0, nullptr, 0, nullptr, 1, &toRead );

	NISConfig config = {};
	NVSharpenUpdateConfig( config, std::clamp( sharpness, 0.0f, 1.0f ), 0, 0, width, height, width, height, 0, 0, NISHDRMode::Linear );

	auto set = context.Sets[context.NextSet];
	context.NextSet = ( context.NextSet + 1 ) % NisRing;

	VkDescriptorImageInfo input = { VK_NULL_HANDLE, context.IntermediateView, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL };
	VkDescriptorImageInfo output = { VK_NULL_HANDLE, reinterpret_cast<VkImageView>( info.Output.View ), VK_IMAGE_LAYOUT_GENERAL };
	VkWriteDescriptorSet writes[2] = { { VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET }, { VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET } };
	writes[0].dstSet = set;
	writes[0].dstBinding = 2;
	writes[0].descriptorCount = 1;
	writes[0].descriptorType = VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE;
	writes[0].pImageInfo = &input;
	writes[1].dstSet = set;
	writes[1].dstBinding = 3;
	writes[1].descriptorCount = 1;
	writes[1].descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_IMAGE;
	writes[1].pImageInfo = &output;
	vk.UpdateDescriptorSets( Device, 2, writes, 0, nullptr );

	vk.CmdBindPipeline( commands, VK_PIPELINE_BIND_POINT_COMPUTE, NisPipeline );
	vk.CmdBindDescriptorSets( commands, VK_PIPELINE_BIND_POINT_COMPUTE, NisPipelineLayout, 0, 1, &set, 0, nullptr );
	vk.CmdPushConstants( commands, NisPipelineLayout, VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof( config ), &config );
	vk.CmdDispatch( commands, ( width + NisBlockWidth - 1 ) / NisBlockWidth, ( height + NisBlockHeight - 1 ) / NisBlockHeight, 1 );
}

Context* NewContext( const DlssCreateInfo* info )
{
	auto context = new Context();
	if ( info )
	{
		context->Quality = info->Quality;
		context->Preset = std::clamp( info->Preset, 0, 15 );
		context->Flags = info->Flags ? info->Flags : DefaultFlags;
		context->RenderWidth = info->RenderWidth;
		context->RenderHeight = info->RenderHeight;
		context->DisplayWidth = info->DisplayWidth;
		context->DisplayHeight = info->DisplayHeight;
	}
	Live++;
	Contexts.push_back( context );
	return context;
}

} // namespace

//
// The engine's upscaler library ABI
//

BOREALIS_EXPORT int BorealisUpscalersLoad( const DeviceInfo* info, MessageFn message )
{
	std::lock_guard<std::mutex> guard( Lock );
	if ( message ) Message = message;
	if ( !info || !info->Device || !info->Instance || !info->PhysicalDevice || !info->GetInstanceProcAddr ) return 0;

	auto device = reinterpret_cast<VkDevice>( info->Device );
	if ( NgxReady && Device == device ) return 1;
	// Contexts made on another device that still hold something there (none do after BorealisUpscalersUnload)
	for ( auto context : Contexts )
	{
		if ( context->Feature || context->Intermediate || context->Pool )
		{
			Say( 2, "DLSS is still in use on another device" );
			return 0;
		}
	}

	ShutdownLocked();
	Instance = reinterpret_cast<VkInstance>( info->Instance );
	PhysicalDevice = reinterpret_cast<VkPhysicalDevice>( info->PhysicalDevice );
	Device = device;
	vk = {};
	vk.GetInstanceProcAddr = reinterpret_cast<PFN_vkGetInstanceProcAddr>( info->GetInstanceProcAddr );
	if ( !LoadDeviceFunctions() )
	{
		Say( 2, "DLSS couldn't load the Vulkan functions it needs" );
		ShutdownLocked();
		return 0;
	}

	auto common = FeatureInfo();
	MakeDirectories( DataFolder() );
	auto result = NVSDK_NGX_VULKAN_Init_with_ProjectID( ProjectId, NVSDK_NGX_ENGINE_TYPE_CUSTOM, EngineVersion, AppDataPath.c_str(), Instance,
		PhysicalDevice, Device, vk.GetInstanceProcAddr, vk.GetDeviceProcAddr, common, NVSDK_NGX_Version_API );
	if ( NVSDK_NGX_FAILED( result ) )
	{
		Say( 2, "NGX couldn't start: %s (0x%08x). NGX logs are in %ls", ResultName( result ), static_cast<unsigned>( result ), AppDataPath.c_str() );
		ShutdownLocked();
		return 0;
	}
	NgxReady = true;

	result = NVSDK_NGX_VULKAN_GetCapabilityParameters( &Capabilities );
	if ( NVSDK_NGX_FAILED( result ) || !Capabilities )
	{
		Say( 2, "NGX gave no capability parameters: %s (0x%08x)", ResultName( result ), static_cast<unsigned>( result ) );
		ShutdownLocked();
		return 0;
	}

	int available = 0;
	NVSDK_NGX_Parameter_GetI( Capabilities, NVSDK_NGX_Parameter_SuperSampling_Available, &available );
	if ( !available )
	{
		int needsDriver = 0, initResult = 0;
		unsigned int major = 0, minor = 0;
		NVSDK_NGX_Parameter_GetI( Capabilities, NVSDK_NGX_Parameter_SuperSampling_NeedsUpdatedDriver, &needsDriver );
		NVSDK_NGX_Parameter_GetUI( Capabilities, NVSDK_NGX_Parameter_SuperSampling_MinDriverVersionMajor, &major );
		NVSDK_NGX_Parameter_GetUI( Capabilities, NVSDK_NGX_Parameter_SuperSampling_MinDriverVersionMinor, &minor );
		NVSDK_NGX_Parameter_GetI( Capabilities, NVSDK_NGX_Parameter_SuperSampling_FeatureInitResult, &initResult );
		if ( needsDriver ) Say( 2, "DLSS needs NVIDIA driver %u.%u or newer", major, minor );
		else Say( 2, "DLSS isn't available on this GPU: %s (0x%08x). Is libnvidia-ngx-dlss.so.%s beside %s?", ResultName( static_cast<NVSDK_NGX_Result>( initResult ) ),
			static_cast<unsigned>( initResult ), BOREALIS_DLSS_SDK_VERSION, "libborealis_dlss.so" );
		ShutdownLocked();
		return 0;
	}

	Say( 0, "DLSS ready (NGX SDK %s, snippet from %ls)", BOREALIS_DLSS_SDK_VERSION, SearchPath.c_str() );
	return 1;
}

BOREALIS_EXPORT int BorealisDlssInstanceExtensions( char* names, int capacity )
{
	std::lock_guard<std::mutex> guard( Lock );
	std::vector<std::string> list;

	auto discovery = Discovery();
	uint32_t count = 0;
	VkExtensionProperties* properties = nullptr;
	if ( NVSDK_NGX_SUCCEED( NVSDK_NGX_VULKAN_GetFeatureInstanceExtensionRequirements( &discovery, &count, &properties ) ) )
	{
		for ( uint32_t i = 0; i < count; i++ ) list.emplace_back( properties[i].extensionName );
	}
	else
	{
		unsigned int instanceCount = 0, deviceCount = 0;
		const char** instanceNames = nullptr;
		const char** deviceNames = nullptr;
		if ( NVSDK_NGX_SUCCEED( NVSDK_NGX_VULKAN_RequiredExtensions( &instanceCount, &instanceNames, &deviceCount, &deviceNames ) ) )
		{
			for ( unsigned int i = 0; i < instanceCount; i++ ) list.emplace_back( instanceNames[i] );
		}
	}

	return WriteNames( list, names, capacity );
}

BOREALIS_EXPORT int BorealisDlssDeviceExtensions( uint64_t instance, uint64_t /* getInstanceProcAddr */, uint64_t physicalDevice, char* names, int capacity )
{
	std::lock_guard<std::mutex> guard( Lock );
	std::vector<std::string> list;

	auto discovery = Discovery();
	uint32_t count = 0;
	VkExtensionProperties* properties = nullptr;
	if ( NVSDK_NGX_SUCCEED( NVSDK_NGX_VULKAN_GetFeatureDeviceExtensionRequirements( reinterpret_cast<VkInstance>( instance ),
			 reinterpret_cast<VkPhysicalDevice>( physicalDevice ), &discovery, &count, &properties ) ) )
	{
		for ( uint32_t i = 0; i < count; i++ ) list.emplace_back( properties[i].extensionName );
	}
	else
	{
		unsigned int instanceCount = 0, deviceCount = 0;
		const char** instanceNames = nullptr;
		const char** deviceNames = nullptr;
		if ( NVSDK_NGX_SUCCEED( NVSDK_NGX_VULKAN_RequiredExtensions( &instanceCount, &instanceNames, &deviceCount, &deviceNames ) ) )
		{
			for ( unsigned int i = 0; i < deviceCount; i++ ) list.emplace_back( deviceNames[i] );
		}
	}

	return WriteNames( list, names, capacity );
}

// The engine's own: the preset, sizes and quality mode come from the first dispatch
BOREALIS_EXPORT void* BorealisDlssCreate( int /* autoExposure */, int /* hdr */ )
{
	std::lock_guard<std::mutex> guard( Lock );
	if ( !NgxReady ) return nullptr;
	return NewContext( nullptr );
}

BOREALIS_EXPORT int BorealisDlssDispatch( void* handle, const DispatchInfo* info )
{
	if ( !handle || !info || !info->CommandBuffer ) return 0;

	std::lock_guard<std::mutex> guard( Lock );
	auto& context = *static_cast<Context*>( handle );
	if ( !NgxReady || context.Failed ) return 0;

	auto commands = reinterpret_cast<VkCommandBuffer>( info->CommandBuffer );
	if ( !context.Feature && !CreateFeature( context, commands, *info ) )
	{
		context.Failed = true;
		return 0;
	}

	// NIS when asked for and it can run; DLSS straight into the output otherwise
	auto sharpen = info->Sharpness > 0.0f && !context.NisFailed;
	if ( sharpen && info->Output.Format != VK_FORMAT_R16G16B16A16_SFLOAT )
	{
		// NVSharpen writes through an rgba16f storage view
		Say( 1, "NVIDIA Image Scaling needs an RGBA16F output (got VkFormat %d): DLSS runs without sharpening", info->Output.Format );
		context.NisFailed = true;
		sharpen = false;
	}
	if ( sharpen && !EnsureNisResources( context, info->Output.Width, info->Output.Height ) )
	{
		Say( 1, "NVIDIA Image Scaling couldn't start: DLSS runs without sharpening" );
		context.NisFailed = true;
		sharpen = false;
	}

	TransitionInputs( commands, *info, true );

	Image target = info->Output;
	if ( sharpen )
	{
		// DLSS rewrites all of it: what it held (last frame's NVSharpen read it, or it's new) is discarded, so no layout is
		// tracked across command lists, which the engine may discard unsubmitted
		auto toWrite = Barrier( context.Intermediate, VK_IMAGE_ASPECT_COLOR_BIT, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_GENERAL,
			VK_ACCESS_SHADER_READ_BIT, VK_ACCESS_MEMORY_READ_BIT | VK_ACCESS_MEMORY_WRITE_BIT );
		vk.CmdPipelineBarrier( commands, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, 0, 0, nullptr, 0, nullptr, 1, &toWrite );

		target.Handle = reinterpret_cast<uint64_t>( context.Intermediate );
		target.View = reinterpret_cast<uint64_t>( context.IntermediateView );
		target.Format = VK_FORMAT_R16G16B16A16_SFLOAT;
	}

	auto color = ResourceOf( info->Color, false );
	auto depth = ResourceOf( info->Depth, false );
	auto motion = ResourceOf( info->MotionVectors, false );
	auto output = ResourceOf( target, true );

	NVSDK_NGX_VK_DLSS_Eval_Params evaluate = {};
	evaluate.Feature.pInColor = &color;
	evaluate.Feature.pInOutput = &output;
	evaluate.pInDepth = &depth;
	evaluate.pInMotionVectors = &motion;
	evaluate.InJitterOffsetX = info->JitterX * JitterSign();
	evaluate.InJitterOffsetY = info->JitterY * JitterSign();
	evaluate.InRenderSubrectDimensions = { info->RenderWidth, info->RenderHeight };
	evaluate.InReset = info->Reset ? 1 : 0;
	evaluate.InMVScaleX = 1.0f;
	evaluate.InMVScaleY = 1.0f;
	evaluate.InFrameTimeDeltaInMsec = info->FrameTimeDeltaMs;

	auto result = NGX_VULKAN_EVALUATE_DLSS_EXT( commands, context.Feature, context.Parameters, &evaluate );
	if ( NVSDK_NGX_FAILED( result ) )
	{
		Say( 2, "DLSS evaluation failed: %s (0x%08x)", ResultName( result ), static_cast<unsigned>( result ) );
		TransitionInputs( commands, *info, false );
		context.Failed = true;
		return 0;
	}

	if ( sharpen ) Sharpen( context, commands, *info, info->Sharpness );

	TransitionInputs( commands, *info, false );
	return 1;
}

BOREALIS_EXPORT void BorealisDlssDestroy( void* handle )
{
	if ( !handle ) return;
	std::lock_guard<std::mutex> guard( Lock );
	DestroyContext( static_cast<Context*>( handle ) );
	Live = std::max( 0, Live - 1 );
}

// FSR3 isn't part of this library: creation fails, and TemporalUpscaler falls back as it does for an unsupported upscaler
BOREALIS_EXPORT void* BorealisFsr3Create( uint32_t, uint32_t, uint32_t, uint32_t, int, int )
{
	std::lock_guard<std::mutex> guard( Lock );
	Say( 1, "FSR3 isn't in Borealis.Dlss (DLSS only)" );
	return nullptr;
}

BOREALIS_EXPORT int BorealisFsr3Dispatch( void*, const DispatchInfo* ) { return -1; }

BOREALIS_EXPORT void BorealisFsr3Destroy( void* ) {}

//
// Borealis.Dlss's own
//

BOREALIS_EXPORT int BorealisUpscalersCaps() { return CapDlss | CapDlssEx | CapNis; }

// Before the engine destroys the device: every context's feature and images go, and NGX shuts down (DLSS Programming Guide,
// 5.6), which it must while the device and driver are there. Contexts left dispatch nothing; destroying them is still safe.
// The GPU must be done with what they recorded.
BOREALIS_EXPORT void BorealisUpscalersUnload()
{
	std::lock_guard<std::mutex> guard( Lock );
	if ( !NgxReady && !Device ) return;
	for ( auto context : Contexts ) ReleaseContext( *context );
	ShutdownLocked();
	Say( 0, "DLSS shut down" );
}

BOREALIS_EXPORT int BorealisDlssDescribe( char* text, int capacity )
{
	std::string description = std::string( "Borealis.Dlss, NVIDIA DLSS SDK " ) + BOREALIS_DLSS_SDK_VERSION + ", NVIDIA Image Scaling 1.0.3";
	return WriteText( description, text, capacity );
}

// NVIDIA's render sizes for a display size and quality mode (NVSDK_NGX_PerfQuality_Value); 0 if the mode isn't offered
BOREALIS_EXPORT int BorealisDlssOptimalSettings( uint32_t displayWidth, uint32_t displayHeight, int quality, DlssOptimal* optimal )
{
	if ( !optimal || !displayWidth || !displayHeight ) return 0;
	std::lock_guard<std::mutex> guard( Lock );
	if ( !NgxReady || !Capabilities ) return 0;

	// DLAA isn't a scale NGX answers for: native resolution
	if ( quality == NVSDK_NGX_PerfQuality_Value_DLAA )
	{
		*optimal = { displayWidth, displayHeight, displayWidth, displayHeight, displayWidth, displayHeight };
		return 1;
	}

	unsigned int width = 0, height = 0, maxWidth = 0, maxHeight = 0, minWidth = 0, minHeight = 0;
	float sharpness = 0.0f;
	auto result = NGX_DLSS_GET_OPTIMAL_SETTINGS( Capabilities, displayWidth, displayHeight, static_cast<NVSDK_NGX_PerfQuality_Value>( quality ), &width,
		&height, &maxWidth, &maxHeight, &minWidth, &minHeight, &sharpness );
	if ( NVSDK_NGX_FAILED( result ) || !width || !height ) return 0;

	*optimal = { width, height, minWidth, minHeight, maxWidth, maxHeight };
	return 1;
}

BOREALIS_EXPORT void* BorealisDlssCreateEx( const DlssCreateInfo* info )
{
	if ( !info || info->StructSize < sizeof( DlssCreateInfo ) ) return nullptr;
	std::lock_guard<std::mutex> guard( Lock );
	if ( !NgxReady ) return nullptr;
	return NewContext( info );
}
