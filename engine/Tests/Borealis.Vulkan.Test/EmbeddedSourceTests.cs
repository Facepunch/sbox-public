using Borealis.Backend;
using Borealis.Shaders;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BorealisVulkanTests;

/// <summary>
/// Shaders an older engine compiled (a package's, docs/reference/borealis-pass-modules.md): their stages come from a pass module made
/// from the source embedded in the file, compiled here (nothing recompiles the file); and the same variants come out as the
/// current file's.
/// </summary>
[TestClass]
[DoNotParallelize]
public class EmbeddedSourceTests : GpuTest
{
	// A pass shader kept as a .shader by the tests (unlit, a UI pass: Content/vfx, compiled in Content/shaders), so there is a current .shader_c to compare with
	const string Shader = "shaders/unlit.shader";

	[TestMethod]
	public async Task ShippedMountNeverCompilesEmbeddedSource()
	{
		var folder = Folder();
		try
		{
			var core = Directory.CreateDirectory( Path.Combine( folder, "core" ) ).FullName;
			var errors = new List<string>();
			var passes = new PassModules( null, new Borealis.Content.ContentFiles( core ), null ) { UseOffline = true, Error = errors.Add };
			var file = Path.Combine( folder, "mounts", "Test", "Mounts", "example.shader_c" );
			Directory.CreateDirectory( Path.GetDirectoryName( file ) );
			File.WriteAllBytes( file, Outdated( ShaderFileTests.Files.Read( Shader ), Embedded( File.ReadAllText( Source() ) ) ) );
			var result = await passes.CompileMounted( "Test", [file], () => true, () => throw new AssertFailedException( "Mount started Slang" ) );
			Assert.AreEqual( 0, result.Stages );
			StringAssert.Contains( errors.Single(), "build-mount" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// unlit as a package would ship it from an older engine: the ABI epoch it was compiled for isn't this one, and
	/// each program's source is embedded as the compiler embeds it. It loads and draws from that source, the variant the
	/// same as the current file's, and nothing recompiles it.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void OutdatedShaderDrawsFromItsEmbeddedSource( bool cooked )
	{
		var folder = Folder();
		try
		{
			using var backend = Backend( folder, out var current );
			backend.Passes.UseOffline = cooked;
			var errors = new List<string>();
			backend.Passes.Error = errors.Add;

			Write( folder, Outdated( current, Embedded( File.ReadAllText( Source() ) ) ) );
			if ( cooked ) backend.Passes.CompileMounted( "package", Directory.GetFiles( Path.Combine( folder, "shaders" ) ), () => true ).GetAwaiter().GetResult();
			var shader = backend.Shaders.Load( "shaders/package_vignette.shader" );
			Assert.IsNotNull( shader );
			Assert.IsNotNull( shader.Outdated, "read as it is, outdated" );

			var classic = Classic( backend, current );
			var module = backend.Shaders.Variant( shader, "Default", [] );
			Assert.IsTrue( module is { FromModule: true }, "drawn from its embedded source" );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
			var differences = PassModuleTests.Compare( classic, module ).ToList();
			Assert.AreEqual( 0, differences.Count, string.Join( "\n", differences ) );
			Assert.IsTrue( Directory.EnumerateFiles( Path.Combine( folder, "embedded" ), "package_vignette.*.shader" ).Any(), "the module is written down" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A material's variants are told apart by every attribute a stage from its embedded source specializes on, also one the
	/// file's compiled programs don't list (an older compiler's, as Little Railways' floor has no <c>DDGI_Enabled</c>): the
	/// first variant made widens the key, so a value set later makes its own variant instead of finding the first one's.
	/// </summary>
	[TestMethod]
	public void EmbeddedSpecializationKeysTheMaterialsVariants()
	{
		var folder = Folder();
		try
		{
			using var backend = Backend( folder, out var current );
			var errors = new List<string>();
			backend.Passes.Error = errors.Add;

			const string sample = "o.vColor = i.vColor.rgba * g_tColor.Sample( g_sDefault, vTexCoord.xy );";
			var source = File.ReadAllText( Source() ).Replace( "\r\n", "\n" );
			Assert.IsTrue( source.Contains( sample, StringComparison.Ordinal ) && source.Contains( "\t// Main ---", StringComparison.Ordinal ), "unlit's source has changed" );
			source = source.Replace( "\t// Main ---", "\tint g_nTestSpecialized < Attribute( \"TestSpecialized\" ); Default( 0 ); SpecializedConstant(); >;\n\t// Main ---", StringComparison.Ordinal )
				.Replace( sample, sample + "\n\t\tif ( g_nTestSpecialized != 0 ) o.vColor.rgb = 0;", StringComparison.Ordinal );
			Write( folder, Outdated( current, Embedded( source ) ) );
			var shader = backend.Shaders.Load( "shaders/package_vignette.shader" );
			Assert.IsNotNull( shader?.Outdated );

			using var material = new BackendMaterial( "Specialized test", shader, null, null );
			Assert.IsFalse( Keyed( material ), "unlit's compiled programs don't list it" );

			static bool Keyed( BackendMaterial material ) => material.Inputs.Specialization.Any( s => s.Name == "TestSpecialized" );
			var value = 1;
			ShaderVariant Make( string key ) => material.Variant( backend.Shaders, "Default", key, static _ => null, name => name == "TestSpecialized" ? value : null );
			Assert.IsTrue( Make( "Default" ) is { FromModule: true }, string.Join( "\n", errors ) );
			Assert.IsTrue( Keyed( material ), "the stage's specialization keys the material's variants" );

			value = 0;
			var off = Make( "Default" );
			value = 1;
			var on = Make( "Default;#TestSpecialized=1" );
			Assert.AreNotSame( off, on );
			Assert.AreSame( off, Make( "Default" ), "kept under its key" );
			Assert.IsFalse( off.Pixel.Constants.SequenceEqual( on.Pixel.Constants ), "each made with its value" );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 2 )]
	[DataRow( 3 )]
	public void OnlyPreBorealisProgramsCanBeConverted( int abi )
	{
		var bytes = OutdatedBlock( ShaderFileTests.Files.Read( Shader ), null, abi );
		Assert.IsNotNull( Borealis.Source2.Shaders.Source2ShaderReader.ReadOutdated( bytes ).Outdated );
		Assert.ThrowsException<ShaderOutdatedException>( () => Borealis.Source2.Shaders.Source2ShaderReader.Read( bytes ) );
	}

	[TestMethod]
	[DataRow( -1 )]
	[DataRow( 0 )]
	[DataRow( 5 )]
	public void UnknownLayoutsAreRejectedEvenDuringLoading( int abi )
	{
		var bytes = OutdatedBlock( ShaderFileTests.Files.Read( Shader ), null, abi );
		var error = Assert.ThrowsException<InvalidDataException>( () => Borealis.Source2.Shaders.Source2ShaderReader.ReadOutdated( bytes ) );
		StringAssert.Contains( error.Message, $"unsupported GPU layout ABI {abi}" );
	}

	[TestMethod]
	public void OldContainerWithCurrentLayoutDoesNotRequireConversion()
	{
		var bytes = ShaderFileTests.Files.Read( Shader ).ToArray();
		BinaryPrimitives.WriteUInt16LittleEndian( bytes.AsSpan( 6 ), ShaderFile.ResourceVersion - 1 );
		Assert.IsNull( Borealis.Source2.Shaders.Source2ShaderReader.Read( bytes ).Outdated );
	}

	[TestMethod]
	public void CookedPackageNeverCompilesOnDrawAndReusesPreparedStages()
	{
		var folder = Folder();
		try
		{
			using ( var cold = Backend( folder, out var current ) )
			{
				cold.Passes.UseOffline = true;
				Write( folder, Outdated( current, Embedded( File.ReadAllText( Source() ) ) ) );
				var files = Directory.GetFiles( Path.Combine( folder, "shaders" ), "*.shader_c" );
				var errors = new List<string>();
				cold.Passes.Error = errors.Add;
				var counts = Borealis.Slang.SlangCompiler.Counts;
				Assert.AreEqual( 0, cold.Passes.CompileMounted( "package", files, () => false ).GetAwaiter().GetResult().Stages );
				var shader = cold.Shaders.Load( "shaders/package_vignette.shader" );
				Assert.IsTrue( shader.Outdated.Contains( "GPU layout ABI" ) );
				Assert.IsNull( cold.Passes.Compile( shader, shader.Mode( "Default" ), [], null, null ) );
				Assert.IsTrue( errors.Any( e => e.Contains( "loading screen" ) ), string.Join( "\n", errors ) );
				Assert.AreEqual( counts, Borealis.Slang.SlangCompiler.Counts );
				int updates = 0;
				var prepared = cold.Passes.CompileMounted( "package", files, () => true, () =>
				{
					Interlocked.Increment( ref updates );
					return new MemoryStream();
				} ).GetAwaiter().GetResult();
				Assert.IsTrue( prepared.Stages > 0 && prepared.Failed == 0, prepared.ToString() );
				Assert.IsTrue( updates > 0, "A real conversion must acquire the loading screen." );
			}
			using var warm = Backend( folder, out _ );
			warm.Passes.UseOffline = true;
			var before = Borealis.Slang.SlangCompiler.Counts;
			var cached = Directory.GetFiles( Path.Combine( folder, "shaders" ), "*.shader_c" );
			warm.Passes.CompileMounted( "package", cached, () => true, () =>
				throw new AssertFailedException( "Cached SPIR-V must never show the shader update label." ) ).GetAwaiter().GetResult();
			var ready = warm.Shaders.Load( "shaders/package_vignette.shader" );
			Assert.IsTrue( warm.Shaders.Variant( ready, "Default", [] ) is { FromModule: true } );
			Assert.AreEqual( before, Borealis.Slang.SlangCompiler.Counts );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A package's outdated shaders compile as it mounts (<see cref="PassModules.CompileMounted"/>): each mode's first stages,
	/// on the compile threads, so the first draw finds them made and compiles nothing; a shader whose source doesn't compile
	/// is told once, by package, and a file that isn't outdated or has no source is left alone.
	/// </summary>
	[TestMethod]
	public void PackageShadersCompileOnMount()
	{
		var folder = Folder();
		try
		{
			using var backend = Backend( folder, out var current );
			var errors = new List<string>();
			backend.Passes.Error = errors.Add;
			var compiles = new List<string>();
			backend.Passes.Info = compiles.Add;
			backend.Passes.UseOffline = false;
			backend.Passes.StandIns = false;

			Write( folder, Outdated( current, Embedded( File.ReadAllText( Source() ) ) ) );
			var broken = Embedded( File.ReadAllText( Source() ) );
			broken["VFX_PROGRAM_PS"] = broken["VFX_PROGRAM_PS"].Replace( "MainPs(", "MainPs( NotAType t," );
			Write( folder, Outdated( current, broken ), "package_broken" );
			Write( folder, Outdated( current, null ), "package_nosource" );
			Write( folder, current, "package_current" );

			var files = new[] { "package_vignette", "package_broken", "package_nosource", "package_current" }.Select( n => Path.Combine( folder, "shaders", $"{n}.shader_c" ) ).ToList();
			var mounted = backend.Passes.CompileMounted( "Test Package", files ).GetAwaiter().GetResult();
			Assert.AreEqual( 4, mounted.Files );
			Assert.AreEqual( 2, mounted.Modules, "the two with source" );
			Assert.AreEqual( 1, mounted.NoModule );
			Assert.IsTrue( mounted.Stages > 0 && mounted.Failed > 0 && mounted.Failed < mounted.Stages, $"{mounted}" );
			Assert.IsTrue( errors.Count > 0 && errors.TrueForAll( e => e.StartsWith( "Test Package: package_broken.shader_c doesn't compile", StringComparison.Ordinal ) ), string.Join( "\n", errors ) );

			// Each stage compiled on mount is logged as compiled from embedded source
			Assert.IsTrue( compiles.Any( c => c.Contains( "run-time shader compile: package_vignette.", StringComparison.Ordinal ) && c.Contains( "(embedded source)", StringComparison.Ordinal ) ), string.Join( "\n", compiles ) );

			// The first draw compiles nothing more
			compiles.Clear();
			var shader = backend.Shaders.Load( "shaders/package_vignette.shader" );
			Assert.IsTrue( backend.Shaders.Variant( shader, "Default", [] ) is { FromModule: true }, "drawn from its embedded source" );
			Assert.AreEqual( 0, compiles.Count( c => c.Contains( "run-time shader compile", StringComparison.Ordinal ) ), string.Join( "\n", compiles ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A mount compiles each shader for the feature combinations its package's materials give it, the most used first, so a
	/// material's first draw finds its stages made and compiles nothing; with no material naming a shader, its features'
	/// first values.
	/// </summary>
	[TestMethod]
	public void PackageShadersCompileOnMountForTheirMaterials()
	{
		var folder = Folder();
		try
		{
			using var backend = Backend( folder, out var current );
			var errors = new List<string>();
			backend.Passes.Error = errors.Add;
			var compiles = new List<string>();
			backend.Passes.Info = compiles.Add;
			backend.Passes.UseOffline = false;
			backend.Passes.StandIns = false;

			Write( folder, Outdated( current, Embedded( File.ReadAllText( Source() ) ) ) );
			var file = Path.Combine( folder, "shaders", "package_vignette.shader_c" );
			static Borealis.Source2.Materials.MaterialFile Material( string name, int translucent ) => new()
			{
				Name = name,
				Shader = "shaders/package_vignette.shader",
				Ints = new Dictionary<string, int> { ["F_TRANSLUCENT"] = translucent },
				Floats = new Dictionary<string, float>(),
				Vectors = new Dictionary<string, float[]>(),
				Textures = new Dictionary<string, string>(),
				IntAttributes = new Dictionary<string, int>(),
				ShaderVersion = 1,
			};

			var sets = PassModules.FeatureSets( Borealis.Source2.Shaders.Source2ShaderReader.LoadOutdated( file ), [Material( "a", 1 ), Material( "b", 0 ), Material( "c", 1 )] );
			Assert.AreEqual( 2, sets.Count, "each combination once" );
			var translucent = Borealis.Source2.Shaders.Source2ShaderReader.LoadOutdated( file ).FeatureIndex( "F_TRANSLUCENT" );
			Assert.AreEqual( 1, sets[0][translucent], "the most used first" );

			var mounted = backend.Passes.CompileMounted( "Test Package", [file], () => [Material( "glass", 1 )] ).GetAwaiter().GetResult();
			Assert.IsTrue( mounted.Stages > 0 && mounted.Failed == 0, $"{mounted}" );

			compiles.Clear();
			var shader = backend.Shaders.Load( "shaders/package_vignette.shader" );
			var features = new int[shader.Features.StaticCombos.Length];
			features[shader.FeatureIndex( "F_TRANSLUCENT" )] = 1;
			Assert.IsTrue( backend.Shaders.Variant( shader, "Default", features ) is { FromModule: true }, "drawn from its embedded source" );
			Assert.AreEqual( 0, compiles.Count( c => c.Contains( "run-time shader compile", StringComparison.Ordinal ) ), string.Join( "\n", compiles ) );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A stage a mount queued behind the draws' compiles (a background priority) is moved ahead of the rest when a draw asks
	/// for it, and the draw takes the same compile; and the module a mount made is the one the draw uses, not made again.
	/// </summary>
	[TestMethod]
	public void DrawAskingForAMountedStageMovesItAhead()
	{
		var folder = Folder();
		try
		{
			using var backend = Backend( folder, out var current );
			backend.Passes.UseOffline = false;
			backend.Passes.StandIns = false;
			Write( folder, Outdated( current, Embedded( File.ReadAllText( Source() ) ) ) );

			var mountedShader = Borealis.Source2.Shaders.Source2ShaderReader.LoadOutdated( Path.Combine( folder, "shaders", "package_vignette.shader_c" ) );
			var module = backend.Passes.ModuleOf( mountedShader );
			var drawn = backend.Shaders.Load( "shaders/package_vignette.shader" );
			Assert.AreSame( module, backend.Passes.ModuleOf( drawn ), "one module for both reads of the file" );

			var (kind, values) = PassModules.FirstStages( module, mountedShader, true ).First();
			var priority = Borealis.Slang.CompilePriority.Background();
			var queued = backend.Passes.Start( module, kind, values, asked: false, priority: priority );
			Assert.IsNotNull( queued );
			var asked = backend.Passes.Start( module, kind, new Dictionary<string, int>( values ) );
			Assert.AreSame( queued, asked, "the same compile" );
			Assert.IsTrue( priority.Urgent, "moved ahead once a draw asked" );
			queued.GetAwaiter().GetResult();
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A module made from a package's embedded source reads its includes from the content as the compiler does (a
	/// header in a content root's <c>shaders</c> folder), not only the core shaders: a combo the package's header declares is
	/// the module's, and a header the package ships stands for itself rather than a stand-in.
	/// </summary>
	[TestMethod]
	public void EmbeddedModuleReadsTheContentsHeaders()
	{
		var folder = Folder();
		var roots = Borealis.Slang.SlangCompiler.ContentRoots;
		try
		{
			Directory.CreateDirectory( Path.Combine( folder, "shaders", "packagelib" ) );
			File.WriteAllText( Path.Combine( folder, "shaders", "packagelib", "test_combo.hlsl" ), "DynamicCombo( D_PACKAGE_TEST, 0..1, Sys( ALL ) );\n" );
			Directory.CreateDirectory( Path.Combine( folder, "environmentsystems", "shaders" ) );
			File.WriteAllText( Path.Combine( folder, "environmentsystems", "shaders", "tonemap_exempt.hlsl" ), "float4 MarkTonemapExempt( float4 c, float e ) { return c; }\n" );
			Borealis.Slang.SlangCompiler.ContentRoots = [folder];

			using var backend = Backend( folder, out var current );
			backend.Passes.UseOffline = false;
			backend.Passes.StandIns = false;
			var source = Embedded( File.ReadAllText( Source() ) );
			source["VFX_PROGRAM_PS"] = Regex.Replace( source["VFX_PROGRAM_PS"], @"(?m)^(\s*)PS_OUTPUT MainPs\(", "$1#include \"packagelib/test_combo.hlsl\"\n$1#include \"environmentsystems/shaders/tonemap_exempt.hlsl\"\n$1PS_OUTPUT MainPs(", RegexOptions.None, TimeSpan.FromSeconds( 1 ) );
			Assert.IsTrue( source["VFX_PROGRAM_PS"].Contains( "packagelib/test_combo.hlsl", StringComparison.Ordinal ), "unlit's source has changed" );
			Write( folder, Outdated( current, source ) );

			var shader = backend.Shaders.Load( "shaders/package_vignette.shader" );
			var module = backend.Passes.ModuleOf( shader );
			Assert.IsNotNull( module );
			Assert.IsTrue( module.Combos( Borealis.Slang.StageKind.Pixel ).Any( c => c.Name == "D_PACKAGE_TEST" ), string.Join( ", ", module.Combos( Borealis.Slang.StageKind.Pixel ).Select( c => c.Name ) ) );
			Assert.IsFalse( module.Text.Contains( "sbox/standins/", StringComparison.Ordinal ), "the package's own header, not the stand-in" );
		}
		finally
		{
			Borealis.Slang.SlangCompiler.ContentRoots = roots;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A file with no embedded source (an older compiler's) and one whose source block is damaged both draw a stand-in, but
	/// are told apart: the damaged one's report says so (<see cref="Borealis.Slang.ConversionReport.SourceProblem"/>)
	/// and it's told once as an error; the missing one is the stand-in's ordinary note.
	/// </summary>
	[TestMethod]
	public void MissingAndDamagedEmbeddedSourceAreToldApart()
	{
		var folder = Folder();
		try
		{
			using var backend = Backend( folder, out var current );
			var errors = new List<string>();
			backend.Passes.Error = errors.Add;
			backend.Passes.UseOffline = false;
			Write( folder, Outdated( current, null ), "package_nosource" );
			Write( folder, OutdatedBlock( current, Encoding.UTF8.GetBytes( "{ \"Programs\": { \"VFX_PROGRAM_PS\": " ) ), "package_damaged" );

			var missing = Borealis.Source2.Shaders.Source2ShaderReader.LoadOutdated( Path.Combine( folder, "shaders", "package_nosource.shader_c" ) );
			Assert.IsNull( missing.EmbeddedSource );
			Assert.IsNull( missing.EmbeddedSourceProblem, "no block: nothing wrong with the file" );
			var damaged = Borealis.Source2.Shaders.Source2ShaderReader.LoadOutdated( Path.Combine( folder, "shaders", "package_damaged.shader_c" ) );
			Assert.IsNull( damaged.EmbeddedSource );
			StringAssert.Contains( damaged.EmbeddedSourceProblem, "damaged" );

			var missingReport = backend.Passes.ReportOf( backend.Shaders.Load( "shaders/package_nosource.shader" ) );
			Assert.AreEqual( Borealis.Slang.ConversionSource.StandIn, missingReport.Source );
			Assert.IsNull( missingReport.SourceProblem );
			var damagedReport = backend.Passes.ReportOf( backend.Shaders.Load( "shaders/package_damaged.shader" ) );
			Assert.AreEqual( Borealis.Slang.ConversionSource.StandIn, damagedReport.Source );
			StringAssert.Contains( damagedReport.SourceProblem, "damaged" );

			Assert.AreEqual( 1, errors.Count( e => e.Contains( "package_damaged", StringComparison.Ordinal ) && e.Contains( "damaged", StringComparison.Ordinal ) ), string.Join( "\n", errors ) );
			Assert.IsFalse( errors.Any( e => e.Contains( "package_nosource", StringComparison.Ordinal ) ), string.Join( "\n", errors ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// The shader corpus converts a package <c>.shader_c</c> as the device does (<see cref="PassModules.Conversion"/>): one with
	/// embedded source compiles with the combinations checked, one with none compiles the stand-in the device draws (it was
	/// skipped before), and a damaged one is an error rather than a skip.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void CorpusConvertsPackageShadersAsTheDeviceDoes()
	{
		var folder = Folder();
		try
		{
			using ( Backend( folder, out var current ) )
			{
				Write( folder, Outdated( current, Embedded( File.ReadAllText( Source() ) ) ) );
				Write( folder, Outdated( current, null ), "package_nosource" );
				Write( folder, OutdatedBlock( current, Encoding.UTF8.GetBytes( "not json" ) ), "package_damaged" );
			}

			var core = ShaderFileTests.Files.Roots.First( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
			var shaders = Path.Combine( core, "shaders" );
			var compiler = new Borealis.Slang.SlangCompiler( EngineFolders.NativeIn( Path.GetDirectoryName( core ) ), [shaders, folder] ) { CacheFolder = Path.Combine( folder, "corpus" ), UseOffline = false };
			var modules = Path.Combine( folder, "modules" );
			Directory.CreateDirectory( modules );
			ShaderCorpus.Result Package( string name ) => ShaderCorpus.Package( compiler, $"package/test/{name}.shader_c", Path.Combine( folder, "shaders", $"{name}.shader_c" ), shaders, folder, modules );

			var embedded = Package( "package_vignette" );
			Assert.AreEqual( "ok", embedded.Status, embedded.Detail );
			var standIn = Package( "package_nosource" );
			Assert.AreEqual( "ok", standIn.Status, standIn.Detail );
			StringAssert.Contains( standIn.Detail, "stand-in" );
			var damaged = Package( "package_damaged" );
			Assert.AreEqual( "error", damaged.Status, damaged.Detail );
			StringAssert.Contains( damaged.Detail, "damaged" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Many threads asking for the same cold stage at once (a mount and the first draws) start one compile and share its task.
	/// </summary>
	[TestMethod]
	public void OverlappingAsksForAColdStageCompileOnce()
	{
		var folder = Folder();
		try
		{
			using var backend = Backend( folder, out var current );
			backend.Passes.UseOffline = false;
			backend.Passes.StandIns = false;
			Write( folder, Outdated( current, Embedded( File.ReadAllText( Source() ) ) ) );
			var shader = backend.Shaders.Load( "shaders/package_vignette.shader" );
			var module = backend.Passes.ModuleOf( shader );
			var (kind, values) = PassModules.FirstStages( module, shader, true ).First();

			var before = backend.Passes.CompilesStarted;
			var tasks = new System.Threading.Tasks.Task<Borealis.Slang.CompiledPassStage>[16];
			using var go = new ManualResetEventSlim();
			var threads = Enumerable.Range( 0, tasks.Length ).Select( i => new Thread( () =>
			{
				go.Wait();
				tasks[i] = i % 2 == 0 ? backend.Passes.StartForMount( module, kind, new Dictionary<string, int>( values ) ) : backend.Passes.Start( module, kind, new Dictionary<string, int>( values ) );
			} ) ).ToList();
			threads.ForEach( t => t.Start() );
			go.Set();
			threads.ForEach( t => t.Join() );

			Assert.AreEqual( 1, backend.Passes.CompilesStarted - before, "one compile" );
			var started = tasks.Where( t => t is not null ).Distinct().ToList();
			Assert.AreEqual( 1, started.Count, "one task for every ask" );
			started[0].GetAwaiter().GetResult();
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A mount's compiles no draw has asked for don't count in <see cref="PassModules.Compiling"/>, so a scene that's ready
	/// isn't held behind a package's unused variants; once a draw asks for one, it counts.
	/// </summary>
	[TestMethod]
	public void UnusedMountCompilesDontHoldALoad()
	{
		var folder = Folder();
		try
		{
			using var backend = Backend( folder, out var current );
			backend.Passes.UseOffline = false;
			backend.Passes.StandIns = false;
			Write( folder, Outdated( current, Embedded( File.ReadAllText( Source() ) ) ) );
			var shader = backend.Shaders.Load( "shaders/package_vignette.shader" );
			var module = backend.Passes.ModuleOf( shader );
			var stages = PassModules.FirstStages( module, shader, true ).ToList();

			var tasks = stages.Select( s => backend.Passes.StartForMount( module, s.Kind, s.Values ) ).ToList();
			var compiling = backend.Passes.Compiling;
			var pending = tasks.Count( t => t is { IsCompleted: false } );
			Assert.AreEqual( 0, compiling, $"{pending} mount compiles still running, none asked for" );

			var asked = backend.Passes.Start( module, stages[0].Kind, new Dictionary<string, int>( stages[0].Values ) );
			if ( !asked.IsCompleted ) Assert.IsTrue( backend.Passes.Compiling >= 1, "asked for: it counts" );
			foreach ( var t in tasks ) t?.GetAwaiter().GetResult();
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// With a stage budget just big enough for the default draw of the shader a material uses, that's what the mount compiles,
	/// whatever the order of the files: a shader no material names comes after.
	/// </summary>
	[TestMethod]
	public void MountBudgetGoesToTheShadersMaterialsUse()
	{
		var folder = Folder();
		var budget = PassModules.MaxMountStages;
		try
		{
			using var backend = Backend( folder, out var current );
			var compiles = new List<string>();
			backend.Passes.Info = compiles.Add;
			backend.Passes.UseOffline = false;
			backend.Passes.StandIns = false;
			var source = Embedded( File.ReadAllText( Source() ) );
			Write( folder, Outdated( current, source ), "a_unused" );
			Write( folder, Outdated( current, source ), "package_vignette" );
			var material = new Borealis.Source2.Materials.MaterialFile
			{
				Name = "used",
				Shader = "shaders/package_vignette.shader",
				Ints = new Dictionary<string, int> { ["F_TRANSLUCENT"] = 1 },
				Floats = new Dictionary<string, float>(),
				Vectors = new Dictionary<string, float[]>(),
				Textures = new Dictionary<string, string>(),
				IntAttributes = new Dictionary<string, int>(),
				ShaderVersion = 1,
			};

			var shader = Borealis.Source2.Shaders.Source2ShaderReader.LoadOutdated( Path.Combine( folder, "shaders", "package_vignette.shader_c" ) );
			var features = new int[shader.Features.StaticCombos.Length];
			features[shader.FeatureIndex( "F_TRANSLUCENT" )] = 1;
			PassModules.MaxMountStages = PassModules.MountStages( backend.Passes.ModuleOf( shader ), shader, true, features ).Count( s => s.Rank == 0 );

			var files = new[] { "a_unused", "package_vignette" }.Select( n => Path.Combine( folder, "shaders", $"{n}.shader_c" ) ).ToList();
			backend.Passes.CompileMounted( "Test Package", files, () => [material] ).GetAwaiter().GetResult();

			compiles.Clear();
			var drawn = backend.Shaders.Load( "shaders/package_vignette.shader" );
			Assert.IsTrue( backend.Shaders.Variant( drawn, "Default", features ) is { FromModule: true } );
			Assert.AreEqual( 0, compiles.Count( c => c.Contains( "run-time shader compile", StringComparison.Ordinal ) ), string.Join( "\n", compiles ) );
		}
		finally
		{
			PassModules.MaxMountStages = budget;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Two files whose stand-ins are the same module (one with no source, one damaged) each keep their own report, in either
	/// load order.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void FilesSharingAModuleKeepTheirOwnReports( bool damagedFirst )
	{
		var folder = Folder();
		try
		{
			using var backend = Backend( folder, out var current );
			backend.Passes.UseOffline = false;
			Directory.CreateDirectory( Path.Combine( folder, "shaders", "a" ) );
			Directory.CreateDirectory( Path.Combine( folder, "shaders", "b" ) );
			File.WriteAllBytes( Path.Combine( folder, "shaders", "a", "same.shader_c" ), Outdated( current, null ) );
			File.WriteAllBytes( Path.Combine( folder, "shaders", "b", "same.shader_c" ), OutdatedBlock( current, Encoding.UTF8.GetBytes( "not json" ) ) );

			Borealis.Slang.ConversionReport Report( string sub ) => backend.Passes.ReportOf( backend.Shaders.Load( $"shaders/{sub}/same.shader" ) );
			var (missing, damaged) = damagedFirst ? (Report( "b" ) is var d ? (Report( "a" ), d) : default) : (Report( "a" ), Report( "b" ));
			Assert.IsNull( missing.SourceProblem );
			StringAssert.Contains( damaged.SourceProblem, "damaged" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	const string Rock = "shaders/surface_test_rock.shader";

	/// <summary>
	/// A package's material shader made into a <c>.shader</c> again from its embedded source (each program blanked in place)
	/// converts to the same surface as its own <c>.shader</c> does.
	/// </summary>
	[TestMethod]
	public void EmbeddedSourceConvertsAsItsShaderDoes()
	{
		var text = File.ReadAllText( Source( Rock ) );
		var compiled = Borealis.Source2.Shaders.Source2ShaderReader.Read( ShaderFileTests.Files.Read( Rock ), Rock );
		var features = (compiled.Features?.StaticCombos ?? []).Select( c => (c.Name, c.Min, c.Max) );

		var direct = Borealis.Slang.ShaderConverter.Convert( text, "surface_test_rock" );
		var shader = Borealis.Slang.ShaderConverter.ReconstructEmbedded( Embedded( text ), features );
		var embedded = Borealis.Slang.ShaderConverter.Convert( shader, "surface_test_rock" );
		Assert.IsNotNull( direct.Source, string.Join( "; ", direct.Notes ) );
		Assert.AreEqual( Normalized( direct.Source ), Normalized( embedded.Source ) );

		static string Normalized( string source ) => Regex.Replace( source, @"\s+", " " ).Trim();
	}

	/// <summary>
	/// A stage the cache already has is drawn by the first background draw of a fresh device: its compile comes back finished,
	/// so the stage isn't left pending behind a continuation.
	/// </summary>
	[TestMethod]
	public void CachedStageDrawsOnTheFirstBackgroundDraw()
	{
		var folder = Folder();
		try
		{
			using ( var first = Backend( folder, out var current ) )
			{
				first.Passes.UseOffline = false;
				first.Passes.StandIns = false;
				Write( folder, Outdated( current, Embedded( File.ReadAllText( Source() ) ) ) );
				Assert.IsTrue( first.Shaders.Variant( first.Shaders.Load( "shaders/package_vignette.shader" ), "Default", [] ) is { FromModule: true } );
			}

			using var backend = Backend( folder, out _ );
			backend.Passes.UseOffline = false;
			backend.Passes.StandIns = false;
			backend.Passes.CompileInBackground = true;
			var shader = backend.Shaders.Load( "shaders/package_vignette.shader" );
			Assert.IsTrue( backend.Shaders.Variant( shader, "Default", [] ) is { FromModule: true }, "drawn at once from the cache" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A mount's stage is never counted in <see cref="PassModules.Compiling"/>, even while its compile is being started: a load
	/// polling it from another thread never sees it.
	/// </summary>
	[TestMethod]
	public void MountStagesAreNeverCountedWhileStarting()
	{
		var folder = Folder();
		try
		{
			using var backend = Backend( folder, out var current );
			backend.Passes.UseOffline = false;
			backend.Passes.StandIns = false;
			Write( folder, Outdated( current, Embedded( File.ReadAllText( Source() ) ) ) );
			var shader = backend.Shaders.Load( "shaders/package_vignette.shader" );
			var module = backend.Passes.ModuleOf( shader );
			var stages = PassModules.FirstStages( module, shader, true ).ToList();

			var done = false;
			var seen = 0;
			var poll = new Thread( () =>
			{
				while ( !System.Threading.Volatile.Read( ref done ) ) seen = Math.Max( seen, backend.Passes.Compiling );
			} );
			poll.Start();
			var tasks = stages.Select( s => backend.Passes.StartForMount( module, s.Kind, s.Values ) ).ToList();
			foreach ( var t in tasks ) t?.GetAwaiter().GetResult();
			System.Threading.Volatile.Write( ref done, true );
			poll.Join();
			Assert.AreEqual( 0, seen );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A package shader compiled offline from its <c>.shader_c</c> (<see cref="PassModules.CompileEmbeddedOfflineAsync"/>, as
	/// publishing or an import job does for a package): the resulting runtime archive is copied to a mount with no source
	/// or compiler cache. The package mounts and draws with no compile at
	/// run time, whether the offline compile checked uniformity (<c>-package-precompile</c>) or not (every other compile),
	/// on a device with wave operations in vertex shaders or without (whose vertex stages are asked for with NoVertexWaves).
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	[DataRow( true, true )]
	[DataRow( true, false )]
	[DataRow( false, true )]
	[DataRow( false, false )]
	public void EmbeddedModuleReadsAnOfflineCompileBesideIt( bool checkUniformity, bool vertexWaves )
	{
		var folder = Folder();
		try
		{
			using ( Backend( folder, out var current ) ) Write( folder, Outdated( current, Embedded( File.ReadAllText( Source() ) ) ) );

			var core = ShaderFileTests.Files.Roots.First( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
			var offline = new Borealis.Slang.SlangCompiler( EngineFolders.NativeIn( Path.GetDirectoryName( core ) ), [Path.Combine( core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "offline" ), UseOffline = false, ValidateUniformity = checkUniformity };
			var log = new List<string>();
			var result = PassModules.CompileEmbeddedOfflineAsync( Path.Combine( folder, "shaders", "package_vignette.shader_c" ), Path.Combine( folder, "embedded" ), offline, log.Add ).GetAwaiter().GetResult();
			Assert.AreEqual( Borealis.Slang.OfflineResult.Compiled, result, string.Join( "\n", log ) );

			var cookedRoot = Path.Combine( folder, "cooked" );
			var cooked = Path.Combine( cookedRoot, "shaders", "package_vignette.shader_c" );
			Directory.CreateDirectory( Path.GetDirectoryName( cooked ) );
			File.Copy( Path.Combine( folder, "embedded", "package_vignette.shader_c" ), cooked );
			using var backend = new BackendDevice( Device, new Borealis.Content.ContentFiles( [cookedRoot, .. ShaderFileTests.Files.Roots] ) );
			backend.Passes.CacheFolder = Path.Combine( folder, "passes2" );
			backend.Passes.VertexWaves = vertexWaves;
			var compiles = new List<string>();
			backend.Passes.Info = compiles.Add;
			var mounted = backend.Passes.CompileMounted( "Test Package", [cooked] ).GetAwaiter().GetResult();
			Assert.IsTrue( mounted.Stages == 0 && mounted.Failed == 0, $"A cooked package has no compiler jobs: {mounted}" );
			var shader = backend.Shaders.Load( "shaders/package_vignette.shader" );
			Assert.IsTrue( backend.Shaders.Variant( shader, "Default", [] ) is { FromModule: true }, "drawn from the cooked archive without source" );
			Assert.AreEqual( 0, backend.Passes.StagesCompiled );
			Assert.IsFalse( Directory.Exists( Path.Combine( folder, "passes2" ) ) );
			Assert.AreEqual( 0, compiles.Count( c => c.Contains( "run-time shader compile", StringComparison.Ordinal ) ), string.Join( "\n", compiles ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// An outdated shader whose embedded source doesn't compile draws the error shader, as native's material system draws a
	/// material whose shader won't load (Mouse Fishing's toon characters), not nothing; one with no source doesn't load.
	/// Nothing recompiles either.
	/// </summary>
	[TestMethod]
	public void OutdatedShaderThatWontLoadDrawsTheErrorShader()
	{
		var folder = Folder();
		try
		{
			using var backend = Backend( folder, out var current );
			backend.Passes.Error = _ => { };
			var unloaded = new List<string>();
			backend.Shaders.Unloaded = unloaded.Add;

			var broken = Embedded( File.ReadAllText( Source() ).Replace( "return o;", "return oo;" ) );
			Write( folder, Outdated( current, broken ), "package_unloadable" );
			var shader = backend.Shaders.Load( "shaders/package_unloadable.shader" );
			Assert.IsNotNull( shader?.Outdated );

			var variant = backend.Shaders.Variant( shader, "Default", [] );
			Assert.IsNotNull( variant, $"draws something ({string.Join( "; ", unloaded )})" );
			StringAssert.Contains( variant.Shader.Name, "error" );
			Assert.AreSame( variant, backend.Shaders.Variant( shader, "Default", [] ) );
			Assert.AreEqual( 1, unloaded.Count, "said once" );

			// No source at all, with stand-ins off (OutdatedShaderWithNoSourceDrawsAStandIn): it doesn't load
			backend.Passes.StandIns = false;
			Write( folder, Outdated( current, null ), "package_nosource" );
			Assert.IsNull( backend.Shaders.Load( "shaders/package_nosource.shader" ) );
			Assert.AreEqual( 2, unloaded.Count, string.Join( "; ", unloaded ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A compiled file that won't load (an older engine's with no source, stand-ins off) is a miss like any other: a module
	/// written for its path afterwards (a creator dropping the .shader beside it) loads once it's told written.
	/// </summary>
	[TestMethod]
	public void ShaderThatWontLoadIsFoundOnceAModuleIsWritten()
	{
		var folder = Folder();
		try
		{
			using var backend = Backend( folder, out var current );
			backend.Passes.StandIns = false;
			var unloaded = new List<string>();
			backend.Shaders.Unloaded = unloaded.Add;
			Write( folder, Outdated( current, null ), "package_rejected" );
			Assert.IsNull( backend.Shaders.Load( "shaders/package_rejected.shader" ) );
			Assert.IsNull( backend.Shaders.Load( "shaders/package_rejected.shader" ), "kept as not found" );
			Assert.AreEqual( 1, unloaded.Count, string.Join( "; ", unloaded ) );

			var core = ShaderFileTests.Files.Roots.First( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
			var module = Path.Combine( folder, "shaders", "package_rejected.shader" );
			File.WriteAllText( module, File.ReadAllText( Path.Combine( core, "shaders", "ui", "ui_basic.shader" ) ) );
			backend.Shaders.FileWritten( module );
			var loaded = backend.Shaders.Load( "shaders/package_rejected.shader" );
			Assert.IsNotNull( loaded, "the module written for it loads" );
			Assert.IsTrue( loaded.ModuleOnly );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// An outdated shader with no embedded source has nothing to convert: it loads and draws from a stand-in module
	/// (<see cref="PassModules.StandInSource"/>; unlit has features and a colour texture, so its stand-in is the plain lit
	/// material coloured by <c>g_tColor</c>) instead of the error shader, and says so once.
	/// </summary>
	[TestMethod]
	public void OutdatedShaderWithNoSourceDrawsAStandIn()
	{
		var folder = Folder();
		try
		{
			using var backend = Backend( folder, out var current );
			var errors = new List<string>();
			backend.Passes.Error = errors.Add;
			var info = new List<string>();
			backend.Passes.Info = info.Add;

			Write( folder, Outdated( current, null ), "package_nosource" );
			var shader = backend.Shaders.Load( "shaders/package_nosource.shader" );
			Assert.IsNotNull( shader?.Outdated );
			Assert.IsNull( shader.EmbeddedSource );

			var variant = backend.Shaders.Variant( shader, "Default", [] );
			Assert.IsTrue( variant is { FromModule: true }, "drawn from the stand-in" );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
			Assert.AreEqual( 1, info.Count( l => l.Contains( "package_nosource.shader_c: it has no source to convert: a stand-in that draws a plain lit material (colour from g_tColor)", StringComparison.Ordinal ) ), string.Join( "\n", info ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A shader with a Slang module and no compiled file at all: it loads by its path from what the module declares (its
	/// MODES lines, combos) and draws from the module, the variant the same as unlit's own; with modules off it has
	/// nothing to draw.
	/// </summary>
	[TestMethod]
	public void ShaderWithOnlyAModuleLoads()
	{
		var folder = Folder();
		try
		{
			using var backend = Backend( folder, out var current );
			var errors = new List<string>();
			backend.Passes.Error = errors.Add;
			File.Copy( Path.Combine( Fixtures.Core, "shaders", "unlit.shader" ), Path.Combine( folder, "shaders", "moduleonly_vignette.shader" ) );

			var shader = backend.Shaders.Load( "shaders/moduleonly_vignette.shader" );
			Assert.IsNotNull( shader, "found by its module" );
			Assert.IsTrue( shader.ModuleOnly );
			CollectionAssert.AreEqual( new[] { "Default" }, shader.Modes.Select( m => m.Name ).ToArray() );
			Assert.AreSame( shader, backend.Shaders.Load( "shaders/moduleonly_vignette.shader" ) );

			var module = backend.Shaders.Variant( shader, "Default", [] );
			Assert.IsTrue( module is { FromModule: true } );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
			var differences = PassModuleTests.Compare( Classic( backend, current ), module ).ToList();
			Assert.AreEqual( 0, differences.Count, string.Join( "\n", differences ) );

			Assert.IsNull( backend.Shaders.Load( "shaders/moduleonly_missing.shader" ), "no module, no shader" );
			backend.SlangPasses = false;
			Assert.IsNull( backend.Shaders.Variant( shader, "Forward", [] ), "nothing to draw without its module" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Every package shader in <c>PACKAGE_SHADERS</c> (a folder of outdated <c>.shader_c</c>) against its recompiled copy
	/// of the same file name in <c>PACKAGE_UPGRADED</c>: whether its embedded source compiles, and how its variants differ,
	/// each mode at its first combos and no features. The report goes to <c>PACKAGE_REPORT</c>. Inconclusive without them.
	/// </summary>
	[TestMethod]
	public void PackageShadersMatchTheirRecompiles()
	{
		var shaders = Environment.GetEnvironmentVariable( "PACKAGE_SHADERS" );
		var upgraded = Environment.GetEnvironmentVariable( "PACKAGE_UPGRADED" );
		if ( string.IsNullOrEmpty( shaders ) || string.IsNullOrEmpty( upgraded ) ) Assert.Inconclusive( "PACKAGE_SHADERS and PACKAGE_UPGRADED aren't set" );

		using var backend = new BackendDevice( Device );
		var errors = new List<string>();
		backend.Passes.Error = errors.Add;
		var lines = new List<string>();
		var (files, drawn, matched, variants) = (0, 0, 0, 0);
		foreach ( var path in Directory.EnumerateFiles( shaders, "*.shader_c", SearchOption.AllDirectories ).Order( StringComparer.Ordinal ) )
		{
			var name = Path.GetFileName( path );
			ShaderFile shader;
			try
			{
				shader = Borealis.Source2.Shaders.Source2ShaderReader.LoadOutdated( path );
			}
			catch ( Exception e ) when ( e is InvalidDataException or IOException )
			{
				lines.Add( $"{name}\tunreadable\t{e.Message}" );
				continue;
			}

			files++;
			if ( shader.Outdated is null || !backend.Passes.Has( shader ) )
			{
				lines.Add( $"{name}\t{(shader.Outdated is null ? "current" : Refusal( shader ))}" );
				continue;
			}

			var copy = Path.Combine( upgraded, name );
			var classicFile = File.Exists( copy ) ? Borealis.Source2.Shaders.Source2ShaderReader.Load( copy ) : null;
			var differences = new List<string>();
			var failed = false;
			var timer = System.Diagnostics.Stopwatch.StartNew();
			foreach ( var mode in shader.Modes.Where( m => string.IsNullOrEmpty( m.Fallback ) ) )
			{
				var combos = PassModuleTests.ComboSets( shader ).First();
				int? Combo( string c ) => combos.TryGetValue( c, out var v ) ? v : null;
				var features = new int[shader.Features?.StaticCombos.Length ?? 0];
				var errorCount = errors.Count;
				ShaderVariant module;
				try
				{
					module = backend.Passes.Compile( shader, mode, features, Combo, null ) is null ? null : backend.Shaders.Variant( shader, mode.Name, features, Combo );
				}
				catch ( Exception e )
				{
					differences.Add( $"{mode.Name}: {e.GetType().Name} {e.Message.Split( '\n' )[0]}" );
					failed = true;
					continue;
				}

				if ( module is not { FromModule: true } )
				{
					differences.Add( $"{mode.Name}: doesn't compile: {(errors.Count > errorCount ? errors[^1].Split( '\n' ).FirstOrDefault( l => l.Contains( "error", StringComparison.OrdinalIgnoreCase ) ) ?? errors[^1].Split( '\n' )[0] : "")}" );
					failed = true;
					continue;
				}

				if ( classicFile is null ) continue;
				ShaderVariant classic;
				try
				{
					classic = backend.Shaders.Variant( classicFile, mode.Name, features, Combo );
				}
				catch ( InvalidDataException )
				{
					continue;
				}

				variants++;
				differences.AddRange( PassModuleTests.Compare( classic, module ).Select( d => $"{mode.Name}: {d}" ) );
			}

			if ( !failed ) drawn++;
			if ( !failed && classicFile is not null && differences.Count == 0 ) matched++;
			var state = failed ? "fails" : classicFile is null ? "compiles (no recompile to compare)" : differences.Count == 0 ? "matches" : "differs";
			lines.Add( $"{name}\t{state}\t{timer.ElapsedMilliseconds} ms\t{string.Join( " | ", differences.Take( 8 ) )}" );
		}

		lines.Insert( 0, $"{files} outdated shaders read, {drawn} draw from their embedded source, {matched} match their recompile over {variants} variants" );
		if ( Environment.GetEnvironmentVariable( "PACKAGE_REPORT" ) is { Length: > 0 } report ) File.WriteAllLines( report, lines );
		TestContext.WriteLine( lines[0] );
	}

	/// <summary>
	/// A sampler whose filter a feature chooses (Material.CommonInputs.hlsl's <c>TextureFiltering</c>, by
	/// <c>F_TEXTURE_FILTERING</c>) follows each material's feature in a module made from embedded source, as in the
	/// compiled programs: each value's module variant matches the recompiled file's, anisotropic, bilinear, trilinear, point.
	/// The shader is the USP's glass_scope, a .shader the game still compiles.
	/// </summary>
	[TestMethod]
	public void EmbeddedSamplersFollowTheMaterialsFeatures()
	{
		var game = Path.GetDirectoryName( Fixtures.Core );
		var scope = Path.Combine( game, "addons", "content", "Assets", "weapons", "usp", "materials", "glass_scope.shader" );
		if ( !File.Exists( scope ) || !File.Exists( scope + "_c" ) ) { Missing.Content( "glass_scope isn't compiled" ); return; }
		if ( Borealis.Slang.ShaderFormat.IsSlangCompiledFile( scope + "_c" ) ) { Missing.Content( "glass_scope is a Slang shader: no vfx compile to read" ); return; }
		var folder = Folder();
		try
		{
			using var backend = Backend( folder, out _ );
			var errors = new List<string>();
			backend.Passes.Error = errors.Add;
			var current = File.ReadAllBytes( scope + "_c" );
			Write( folder, Outdated( current, Embedded( File.ReadAllText( scope ) ) ), "package_scope" );
			var shader = backend.Shaders.Load( "shaders/package_scope.shader" );
			Assert.IsNotNull( shader?.Outdated );
			var index = shader.FeatureIndex( "F_TEXTURE_FILTERING" );
			Assert.IsTrue( index >= 0 );

			var variants = new List<ShaderVariant>();
			for ( int value = 0; value < 4; value++ )
			{
				var features = new int[shader.Features.StaticCombos.Length];
				features[index] = value;
				var module = backend.Shaders.Variant( shader, shader.Modes[0].Name, features );
				Assert.IsTrue( module is { FromModule: true }, $"F_TEXTURE_FILTERING {value}: drawn from its embedded source ({string.Join( "; ", errors )})" );
				backend.SlangPasses = false;
				ShaderVariant classic;
				try
				{
					classic = backend.Shaders.Variant( Borealis.Source2.Shaders.Source2ShaderReader.Read( current, "current" ), shader.Modes[0].Name, features );
				}
				finally
				{
					backend.SlangPasses = true;
				}

				var differences = PassModuleTests.Compare( classic, module ).ToList();
				Assert.AreEqual( 0, differences.Count, $"F_TEXTURE_FILTERING {value}: {string.Join( "\n", differences )}" );
				variants.Add( module );
			}

			Assert.AreEqual( 4, variants.Distinct().Count(), "each value its own variant" );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	static string Refusal( ShaderFile shader ) => Borealis.Slang.PassConverter.RefuseEmbedded( shader.EmbeddedSource ) ?? "no module";

	static string Folder()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-embedded-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		return folder;
	}

	static string Source() => Source( Shader );

	/// <summary>
	/// A .shader's source: the test project's own VFX source of its frozen compile (<see cref="Fixtures.VfxSourceRoot"/>) first,
	/// then the first content root that has it.
	/// </summary>
	static string Source( string shader ) =>
		new[] { Fixtures.VfxSourceRoot }.Where( r => r is not null ).Select( r => Path.Combine( r, Path.GetFileName( shader ) ) )
			.Concat( ShaderFileTests.Files.Roots.Select( r => Path.Combine( r, shader.Replace( '/', Path.DirectorySeparatorChar ) ) ) )
			.FirstOrDefault( File.Exists ) ?? throw Missing.ContentError( $"{shader} isn't there" );

	BackendDevice Backend( string folder, out byte[] current )
	{
		current = ShaderFileTests.Files.Read( Shader );
		var backend = new BackendDevice( Device );
		backend.Content.Add( folder );
		// These fixtures exercise legacy source import in explicit authoring mode.
		backend.Passes.UseOffline = false;
		backend.Passes.EmbeddedFolder = Path.Combine( folder, "embedded" );
		backend.Passes.CacheFolder = Path.Combine( folder, "passes" );
		return backend;
	}

	static ShaderVariant Classic( BackendDevice backend, byte[] current )
	{
		backend.SlangPasses = false;
		try
		{
			return backend.Shaders.Variant( Borealis.Source2.Shaders.Source2ShaderReader.Read( current, "current" ), "Default", [] );
		}
		finally
		{
			backend.SlangPasses = true;
		}
	}

	static void Write( string folder, byte[] file, string name = "package_vignette" ) => File.WriteAllBytes( Path.Combine( folder, "shaders", $"{name}.shader_c" ), file );

	/// <summary>
	/// Each program's source as the compiler embeds it: the whole <c>.shader</c> with HEADER, MODES, FEATURES and the
	/// other programs' blocks blanked, and the block names and braces of COMMON and its own program, so lines stay put.
	/// </summary>
	internal static Dictionary<string, string> Embedded( string shader )
	{
		shader = shader.Replace( "\r\n", "\n" );
		var blocks = new List<(string Name, int Start, int Open, int Close)>();
		foreach ( Match m in Regex.Matches( shader, @"(?<=^|\n)[ \t]*(?<name>HEADER|MODES|FEATURES|COMMON|VS|PS|CS)\s*\{" ) )
		{
			var open = m.Index + m.Length - 1;
			var depth = 0;
			var close = open;
			for ( ; close < shader.Length; close++ )
			{
				if ( shader[close] == '{' ) depth++;
				if ( shader[close] == '}' && --depth == 0 ) break;
			}

			blocks.Add( (m.Groups["name"].Value, m.Index, open, close) );
		}

		static void Blank( StringBuilder text, int from, int to )
		{
			for ( int i = from; i <= to; i++ ) if ( text[i] != '\n' ) text[i] = ' ';
		}

		var programs = new Dictionary<string, string>();
		foreach ( var program in blocks.Where( b => b.Name is "VS" or "PS" or "CS" ).Select( b => b.Name ) )
		{
			var text = new StringBuilder( shader );
			foreach ( var (name, start, open, close) in blocks )
			{
				if ( name == "COMMON" || name == program )
				{
					Blank( text, start, open );
					Blank( text, close, close );
				}
				else
				{
					Blank( text, start, close );
				}
			}

			programs[$"VFX_PROGRAM_{program}"] = $"#line 1 \"{Shader}\"\n" + text;
		}

		return programs;
	}

	/// <summary>
	/// A compiled file as an older engine would have written it: its programs stamped with another ABI epoch, and the
	/// embedded source (null for none) in an <c>HLSL</c> block, as the compiler writes a package's.
	/// </summary>
	internal static byte[] Outdated( byte[] current, Dictionary<string, string> source ) =>
		OutdatedBlock( current, source is null ? null : JsonSerializer.SerializeToUtf8Bytes( new { Programs = source } ) );

	/// <summary>As <see cref="Outdated"/>, with <paramref name="hlsl"/> as the <c>HLSL</c> block's bytes (null for no block).</summary>
	static byte[] OutdatedBlock( byte[] current, byte[] hlsl, int abi = 2 )
	{
		var file = (byte[])current.Clone();
		var resource = Borealis.Source2.Resources.ResourceFile.Read( file );
		var (block, _) = resource.Has( "SPRV" ) && resource.Find( "SPRV" ).Size > 0 ? resource.Find( "SPRV" ) : resource.Find( "DATA" );
		for ( int type = 0; type < 9; type++ )
		{
			var offset = BinaryPrimitives.ReadInt32LittleEndian( file.AsSpan( block + type * 8 ) );
			if ( offset == 0 ) continue;
			BinaryPrimitives.WriteInt32LittleEndian( file.AsSpan( block + offset + 8 ), abi );
		}

		// The blocks as they are, then the HLSL block, then a table of them all. The compiler embeds the file's own source
		// already: that block's entry goes, so the given source (or none) is what's read
		var json = hlsl ?? [];
		var table = 8 + BinaryPrimitives.ReadInt32LittleEndian( file.AsSpan( 8 ) );
		var count = BinaryPrimitives.ReadInt32LittleEndian( file.AsSpan( 12 ) );
		var entries = new List<(byte[] Name, int Offset, int Size)>();
		for ( int i = 0; i < count; i++ )
		{
			var entry = table + i * 12;
			if ( file.AsSpan( entry, 4 ).SequenceEqual( "HLSL"u8 ) ) continue;
			entries.Add( (file.AsSpan( entry, 4 ).ToArray(), entry + 4 + BinaryPrimitives.ReadInt32LittleEndian( file.AsSpan( entry + 4 ) ), BinaryPrimitives.ReadInt32LittleEndian( file.AsSpan( entry + 8 ) )) );
		}

		if ( hlsl is not null ) entries.Add( (Encoding.ASCII.GetBytes( "HLSL" ), file.Length, json.Length) );
		var newTable = file.Length + json.Length;
		var result = new byte[newTable + entries.Count * 12];
		file.CopyTo( result, 0 );
		json.CopyTo( result, file.Length );
		for ( int i = 0; i < entries.Count; i++ )
		{
			var entry = newTable + i * 12;
			entries[i].Name.CopyTo( result, entry );
			BinaryPrimitives.WriteInt32LittleEndian( result.AsSpan( entry + 4 ), entries[i].Offset - (entry + 4) );
			BinaryPrimitives.WriteInt32LittleEndian( result.AsSpan( entry + 8 ), entries[i].Size );
		}

		BinaryPrimitives.WriteUInt32LittleEndian( result, (uint)result.Length );
		BinaryPrimitives.WriteInt32LittleEndian( result.AsSpan( 8 ), newTable - 8 );
		BinaryPrimitives.WriteInt32LittleEndian( result.AsSpan( 12 ), entries.Count );
		return result;
	}
}
