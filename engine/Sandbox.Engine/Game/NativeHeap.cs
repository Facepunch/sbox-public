using System.Runtime.InteropServices;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Gives back the C heap's free memory on Linux, where native code (Source 2's allocator included), the graphics driver and
/// the shader compiler all allocate from glibc's malloc. glibc keeps what's freed in its arenas: the driver's pipeline
/// compiles and a map's load free gigabytes there, and after Construct's load it holds 2.4 GB from the system with 0.9 GB
/// in use. <c>malloc_trim</c> hands the free pages back (1.3-1.4 GB on Construct, in 150-220 ms on a worker, with no
/// longer frames meanwhile on the A10). On Windows, menu startup and game close purge mimalloc's freed arena pages.
/// </summary>
internal static class NativeHeap
{
	[DllImport( "libc.so.6", EntryPoint = "malloc_trim" )]
	static extern int MallocTrim( nuint pad );

	static int trimming;

	/// <summary>Trim on a worker, unless a trim is already going.</summary>
	internal static void TrimLater( bool trimWindows = false )
	{
		if ( !OperatingSystem.IsLinux() && !(trimWindows && OperatingSystem.IsWindows()) ) return;
		if ( Interlocked.Exchange( ref trimming, 1 ) == 1 ) return;

		_ = Task.Run( () =>
		{
			try
			{
				if ( OperatingSystem.IsWindows() )
					NativeEngine.InteropMemory.ReleaseFreedMemory();
				else
					MallocTrim( 0 );
			}
			catch ( Exception e ) when ( e is DllNotFoundException or EntryPointNotFoundException )
			{
				// Not glibc: nothing to trim
			}
			finally
			{
				Volatile.Write( ref trimming, 0 );
			}
		} );
	}
}
