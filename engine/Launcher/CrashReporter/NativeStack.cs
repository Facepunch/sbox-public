using Sandbox.Crash;
using System.Diagnostics;

namespace CrashReporter;

/// <summary>
/// Reads a crash's native stack in a process of its own. It takes dbghelp through whatever modules and symbols are on the
/// computer, and one it can't handle must not take the report down with it.
/// </summary>
static class NativeStack
{
	public const string Switch = "--native-stack";

	const string ResultPrefix = "stack:";
	static readonly TimeSpan Timeout = TimeSpan.FromSeconds( 15 );

	/// <summary>Empty if it couldn't be read.</summary>
	public static async Task<List<CrashFrame>> Read( byte[] minidump )
	{
		string? path = null;
		try
		{
			path = Path.GetTempFileName();
			await File.WriteAllBytesAsync( path, minidump );

			using var process = Process.Start( new ProcessStartInfo( Environment.ProcessPath!, [Switch, path] ) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true } )!;
			using var timeout = new CancellationTokenSource( Timeout );
			try
			{
				while ( await process.StandardOutput.ReadLineAsync( timeout.Token ) is { } line )
				{
					if ( line.StartsWith( ResultPrefix ) ) return CrashDetails.FromLine( line[ResultPrefix.Length..] )?.Frames ?? [];
					Console.WriteLine( line );
				}
				Console.WriteLine( "Reading the native stack ended without one" );
			}
			finally
			{
				if ( !process.HasExited ) process.Kill();
				await process.WaitForExitAsync();
			}
		}
		catch ( Exception e )
		{
			Console.WriteLine( $"Couldn't read the native stack: {e.Message}" );
		}
		finally
		{
			try { if ( path is not null ) File.Delete( path ); }
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { Console.WriteLine( $"Failed to delete {path}: {e.Message}" ); }
		}

		return [];
	}

	/// <summary>The other process: write the stack of a minidump to standard output.</summary>
	public static int Write( string path )
	{
		try
		{
			using var dump = CrashDump.Open( File.OpenRead( path ) );
			if ( dump is null ) return 1;

			Console.WriteLine( ResultPrefix + new CrashDetails { Frames = dump.ReadStack() }.ToLine() );
			return 0;
		}
		catch ( Exception e )
		{
			Console.WriteLine( $"Couldn't read the native stack: {e}" );
			return 1;
		}
	}
}
