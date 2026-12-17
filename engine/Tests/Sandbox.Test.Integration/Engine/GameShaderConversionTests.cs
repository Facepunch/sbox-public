using Sandbox.Engine.Shaders;
using Borealis.Slang;
using Sandbox.Tasks;
using System.IO;

namespace EngineTests;

/// <summary>
/// Game code's VFX shaders (<see cref="Shader.CompileAsync(string, string, System.Threading.CancellationToken)"/> with vfx's
/// <c>.shader</c> text) compile as the standalone module the converter makes of them, with Slang: there's no vfx to compile them.
/// </summary>
[TestClass]
public class GameShaderConversionTests
{
	const string Vfx = """
		HEADER
		{
			Description = "A game's VFX shader";
		}

		MODES
		{
			Default();
		}

		FEATURES
		{
		}

		COMMON
		{
			#include "system.fxc"
		}

		VS
		{
			#include "common.fxc"

			struct VS_INPUT
			{
				float3 vPositionOs : POSITION < Semantic( PosXyz ); >;
			};

			struct VS_OUTPUT
			{
				float4 vPositionPs : SV_Position;
			};

			VS_OUTPUT MainVs( VS_INPUT i )
			{
				VS_OUTPUT o;
				o.vPositionPs = float4( i.vPositionOs.xyz, 1.0 );
				return o;
			}
		}

		PS
		{
			#include "common.fxc"

			struct PS_INPUT
			{
				float4 vPositionPs : SV_Position;
			};

			float4 g_vTint < Attribute( "ConvertedTint" ); Default4( 1.0, 0.0, 0.0, 1.0 ); >;

			float4 MainPs( PS_INPUT i ) : SV_Target0
			{
				return g_vTint;
			}
		}
		""";

	static string Cached( string name ) => EngineFileSystem.Root.GetFullPath( $"/.source2/shadercache/compiled/tests/{name}.shader" );

	[TestMethod]
	[DoNotParallelize]
	public void GameCodeCanCompileSourceAndFilesDuringGameplay()
	{
		var files = FileSystem.CreateMemoryFileSystem();
		var getFiles = ShaderServices.FileSystem;
		var visible = LoadingScreen.IsVisible;
		var restricted = Borealis.Backend.OfflineShaders.RestrictClientCompiles;
		try
		{
			LoadingScreen.IsVisible = false;
			Borealis.Backend.OfflineShaders.RestrictClientCompiles = true;
			AsyncPump.RunSynchronously( () => Shader.CompileAsync( "tests/runtime_source", Vfx ) );
			Assert.IsTrue( ShaderFormat.IsSlangCompiledFile( Cached( "runtime_source" ) + "_c" ) );
			AsyncPump.RunSynchronously( () => Shader.CompileAsync( Vfx ) );

			files.CreateDirectory( "tests" );
			files.WriteAllText( "tests/from_file.shader", Vfx );
			AsyncPump.RunSynchronously( () => Shader.CompileFileAsync( files, "tests/from_file.shader" ) );
			Assert.IsTrue( ShaderFormat.IsSlangCompiledFile( Cached( "from_file" ) + "_c" ) );

			ShaderServices.FileSystem = () => files;
			files.WriteAllText( "tests/from_game.shader", """
				#include "sbox/pass.slangh"
				Mode( Default );
				[shader("pixel")]
				float4 MainPs() : SV_Target0 { return 1; }
				""" );
			AsyncPump.RunSynchronously( () => Shader.CompileFileAsync( "tests/from_game.shader" ) );
			Assert.IsTrue( ShaderFormat.IsSlangCompiledFile( Cached( "from_game" ) + "_c" ) );
			Assert.IsFalse( LoadingScreen.IsVisible );
			Assert.IsNull( LoadingScreen.ShaderStatus );
		}
		finally
		{
			Borealis.Backend.OfflineShaders.RestrictClientCompiles = restricted;
			ShaderServices.FileSystem = getFiles;
			LoadingScreen.IsVisible = visible;
			files.Dispose();
		}
	}

	/// <summary>The cache holds the module the VFX text makes, compiled by Slang.</summary>
	[TestMethod]
	public void VfxSourceCompilesAsAStandaloneModule()
	{
		AsyncPump.RunSynchronously( () => GameShaders.CompileSource( "tests/converted_vfx", Vfx, default ) );

		var source = Cached( "converted_vfx" );
		Assert.IsTrue( File.Exists( source ), source );
		Assert.IsTrue( GameShaders.IsSlang( File.ReadAllText( source ) ), "The cache holds the VFX text, not its module" );
		Assert.IsTrue( ShaderFormat.IsSlangCompiledFile( source + "_c" ), "Not compiled by Slang" );
	}

	/// <summary>A VFX shader with a geometry stage compiles without it, its vertex stage feeding its pixel stage.</summary>
	[TestMethod]
	public void GeometryStageIsDropped()
	{
		var geometry = Vfx.ReplaceLineEndings( "\n" ).Replace( "PS\n{", "GS\n{\n\t[maxvertexcount( 3 )] void MainGs() {}\n}\n\nPS\n{" );
		Assert.AreNotEqual( Vfx.ReplaceLineEndings( "\n" ), geometry );

		AsyncPump.RunSynchronously( () => GameShaders.CompileSource( "tests/geometry_vfx", geometry, default ) );
		Assert.IsTrue( ShaderFormat.IsSlangCompiledFile( Cached( "geometry_vfx" ) + "_c" ), "Not compiled by Slang" );
	}

	/// <summary>A VFX shader the converter doesn't take fails its compile with the converter's reason.</summary>
	[TestMethod]
	public void RefusedVfxSourceSaysWhy()
	{
		var vertexOnly = Vfx.ReplaceLineEndings( "\n" ).Replace( "PS\n{", "XS\n{" );
		Assert.AreNotEqual( Vfx.ReplaceLineEndings( "\n" ), vertexOnly );

		var e = Assert.ThrowsException<Sandbox.ShaderCompileException>( () => AsyncPump.RunSynchronously( () => GameShaders.CompileSource( "tests/refused_vfx", vertexOnly, default ) ) );
		StringAssert.Contains( string.Join( "\n", e.Errors ), "no pixel or compute stage" );
	}
}
