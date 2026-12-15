using Borealis.Backend;
using Borealis.Content;
using Borealis.ShaderRuntime;
using Borealis.Shaders;
using Borealis.Slang;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace BorealisVulkanTests;

/// <summary>Game-client source recovery runs only for obsolete executable shader versions.</summary>
[TestClass]
[DoNotParallelize]
public class GameShaderArchiveTests
{
	[TestMethod]
	public void OnlyVersionMismatchEntersTheUpgradePath()
	{
		var calls = 0;
		string Upgrade() { calls++; return "replacement"; }
		Assert.AreEqual( "current", GameShaderArchives.ReadVersioned( "current", path => path, Upgrade ) );
		Assert.AreEqual( 0, calls );
		Assert.ThrowsException<InvalidDataException>( () => GameShaderArchives.ReadVersioned<string>( "corrupt", _ => throw new InvalidDataException(), Upgrade ) );
		Assert.ThrowsException<FileNotFoundException>( () => GameShaderArchives.ReadVersioned<string>( "missing", _ => throw new FileNotFoundException(), Upgrade ) );
		Assert.ThrowsException<KeyNotFoundException>( () => GameShaderArchives.ReadVersioned<string>( "missing variant", _ => throw new KeyNotFoundException(), Upgrade ) );
		Assert.AreEqual( 0, calls, "Content failures must never invoke a compiler." );
		Assert.AreEqual( "replacement", GameShaderArchives.ReadVersioned( "old", path => path == "old" ? throw new ShaderVersionException( path, "format" ) : path, Upgrade ) );
		Assert.AreEqual( 1, calls );
	}

	[TestMethod]
	[DataRow( "format" )]
	[DataRow( "abi" )]
	public async Task OutdatedShaderUpgradesEmbeddedModuleAndLocalIncludeOnce( string mismatch )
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
			var current = new PrecompiledShaderModules();
			var expected = current.Describe( compiled );
			var expectedSpirv = current.Compile( expected, expected.Modes.Single(), [], null, null ).Compute.Spirv;
			File.Delete( source );
			File.Delete( include );

			var untouched = Path.Combine( folder, "must-not-be-created" );
			Assert.IsNotNull( GameShaderArchives.Load( compiled, new PrecompiledShaderModules().Describe,
				() => throw new AssertFailedException( "Current shaders must not initialize upgrade services." ), log.Add, untouched ) );
			Assert.IsFalse( Directory.Exists( untouched ) );

			var outdated = File.ReadAllBytes( compiled );
			if ( mismatch == "format" ) BinaryPrimitives.WriteInt32LittleEndian( outdated.AsSpan( 4 ), PrecompiledShaderArchive.Version + 1 );
			else
			{
				var runtimeHeader = 16 + BinaryPrimitives.ReadInt32LittleEndian( outdated.AsSpan( 12 ) );
				var payload = runtimeHeader + 40;
				BinaryPrimitives.WriteInt32LittleEndian( outdated.AsSpan( payload ), ShaderFile.AbiVersion + 1 );
				SHA256.HashData( outdated.AsSpan( payload ) ).CopyTo( outdated.AsSpan( runtimeHeader + 8, 32 ) );
			}
			File.WriteAllBytes( compiled, outdated );
			Assert.ThrowsException<ShaderVersionException>( () => new PrecompiledShaderModules().Describe( compiled ), "The desktop reader never rebuilds." );
			var upgrades = Path.Combine( folder, "upgrades" );
			// A temporary IO failure must not poison this shader's upgrade for the rest of the process.
			File.WriteAllText( upgrades, "blocked cache directory" );
			Assert.ThrowsException<IOException>( () => GameShaderArchives.Load( compiled, new PrecompiledShaderModules().Describe, () => game, log.Add, upgrades ) );
			File.Delete( upgrades );
			log.Clear();
			string replacement = null;
			var runtime = new PrecompiledShaderModules();
			var restored = GameShaderArchives.Load( compiled, path => { replacement = path; return runtime.Describe( path, compiled ); }, () => game, log.Add, upgrades );
			Assert.IsNotNull( restored );
			Assert.AreEqual( compiled, restored.Name, "The cached executable keeps its original resource identity." );
			Assert.AreNotEqual( compiled, replacement );
			Assert.IsTrue( replacement.StartsWith( upgrades, StringComparison.OrdinalIgnoreCase ) );
			CollectionAssert.AreEqual( expectedSpirv, runtime.Compile( restored, restored.Modes.Single(), [], null, null ).Compute.Spirv );
			CollectionAssert.AreEqual( outdated, File.ReadAllBytes( compiled ), "Downloaded artifacts remain untouched." );
			Assert.IsFalse( File.Exists( source ) );
			Assert.IsFalse( File.Exists( include ) );
			Assert.AreEqual( 1, log.Count( l => l.Contains( "upgrading an outdated shader", StringComparison.Ordinal ) ) );
			var stamp = File.GetLastWriteTimeUtc( replacement );
			Assert.AreSame( restored, GameShaderArchives.Load( compiled, path => runtime.Describe( path, compiled ), () => game, log.Add, upgrades ) );
			Assert.AreEqual( stamp, File.GetLastWriteTimeUtc( replacement ) );
			Assert.AreEqual( 1, log.Count( l => l.Contains( "upgrading an outdated shader", StringComparison.Ordinal ) ), "Repeated loads reuse the replacement." );

			// Damage only the derived executable, then reload with a fresh runtime reader.
			File.WriteAllBytes( replacement, [1, 2, 3] );
			var repairedRuntime = new PrecompiledShaderModules();
			var repaired = GameShaderArchives.Load( compiled, path => repairedRuntime.Describe( path, compiled ), () => game, log.Add, upgrades );
			CollectionAssert.AreEqual( expectedSpirv, repairedRuntime.Compile( repaired, repaired.Modes.Single(), [], null, null ).Compute.Spirv );
			CollectionAssert.AreEqual( outdated, File.ReadAllBytes( compiled ), "Repair must not modify the downloaded artifact." );
			Assert.AreEqual( 2, log.Count( l => l.Contains( "upgrading an outdated shader", StringComparison.Ordinal ) ) );

			// Independent builders bypass the process-local Lazy dictionary, as separate clients do.
			var sharedFolder = Path.Combine( folder, "shared-upgrade" );
			var concurrentLog = new System.Collections.Concurrent.ConcurrentQueue<string>();
			async Task<string[]> BuildTogether() => await Task.WhenAll( Enumerable.Range( 0, 4 ).Select( _ => Task.Run( () =>
				GameShaderArchives.Build( compiled, outdated, sharedFolder, game, EngineFolders.NativeIn( game ), concurrentLog.Enqueue ) ) ) );
			for ( var attempt = 0; attempt < 2; attempt++ )
			{
				var outputs = await BuildTogether();
				Assert.AreEqual( 1, outputs.Distinct().Count() );
				Assert.IsNotNull( PrecompiledShaderArchive.Load( outputs[0] ) );
				Assert.AreEqual( attempt + 1, concurrentLog.Count( l => l.Contains( "upgrading an outdated shader", StringComparison.Ordinal ) ), "only one builder cooks a missing or damaged shared archive" );
				if ( attempt == 0 ) File.WriteAllBytes( outputs[0], [1, 2, 3] );
			}

			var corruptSource = outdated.ToArray();
			var sourceAt = corruptSource.AsSpan().IndexOf( Encoding.UTF8.GetBytes( "IncludedValue" ) );
			Assert.IsTrue( sourceAt >= 0 && sourceAt < 16 + BinaryPrimitives.ReadInt32LittleEndian( corruptSource.AsSpan( 12 ) ), "Local source is embedded in the stable envelope." );
			corruptSource[sourceAt] ^= 1;
			File.WriteAllBytes( compiled, corruptSource );
			Assert.ThrowsException<InvalidDataException>( () => GameShaderArchives.Load( compiled, new PrecompiledShaderModules().Describe, () => game, log.Add, upgrades ) );
			Assert.AreEqual( 2, log.Count( l => l.Contains( "upgrading an outdated shader", StringComparison.Ordinal ) ), "Damaged embedded source must not be compiled." );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
