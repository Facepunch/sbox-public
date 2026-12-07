using System.Runtime.InteropServices;

namespace Borealis.Vulkan;

/// <summary>Profiler zones on the calling thread. Names are process-lifetime UTF-8 strings and colours use 0xRRGGBBAA.</summary>
public interface IDeviceProfiler
{
	/// <summary>Begin a zone on the calling thread.</summary>
	void BeginZone( nint name, uint color );

	/// <summary>End the calling thread's innermost zone.</summary>
	void EndZone();
}

public sealed partial class Device
{
	/// <summary>
	/// Profiler for device operations, including shader and pipeline creation, on the calling thread. Null disables
	/// zones.
	/// </summary>
	public IDeviceProfiler Profiler { get; set; }

	static readonly nint ZonePipeline = Marshal.StringToCoTaskMemUTF8( "Borealis.Vulkan Create Pipeline" );
	static readonly nint ZoneShaderModule = Marshal.StringToCoTaskMemUTF8( "Borealis.Vulkan Create Shader Module" );
	/// <summary>The name of the zone around a pipeline's creation, for a profiler that times them.</summary>
	public static nint PipelineZoneName => ZonePipeline;

	/// <summary>The name of the zone around a shader module's creation, for a profiler that times them.</summary>
	public static nint ShaderModuleZoneName => ZoneShaderModule;

	static readonly nint ZoneAllocateMemory = Marshal.StringToCoTaskMemUTF8( "Borealis.Vulkan Allocate Memory" );
	static readonly nint ZoneApplyLayouts = Marshal.StringToCoTaskMemUTF8( "Borealis.Vulkan Apply Layouts" );

	/// <summary>The name of the zone around applying a submitted list's layouts, for the tests.</summary>
	internal static nint ApplyLayoutsZoneName => ZoneApplyLayouts;

	/// <summary>A zone around a driver memory allocation (<c>vkAllocateMemory</c>), for <see cref="Memory.MemoryAllocator"/>.</summary>
	internal ZoneScope AllocateMemoryZone() => Zone( ZoneAllocateMemory );

	[ThreadStatic] static string currentCompileName;

	/// <summary>Name of the pipeline or shader module currently being compiled on this thread, for slow-compile diagnostics.</summary>
	public static string CurrentCompileName => currentCompileName;

	ZoneScope Zone( nint name, string detail = null )
	{
		var previous = currentCompileName;
		if ( detail is not null ) currentCompileName = detail;
		var profiler = Profiler;
		profiler?.BeginZone( name, 0xFF8040FF );
		return new ZoneScope( profiler, detail is not null, previous );
	}

	internal readonly struct ZoneScope( IDeviceProfiler profiler, bool hasDetail, string previous ) : IDisposable
	{
		public void Dispose()
		{
			profiler?.EndZone();
			if ( hasDetail ) currentCompileName = previous;
		}
	}
}
