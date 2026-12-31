using Sandbox.AssetCompiler;
using System;
using System.Collections.Concurrent;

namespace Editor;

/// <summary>
/// Every compiler this process has: the engine's (<see cref="CompilerSet"/>), with the game resources and the
/// <see cref="Sandbox.Resources.ResourceCompiler"/>s that the editor's and projects' code has.
/// </summary>
internal sealed class AssetCompilers : ICompileHost
{
	static readonly AssetCompilers instance = new();

	/// <summary>The content folders compiles find files in, which change as projects and packages are mounted.</summary>
	public static ContentMounts Mounts { get; set; } = new( [] );

	/// <summary>For compiling one asset by itself, as the editor does.</summary>
	public static CompileOptions Options => new() { Mounts = Mounts, Host = instance, KeepCurrentChildren = true };

	/// <summary>
	/// Compiles an asset to disk where it is, and first the assets it reads the compiled files of. Only what's out of date,
	/// unless forced. False if it failed, which is logged.
	/// </summary>
	public static BuildOutcome Compile( string path, byte[] input = null, bool force = false, bool children = false )
	{
		var builder = new AssetBuilder( Options with { KeepCurrentChildren = !children } );
		var outcome = builder.Build( path, input, force );
		LogMessages( builder.Messages );
		return outcome;
	}

	/// <summary>
	/// Compiles data as the asset at a path, without writing it. Its compiled file is last, after the ones it made for
	/// itself. Null if it failed, which is logged.
	/// </summary>
	public static IReadOnlyList<CompiledOutput> CompileInMemory( string path, byte[] input )
	{
		var session = new CompileSession( Options );
		var compiled = session.Compile( path, input );
		LogMessages( session.Messages );
		if ( !compiled || session.Outputs.Count == 0 ) return null;

		// Generated resources are named by what they're made from, so writing them changes nothing that's saved, and textures
		// are only loaded from files
		foreach ( var child in session.Outputs.SkipLast( 1 ).Where( x => x.Mod == "transient" ) )
			AssetBuilder.WriteFile( Mounts.Mounts.Last( x => x.Mod == child.Mod ).Path + child.Path, child.Data );
		return session.Outputs;
	}

	public static void LogMessages( IEnumerable<CompileMessage> messages )
	{
		foreach ( var message in messages )
		{
			var text = message.Node is null ? $"{message.Source}: {message.Text}" : $"{message.Source} ({message.Node}): {message.Text}";
			if ( message.Severity == CompileSeverity.Error ) Log.Error( text );
			else Log.Warning( text );
		}
	}

	// By extension. The type library they come from changes on the main thread, and compiles run on others
	static readonly ConcurrentDictionary<string, TypeCompiler> compilers = new( StringComparer.OrdinalIgnoreCase );

	[EditorEvent.Hotload]
	static void CodeChanged() => compilers.Clear();

	public TypeCompiler Find( string extension ) => compilers.GetOrAdd( extension, static x => ContentCompilerHost.OnMainThread( () =>
		string.Equals( x, "vmat", StringComparison.OrdinalIgnoreCase ) ? new CodeCompiler( "CompileMaterial", x, [] )
		: AssetSystem.IsManagedType( x ) ? new CodeCompiler( "ManagedResourceCompiler", x, [("Sbox Data Compiler Version", 1)] )
		: null ) );

	public bool Compile( CompileContext context ) => ContentCompilerHost.CompileOnMainThread( () => AssetSystem.ManagedCompile( context ) );

	public uint? Fingerprint( string compiler, string name, uint data ) => compiler switch
	{
		SlangMaterialCompiler.ShaderSpecial => SlangMaterialCompiler.ShaderFingerprint( data, name ),
		"ManagedResourceCompiler" when name == "Sbox Data Compiler Version" => 1,
		_ => null,
	};

	public GameDataClass FindGameData( string name ) => GameData.FindClass( name )?.ToGameData();

	/// <summary>A type that <see cref="ICompileHost.Compile"/> compiles all of.</summary>
	sealed class CodeCompiler( string identifier, string extension, IReadOnlyList<(string Name, uint Version)> versions ) : TypeCompiler
	{
		public override string Identifier => identifier;
		public override string Extension => extension.ToLowerInvariant();
		public override IReadOnlyList<(string Name, uint Version)> Versions => versions;
		public override void Compile( CompileContext context ) => throw new CompileException( $"Its compiler didn't compile it" );
	}
}
