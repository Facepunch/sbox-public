using Borealis.Backend;
using Borealis.ShaderRuntime;
using Borealis.Slang;
using Borealis.Content;
using Borealis.Shaders;
using System.IO;
using System.Threading.Tasks;

namespace BorealisVulkanTests;

/// <summary>The real UI shader's cooked archive agrees with the authoring compiler and the game loader, without a GPU.</summary>
[TestClass]
[DoNotParallelize]
public class PrecompiledUiShaderTests
{
	[TestMethod]
	public void OfflineGraphIdentityTracksStageSetsAndVertexVariants()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( root => File.Exists( Path.Combine( root, "shaders", "ui", "ui_basic.shader" ) ) );
		if ( core is null ) Missing.Content( "No core UI shaders" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		var identity = SlangCompiler.OfflineIdentity( native, [] );
		StringAssert.Contains( identity, SlangCompiler.SurfaceStages );
		StringAssert.Contains( identity, SlangCompiler.PassStages );
		Assert.AreNotEqual( identity, SlangCompiler.OfflineIdentity( native, ["OTHER_VERTEX_VARIANT"] ) );
	}

	[TestMethod]
	[DataRow( "ui_basic.shader" )]
	[DataRow( "ui_backdropfilter.shader" )]
	public async Task ExportedUiVariantsMatchCompilerBackedStagesAndRenderStates( string fileName )
	{
		var files = ContentFiles.FindGame();
		var core = files.Roots.FirstOrDefault( root => File.Exists( Path.Combine( root, "shaders", "ui", "ui_basic.shader" ) ) );
		if ( core is null ) Missing.Content( "No core UI shaders" );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-ui-runtime-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		try
		{
			var shaderFolder = Path.Combine( core, "shaders" );
			var source = Path.Combine( shaderFolder, "ui", fileName );
			var output = Path.Combine( folder, fileName + "_c" );
			var compiler = new SlangCompiler( EngineFolders.NativeIn( Path.GetDirectoryName( core ) ), [shaderFolder] ) { CacheFolder = folder, UseOffline = false };
			Assert.AreEqual( OfflineResult.Compiled, await OfflineShaders.CompileArchive( compiler, source, output, shaderFolder, null ) );
			Assert.IsTrue( PrecompiledShaderArchive.IsCompiled( output ) );
			Assert.AreEqual( OfflineResult.UpToDate, await OfflineShaders.CompileArchive( compiler, source, output, shaderFolder, null ), "Build metadata stays in the compiler cache and recognizes an unchanged runtime artifact." );
			var runtimeDescription = PrecompiledShaderArchive.Load( output );
			Assert.IsTrue( runtimeDescription.Programs.Sum( p => p.Variants.Length ) > 1 );

			var genericVariants = 0;
			foreach ( var waves in new[] { true, false } )
			{
				var old = new PassModules( null, files, null ) { VertexWaves = waves, CacheFolder = folder, CompileInBackground = false, UseOffline = false };
				var oldShader = old.Describe( source + "_c" );
				var runtime = new PrecompiledShaderModules( waves );
				var shader = runtime.Describe( output );
				var runtimeCache = Path.Combine( folder, waves ? "game-waves" : "game-no-waves" );
				var game = new PassModules( null, new ContentFiles( folder ), null ) { VertexWaves = waves, CacheFolder = runtimeCache, CompileInBackground = false };
				var gameShader = game.Describe( output );
				Assert.IsFalse( File.Exists( output[..^2] ), "The game loader must have only the cooked shader." );
				CollectionAssert.AreEquivalent( oldShader.Modes.Select( m => m.Name ).ToArray(), shader.Modes.Select( m => m.Name ).ToArray() );
				foreach ( var mode in shader.Modes )
					foreach ( var blend in new[] { 0, 1, 3 } )
						foreach ( var noDepth in new[] { 0, 1 } )
						{
							int? Dynamic( string name ) => name switch { "D_WORLDPANEL" => 1, "D_NO_ZTEST" => noDepth, "D_BLENDMODE" => blend, "D_PANEL_OPACITY" => noDepth, _ => null };
							int? Attributes( string name ) => name == "HasScissoring" ? 1 : null;
							var expected = old.Compile( oldShader, oldShader.Modes.Single( m => m.Name == mode.Name ), [1], Dynamic, Attributes );
							var actual = runtime.Compile( shader, mode, [1], Dynamic, Attributes );
							var gameProgram = game.Compile( gameShader, gameShader.Modes.Single( m => m.Name == mode.Name ), [1], Dynamic, Attributes );
							Assert.IsNotNull( expected );
							Assert.AreNotSame( ModuleProgram.Pending, expected );
							CollectionAssert.AreEqual( StageBytes( expected.Vertex ), StageBytes( actual.Vertex ), $"Vertex: waves={waves}, mode={mode.Name}, blend={blend}, noDepth={noDepth}" );
							CollectionAssert.AreEqual( StageBytes( expected.Pixel ), StageBytes( actual.Pixel ), $"Pixel: waves={waves}, mode={mode.Name}, blend={blend}, noDepth={noDepth}" );
							CollectionAssert.AreEqual( StageBytes( actual.Vertex ), StageBytes( gameProgram.Vertex ), "The game and desktop must use the same cooked vertex stage." );
							CollectionAssert.AreEqual( StageBytes( actual.Pixel ), StageBytes( gameProgram.Pixel ), "The game and desktop must use the same cooked pixel stage." );
							var expectedGeneric = old.CompileGeneric( oldShader, oldShader.Modes.Single( m => m.Name == mode.Name ), [1], Dynamic, Attributes, wait: true );
							var actualGeneric = runtime.CompileGeneric( shader, mode, [1], Dynamic, Attributes );
							var gameGeneric = game.CompileGeneric( gameShader, gameShader.Modes.Single( m => m.Name == mode.Name ), [1], Dynamic, Attributes );
							Assert.AreEqual( expectedGeneric is null, actualGeneric is null, "Cooked shaders preserve generic pipeline stand-ins." );
							Assert.AreEqual( actualGeneric is null, gameGeneric is null );
							if ( expectedGeneric is not null )
							{
								genericVariants++;
								CollectionAssert.AreEqual( StageBytes( expectedGeneric.Vertex ), StageBytes( actualGeneric.Vertex ), "Generic vertex bindings and code match authoring." );
								CollectionAssert.AreEqual( StageBytes( expectedGeneric.Pixel ), StageBytes( actualGeneric.Pixel ), "Generic pixel bindings, code and render states match authoring." );
								CollectionAssert.AreEqual( StageBytes( actualGeneric.Vertex ), StageBytes( gameGeneric.Vertex ) );
								CollectionAssert.AreEqual( StageBytes( actualGeneric.Pixel ), StageBytes( gameGeneric.Pixel ) );
							}

							if ( blend == 3 )
							{
								var alias = runtime.Compile( shader, mode, [1], name => name == "D_BLENDMODE" ? 999 : Dynamic( name ), Attributes );
								Assert.AreEqual( actual.Key, alias.Key, "Clamped aliases must preserve executable state and pipeline identity." );
							}
						}
				Assert.AreEqual( 0, game.StagesCompiled, "Loading a cooked game shader must not compile stages." );
				Assert.IsFalse( Directory.Exists( runtimeCache ), "The game loader must not create a compiler cache." );
			}
			if ( fileName == "ui_backdropfilter.shader" ) Assert.IsTrue( genericVariants > 0, "The backdrop filter needs a cooked generic stand-in." );
		}
		finally { Directory.Delete( folder, true ); }
	}

	[TestMethod]
	public async Task MaterialOnlyFeaturesDoNotMultiplyVariants()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( root => File.Exists( Path.Combine( root, "shaders", "sbox", "pass.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shader library" );
		var folder = Directory.CreateTempSubdirectory().FullName;
		try
		{
			var shaderFolder = Path.Combine( core, "shaders" );
			var compiler = new SlangCompiler( EngineFolders.NativeIn( Path.GetDirectoryName( core ) ), [shaderFolder] ) { CacheFolder = folder, UseOffline = false };
			var source = Path.Combine( folder, "features.shader" );
			var output = source + "_c";
			File.WriteAllText( Path.Combine( folder, "state.slangh" ), "RenderState( CullMode, F_BACK ? NONE : BACK );" );
			File.WriteAllText( source, """
				#include "sbox/pass.slangh"
				Mode( Default );
				Feature( F_FILTER, 0..1, "Filter" );
				Feature( F_BACK, 0..1, "Cull" );
				Feature( F_STYLE, 0..1, "Style" );
				Feature( F_UNUSED, 0..1, "Unused" );
				Feature( F_UI, 0..1, "UI" );
				Feature( F_ATTRIBUTE, 0..1, "Attribute" );
				Feature( F_ATTRIBUTE_LINES, 0..1, "Attribute over lines" );
				StaticCombo( S_STYLE, F_STYLE, Sys( ALL ) );
				#include "state.slangh"
				BoolAttribute( DoNotCastShadows, ( F_ATTRIBUTE ) ? true : false );
				BoolAttribute( alphatest,
					F_ATTRIBUTE_LINES ? true : false );
				Texture2D g_Texture;
				float g_fOpacity < Default( 1 ); ActiveIf( (F_UI != 0) ); >;
				SamplerState g_Filter < Filter( F_FILTER ? POINT : TRILINEAR ); >;
				[shader( "pixel" )] float4 MainPs() : SV_Target0 { return g_Texture.Sample( g_Filter, float2( 0, 0 ) ) * g_fOpacity + S_STYLE; }
				""" );
			Assert.AreEqual( OfflineResult.Compiled, await OfflineShaders.CompileArchive( compiler, source, output, shaderFolder, null ) );
			var pixel = PrecompiledShaderArchive.Load( output ).Programs.Single( p => p.Type == ShaderProgramType.Pixel );
			Assert.AreEqual( 8, pixel.Variants.Length, "Only the sampler, render state and static combo multiply variants." );

			var runtime = new PrecompiledShaderModules();
			var shader = runtime.Describe( output );
			Assert.IsTrue( shader.FeatureIndex( "F_UNUSED" ) >= 0 && shader.FeatureIndex( "F_UI" ) >= 0 );
			byte[] Pixel( string feature = null )
			{
				var values = new int[shader.Features.StaticCombos.Length];
				if ( feature is not null ) values[shader.FeatureIndex( feature )] = 1;
				return StageBytes( runtime.Compile( shader, shader.Modes[0], values, null, null ).Pixel );
			}

			var baseline = Pixel();
			CollectionAssert.AreEqual( baseline, Pixel( "F_UNUSED" ) );
			CollectionAssert.AreEqual( baseline, Pixel( "F_UI" ) );
			CollectionAssert.AreEqual( baseline, Pixel( "F_ATTRIBUTE" ) );
			CollectionAssert.AreEqual( baseline, Pixel( "F_ATTRIBUTE_LINES" ) );
			foreach ( var feature in new[] { "F_FILTER", "F_BACK", "F_STYLE" } )
				CollectionAssert.AreNotEqual( baseline, Pixel( feature ), $"{feature} must select a different executable pixel variant." );
		}
		finally { Directory.Delete( folder, true ); }
	}

	[TestMethod]
	public void MissingCookedShaderDoesNotFallBackToSourceCompilation()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-missing-runtime-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		try
		{
			var source = Path.Combine( folder, "missing.shader" );
			File.WriteAllText( source, "#include \"sbox/pass.slangh\"\nMode( Forward );" );
			var cache = Path.Combine( folder, "cache" );
			var modules = new PassModules( null, new ContentFiles( folder ), null ) { VertexWaves = true, CacheFolder = cache };
			Assert.ThrowsException<InvalidDataException>( () => modules.Describe( source + "_c" ) );
			Assert.AreEqual( 0, modules.StagesCompiled );
			Assert.IsFalse( Directory.Exists( cache ) );
		}
		finally { Directory.Delete( folder, true ); }
	}

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void UnavailableOptionalVariantKeepsTheCpuVariantUsable( bool gpuDriven )
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-gpu-runtime-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		try
		{
			var output = Path.Combine( folder, "optional.shader_c" );
			var stage = new ModuleStage
			{
				Type = ShaderProgramType.Vertex,
				Spirv = [3, 2, 35, 7, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0]
			};
			File.WriteAllBytes( output, PrecompiledShaderArchive.Write( new RuntimeShader
			{
				Modes = [new() { Name = "Forward" }],
				Features = [new() { Name = "F_STYLE", Min = 0, Max = 1, FeatureIndex = 0 }],
				Programs = [new()
				{
					Type = ShaderProgramType.Vertex,
					LookupCombos = [new() { Name = gpuDriven ? "BOREALIS_GPU_DRIVEN" : "BOREALIS_GENERIC", Min = 0, Max = 1 }, new() { Name = "F_STYLE", Min = 0, Max = 1, Static = true, Feature = "F_STYLE" }],
					Variants =
					[
						new() { Values = [0, 0], Stage = stage }, new() { Values = [0, 1], Stage = stage },
						new() { Values = [1, 0], Stage = new() { Type = ShaderProgramType.Vertex, Spirv = stage.Spirv, GpuDriven = gpuDriven } },
						new() { Values = [1, 1], Unavailable = true }
					]
				}]
			} ) );
			var modules = new PrecompiledShaderModules();
			var shader = modules.Describe( output );
			Assert.AreEqual( gpuDriven, modules.HasGpuDriven( shader ) );
			ModuleProgram Optional( int style ) => gpuDriven
				? modules.CompileGpuDriven( shader, shader.Modes[0], [style], null, null )
				: modules.CompileGeneric( shader, shader.Modes[0], [style], null, null );
			Assert.IsNotNull( Optional( 0 )?.Vertex );
			Assert.IsNull( Optional( 1 ) );
			Assert.IsNotNull( modules.Compile( shader, shader.Modes[0], [1], null, null )?.Vertex );
		}
		finally { Directory.Delete( folder, true ); }
	}

	static byte[] StageBytes( ModuleStage stage )
	{
		if ( stage is null ) return [];
		// Diagnostic names identify different cache paths; every executable field must agree exactly.
		var canonical = new ModuleStage
		{
			Type = stage.Type,
			Spirv = stage.Spirv,
			AttributeMap = stage.AttributeMap,
			ThreadGroupSize = stage.ThreadGroupSize,
			Constants = stage.Constants,
			GenericConstants = stage.GenericConstants,
			Resources = stage.Resources,
			Globals = stage.Globals,
			GlobalMembers = stage.GlobalMembers,
			ConstantBuffers = stage.ConstantBuffers,
			RenderStates = stage.RenderStates,
			Expansion = stage.Expansion,
			GpuDriven = stage.GpuDriven,
			RecordTextures = stage.RecordTextures
		};
		return PrecompiledShaderArchive.Write( new RuntimeShader
		{
			Programs = [new RuntimeProgram { Type = stage.Type, Variants = [new() { Stage = canonical }] }]
		} );
	}
}
