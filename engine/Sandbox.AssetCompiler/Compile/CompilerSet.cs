using Sandbox.AssetCompiler.Animation;
using Sandbox.AssetCompiler.Models;
using Sandbox.AssetCompiler.Physics;
using Sandbox.AssetCompiler.Sounds;

namespace Sandbox.AssetCompiler;

/// <summary>Every compiler, by the files it takes.</summary>
public sealed class CompilerSet
{
	readonly Dictionary<string, TypeCompiler> byExtension = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, TypeCompiler> byIdentifier = new( StringComparer.OrdinalIgnoreCase );

	public static CompilerSet Default { get; } = new(
	[
		new GenericDataCompiler(), new ManifestCompiler(),
		new TextureCompiler(), new SoundCompiler(), new ModelCompiler(),
		new SkeletonCompiler(), new ClipCompiler(), new AnimGraphCompiler(),
	] );

	public CompilerSet( IEnumerable<TypeCompiler> compilers )
	{
		foreach ( var compiler in compilers )
		{
			byIdentifier.Add( compiler.Identifier, compiler );
			byExtension.Add( compiler.Extension, compiler );
			foreach ( var extension in compiler.SourceExtensions ) byExtension.Add( extension, compiler );
		}
	}

	/// <summary>The compiler for a source file, by its extension with or without the dot. Null if nothing compiles it.</summary>
	public TypeCompiler ForExtension( string extension ) => byExtension.GetValueOrDefault( extension?.TrimStart( '.' ) ?? "" );

	public TypeCompiler ForIdentifier( string identifier ) => byIdentifier.GetValueOrDefault( identifier ?? "" );

	/// <summary>What a special dependency comes to now, or null if nothing can say, so what has it is out of date.</summary>
	public uint? Fingerprint( string compiler, string name, uint data ) =>
		CompileSession.IsCompiledReadsMarker( compiler, name ) ? CompileSession.CompiledReadsVersion : ForIdentifier( compiler )?.Fingerprint( name, data );
}
