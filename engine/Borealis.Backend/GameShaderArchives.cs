using Borealis.Content;
using Borealis.Shaders;
using Borealis.ShaderRuntime;
using Borealis.Slang;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Borealis.Backend;

/// <summary>
/// Game-client compatibility for outdated cooked shaders. Compatible shaders go straight to the runtime reader;
/// only a format or ABI mismatch permits rebuilding the embedded source into the local cache.
/// </summary>
internal static class GameShaderArchives
{
	static readonly ConcurrentDictionary<string, Lazy<string>> upgrades = new( StringComparer.OrdinalIgnoreCase );

	internal static T Load<T>( string path, Func<string, T> read, Func<string> gameFolder, Action<string> log = null, string cacheFolder = null ) =>
		ReadVersioned( path, read, () => Upgrade( path, gameFolder(), log, cacheFolder ) );

	// Keep the gate independent of the compiler. A damaged archive, missing file or missing variant never enters it.
	internal static T ReadVersioned<T>( string path, Func<string, T> read, Func<string> upgrade )
	{
		try
		{
			return read( path );
		}
		catch ( ShaderVersionException )
		{
			return read( upgrade() );
		}
	}

	static string Upgrade( string path, string game, Action<string> log, string cacheFolder )
	{
		path = Path.GetFullPath( path );
		game = Path.GetFullPath( game );
		var bytes = File.ReadAllBytes( path );
		var identity = Convert.ToHexString( SHA256.HashData( bytes ) );
		var native = EngineFolders.NativeIn( game );
		var versions = $"{PrecompiledShaderArchive.Version}:{ShaderFile.AbiVersion}:{OfflineShaders.CookVersion}:{CompileCache.Identity( native )}";
		var key = Convert.ToHexString( SHA256.HashData( Encoding.UTF8.GetBytes( identity + ":" + versions ) ) ).ToLowerInvariant();
		var folder = Path.Combine( cacheFolder ?? Path.Combine( game, ".source2", "shader-upgrades" ), key );
		var upgrade = upgrades.GetOrAdd( folder, _ => new Lazy<string>( () => Build( path, bytes, folder, game, native, log ), LazyThreadSafetyMode.ExecutionAndPublication ) );
		try
		{
			return upgrade.Value;
		}
		finally
		{
			// Share in-flight builds, not failures or unchecked output paths. The disk cache is
			// validated on later loads; an older waiter must not remove a newer attempt.
			upgrades.TryRemove( new KeyValuePair<string, Lazy<string>>( folder, upgrade ) );
		}
	}

	internal static string Build( string original, byte[] bytes, string folder, string game, string native, Action<string> log )
	{
		// The in-flight dictionary covers one client. The named mutex also protects the
		// snapshot, extracted sources and compiler records from other clients using this cache.
		var identity = Path.GetFullPath( folder );
		if ( OperatingSystem.IsWindows() ) identity = identity.ToUpperInvariant();
		using var buildLock = new Mutex( false, "sbox-shader-upgrade-" + Convert.ToHexString( SHA256.HashData( Encoding.UTF8.GetBytes( identity ) ) ) );
		try { buildLock.WaitOne(); }
		catch ( AbandonedMutexException ) { } // We own it now; validate anything the previous client left.
		try { return BuildLocked( original, bytes, folder, game, native, log ); }
		finally { buildLock.ReleaseMutex(); }
	}

	static string BuildLocked( string original, byte[] bytes, string folder, string game, string native, Action<string> log )
	{
		var output = Path.Combine( folder, Path.GetFileName( original ) );
		if ( File.Exists( output ) )
		{
			try
			{
				PrecompiledShaderArchive.Load( output );
				return output;
			}
			catch ( Exception error ) when ( error is InvalidDataException or ShaderVersionException )
			{
				// The original passed the version-mismatch gate; verify its source below.
				// Keep this derived file until CompileArchive atomically publishes its replacement.
			}
		}
		Directory.CreateDirectory( folder );
		// SourceOf reads this immutable snapshot, so a package update cannot mix one archive's key with another's source.
		var snapshot = Path.Combine( folder, "original", Path.GetFileName( original ) );
		Directory.CreateDirectory( Path.GetDirectoryName( snapshot ) );
		var temporary = snapshot + "." + Guid.NewGuid().ToString( "N" ) + ".tmp";
		try
		{
			File.WriteAllBytes( temporary, bytes );
			File.Move( temporary, snapshot, overwrite: true );
		}
		finally
		{
			if ( File.Exists( temporary ) ) File.Delete( temporary );
		}
		var source = SlangOutput.SourceOf( snapshot, Path.Combine( folder, "source" ), out var problem );
		if ( source is null ) throw new InvalidDataException( $"{original}: its shader version is outdated and its embedded source cannot be upgraded ({problem})." );
		var shaders = Path.Combine( game, "core", "shaders" );
		var compiler = new SlangCompiler( native, [shaders] ) { CacheFolder = Path.Combine( folder, "compiler" ), UseOffline = false, Warning = log };
		log?.Invoke( $"{Path.GetFileName( original )}: upgrading an outdated shader from its embedded source" );
		var result = OfflineShaders.CompileArchive( compiler, source, output, shaders, log ).GetAwaiter().GetResult();
		if ( result is not (OfflineResult.Compiled or OfflineResult.UpToDate) ) throw new InvalidDataException( $"{original}: its embedded source could not be compiled for this shader runtime." );
		PrecompiledShaderArchive.Load( output );
		return output;
	}

	internal static CompiledShader Surface( string path, Func<string> gameFolder, Action<string> log = null )
	{
		var original = Path.GetFullPath( PrecompiledSurfaceShaders.PathOf( path ) );
		var shader = Load( original, PrecompiledSurfaceShaders.Load, gameFolder, log );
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
