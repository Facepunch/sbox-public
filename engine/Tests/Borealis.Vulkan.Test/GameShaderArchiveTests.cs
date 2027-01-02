using Borealis.Backend;
using Borealis.Content;
using Borealis.ShaderRuntime;
using Borealis.Shaders;
using Borealis.Slang;
using PackageCache = Borealis.Backend.LegacyShaderCache;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace BorealisVulkanTests;

/// <summary>Game-client source recovery runs only for obsolete executable shader versions.</summary>
[TestClass]
[DoNotParallelize]
public class GameShaderArchiveTests
{
	[TestMethod]
	public void ShippedMountsLoadTheirOwnSpirv()
	{
		var core = ContentFiles.FindGame().Roots.First( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		var mounts = Path.Combine( Path.GetDirectoryName( core ), "mounts" );
		if ( !Directory.Exists( mounts ) ) Missing.Content( "No shipped mounts" );
		var files = Directory.GetFiles( mounts, "*.shader_c", SearchOption.AllDirectories );
		if ( files.Length == 0 ) Missing.Content( "No shipped mount shaders" );
		var counts = SlangCompiler.Counts;
		foreach ( var file in files )
		{
			var shader = GameShaderArchives.Load( file, PrecompiledShaderArchive.Load,
				() => throw new AssertFailedException( $"{file} must be cooked by the mount build." ) );
			Assert.IsTrue( shader.Surface is not null || shader.Programs.Any( p => p.Variants.Any( v => v.Stage?.Spirv is { Length: > 0 } ) ), file );
		}
		Assert.AreEqual( counts, SlangCompiler.Counts );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public async Task VersionSevenReusesArchivedSpirvWithoutSlang( bool surface )
	{
		var core = ContentFiles.FindGame().Roots.First( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		var game = Path.GetDirectoryName( core );
		var folder = Directory.CreateTempSubdirectory( "borealis-v7-" ).FullName;
		try
		{
			var source = Path.Combine( folder, "legacy.shader" );
			var shaders = Path.Combine( core, "shaders" );
			var compiler = new SlangCompiler( EngineFolders.NativeIn( game ), [shaders] ) { CacheFolder = Path.Combine( folder, "cache" ), UseOffline = false };
			File.WriteAllText( source, surface ? """
				import sbox.surface.v1;
				[VertexLayout( VertexLayout.Standard )]
				public struct Legacy : ISurface
				{
					public float Roughness;
					public void Evaluate( SurfaceInput i, inout SurfaceOutput o ) { o.Roughness = Roughness; }
				}
				""" : """
				#include "sbox/pass.slangh"
				Mode( Default );
				RWStructuredBuffer<uint> g_Output : register(u0);
				[shader("compute")]
				[numthreads(1,1,1)]
				void MainCs() { g_Output[0] = 42; }
				""" );
			var messages = new List<string>();
			var file = source + "_c";
			Assert.AreEqual( OfflineResult.Compiled, await compiler.CompileCacheAsync( source, file, messages.Add, [PassModules.NoVertexWaves] ), string.Join( "\n", messages ) );
			var before = surface ? compiler.CompileSurface( source ).Pass( ShaderPasses.Forward ).Pixel.Spirv
				: compiler.CompilePass( PassModule.Read( source, [shaders] ), StageKind.Compute, new Dictionary<string, int>() ).Stage.Spirv;
			var original = File.ReadAllBytes( file );
			File.Delete( source );
			var counts = SlangCompiler.Counts;
			if ( surface )
			{
				var runtime = GameShaderArchives.Load( file, PrecompiledShaderArchive.Load, () => game, Path.Combine( folder, "upgrades" ) );
				CollectionAssert.AreEqual( before, runtime.Surface.Pass( ShaderPasses.Forward ).Pixel.Spirv );
				Assert.IsNotNull( runtime.Surface.Metadata );
			}
			else
			{
				var passes = new PassModules( null, new ContentFiles( core ), null ) { UseOffline = true };
				var budget = SlangOutput.Budget;
				SlangOutput.Release();
				SlangOutput.Budget = original.LongLength * 2;
				try
				{
					var upgrades = Path.Combine( folder, "upgrades" );
					Assert.IsNull( GameShaderArchives.Load( file, PrecompiledShaderArchive.Load, () => game, upgrades ) );
					var snapshot = Directory.GetFiles( upgrades, "legacy.shader_c", SearchOption.AllDirectories ).Single();
					File.SetLastWriteTimeUtc( snapshot, DateTime.UtcNow.AddDays( -1 ) );
					var written = File.GetLastWriteTimeUtc( snapshot );
					var stale = Path.Combine( Directory.GetParent( snapshot ).Parent.FullName, "runtime.shader_c" );
					File.WriteAllText( stale, "old pass tables" );
					SlangOutput.Release();
					Assert.IsNull( GameShaderArchives.Load( file, PrecompiledShaderArchive.Load, () => game, upgrades ) );
					Assert.IsFalse( File.Exists( stale ) );
					Assert.AreEqual( written, File.GetLastWriteTimeUtc( snapshot ), "Reopening an unchanged archive must not rewrite its snapshot." );
					Assert.IsNull( GameShaderArchives.Surface( file, () => game ) );
					Assert.AreEqual( original.LongLength, SlangOutput.HeldBytes, "Extracting sources must not cache a second copy." );
					var mounted = passes.Describe( file );
					SlangOutput.Budget = 1;
					var other = Path.Combine( folder, "other.shader_c" );
					File.Copy( file, other );
					Assert.IsNotNull( SlangOutput.At( other ) );
					Assert.AreSame( mounted, passes.Describe( file ), "Eviction must not duplicate a live pass." );
					File.SetLastWriteTimeUtc( file, File.GetLastWriteTimeUtc( file ).AddSeconds( 5 ) );
					Assert.AreNotSame( mounted, passes.Describe( file ), "A new file generation needs a new pass." );
				}
				finally
				{
					SlangOutput.Budget = budget;
				}
				var shader = passes.Describe( file );
				Assert.IsTrue( passes.Has( shader ) );
				Assert.AreEqual( 0, passes.StagesCompiled );
				Assert.IsNotNull( passes.ModuleOf( shader )?.Archive );
				var mode = shader.Modes.Single();
				CollectionAssert.AreEqual( before, passes.Compile( shader, mode, [], null, null ).Compute.Spirv );
				CollectionAssert.AreEqual( before, passes.Compile( shader, mode, [], null, null ).Compute.Spirv );
				Assert.AreEqual( 1, passes.StagesCompiled );
			}
			Assert.AreEqual( counts, SlangCompiler.Counts );
			CollectionAssert.AreEqual( original, File.ReadAllBytes( file ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	[TestMethod]
	public void MalformedArchiveStageReportsOnceAcrossDraws()
	{
		var core = ContentFiles.FindGame().Roots.First( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		var folder = Directory.CreateTempSubdirectory( "borealis-bad-stage-" ).FullName;
		try
		{
			const string text = """
				#include "sbox/pass.slangh"
				Mode( Default );
				[shader("compute")]
				[numthreads(1,1,1)]
				void MainCs() {}
				""";
			var source = Path.Combine( folder, "broken.shader" );
			var module = PassModule.FromText( source, text, [Path.Combine( core, "shaders" )] );
			var stage = SlangCompiler.StageKey( module, StageKind.Compute, new Dictionary<string, int>(), out _ );
			var key = PassCache.KeyForIdentity( "test", stage, module );
			var file = source + "_c";
			// Valid archive and entry key, but the stage payload ends before its first field.
			SlangOutput.Write( file, "test|offline", text, true, [], [new( key, ShaderCacheFile.Write( key, [], _ => { } ) )],
				sources: [(Path.GetFileName( source ), text)] );
			var errors = new List<string>();
			var passes = new PassModules( null, new ContentFiles( core ), null ) { UseOffline = true, Error = errors.Add };
			var shader = passes.Describe( file );
			for ( int i = 0; i < 2; i++ )
				Assert.IsNull( passes.Compile( shader, shader.Modes.Single(), [], null, null ) );
			Assert.AreEqual( 1, passes.CompilesStarted );
			StringAssert.Contains( errors.Single(), "invalid archived Compute stage" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	[TestMethod]
	public async Task VersionSevenVertexWithoutWaveOperationsWorksOnBothDeviceTypes()
	{
		var core = ContentFiles.FindGame().Roots.First( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		var game = Path.GetDirectoryName( core );
		var folder = Directory.CreateTempSubdirectory( "borealis-v7-vertex-" ).FullName;
		try
		{
			var source = Path.Combine( folder, "legacy.shader" );
			var shaders = Path.Combine( core, "shaders" );
			var compiler = new SlangCompiler( EngineFolders.NativeIn( game ), [shaders] ) { CacheFolder = Path.Combine( folder, "cache" ), UseOffline = false };
			File.WriteAllText( source, """
				#include "sbox/pass.slangh"
				Mode( Forward, S_MODE_FORWARD );
				StaticCombo( S_MODE_FORWARD, 0..1, Sys( VS ) );
				[shader("vertex")]
				float4 MainVs( uint id : SV_VertexID ) : SV_Position { return float4( id, 0, 0, 1 ); }
				[shader("pixel")]
				float4 MainPs() : SV_Target0 { return 1; }
				""" );
			var file = source + "_c";
			var messages = new List<string>();
			Assert.AreEqual( OfflineResult.Compiled, await compiler.CompileCacheAsync( source, file, messages.Add ), string.Join( "\n", messages ) );
			File.Delete( source );
			var counts = SlangCompiler.Counts;
			byte[] Read( bool waves )
			{
				var runtime = new PassModules( null, new ContentFiles( core ), null ) { UseOffline = true, VertexWaves = waves };
				var shader = runtime.Describe( file );
				var program = runtime.Compile( shader, shader.Modes.Single(), [], null, null );
				Assert.IsNotNull( program.Pixel.Spirv, "Mode settings for the vertex stage must not change the archived pixel key." );
				return program.Vertex.Spirv;
			}
			CollectionAssert.AreEqual( Read( true ), Read( false ) );
			Assert.AreEqual( counts, SlangCompiler.Counts );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	[TestMethod]
	public void PackageCacheMigratesTheReleaseKeyWithoutConsultingChangedHeaders()
	{
		var folder = Directory.CreateTempSubdirectory( "borealis-package-cache-" ).FullName;
		try
		{
			const StageKind kind = StageKind.Compute;
			var path = Path.Combine( folder, "effect.0123456789abcdef.shader" );
			var module = PassModule.FromText( path, "[shader(\"compute\")] void MainCs() {}" );
			module.PackageIdentity = "original-package";
			var values = new Dictionary<string, int> { ["D_TEST"] = 1 };
			var stage = SlangCompiler.StageKey( module, kind, values, out _ );
			var old = PassCache.Place( folder, stage, module, legacy: true );
			var key = PassCache.KeyForIdentity( "41:slang 2026.14:" + PackageCache.ReleaseOptimizer, stage, module );
			var compiled = new CompiledPassStage { Stage = new CompiledStage { Stage = kind, Entry = "MainCs", Bindings = [], Inputs = [], Spirv = [3, 2, 35, 7, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0] } };
			var header = Path.Combine( folder, "lighting.slangh" );
			File.WriteAllText( header, "changed" );
			var bytes = ShaderCacheFile.Write( key, [(header, CompileCache.Hash( "old" ))], w => ShaderBinary.WritePassStage( w, compiled ) );
			File.WriteAllBytes( old, bytes );
			Assert.IsFalse( ShaderCacheFile.TryRead( bytes, key, name => name, ( r, d ) => ShaderBinary.ReadPassStage( r, d, false ), out _ ), "Editor must still invalidate." );
			var migrated = PackageCache.Load( folder, module, kind, values, out var runtimeKey );
			Assert.IsNotNull( migrated );
			File.Delete( old );
			var updated = PassModule.FromText( path, module.Text + " // new converter" );
			updated.PackageIdentity = module.PackageIdentity;
			Assert.IsNotNull( PackageCache.Load( folder, updated, kind, values, out _ ) );
			Assert.AreNotEqual( runtimeKey, PackageCache.Key( module, kind, values, ShaderFile.AbiVersion + 1 ) );
			Assert.IsNull( PackageCache.Load( folder, module, kind, new Dictionary<string, int>(), out _ ) );
			updated.PackageIdentity = "other-package";
			Assert.IsNull( PackageCache.Load( folder, updated, kind, values, out _ ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public async Task RetailWorkersRejectUnscopedAndExpiredJobs( bool queuedDuringLoad )
	{
		var ran = false;
		var previous = Borealis.Slang.Native.SlangWorkers.Client.Value;
		var required = Borealis.Slang.Native.SlangWorkers.RestrictClientCompiles;
		try
		{
			Borealis.Slang.Native.SlangWorkers.RestrictClientCompiles = true;
			Borealis.Slang.Native.SlangWorkers.Client.Value = new( BeginLoad: queuedDuringLoad ? () => null : null );
			var queued = Borealis.Slang.Native.SlangWorkers.Run( () => ran = true, null );
			await Assert.ThrowsExceptionAsync<ShaderCompileException>( async () => await queued );
			Assert.IsFalse( ran );
		}
		finally
		{
			Borealis.Slang.Native.SlangWorkers.Client.Value = previous;
			Borealis.Slang.Native.SlangWorkers.RestrictClientCompiles = required;
		}
	}

	[TestMethod]
	public async Task CookingASurfaceCompilesItOnce()
	{
		var core = ContentFiles.FindGame().Roots.First( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		var folder = Directory.CreateTempSubdirectory( "borealis-cook-once-" ).FullName;
		try
		{
			var source = Path.Combine( folder, "once.shader" );
			File.WriteAllText( source, """
				import sbox.surface.v1;
				[VertexLayout( VertexLayout.Standard )]
				public struct Once : ISurface
				{
					public float Roughness;
					public void Evaluate( SurfaceInput i, inout SurfaceOutput o ) { o.Roughness = Roughness; }
				}
				""" );
			var shaders = Path.Combine( core, "shaders" );
			var compiler = new SlangCompiler( EngineFolders.NativeIn( Path.GetDirectoryName( core ) ), [shaders] ) { CacheFolder = Path.Combine( folder, "build" ), UseOffline = false };
			var log = new List<string>();
			var before = SlangCompiler.Counts.Surfaces;
			Assert.AreEqual( OfflineResult.Compiled, await OfflineShaders.CompileArchive( compiler, source, null, shaders, log.Add ), string.Join( "\n", log ) );
			Assert.AreEqual( 1, SlangCompiler.Counts.Surfaces - before, "The archive is written from the stages the cache compile kept." );
			Assert.IsNotNull( PrecompiledShaderArchive.Load( source + "_c" ).Surface );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	[TestMethod]
	public async Task CookedArchivesNeverCompileEmbeddedSource()
	{
		var content = ContentFiles.FindGame();
		var core = content.Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shader library" );
		var game = Path.GetDirectoryName( core );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-shader-upgrade-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "local" ) );
		try
		{
			var source = Path.Combine( folder, "upgrade.shader" );
			var include = Path.Combine( folder, "local", "value.slangh" );
			File.WriteAllText( include, "uint IncludedValue() { return 42; }" );
			File.WriteAllText( source, """
				#include "sbox/pass.slangh"
				#include "local/value.slangh"
				Mode( Default );
				RWStructuredBuffer<uint> g_Output : register(u0);
				[shader("compute")]
				[numthreads(1,1,1)]
				void MainCs() { g_Output[0] = IncludedValue(); }
				""" );
			var shaderFolder = Path.Combine( core, "shaders" );
			var compiler = new SlangCompiler( EngineFolders.NativeIn( game ), [shaderFolder] ) { CacheFolder = Path.Combine( folder, "build" ), UseOffline = false };
			var log = new List<string>();
			Assert.AreEqual( OfflineResult.Compiled, await OfflineShaders.CompileArchive( compiler, source, null, shaderFolder, log.Add ), string.Join( "\n", log ) );
			var compiled = source + "_c";
			File.Delete( source );
			File.Delete( include );

			var counts = SlangCompiler.Counts;
			string NoRepack() => throw new AssertFailedException( "Only format 7 needs repacking." );
			Assert.IsNotNull( GameShaderArchives.Load( compiled, PrecompiledShaderArchive.Load, NoRepack ) );
			var bytes = File.ReadAllBytes( compiled );
			var header = 16 + BinaryPrimitives.ReadInt32LittleEndian( bytes.AsSpan( 12 ) );
			var payload = header + 40;
			var errors = new List<string>();
			var passes = new PassModules( null, content, null ) { UseOffline = true, Error = errors.Add };

			async Task Reject( string reason )
			{
				File.WriteAllBytes( compiled, bytes );
				var error = Assert.ThrowsException<PackageShaderException>( () => GameShaderArchives.Load( compiled, PrecompiledShaderArchive.Load, NoRepack ) );
				StringAssert.Contains( error.Message, reason );
				errors.Clear();
				var result = await passes.CompileMounted( "Test", [compiled], () => true, () => throw new AssertFailedException( "Archive started Slang" ) );
				Assert.AreEqual( 0, result.Stages );
				StringAssert.Contains( errors.Single(), reason );
				Assert.AreEqual( counts, SlangCompiler.Counts );
			}

			// Even an ABI known to the Source 2 converter is unsupported in a cooked Borealis archive.
			foreach ( var abi in new[] { 0, 1, 2, 3, 5 } )
			{
				BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( payload ), abi );
				SHA256.HashData( bytes.AsSpan( payload ) ).CopyTo( bytes.AsSpan( header + 8, 32 ) );
				await Reject( $"incompatible ABI {abi}" );
			}
			BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( 4 ), PrecompiledShaderArchive.Version + 1 );
			await Reject( "incompatible format" );
			BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( 4 ), PrecompiledShaderArchive.Version );
			bytes[payload] ^= 1;
			File.WriteAllBytes( compiled, bytes );
			Assert.ThrowsException<InvalidDataException>( () => GameShaderArchives.Load( compiled, PrecompiledShaderArchive.Load, NoRepack ) );
			Assert.AreEqual( counts, SlangCompiler.Counts );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
