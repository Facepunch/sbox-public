using Borealis.Backend;
using Borealis.Source2;
using Sandbox.ShaderCompiler;
using System.IO;
using MaterialLayout = Sandbox.ShaderCompiler.MaterialLayout;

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
}
