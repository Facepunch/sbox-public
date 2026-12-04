using Borealis.Backend;
using Borealis.Source2;
using Borealis.Slang;
using System.IO;
using MaterialLayout = Borealis.Slang.MaterialLayout;

namespace BorealisVulkanTests;

/// <summary>
/// Small rules of the shader compiler: the pass converter skips strings with escaped quotes in them, and a surface with
/// more <c>[Specialize]</c> features than a pipeline can be specialised for doesn't compile, naming the first field past
/// the limit.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SmallFixesTests
{
	/// <summary>A string with an escaped quote and a brace in it doesn't end the block the converter reads.</summary>
	[TestMethod]
	public void ConverterSkipsEscapedQuotes()
	{
		const string shader = "HEADER\n{\n\tDescription = \"escaped\";\n}\nMODES\n{\n\tDefault();\n}\nPS\n{\n"
			+ "\tstatic const string Note = \"a \\\" } b \\\\\";\n\tstatic const string Other = \"}\";\n"
			+ "\tfloat4 MainPs() : SV_Target0 { return 1; }\n}\n";
		var module = PassConverter.Convert( shader, "escaped" );
		StringAssert.Contains( module, "static const string Note = \"a \\\" } b \\\\\";" );
		StringAssert.Contains( module, "static const string Other = \"}\";" );
		StringAssert.Contains( module, "float4 MainPs() : SV_Target0" );
		var ps = module.IndexOf( "VFX_PROGRAM_PS", StringComparison.Ordinal );
		Assert.IsTrue( ps >= 0 && module.IndexOf( "MainPs", StringComparison.Ordinal ) > ps, "the whole block is the pixel program's:\n" + module );
	}

	/// <summary>The 49th <c>[Specialize]</c> feature is a compile error naming it, not left out.</summary>
	[TestMethod]
	public void TooManyFeaturesIsAnError()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is null ) Assert.Inconclusive( "No game content" );
		var bin = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( bin, EngineFolders.Library( "slang" ) ) ) ) Assert.Inconclusive( "The engine's Slang isn't built" );

		var folder = Path.Combine( Path.GetTempPath(), $"borealis-features-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		try
		{
			static string Surface( int count ) => "import sbox.surface.v1;\n\npublic struct Many : ISurface\n{\n"
				+ string.Concat( Enumerable.Range( 0, count ).Select( i => $"\t[Specialize] bool Use{i};\n" ) )
				+ "\n\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o )\n\t{\n\t\to.Albedo = Use0 ? 1 : 0;\n\t}\n}\n";
			var compiler = new SlangCompiler( bin, [Path.Combine( core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache" ) };

			var path = Path.Combine( folder, "many.slang" );
			File.WriteAllText( path, Surface( MaterialLayout.MaxFeatures ) );
			Assert.AreEqual( MaterialLayout.MaxFeatures, compiler.CompileSurface( path ).Material.Features.Count, "as many as a pipeline takes compile" );

			File.WriteAllText( path, Surface( MaterialLayout.MaxFeatures + 1 ) );
			var error = Assert.ThrowsException<ShaderCompileException>( () => compiler.CompileSurface( path ) );
			StringAssert.Contains( error.Errors, $"Many.Use{MaterialLayout.MaxFeatures}" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A stage with more samplers than vfx's 32 sampler bindings keeps one descriptor type a binding: Slang numbers the 33rd
	/// sampler onto the first texture's binding, which a set layout can describe only one of (the GPU then reads one through
	/// the other's descriptor), so the compiler binds it past the set's last binding, and every sampler is still described.
	/// </summary>
	[TestMethod]
	public void SamplersPastTheirRangeGetBindingsOfTheirOwn()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is null ) Assert.Inconclusive( "No game content" );
		var bin = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( bin, EngineFolders.Library( "slang" ) ) ) ) Assert.Inconclusive( "The engine's Slang isn't built" );

		var folder = Path.Combine( Path.GetTempPath(), $"borealis-samplers-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		try
		{
			const int samplers = 40, textures = 4;
			var source = "import sbox.surface.v1;\n\n"
				+ string.Concat( Enumerable.Range( 0, samplers ).Select( i => $"SamplerState g_sOverflow{i};\n" ) )
				+ string.Concat( Enumerable.Range( 0, textures ).Select( i => $"Texture2D g_tOverflow{i};\n" ) )
				+ "\npublic struct Overflow : ISurface\n{\n\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o )\n\t{\n\t\tfloat4 sum = 0;\n"
				+ string.Concat( Enumerable.Range( 0, samplers ).Select( i => $"\t\tsum += g_tOverflow{i % textures}.SampleLevel( g_sOverflow{i}, float2( 0.5, 0.5 ), 0 );\n" ) )
				+ "\t\to.Albedo = sum.rgb;\n\t}\n}\n";
			var path = Path.Combine( folder, "overflow.slang" );
			File.WriteAllText( path, source );
			var compiler = new SlangCompiler( bin, [Path.Combine( core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache" ) };

			var stages = compiler.CompileSurface( path ).Passes.Values.Select( p => p.Pixel ).Where( s => s?.Bindings.Any( b => b.Variable == "g_sOverflow0" ) == true ).ToList();
			Assert.IsTrue( stages.Count > 0, "a pass's pixel stage samples them" );
			foreach ( var stage in stages )
			{
				Assert.AreSame( stage.Spirv, Spirv.SeparateBindings( stage.Spirv ), $"{stage.Entry}: a binding has two descriptor kinds" );
				for ( int i = 0; i < samplers; i++ )
					Assert.IsTrue( stage.Bindings.Any( b => b.Variable == $"g_sOverflow{i}" && b.Kind == BindingKind.Sampler ), $"{stage.Entry}: g_sOverflow{i} isn't described" );
			}
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
