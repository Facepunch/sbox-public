using Borealis.Shaders;
using Borealis.ShaderRuntime;
using Borealis.Slang;
using System.Runtime.CompilerServices;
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

	internal static T Load<T>( string path, Func<string, T> read, Func<string> gameFolder, string cacheFolder = null, Func<PassModule, T> pass = null )
	{
		try
		{
			return read( path );
		}
		catch ( ShaderVersionException mismatch )
		{
			if ( mismatch.ArchiveVersion != 7 || ShaderFile.Compatibility( 4 ) != ShaderLoadAction.Load )
				throw new PackageShaderException( mismatch.Message );

			var archive = SlangOutput.OpenArchive( path );
			if ( archive?.Producer is null || archive.Sources.Count == 0 )
				throw new InvalidDataException( $"{path}: incomplete or incompatible SLGC 7 shader." );

			// Share declarations across mount, surface probes and pass lookups for this file generation.
			var prepared = preparedArchives.GetValue( archive, _ => new() );
			string output = null;
			lock ( prepared )
				prepared.Module ??= PrepareVersionSeven( path, gameFolder(), cacheFolder, archive, out output );
			if ( prepared.Module is null ) return read( output );
			return pass is null ? default : pass( prepared.Module );
		}
	}

	sealed class Prepared
	{
		public PassModule Module;
	}

	static readonly ConditionalWeakTable<SlangOutput, Prepared> preparedArchives = new();

	static PassModule PrepareVersionSeven( string path, string game, string cacheFolder, SlangOutput archive, out string output )
	{
		var bytes = archive.ArchiveBytes;
		var key = $"abi{ShaderFile.AbiVersion}-{Convert.ToHexStringLower( SHA256.HashData( bytes ) )}";
		var folder = Path.Combine( cacheFolder ?? Path.Combine( game, ".source2", "shader-upgrades" ), key );

		// Concurrent readers share one snapshot, its local includes and the repacked tables.
		var identity = Path.GetFullPath( folder );
		if ( OperatingSystem.IsWindows() ) identity = identity.ToUpperInvariant();
		using var buildLock = new Mutex( false, "sbox-shader-upgrade-" + Convert.ToHexString( SHA256.HashData( Encoding.UTF8.GetBytes( identity ) ) ) );
		try { buildLock.WaitOne(); }
		catch ( AbandonedMutexException ) { } // We own it now; validate anything the previous client left.
		try { return PrepareLocked( path, archive, folder, game, out output ); }
		finally { buildLock.ReleaseMutex(); }
	}

	static PassModule PrepareLocked( string original, SlangOutput archive, string folder, string game, out string output )
	{
		output = Path.Combine( folder, "runtime.shader_c" );
		var text = archive.Sources[0].Text;
		var declaration = ShaderDeclaration.Parse( text );
		if ( declaration.Kind != ShaderModuleKind.Pass && File.Exists( output ) )
		{
			try
			{
				PrecompiledShaderArchive.Load( output );
				return null;
			}
			catch ( Exception error ) when ( error is InvalidDataException or ShaderVersionException )
			{
				// Recreate damaged tables from the shipped SPIR-V.
			}
		}
		// Keep the immutable origin for later source lookups, but don't read the same archive into the cache twice.
		var snapshot = Path.Combine( folder, "original", Path.GetFileName( original ) );
		// The folder is content-addressed. Only write a missing or truncated snapshot.
		var existing = new FileInfo( snapshot );
		if ( !existing.Exists || existing.Length != archive.ArchiveBytes.LongLength )
			OfflineShaders.WriteAtomic( snapshot, archive.ArchiveBytes );
		var source = SlangOutput.ExtractSource( archive, snapshot, Path.Combine( folder, "source" ), out var problem );
		if ( source is null ) throw new InvalidDataException( $"{original}: cannot read format 7 declarations ({problem})." );
		var shaders = Path.Combine( game, "core", "shaders" );
		if ( declaration.Kind == ShaderModuleKind.Pass )
		{
			var module = PassModule.FromArchive( source, text, [shaders], null, pass: true );
			if ( archive.DeclarationsOf( text ) is { } declarations ) module.ReadDeclarations( declarations );
			// Resolve only requested stages. Expanding every combination here can create millions
			// of duplicate binding records before the first draw.
			module.Archive = archive;
			// Earlier builds expanded this pass into a potentially huge runtime table.
			// A locked or read-only cache must not prevent use of the original archive.
			try { File.Delete( output ); }
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }
			return module;
		}
		var bundle = new ShaderSourceBundle { ApiLevel = archive.ApiLevel, Files = archive.Sources };
		var compiled = archive.ReadSurface( source, declaration.Kind == ShaderModuleKind.Raw ? ShaderTier.Raw : ShaderTier.Surface );
		var surface = PassModule.FromArchive( source, text, [shaders], compiled.Material );
		var runtime = SurfaceShaders.ExportPrecompiled( compiled, source, module: surface );
		OfflineShaders.WriteAtomic( output, PrecompiledShaderArchive.Write( new RuntimeShader { Name = Path.GetFileName( output ), Surface = runtime }, bundle ) );
		PrecompiledShaderArchive.Load( output );
		return null;
	}

	internal static CompiledPassStage ReadStage( PassModule stage, StageKind kind, IReadOnlyDictionary<string, int> values )
	{
		// SLGC 7 enumerated only this stage's combos. Mode settings consumed solely by
		// another stage were never part of this entry's key.
		var names = stage.Combos( kind ).Select( c => c.Name ).ToHashSet( StringComparer.Ordinal );
		names.Add( PassModules.NoVertexWaves );
		values = values.Where( v => names.Contains( v.Key ) ).ToDictionary( v => v.Key, v => v.Value );
		var compiled = stage.Archive.ReadStage( stage, kind, values );
		if ( compiled is not null || kind != StageKind.Vertex || !values.ContainsKey( PassModules.NoVertexWaves ) ) return compiled;
		// The old cooker normally emitted one vertex form. Share it only when it needs no subgroup operations.
		var normal = new Dictionary<string, int>( values );
		normal.Remove( PassModules.NoVertexWaves );
		var vertex = stage.Archive.ReadStage( stage, kind, normal );
		return vertex is not null && !Spirv.UsesSubgroups( vertex.Stage.Spirv ) ? vertex : null;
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
			Path = original.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ? original[..^2] : original,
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
