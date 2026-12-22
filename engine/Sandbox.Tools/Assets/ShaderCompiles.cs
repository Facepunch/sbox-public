using Sandbox.Engine.Shaders;
using System;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;

namespace Editor;

/// <summary>
/// Compiles a shader when it's saved, or asked for (<c>compile.shader</c>), one after another; saving the one compiling
/// starts it again. Their progress and errors are in <see cref="AssetCompiles"/>.
/// </summary>
internal static class ShaderCompiles
{
	static readonly List<string> queue = [];
	static string compiling;
	static CancellationTokenSource cancel;
	static bool draining;
	static int completed;

	static int Pending => queue.Count + (compiling is null ? 0 : 1);

	[Event( "content.changed" )]
	static void OnContentChanged( string filename )
	{
		// todo if a hlsl changed we could look at what files include it and recompile those
		// that would be genuinely useful

		//
		// Garry: at some point in the future we could run just this, which enables dynamic
		//		  compiling, and then it'll only recompile the shader that have changed.
		//
		//		  Or we could query the game and ask what materials are loaded and find out
		//		  which combos are being used. Then somehow restrict the actual compile to just
		//		  those combos. This would make iteration a ton faster. That is probably our
		//		  best bet. That would kick ass. Lets do that. Fuck dynamic compiling.
		//
		// ConsoleSystem.Run( $"mat_reloadshaders {shaderName}" );

		var shader = filename.Trim( '/' );

		// A deleted shader takes its errors with it
		if ( IsShader( shader ) && !FileSystem.Mounted.FileExists( shader ) )
			AssetCompiles.Forget( x => x.Shader && !System.IO.File.Exists( x.Path ) );

		Compile( shader );
	}

	[Event( "compile.shader" )]
	static void Compile( string shader )
	{
		if ( !IsShader( shader ) || !FileSystem.Mounted.FileExists( shader ) ) return;
		if ( queue.Contains( shader, StringComparer.OrdinalIgnoreCase ) ) return;

		queue.Add( shader );

		if ( string.Equals( compiling, shader, StringComparison.OrdinalIgnoreCase ) )
			cancel?.Cancel();

		if ( !draining )
		{
			completed = 0;
			_ = Drain();
		}

		AssetCompiles.ShadersQueued( (completed, completed + Pending) );
	}

	static bool IsShader( string path ) => path.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// Compile queued shaders one by one
	/// </summary>
	static async Task Drain()
	{
		draining = true;

		try
		{
			await Task.Yield();

			if ( queue.Count > 1 )
				Log.Info( $"Compiling {queue.Count} shaders.." );

			while ( queue.Count > 0 )
			{
				var shader = queue[0];
				queue.RemoveAt( 0 );

				// Deleted while it waited
				if ( !FileSystem.Mounted.FileExists( shader ) ) continue;

				compiling = shader;
				cancel = new CancellationTokenSource();
				var path = FileSystem.Mounted.GetFullPath( shader );
				AssetCompiles.Started( path, shader: true );

				try
				{
					var result = await Compile( shader, completed + 1, completed + Pending, cancel.Token );
					var (error, problems) = Errors( result );
					completed++;
					AssetCompiles.Finished( path, error, problems, shader: true );
				}
				catch ( OperationCanceledException )
				{
					// Saved again while it compiled, so it's queued again
					Log.Info( $"Shader file was updated while in queue: {shader}" );
				}
				catch ( Exception e )
				{
					Log.Error( e, $"Failed to compile {shader}" );
					completed++;
					AssetCompiles.Finished( path, e.Message, shader: true );
				}
				finally
				{
					compiling = null;
					cancel.Dispose();
					cancel = null;
					AssetCompiles.ShadersQueued( (completed, completed + Pending) );
				}
			}
		}
		catch ( Exception e )
		{
			Log.Error( e, "Shader compile queue failed" );
		}
		finally
		{
			compiling = null;
			cancel = null;
			draining = false;
			AssetCompiles.ShadersQueued( null );
		}
	}

	static async Task<ShaderCompile.Results> Compile( string file, int index, int total, CancellationToken token )
	{
		Log.Info( total > 1 ? $"Compiling: {file} ({index}/{total})" : $"Compiling: {file}" );
		var sw = Stopwatch.StartNew();

		var options = new ShaderCompileOptions
		{
			ConsoleOutput = false,
			ForceRecompile = true
		};

		var t = await EditorUtility.CompileShader( file, options, token );
		int combos = 0;
		foreach ( var program in t.Programs )
		{
			combos += program.ComboCount;

			if ( program.Output is not null )
			{
				foreach ( var line in program.Output )
				{
					Log.Warning( line );
				}
			}
		}

		if ( !t.Success )
		{
			Log.Warning( $"Shader compile failed after {sw.Elapsed.TotalMilliseconds:0.00}ms" );
		}
		else
		{
			Log.Info( $"Done {combos} combos in {sw.Elapsed.TotalMilliseconds:0.00}ms" );
		}

		return t;
	}

	/// <summary>
	/// A shader that failed to compile elsewhere: at startup, which compiles those that are out of date.
	/// </summary>
	public static void Failed( string path, ShaderCompile.Results result )
	{
		var (error, problems) = Errors( result );
		AssetCompiles.Finished( path, error, problems, shader: true );
	}

	/// <summary>
	/// A shader the project's compile compiled, or failed to (<see cref="GameSlangShaders"/>): what its compile logged.
	/// </summary>
	public static void Finished( string path, bool success, IReadOnlyList<string> log )
	{
		var (error, problems) = success ? (null, null) : Errors( log );
		AssetCompiles.Finished( path, error, problems, shader: true );
	}

	/// <summary>
	/// What a failed compile logged, and where the errors it found are. Null if it compiled.
	/// </summary>
	static (string Error, List<AssetCompiles.Problem> Problems) Errors( ShaderCompile.Results result )
	{
		if ( result.Success ) return (null, null);

		// Nothing compiled if it couldn't be read, and the reason is in the log
		if ( result.Programs.Count == 0 ) return ("Couldn't read the shader, check its blocks and includes", null);

		return Errors( result.Programs.Where( x => !x.Success ).SelectMany( x => x.Output ?? [] ) );
	}

	/// <summary>
	/// What a failed compile logged, and where the errors in it are.
	/// </summary>
	static (string Error, List<AssetCompiles.Problem> Problems) Errors( IEnumerable<string> output )
	{
		// Kept as written: the marker under an error lines up with the code above it
		var log = output.Select( x => x.TrimEnd() ).Where( x => x.Length > 0 ).ToList();
		if ( log.Count == 0 ) return ("Failed to compile, see the console", null);

		var problems = new List<AssetCompiles.Problem>();
		string error = null;
		foreach ( var line in log.Select( x => x.Trim() ) )
		{
			if ( ErrorLine.Match( line ) is { Success: true } inline )
			{
				problems.Add( new( inline.Groups["file"].Value, int.Parse( inline.Groups["line"].Value ), inline.Groups["message"].Value ) );
				error = null;
			}
			else if ( ErrorHeader.Match( line ) is { Success: true } header )
			{
				error = header.Groups["message"].Value;
			}
			else if ( error is not null && ErrorLocation.Match( line ) is { Success: true } location )
			{
				problems.Add( new( location.Groups["file"].Value, int.Parse( location.Groups["line"].Value ), error ) );
			}
			else if ( error is not null && problems.Count > 0 && ErrorMarker.Match( line ) is { Success: true } marker )
			{
				// The note under the code says it best: "undefined identifier 'x'" rather than "undefined identifier"
				problems[^1] = problems[^1] with { Message = marker.Groups["message"].Value.TrimEnd( '.' ) };
				error = null;
			}
		}

		return (string.Join( '\n', log ), [.. problems.Distinct()]);
	}

	/// <summary>
	/// An error and where it is on one line, as older Slang ("file(line): error 30015: message") and the preprocessor
	/// ("file:line:column: error: message") write them.
	/// </summary>
	static readonly Regex ErrorLine = new( @"^(?<file>.+?)(?:\((?<line>\d+)(?:,\s*\d+)?\)|:(?<line>\d+)(?::\d+)?):\s*(?:fatal\s+)?error\b[^:]*:\s*(?<message>.+)$" );

	/// <summary>
	/// Slang's error, then where it is and the code with a note under it:
	/// "error[E30015]: undefined identifier", "--> file:97:47", "97 | code", "|    ^^^^ undefined identifier 'x'."
	/// </summary>
	static readonly Regex ErrorHeader = new( @"^(?:fatal\s+)?error\[\w+\]:\s*(?<message>.+)$" );
	static readonly Regex ErrorLocation = new( @"^-->\s*(?<file>.+?):(?<line>\d+)(?::\d+)?$" );
	static readonly Regex ErrorMarker = new( @"^\|\s*\^+\s*(?<message>.+)$" );
}
