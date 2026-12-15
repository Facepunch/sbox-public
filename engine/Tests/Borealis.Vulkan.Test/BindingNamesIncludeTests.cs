using Borealis.Backend;
using Borealis.Content;
using Borealis.Shaders;
using Borealis.Slang;
using System.IO;
using System.Text.RegularExpressions;

namespace BorealisVulkanTests;

/// <summary>
/// <see cref="PassModule.BindingNames"/> reads every include the preprocessor follows, so a feature value no name of it
/// matches can't change a module's lines (what <c>ConvertedMaterial</c>'s attribute reads are shared by). Over every
/// shipped Slang shader, the lab's surfaces and the corpus folders in <c>SBOX_SHADER_CORPUS</c> (<c>;</c>-separated: their
/// Slang shaders and package <c>.shader_c</c> files, as the corpus gate reads them). Compiles nothing; no device.
/// </summary>
[TestClass]
public class BindingNamesIncludeTests
{
	[TestMethod]
	public void IncludeNamesReadsQuotedAndAngledIncludesAsThePreprocessor()
	{
		var text = "#include \"a.slangh\"\n  #  include <b.slangh> // b\n#if 0\n#include \"c.slangh\"\n#endif\n#define X 1\n#include\\\n \"d.slangh\"\n// #include \"e.slangh\"\n#includes \"f\"\n";
		CollectionAssert.AreEqual( new[] { "a.slangh", "b.slangh", "c.slangh", "d.slangh" }, PassPreprocessor.IncludeNames( text ).ToArray() );
	}

	[TestMethod]
	public void AnAngledIncludesNamesAreBindingNames()
	{
		var folder = Path.Combine( Path.GetTempPath(), "borealis-angled-include" );
		Directory.CreateDirectory( folder );
		File.WriteAllText( Path.Combine( folder, "angled.slangh" ), "#if F_ANGLED\nfloat angled;\n#endif\n" );
		var module = PassModule.FromText( Path.Combine( folder, "angled.shader" ), "#include <angled.slangh>\n[shader(\"pixel\")] float4 MainPs() : SV_Target { return 0; }\n", [folder] );
		Assert.IsTrue( module.BindingNames().Contains( "F_ANGLED" ) );
	}

	[TestMethod]
	public void EveryIncludeThePreprocessorFollowsIsScanned()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		var game = Path.GetDirectoryName( core );
		var shaders = Path.Combine( core, "shaders" );
		var folders = (Environment.GetEnvironmentVariable( "SBOX_SHADER_CORPUS" ) ?? "").Split( ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );
		var (slang, packages) = ShaderCorpus.Collect( game, folders, null );

		var modules = new List<(string Id, Func<PassModule> Read)>();
		// The library's headers too: a module of its own includes them as any surface does
		foreach ( var path in ShaderFormat.SlangSources( shaders, SearchOption.AllDirectories ).Order( StringComparer.Ordinal ) )
			modules.Add( (path, () => PassModule.Read( path, [shaders] )) );
		foreach ( var (id, path) in slang.Where( s => !s.Id.StartsWith( "core/", StringComparison.Ordinal ) && !s.Path.EndsWith( SlangOutput.Suffix, StringComparison.OrdinalIgnoreCase ) ) )
			modules.Add( (id, () => PassModule.Read( path, [Path.GetDirectoryName( path ), shaders] )) );
		var work = Path.Combine( Path.GetTempPath(), "borealis-include-scan" );
		Directory.CreateDirectory( work );
		foreach ( var (id, path, root) in packages ) modules.Add( (id, () => Package( id, path, root, shaders, work )) );

		var (read, sets, unscanned) = (0, 0, 0);
		var missed = new List<string>();
		foreach ( var (id, make) in modules )
		{
			PassModule module;
			try
			{
				module = make();
			}
			catch ( Exception )
			{
				continue;
			}

			if ( module is null ) continue;
			module.BindingNames();
			if ( module.ScannedIncludes is not { } scanned )
			{
				unscanned++;
				continue;
			}

			read++;
			foreach ( var stage in new[] { StageKind.Vertex, StageKind.Pixel, StageKind.Compute } )
			{
				// Every combo and feature at its first value, at its last, and each alone at its last
				var all = module.Features.Concat( module.Combos( stage ) ).GroupBy( c => c.Name ).Select( g => g.First() ).ToList();
				var values = new List<Dictionary<string, int>> { all.ToDictionary( c => c.Name, c => c.Min ), all.ToDictionary( c => c.Name, c => c.Max ) };
				foreach ( var one in all.Where( c => c.Max > c.Min ) )
				{
					var set = all.ToDictionary( c => c.Name, c => c.Min );
					set[one.Name] = one.Max;
					values.Add( set );
				}

				foreach ( var set in values )
				{
					sets++;
					foreach ( var include in module.IncludesRead( stage, set ) )
					{
						if ( !scanned.Contains( include ) ) missed.Add( $"{id} {stage}: {include}" );
					}
				}
			}
		}

		Assert.AreEqual( 0, missed.Count, string.Join( "\n", missed.Distinct().Take( 20 ) ) );
		Assert.IsTrue( read > 50, $"only {read} modules read" );
		Console.WriteLine( $"{read} modules ({modules.Count - read - unscanned} unreadable, {unscanned} from the offline record), {sets} value sets, {packages.Count} package shaders" );
	}

	/// <summary>A package shader's module, made from its embedded source as the corpus gate makes it; null when it has none it converts.</summary>
	static PassModule Package( string id, string path, string root, string shaders, string work )
	{
		var shader = Borealis.Source2.Shaders.Source2ShaderReader.LoadOutdated( path );
		if ( shader?.EmbeddedSource is not { } source || PassConverter.RefuseEmbedded( source ) is not null ) return null;
		var stem = Regex.Replace( Path.GetFileName( path ).Split( '.' )[0], "[^a-zA-Z0-9_]", "_" );
		var text = PassConverter.FromEmbedded( source, (shader.Features?.StaticCombos ?? []).Select( c => (c.Name, c.Min, c.Max) ), stem );
		var file = Path.Combine( work, $"{stem}.{(uint)id.GetHashCode()}.shader" );
		File.WriteAllText( file, text );
		return PassModule.FromText( file, text, [shaders, root] );
	}
}
