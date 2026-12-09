using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Vulkan;

/// <summary>
/// AMD's GPU Performance API (GPUPerfAPI, MIT) for Vulkan, loaded at run time from <c>GPUPerfAPIVK-x64.dll</c>: the calls
/// <see cref="GpuCounters"/> makes, as declared in its 4.x headers (<c>gpu_perf_api.h</c>, <c>gpu_perf_api_vk.h</c>).
/// </summary>
internal static unsafe class Gpa
{
	public const string LibraryName = "GPUPerfAPIVK-x64.dll";

	/// <summary>The device extensions GPA needs (<c>AMD_GPA_REQUIRED_DEVICE_EXTENSION_NAME_LIST</c>), and the one it can use.</summary>
	public static readonly string[] DeviceExtensions = ["VK_AMD_gpa_interface", "VK_AMD_shader_core_properties"];
	public const string OptionalDeviceExtension = "VK_AMD_shader_core_properties2";
	public const string InstanceExtension = "VK_KHR_get_physical_device_properties2";

	// GpaStatus
	public const int Ok = 0, ResultNotReady = 1;

	// GpaOpenContextBits
	public const uint OpenClockModeNone = 0x0008, OpenClockModePeak = 0x0010, OpenEnableHardwareCounters = 0x0080;

	// GpaDataType, GpaUsageType
	public const int DataFloat64 = 0, DataUint64 = 1;
	public enum Usage { Ratio, Percentage, Cycles, Milliseconds, Bytes, Items, Kilobytes, Nanoseconds }

	// GpaSessionSampleType, GpaCommandListType
	public const int SessionDiscrete = 0, CommandListPrimary = 1;

	// GpaHwGeneration
	public static string Generation( int generation ) => generation switch
	{
		7 => "GFX10 (RDNA)",
		8 => "GFX10.3 (RDNA2)",
		9 => "GFX11 (RDNA3)",
		13 => "GFX12 (RDNA4)",
		15 => "GFX11.5 (RDNA3.5)",
		_ => $"generation {generation}",
	};

	[StructLayout( LayoutKind.Sequential )]
	public struct VkContextOpenInfo
	{
		public nint Instance;
		public nint PhysicalDevice;
		public nint Device;
	}

	static nint library;
	public static string LoadedFrom { get; private set; }

	public static delegate* unmanaged[Cdecl]< uint, int > Initialize;
	public static delegate* unmanaged[Cdecl]< int > Destroy;
	public static delegate* unmanaged[Cdecl]< void*, uint, nint*, int > OpenContext;
	public static delegate* unmanaged[Cdecl]< nint, int > CloseContext;
	public static delegate* unmanaged[Cdecl]< nint, byte**, int > GetDeviceName;
	public static delegate* unmanaged[Cdecl]< nint, int*, int > GetDeviceGeneration;
	public static delegate* unmanaged[Cdecl]< nint, uint*, int > GetDeviceMaxWaveSlots;
	public static delegate* unmanaged[Cdecl]< nint, uint*, int > GetDeviceMaxVgprs;
	public static delegate* unmanaged[Cdecl]< nint, uint*, int > GetDeviceMaxLdsBytes;
	public static delegate* unmanaged[Cdecl]< nint, uint*, int > GetNumCounters;
	public static delegate* unmanaged[Cdecl]< nint, uint, byte**, int > GetCounterName;
	public static delegate* unmanaged[Cdecl]< nint, uint, byte**, int > GetCounterGroup;
	public static delegate* unmanaged[Cdecl]< nint, uint, byte**, int > GetCounterDescription;
	public static delegate* unmanaged[Cdecl]< nint, uint, int*, int > GetCounterDataType;
	public static delegate* unmanaged[Cdecl]< nint, uint, int*, int > GetCounterUsageType;
	public static delegate* unmanaged[Cdecl]< nint, uint, int*, int > GetCounterSampleType;
	public static delegate* unmanaged[Cdecl]< nint, int, nint*, int > CreateSession;
	public static delegate* unmanaged[Cdecl]< nint, int > DeleteSession;
	public static delegate* unmanaged[Cdecl]< nint, int > BeginSession;
	public static delegate* unmanaged[Cdecl]< nint, int > EndSession;
	public static delegate* unmanaged[Cdecl]< nint, int > AbortSession;
	public static delegate* unmanaged[Cdecl]< nint, uint, int > EnableCounter;
	public static delegate* unmanaged[Cdecl]< nint, uint*, int > GetPassCount;
	public static delegate* unmanaged[Cdecl]< nint, uint*, int > GetNumEnabledCounters;
	public static delegate* unmanaged[Cdecl]< nint, uint, uint*, int > GetEnabledIndex;
	public static delegate* unmanaged[Cdecl]< nint, uint, nint, int, nint*, int > BeginCommandList;
	public static delegate* unmanaged[Cdecl]< nint, int > EndCommandList;
	public static delegate* unmanaged[Cdecl]< uint, nint, int > BeginSample;
	public static delegate* unmanaged[Cdecl]< nint, int > EndSample;
	public static delegate* unmanaged[Cdecl]< nint, uint*, int > GetSampleCount;
	public static delegate* unmanaged[Cdecl]< nint, uint, uint*, int > GetSampleId;
	public static delegate* unmanaged[Cdecl]< nint, int > IsSessionComplete;
	public static delegate* unmanaged[Cdecl]< nint, uint, nuint*, int > GetSampleResultSize;
	public static delegate* unmanaged[Cdecl]< nint, uint, nuint, void*, int > GetSampleResult;
	public static delegate* unmanaged[Cdecl]< int, byte* > GetStatusAsStr;

	/// <summary>
	/// The folders searched for the library, in order: <c>BOREALIS_GPA_PATH</c> (a folder or the DLL), the process's own
	/// folder, then the copy RenderDoc ships in its AMD plugin.
	/// </summary>
	public static IEnumerable<string> Candidates()
	{
		if ( Environment.GetEnvironmentVariable( "BOREALIS_GPA_PATH" ) is { Length: > 0 } custom )
			yield return custom.EndsWith( ".dll", StringComparison.OrdinalIgnoreCase ) ? custom : Path.Combine( custom, LibraryName );
		yield return Path.Combine( AppContext.BaseDirectory, LibraryName );
		var programs = Environment.GetFolderPath( Environment.SpecialFolder.ProgramFiles );
		yield return Path.Combine( programs, "RenderDoc", "plugins", "amd", "counters", LibraryName );
	}

	/// <summary>
	/// Load the library once; the reason it couldn't, or null. A copy that isn't GPUPerfAPI 4.x, or lacks a call
	/// <see cref="GpuCounters"/> needs, is freed and the next candidate tried; nothing is bound or published until one passes.
	/// </summary>
	public static string Load()
	{
		if ( library != 0 ) return null;
		if ( !OperatingSystem.IsWindows() ) return "GPUPerfAPI is loaded on Windows only";

		var (chosen, rejected) = Choose( Loaded() );
		if ( chosen is not { } found ) return rejected ?? $"{LibraryName} wasn't found (set BOREALIS_GPA_PATH to its folder; RenderDoc ships one in plugins/amd/counters)";

		Bind( found.Export );
		LoadedFrom = found.Name;
		Volatile.Write( ref library, found.Handle );
		return null;
	}

	/// <summary>A library a candidate place gave: where it's from, its handle, its exports (0 for one it lacks) and how to let it go.</summary>
	internal readonly record struct Candidate( string Name, nint Handle, Func<string, nint> Export, Action Release );

	// Each candidate place's library, loaded only when the one before it was turned away
	static IEnumerable<Candidate> Loaded()
	{
		foreach ( var path in Candidates() )
		{
			if ( !File.Exists( path ) || !NativeLibrary.TryLoad( path, out var handle ) ) continue;
			yield return new Candidate( path, handle, name => NativeLibrary.TryGetExport( handle, name, out var address ) ? address : 0, () => NativeLibrary.Free( handle ) );
		}
	}

	/// <summary>
	/// The first candidate <see cref="Check"/> passes, each before it released (later ones aren't asked for); null if none
	/// passes. With it, the first rejection's reason.
	/// </summary>
	internal static (Candidate? Chosen, string Rejected) Choose( IEnumerable<Candidate> candidates )
	{
		string rejected = null;
		foreach ( var candidate in candidates )
		{
			if ( Check( candidate.Export ) is not { } why ) return (candidate, rejected);
			candidate.Release();
			rejected ??= $"{candidate.Name}: {why}";
		}

		return (null, rejected);
	}

	/// <summary>The major version this binding is written against; 3.x and older have a different counter-query contract.</summary>
	public const uint SupportedMajor = 4;

	/// <summary>The calls <see cref="GpuCounters"/> can't work without.</summary>
	internal static readonly string[] RequiredExports =
	[
		"GpaInitialize",
		"GpaDestroy",
		"GpaOpenContext",
		"GpaCloseContext",
		"GpaGetDeviceName",
		"GpaGetDeviceGeneration",
		"GpaGetNumCounters",
		"GpaGetCounterName",
		"GpaGetCounterGroup",
		"GpaGetCounterDescription",
		"GpaGetCounterDataType",
		"GpaGetCounterUsageType",
		"GpaGetCounterSampleType",
		"GpaCreateSession",
		"GpaDeleteSession",
		"GpaBeginSession",
		"GpaEndSession",
		"GpaAbortSession",
		"GpaEnableCounter",
		"GpaGetPassCount",
		"GpaGetNumEnabledCounters",
		"GpaGetEnabledIndex",
		"GpaBeginCommandList",
		"GpaEndCommandList",
		"GpaBeginSample",
		"GpaEndSample",
		"GpaGetSampleCount",
		"GpaGetSampleId",
		"GpaIsSessionComplete",
		"GpaGetSampleResultSize",
		"GpaGetSampleResult",
		"GpaGetStatusAsStr",
	];

	/// <summary>
	/// Whether a loaded library (its exports, 0 for one it lacks) is a GPUPerfAPI this binding can use: 4.x by
	/// <c>GpaGetVersion</c>, with every required call. The reason it isn't, or null. Reads exports only; binds and
	/// publishes nothing. The hardware limit calls are optional (<see cref="Bind"/>).
	/// </summary>
	internal static string Check( Func<string, nint> export )
	{
		var getVersion = export( "GpaGetVersion" );
		if ( getVersion == 0 ) return "no GpaGetVersion, so not GPUPerfAPI 4.x";
		uint major = 0, minor = 0, build = 0, update = 0;
		var status = ((delegate* unmanaged[Cdecl]< uint*, uint*, uint*, uint*, int >)getVersion)( &major, &minor, &build, &update );
		if ( status != Ok ) return $"GpaGetVersion failed ({status})";
		if ( major != SupportedMajor ) return $"GPUPerfAPI {major}.{minor}.{build}.{update} isn't the supported {SupportedMajor}.x";

		var missing = RequiredExports.Where( name => export( name ) == 0 ).ToArray();
		return missing.Length == 0 ? null : $"GPUPerfAPI {major}.{minor}.{build}.{update} lacks {string.Join( ", ", missing )}";
	}

	/// <summary>
	/// A hardware limit from one of the optional limit calls: 0 (unknown) when this GPUPerfAPI lacks the call or the call
	/// fails, each on its own.
	/// </summary>
	internal static int Limit( delegate* unmanaged[Cdecl]< nint, uint*, int > call, nint context )
	{
		uint value = 0;
		return call is not null && call( context, &value ) == Ok ? (int)value : 0;
	}

	/// <summary>Bind the calls of a library <see cref="Check"/> passed.</summary>
	static void Bind( Func<string, nint> export )
	{
		// The limit calls came one release at a time (wave slots in 4.1, VGPRs in 4.2, LDS in 4.3): a copy without one
		// reports that limit unknown
		Initialize = (delegate* unmanaged[Cdecl]< uint, int >)export( "GpaInitialize" );
		Destroy = (delegate* unmanaged[Cdecl]< int >)export( "GpaDestroy" );
		OpenContext = (delegate* unmanaged[Cdecl]< void*, uint, nint*, int >)export( "GpaOpenContext" );
		CloseContext = (delegate* unmanaged[Cdecl]< nint, int >)export( "GpaCloseContext" );
		GetDeviceName = (delegate* unmanaged[Cdecl]< nint, byte**, int >)export( "GpaGetDeviceName" );
		GetDeviceGeneration = (delegate* unmanaged[Cdecl]< nint, int*, int >)export( "GpaGetDeviceGeneration" );
		GetDeviceMaxWaveSlots = (delegate* unmanaged[Cdecl]< nint, uint*, int >)export( "GpaGetDeviceMaxWaveSlots" );
		GetDeviceMaxVgprs = (delegate* unmanaged[Cdecl]< nint, uint*, int >)export( "GpaGetDeviceMaxVgprs" );
		GetDeviceMaxLdsBytes = (delegate* unmanaged[Cdecl]< nint, uint*, int >)export( "GpaGetDeviceMaxLdsBytes" );
		GetNumCounters = (delegate* unmanaged[Cdecl]< nint, uint*, int >)export( "GpaGetNumCounters" );
		GetCounterName = (delegate* unmanaged[Cdecl]< nint, uint, byte**, int >)export( "GpaGetCounterName" );
		GetCounterGroup = (delegate* unmanaged[Cdecl]< nint, uint, byte**, int >)export( "GpaGetCounterGroup" );
		GetCounterDescription = (delegate* unmanaged[Cdecl]< nint, uint, byte**, int >)export( "GpaGetCounterDescription" );
		GetCounterDataType = (delegate* unmanaged[Cdecl]< nint, uint, int*, int >)export( "GpaGetCounterDataType" );
		GetCounterUsageType = (delegate* unmanaged[Cdecl]< nint, uint, int*, int >)export( "GpaGetCounterUsageType" );
		GetCounterSampleType = (delegate* unmanaged[Cdecl]< nint, uint, int*, int >)export( "GpaGetCounterSampleType" );
		CreateSession = (delegate* unmanaged[Cdecl]< nint, int, nint*, int >)export( "GpaCreateSession" );
		DeleteSession = (delegate* unmanaged[Cdecl]< nint, int >)export( "GpaDeleteSession" );
		BeginSession = (delegate* unmanaged[Cdecl]< nint, int >)export( "GpaBeginSession" );
		EndSession = (delegate* unmanaged[Cdecl]< nint, int >)export( "GpaEndSession" );
		AbortSession = (delegate* unmanaged[Cdecl]< nint, int >)export( "GpaAbortSession" );
		EnableCounter = (delegate* unmanaged[Cdecl]< nint, uint, int >)export( "GpaEnableCounter" );
		GetPassCount = (delegate* unmanaged[Cdecl]< nint, uint*, int >)export( "GpaGetPassCount" );
		GetNumEnabledCounters = (delegate* unmanaged[Cdecl]< nint, uint*, int >)export( "GpaGetNumEnabledCounters" );
		GetEnabledIndex = (delegate* unmanaged[Cdecl]< nint, uint, uint*, int >)export( "GpaGetEnabledIndex" );
		BeginCommandList = (delegate* unmanaged[Cdecl]< nint, uint, nint, int, nint*, int >)export( "GpaBeginCommandList" );
		EndCommandList = (delegate* unmanaged[Cdecl]< nint, int >)export( "GpaEndCommandList" );
		BeginSample = (delegate* unmanaged[Cdecl]< uint, nint, int >)export( "GpaBeginSample" );
		EndSample = (delegate* unmanaged[Cdecl]< nint, int >)export( "GpaEndSample" );
		GetSampleCount = (delegate* unmanaged[Cdecl]< nint, uint*, int >)export( "GpaGetSampleCount" );
		GetSampleId = (delegate* unmanaged[Cdecl]< nint, uint, uint*, int >)export( "GpaGetSampleId" );
		IsSessionComplete = (delegate* unmanaged[Cdecl]< nint, int >)export( "GpaIsSessionComplete" );
		GetSampleResultSize = (delegate* unmanaged[Cdecl]< nint, uint, nuint*, int >)export( "GpaGetSampleResultSize" );
		GetSampleResult = (delegate* unmanaged[Cdecl]< nint, uint, nuint, void*, int >)export( "GpaGetSampleResult" );
		GetStatusAsStr = (delegate* unmanaged[Cdecl]< int, byte* >)export( "GpaGetStatusAsStr" );
	}

	public static string Text( byte* text ) => text is null ? "" : Marshal.PtrToStringUTF8( (nint)text ) ?? "";

	public static string Status( int status ) => GetStatusAsStr is null ? status.ToString() : $"{Text( GetStatusAsStr( status ) )} ({status})";
}
