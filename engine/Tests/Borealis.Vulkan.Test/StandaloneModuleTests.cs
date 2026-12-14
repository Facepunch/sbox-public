using Borealis.Backend;
using Borealis.Shaders;
using Borealis.Slang;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// Standalone modules (docs/reference/borealis-standalone-modules.md): a module that declares its modes describes its shader itself, so
/// Borealis.Vulkan reads no <c>.shader_c</c> for it, and makes its GPU-driven form from the same source. depth_only is one:
/// its variants, CPU-driven and GPU-driven, come from its module alone.
/// </summary>
[TestClass]
[DoNotParallelize]
public class StandaloneModuleTests : GpuTest
{
	const string DepthOnly = "shaders/depth_only.shader";

	/// <summary>The modes, features and GPU-driven condition read from an engine module's declarations.</summary>
	[TestMethod]
	public void DeclarationsDescribeTheShader()
	{
		const string text = "#include \"sbox/pass.slangh\"\nMode( Depth );\nMode( Tools, S_MODE_TOOLS, \"other.shader\" );\nFeature( F_A, 0..1, \"x\" );\nStaticCombo( S_A, F_A, Sys( ALL ) );\n"
			+ "#if ( PROGRAM == VFX_PROGRAM_VS )\nGpuDrivenVariant( !S_A );\n[shader( \"vertex\" )] float4 MainVs() : SV_Position { return 0; }\n#endif\n";
		// GpuDrivenVariant is the engine's own: a module in its shaders folder
		var core = Borealis.Content.ContentFiles.FindGame().Roots.FirstOrDefault( ShaderFormat.IsEngineContent );
		if ( core is null ) Missing.Content( "No core shaders" );
		var module = PassModule.FromText( Path.Combine( core, "shaders", "declarations_test.shader" ), text );
		Assert.IsTrue( module.Standalone );
		CollectionAssert.AreEqual( new[] { "Depth", "Tools" }, module.Modes.Select( m => m.Name ).ToArray() );
		CollectionAssert.AreEqual( new[] { "S_MODE_TOOLS", "\"other.shader\"" }, module.Modes[1].Arguments );
		Assert.IsTrue( module.HasGpuDriven( StageKind.Vertex ) );
		Assert.IsFalse( module.HasGpuDriven( StageKind.Pixel ) );
		Assert.IsTrue( module.Combos( StageKind.Vertex ).Any( c => c.Name == PassModule.GpuDrivenCombo && !c.Static ) );

		var on = new Dictionary<string, int> { [PassModule.GpuDrivenCombo] = 1, ["S_A"] = 0 };
		Assert.IsTrue( module.Allows( StageKind.Vertex, on ) );
		Assert.IsFalse( module.Allows( StageKind.Vertex, new Dictionary<string, int>( on ) { ["S_A"] = 1 } ), "the condition rules the GPU-driven form out" );
		Assert.IsFalse( PassModule.FromText( "converted.shader", "#include \"sbox/pass.slangh\"\n// MODES: Depth();\n" ).Standalone );
	}

	/// <summary>depth_only loads from its module alone: its modes and features, no compiled programs.</summary>
	[TestMethod]
	public void DepthOnlyIsStandalone()
	{
		using var backend = new BackendDevice( Device );
		var shader = backend.Shaders.Load( DepthOnly );
		Assert.IsNotNull( shader );
		Assert.IsTrue( shader.ModuleOnly, "described by depth_only.shader, not its .shader_c" );
		CollectionAssert.AreEqual( new[] { "Depth" }, shader.Modes.Select( m => m.Name ).ToArray() );
		foreach ( var feature in (string[])["F_ALPHA_TEST", "F_TRANSLUCENT", "F_RENDER_BACKFACES"] ) Assert.IsTrue( shader.FeatureIndex( feature ) >= 0, feature );
		Assert.AreSame( shader, backend.Shaders.GpuDriven( shader ), "its GPU-driven form is the module's" );

		// The A/B switch can use a compatible .shader_c if one remains, but a leftover from an older ABI cannot draw.
		using var skipped = new BackendDevice( Device );
		skipped.Passes.Skip.Add( "depth_only" );
		var compiledPath = skipped.Content.Find( DepthOnly );
		// Its own Slang compile (SLGC) isn't a vfx .shader_c to fall back to
		if ( compiledPath is null || ShaderFormat.IsSlangCompiledFile( compiledPath ) )
		{
			var module = skipped.Shaders.Load( DepthOnly );
			Assert.IsTrue( module is { ModuleOnly: true }, "only the module describes depth_only" );
			Assert.IsNull( skipped.Shaders.Variant( module, "Depth", [] ), "the skipped module has no compiled programs to draw" );
			return;
		}

		try
		{
			Borealis.Source2.Shaders.Source2ShaderReader.Load( compiledPath );
		}
		catch ( ShaderOutdatedException )
		{
			Assert.IsNull( skipped.Shaders.Load( DepthOnly ), "the skipped module cannot fall back to an outdated .shader_c" );
			return;
		}

		Assert.IsTrue( skipped.Shaders.Load( DepthOnly ) is { ModuleOnly: false }, "the skipped module falls back to a compatible .shader_c" );
	}

	/// <summary>
	/// A map's package mounts its shaders' stages for static world geometry too (<see cref="PassModules.MountStages"/> with
	/// world): the GPU-driven form a module has, ahead of the CPU-driven stages of its mode, so a map's first frame finds them
	/// compiled. Another package's mount plans the CPU-driven stages alone, as before. Before, a cold Construct load compiled its
	/// map's GPU-driven and lightmapped stages only once its first frame asked for them, 4-14 s each while the load waited.
	/// </summary>
	[TestMethod]
	public void MapPackagesMountTheirWorldStages()
	{
		using var backend = new BackendDevice( Device );
		backend.Passes.UseOffline = false;
		var shader = backend.Shaders.Load( DepthOnly );
		var module = backend.Passes.ModuleOf( shader );
		Assert.IsTrue( module.HasGpuDriven( StageKind.Vertex ) );
		var features = new int[shader.Features.StaticCombos.Length];

		static bool Driven( Dictionary<string, int> values ) => values.GetValueOrDefault( PassModule.GpuDrivenCombo ) == 1;
		var cpuDriven = PassModules.MountStages( module, shader, true, features ).ToList();
		Assert.IsFalse( cpuDriven.Any( s => Driven( s.Values ) ), "another package's mount plans no GPU-driven stage" );

		var world = PassModules.MountStages( module, shader, true, features, world: true ).ToList();
		var first = world.FindIndex( s => s.Kind == StageKind.Vertex && Driven( s.Values ) );
		Assert.IsTrue( first >= 0, "the GPU-driven vertex stage" );
		Assert.IsTrue( first < world.FindIndex( s => s.Kind == StageKind.Vertex && !Driven( s.Values ) ), "ahead of the CPU-driven one of its mode" );
		foreach ( var stage in cpuDriven ) Assert.IsTrue( world.Any( s => s.Kind == stage.Kind && s.Values.Count == stage.Values.Count && !s.Values.Except( stage.Values ).Any() ), "the CPU-driven stages as well" );

		Assert.IsTrue( PassModules.IsMap( "C:/workshop/3819060209/maps/construct_25.vpk" ) );
		Assert.IsFalse( PassModules.IsMap( "C:/workshop/3819060209/sounds/ambience.vpk" ) );
	}

	/// <summary>
	/// Every depth_only variant (opaque, alpha-tested, translucent; each dynamic combo) draws from the module; the opaque
	/// ones (fading included) have GPU-driven forms, marked GPU-driven, reading no vertex inputs and binding the GPU-driven
	/// tables; the alpha-tested and translucent ones have none.
	/// </summary>
	[TestMethod]
	public void DepthOnlyHasGpuDrivenFormsForOpaqueDraws()
	{
		using var backend = new BackendDevice( Device );
		var errors = new List<string>();
		backend.Passes.Error = errors.Add;
		var module = backend.Shaders.Load( DepthOnly );
		Assert.IsTrue( module is { ModuleOnly: true }, "depth_only is its module" );

		var problems = new List<string>();
		var checkedVariants = 0;
		foreach ( var (name, featureName) in new[] { ("opaque", null), ("alpha test", "F_ALPHA_TEST"), ("translucent", "F_TRANSLUCENT") } )
		{
			var features = new int[module.Features.StaticCombos.Length];
			if ( featureName is not null ) features[module.FeatureIndex( featureName )] = 1;

			foreach ( var combos in PassModuleTests.ComboSets( module ) )
			{
				int? Combo( string combo ) => combos.TryGetValue( combo, out var v ) ? v : null;
				var where = $"{name} {string.Join( ' ', combos.Where( c => c.Value != 0 ).Select( c => $"{c.Key}={c.Value}" ) )}";

				var fromModule = backend.Shaders.Variant( module, "Depth", features, Combo );
				if ( fromModule is not { FromModule: true } )
				{
					problems.Add( $"{where}: not drawn from the module" );
					continue;
				}

				checkedVariants++;

				// GPU-driven: the opaque and fading forms, skinned ones from the vertex cache included, not alpha-tested or translucent
				var gpuDriven = backend.Shaders.Variant( module, "Depth", features, Combo, null, gpuDriven: true );
				if ( featureName is not null )
				{
					if ( gpuDriven is not null ) problems.Add( $"{where}: a GPU-driven form where none should be" );
					continue;
				}

				if ( gpuDriven is null )
				{
					problems.Add( $"{where}: no GPU-driven form" );
					continue;
				}

				if ( !gpuDriven.Vertex.GpuDriven ) problems.Add( $"{where}: GPU-driven vertex stage not marked" );
				if ( gpuDriven.Pixel?.Bytecode is { } && !gpuDriven.Pixel.GpuDriven ) problems.Add( $"{where}: GPU-driven pixel stage not marked" );
				if ( gpuDriven.VertexInputs.Count != 0 ) problems.Add( $"{where}: GPU-driven vertex stage reads vertex inputs {string.Join( ' ', gpuDriven.VertexInputs )}" );
				if ( !gpuDriven.Resources.Any( r => r.Name == "BorealisGpuDriven_t" ) ) problems.Add( $"{where} GPU-driven: no BorealisGpuDriven_t" );
			}
		}

		Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors.Take( 5 ) ) );
		Assert.AreEqual( 0, problems.Count, $"{problems.Count} problems over {checkedVariants} variants:\n" + string.Join( "\n", problems.Take( 40 ) ) );
		Assert.IsTrue( checkedVariants > 3, "the opaque, alpha-tested and translucent variants, each combo" );
	}

	/// <summary>
	/// A material's GPU-driven variant asked for while its module's GPU-driven form compiles has nothing to draw and says so,
	/// and isn't kept: asked again once the form has compiled, with nothing else changed, it's the form. This is the retry a
	/// resident plan's pending draws rely on (<c>BackendMaterial.GpuDrivenVariant</c>).
	/// </summary>
	[TestMethod]
	public void APendingGpuDrivenVariantIsAskedForAgain()
	{
		using var backend = new BackendDevice( Device );
		var modules = new CompilingModules( backend.Passes );
		backend.Shaders.Modules = modules;
		if ( backend.MaterialFromShader( DepthOnly ) is not BackendMaterial { Shader: { ModuleOnly: true } } material ) throw new AssertFailedException( "depth_only loads from its module" );

		modules.Compiling = true;
		Assert.IsNull( material.GpuDrivenVariant( backend.Shaders, "Depth", "pending test", _ => null, null, out var pending ), "nothing draws while the form compiles" );
		Assert.IsTrue( pending, "the variant says it's pending" );

		modules.Compiling = false;
		ShaderVariant ready = null;
		Assert.IsTrue( System.Threading.SpinWait.SpinUntil( () => (ready = material.GpuDrivenVariant( backend.Shaders, "Depth", "pending test", _ => null, null, out pending )) is not null || !pending, TimeSpan.FromSeconds( 120 ) ) );
		Assert.IsNotNull( ready, "the compiled form, asked for again" );
		Assert.IsTrue( ready.Vertex.GpuDriven );
		Assert.AreSame( ready, material.GpuDrivenVariant( backend.Shaders, "Depth", "pending test", _ => null, null, out pending ), "kept once compiled" );
		Assert.IsFalse( pending );
	}

	/// <summary>
	/// A resident prefix with one batch ready and one pending: two static aggregates whose depth prepass draws with
	/// depth_only, one one-sided and one two-sided, while depth_only's two-sided GPU-driven form compiles (<see cref="Compiling"/>,
	/// for <c>F_RENDER_BACKFACES</c> only). No plan of that call is kept while one of its batches has nothing to draw, so once
	/// the form compiles, with nothing in the scene changed, the next frames draw both batches GPU-driven, as many as a backend
	/// whose form was never pending, and more than while it compiled.
	/// </summary>
	[TestMethod]
	public void APendingBatchInAResidentPrefixIsDrawnOnceReady()
	{
		const int width = 320, height = 200;
		long pendingWhile = 0;
		long Batches( bool pendingFirst, bool twoSidedRow )
		{
			using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, TimeDraws = true };
			GpuDrivenTests.RequireGpuDrivenDepth( backend );
			var depthOnly = backend.Shaders.Load( DepthOnly );
			var modules = new CompilingModules( backend.Shaders.Modules ) { OnlyFeature = depthOnly.FeatureIndex( "F_RENDER_BACKFACES" ) };
			if ( modules.OnlyFeature < 0 ) Assert.Inconclusive( "depth_only has no F_RENDER_BACKFACES" );
			backend.Shaders.Modules = modules;
			modules.Compiling = pendingFirst;

			var previousHost = Borealis.RenderHost.Current;
			Borealis.RenderHost.Current = new BackendRenderHost( backend );
			try
			{
				using var system = new Borealis.RenderSystem { ParallelRecording = false };
				using var target = Borealis.ViewTarget.Create( new Vector2Int( width, height ), 1, Borealis.TextureFormat.RGBA16161616F, Borealis.TextureFormat.D32FS8, "Pending resident prefix test" );
				var world = new Borealis.RenderWorld();
				world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
				world.Lighting.SunShadowCascades = 0;
				var oneSided = backend.CreateMaterial( "One-sided boxes", new Color( 0.8f, 0.6f, 0.4f ) );
				var (mesh, fragments) = GpuDrivenTests.Boxes( backend, oneSided, -60 );
				world.Add( new Borealis.AggregateObject( mesh, fragments ) { IsStatic = true } );
				if ( twoSidedRow )
				{
					var twoSided = backend.CreateMaterial( "Two-sided boxes", new Color( 0.4f, 0.6f, 0.8f ) );
					backend.SetFeaturesOnMaterial( twoSided, new Dictionary<string, int> { [BackendMaterial.RenderBackfaces] = 1 } );
					var (otherMesh, otherFragments) = GpuDrivenTests.Boxes( backend, twoSided, 60 );
					world.Add( new Borealis.AggregateObject( otherMesh, otherFragments ) { IsStatic = true } );
				}

				var view = new Borealis.RenderView { Name = "Pending resident prefix test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Sandbox.Rect( 0, 0, width, height ) };
				view.Position = new Vector3( -500, -300, 300 );
				view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

				long Frame()
				{
					backend.GpuDrivenResident = true;
					backend.DrawTimes.Reset();
					backend.BeginFrame();
					Borealis.RenderHost.Current.NextFrame();
					system.Render( world, view, target );
					Device.WaitIdle();
					return backend.DrawTimes.GpuDrivenBatches;
				}

				long last = 0;
				for ( int i = 0; i < 6; i++ ) last = Frame();
				if ( !pendingFirst ) return last;

				// Compiled, the scene as it was
				pendingWhile = last;
				modules.Compiling = false;
				for ( int i = 0; i < 6; i++ ) last = Frame();
				Assert.IsTrue( backend.GpuDrivenPlanHits > 0, "calls drew from plans" );
				return last;
			}
			finally
			{
				Device.WaitIdle();
				Borealis.RenderHost.Current = previousHost;
			}
		}

		var oneRow = Batches( pendingFirst: false, twoSidedRow: false );
		var never = Batches( pendingFirst: false, twoSidedRow: true );
		Assert.IsTrue( never > oneRow, $"the two-sided row's batches are drawn GPU-driven ({never} vs {oneRow})" );
		var ready = Batches( pendingFirst: true, twoSidedRow: true );
		Assert.IsTrue( pendingWhile < never, $"while its form compiled the two-sided row wasn't drawn GPU-driven ({pendingWhile} vs {never})" );
		Assert.AreEqual( never, ready, "once compiled, both rows are drawn GPU-driven, as if it never was pending" );
	}

	/// <summary>A backend's modules, their GPU-driven forms still compiling while <see cref="Compiling"/>.</summary>
	sealed class CompilingModules( IShaderModules modules ) : IShaderModules
	{
		public volatile bool Compiling;

		/// <summary>A feature (by index) that must be set for a form to be compiling; every form when negative.</summary>
		public int OnlyFeature = -1;
		public bool Has( ShaderFile shader ) => modules.Has( shader );
		public ModuleProgram Compile( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes ) => modules.Compile( shader, mode, features, dynamicCombos, attributes );
		public IReadOnlyList<(int State, ShaderVariable Variable)> PixelRenderStates( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features ) => modules.PixelRenderStates( shader, mode, features );
		public ShaderFile Describe( string compiledPath ) => modules.Describe( compiledPath );
		public ShaderFile DescribeStandalone( string compiledPath ) => modules.DescribeStandalone( compiledPath );
		public bool Skips( string compiledPath ) => modules.Skips( compiledPath );
		public bool HasGpuDriven( ShaderFile shader ) => modules.HasGpuDriven( shader );
		public ModuleProgram CompileGpuDriven( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes ) =>
			Compiling && (OnlyFeature < 0 || (OnlyFeature < features.Length && features[OnlyFeature] != 0)) ? ModuleProgram.Pending : modules.CompileGpuDriven( shader, mode, features, dynamicCombos, attributes );
		public IReadOnlyCollection<string> BindingNames( ShaderFile shader ) => modules.BindingNames( shader );
		public bool CoveredByStandardSurface( ShaderFile shader ) => modules.CoveredByStandardSurface( shader );
	}

	/// <summary>
	/// The converter makes a converted module standalone: each <c>// MODES:</c> line a <c>Mode</c> declaration after the include
	/// that defines it, trailing comments dropped, and nothing else changed.
	/// </summary>
	[TestMethod]
	public void ConverterMakesModulesStandalone()
	{
		const string converted = "// x.shader as a pass module: Borealis.Vulkan draws this; the .shader stays for the other routes\r\n// and as the fallback (docs/reference/borealis-slang-materials.md, \"Pass modules\").\r\n"
			+ "// HEADER: Description = \"x\";\r\n\r\n// MODES: Forward();\r\n// MODES: Depth( S_MODE_DEPTH ); // its own depth\r\n// MODES: ToolsShadingComplexity( \"tools_shading_complexity.shader\" );\r\n\r\n#include \"sbox/pass.slangh\"\r\n\r\n#include \"system.fxc\"\r\n";
		var text = PassConverter.Standalone( converted, "x" );
		StringAssert.StartsWith( text, "// x: a standalone module" );
		StringAssert.Contains( text, "#include \"sbox/pass.slangh\"\r\n\r\nMode( Forward );\r\nMode( Depth, S_MODE_DEPTH );\r\nMode( ToolsShadingComplexity, \"tools_shading_complexity.shader\" );\r\n" );
		StringAssert.Contains( text, "// HEADER: Description = \"x\";" );
		Assert.IsFalse( text.Contains( "MODES:" ) );
		Assert.IsFalse( text.Replace( "\r\n", "" ).Contains( '\n' ), "line endings kept" );
		Assert.AreEqual( text, PassConverter.Standalone( text, "x" ), "standalone already" );

		var module = PassModule.FromText( "x.shader", text );
		Assert.IsTrue( module.Standalone );
		var modes = PassModules.Modes( module.Modes );
		CollectionAssert.AreEqual( new[] { "Forward", "Depth", "ToolsShadingComplexity" }, modes.Select( m => m.Name ).ToArray() );
		Assert.AreEqual( ("S_MODE_DEPTH", 1), modes[1].Settings.Single() );
		Assert.AreEqual( "tools_shading_complexity.shader", modes[2].Fallback );

		// No modes but comments: the Default mode
		var none = PassConverter.Standalone( "// MODES: // nothing here\n#include \"sbox/pass.slangh\"\n", "y" );
		StringAssert.Contains( none, "Mode( Default );" );
	}

	/// <summary>
	/// Each standalone module with a compiled legacy shader still built from source describes the same shader: modes,
	/// features and each stage's combos. And its variants in each mode bind what the compiled file's do, with the dynamic
	/// combos at their first values.
	/// </summary>
	[TestMethod]
	public void StandaloneModulesMatchTheirShaders() => CompareStandalone( firstCombos: true );

	/// <summary><see cref="StandaloneModulesMatchTheirShaders"/> over each value of each dynamic combo in turn.</summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void StandaloneModuleCombosMatchTheirShaders() => CompareStandalone( firstCombos: false );

	void CompareStandalone( bool firstCombos )
	{
		using var backend = new BackendDevice( Device );
		var errors = new List<string>();
		backend.Passes.Error = errors.Add;

		// Shaders with a geometry stage compare their programs' vertex and pixel stages too
		backend.Shaders.GeometryPrograms = true;
		var core = backend.Content.Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) ) ?? throw Missing.ContentError( "No core shaders" );
		var differences = new List<string>();
		var described = 0;
		var compared = 0;
		foreach ( var file in ShaderFormat.SlangSources( Path.Combine( core, "shaders" ), SearchOption.AllDirectories ).Order( StringComparer.Ordinal ) )
		{
			// The reference is a vfx compile of the shader left beside it (from before it was Slang); its own SLGC compile isn't one
			var shaderPath = file;
			var compiledPath = shaderPath + "_c";
			if ( !File.Exists( compiledPath ) || ShaderFormat.IsSlangCompiledFile( compiledPath ) ) continue;
			var text = File.ReadAllText( file );
			if ( !text.Contains( "sbox/pass.slangh", StringComparison.Ordinal ) || PassModule.FromText( file, text ) is not { Standalone: true } passModule ) continue;

			var compiled = Borealis.Source2.Shaders.Source2ShaderReader.Load( compiledPath );
			described++;
			var path = Path.GetRelativePath( core, shaderPath ).Replace( '\\', '/' );
			var module = backend.Shaders.Load( path );
			if ( module is not { ModuleOnly: true } )
			{
				differences.Add( $"{path}: not described by its module" );
				continue;
			}

			var before = differences.Count;
			differences.AddRange( Describe( compiled, module, passModule.Has( StageKind.Mesh ) ).Select( d => $"{path}: {d}" ) );

			// Code sets values by token (StringToken.Literal) and the game's backend turns tokens back into names from the shader:
			// every name the compiled file's variables and combos give, the module's binding names give too. Not a .vmat's input
			// textures (TextureColor: the material compile's, never drawn), vfx's own default sampler, or the name vfx gives a
			// SpecializedConstant()'s specialization constant (X__Spec, set through its attribute), which nothing sets
			var names = backend.Passes.BindingNames( module );
			var missing = compiled.Programs.Where( p => p is not null )
				.SelectMany( p => p.Variables.Where( v => v.Register != RegisterType.InputTexture ).SelectMany( v => new[] { v.Register == RegisterType.Specialization ? null : v.Name, v.Attribute } ).Concat( p.DynamicCombos.Select( c => c.Name ) ) )
				.Where( n => !string.IsNullOrEmpty( n ) && n != "DefaultSamplerState" && !names.Contains( n ) ).Distinct().Order( StringComparer.Ordinal ).ToList();
			if ( missing.Count > 0 ) differences.Add( $"{path}: names not among the module's binding names: {string.Join( ' ', missing )}" );

			if ( differences.Count > before ) continue;

			foreach ( var mode in compiled.Modes )
			{
				if ( !string.IsNullOrEmpty( mode.Fallback ) ) continue;
				foreach ( var combos in firstCombos ? PassModuleTests.ComboSets( compiled ).Take( 1 ) : PassModuleTests.ComboSets( compiled ).Skip( 1 ) )
				{
					int? Combo( string name ) => combos.TryGetValue( name, out var v ) ? v : null;
					var where = $"{path} {mode.Name} {string.Join( ' ', combos.Where( c => c.Value != 0 ).Select( c => $"{c.Key}={c.Value}" ) )}";
					ShaderVariant classic;
					backend.SlangPasses = false;
					try
					{
						classic = backend.Shaders.Variant( compiled, mode.Name, [], Combo );
					}
					catch ( InvalidDataException )
					{
						continue;
					}
					finally
					{
						backend.SlangPasses = true;
					}

					if ( classic is null ) continue;

					var fromModule = backend.Shaders.Variant( module, mode.Name, [], Combo );
					if ( fromModule is not { FromModule: true } )
					{
						differences.Add( $"{where}: not drawn from its module" );
						continue;
					}

					// A module drawn with task and mesh stages has no .shader counterpart: its .shader only names it
					if ( fromModule.Mesh is not null ) continue;
					compared++;
					differences.AddRange( ByName( PassModuleTests.Compare( classic, fromModule ) ).Select( d => $"{where}: {d}" ) );
				}
			}
		}

		if ( described == 0 ) Missing.Content( "No standalone module has a compiled legacy shader with source beside it" );
		Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors.Take( 5 ) ) );
		Assert.AreEqual( 0, differences.Count, $"{differences.Count} differences over {described} shaders, {compared} variants:\n" + string.Join( "\n", differences.Take( 60 ) ) );
		Assert.IsTrue( compared > 0, "at least one variant was compared" );
		TestContext.WriteLine( $"{described} shaders described, {compared} variants compared" );
	}

	/// <summary>
	/// How a module's description differs from a compiled file's: modes, features, and each stage's combos. A module drawn
	/// with task and mesh stages has no vertex stage, where its <c>.shader</c> has one only to name it.
	/// </summary>
	static IEnumerable<string> Describe( ShaderFile compiled, ShaderFile module, bool meshStages )
	{
		// Mode names are looked up ignoring case (vfx names Depth() DEPTH when it sets S_MODE_DEPTH)
		static string Mode( ShaderMode m ) => $"{m.Name.ToUpperInvariant()}({m.Fallback}{string.Concat( m.Settings.Select( s => $",{s.Combo}={s.Value}" ) )})";
		var modes = string.Join( ' ', compiled.Modes.Select( Mode ) );
		var moduleModes = string.Join( ' ', module.Modes.Select( Mode ) );
		if ( modes != moduleModes ) yield return $"modes {modes} vs {moduleModes}";

		static string Combo( ShaderCombo c ) => $"{c.Name}:{c.Min}..{c.Max}";
		var features = string.Join( ' ', (compiled.Features?.StaticCombos ?? []).Select( Combo ) );
		var moduleFeatures = string.Join( ' ', (module.Features?.StaticCombos ?? []).Select( Combo ) );
		if ( features != moduleFeatures ) yield return $"features {features} vs {moduleFeatures}";

		foreach ( var type in new[] { ShaderProgramType.Vertex, ShaderProgramType.Pixel, ShaderProgramType.Compute } )
		{
			var a = compiled[type];
			var b = module[type];
			if ( meshStages && type == ShaderProgramType.Vertex && b is null ) continue;
			if ( (a is null) != (b is null) )
			{
				yield return $"{type} program {(a is null ? "only in the module" : "missing from the module")}";
				continue;
			}

			if ( a is null ) continue;

			// Static combos: the range, and what sets them (a feature by name, the mode, or the system)
			static string Static( ShaderFile shader, ShaderCombo c ) => $"{Combo( c )}:{(c.FeatureIndex >= 0 ? shader.Features.StaticCombos[c.FeatureIndex].Name : c.Source == 0 ? "mode" : "system")}";
			var statics = string.Join( ' ', a.StaticCombos.Select( c => Static( compiled, c ) ).Order( StringComparer.Ordinal ) );
			var moduleStatics = string.Join( ' ', b.StaticCombos.Select( c => Static( module, c ) ).Order( StringComparer.Ordinal ) );
			if ( statics != moduleStatics ) yield return $"{type} static combos {statics} vs {moduleStatics}";

			var dynamics = string.Join( ' ', a.DynamicCombos.Select( Combo ).Order( StringComparer.Ordinal ) );
			var moduleDynamics = string.Join( ' ', b.DynamicCombos.Select( Combo ).Order( StringComparer.Ordinal ) );
			if ( dynamics != moduleDynamics ) yield return $"{type} dynamic combos {dynamics} vs {moduleDynamics}";
		}
	}

	/// <summary>
	/// A mode that names no combo sets its own where the module has one (<c>Mode( Depth );</c> sets <c>S_MODE_DEPTH</c>), as vfx
	/// does; a mode's combo no mode sets is left out of the description, as vfx leaves it out.
	/// </summary>
	[TestMethod]
	public void DepthModeSetsItsCombo()
	{
		var folder = Path.Combine( Path.GetTempPath(), "standalone-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			File.WriteAllText( Path.Combine( folder, "x.shader" ), "#include \"sbox/pass.slangh\"\nMode( Forward );\nMode( Depth );\nStaticCombo( S_MODE_DEPTH, 0..1, Sys( ALL ) );\nStaticCombo( S_MODE_TOOLS_WIREFRAME, 0..1, Sys( ALL ) );\n"
				+ "#if ( PROGRAM == VFX_PROGRAM_PS )\n[shader( \"pixel\" )] float4 MainPs() : SV_Target0 { return 0; }\n#endif\n" );
			using var backend = new BackendDevice( Device );
			var shader = backend.Passes.Describe( Path.Combine( folder, "x.shader_c" ) );
			Assert.AreEqual( ("S_MODE_DEPTH", 1), shader.Mode( "Depth" ).Settings.Single() );
			Assert.AreEqual( 0, shader.Mode( "Forward" ).Settings.Length );
			CollectionAssert.AreEqual( new[] { "S_MODE_DEPTH" }, shader[ShaderProgramType.Pixel].StaticCombos.Select( c => c.Name ).ToArray(), "a mode's combo no mode sets is left out" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// <see cref="PassModuleTests.Compare"/>'s differences less where things are numbered: the module includes less than the
	/// <c>.shader</c> (no vr_lighting.fxc), so its <c>$Globals</c> members sit at other offsets and Slang numbers its textures
	/// and the GPU-driven tables' buffer differently. Each binds by name and each stage's own offsets fill its constants, so
	/// a binding missing at one number and present at another under the same name, kind and type is the same binding.
	/// </summary>
	static IEnumerable<string> ByName( IEnumerable<string> differences )
	{
		var list = differences.Where( d => !System.Text.RegularExpressions.Regex.IsMatch( d, @"constant \w+ at \d+ vs \d+$" ) ).ToList();
		static string Named( string d ) => System.Text.RegularExpressions.Regex.Replace( d, @"^binding \d+\.\d+ (.*) (missing|only in the module)$", "$1" );
		var missing = list.Where( d => d.EndsWith( " missing", StringComparison.Ordinal ) && d.StartsWith( "binding ", StringComparison.Ordinal ) ).Select( Named ).ToHashSet();
		var only = list.Where( d => d.EndsWith( " only in the module", StringComparison.Ordinal ) ).Select( Named ).ToHashSet();
		return list.Where( d => !(d.StartsWith( "binding ", StringComparison.Ordinal ) && missing.Contains( Named( d ) ) && only.Contains( Named( d ) )) );
	}
}
