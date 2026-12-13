using Borealis.Backend;
using Borealis.Slang;
using Sandbox.Tasks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace EngineTests;

/// <summary>
/// A mounting Workshop item hands its compiled shaders and materials to the render device as it mounts
/// (<see cref="PackageShaderWarmup"/>), so the shaders an older engine compiled start compiling behind the loading screen
/// instead of on first draw.
/// </summary>
[TestClass, DoNotParallelize]
public class PackageShaderWarmupTests
{
	[TestMethod]
	public void WorkshopMountHandsItsShadersToTheDevice()
	{
		var folder = Directory.CreateTempSubdirectory( "sbox-workshop-shaders-" ).FullName;
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		Directory.CreateDirectory( Path.Combine( folder, "materials" ) );
		File.WriteAllText( Path.Combine( folder, "metadata.json" ), Json.Serialize( new WorkshopItemMetaData { Title = "Shader content", TypeName = "addon", Meta = "{}" } ) );
		File.WriteAllText( Path.Combine( folder, "shaders", "package_glow.shader_c" ), "compiled" );
		File.WriteAllText( Path.Combine( folder, "materials", "glow.vmat_c" ), "material" );
		File.WriteAllText( Path.Combine( folder, "content.txt" ), "content" );

		var previous = PackageShaderWarmup.Handler;
		var handed = new List<(string Package, IReadOnlyList<string> Files)>();
		WorkshopFileSystem mount = null;
		try
		{
			PackageShaderWarmup.Handler = ( package, files ) =>
			{
				handed.Add( (package, files) );
				return true;
			};

			AsyncPump.RunSynchronously( async () => mount = await WorkshopFileSystem.OpenInstalledAsync( 7101, folder, default ) );

			Assert.AreEqual( 1, handed.Count, "handed over once, as it mounts" );
			Assert.AreEqual( "Workshop item 7101", handed[0].Package );
			var files = handed[0].Files.Select( f => Path.GetFullPath( f ) ).Order().ToList();
			CollectionAssert.AreEqual( new[] { Path.Combine( folder, "materials", "glow.vmat_c" ), Path.Combine( folder, "shaders", "package_glow.shader_c" ) }.Select( Path.GetFullPath ).Order().ToList(), files, string.Join( "\n", files ) );

			// A second mount of the same item shares the first's files, which are already compiling
			using ( var again = SyncContext.RunBlocking( WorkshopFileSystem.OpenInstalledAsync( 7101, folder, default ) ) ) Assert.AreEqual( 1, handed.Count );
		}
		finally
		{
			PackageShaderWarmup.Handler = previous;
			mount?.Dispose();
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A map's item hands its maps over with its shaders (<c>maps/*.vpk</c>), so the device also compiles the stages static
	/// world geometry draws with; other archives stay behind.
	/// </summary>
	[TestMethod]
	public void MapMountHandsItsMapsOver()
	{
		var folder = Directory.CreateTempSubdirectory( "sbox-workshop-map-" ).FullName;
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		Directory.CreateDirectory( Path.Combine( folder, "maps" ) );
		Directory.CreateDirectory( Path.Combine( folder, "sounds" ) );
		File.WriteAllText( Path.Combine( folder, "metadata.json" ), Json.Serialize( new WorkshopItemMetaData { Title = "A map", TypeName = "map", Meta = "{}" } ) );
		File.WriteAllText( Path.Combine( folder, "shaders", "tree.shader_c" ), "compiled" );
		File.WriteAllText( Path.Combine( folder, "maps", "island.vpk" ), "map" );
		File.WriteAllText( Path.Combine( folder, "sounds", "ambience.vpk" ), "sounds" );

		var previous = PackageShaderWarmup.Handler;
		var handed = new List<IReadOnlyList<string>>();
		WorkshopFileSystem mount = null;
		try
		{
			PackageShaderWarmup.Handler = ( _, files ) =>
			{
				handed.Add( files );
				return true;
			};

			AsyncPump.RunSynchronously( async () => mount = await WorkshopFileSystem.OpenInstalledAsync( 7103, folder, default ) );
			Assert.AreEqual( 1, handed.Count );
			var files = handed[0].Select( f => Path.GetFullPath( f ) ).Order().ToList();
			CollectionAssert.AreEqual( new[] { Path.Combine( folder, "maps", "island.vpk" ), Path.Combine( folder, "shaders", "tree.shader_c" ) }.Select( Path.GetFullPath ).Order().ToList(), files, string.Join( "\n", files ) );
		}
		finally
		{
			PackageShaderWarmup.Handler = previous;
			mount?.Dispose();
			Directory.Delete( folder, true );
		}
	}

	[TestMethod]
	public void PackageShaderFindsItsOwnIncludes()
	{
		var folder = Directory.CreateTempSubdirectory( "sbox-workshop-includes-" ).FullName;
		try
		{
			var item = Path.Combine( folder, "game" );
			var fx = Directory.CreateDirectory( Path.Combine( item, "shaders", "fx" ) );
			var shared = Directory.CreateDirectory( Path.Combine( item, "shaders", "shared" ) );
			var header = Path.Combine( shared.FullName, "sky.hlsl" );
			var source = Path.Combine( fx.FullName, "sky.shader" );
			File.WriteAllText( header, "float4 Sky() { return 1; }\n" );
			File.WriteAllText( source, "#include \"shared/sky.hlsl\"\n[shader( \"pixel\" )] float4 MainPs() : SV_Target0 { return Sky(); }\n" );

			var game = Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" );
			var shaders = Path.Combine( game, "core", "shaders" );
			var compiler = new SlangCompiler( EngineFolders.NativeIn( game ), [shaders] );
			CompiledPassStage Compile( string path ) => compiler.CompilePass( PassModule.Read( path, [shaders] ), StageKind.Pixel, new Dictionary<string, int>() );

			using ( var mount = SyncContext.RunBlocking( WorkshopFileSystem.OpenInstalledAsync( 7104, item, default ) ) )
			{
				Assert.IsTrue( Compile( source ).Dependencies.Contains( header, StringComparer.OrdinalIgnoreCase ) );

				var other = Path.Combine( folder, "addon.shader" );
				File.Copy( source, other );
				Assert.ThrowsException<Borealis.Slang.ShaderCompileException>( () => Compile( other ) );
			}

			Assert.ThrowsException<Borealis.Slang.ShaderCompileException>( () => Compile( source ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>An item with no compiled shaders hands nothing over; materials alone don't need a device.</summary>
	[TestMethod]
	public void WorkshopMountWithoutShadersHandsNothingOver()
	{
		var folder = Directory.CreateTempSubdirectory( "sbox-workshop-noshaders-" ).FullName;
		Directory.CreateDirectory( Path.Combine( folder, "materials" ) );
		File.WriteAllText( Path.Combine( folder, "metadata.json" ), Json.Serialize( new WorkshopItemMetaData { Title = "No shaders", TypeName = "addon", Meta = "{}" } ) );
		File.WriteAllText( Path.Combine( folder, "materials", "plain.vmat_c" ), "material" );

		var previous = PackageShaderWarmup.Handler;
		var handed = 0;
		WorkshopFileSystem mount = null;
		try
		{
			PackageShaderWarmup.Handler = ( _, _ ) => ++handed > 0;
			AsyncPump.RunSynchronously( async () => mount = await WorkshopFileSystem.OpenInstalledAsync( 7102, folder, default ) );
			Assert.AreEqual( 0, handed );
		}
		finally
		{
			PackageShaderWarmup.Handler = previous;
			mount?.Dispose();
			Directory.Delete( folder, true );
		}
	}
}
