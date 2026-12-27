using System.IO;
using System.Threading;
using Borealis.Backend;
using Borealis.Slang;

namespace Sandbox.Engine.Shaders;

/// <summary>
/// Slang source given to <see cref="Shader.CompileAsync(string, string, CancellationToken)"/> and its overloads (a surface, a
/// raw module or a pass module), or the standalone module a VFX <c>.shader</c> makes. It's written into the cache folder as
/// <c>compiled/name.shader</c> and compiled offline there into its SLGC
/// <c>name.shader_c</c>, as the editor compiles a project's (<see cref="OfflineShaders"/>), so a compile error throws here,
/// and Borealis.Vulkan, which finds it under that name, reads the compile instead of compiling it again. Its materials name
/// it <c>compiled/name.shader</c>.
/// </summary>
internal static partial class GameShaders
{
	/// <summary>
	/// Whether <paramref name="source"/> is Slang rather than vfx's <c>.shader</c>, told by content as everywhere else
	/// (<see cref="ShaderFormat.IsVfxSource"/>): anything that isn't a VFX source. Blank text is neither, and goes to the converter.
	/// </summary>
	internal static bool IsSlang( string source ) =>
		!string.IsNullOrWhiteSpace( source ) && !ShaderFormat.IsVfxSource( source );

	static readonly HashSet<string> slangLinks = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>The links <see cref="CompileSlang"/> made onto GAME go, as the game closes.</summary>
	static void RemoveSlangLinks()
	{
		foreach ( var link in slangLinks ) NativeEngine.FullFileSystem.RemoveSymLink( link, "GAME" );
		slangLinks.Clear();
	}

	/// <summary>The folder the cache's Slang shaders are found in by name (<c>compiled/name.shader</c>), for Borealis.Vulkan's content.</summary>
	internal static string SlangFolder => CacheFolder;

	/// <summary>
	/// Compile Slang <paramref name="source"/> as <paramref name="relativePath"/> (<c>effects/water.shader</c>), with
	/// <paramref name="siblings"/> (files beside it it imports, by path relative to its folder) written beside it.
	/// </summary>
	static async Task<Shader> CompileSlang( string relativePath, string source, IReadOnlyList<(string Name, byte[] Data)> siblings, CancellationToken token )
	{
		ThreadSafe.AssertIsMainThread();
		var resourceName = (ResourcePrefix + relativePath.WithExtension( "shader" )).ToLowerInvariant();
		var slangPath = Path.Combine( CacheFolder, resourceName );

		var folder = Path.GetDirectoryName( slangPath );
		var files = siblings.Select( s => Path.GetFullPath( s.Name, folder ) ).Append( Path.GetFullPath( slangPath ) ).ToList();

		var compiled = await Gated( files, token, async cancel =>
		{
			// A compiled file of another kind from an older engine goes, so the Slang compile is what the name finds
			Directory.CreateDirectory( folder );
			if ( File.Exists( slangPath + "_c" ) && !ShaderFormat.IsSlangCompiledFile( slangPath + "_c" ) ) File.Delete( slangPath + "_c" );
			var wrote = await WriteSlangSources( slangPath, source, siblings, cancel );

			var errors = new List<string>();
			var game = Path.GetFullPath( EngineFileSystem.Root.GetFullPath( "/" ) );
			OfflineResult result;
			try
			{
				void Report( string message ) { lock ( errors ) errors.Add( message.Replace( slangPath, relativePath ) ); }
				result = await Task.Run( () => OfflineShaders.CompileForGameCodeAsync( game, slangPath, Report ), cancel );
			}
			catch ( Exception e ) when ( e is not OperationCanceledException )
			{
				throw new ShaderCompileException( relativePath, [e.Message] );
			}

			// Nothing watches this folder: what was looked for in it and not found (Borealis.Vulkan's shaders) looks again, when a
			// source was written or the compile wrote its output (a failed one writes what did compile); an up-to-date compile
			// of the same text writes nothing, and nothing looks again
			if ( wrote || result is OfflineResult.Compiled or OfflineResult.Failed ) BaseFileSystem.Wrote( slangPath + "_c" );

			if ( result == OfflineResult.Skipped ) throw new ShaderCompileException( relativePath, ["Slang source that declares no surface (a struct implementing ISurface), raw module or pass module"] );
			if ( result == OfflineResult.Failed ) throw new ShaderCompileException( relativePath, errors.Count > 0 ? errors : ["Didn't compile"] );
			return true;
		} );

		if ( !compiled || !Graphics.IsAvailable ) return null;

		// The .shader on GAME too, so native's material system reads it as Slang (a shader a module describes), not a missing one
		if ( slangLinks.Add( resourceName ) ) NativeEngine.FullFileSystem.AddSymLink( resourceName, "GAME", slangPath );
		return Shader.Load( resourceName );
	}

	/// <summary>
	/// Write a Slang shader's <paramref name="source"/> to <paramref name="slangPath"/> and its <paramref name="siblings"/>
	/// beside it, each only where it differs from what's there (unchanged text isn't written again: its compile beside it
	/// stays current); whether anything was written.
	/// </summary>
	internal static async Task<bool> WriteSlangSources( string slangPath, string source, IReadOnlyList<(string Name, byte[] Data)> siblings, CancellationToken cancel )
	{
		var folder = Path.GetDirectoryName( slangPath );
		var wrote = false;
		foreach ( var (name, data) in siblings )
		{
			var file = Path.Combine( folder, name );
			Directory.CreateDirectory( Path.GetDirectoryName( file ) );
			if ( File.Exists( file ) && File.ReadAllBytes( file ).AsSpan().SequenceEqual( data ) ) continue;
			await File.WriteAllBytesAsync( file, data, cancel );
			wrote = true;
		}

		if ( File.Exists( slangPath ) && await File.ReadAllTextAsync( slangPath, cancel ) == source ) return wrote;
		await File.WriteAllTextAsync( slangPath, source, cancel );
		return true;
	}

	/// <summary>The Slang files beside <paramref name="relativePath"/> in <paramref name="fileSystem"/>, and under its folder, for its imports.</summary>
	static List<(string Name, byte[] Data)> SlangSiblings( BaseFileSystem fileSystem, string relativePath )
	{
		var folder = (Path.GetDirectoryName( relativePath ) ?? "").Replace( '\\', '/' );
		var siblings = new List<(string, byte[])>();
		foreach ( var file in fileSystem.FindFile( folder, "*", recursive: true ) )
		{
			var name = file.Replace( '\\', '/' );
			var path = folder.Length > 0 ? $"{folder}/{name}" : name;
			if ( string.Equals( path, relativePath, StringComparison.OrdinalIgnoreCase ) ) continue;
			// A .shader beside it is Slang or vfx, told by content: only a Slang one can be imported (as a .slang can)
			var shader = name.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase );
			if ( !shader && !name.EndsWith( ".slang", StringComparison.OrdinalIgnoreCase ) && !name.EndsWith( ".slangh", StringComparison.OrdinalIgnoreCase ) ) continue;
			var data = fileSystem.ReadAllBytes( path ).ToArray();
			if ( shader && !IsSlang( System.Text.Encoding.UTF8.GetString( data ) ) ) continue;
			siblings.Add( (name, data) );
		}

		return siblings;
	}
}
