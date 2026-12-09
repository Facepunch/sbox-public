using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Vulkan;

/// <summary>Records the active driver call and shader in thread-local crash context for native crash reports.</summary>
public sealed unsafe partial class Device
{
	/// <summary>Native's <c>ErrorReports::GraphicsCrashContext_t</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct GraphicsCrashContext
	{
		public byte* Call;
		public fixed byte Shader[128];
	}

	[ThreadStatic] static GraphicsCrashContext* threadCrashContext;
	[ThreadStatic] static ICrashReporter threadCrashReporter;

	// The native count of pipeline layouts being made, or null
	int* layoutCreates;
	bool layoutCreatesAsked;

	/// <summary>Cache the reporter's native context per thread.</summary>
	GraphicsCrashContext* ThreadCrashContext()
	{
		if ( crashReporter is null ) return null;
		if ( !ReferenceEquals( threadCrashReporter, crashReporter ) )
		{
			threadCrashReporter = crashReporter;
			threadCrashContext = (GraphicsCrashContext*)crashReporter.ThreadCrashContext();
		}

		return threadCrashContext;
	}

	internal readonly ref struct CrashScope( GraphicsCrashContext* context, byte* outer )
	{
		public void Dispose()
		{
			if ( context == null ) return;
			context->Call = outer;
			context->Shader[0] = 0;
		}
	}

	/// <summary>
	/// Record the driver call and shader until the scope ends. The call name must be a process-lifetime UTF-8 literal.
	/// </summary>
	internal CrashScope InCall( ReadOnlySpan<byte> call, string shader = null )
	{
		var context = ThreadCrashContext();
		if ( context == null ) return default;
		var outer = context->Call;
		context->Call = (byte*)Unsafe.AsPointer( ref MemoryMarshal.GetReference( call ) );
		var written = 0;
		if ( shader is not null ) System.Text.Unicode.Utf8.FromUtf16( shader, new Span<byte>( context->Shader, 127 ), out _, out written );
		context->Shader[written] = 0;
		return new CrashScope( context, outer );
	}

	/// <summary>
	/// Count concurrent layout creation for crash reports. Some drivers fail when pipeline and layout creation overlap.
	/// </summary>
	internal readonly ref struct LayoutScope( int* count )
	{
		public void Dispose()
		{
			if ( count != null ) Interlocked.Decrement( ref *count );
		}
	}

	internal LayoutScope MakingLayout()
	{
		if ( crashReporter is null ) return default;
		if ( !layoutCreatesAsked )
		{
			layoutCreates = (int*)crashReporter.PipelineLayoutCreates();
			layoutCreatesAsked = true;
		}

		if ( layoutCreates == null ) return default;
		Interlocked.Increment( ref *layoutCreates );
		return new LayoutScope( layoutCreates );
	}

	/// <summary>The crash reporter's <c>gpu_vendor</c> tag for a PCI vendor ID.</summary>
	public static string VendorTag( uint vendorId ) => vendorId switch
	{
		0x10DE => "nvidia",
		0x1002 or 0x1022 => "amd",
		0x8086 => "intel",
		0x5143 => "qualcomm",
		0x106B => "apple",
		_ => "other",
	};

	/// <summary>
	/// Report a device that couldn't be made, or a window that couldn't get a swap chain: <paramref name="failure"/>'s stage,
	/// the call that failed and why, and each GPU looked at with what it lacked
	/// (<see cref="ReportStartupFailure(string, string, IReadOnlyList{GpuAdapterProblem}, ICrashReporter, bool, string, string, bool)"/>).
	/// </summary>
	public static void ReportStartupFailure( GpuException failure, ICrashReporter reporter, bool send = true, bool exiting = true )
		=> ReportStartupFailure( failure.Stage ?? "device", failure.Message, failure.Adapters, reporter, send, failure.Call, StartupReason( failure ), exiting );

	/// <summary>
	/// Record each adapter's startup problem in a <c>gpu_startup</c> breadcrumb and tag the failure: <c>gpu_startup_failure</c>
	/// (the stage), <c>gpu_startup_call</c>, <c>gpu_startup_reason</c> (the Vulkan result, or what was missing), and the first
	/// adapter's <c>gpu_vendor</c>, <c>gpu_device_id</c> and <c>gpu_driver</c>. Set <paramref name="send"/> to send a report
	/// grouped by stage, call and reason; one that isn't <paramref name="exiting"/> clears its fingerprint after, as the
	/// process goes on.
	/// </summary>
	public static void ReportStartupFailure( string stage, string message, IReadOnlyList<GpuAdapterProblem> adapters, ICrashReporter reporter, bool send = true, string call = null, string reason = null, bool exiting = true )
	{
		var first = adapters.Count > 0 ? adapters[0] : null;
		reason = TagValue( reason ?? MissingKey( first?.Missing ?? message ) );
		var text = new System.Text.StringBuilder( $"Borealis.Vulkan couldn't start ({stage}): {message}\n" );
		text.Append( $"Failing call: {call ?? "unknown"}, reason: {reason}\n" );
		foreach ( var a in adapters ) text.Append( $"Adapter: {a.Name} (vendor 0x{a.VendorId:X4} device 0x{a.DeviceId:X4}), driver {a.DriverVersion}, Vulkan {a.ApiVersion}: {a.Missing}\n" );

		reporter.Breadcrumb( "gpu_startup", text.ToString() );
		reporter.SetTag( "gpu_startup_failure", stage );
		reporter.SetTag( "gpu_startup_call", call ?? "unknown" );
		reporter.SetTag( "gpu_startup_reason", reason );

		// Without a GPU named, what the device tagged when it chose one stays
		if ( first is not null )
		{
			reporter.SetTag( "gpu_vendor", VendorTag( first.VendorId ) );
			reporter.SetTag( "gpu_device_id", $"0x{first.VendorId:X4}:0x{first.DeviceId:X4}" );
			reporter.SetTag( "gpu_driver", first.DriverVersion );
		}

		if ( !send ) return;
		reporter.SetFingerprint( "gpu_startup", stage, call is null ? reason : $"{call}: {reason}" );
		reporter.Send( $"Borealis.Vulkan couldn't start ({stage}): {(first is null ? message : $"{first.Name}: {first.Missing}")}", exiting );
		if ( !exiting ) reporter.SetFingerprint( null );
	}

	/// <summary>Why a startup failed, for its tag: the Vulkan result (<c>VK_ERROR_INITIALIZATION_FAILED</c>), else what the first GPU lacked.</summary>
	static string StartupReason( GpuException failure )
	{
		var result = failure.Result != 0 ? failure.Result : (failure.InnerException as GpuException)?.Result ?? 0;
		if ( result != 0 ) return VkName( ((Bindings.VkResult)result).ToString() );
		return MissingKey( failure.Adapters.Count > 0 ? failure.Adapters[0].Missing : failure.Message );
	}

	/// <summary>Normalize device-specific limits so equivalent startup failures group together.</summary>
	static string MissingKey( string missing ) => System.Text.RegularExpressions.Regex.Replace( missing ?? "", @"\b\d+\b", "N" );

	/// <summary>A tag's value as the crash reporter keeps it: at most 200 characters.</summary>
	static string TagValue( string value ) => value is { Length: > 200 } ? value[..200] : value;

	readonly HashSet<string> unusableCaches = new();

	/// <summary>
	/// A cache read at startup that couldn't be used (damaged, unreadable, or turned down by the driver): the device goes on
	/// without it, which is said once in its messages and reported once per cache as a startup failure that doesn't end the
	/// process (<paramref name="cache"/> its stage, with the call and the reason). Its tags are cleared after, as the process
	/// goes on. A cache that's only missing or from another version isn't unusable: it's made anew.
	/// </summary>
	internal void CacheUnusable( string cache, string call, string reason )
	{
		lock ( unusableCaches )
		{
			if ( !unusableCaches.Add( cache ) ) return;
		}

		message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Vulkan.CacheUnusable", $"The {cache.Replace( '_', ' ' )} couldn't be used ({call}: {reason}); going on without it" ) );
		if ( crashReporter is not { } reporter ) return;

		var adapter = Adapter;
		var problem = adapter is null ? [] : (GpuAdapterProblem[])[new GpuAdapterProblem( adapter.Name, adapter.VendorId, adapter.DeviceId, adapter.DriverVersion, adapter.ApiVersion, $"{cache.Replace( '_', ' ' )} unusable: {reason}" )];
		ReportStartupFailure( cache, $"the {cache.Replace( '_', ' ' )} couldn't be used", problem, reporter, call: call, reason: reason, exiting: false );
		reporter.SetTag( "gpu_startup_failure", null );
		reporter.SetTag( "gpu_startup_call", null );
		reporter.SetTag( "gpu_startup_reason", null );
	}

	void WatchStaleHandles()
	{
		if ( crashReporter is null ) return;
		Buffers.Stale = Textures.Stale = Views.Stale = Samplers.Stale = Shaders.Stale = Layouts.Stale = Pipelines.Stale = BindingSets.Stale = StaleHandle;
	}

	void StaleHandle( string kind, string text )
	{
		crashReporter.SetTag( "render_resource_stale", kind );
		crashReporter.Breadcrumb( "render_resource", text );
	}

	internal void CommandListMisused( string name, string state )
	{
		if ( crashReporter is null ) return;
		crashReporter.SetTag( "vk_cmdbuf_corrupt", state );
		crashReporter.Breadcrumb( "vk_cmdbuf", $"{state} command list '{name ?? "unnamed"}' used: it isn't recording" );
	}

	int texturesOutOfSpace;

	/// <summary>Report bindless texture slot exhaustion once and list the largest groups of live textures in the message.</summary>
	internal string TexturesOutOfSpace( string problem )
	{
		var groups = new Dictionary<string, int>();
		foreach ( var (_, _, record) in Textures.AllWithHandles() )
		{
			var name = record.Info.Name;
			var group = string.IsNullOrEmpty( name ) ? "<no name>"
				: name.LastIndexOf( '/' ) is > 0 and var slash ? name[..slash]
				: System.Text.RegularExpressions.Regex.Replace( name, @"\d+", "N" );
			groups[group] = groups.GetValueOrDefault( group ) + 1;
		}

		var largest = string.Concat( groups.OrderByDescending( g => g.Value ).Take( 6 ).Select( g => $" '{(g.Key.Length > 160 ? g.Key[..160] : g.Key)}' {g.Value};" ) );
		var text = $"Texture manager out of space! Can't allocate new texture! {Textures.Count} live, {groups.Count} groups, largest:{largest} ({problem})";
		message?.Invoke( new DeviceMessage( MessageSeverity.Error, "Borealis.Vulkan.TexturesOutOfSpace", text ) );
		if ( crashReporter is { } reporter && Interlocked.Exchange( ref texturesOutOfSpace, 1 ) == 0 )
		{
			reporter.Breadcrumb( "texture_manager", text );
			reporter.SetFingerprint( "texture_manager_out_of_space" );
			reporter.Send( text, exiting: false );

			// Restore default grouping for subsequent reports.
			reporter.SetFingerprint( null );
		}

		return text;
	}
}
