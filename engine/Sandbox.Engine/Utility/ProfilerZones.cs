using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Sandbox.Utility;

/// <summary>
/// Where Borealis's profiler zones go: profile scopes (<see cref="Sandbox.Diagnostics.ProfileScope"/>, which captures and
/// tier0's Tracy read), or with <c>-tracy</c> a Tracy client of its own, <c>bin/win64/TracyClient.dll</c> (<c>bin/linuxsteamrt64/libTracyClient.so</c> on Linux), which the
/// shipped tier0 doesn't carry. The client is
/// built on demand (connect a Tracy profiler of the same version to see it).
/// </summary>
internal static unsafe class ProfilerZones
{
	[StructLayout( LayoutKind.Sequential )]
	struct SourceLocation
	{
		public IntPtr Name, Function, File;
		public uint Line, Color;
	}

	// TracyCZoneCtx of a TRACY_ON_DEMAND client: 16 bytes, so returned and passed through memory, not registers
	[StructLayout( LayoutKind.Sequential )]
	struct ZoneContext
	{
		public uint Id;
		public int Active;
		public ulong ConnectionId;
	}

	static readonly delegate* unmanaged< SourceLocation*, int, ZoneContext > zoneBegin;
	static readonly delegate* unmanaged< ZoneContext, void > zoneEnd;
	static readonly delegate* unmanaged< IntPtr, void > frameMark;

	/// <summary>Whether zones go to Tracy.</summary>
	public static bool Tracy { get; }

	/// <summary>Whether zones go anywhere: Tracy, or profile scopes while something records them.</summary>
	public static bool Enabled => Tracy || Sandbox.Diagnostics.Profiler.ScopesActive;

	// A source location per zone name and colour, made once: Tracy keeps the pointer
	static readonly ConcurrentDictionary<(IntPtr Name, uint Color), IntPtr> locations = new();
	static readonly IntPtr Function = Marshal.StringToCoTaskMemUTF8( "s&box" );

	[ThreadStatic] static Stack<ZoneContext> open;

	// A profile scope per zone name, made once; and each thread's open scopes' tokens, 0 for one begun while nothing profiled
	static readonly ConcurrentDictionary<IntPtr, Sandbox.Diagnostics.ProfileScope> scopes = new();
	[ThreadStatic] static Stack<ulong> openScopes;

	static ProfilerZones()
	{
		if ( !CommandLine.HasSwitch( "-tracy" ) ) return;

		// Loading the client starts it
		// Next to the engine's native libraries (the game), or a folder up from bin/managed (the labs)
		var (folder, file) = OperatingSystem.IsWindows() ? ("win64", "TracyClient.dll") : ("linuxsteamrt64", "libTracyClient.so");
		var path = System.IO.Path.Combine( AppContext.BaseDirectory, NetCore.NativeDllPath, file );
		var labPath = System.IO.Path.Combine( AppContext.BaseDirectory, "..", folder, file );
		if ( !NativeLibrary.TryLoad( path, out var client ) && !NativeLibrary.TryLoad( labPath, out client ) && !NativeLibrary.TryLoad( file, out client ) )
		{
			Log.Warning( $"-tracy: no {file} at {path}" );
			return;
		}

		zoneBegin = (delegate* unmanaged< SourceLocation*, int, ZoneContext >)NativeLibrary.GetExport( client, "___tracy_emit_zone_begin" );
		zoneEnd = (delegate* unmanaged< ZoneContext, void >)NativeLibrary.GetExport( client, "___tracy_emit_zone_end" );
		frameMark = (delegate* unmanaged< IntPtr, void >)NativeLibrary.GetExport( client, "___tracy_emit_frame_mark" );
		Tracy = true;
	}

	/// <summary>Open a zone on this thread: a UTF-8 name that lives as long as the process, and an RGBA colour.</summary>
	public static void Begin( IntPtr name, uint color, string data = null, string file = null, int line = 0, string function = null )
	{
		if ( !Tracy )
		{
			var token = Sandbox.Diagnostics.Profiler.ScopesActive
				? scopes.GetOrAdd( name, static name => new Sandbox.Diagnostics.ProfileScope( Marshal.PtrToStringUTF8( name ), "", 0 ) ).BeginToken()
				: 0;
			(openScopes ??= new()).Push( token );
			return;
		}

		var location = locations.GetOrAdd( (name, color), static key =>
		{
			var made = (SourceLocation*)NativeMemory.AllocZeroed( (nuint)sizeof( SourceLocation ) );
			*made = new SourceLocation { Name = key.Name, Function = Function, File = Function, Color = key.Color >> 8 };
			return (IntPtr)made;
		} );

		(open ??= new()).Push( zoneBegin( (SourceLocation*)location, 1 ) );
	}

	/// <summary>Close the zone <see cref="Begin"/> opened on this thread.</summary>
	public static void End()
	{
		if ( !Tracy )
		{
			if ( openScopes is { Count: > 0 } ) Sandbox.Diagnostics.ProfileScope.End( openScopes.Pop() );
			return;
		}

		if ( open is { Count: > 0 } ) zoneEnd( open.Pop() );
	}

	/// <summary>The end of an engine frame, Tracy's frame mark.</summary>
	public static void FrameMark()
	{
		if ( Tracy ) frameMark( IntPtr.Zero );
	}
}
