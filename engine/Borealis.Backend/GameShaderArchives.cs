using Borealis.Shaders;
using Borealis.ShaderRuntime;
using Borealis.Slang;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Borealis.Backend;

internal sealed class PackageShaderException( string message ) : IOException( message );

/// <summary>Loads cooked shaders. Format 7 stores the same SPIR-V in compiler cache tables.</summary>
internal static class GameShaderArchives
{
	// build-mount ships these with the client. Only downloaded content needs the package conversion fallback.
	internal static bool IsShippedMount( string game, string path ) =>
		path is not null && Path.IsPathFullyQualified( path ) && Path.GetFullPath( path ).StartsWith(
			Path.Combine( Path.GetFullPath( game ), "mounts" ) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase );

	internal static T Load<T>( string path, Func<string, T> read, Func<string> gameFolder, string cacheFolder = null )
	{
		try
		{
			return read( path );
		}
		catch ( ShaderVersionException mismatch )
		{
			if ( mismatch.ArchiveVersion != 7 || ShaderFile.Compatibility( 4 ) != ShaderLoadAction.Load )
				throw new PackageShaderException( mismatch.Message );

			return read( RepackVersionSeven( path, gameFolder(), cacheFolder ) );
		}
	}

	static string RepackVersionSeven( string path, string game, string cacheFolder )
	{
		var bytes = File.ReadAllBytes( path );
		if ( bytes.Length < 8 || BinaryPrimitives.ReadInt32LittleEndian( bytes.AsSpan( 4 ) ) != 7 )
			throw new InvalidDataException( $"{path}: shader archive changed while loading." );

		var key = $"abi{ShaderFile.AbiVersion}-{Convert.ToHexStringLower( SHA256.HashData( bytes ) )}";
		var folder = Path.Combine( cacheFolder ?? Path.Combine( game, ".source2", "shader-upgrades" ), key );

		// Concurrent readers share one snapshot, its local includes and the repacked tables.
		var identity = Path.GetFullPath( folder );
		if ( OperatingSystem.IsWindows() ) identity = identity.ToUpperInvariant();
		using var buildLock = new Mutex( false, "sbox-shader-upgrade-" + Convert.ToHexString( SHA256.HashData( Encoding.UTF8.GetBytes( identity ) ) ) );
		try { buildLock.WaitOne(); }
		catch ( AbandonedMutexException ) { } // We own it now; validate anything the previous client left.
		try { return RepackLocked( path, bytes, folder, game ); }
		finally { buildLock.ReleaseMutex(); }
	}

	static string RepackLocked( string original, byte[] bytes, string folder, string game )
	{
		var output = Path.Combine( folder, "runtime.shader_c" );
		if ( File.Exists( output ) )
		{
			try
			{
				PrecompiledShaderArchive.Load( output );
				return output;
			}
			catch ( Exception error ) when ( error is InvalidDataException or ShaderVersionException )
			{
				// Recreate damaged tables from the shipped SPIR-V.
			}
		}
		// SourceOf reads this immutable snapshot, so a package update cannot mix one archive's key with another's source.
		var snapshot = Path.Combine( folder, "original", Path.GetFileName( original ) );
		OfflineShaders.WriteAtomic( snapshot, bytes );
		var source = SlangOutput.SourceOf( snapshot, Path.Combine( folder, "source" ), out var problem );
		if ( source is null ) throw new InvalidDataException( $"{original}: cannot read format 7 declarations ({problem})." );
		var shaders = Path.Combine( game, "core", "shaders" );
		var archive = SlangOutput.At( snapshot );
		Repack( archive, source, output, shaders );
		PrecompiledShaderArchive.Load( output );
		return output;
	}

	// SLGC 7 stored a compiler cache instead of resolved runtime tables. Borealis shipped it with ABI 4.
	// Reconstruct the tables using the archive's own keys, reflection and code, without a compiler session.
	static void Repack( SlangOutput archive, string source, string output, string shaders )
	{
		if ( archive?.Producer is null )
			throw new InvalidDataException( $"{source}: incomplete or incompatible SLGC 7 shader." );
		var bundle = new ShaderSourceBundle { ApiLevel = archive.ApiLevel, Files = archive.Sources };
		var text = archive.Sources[0].Text;
		var declaration = ShaderDeclaration.Parse( text );
		if ( declaration.Kind == ShaderModuleKind.Pass )
		{
			var module = PassModule.FromArchive( source, text, [shaders], null, pass: true );
			if ( archive.DeclarationsOf( text ) is { } declarations ) module.ReadDeclarations( declarations );
			CompiledPassStage Stage( PassModule stage, StageKind kind, IReadOnlyDictionary<string, int> values )
			{
				// SLGC 7 enumerated only this stage's combos. Mode settings consumed solely by
				// another stage were never part of this entry's key.
				var names = stage.Combos( kind ).Select( c => c.Name ).ToHashSet( StringComparer.Ordinal );
				names.Add( PassModules.NoVertexWaves );
				values = values.Where( v => names.Contains( v.Key ) ).ToDictionary( v => v.Key, v => v.Value );
				var compiled = archive.ReadStage( stage, kind, values );
				if ( compiled is not null || kind != StageKind.Vertex || !values.ContainsKey( PassModules.NoVertexWaves ) ) return compiled;
				// The old cooker normally emitted one vertex form. Share it only when it needs no subgroup operations.
				var normal = new Dictionary<string, int>( values );
				normal.Remove( PassModules.NoVertexWaves );
				var vertex = archive.ReadStage( stage, kind, normal );
				return vertex is not null && !Spirv.UsesSubgroups( vertex.Stage.Spirv ) ? vertex : null;
			}
			PassModules.ExportPrecompiled( source, output, bundle, module,
				( stage, kind, values ) => System.Threading.Tasks.Task.FromResult( Stage( stage, kind, values ) ) ).GetAwaiter().GetResult();
			return;
		}
		var compiled = archive.ReadSurface( source, declaration.Kind == ShaderModuleKind.Raw ? ShaderTier.Raw : ShaderTier.Surface );
		var surface = PassModule.FromArchive( source, text, [shaders], compiled.Material );
		var runtime = SurfaceShaders.ExportPrecompiled( compiled, source, module: surface );
		OfflineShaders.WriteAtomic( output, PrecompiledShaderArchive.Write( new RuntimeShader { Name = Path.GetFileName( output ), Surface = runtime }, bundle ) );
	}

	internal static CompiledShader Surface( string path, Func<string> gameFolder )
	{
		var original = Path.GetFullPath( PrecompiledSurfaceShaders.PathOf( path ) );
		var shader = Load( original, PrecompiledSurfaceShaders.Load, gameFolder );
		if ( shader is null || shader.Dependencies.Contains( original, StringComparer.OrdinalIgnoreCase ) ) return shader;
		// Material identity and invalidation follow the mounted resource, even when its executable lives in the cache.
		return new CompiledShader
		{
			Name = shader.Name,
			Tier = shader.Tier,
			Path = original[..^2],
			Material = shader.Material,
			Passes = shader.Passes,
			Hooks = shader.Hooks,
			GpuDrivenError = shader.GpuDrivenError,
			Metadata = shader.Metadata,
			Dependencies = [original],
			FromCache = true,
			Offline = true
		};
	}
}
