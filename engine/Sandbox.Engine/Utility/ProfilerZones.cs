using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Sandbox.Utility;

/// <summary>
/// Borealis's profiler zones as profile scopes (<see cref="Sandbox.Diagnostics.ProfileScope"/>), while something records them.
/// </summary>
internal static class ProfilerZones
{
	// A profile scope per zone name, made once; and each thread's open scopes' tokens, 0 for one begun while nothing profiled
	static readonly ConcurrentDictionary<IntPtr, Sandbox.Diagnostics.ProfileScope> scopes = new();
	[ThreadStatic] static Stack<ulong> openScopes;

	/// <summary>Open a zone on this thread: a UTF-8 name that lives as long as the process.</summary>
	public static void Begin( IntPtr name )
	{
		var token = Sandbox.Diagnostics.Profiler.ScopesActive
			? scopes.GetOrAdd( name, static name => new Sandbox.Diagnostics.ProfileScope( Marshal.PtrToStringUTF8( name ), "", 0 ) ).BeginToken()
			: 0;
		(openScopes ??= new()).Push( token );
	}

	/// <summary>Close the zone <see cref="Begin"/> opened on this thread.</summary>
	public static void End()
	{
		if ( openScopes is { Count: > 0 } ) Sandbox.Diagnostics.ProfileScope.End( openScopes.Pop() );
	}
}
