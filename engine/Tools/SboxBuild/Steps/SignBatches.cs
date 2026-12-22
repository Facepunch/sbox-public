using System;
using System.Collections.Generic;

namespace Facepunch.Steps;

/// <summary>
/// Splits the files <see cref="SignBinaries"/> signs into command lines Windows can start: a process's command line holds at
/// most <see cref="CommandLineLimit"/> characters, and the paths of every binary in game/ (the .NET runtime in bin/dotnet
/// alone is about 200 files) are longer than that.
/// </summary>
internal static class SignBatches
{
	/// <summary>Characters in a command line, the executable's quoted path and the terminating null included (CreateProcess).</summary>
	internal const int CommandLineLimit = 32_767;

	/// <summary>
	/// The longest file arguments a command line starting <paramref name="executable"/> <paramref name="options"/> has room for,
	/// with a margin for quoting.
	/// </summary>
	internal static int ArgumentRoom( string executable, string options ) => CommandLineLimit - 1 - (executable.Length + 3) - (options.Length + 1) - 64;

	/// <summary>Files as space separated, quoted arguments.</summary>
	internal static string Arguments( IEnumerable<string> files ) => string.Join( " ", Quoted( files ) );

	static IEnumerable<string> Quoted( IEnumerable<string> files )
	{
		foreach ( var file in files ) yield return $"\"{file}\"";
	}

	/// <summary>
	/// <paramref name="files"/> in order, in batches whose <see cref="Arguments"/> are at most <paramref name="room"/> characters.
	/// Throws when one file alone doesn't fit.
	/// </summary>
	internal static List<List<string>> Split( IEnumerable<string> files, int room )
	{
		var batches = new List<List<string>>();
		List<string> current = null;
		var length = 0;

		foreach ( var file in files )
		{
			var argument = file.Length + 2;
			if ( argument > room )
				throw new ArgumentException( $"{file} is too long for a command line on its own" );

			if ( current is null || length + 1 + argument > room )
			{
				current = new List<string>();
				batches.Add( current );
				length = argument;
			}
			else
			{
				length += 1 + argument;
			}

			current.Add( file );
		}

		return batches;
	}
}
