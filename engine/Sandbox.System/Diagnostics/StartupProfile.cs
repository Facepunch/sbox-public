using System.Diagnostics;

namespace Sandbox;

/// <summary>Opt-in startup diagnostics. Keep sampling overhead out of ordinary launches.</summary>
internal static class StartupProfile
{
	internal static Func<string> GpuMemory;
	internal static readonly bool Enabled = Environment.GetEnvironmentVariable( "SBOX_STARTUP_PROFILE" ) == "1";

	internal static Scope Measure( string name, bool active = true ) => new( name, active );

	internal readonly struct Scope( string name, bool active ) : IDisposable
	{
		readonly long started = Enabled && active ? Stopwatch.GetTimestamp() : 0;
		public void Dispose()
		{
			if ( started != 0 ) Log.Info( $"Startup detail: {name}: {Stopwatch.GetElapsedTime( started ).TotalMilliseconds:0.0}ms" );
		}
	}

	internal static void Memory( string name )
	{
		if ( !Enabled ) return;
		using var process = Process.GetCurrentProcess();
		var gc = GC.GetGCMemoryInfo();
		Log.Info( $"Startup memory ({name}): working set {process.WorkingSet64 >> 20} MiB, private {process.PrivateMemorySize64 >> 20} MiB, managed allocated {GC.GetTotalMemory( false ) >> 20} MiB, GC committed {gc.TotalCommittedBytes >> 20} MiB, GC heap {gc.HeapSizeBytes >> 20} MiB, GC fragmented {gc.FragmentedBytes >> 20} MiB" );
		if ( GpuMemory?.Invoke() is { } memory ) Log.Info( $"Startup GPU memory ({name}): {memory}" );
	}
}
