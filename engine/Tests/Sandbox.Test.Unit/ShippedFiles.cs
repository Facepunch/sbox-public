using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

/// <summary>
/// Overlap small file reads on Windows. Deliver results and read errors to the
/// test thread in input order so the first failing file is always identified.
/// </summary>
internal static class ShippedFiles
{
	internal static IEnumerable<(string File, T Data)> Read<T>( IEnumerable<string> paths, Func<string, T> read )
	{
		// Throwing inside PLINQ would interrupt earlier results with an AggregateException.
		(string File, T Data, Exception Error) ReadOne( string path )
		{
			try { return (path, read( path ), null); }
			catch ( Exception ex ) { return (path, default, ex); }
		}

		var results = OperatingSystem.IsWindows()
			? paths.AsParallel().AsOrdered().WithDegreeOfParallelism( 4 ).Select( ReadOne )
			: paths.Select( ReadOne );

		foreach ( var (file, data, error) in results )
		{
			if ( error is not null )
				throw new IOException( $"Failed to read {file}: {error.Message}", error );

			yield return (file, data);
		}
	}
}
