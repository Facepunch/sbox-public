using Borealis.Backend;
using Borealis.ShaderRuntime;
using Borealis.Slang;
using Borealis.Content;
using Borealis.Shaders;
using System.IO;
using System.Threading.Tasks;

namespace BorealisVulkanTests;

/// <summary>The real UI shader's offline projection agrees with the compiler-backed module path, without a GPU.</summary>
[TestClass]
[DoNotParallelize]
public class PrecompiledUiShaderTests
{
	[TestMethod]
	public async Task ExportedUiVariantsMatchCompilerBackedStagesAndRenderStates()
	{
		var files = ContentFiles.FindGame();
		var core = files.Roots.FirstOrDefault( root => File.Exists( Path.Combine( root, "shaders", "ui", "ui_basic.shader" ) ) );
		if ( core is null ) Missing.Content( "No core UI shaders" );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-ui-runtime-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		try
		{
			var shaderFolder = Path.Combine( core, "shaders" );
			var source = Path.Combine( shaderFolder, "ui", "ui_basic.shader" );
			var output = Path.Combine( folder, "ui_basic.shader_c" );
			var compiler = new SlangCompiler( EngineFolders.NativeIn( Path.GetDirectoryName( core ) ), [shaderFolder] ) { CacheFolder = folder };
			if ( File.Exists( source + "_c" ) ) File.Copy( source + "_c", output );
			else Assert.AreEqual( OfflineResult.Compiled, await compiler.CompileOfflineAsync( source, output, vertexDefines: [PassModules.NoVertexWaves] ) );
			await PassModules.ExportPrecompiled( compiler, source, output, shaderFolder );
			Assert.IsTrue( PrecompiledShaderArchive.HasProjection( output ) );
			var runtimeDescription = PrecompiledShaderArchive.Load( output );
			Assert.IsTrue( runtimeDescription.Programs.Sum( p => p.Variants.Length ) > 1 );

			foreach ( var waves in new[] { true, false } )
			{
				var old = new PassModules( null, files, null ) { VertexWaves = waves, CacheFolder = folder, CompileInBackground = false };
				var oldShader = old.Describe( source + "_c" );
				var runtime = new PrecompiledShaderModules( waves );
				var shader = runtime.Describe( output );
				CollectionAssert.AreEquivalent( oldShader.Modes.Select( m => m.Name ).ToArray(), shader.Modes.Select( m => m.Name ).ToArray() );
				foreach ( var mode in shader.Modes )
				foreach ( var blend in new[] { 0, 1, 3 } )
				foreach ( var noDepth in new[] { 0, 1 } )
				{
					int? Dynamic( string name ) => name switch { "D_WORLDPANEL" => 1, "D_NO_ZTEST" => noDepth, "D_BLENDMODE" => blend, _ => null };
					int? Attributes( string name ) => name == "HasScissoring" ? 1 : null;
					var expected = old.Compile( oldShader, oldShader.Modes.Single( m => m.Name == mode.Name ), [1], Dynamic, Attributes );
					var actual = runtime.Compile( shader, mode, [1], Dynamic, Attributes );
					Assert.IsNotNull( expected );
					Assert.AreNotSame( ModuleProgram.Pending, expected );
					CollectionAssert.AreEqual( StageBytes( expected.Vertex ), StageBytes( actual.Vertex ), $"Vertex: waves={waves}, mode={mode.Name}, blend={blend}, noDepth={noDepth}" );
					CollectionAssert.AreEqual( StageBytes( expected.Pixel ), StageBytes( actual.Pixel ), $"Pixel: waves={waves}, mode={mode.Name}, blend={blend}, noDepth={noDepth}" );
					if ( blend == 3 )
					{
						var alias = runtime.Compile( shader, mode, [1], name => name == "D_BLENDMODE" ? 999 : Dynamic( name ), Attributes );
						Assert.AreEqual( actual.Key, alias.Key, "Clamped aliases must preserve executable state and pipeline identity." );
					}
				}
			}
		}
		finally { Directory.Delete( folder, true ); }
	}

	static byte[] StageBytes( ModuleStage stage )
	{
		if ( stage is null ) return [];
		// Diagnostic names identify different cache paths; every executable field must agree exactly.
		var canonical = new ModuleStage
		{
			Type = stage.Type, Spirv = stage.Spirv, AttributeMap = stage.AttributeMap, ThreadGroupSize = stage.ThreadGroupSize,
			Constants = stage.Constants, GenericConstants = stage.GenericConstants, Resources = stage.Resources, Globals = stage.Globals,
			GlobalMembers = stage.GlobalMembers, ConstantBuffers = stage.ConstantBuffers, RenderStates = stage.RenderStates,
			Expansion = stage.Expansion, GpuDriven = stage.GpuDriven, RecordTextures = stage.RecordTextures
		};
		return PrecompiledShaderArchive.Write( [], new RuntimeShader
		{
			Programs = [new RuntimeProgram { Type = stage.Type, Variants = [new() { Stage = canonical }] }]
		} );
	}
}
