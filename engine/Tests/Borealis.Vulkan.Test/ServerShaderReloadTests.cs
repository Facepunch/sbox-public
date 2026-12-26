using Borealis.Backend;
using Borealis.Content;
using Borealis.ShaderRuntime;
using Borealis.Slang;
using Borealis.Source2.Materials;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BorealisVulkanTests;

/// <summary>
/// Server-cached compiled shaders (including neutral <c>.bin</c> blobs) and mount-version transitions reload
/// previously pinned error or server-overridden materials instead of keeping them until restart.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ServerShaderReloadTests : GpuTest
{
	static MaterialFile MaterialWithShader( string name, string shader ) => new()
	{
		Name = name,
		Shader = shader,
		Ints = new Dictionary<string, int>(),
		Floats = new Dictionary<string, float>(),
		Vectors = new Dictionary<string, float[]>(),
		Textures = new Dictionary<string, string>(),
		IntAttributes = new Dictionary<string, int>(),
	};

	static async Task<(string SurfaceBin, string PassBin)> CompileServerBinShaders( string folder, string core )
	{
		var game = Path.GetDirectoryName( core );
		var shaderFolder = Path.Combine( core, "shaders" );
		var srcDir = Directory.CreateDirectory( Path.Combine( folder, "src" ) ).FullName;
		var cacheDir = Directory.CreateDirectory( Path.Combine( folder, "cache" ) ).FullName;

		var surfaceSrc = Path.Combine( srcDir, "server_surface.shader" );
		File.WriteAllText( surfaceSrc, """
			import sbox.surface.v1;

			public struct ServerSurface : ISurface
			{
				public float4 Tint = float4( 1, 1, 1, 1 );

				public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
				{
					o.Albedo = Tint.rgb;
					o.Roughness = 0.5;
				}
			}
			""" );

		var passSrc = Path.Combine( srcDir, "server_pass.shader" );
		File.WriteAllText( passSrc, """
			#include "sbox/pass.slangh"
			Mode( Default );
			RWStructuredBuffer<uint> g_Output : register(u0);
			[shader("compute")]
			[numthreads(1,1,1)]
			void MainCs() { g_Output[0] = 7; }
			""" );

		var compiler = new SlangCompiler( EngineFolders.NativeIn( game ), [shaderFolder] )
		{
			CacheFolder = Path.Combine( folder, "build" ),
			UseOffline = false,
		};

		var log = new List<string>();
		Assert.AreEqual( OfflineResult.Compiled, await OfflineShaders.CompileArchive( compiler, surfaceSrc, null, shaderFolder, log.Add ), string.Join( "\n", log ) );
		Assert.AreEqual( OfflineResult.Compiled, await OfflineShaders.CompileArchive( compiler, passSrc, null, shaderFolder, log.Add ), string.Join( "\n", log ) );

		var surfaceBin = Path.Combine( cacheDir, "server-1-surface.bin" );
		var passBin = Path.Combine( cacheDir, "server-1-pass.bin" );
		File.Copy( surfaceSrc + "_c", surfaceBin );
		File.Copy( passSrc + "_c", passBin );

		// Delete the original source and .shader_c so only the .bin blobs exist.
		Directory.Delete( srcDir, true );
		return (surfaceBin, passBin);
	}

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public async Task ServerBinCompiledSurfaceAndPassShaderLoad( bool useOffline )
	{
		var gameContent = ContentFiles.FindGame();
		var core = gameContent.Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shader library" );

		var folder = Directory.CreateTempSubdirectory( "borealis-server-bin-" ).FullName;
		try
		{
			var (surfaceBin, passBin) = await CompileServerBinShaders( folder, core );

			Assert.AreEqual( surfaceBin, PrecompiledSurfaceShaders.PathOf( surfaceBin ), "Compiled SLGC .bin must not get _c appended." );

			var content = ContentFiles.FindGame();
			content.Resolve = path => path switch
			{
				var p when p.Equals( "shaders/server_surface.shader_c", StringComparison.OrdinalIgnoreCase ) => surfaceBin,
				var p when p.Equals( "shaders/server_pass.shader_c", StringComparison.OrdinalIgnoreCase ) => passBin,
				_ => null,
			};
			content.ResolveSource = path => path switch
			{
				var p when p.Equals( "shaders/server_surface.shader_c", StringComparison.OrdinalIgnoreCase ) => surfaceBin,
				var p when p.Equals( "shaders/server_pass.shader_c", StringComparison.OrdinalIgnoreCase ) => passBin,
				_ => null,
			};

			using var backend = new BackendDevice( Device, content );
			backend.Passes.UseOffline = useOffline;
			backend.Surfaces.UseOffline = useOffline;

			const string matPath = "materials/test/server_bin_surface.vmat";
			backend.ReplaceMaterial( matPath, MaterialWithShader( matPath, "shaders/server_surface.shader" ) );

			var loaded = backend.LoadMaterial( matPath );
			Assert.IsInstanceOfType<ConvertedMaterial>( loaded, $"Expected surface shader loaded from .bin (UseOffline={useOffline}), got {loaded?.GetType().Name}" );

			var passMat = backend.MaterialFromShader( "shaders/server_pass.shader" ) as BackendMaterial;
			Assert.IsNotNull( passMat );
			Assert.IsNotNull( passMat.Shader, $"Expected pass shader loaded from .bin (UseOffline={useOffline})." );

			Device.WaitIdle();
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	[TestMethod]
	public async Task MountVersionChangeReloadsPinnedErrorAndServerMaterials()
	{
		var gameContent = ContentFiles.FindGame();
		var core = gameContent.Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shader library" );

		var folder = Directory.CreateTempSubdirectory( "borealis-mount-reload-" ).FullName;
		try
		{
			var (surfaceBin, passBin) = await CompileServerBinShaders( folder, core );

			long mounts = 1;
			var mounted = false;
			var content = ContentFiles.FindGame();
			content.SourcesVersion = () => Interlocked.Read( ref mounts );
			content.Resolve = path =>
			{
				if ( !mounted ) return null;
				if ( path.Equals( "shaders/server_surface.shader_c", StringComparison.OrdinalIgnoreCase ) ) return surfaceBin;
				if ( path.Equals( "shaders/server_pass.shader_c", StringComparison.OrdinalIgnoreCase ) ) return passBin;
				return null;
			};
			content.ResolveSource = content.Resolve;

			using var backend = new BackendDevice( Device, content );
			backend.Passes.UseOffline = true;
			backend.Surfaces.UseOffline = true;

			const string surfaceMatPath = "materials/test/server_mount_surface.vmat";
			const string passMatPath = "materials/test/server_mount_pass.vmat";
			backend.ReplaceMaterial( surfaceMatPath, MaterialWithShader( surfaceMatPath, "shaders/server_surface.shader" ) );
			backend.ReplaceMaterial( passMatPath, MaterialWithShader( passMatPath, "shaders/server_pass.shader" ) );

			// Before server mount: materials fall back to error / null shader and are cached in sharedMaterials.
			var surfaceBefore = backend.LoadMaterial( surfaceMatPath );
			Assert.IsInstanceOfType<BackendMaterial>( surfaceBefore );
			Assert.IsNotNull( ((BackendMaterial)surfaceBefore).FellBack, "Unmounted surface material should start on error fallback." );

			var passMatBefore = backend.LoadMaterial( passMatPath ) as BackendMaterial;
			Assert.IsNotNull( passMatBefore );
			Assert.IsNotNull( passMatBefore.FellBack, "Unmounted pass material should start on error fallback." );

			var fromShaderBefore = backend.MaterialFromShader( "shaders/server_pass.shader" ) as BackendMaterial;
			Assert.IsNotNull( fromShaderBefore );
			Assert.IsNull( fromShaderBefore.Shader, "Unmounted MaterialFromShader should start with null shader." );

			// Join server: mount the compiled .bin shaders and advance Content.Version.
			mounted = true;
			Interlocked.Increment( ref mounts );

			var surfaceAfter = backend.LoadMaterial( surfaceMatPath );
			Assert.IsInstanceOfType<ConvertedMaterial>( surfaceAfter, "Mount change must replace pinned error fallback with the mounted Slang surface." );

			var fromShaderAfter = backend.MaterialFromShader( "shaders/server_pass.shader" ) as BackendMaterial;
			Assert.AreSame( fromShaderBefore, fromShaderAfter, "BackendMaterial from MaterialFromShader should reload in place." );
			Assert.IsNotNull( fromShaderAfter.Shader, "Mount change must populate MaterialFromShader's shader." );

			// Already-held error material refreshes automatically at frame start without a fresh LoadMaterial call.
			backend.BeginFrame();
			Assert.IsNull( passMatBefore.FellBack, "Frame start must refresh already-held mount-dependent error material." );
			Assert.IsNotNull( passMatBefore.Shader );
			Assert.IsFalse( passMatBefore.Shader.Name.Contains( "error", StringComparison.OrdinalIgnoreCase ) );

			// Leave server: unmount server shaders and advance Content.Version again.
			mounted = false;
			Interlocked.Increment( ref mounts );

			var surfaceUnmounted = backend.LoadMaterial( surfaceMatPath );
			Assert.IsInstanceOfType<BackendMaterial>( surfaceUnmounted, "Unmount must invalidate the server surface material." );
			Assert.IsNotNull( ((BackendMaterial)surfaceUnmounted).FellBack );

			var fromShaderUnmounted = backend.MaterialFromShader( "shaders/server_pass.shader" ) as BackendMaterial;
			Assert.AreSame( fromShaderBefore, fromShaderUnmounted );
			Assert.IsNull( fromShaderUnmounted.Shader, "Unmount must clear the unmounted server shader." );

			Device.WaitIdle();
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
