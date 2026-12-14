using Borealis.Backend;
using Borealis.Content;
using Borealis.Slang;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// Slang's uniformity check runs only when asked (<see cref="SlangCompiler.ValidateUniformity"/>: <c>borealislab
/// -package-precompile</c>, <c>ShaderCompiler -slang -validate-uniformity</c>). A checked offline compile tells what the check
/// finds, with where; and its output says whether it was checked, so a checked run doesn't take an unchecked compile (or one
/// from before that was recorded) as already done, while an unchecked run takes any.
/// </summary>
[TestClass]
public class OfflineUniformityTests
{
	static string Core => ContentFiles.FindGame().Roots.First( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );

	static SlangCompiler Compiler( bool check, List<string> warnings = null, string cache = null ) => new( EngineFolders.NativeIn( Path.GetDirectoryName( Core ) ), [Path.Combine( Core, "shaders" )] )
	{
		CacheFolder = cache,
		UseOffline = false,
		ValidateUniformity = check,
		Warning = warnings is null ? null : message => { lock ( warnings ) warnings.Add( message ); },
	};

	/// <summary>
	/// The engine's ui_basic pass module, with <paramref name="pixel"/> added to its pixel stage before it returns, and the
	/// bindless header that code reads.
	/// </summary>
	static string Module( string pixel = "" ) => File.ReadAllText( Path.Combine( Core, "shaders", "ui", "ui_basic.shader" ) )
		.Replace( "#include \"sbox/ui/pixel.slangh\"", "#include \"sbox/ui/pixel.slangh\"\n#include \"sbox/classes/bindless.slangh\"", StringComparison.Ordinal )
		.Replace( "\treturn UI_CommonProcessing_Post(", pixel + "\treturn UI_CommonProcessing_Post(", StringComparison.Ordinal );

	static string Folder()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-offline-uniformity-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		return folder;
	}

	/// <summary>Slang's uniformity warning, as it writes it, read as one line with its file and line; other warnings aren't.</summary>
	[TestMethod]
	public void UniformityWarningsAreReadWithWhere()
	{
		const string diagnostics = """
			warning[E41012]: profile implicitly upgraded
			  --> /tmp/a/rock.shader:42:31
			   |
			42 | [shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
			   |                               ^^^^^^ entry point 'MainPs' uses additional capabilities
			---'
			warning[E41201]: argument might not be dynamic uniform
			  --> /tmp/a/rock.shader:51:36
			   |
			51 | o.vColor *= Bindless::GetTexture2D( nonUniform ).Sample( g_sAniso, i.vTexCoord.xy );
			   |                                   ^ argument for 'nIndex' might not be a dynamic uniform, use `asDynamicUniform()` to silence this warning.
			---'
			""";
		CollectionAssert.AreEqual( new[] { "/tmp/a/rock.shader(51): warning E41201: argument for 'nIndex' might not be a dynamic uniform, use `asDynamicUniform()` to silence this warning." }, ShaderApi.Uniformity( diagnostics ).ToArray() );
		Assert.AreEqual( 0, ShaderApi.Uniformity( "warning[E41012]: profile implicitly upgraded\n" ).Count() );
	}

	/// <summary>
	/// A pixel stage passing a per-pixel value where a dynamic uniform one is promised (a bindless index): checked, the compile
	/// succeeds and its warning (E41201) comes with the file and line; unchecked, nothing is said.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void CheckedOfflineCompileTellsWhatTheCheckFinds()
	{
		var folder = Folder();
		try
		{
			var source = Path.Combine( folder, "uniformity_test.shader" );
			File.WriteAllText( source, Module( Varying ) );

			var log = new List<string>();
			var unchecked_ = new List<string>();
			Assert.AreEqual( OfflineResult.Compiled, Compiler( false, unchecked_ ).CompileLegacyCacheAsync( source, Path.Combine( folder, "unchecked.shader_c" ), log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );
			Assert.IsFalse( unchecked_.Any( w => w.Contains( "E4120", StringComparison.Ordinal ) ), string.Join( "\n", unchecked_ ) );

			var warnings = new List<string>();
			Assert.AreEqual( OfflineResult.Compiled, Compiler( true, warnings ).CompileLegacyCacheAsync( source, Path.Combine( folder, "checked.shader_c" ), log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );
			var found = warnings.Where( w => w.Contains( "warning E41201", StringComparison.Ordinal ) ).ToList();
			Assert.IsTrue( found.Count > 0, $"the check's warning is told: {string.Join( "\n", warnings )}" );
			Assert.IsTrue( found.Any( w => w.Contains( "uniformity_test.shader(", StringComparison.OrdinalIgnoreCase ) ), $"with where: {string.Join( "\n", found )}" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A compiler nobody asked to check (every compile in the editor, the game and build-shaders) doesn't: a module the check
	/// warns about compiles without a word (and without the check's cost: the editor's startup compile measures that).
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void DefaultCompileDoesntCheck()
	{
		var folder = Folder();
		try
		{
			var source = Path.Combine( folder, "default_uniformity_test.shader" );
			File.WriteAllText( source, Module( Varying ) );
			var log = new List<string>();
			var warnings = new List<string>();
			var plain = new SlangCompiler( EngineFolders.NativeIn( Path.GetDirectoryName( Core ) ), [Path.Combine( Core, "shaders" )] ) { CacheFolder = null, UseOffline = false, Warning = message => { lock ( warnings ) warnings.Add( message ); } };
			Assert.IsFalse( plain.ValidateUniformity );
			Assert.AreEqual( OfflineResult.Compiled, plain.CompileLegacyCacheAsync( source, Path.Combine( folder, "default.shader_c" ), log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );
			Assert.IsFalse( warnings.Any( w => w.Contains( "E4120", StringComparison.Ordinal ) ), string.Join( "\n", warnings ) );

			var checkedWarnings = new List<string>();
			Assert.AreEqual( OfflineResult.Compiled, Compiler( true, checkedWarnings ).CompileLegacyCacheAsync( source, Path.Combine( folder, "checked.shader_c" ), log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );
			Assert.IsTrue( checkedWarnings.Any( w => w.Contains( "warning E41201", StringComparison.Ordinal ) ), $"asked, the check finds it: {string.Join( "\n", checkedWarnings )}" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	const string Varying = "\tUniformIndex nonUniform;\n\tnonUniform.index = int( i.vTexCoord.x * 64.0 );\n\to.vColor *= Bindless::GetTexture2D( nonUniform ).Sample( g_sAniso, i.vTexCoord.xy );\n";

	/// <summary>
	/// A checked offline compile sharing a stage cache with an unchecked one before it doesn't take the unchecked stages
	/// (their cache entries don't say the check didn't run): the check runs, and what it finds is told.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void CheckedCompileDoesntTakeUncheckedCachedStages()
	{
		var folder = Folder();
		try
		{
			var source = Path.Combine( folder, "shared_cache_uniformity_test.shader" );
			File.WriteAllText( source, Module( Varying ) );
			var cache = Path.Combine( folder, "cache" );
			var log = new List<string>();
			Assert.AreEqual( OfflineResult.Compiled, Compiler( false, cache: cache ).CompileLegacyCacheAsync( source, Path.Combine( folder, "out.shader_c" ), log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );

			var warnings = new List<string>();
			Assert.AreEqual( OfflineResult.Compiled, Compiler( true, warnings, cache ).CompileLegacyCacheAsync( source, Path.Combine( folder, "out.shader_c" ), log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );
			Assert.IsTrue( warnings.Any( w => w.Contains( "warning E41201", StringComparison.Ordinal ) && w.Contains( "shared_cache_uniformity_test.shader(", StringComparison.OrdinalIgnoreCase ) ), $"the check ran: {string.Join( "\n", warnings )}" );
			Assert.AreEqual( OfflineResult.UpToDate, Compiler( true, cache: cache ).CompileLegacyCacheAsync( source, Path.Combine( folder, "out.shader_c" ), log.Add ).GetAwaiter().GetResult() );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// An unchecked offline compile isn't taken as a checked one: a checked run compiles it again, and then finds its own up
	/// to date. An unchecked run takes its own as up to date, and a checked one too (the check changes no code).
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void CheckedRunsCompileUncheckedOutputsAgain()
	{
		var folder = Folder();
		try
		{
			var source = Path.Combine( folder, "checked_freshness_test.shader" );
			File.WriteAllText( source, Module() );
			var output = Path.Combine( folder, "out.shader_c" );
			var log = new List<string>();
			OfflineResult Run( bool check ) => Compiler( check ).CompileLegacyCacheAsync( source, output, log.Add ).GetAwaiter().GetResult();

			Assert.AreEqual( OfflineResult.Compiled, Run( false ), string.Join( "\n", log ) );
			Assert.AreEqual( OfflineResult.UpToDate, Run( false ), "unchecked again: its own" );
			Assert.AreEqual( OfflineResult.Compiled, Run( true ), "checked after unchecked: compiled again" );
			Assert.AreEqual( OfflineResult.UpToDate, Run( true ), "checked again: its own" );
			Assert.AreEqual( OfflineResult.UpToDate, Run( false ), "unchecked after checked: the same code" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
