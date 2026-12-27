using System.IO;
using System.Threading;
using Borealis.Slang;

namespace Sandbox.Engine.Shaders;

/// <summary>
/// Compiles shaders for game code, behind <see cref="Shader.CompileAsync(string, string, CancellationToken)"/> and
/// <see cref="Shader.CompileFileAsync(BaseFileSystem, string, CancellationToken)"/>.
///
/// The source is copied, with the game's own includes expanded, into a cache folder game code can't write to, and
/// compiled there with Slang (<see cref="CompileSlang"/>). Games can write their Data folder, so a .shader_c compiled next to
/// the source could be swapped for anything before it loads. A VFX <c>.shader</c> is made into a standalone module first
/// (<see cref="PassConverter.ConvertStandalone"/>): there's no other compiler for it. The shaders are linked onto GAME under
/// <c>compiled/</c>, so they never shadow a packaged or core shader, and the links go when the game closes.
/// </summary>
internal static partial class GameShaders
{
	const string ResourcePrefix = "compiled/";

	static readonly SemaphoreSlim gate = new( 1, 1 );
	static readonly int maxCompiles = SlangCompiler.CompileThreads;
	static readonly SemaphoreSlim compiles = new( maxCompiles, maxCompiles );

	/// <summary>The files compiled since the game started, a compile that writes one again runs alone.</summary>
	static readonly HashSet<string> compiledFiles = new( StringComparer.OrdinalIgnoreCase );

	static CancellationTokenSource session = new();
	static bool clearedCache;
	static int anonymousCount;

	static string CacheFolder => EngineFileSystem.Root.GetFullPath( "/.source2/shadercache" );

	/// <summary>
	/// Source from a string goes through a memory filesystem, so it's validated, cached and cleaned up the same way.
	/// Nothing relative to it exists, its includes come from GAME.
	/// </summary>
	internal static async Task<Shader> CompileSource( string name, string source, CancellationToken token )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( name );
		ArgumentNullException.ThrowIfNull( source );

		var path = name.Replace( '\\', '/' ).TrimStart( '/' );

		if ( !path.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) )
			path += ".shader";

		if ( path.Split( '/' ).Contains( ".." ) )
			throw new ArgumentException( $"{name} can't use ..", nameof( name ) );

		var fileSystem = SourceFileSystem( path, source );

		try
		{
			return await Compile( fileSystem, path, token );
		}
		finally
		{
			fileSystem.Dispose();
		}
	}

	internal static async Task<Shader> Compile( BaseFileSystem fileSystem, string path, CancellationToken token )
	{
		ThreadSafe.AssertIsMainThread();
		ArgumentNullException.ThrowIfNull( fileSystem );
		ArgumentException.ThrowIfNullOrWhiteSpace( path );

		var relativePath = path.Replace( '\\', '/' ).TrimStart( '/' );

		// A .slang is a module other Slang imports, never compiled on its own
		if ( !relativePath.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) )
			throw new ArgumentException( $"{path} isn't a .shader file", nameof( path ) );

		if ( relativePath.Split( '/' ).Contains( ".." ) )
			throw new ArgumentException( $"{path} can't use ..", nameof( path ) );

		if ( !fileSystem.FileExists( relativePath ) )
			throw new FileNotFoundException( $"Couldn't find {path}", path );

		if ( !Application.IsEditor && (Mounting.MountUtility.IsMountPath( path ) ||
			Borealis.Backend.GameShaderArchives.IsShippedMount( EngineFileSystem.Root.GetFullPath( "/" ), fileSystem.GetFullPath( relativePath ) )) )
			throw new ShaderCompileException( path, ["Mount shaders must be precompiled with build-mount."] );

		// A .shader written in Slang compiles with Slang, with the Slang files beside it for its imports; a VFX one as the
		// standalone module it makes, its own includes expanded into it
		var text = fileSystem.ReadAllText( relativePath );
		if ( IsSlang( text ) )
			return await CompileSlang( relativePath, text, SlangSiblings( fileSystem, relativePath ), token );

		return await CompileSlang( relativePath, Converted( fileSystem, relativePath, path ), [], token );
	}

	/// <summary>
	/// A shader nothing else asks for by name, like an anonymous texture or material: compiled under an anonymous name of
	/// its own, which nothing else uses (a module's name is an identifier).
	/// </summary>
	internal static async Task<Shader> CompileAnonymous( string source, CancellationToken token )
	{
		ThreadSafe.AssertIsMainThread();
		ArgumentNullException.ThrowIfNull( source );

		if ( IsSlang( source ) )
			return await CompileSlang( $"anonymous/slang_{Interlocked.Increment( ref anonymousCount )}.shader", source, [], token );

		return await CompileSource( $"anonymous/{Interlocked.Increment( ref anonymousCount )}.shader", source, token );
	}

	/// <summary>
	/// The standalone module a VFX <c>.shader</c> makes (<see cref="PassConverter.ConvertStandalone"/>), with the game's own
	/// includes expanded into it (the compile reads only the engine's). Throws <see cref="ShaderCompileException"/> naming
	/// <paramref name="displayPath"/>, with the converter's reason, for one it doesn't convert.
	/// </summary>
	static string Converted( BaseFileSystem fileSystem, string relativePath, string displayPath )
	{
		var preprocessor = new ShaderPreprocessor( new ShaderPreprocessorOptions { ExpandIncludes = true, IgnoreCoreIncludes = true, FileSystem = fileSystem } );
		var text = preprocessor.Preprocess( fileSystem.ReadAllText( relativePath ), relativePath, relativePath, addHeader: false );

		if ( PassConverter.Refuse( text ) is { } why )
			throw new ShaderCompileException( displayPath, [$"This VFX shader can't be compiled: {why}"] );

		return PassConverter.ConvertStandalone( text, Path.GetFileNameWithoutExtension( relativePath ) );
	}

	static BaseFileSystem SourceFileSystem( string path, string source )
	{
		var fileSystem = FileSystem.CreateMemoryFileSystem();

		var folder = Path.GetDirectoryName( path );
		if ( !string.IsNullOrEmpty( folder ) )
			fileSystem.CreateDirectory( folder.Replace( '\\', '/' ) );

		fileSystem.WriteAllText( path, source );
		return fileSystem;
	}

	/// <summary>
	/// As many compiles at a time as Slang has threads, a compile only uses one for each of its stages. One that writes
	/// <paramref name="files"/> another could be reading runs alone. So does a game's first, the last game's can still be
	/// running. Stops when the game closes.
	/// </summary>
	static async Task<T> Gated<T>( IReadOnlyList<string> files, CancellationToken token, Func<CancellationToken, Task<T>> run )
	{
		using var cancel = CancellationTokenSource.CreateLinkedTokenSource( token, session.Token );
		var taken = 0;

		try
		{
			await gate.WaitAsync( cancel.Token );

			try
			{
				var first = compiledFiles.Count == 0;
				var written = files.Count( compiledFiles.Add );
				var wanted = first || written < files.Count ? maxCompiles : 1;
				for ( ; taken < wanted; taken++ ) await compiles.WaitAsync( cancel.Token );
			}
			finally
			{
				gate.Release();
			}

			// Whatever is left from the last run would load before it's compiled again
			if ( !clearedCache )
			{
				DeleteCache();
				clearedCache = true;
			}

			return await run( cancel.Token );
		}
		finally
		{
			if ( taken > 0 ) compiles.Release( taken );
		}
	}

	/// <summary>
	/// The game closed: stop its compiles and take its shaders off GAME
	/// </summary>
	internal static void Shutdown()
	{
		session.Cancel();
		session.Dispose();
		session = new();
		compiledFiles.Clear();

		RemoveSlangLinks();

		if ( clearedCache )
			DeleteCache();
	}

	static void DeleteCache()
	{
		try
		{
			if ( Directory.Exists( CacheFolder ) )
				Directory.Delete( CacheFolder, true );
		}
		catch ( IOException e )
		{
			Log.Warning( e, $"Couldn't clear {CacheFolder}" );
		}
	}
}
