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

	ZoneScope Zone( nint name )
	{
		var profiler = Profiler;
		profiler?.BeginZone( name, 0xFF8040FF );
		return new ZoneScope( profiler );
	}

	internal readonly struct ZoneScope( IDeviceProfiler profiler ) : IDisposable
	{
		public void Dispose() => profiler?.EndZone();
	}
}
