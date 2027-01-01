using Borealis.Content;
using Borealis.ShaderRuntime;
using Borealis.Slang;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// A shader's format told by content, never its name (<see cref="ShaderFormat"/>): a VFX source by its top-level blocks, a
/// Slang compile by <c>SLGC</c>. Every engine Slang file reads as Slang and every VFX <c>.shader</c> as VFX, whatever its
/// extension.
/// </summary>
[TestClass]
public class ShaderFormatTests
{
	[TestMethod]
	public void VfxSourceIsToldByItsTopLevelBlocks()
	{
		Assert.IsTrue( ShaderFormat.IsVfxSource( "HEADER\n{\n\tDescription = \"x\";\n}\nMODES\n{\n\tForward();\n}\nPS\n{\n\tfloat4 MainPs() : SV_Target0 { return 1; }\n}\n" ) );
		Assert.IsTrue( ShaderFormat.IsVfxSource( "COMMON { }\r\nCS\r\n{\r\n\tvoid MainCs() {}\r\n}" ), "a compute shader, CRLF" );
		Assert.IsFalse( ShaderFormat.IsVfxSource( "import sbox.surface.v1;\nstruct PS\n{\n\tfloat4 c;\n};\n" ), "a struct named PS isn't a block" );
		Assert.IsFalse( ShaderFormat.IsVfxSource( "// MODES { Forward(); }\n/* VS { } */\n#include \"sbox/pass.slangh\"\nMode( Default );\n" ), "blocks in comments" );
		Assert.IsFalse( ShaderFormat.IsVfxSource( "void f()\n{\n\tif ( x )\n\tPS\n\t{\n\t}\n}\n" ), "not at the top level" );
		Assert.IsFalse( ShaderFormat.IsVfxSource( "" ) );
	}

	[TestMethod]
	public void EveryVfxBlockMakesAVfxSource()
	{
		foreach ( var block in ShaderFormat.VfxBlocks )
		{
			Assert.IsTrue( ShaderFormat.IsVfxSource( $"{block}\n{{\n}}\n" ), block );
			Assert.IsTrue( ShaderFormat.IsVfxSource( $"// a comment\n\t{block} {{ }}\n" ), block + " indented, after a comment" );
			Assert.IsFalse( ShaderFormat.IsVfxSource( $"/* x */ {block} {{ }}\n" ), block + " after a comment on its line" );
			Assert.IsFalse( ShaderFormat.IsVfxSource( $"static const int {block} = 1;\n" ), block + " as a name" );
			Assert.IsFalse( ShaderFormat.IsVfxSource( $"\"{block} {{\"\n" ), block + " in a string" );
		}

		Assert.IsFalse( ShaderFormat.IsVfxSource( "import sbox.surface.v1;\nstruct HEADERS\n{\n};\n" ), "a longer name" );
		Assert.IsTrue( ShaderFormat.IsVfxSource( "HEADER\r\n{\r\n\tDescription = \"x { y\";\r\n}\r\nFEATURES\r\n{\r\n}\r\n" ), "braces in strings don't count" );
		Assert.AreEqual( ShaderFileKind.Vfx, ShaderFormat.ClassifyShaderText( "MODES { }" ) );
		Assert.AreEqual( ShaderFileKind.Slang, ShaderFormat.ClassifyShaderText( "import sbox.surface.v1;\n" ) );
		Assert.AreEqual( ShaderFileKind.Slang, ShaderFormat.ClassifyShaderText( "" ), "blank text isn't VFX" );
	}

	[TestMethod]
	public void FilesAreClassifiedByExtensionAndContent()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-format-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		try
		{
			string Write( string name, string text )
			{
				var path = Path.Combine( folder, name );
				File.WriteAllText( path, text );
				return path;
			}

			var vfx = Write( "legacy.shader", "HEADER\n{\n}\nPS\n{\n}\n" );
			var slang = Write( "surface.shader", "import sbox.surface.v1;\npublic struct S : ISurface {}\n" );
			Assert.AreEqual( ShaderFileKind.Vfx, ShaderFormat.Classify( vfx ) );
			Assert.AreEqual( ShaderFileKind.Slang, ShaderFormat.Classify( slang ) );
			Assert.AreEqual( ShaderFileKind.SlangModule, ShaderFormat.Classify( Write( "layers.slang", "module layers;\n" ) ) );
			Assert.AreEqual( ShaderFileKind.SlangHeader, ShaderFormat.Classify( Write( "common.slangh", "#pragma once\n" ) ) );
			Assert.AreEqual( ShaderFileKind.None, ShaderFormat.Classify( Path.Combine( folder, "missing.shader" ) ) );
			Assert.AreEqual( ShaderFileKind.None, ShaderFormat.Classify( Write( "notes.txt", "MODES { }" ) ) );

			// An edit that changes the format is seen: the answer is kept only while the file is unchanged
			File.WriteAllText( vfx, "#include \"sbox/pass.slangh\"\nMode( Default );\n" );
			File.SetLastWriteTimeUtc( vfx, DateTime.UtcNow.AddMinutes( 1 ) );
			Assert.AreEqual( ShaderFileKind.Slang, ShaderFormat.Classify( vfx ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>What a shader declares says whether materials can be made with it, which is what the material editor's picker lists.</summary>
	[TestMethod]
	public void MaterialShadersAreToldByWhatTheyDeclare()
	{
		static bool Material( string text ) => ShaderFormat.IsMaterialShader( "x.shader", text );
		const string Entries = "[shader( \"vertex\" )] float4 MainVs() : SV_Position { return 0; }\n[shader( \"pixel\" )] float4 MainPs() : SV_Target0 { return 1; }\n";
		const string Kernel = "[shader( \"compute\" )] [numthreads( 8, 8, 1 )] void MainCs() {}\n";

		Assert.IsTrue( Material( "import sbox.surface.v1;\npublic struct S : ISurface {}\n" ), "a surface, with or without fields" );
		Assert.IsTrue( Material( "[Material] struct P { float X; };\n" + Entries ), "a raw material module" );
		Assert.IsFalse( Material( "import sbox.surface.v1;\n[Hide, TwoSided]\npublic struct S : ISurface {}\n" ), "a hidden surface" );
		Assert.IsTrue( Material( "import sbox.surface.v1;\n// [Hide]\npublic struct S : ISurface {}\n" ), "a comment hides nothing" );

		Assert.IsFalse( Material( "import sbox.compute.v1;\n" + Kernel ), "compute" );
		Assert.IsFalse( Material( "import sbox.post.v1;\npublic struct P : IPostProcess { public float4 Shade( PostInput i ) { return 1; } }\n" ), "a post effect" );
		Assert.IsFalse( Material( "import sbox.pass.v1;\n[Feature] bool Lit;\nfloat Amount = 1;\n" + Entries ), "a pass the draw sets up" );
		Assert.IsTrue( Material( "import sbox.pass.v1;\n[Group( \"Grid\" ), Range( 0, 1 )] float Amount = 1;\n" + Entries ), "a pass with material values" );

		// Neither of the older forms says what it's for
		const string Pass = "#include \"sbox/pass.slangh\"\nMode( Forward );\n";
		Assert.IsTrue( Material( Pass + Entries ) );
		Assert.IsFalse( Material( Pass + Kernel ) );
		Assert.IsFalse( Material( "// HEADER: DevShader = true;\n" + Pass + Entries ) );
		Assert.IsTrue( Material( "// HEADER: DevShader = false;\n" + Pass + Entries ) );
		Assert.IsTrue( Material( "HEADER\n{\n\tDescription = \"x\";\n}\nPS\n{\n}\n" ) );
		Assert.IsFalse( Material( "HEADER\n{\n\tDevShader = true;\n}\nPS\n{\n}\n" ) );
		Assert.IsFalse( Material( "COMMON\n{\n}\nCS\n{\n}\n" ) );

		Assert.IsFalse( Material( "" ) );
	}

	/// <summary>The engine shaders every project's material editor lists. A pass, tool or stand-in surface turning up here needs hiding.</summary>
	[TestMethod]
	public void EngineMaterialShadersAreTheOnesToPick()
	{
		var shaders = Path.Combine( Checkout(), "game", "core", "shaders" );
		var listed = Directory.GetFiles( shaders, "*.shader", SearchOption.AllDirectories ).Where( ShaderFormat.IsMaterialShaderFile )
			.Select( f => Path.GetRelativePath( shaders, f ).Replace( '\\', '/' ).Replace( ".shader", "" ) ).Order( StringComparer.Ordinal );

		Assert.AreEqual( "blendable eyeball foliage fur glass line skin sky standard static_overlay vertex_color water water_simple", string.Join( ' ', listed ) );
	}

	/// <summary>A shader shipped compiled, without its source, is told by the module it embeds.</summary>
	[TestMethod]
	public void CompiledMaterialShadersAreToldByTheSourceTheyEmbed()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-format-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		try
		{
			bool Material( string name, string text )
			{
				var path = Path.Combine( folder, name + SlangOutput.Suffix );
				var source = text is null ? null : new ShaderSourceBundle { ApiLevel = 1, Files = [(name, text), ("shared.slangh", "import sbox.surface.v1;\npublic struct S : ISurface {}\n")] };
				File.WriteAllBytes( path, PrecompiledShaderArchive.Write( new RuntimeShader { Name = name }, source ) );
				return ShaderFormat.IsMaterialShaderFile( path );
			}

			Assert.IsTrue( Material( "surface.shader", "import sbox.surface.v1;\npublic struct S : ISurface {}\n" ) );
			Assert.IsFalse( Material( "post.shader", "import sbox.post.v1;\npublic struct P : IPostProcess {}\n" ), "only its module counts" );
			Assert.IsTrue( Material( "sourceless.shader", null ), "can't be told, so it's listed" );
			Assert.IsFalse( ShaderFormat.IsMaterialShaderFile( Path.Combine( folder, "missing.shader" ) ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>The checkout's root (the folder holding <c>game</c> and <c>engine</c>), or inconclusive.</summary>
	static string Checkout()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		var root = Path.GetDirectoryName( Path.GetDirectoryName( core ) );
		if ( !Directory.Exists( Path.Combine( root, "engine" ) ) ) Missing.Content( "No checkout around the game folder" );
		return root;
	}

	/// <summary>The legacy VFX <c>.shader</c> files the checkout ships: the test fixtures.</summary>
	static bool ExpectedVfx( string relative ) => relative.StartsWith( "engine/Tests/", StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// Every shader the checkout ships is classified as what it is: each <c>.shader</c> that's a test fixture reads as VFX
	/// and every other as Slang, and every <c>.slang</c> module's text reads as Slang. Compiled files beside them are told
	/// by their header.
	/// </summary>
	[TestMethod]
	public void EveryShippedShaderIsClassifiedRightly()
	{
		var root = Checkout();
		var wrong = new List<string>();
		var counts = new Dictionary<ShaderFileKind, int>();
		foreach ( var top in new[] { "game", "engine" } )
		{
			foreach ( var file in Directory.EnumerateFiles( Path.Combine( root, top ), "*", SearchOption.AllDirectories ) )
			{
				var relative = Path.GetRelativePath( root, file ).Replace( '\\', '/' );
				if ( relative.Contains( "/.", StringComparison.Ordinal ) || relative.Contains( "/bin/", StringComparison.Ordinal ) || relative.Contains( "/obj/", StringComparison.Ordinal ) || relative.StartsWith( "game/download/", StringComparison.OrdinalIgnoreCase ) ) continue;
				var shader = file.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase );
				if ( !shader && !file.EndsWith( ".slang", StringComparison.OrdinalIgnoreCase ) ) continue;

				var kind = ShaderFormat.ClassifyShaderText( File.ReadAllText( file ) );
				counts[kind] = counts.GetValueOrDefault( kind ) + 1;
				var expected = shader && ExpectedVfx( relative ) ? ShaderFileKind.Vfx : ShaderFileKind.Slang;
				if ( kind != expected ) wrong.Add( $"{relative}: {kind}, not {expected}" );
				if ( shader && ShaderFormat.Classify( file ) != expected ) wrong.Add( $"{relative}: classified {ShaderFormat.Classify( file )} by path" );

				var compiled = file + SlangOutput.Suffix;
				if ( File.Exists( compiled ) && ShaderFormat.IsSlangCompiledFile( compiled ) != (expected == ShaderFileKind.Slang) ) wrong.Add( $"{relative}_c: header says {(ShaderFormat.IsSlangCompiledFile( compiled ) ? "SLGC" : "vfx")}" );
			}
		}

		Console.WriteLine( string.Join( ", ", counts.Select( c => $"{c.Key} {c.Value}" ) ) );
		Assert.IsTrue( counts.GetValueOrDefault( ShaderFileKind.Slang ) > 100, "the engine's Slang shaders were found" );
		Assert.IsTrue( counts.GetValueOrDefault( ShaderFileKind.Vfx ) > 5, "the test fixtures were found" );
		Assert.AreEqual( 0, wrong.Count, string.Join( "\n", wrong ) );
	}

	/// <summary>
	/// More folders classified, from <c>SBOX_SHADER_CLASSIFY</c> (<c>;</c>-separated: another engine's content with its VFX
	/// shaders, a project, a package cache): each <c>.shader</c> by the rule and each <c>.shader_c</c> by its header, counted.
	/// Every file the rule calls Slang is listed with its first lines, so a wrong one shows. Inconclusive without the variable.
	/// </summary>
	[TestMethod]
	public void MoreFoldersAreClassified()
	{
		var folders = Environment.GetEnvironmentVariable( "SBOX_SHADER_CLASSIFY" )?.Split( ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) ?? [];
		if ( folders.Length == 0 ) Assert.Inconclusive( "SBOX_SHADER_CLASSIFY isn't set" );

		var counts = new Dictionary<string, int>();
		void Count( string what ) => counts[what] = counts.GetValueOrDefault( what ) + 1;
		foreach ( var folder in folders )
		{
			Assert.IsTrue( Directory.Exists( folder ), folder );
			foreach ( var file in Directory.EnumerateFiles( folder, "*", SearchOption.AllDirectories ) )
			{
				if ( file.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) )
				{
					var kind = ShaderFormat.Classify( file );
					Count( $".shader {kind}" );
					if ( kind == ShaderFileKind.Slang ) Console.WriteLine( $"Slang: {file}: {string.Join( " | ", File.ReadLines( file ).Where( l => l.Trim().Length > 0 ).Take( 3 ) )}" );
				}
				else if ( file.EndsWith( ".shader_c", StringComparison.OrdinalIgnoreCase ) )
				{
					Count( ShaderFormat.IsSlangCompiledFile( file ) ? ".shader_c SLGC" : ".shader_c vfx" );
				}
			}
		}

		foreach ( var (what, count) in counts.OrderBy( c => c.Key, StringComparer.Ordinal ) ) Console.WriteLine( $"{what}: {count}" );
	}

	/// <summary>Native's copy of the rule (materialsystem2's <c>s_VfxBlocks</c>, for <c>FindShaderModule</c>) names the same blocks.</summary>
	[TestMethod]
	public void NativeCopyOfTheRuleNamesTheSameBlocks()
	{
		var source = Path.Combine( Checkout(), "src", "materialsystem2", "material2.cpp" );
		if ( !File.Exists( source ) ) Missing.Content( "No native source" );
		var match = System.Text.RegularExpressions.Regex.Match( File.ReadAllText( source ), @"s_VfxBlocks\[\]\s*=\s*\{([^}]*)\}" );
		Assert.IsTrue( match.Success, "s_VfxBlocks is in material2.cpp" );
		var native = System.Text.RegularExpressions.Regex.Matches( match.Groups[1].Value, "\"([A-Z_]+)\"" ).Select( m => m.Groups[1].Value ).Order( StringComparer.Ordinal ).ToArray();
		CollectionAssert.AreEqual( ShaderFormat.VfxBlocks.Order( StringComparer.Ordinal ).ToArray(), native );
	}

	[TestMethod]
	public void EngineShadersReadAsTheirFormat()
	{
		var roots = ContentFiles.FindGame().Roots;
		var core = roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		var game = Path.GetDirectoryName( core );

		var slang = ShaderFormat.SlangSources( Path.Combine( core, "shaders" ), SearchOption.AllDirectories ).Concat( Directory.GetFiles( Path.Combine( core, "shaders" ), "*.slang", SearchOption.AllDirectories ) ).ToArray();
		Assert.IsTrue( slang.Length > 50 );
		var vfx = slang.Where( ShaderFormat.IsVfxSourceFile ).ToList();
		Assert.AreEqual( 0, vfx.Count, "Slang read as VFX: " + string.Join( ", ", vfx ) );

		var addons = Path.Combine( game, "addons" );
		var shaders = Directory.Exists( addons ) ? Directory.GetFiles( addons, "*.shader", SearchOption.AllDirectories ) : [];
		var vfxAddons = shaders.Where( ShaderFormat.IsVfxSourceFile ).ToList();
		Assert.AreEqual( 0, vfxAddons.Count, "the addons' shaders are all Slang: " + string.Join( ", ", vfxAddons ) );

		var compiled = slang.Where( s => s.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) ).Select( SlangOutput.PathOf ).Where( File.Exists ).ToList();
		if ( compiled.Count > 0 ) Assert.IsTrue( compiled.TrueForAll( ShaderFormat.IsSlangCompiledFile ), "an offline compile is SLGC" );

		// A compiled file beside a vfx source is a vfx compile (Slang sources compile to .shader_c too, so which the first few
		// files are depends on the folder's order)
		var vcs = Directory.GetFiles( game, "*.shader_c", SearchOption.AllDirectories )
			.Where( c => ShaderFormat.IsVfxSourceFile( c[..^SlangOutput.Suffix.Length] ) ).Take( 20 ).ToList();
		Assert.IsFalse( vcs.Exists( ShaderFormat.IsSlangCompiledFile ), "a vfx .shader_c isn't: " + string.Join( ", ", vcs.Where( ShaderFormat.IsSlangCompiledFile ) ) );
	}

	[TestMethod]
	public void SlangSourceBesideIsASlangShaderNeverAModule()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-format-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		try
		{
			File.WriteAllText( Path.Combine( folder, "legacy.shader" ), "MODES\n{\n\tDefault();\n}\nPS\n{\n}\n" );
			File.WriteAllText( Path.Combine( folder, "renamed.shader" ), "#include \"sbox/pass.slangh\"\nMode( Default );\n" );
			File.WriteAllText( Path.Combine( folder, "both.shader" ), "MODES\n{\n}\nVS\n{\n}\n" );
			File.WriteAllText( Path.Combine( folder, "both.slang" ), "#include \"sbox/pass.slangh\"\n" );

			Assert.IsNull( ShaderFormat.SlangSourceBeside( Path.Combine( folder, "legacy.shader_c" ) ) );
			Assert.AreEqual( Path.Combine( folder, "renamed.shader" ), ShaderFormat.SlangSourceBeside( Path.Combine( folder, "renamed.shader_c" ) ) );
			Assert.IsNull( ShaderFormat.SlangSourceBeside( Path.Combine( folder, "both.shader" ) ), "a .slang beside a VFX .shader is a module, not the shader" );
			Assert.IsNull( ShaderFormat.SlangSourceBeside( Path.Combine( folder, "missing.shader_c" ) ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
