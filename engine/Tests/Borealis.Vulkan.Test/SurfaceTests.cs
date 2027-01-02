using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Content;
using Borealis.Source2.Materials;
using Borealis.Shaders;
using Sandbox;
using Sandbox.BorealisLab.Surfaces;
using Borealis.Slang;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// The Slang material tier: Borealis.Slang's source rewrites and reflection, and new-tier materials drawn on
/// Borealis.Vulkan against the same material written as today's .shader. See docs/reference/borealis-slang-materials.md.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SurfaceTests : GpuTest
{
	[TestMethod]
	[TestCategory( "Slow" )]
	public void SharedVaryingsReadMeshSemantics()
	{
		Compiler();
		var folder = Directory.CreateTempSubdirectory( "shared-varyings-" ).FullName;
		try
		{
			var module = Path.Combine( folder, "shared.shader" );
			File.WriteAllText( Path.Combine( folder, "mesh.slangh" ), """
				public struct SharedVaryings
				{
					public float4 Color : COLOR0; public float4 Blend : TEXCOORD4;
					public float3 PropLighting : TEXCOORD5;
				}
				""" );
			File.WriteAllText( module, """
				import sbox.surface.v1;
				#include "mesh.slangh"
				public struct SharedSurface : ISurface
				{
					typealias Varyings = SharedVaryings;
					float Scale = 1;
					public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
					{
						o.Albedo = i.Varyings.PropLighting * i.Varyings.Color.rgb * i.Varyings.Blend.r * Scale;
					}
				}
				""" );
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var compiler = new SlangCompiler( bin, [folder, Path.Combine( Core, "shaders" )] );
			var generated = compiler.CompileSurface( module ).Generated;
			StringAssert.Contains( generated, "v.Color = mesh.Color;" );
			StringAssert.Contains( generated, "v.Blend = mesh.Blend;" );
			StringAssert.Contains( generated, "v.PropLighting = mesh.PropLighting;" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	const int Width = 256, Height = 160;

	static string Core => ContentFiles.FindGame().Roots.FirstOrDefault();

	static string Surfaces => Path.GetFullPath( Path.Combine( Core, "..", "..", "engine", "Launcher", "BorealisLab", "Surfaces" ) );

	/// <summary>
	/// The engine's Slang over the core shaders, with the backend's disk cache (<see cref="Fixtures.SurfaceCache"/>): a surface
	/// compiles once until it or anything it reads changes. Tests of compiling itself make compilers of their own.
	/// </summary>
	static SlangCompiler Compiler()
	{
		if ( Core is null ) Missing.Content( "No game content" );
		var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
		if ( !File.Exists( Path.Combine( bin, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );
		return new SlangCompiler( bin, [Path.Combine( Core, "shaders" )] ) { CacheFolder = Fixtures.SurfaceCache };
	}

	/// <summary>
	/// <see cref="Compiler"/> without offline compiles and with a cache of this run's own: what this compiler makes of a surface
	/// now, for tests of which passes it has, which an offline compile or cache entry of the same identity made by an earlier
	/// build (with other passes) would answer instead.
	/// </summary>
	static SlangCompiler FreshCompiler()
	{
		Compiler();
		return new SlangCompiler( EngineFolders.NativeIn( Path.GetDirectoryName( Core ) ), [Path.Combine( Core, "shaders" )] ) { CacheFolder = FreshCache, UseOffline = false };
	}

	static readonly string FreshCache = Path.Combine( Path.GetTempPath(), "borealis-surface-tests-" + Guid.NewGuid().ToString( "N" ) );

	[TestMethod]
	public void SurfaceReadingPerLightDataHasGpuDrivenPasses()
	{
		var compiler = FreshCompiler();
		Directory.CreateDirectory( FreshCache );
		var path = Path.Combine( FreshCache, "per_light.shader" );
		File.WriteAllText( path, """
			import sbox.surface.v1;
			#include "sbox/classes/light.slangh"
			[VertexLayout( VertexLayout.Standard )]
			public struct PerLight : ISurface
			{
				public void Evaluate( SurfaceInput i, inout SurfaceOutput o ) {}
				public float4 Shade<L : ISurfaceLighting>( SurfaceInput i, L lighting, inout SurfaceOutput o )
				{
					float3 color = 0;
					for ( uint k = 0; k < Light::CountAll( i.ScreenPosition ); k++ )
						color += Light::From( i.Position, i.ScreenPosition, k, i.Uv2, i.FaceNormal ).Color;
					return float4( color, 1 );
				}
			}
			""" );
		var shader = compiler.CompileSurface( path );
		Assert.IsNull( shader.GpuDrivenError, shader.GpuDrivenError );
		Assert.IsNotNull( shader.Pass( ShaderPasses.Forward + ShaderPasses.GpuDriven + ShaderPasses.Skinned ) );
	}

	[ClassCleanup]
	public static void RemoveFreshCache()
	{
		if ( Directory.Exists( FreshCache ) ) Directory.Delete( FreshCache, true );
	}

	/// <summary>
	/// Every core surface's pixel stages that kill are rewritten to write their coverage instead
	/// (<see cref="SpirvReflection.CoverageForKills"/>), as generic pipelines are where AMD's drivers never fast-link one that
	/// kills: none is left that kills, and each is valid SPIR-V (spirv-val, where the Vulkan SDK is installed).
	/// </summary>
	[TestMethod]
	public void CoreSurfacesPixelStagesWriteCoverageInsteadOfKilling()
	{
		var compiler = Compiler();
		var sdk = Environment.GetEnvironmentVariable( "VULKAN_SDK" );
		var validator = sdk is null ? null : Path.Combine( sdk, "Bin", OperatingSystem.IsWindows() ? "spirv-val.exe" : "spirv-val" );
		if ( validator is not null && !File.Exists( validator ) ) validator = null;
		var folder = Path.Combine( Path.GetTempPath(), "borealis-coverage-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		var problems = new List<string>();
		var rewritten = 0;
		try
		{
			foreach ( var file in Directory.GetFiles( Path.Combine( Core, "shaders" ), "*.shader" ) )
			{
				CompiledShader compiled;
				try
				{
					compiled = compiler.CompileSurface( file );
				}
				catch ( Exception )
				{
					continue;
				}

				foreach ( var (name, pass) in compiled?.Passes ?? new Dictionary<string, CompiledPass>() )
				{
					if ( pass.Pixel?.Spirv is not { } spirv || !Device.Discards( spirv ) ) continue;
					var changed = SpirvReflection.CoverageForKills( spirv );
					var where = $"{Path.GetFileName( file )} {name}";
					if ( changed is null )
					{
						problems.Add( $"{where}: not rewritten" );
						continue;
					}

					rewritten++;
					if ( Device.Discards( changed ) ) problems.Add( $"{where}: still kills" );
					if ( validator is null ) continue;
					var path = Path.Combine( folder, $"{rewritten}.spv" );
					File.WriteAllBytes( path, changed );
					using var process = System.Diagnostics.Process.Start( new System.Diagnostics.ProcessStartInfo( validator, $"--target-env vulkan1.3 --scalar-block-layout \"{path}\"" ) { RedirectStandardError = true, RedirectStandardOutput = true } );
					var output = process.StandardError.ReadToEnd() + process.StandardOutput.ReadToEnd();
					process.WaitForExit();
					if ( process.ExitCode != 0 ) problems.Add( $"{where}: {output.Trim()}" );
				}
			}
		}
		finally
		{
			Directory.Delete( folder, true );
		}

		Assert.IsTrue( rewritten > 0, "some stage killed" );
		Assert.AreEqual( 0, problems.Count, string.Join( "\n", problems ) );
	}

	/// <summary>
	/// A core surface with its own <c>AlphaTestReference</c> field takes the material's cutoff into it, not into the engine's,
	/// so it hands the field to the output (or scales its opacity against <c>i.AlphaReference</c>, as foliage does).
	/// </summary>
	[TestMethod]
	public void CoreSurfacesWithACutoffFieldUseIt()
	{
		var missing = Directory.GetFiles( Path.Combine( Core, "shaders" ), "*.shader", SearchOption.AllDirectories )
			.Where( f => File.ReadAllText( f ) is var s && System.Text.RegularExpressions.Regex.IsMatch( s, @"\bfloat\s+AlphaTestReference\b" ) && !s.Contains( "o.AlphaTestReference = AlphaTestReference" ) && !s.Contains( "i.AlphaReference" ) )
			.Select( Path.GetFileName ).ToList();
		Assert.AreEqual( 0, missing.Count, string.Join( ", ", missing ) );
	}

	/// <summary>vfx's include rewrite: static sets become defines, annotations are recorded per variable.</summary>
	[TestMethod]
	public void VfxIncludesRewriteSetsAndReadAnnotations()
	{
		var annotations = new Dictionary<string, Annotations>();
		var text = VfxIncludes.Rewrite( "ExternalDescriptorSet g_viewSet Slot 2;\n"
			+ "float3 FogSunColor < Attribute( \"FogSunColor\" ); Default3( 0.5, 1, 0 ); >;\n"
			+ "CreateTexture3DWithoutSampler( g_tFogVolume ) : register( t11 ) < Attribute( \"FogVolume\" ); SrgbRead( false ); > ;\n"
			+ "StructuredBuffer< TransformBufferData_t > g_TransformData  < Attribute( \"g_TransformBuffer\" ); >;\n"
			+ "SamplerComparisonState ShadowDepthPCFSampler < Filter( COMPARISON_MIN_MAG_MIP_LINEAR ); AddressU( CLAMP ); ComparisonFunc( GREATER_EQUAL ); >;\n"
			+ "int DDGIEnabled < Attribute( \"DDGI_Enabled\" ); Default( 0 ); SpecializedConstant(); >;\n"
			+ "float g_flObjectFade < Attribute( \"ObjectFade\" ); Default1( 1.0 ); >;\n", annotations );

		Assert.IsTrue( text.StartsWith( "#define g_viewSet 5\n", StringComparison.Ordinal ), text );
		Assert.AreEqual( "FogSunColor", annotations["FogSunColor"].Attribute );
		CollectionAssert.AreEqual( new[] { 0.5f, 1, 0 }, annotations["FogSunColor"].Default );
		CollectionAssert.AreEqual( new[] { 1f }, annotations["g_flObjectFade"].Default, "Default1 is Default" );
		Assert.AreEqual( "FogVolume", annotations["g_tFogVolume"].Attribute );
		Assert.AreEqual( "g_TransformBuffer", annotations["g_TransformData"].Attribute );

		// As vfx compiles them: a specialization constant, so the pipeline folds the branches it guards, and a constant buffer
		// member of the same name, so the layout matches the compiled shader's; its baked switch says which one is read
		var id = VfxIncludes.SpecializationId( "DDGIEnabled" );
		Assert.AreEqual( 27734, id, "the id comes from the name, so every process and build gives it the same" );
		StringAssert.Contains( text, $"int DDGIEnabled; [vk::constant_id( {id} )] const int DDGIEnabled__Spec = 0; [vk::constant_id( {id + VfxIncludes.BakedSwitchOffset} )] const bool DDGIEnabled__Baked = true;\n"
			+ "#define DDGIEnabled ( DDGIEnabled__Baked ? DDGIEnabled__Spec : DDGIEnabled )" );
		Assert.AreEqual( "DDGI_Enabled", annotations["DDGIEnabled"].Attribute );

		var sampler = BackendContext.SurfaceSampler( annotations["ShadowDepthPCFSampler"] );
		Assert.AreEqual( CompareFunction.GreaterEqual, sampler.Compare );
		Assert.AreEqual( AddressMode.Clamp, sampler.AddressU );
		Assert.AreEqual( Filter.Linear, sampler.MipFilter );
	}

	/// <summary>
	/// A sampler without a filter is native's default sampler state (<c>DefaultSamplerStateDesc</c>): anisotropic and
	/// wrapped. blendable.shader samples every layer with such a sampler (<c>g_sDefault</c>), so blendable.shader's
	/// sampler filters anisotropically too, or ground seen at a glancing angle (Construct's grass) blurs along depth.
	/// </summary>
	[TestMethod]
	public void SamplersWithoutAFilterAreAnisotropic()
	{
		var annotations = new Dictionary<string, Annotations>();
		VfxIncludes.Rewrite( "SamplerState Clamped < AddressU( CLAMP ); >;\n"
			+ "SamplerState Trilinear < Filter( TRILINEAR ); MaxAniso( 8 ); >;\n"
			+ "SamplerState Aniso < Filter( ANISOTROPIC ); MaxAniso( 8 ); >;\n", annotations );

		Assert.AreEqual( BackendContext.DefaultAnisotropy, BackendContext.SurfaceSampler( null ).MaxAnisotropy );
		var clamped = BackendContext.SurfaceSampler( annotations["Clamped"] );
		Assert.AreEqual( BackendContext.DefaultAnisotropy, clamped.MaxAnisotropy );
		Assert.AreEqual( AddressMode.Clamp, clamped.AddressU );
		Assert.AreEqual( AddressMode.Wrap, clamped.AddressV );
		Assert.AreEqual( 1, BackendContext.SurfaceSampler( annotations["Trilinear"] ).MaxAnisotropy );
		Assert.AreEqual( 8, BackendContext.SurfaceSampler( annotations["Aniso"] ).MaxAnisotropy );

		var blendable = Compiler().CompileSurface( Path.Combine( Core, "shaders", "blendable.shader" ) );
		var filtering = blendable.Pass( ShaderPasses.Forward ).Pixel.Bindings.First( b => b.Kind == BindingKind.Sampler && b.Variable == "g_BlendableFiltering" );
		var state = BackendContext.SurfaceSampler( filtering.Annotations );
		Assert.AreEqual( BackendContext.DefaultAnisotropy, state.MaxAnisotropy );
		Assert.AreEqual( AddressMode.Wrap, state.AddressU );
	}

	/// <summary>
	/// Material.CommonInputs.hlsl's <c>TextureFiltering</c> takes its filter from the material's <c>F_TEXTURE_FILTERING</c>, as
	/// vfx evaluates annotations with the material's features: anisotropic x8 by default, then bilinear, trilinear, point.
	/// </summary>
	[TestMethod]
	public void TextureFilteringFollowsTheMaterialsFeature()
	{
		var annotations = new Dictionary<string, Annotations>();
		var line = File.ReadAllLines( Path.Combine( Core, "shaders", "legacy", "common", "utils", "Material.CommonInputs.hlsl" ) ).Single( l => l.Contains( "SamplerState TextureFiltering", StringComparison.Ordinal ) );
		VfxIncludes.Rewrite( line + "\n", annotations );
		var filtering = annotations["TextureFiltering"];
		StringAssert.Contains( filtering.Filter, "F_TEXTURE_FILTERING == 0 ? ANISOTROPIC" );

		SamplerInfo With( int value ) => BackendContext.SurfaceSampler( filtering, name => name == "F_TEXTURE_FILTERING" ? value : null );
		var anisotropic = BackendContext.SurfaceSampler( filtering );
		Assert.AreEqual( 8, anisotropic.MaxAnisotropy, "a feature at its default (0) is anisotropic" );
		Assert.AreEqual( Filter.Linear, anisotropic.MipFilter );
		Assert.AreEqual( 8, With( 0 ).MaxAnisotropy );
		Assert.AreEqual( (1f, Filter.Linear, Filter.Nearest), (With( 1 ).MaxAnisotropy, With( 1 ).MinFilter, With( 1 ).MipFilter), "bilinear" );
		Assert.AreEqual( (1f, Filter.Linear, Filter.Linear), (With( 2 ).MaxAnisotropy, With( 2 ).MinFilter, With( 2 ).MipFilter), "trilinear" );
		Assert.AreEqual( (Filter.Nearest, Filter.Nearest), (With( 3 ).MinFilter, With( 3 ).MagFilter), "point" );
		Assert.AreEqual( (Filter.Nearest, Filter.Nearest), (With( 4 ).MinFilter, With( 4 ).MagFilter), "nearest" );
	}

	/// <summary>
	/// A shader's own shorthand for annotations (macros a package's expanded includes define, as vfx's preprocessor expands
	/// them) reads as what it stands for; macros that aren't annotations are left alone.
	/// </summary>
	[TestMethod]
	public void VfxIncludesExpandAnnotationMacros()
	{
		var annotations = new Dictionary<string, Annotations>();
		VfxIncludes.Rewrite( "#define SrgbRead(bArg) string _SrgbRead = #bArg\n"
			+ "#define SRGB SrgbRead(true)\n"
			+ "#define Address(arg) AddressU(arg); AddressV(arg); AddressW(arg)\n"
			+ "#define TINT 3\n"
			+ "Texture2D Frame < Attribute(\"Frame\"); SRGB; > ;\n"
			+ "SamplerState S < Filter(BILINEAR); Address(CLAMP); > ;\n", annotations );

		Assert.IsTrue( annotations["Frame"].SrgbRead );
		Assert.AreEqual( "Frame", annotations["Frame"].Attribute );
		Assert.AreEqual( "CLAMP", annotations["S"].AddressU );
		Assert.AreEqual( "CLAMP", annotations["S"].AddressW );
		Assert.AreEqual( "BILINEAR", annotations["S"].Filter );

		// A module's active lines, read again per compile, have no #defines: the macros come from its whole text
		var macros = "#define SRGB SrgbRead(true)\n";
		VfxIncludes.Rewrite( "Texture2D Next < Attribute(\"Next\"); SRGB; > ;\n", annotations, macros );
		Assert.IsTrue( annotations["Next"].SrgbRead );
	}

	/// <summary>Texture2D fields of [Material] structs become bindless slots; other Texture2Ds and lines stay.</summary>
	[TestMethod]
	public void MaterialStructTexturesBecomeSlots()
	{
		var source = "Texture2D Outside;\npublic struct Leaf : ISurface\n{\n\t[Group( \"Color\" ), Srgb] Texture2D Color;\n\tTexture2D<float4> Mask;\n\tfloat3 Tint;\n\tvoid Evaluate( SurfaceInput i, inout SurfaceOutput o ) { Texture2D t; return {}; }\n}\n";
		var declaration = ShaderDeclaration.Parse( source );
		var materials = declaration.Materials;
		var text = declaration.Source;

		Assert.AreEqual( 1, materials.Count );
		Assert.AreEqual( "Leaf", materials[0].Name );
		CollectionAssert.AreEqual( new[] { "ISurface" }, materials[0].Interfaces.ToArray() );
		StringAssert.Contains( text, "public MaterialTexture2D Color;" );
		Assert.IsFalse( text.Contains( "Group(", StringComparison.Ordinal ), "the attributes are the compiler's, not Slang's" );
		StringAssert.Contains( text, "\tpublic MaterialTexture2D Mask;" );
		StringAssert.Contains( text, "\tpublic float3 Tint;" );
		StringAssert.Contains( text, "Texture2D Outside;" );
		StringAssert.Contains( text, "{ Texture2D t; return {}; }" );
		Assert.AreEqual( source.Count( c => c == '\n' ), text.Count( c => c == '\n' ) );
	}

	/// <summary>TextureCube fields of [Material] structs become bindless slots too; a TextureCube outside a struct stays.</summary>
	[TestMethod]
	public void MaterialStructCubesBecomeSlots()
	{
		var source = "TextureCube Outside;\npublic struct Shiny : ISurface\n{\n\t[Group( \"Sky\" ), Srgb] TextureCube Sky;\n\tTextureCube<float4> Glow;\n\tvoid Evaluate( SurfaceInput i, inout SurfaceOutput o ) { return {}; }\n}\n";
		var text = ShaderDeclaration.Parse( source ).Source;

		StringAssert.Contains( text, "public MaterialTextureCube Sky;" );
		StringAssert.Contains( text, "\tpublic MaterialTextureCube Glow;" );
		StringAssert.Contains( text, "TextureCube Outside;" );
	}

	/// <summary>
	/// A cube field is a cube material input: a four-byte slot of its own kind in the record, read with i.Sample, declared
	/// to the material compiler and editor as a cube input and a cube texture made from it. A surface whose file name isn't
	/// an identifier compiles, imported by its file name.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void CubeFieldsAreMaterialInputs()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-surface-cube-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var module = Path.Combine( folder, "My Surface-2.shader" );
			File.WriteAllText( module, """
				import sbox.surface.v1;

				public struct My_Surface_2 : ISurface
				{
					[Srgb, Input( Inputs.Sky, "Sky" ), InputKey( Inputs.Sky, "Sky" ), InputSpace( Inputs.Sky, ColorSpace.Srgb ), Suffix( Inputs.Sky, "_color" ), InputDefault( Inputs.Sky, 1, 1, 1, 1 ), Pack( TextureFormat.DXT5 ), Channel( Mask.RGBA, Inputs.Sky, ColorSpace.Srgb )] TextureCube Sky;
					float Amount = 0.5;

					public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
					{

						o.Albedo = i.Sample( Sky, i.Normal ).rgb * Amount;

					}
				}
				""" );
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var compiler = new SlangCompiler( bin, [folder, Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache" ) };

			var compiled = compiler.CompileSurface( module );
			var sky = compiled.Material.Fields.Single( f => f.Name == "Sky" );
			Assert.AreEqual( MaterialFieldKind.TextureCube, sky.Kind );
			Assert.IsTrue( sky.IsTexture );
			Assert.AreEqual( 4, sky.Size );
			Assert.AreEqual( 4, compiled.Material.Fields.Single( f => f.Name == "Amount" ).Offset );

			var declarations = SurfaceDeclarations.Generate( compiled.Material, "My Surface-2", _ => null );
			StringAssert.Contains( declarations, "CreateInputTextureCube( Sky, Srgb, 8, \"\", \"_color\", \"Sky\", Default4( 1, 1, 1, 1 ) );" );
			StringAssert.Contains( declarations, "TextureCube g_tSky < Channel( RGBA, Box( Sky ), Srgb ); OutputFormat( DXT5 ); SrgbRead( true ); >;" );
			StringAssert.Contains( SlangCompiler.InstanceFile( new SurfaceShape( "My Surface-2", "My_Surface_2" ) ), "import \"My Surface-2.slang\";" );
			StringAssert.Contains( SlangCompiler.InstanceFile( new SurfaceShape( "rock", "Rock" ) ), "import rock;" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A surface compiles into forward, alpha-tested forward, depth and alpha-tested depth passes; its record is the
	/// struct in order with textures as four-byte slots; the alpha-tested depth pass reads only what opacity needs.
	/// </summary>
	[TestMethod]
	public void SurfaceCompilesEveryPass()
	{
		var rock = FreshCompiler().CompileSurface( Path.Combine( Surfaces, "rock.shader" ) );

		Assert.AreEqual( ShaderTier.Surface, rock.Tier );
		Assert.AreEqual( 28, rock.Material.Size );
		CollectionAssert.AreEqual( new[] { "Color@0", "Normal@4", "Rma@8", "Tint@12", "RoughnessScale@24" }, rock.Material.Fields.Select( f => $"{f.Name}@{f.Offset}" ).ToArray() );
		Assert.IsTrue( rock.Material.Field( "Color" ).Srgb );
		Assert.AreEqual( 2f, rock.Material.Field( "RoughnessScale" ).Max );

		Assert.IsNull( rock.Pass( ShaderPasses.Depth ).Pixel );
		var forward = rock.Pass( ShaderPasses.Forward ).Pixel;

		// Opaque depth's vertex stage reads the position alone (and the instance id), so it can draw from positions-only
		// vertices. Its render state can't blend or be translucent, so it has no translucent colour pass to compile
		var depthInputs = rock.Pass( ShaderPasses.Depth ).Vertex.Inputs.Select( i => i.Semantic + i.SemanticIndex ).ToArray();
		Assert.IsTrue( depthInputs.All( i => i is "POSITION0" or "TEXCOORD13" or "BLENDINDICES0" ), string.Join( ", ", depthInputs ) );
		Assert.IsTrue( rock.Pass( ShaderPasses.Forward ).Vertex.Inputs.Any( i => i.Semantic == "NORMAL" ) );
		Assert.IsFalse( rock.Material.States().CanDrawTranslucent );
		Assert.IsNull( rock.Pass( ShaderPasses.Forward + "Translucent" ) );
		Assert.IsNull( rock.Pass( ShaderPasses.Forward + "Translucent" + ShaderPasses.GpuDriven ) );
		Assert.IsTrue( forward.Bindings.Any( b => b.Kind == BindingKind.MaterialRecords && b.Set == 1 ) );
		Assert.IsTrue( forward.Bindings.Any( b => b.Variable == "g_MaterialTextures2D" && b.Set == 4 && b.Binding == ShaderAbi.BindlessTextures ) );
		Assert.IsTrue( forward.Bindings.Any( b => b.Name == "PerViewConstantBuffer_t" && b.Kind == BindingKind.ConstantBuffer && b.Size > 0 ) );
		Assert.IsTrue( forward.Bindings.All( b => b.Set is 1 or ShaderAbi.BindlessSet or ShaderAbi.ViewSet ) );

		// Per-view lighting and fog come from the view set, as the core shaders read them
		Assert.IsTrue( forward.Bindings.Any( b => b.Set == ShaderAbi.ViewSet && b.Name == ShaderAbi.ViewEnvironment ) );
		Assert.IsTrue( forward.Specializations.Any( s => s.Attribute == "ShadowFilterQuality" ) );
		Assert.IsTrue( forward.Globals.Members.Any( m => m.Name == "UserShadowFilterQuality" ), "the specialization constant keeps its member, as vfx does" );
		Assert.IsTrue( rock.Pass( ShaderPasses.Forward ).Vertex.Bindings.All( b => b.Set is 0 or ShaderAbi.BindlessSet or ShaderAbi.ViewSet ) );

		// Alpha-tested passes compile with today's alpha test (S_ALPHA_TEST: its cutoff and edge strength are globals), the
		// depth one in Depth mode as well (S_MODE_DEPTH), where Shade returns the coverage before lighting
		var alphaTested = rock.Pass( ShaderPasses.Forward + "AlphaTest" ).Pixel;
		Assert.IsTrue( alphaTested.Globals.Members.Any( m => m.Name == "g_flAlphaTestReference" ) );
		Assert.IsFalse( forward.Globals.Members.Any( m => m.Name == "g_flAlphaTestReference" ) );
		var depth = rock.Pass( ShaderPasses.DepthAlphaTest ).Pixel;
		Assert.IsTrue( depth.Globals.Members.Any( m => m.Name == "g_flAlphaTestReference" ) );
		StringAssert.Contains( rock.Generated, "SurfaceForward( i, m, m.Color.Slot, true )" );

		// Material textures are read with the module's sampler, its state from its annotations
		var sampler = forward.Bindings.Single( b => b.Kind == BindingKind.Sampler && b.Variable == "g_MaterialFiltering" );
		Assert.AreEqual( "ANISOTROPIC", sampler.Annotations?.Filter );
		Assert.IsFalse( rock.Generated.Contains( "SURFACE_LIGHT_HOOK", StringComparison.Ordinal ) );
	}

	/// <summary>
	/// A program guesses the parts of the passes its materials noted (SurfaceShaders.NoteMaterial), not every pass it has:
	/// an opaque static material its GPU-driven colour and depth passes where the device draws GPU-driven, its CPU-driven
	/// ones otherwise; an alpha-tested skinned one its skinned alpha-tested passes; a blended one its translucent colour
	/// pass alone, where the surface can blend (standard; rock can't, and has none); two materials' notes aren't crossed.
	/// </summary>
	[TestMethod]
	public void GuessesAreTheNotedMaterialsPasses()
	{
		var rock = FreshCompiler().CompileSurface( Path.Combine( Surfaces, "rock.shader" ) );
		Assert.IsNull( rock.GpuDrivenError, rock.GpuDrivenError );
		using var backend = new BackendDevice( Device );
		using var program = new SurfaceProgram( backend, rock );
		string[] Names( uint notes, bool gpuDriven ) => SurfacePassNotes.Resolve( notes, program, gpuDriven ).Select( p => p.Pass.Pass.Name ).Order( StringComparer.Ordinal ).ToArray();

		var opaque = SurfaceRenderState.Opaque;
		CollectionAssert.AreEqual( new[] { "DepthGpuDriven", "ForwardGpuDriven" }, Names( SurfacePassNotes.Of( opaque, SurfaceDrawKinds.Static ), true ) );
		CollectionAssert.AreEqual( new[] { "Depth", "Forward" }, Names( SurfacePassNotes.Of( opaque, SurfaceDrawKinds.Static ), false ) );
		CollectionAssert.AreEqual( new[] { "DepthAlphaTestSkinned", "ForwardAlphaTestSkinned" }, Names( SurfacePassNotes.Of( opaque with { AlphaTest = true }, SurfaceDrawKinds.Skinned ), true ) );
		var blended = SurfacePassNotes.Of( opaque with { Blend = SurfaceBlend.Alpha, DepthWrite = false }, SurfaceDrawKinds.Static );
		CollectionAssert.AreEqual( Array.Empty<string>(), Names( blended, true ) );
		var standard = FreshCompiler().CompileSurface( Path.Combine( Core, "shaders", "standard.shader" ) );
		Assert.IsNull( standard.GpuDrivenError, standard.GpuDrivenError );
		using ( var blendable = new SurfaceProgram( backend, standard ) )
			CollectionAssert.AreEqual( new[] { "ForwardTranslucentGpuDriven" }, SurfacePassNotes.Resolve( blended, blendable, true ).Select( p => p.Pass.Pass.Name ).ToArray() );

		var both = Names( SurfacePassNotes.Of( opaque, SurfaceDrawKinds.Static ) | SurfacePassNotes.Of( opaque with { AlphaTest = true }, SurfaceDrawKinds.Skinned ), true );
		Assert.AreEqual( 4, both.Length, string.Join( ", ", both ) );
		Assert.IsFalse( both.Any( n => n.Contains( "AlphaTestGpuDriven", StringComparison.Ordinal ) ), "an opaque static material and an alpha-tested skinned one make no alpha-tested GPU-driven guesses" );
	}

	/// <summary>
	/// Behind a loading screen a surface with features guesses no fragment parts
	/// (<see cref="SurfaceProgram.GuessesFragmentParts"/>): its passes draw with pipelines specialised for their materials'
	/// features then, whose fragment parts a guess without them never matches. Outside a load, and for a surface with no
	/// features, it guesses them. Before, a cold Flatgrass load's 28 fragment guesses were 44 s of the builders' processor
	/// time on an RX 5700 XT, none linked.
	/// </summary>
	[TestMethod]
	public void NoFragmentGuessesForSpecialisedPipelinesBehindALoadingScreen()
	{
		var standard = FreshCompiler().CompileSurface( Path.Combine( Core, "shaders", "standard.shader" ) );
		Assert.IsTrue( standard.Material.Features.Count > 0, "standard has features" );
		using var backend = new BackendDevice( Device );
		if ( !backend.Surfaces.SpecializeFeatures ) Assert.Inconclusive( "The device doesn't specialise surfaces' features" );
		using var program = new SurfaceProgram( backend, standard );
		try
		{
			Assert.IsTrue( program.GuessesFragmentParts, "outside a load" );
			backend.Loading = true;
			Assert.IsFalse( program.GuessesFragmentParts, "behind a loading screen" );
		}
		finally
		{
			backend.Loading = false;
		}
	}

	[TestMethod]
	public void SurfaceInputPresenceFollowsTheMeshLayout()
	{
		VertexInputSlot[] inputs = [
			new( 0, "COLOR", 0, ScalarKind.Float, 4 ),
			new( 1, "HAS_COLOR", 0, ScalarKind.Float, 1 ),
			new( 2, "HAS_COLOR", 1, ScalarKind.Float, 1 )
		];
		var missing = SurfaceProgram.VertexAttributes( new VertexLayout( 12, [new( VertexSemantic.Position, 0, VertexFormat.Float3, 0 )] ), inputs );
		Assert.AreEqual( new VertexAttribute( 0, 2, VertexFormat.Float4, 0 ), missing[0] );
		Assert.AreEqual( new VertexAttribute( 1, 2, VertexFormat.Float, 0 ), missing[1] );

		var painted = SurfaceProgram.VertexAttributes( new VertexLayout( 4, [new( VertexSemantic.Color, 0, VertexFormat.UByte4Norm, 0 )], vertexCache: true ), inputs );
		Assert.AreEqual( new VertexAttribute( 0, 0, VertexFormat.UByte4Norm, 0 ), painted[0] );
		Assert.AreEqual( new VertexAttribute( 1, 4, VertexFormat.Float, 12 ), painted[1] );
		Assert.AreEqual( new VertexAttribute( 2, 4, VertexFormat.Float, 0 ), painted[2] );
	}

	[TestMethod]
	public void GpuDrivenSurfacePresenceReadsTheSemanticMask()
	{
		var shape = new SurfaceShape( "module", "Material" );
		var input = new VertexInputSlot( 0, "HAS_COLOR", 1, ScalarKind.Float, 1 ) { Field = "mesh.HasColor" };
		var vertex = SlangCompiler.GpuDrivenVertex( shape, [input] );
		StringAssert.Contains( vertex, "GeometryRecord_Semantics + 4 * GeometryRecord_SemanticsStride" );
		StringAssert.Contains( vertex, "& 131072u" ); // COLOR1 is bit 145.
		Assert.ThrowsException<ShaderCompileException>( () => SlangCompiler.GpuDrivenVertex( shape, [input with { Components = 2 }] ) );
	}

	/// <summary>
	/// An interpolated surface (blendable.shader) reads its Varyings from the mesh by semantic and passes them to the pixel
	/// stage; its fields say which .vmat value they take.
	/// </summary>
	[TestMethod]
	public void InterpolatedSurfaceReadsItsVaryings()
	{
		var blendable = Compiler().CompileSurface( Path.Combine( Core, "shaders", "blendable.shader" ) );
		var inputs = blendable.Pass( ShaderPasses.Forward ).Vertex.Inputs;
		Assert.IsTrue( inputs.Any( i => i.Semantic == "TEXCOORD" && i.SemanticIndex == 4 && i.Components == 4 ) );
		Assert.IsTrue( inputs.Any( i => i.Semantic == "TEXCOORD" && i.SemanticIndex == 5 && i.Components == 4 ) );
		StringAssert.Contains( blendable.Generated, "struct SurfaceMeshVaryings { float4 Blend : TEXCOORD4; float4 Paint : TEXCOORD5; };" );
		StringAssert.Contains( blendable.Generated, "extension Blendable : SurfaceHookVertex {}" );
		Assert.IsFalse( blendable.Hooks.HasFlag( SurfaceHooks.Displaces ), "its Vertex sets Varyings alone: depth keeps positions-only vertices" );
		Assert.AreEqual( "F_MULTIBLEND", blendable.Material.Field( "ExtraLayers" ).Source );
		Assert.AreEqual( "ShaderVersion", blendable.Material.Field( "Version" ).Source );
		Assert.IsNull( blendable.Material.Field( "ColorA" ).Source );
		Assert.IsTrue( blendable.Pass( ShaderPasses.Forward ).Pixel.Bindings.Any( b => b.Kind == BindingKind.Sampler && b.Variable == "g_BlendableFiltering" ) );
	}

	/// <summary>
	/// A surface whose Vertex moves its vertices by its Varyings (fur.shader): every vertex stage reads
	/// its Varyings (the mesh's colour), opaque depth included, and the device knows it displaces, so depth and the ids
	/// prepass don't place its vertices from their positions alone.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void InterpolatedVertexSurfaceDisplacesWithItsVaryings()
	{
		var fur = Compiler().CompileSurface( Path.Combine( Core, "shaders", "fur.shader" ) );
		StringAssert.Contains( fur.Generated, "#define SURFACE_VERTEX_HOOK 1" );
		Assert.IsTrue( fur.Hooks.HasFlag( SurfaceHooks.Displaces ), "its Vertex moves vertices" );
		foreach ( var name in new[] { ShaderPasses.Forward, ShaderPasses.Depth, ShaderPasses.DepthAlphaTest } )
			Assert.IsTrue( fur.Pass( name ).Vertex.Inputs.Any( i => i.Semantic == "COLOR" && i.SemanticIndex == 0 ), $"{name} doesn't read the mesh's colour" );
		Assert.IsNull( fur.GpuDrivenError, fur.GpuDrivenError );
		Assert.IsTrue( fur.Material.RenderState.AlphaTest );

		using var backend = new BackendDevice( Device );
		using var program = new SurfaceProgram( backend, fur );
		Assert.IsTrue( program.Displaces );
	}

	/// <summary>
	/// A surface material's depth draws take the shared depth-only material once its program is known not to move vertices,
	/// while it draws opaque, one-sided and without alpha test; before its program is found it draws its own, and lists
	/// made once from it are made again.
	/// </summary>
	[TestMethod]
	public void OpaqueSurfacesDrawDepthOnlyOnceTheirProgramIsKnown()
	{
		var compiled = Compiler().CompileSurface( Path.Combine( Surfaces, "rock.shader" ) );
		using var backend = new BackendDevice( Device );
		using var program = new SurfaceProgram( backend, compiled );
		Assert.IsFalse( program.Displaces );

		using var rock = new Rock();
		Assert.IsFalse( rock.DepthOnlyNow, "no program yet" );
		Assert.IsTrue( rock.DepthOnlyPending );

		// Lists made from every material's answer ask again only when the epoch moves, so each change moves it
		var epoch = GpuMaterial.DepthOnlyEpoch;
		void Moved( string what )
		{
			Assert.AreNotEqual( epoch, GpuMaterial.DepthOnlyEpoch, what );
			epoch = GpuMaterial.DepthOnlyEpoch;
		}

		rock.Program = program;
		Assert.IsTrue( rock.DepthOnlyNow );
		Assert.IsFalse( rock.DepthOnlyPending );
		Moved( "program found" );

		rock.AlphaTest = true;
		Assert.IsFalse( rock.DepthOnlyNow, "alpha tested" );
		Moved( "alpha test" );
		rock.AlphaTest = false;

		rock.TwoSided = true;
		Assert.IsTrue( rock.DepthOnlyNow, "two-sided, which takes the depth-only material that draws both faces" );
		Moved( "two-sided" );
		rock.TwoSided = false;

		epoch = GpuMaterial.DepthOnlyEpoch;
		program.Stale = true;
		Assert.IsFalse( rock.DepthOnlyNow, "dropped by a hotload" );
		Assert.IsTrue( rock.DepthOnlyPending );
		Moved( "hotload" );
	}

	/// <summary>
	/// Colour after a prepass that wrote its triangles' depth (the visibility-driven forward pass) doesn't write it again: an
	/// opaque surface tests greater-or-equal, an alpha-tested one equal, which keeps early depth testing. Without a prepass
	/// both test greater-or-equal and write.
	/// </summary>
	[TestMethod]
	public void ForwardAfterThePrepassDoesntWriteDepth()
	{
		var compiled = Compiler().CompileSurface( Path.Combine( Surfaces, "rock.shader" ) );
		using var backend = new BackendDevice( Device );
		using var program = new SurfaceProgram( backend, compiled );
		var pass = program.Pass( ShaderPasses.Forward );
		var opaque = SurfaceRenderState.Opaque;
		var alphaTested = opaque with { AlphaTest = true };
		GraphicsPipelineInfo Info( SurfaceRenderState state, bool prepassed ) => program.Info( pass, backend.PulledLayout, Format.RGBA16Float, Format.D32Float, 4, null, null, state, false, false, prepassed, false );

		var plain = Info( opaque, false );
		Assert.IsTrue( plain.DepthWrite );
		Assert.AreEqual( CompareFunction.GreaterEqual, plain.DepthCompare );

		var prepassed = Info( opaque, true );
		Assert.IsFalse( prepassed.DepthWrite, "opaque after the prepass" );
		Assert.AreEqual( CompareFunction.GreaterEqual, prepassed.DepthCompare, "its prepass may have pulled positions with another shader" );

		var tested = Info( alphaTested, true );
		Assert.IsFalse( tested.DepthWrite, "alpha-tested after the prepass" );
		Assert.AreEqual( CompareFunction.Equal, tested.DepthCompare );
	}

	/// <summary>
	/// A static overlay keeps its render state's depth bias in its colour pass, as native's render state gives it: it lies on
	/// the surface under it, which wrote that depth first, and without the bias loses the depth test to it over much of
	/// its area. Its material resolves to no depth write and <c>[DepthBias( 250, 0.5 )]</c>; its forward pipeline biases
	/// depth, an unbiased surface's doesn't.
	/// </summary>
	[TestMethod]
	public void StaticOverlayColourKeepsItsDepthBias()
	{
		var compiled = Compiler().CompileSurface( Path.Combine( Core, "shaders", "static_overlay.shader" ) );
		var state = compiled.Material.States().Resolve( new byte[compiled.Material.Size] );
		Assert.IsFalse( state.DepthWrite, "NoDepthWrite" );
		Assert.AreEqual( 250f, state.DepthBias );
		Assert.AreEqual( 0.5f, state.SlopeDepthBias );

		using var backend = new BackendDevice( Device );
		using var program = new SurfaceProgram( backend, compiled );
		var pass = program.Pass( ShaderPasses.Forward );
		Assert.IsTrue( program.Info( pass, backend.PulledLayout, Format.RGBA16Float, Format.D32Float, 4, null, null, state, false, false, false, false ).DepthBias, "the overlay's colour" );
		Assert.IsFalse( program.Info( pass, backend.PulledLayout, Format.RGBA16Float, Format.D32Float, 4, null, null, state with { DepthBias = 0, SlopeDepthBias = 0 }, false, false, false, false ).DepthBias, "unbiased colour" );
		Assert.IsTrue( program.Info( pass, backend.PulledLayout, Format.Unknown, Format.D32Float, 4, null, null, SurfaceRenderState.Opaque, false, false, false, false ).DepthBias, "depth alone takes the pass's" );
	}

	/// <summary>
	/// A forward pass's pixel module without its outputs past location 0 is made with the program, on the thread that compiles
	/// it: a pipeline into a view with no normals target (a cube capture's face) finds it made, rather than making it on the
	/// thread that records the draw.
	/// </summary>
	[TestMethod]
	public void PixelModuleWithoutNormalsIsMadeWithTheProgram()
	{
		var compiled = Compiler().CompileSurface( Path.Combine( Surfaces, "rock.shader" ) );
		using var backend = new BackendDevice( Device );
		using var program = new SurfaceProgram( backend, compiled );
		var pass = program.Pass( ShaderPasses.Forward );
		Assert.IsTrue( pass.Forms.Outputs?.Any( o => o.Location >= 1 ) == true, "rock's forward pass writes the normals at target 1" );
		Assert.AreEqual( 1, pass.Forms.Modules.Count, "made with the program" );
		var ahead = pass.Forms.Modules.Values.Single();
		Assert.IsTrue( ahead.IsValid );

		var info = program.Info( pass, backend.PulledLayout, Format.RGBA16Float, Format.D32Float, 1, null, null, SurfaceRenderState.Opaque, false, false, false, false );
		Assert.AreEqual( ahead, info.FragmentShader, "a view without a normals target draws with the module made ahead" );
		Assert.AreEqual( 1, pass.Forms.Modules.Count, "none made for the pipeline" );
	}

	/// <summary>
	/// A pass and its <c>Lightmapped</c> and <c>Skinned</c> forms have the same pixel stage, so they share its outputs and its
	/// modules without some of them: the one made with the program is made once, a form a draw makes for one pass is found
	/// made by the others, and the program destroys each once (a second destroy throws).
	/// </summary>
	[TestMethod]
	public void PassesWithOnePixelStageShareItsModules()
	{
		var compiled = Compiler().CompileSurface( Path.Combine( Surfaces, "rock.shader" ) );
		using var backend = new BackendDevice( Device );
		var program = new SurfaceProgram( backend, compiled );
		try
		{
			foreach ( var name in new[] { ShaderPasses.Forward, ShaderPasses.Forward + "AlphaTest" } )
			{
				var forms = new[] { "", ShaderPasses.Lightmapped, ShaderPasses.Skinned }.Select( s => program.Pass( name + s ) ).ToArray();
				Assert.IsTrue( forms.All( p => p is not null ), $"{name} has its lightmapped and skinned forms" );
				var plain = forms[0];
				foreach ( var form in forms.Skip( 1 ) )
				{
					Assert.AreSame( plain.Pass.Pixel, form.Pass.Pixel, $"{form.Pass.Name}: the compiler shares the pixel stage" );
					Assert.AreEqual( plain.Pixel, form.Pixel, $"{form.Pass.Name}: one pixel module" );
					Assert.AreSame( plain.Forms.Modules, form.Forms.Modules, $"{form.Pass.Name}: its forms are the stage's" );
					Assert.AreSame( plain.Forms.Outputs, form.Forms.Outputs, $"{form.Pass.Name}: outputs read once" );
				}

				Assert.AreEqual( 1, plain.Forms.Modules.Count, $"{name}: one made with the program, not one per pass" );
				var ahead = plain.Forms.Modules.Values.Single();

				// Into a view without a normals target, every form draws with the module made ahead (or, when none could be
				// made, the stage's own)
				foreach ( var form in forms )
				{
					var info = program.Info( form, backend.PulledLayout, Format.RGBA16Float, Format.D32Float, 1, null, null, SurfaceRenderState.Opaque, false, false, false, false );
					Assert.AreEqual( ahead.IsValid ? ahead : plain.Pixel, info.FragmentShader, form.Pass.Name );
				}

				// One a draw makes for a pass (generic, so writing its coverage where it kills) is the others' too
				var made = program.Info( forms[0], backend.PulledLayout, Format.RGBA16Float, Format.D32Float, 1, null, null, SurfaceRenderState.Opaque, false, false, false, false, generic: true ).FragmentShader;
				var count = plain.Forms.Modules.Count;
				foreach ( var form in forms.Skip( 1 ) )
				{
					var info = program.Info( form, backend.PulledLayout, Format.RGBA16Float, Format.D32Float, 1, null, null, SurfaceRenderState.Opaque, false, false, false, false, generic: true );
					Assert.AreEqual( made, info.FragmentShader, form.Pass.Name );
				}

				Assert.AreEqual( count, plain.Forms.Modules.Count, $"{name}: none made again for the other passes" );
			}

			// Its GPU-driven passes have their own pixel stage, and their own forms
			if ( program.Pass( ShaderPasses.Forward + ShaderPasses.GpuDriven ) is { } gpu && !ReferenceEquals( gpu.Pass.Pixel, program.Pass( ShaderPasses.Forward ).Pass.Pixel ) )
				Assert.AreNotSame( program.Pass( ShaderPasses.Forward ).Forms.Modules, gpu.Forms.Modules );
		}
		finally
		{
			program.Dispose(); // Throws if a shared module is destroyed twice
		}
	}

	[TestMethod]
	public void ReplayFallbackOnlyBlocksOnceDrawn()
	{
		if ( !Device.Capabilities.PipelineLibraries ) Assert.Inconclusive( "Requires pipeline libraries" );
		var rock = Compiler().CompileSurface( Path.Combine( Surfaces, "rock.shader" ) );
		using var backend = new BackendDevice( Device );
		backend.Surfaces.GenericDraws = true;
		using var program = new SurfaceProgram( backend, rock );
		var pass = program.Pass( ShaderPasses.Forward );
		var vertex = BackendContext.GenericConstants( pass.Pass.Vertex, false, false, false );
		var pixel = BackendContext.GenericConstants( pass.Pass.Pixel, false, false, false );
		var request = new SurfacePipelineManifest.Request( pass, backend.PulledLayout, Format.RGBA16Float, Format.D32Float, 1,
			null, null, 42, SurfaceRenderState.Opaque, false, false, false, false );
		var info = program.Info( pass, request.Layout, request.Color, request.Depth, 1, vertex, pixel, request.State, false, false, false, false, generic: true );
		if ( !Device.FastLinks( info ) ) Assert.Inconclusive( "Requires fast linking" );

		var timeout = TimeSpan.FromSeconds( 60 );
		Device.HoldBuilders = true;
		try
		{
			program.Prewarm( [request] );
			Assert.IsTrue( System.Threading.SpinWait.SpinUntil( () => System.Threading.Volatile.Read( ref program.Prewarmed ) == 1, timeout ) );
			Assert.AreEqual( 0, Device.FallbackPartsPending );
			for ( int i = 0; i < 2; i++ )
			{
				var draw = program.Pipeline( pass, request.Layout, request.Color, request.Depth, 1, vertex, pixel,
					BackendContext.GenericKey( false, false, false ), request.State, generic: true );
				Assert.IsFalse( draw.IsValid );
				Assert.AreEqual( 1, Device.FallbackPartsPending );
			}
		}
		finally
		{
			Device.HoldBuilders = false;
			Assert.IsTrue( Device.WaitForPendingPipelines( timeout ) );
		}
	}

	/// <summary>
	/// The surface pipeline manifest (<see cref="SurfacePipelineManifest"/>): a pipeline a draw made is recorded by what asked
	/// for it, saved, read back by the next run and made ahead on a worker once the program compiles, so the same request
	/// finds it made without making another. Lines that don't read, or name a pass the program no longer has, are dropped,
	/// and an unreadable file is an empty one.
	/// </summary>
	[TestMethod]
	public void ManifestMakesRecordedPipelinesAhead()
	{
		var rock = Compiler().CompileSurface( Path.Combine( Surfaces, "rock.shader" ) );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-manifest-{Guid.NewGuid():N}" );
		var file = Path.Combine( folder, "surface-pipelines.txt" );
		try
		{
			using var backend = new BackendDevice( Device );
			var state = new SurfaceRenderState( SurfaceBlend.Opaque, true, true, 0, 0, false, false );
			SurfacePipelineManifest.Request RequestFor( SurfaceProgram program ) => new( program.Pass( ShaderPasses.Forward ), backend.PulledLayout, Format.RGBA16Float, Format.D32Float, 1,
				null, null, 42, state, false, false, false, false );

			// The first run: a draw's pipeline, recorded and saved
			using ( var first = new SurfaceProgram( backend, rock ) { SourceFile = "rock.shader" } )
			{
				var written = new SurfacePipelineManifest( file );
				written.Record( "rock.shader", RequestFor( first ) );
				written.Record( "rock.shader", RequestFor( first ) );
				Assert.AreEqual( 1, written.Recorded, "a request is kept once" );
				Assert.IsTrue( written.Save() );
				Assert.IsFalse( written.Save(), "nothing new to write" );
			}

			var good = File.ReadAllLines( file )[1];
			var noSuchPass = "rock.shader\tNoSuchPass" + good[("rock.shader\t" + ShaderPasses.Forward).Length..];
			File.AppendAllLines( file, ["not a line of the manifest", "rock.shader\t" + string.Join( '\t', Enumerable.Repeat( "x", 22 ) ), noSuchPass] );

			// The next run: made ahead as the program compiles, found made by the draw that asks for it
			using var program = new SurfaceProgram( backend, rock ) { SourceFile = "rock.shader" };
			var read = new SurfacePipelineManifest( file );
			Assert.AreEqual( 3, read.Loaded, "lines without a file aren't read" );
			var requests = read.Take( "rock.shader", program );
			Assert.AreEqual( 1, requests.Count );
			Assert.AreEqual( 2, read.Dropped, "a line that doesn't read and one naming a pass the program lacks are dropped" );
			Assert.IsNull( read.Take( "rock.shader", program ), "taken once" );

			program.Prewarm( requests );
			var deadline = DateTime.UtcNow.AddSeconds( 30 );
			while ( program.Prewarmed == 0 && DateTime.UtcNow < deadline ) System.Threading.Thread.Sleep( 10 );
			Assert.AreEqual( 1, program.Prewarmed, "made ahead" );

			// With pipeline libraries made on a worker and kept, so the draw makes none; without them made whole on the device's
			// builders into the pipeline cache (Device.WarmGraphicsPipeline), which the draw's own then finds
			if ( !Device.Capabilities.PipelineLibraries ) Assert.IsTrue( Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
			var made = Device.PipelineCreation.Made;
			var r = RequestFor( program );
			var pipeline = program.Pipeline( r.Pass, r.Layout, r.Color, r.Depth, r.Samples, r.VertexConstants, r.PixelConstants, r.ConstantsKey, r.State );
			Assert.IsTrue( pipeline.IsValid );
			if ( Device.Capabilities.PipelineLibraries ) Assert.AreEqual( made, Device.PipelineCreation.Made, "the draw's request found it made" );

			Assert.IsTrue( read.Save(), "the dropped lines are written out" );
			Assert.AreEqual( 2, File.ReadAllLines( file ).Length, "the header and the one good line" );
			Assert.IsNull( read.Take( "rock.shader", program ) );
			read.Rearm( "rock.shader" );
			Assert.AreEqual( 1, read.Take( "rock.shader", program ).Count, "the next load replays the remaining request" );

			File.WriteAllBytes( file, [0xff, 0xfe, 0x00, 0x01] );
			Assert.AreEqual( 0, new SurfacePipelineManifest( file ).Loaded, "an unreadable file is an empty one" );
		}
		finally
		{
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A specialised pipeline's line keeps its feature values (<see cref="SurfacePipelineManifest.Request.Features"/>) and
	/// reads them back, after an overlay stencil too; an unspecialised one has none.
	/// </summary>
	[TestMethod]
	public void ManifestKeepsFeatureValues()
	{
		var rock = Compiler().CompileSurface( Path.Combine( Surfaces, "rock.shader" ) );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-manifest-features-{Guid.NewGuid():N}" );
		var file = Path.Combine( folder, "surface-pipelines.txt" );
		try
		{
			using var backend = new BackendDevice( Device );
			using var program = new SurfaceProgram( backend, rock ) { SourceFile = "rock.shader" };
			var state = new SurfaceRenderState( SurfaceBlend.Opaque, true, true, 0, 0, false, false );
			SurfacePipelineManifest.Request RequestFor( OverlayStencil stencil, int[] features ) => new( program.Pass( ShaderPasses.Forward ), backend.PulledLayout, Format.RGBA16Float, Format.D32FloatS8Uint, 1,
				null, null, 42, state, false, false, false, false, stencil, features );

			var written = new SurfacePipelineManifest( file );
			written.Record( "rock.shader", RequestFor( OverlayStencil.None, null ) );
			written.Record( "rock.shader", RequestFor( OverlayStencil.None, [3, 0, 7] ) );
			written.Record( "rock.shader", RequestFor( OverlayStencil.Test, [1] ) );
			Assert.AreEqual( 3, written.Recorded );
			Assert.IsTrue( written.Save() );

			var requests = new SurfacePipelineManifest( file ).Take( "rock.shader", program );
			Assert.AreEqual( 3, requests.Count );
			Assert.IsNull( requests[0].Features );
			CollectionAssert.AreEqual( new[] { 3, 0, 7 }, requests[1].Features );
			Assert.AreEqual( OverlayStencil.Test, requests[2].Stencil );
			CollectionAssert.AreEqual( new[] { 1 }, requests[2].Features );
		}
		finally
		{
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// The 3D skybox's constant (<see cref="BackendContext.SkyboxId"/>) reaches only stages that declare it: glass reads it, a
	/// surface that doesn't compiles the same in the skybox, so its skybox draws make the world's pipeline (the same constants)
	/// instead of a second one. A manifest line asking for such a skybox pipeline is dropped; glass's is kept.
	/// </summary>
	[TestMethod]
	public void SkyboxDrawsShareTheWorldsPipelinesUnlessTheShaderReadsTheSkybox()
	{
		var rock = Compiler().CompileSurface( Path.Combine( Surfaces, "rock.shader" ) );
		var glass = Compiler().CompileSurface( Path.Combine( Core, "shaders", "glass.shader" ) );
		var rockPass = rock.Pass( ShaderPasses.Forward );
		var glassPass = glass.Pass( ShaderPasses.Forward );
		Assert.IsFalse( BackendContext.ReadsSkybox( rockPass ), "rock doesn't read the skybox constant" );
		Assert.IsTrue( BackendContext.ReadsSkybox( glassPass ), "glass does (Skybox, for its refraction)" );

		static SpecializationConstant[] Generic( CompiledStage stage, bool skybox ) => BackendContext.GenericConstants( stage, true, false, skybox );
		foreach ( var stage in new[] { rockPass.Vertex, rockPass.Pixel } )
		{
			if ( Generic( stage, false ) is not { } world ) continue;
			CollectionAssert.AreEqual( world, Generic( stage, true ), $"rock's {stage.Stage} stage: the skybox's constants are the world's" );
		}

		var glassStage = BackendContext.ReadsSkybox( glassPass.Pixel ) ? glassPass.Pixel : glassPass.Vertex;
		if ( Generic( glassStage, false ) is { } glassWorld )
			CollectionAssert.AreNotEqual( glassWorld, Generic( glassStage, true ), "glass's skybox draws keep a pipeline of their own" );

		var folder = Path.Combine( Path.GetTempPath(), $"borealis-manifest-skybox-{Guid.NewGuid():N}" );
		var file = Path.Combine( folder, "surface-pipelines.txt" );
		try
		{
			using var backend = new BackendDevice( Device );
			using var rockProgram = new SurfaceProgram( backend, rock ) { SourceFile = "rock.shader" };
			using var glassProgram = new SurfaceProgram( backend, glass ) { SourceFile = "glass.shader" };
			var state = new SurfaceRenderState( SurfaceBlend.Opaque, true, true, 0, 0, false, false );
			SpecializationConstant[] Sky( bool skybox ) => [new SpecializationConstant( BackendContext.SkyboxId, skybox ? 1u : 0u )];
			SurfacePipelineManifest.Request RequestFor( SurfaceProgram program, bool skybox ) => new( program.Pass( ShaderPasses.Forward ), backend.PulledLayout, Format.RGBA16Float, Format.D32Float, 1,
				Sky( skybox ), Sky( skybox ), skybox ? 8u : 0u, state, false, false, false, false );

			var written = new SurfacePipelineManifest( file );
			written.Record( "rock.shader", RequestFor( rockProgram, false ) );
			written.Record( "rock.shader", RequestFor( rockProgram, true ) );
			written.Record( "glass.shader", RequestFor( glassProgram, true ) );
			Assert.IsTrue( written.Save() );

			var read = new SurfacePipelineManifest( file );
			Assert.AreEqual( 1, read.Take( "rock.shader", rockProgram ).Count, "rock's skybox line is dropped" );
			Assert.AreEqual( 1, read.Take( "glass.shader", glassProgram ).Count, "glass's is kept" );
			Assert.AreEqual( 1, read.Dropped );
		}
		finally
		{
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Every pass comes again for lightmapped draws, with the vertex stage that reads the mesh's lightmap uv (TEXCOORD3);
	/// the plain one doesn't read it.
	/// </summary>
	[TestMethod]
	public void LightmappedPassesReadTheLightmapUv()
	{
		var rock = FreshCompiler().CompileSurface( Path.Combine( Surfaces, "rock.shader" ) );
		static bool ReadsLightmapUv( CompiledStage vertex ) => vertex.Inputs.Any( i => i.Semantic == "TEXCOORD" && i.SemanticIndex == 3 );

		// Opaque depth reads the position alone, lightmapped or not
		Assert.AreSame( rock.Pass( ShaderPasses.Depth ).Vertex, rock.Pass( ShaderPasses.Depth + ShaderPasses.Lightmapped ).Vertex );
		foreach ( var name in new[] { ShaderPasses.Forward, ShaderPasses.Forward + "AlphaTest", ShaderPasses.DepthAlphaTest } )
		{
			var plain = rock.Pass( name );
			var lightmapped = rock.Pass( name + ShaderPasses.Lightmapped );
			Assert.IsFalse( ReadsLightmapUv( plain.Vertex ), name );
			Assert.IsTrue( ReadsLightmapUv( lightmapped.Vertex ), name + ShaderPasses.Lightmapped );
			Assert.AreSame( plain.Pixel, lightmapped.Pixel, "the pixel stage is shared" );
		}
	}

	/// <summary>
	/// Every pass also comes GPU-driven, the translucent forward pass too where the surface has one: its vertex stage pulls
	/// its vertices (no vertex inputs), and neither stage reads the CPU-driven records' buffer. A surface whose render state
	/// can't draw translucent (rock, foliage, blendable) has no translucent colour pass, CPU-driven or GPU-driven; one that can (standard) has.
	/// </summary>
	[TestMethod]
	public void SurfacesHaveGpuDrivenPasses()
	{
		foreach ( var path in new[] { Path.Combine( Surfaces, "rock.shader" ), Path.Combine( Core, "shaders", "foliage.shader" ), Path.Combine( Core, "shaders", "blendable.shader" ), Path.Combine( Core, "shaders", "standard.shader" ) } )
		{
			var surface = FreshCompiler().CompileSurface( path );
			Assert.IsNull( surface.GpuDrivenError, surface.GpuDrivenError );
			var translucent = surface.Material.States().CanDrawTranslucent;
			Assert.AreEqual( path.EndsWith( "standard.shader", StringComparison.Ordinal ), translucent, Path.GetFileName( path ) );
			Assert.AreEqual( translucent, surface.Pass( ShaderPasses.Forward + "Translucent" ) is not null, Path.GetFileName( path ) );
			foreach ( var name in new[] { ShaderPasses.Forward, ShaderPasses.Forward + "AlphaTest", ShaderPasses.Forward + "Translucent", ShaderPasses.Depth, ShaderPasses.DepthAlphaTest } )
			{
				foreach ( var suffix in new[] { ShaderPasses.GpuDriven, ShaderPasses.GpuDriven + ShaderPasses.Lightmapped } )
				{
					var pass = surface.Pass( name + suffix );
					if ( name == ShaderPasses.Forward + "Translucent" && !translucent )
					{
						Assert.IsNull( pass, $"{Path.GetFileName( path )} {name}{suffix}" );
						continue;
					}

					Assert.IsNotNull( pass, $"{Path.GetFileName( path )} {name}{suffix}" );
					Assert.AreEqual( 0, pass.Vertex.Inputs.Count, $"{name}{suffix} reads vertex inputs" );
					foreach ( var stage in new[] { pass.Vertex, pass.Pixel } )
						Assert.IsFalse( stage is not null && stage.Bindings.Any( b => b.Kind == BindingKind.MaterialRecords ), $"{name}{suffix} reads the CPU-driven records" );
				}
			}
		}
	}

	/// <summary>
	/// The disk cache: a second compile of an unchanged module comes from it with the same SPIR-V; a change to the module
	/// (or anything it read) compiles again.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void CompileCacheKeepsUnchangedModules()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-surface-cache-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var module = Path.Combine( folder, "cached_rock.shader" );
			File.WriteAllText( module, File.ReadAllText( Path.Combine( Surfaces, "rock.shader" ) ).Replace( "public struct Rock", "public struct CachedRock", StringComparison.Ordinal ) );
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var compiler = new SlangCompiler( bin, [Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache" ) };

			var first = compiler.CompileSurface( module );
			var second = compiler.CompileSurface( module );
			Assert.IsFalse( first.FromCache );
			Assert.IsTrue( second.FromCache );
			Assert.IsTrue( first.Dependencies.Any( d => d.EndsWith( "lighting.slangh", StringComparison.OrdinalIgnoreCase ) ), "the core includes are dependencies" );
			CollectionAssert.AreEquivalent( first.Passes.Keys.ToArray(), second.Passes.Keys.ToArray() );
			foreach ( var (name, pass) in first.Passes )
			{
				CollectionAssert.AreEqual( pass.Vertex.Spirv, second.Pass( name ).Vertex.Spirv, name );
				if ( pass.Pixel is not null ) CollectionAssert.AreEqual( pass.Pixel.Spirv, second.Pass( name ).Pixel.Spirv, name );
			}

			Assert.AreSame( second.Pass( ShaderPasses.Forward ).Pixel, second.Pass( ShaderPasses.Forward + ShaderPasses.Lightmapped ).Pixel, "shared stages stay shared" );
			Assert.AreEqual( first.Material.Size, second.Material.Size );

			File.AppendAllText( module, "\n// changed\n" );
			Assert.IsFalse( compiler.CompileSurface( module ).FromCache, "a changed module compiles again" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// The caches are keyed on what a compile reads and the compiler's <see cref="SlangCompiler.Version"/>, not on this
	/// assembly's build: an engine build, or a Debug build beside a Release one, keeps them.
	/// </summary>
	[TestMethod]
	public void CacheKeyIsNotTheAssemblysBuild()
	{
		var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
		var identity = CompileCache.Identity( bin );
		StringAssert.StartsWith( identity, $"{SlangCompiler.Version}:" );
		Assert.IsFalse( identity.Contains( typeof( SlangCompiler ).Assembly.ManifestModule.ModuleVersionId.ToString(), StringComparison.OrdinalIgnoreCase ) );
	}

	/// <summary>
	/// The compiler's identity uses Slang's release across platforms: the build compiles
	/// the engine's shaders offline on Windows, and Linux and macOS, which ship those files, read them as current rather than
	/// compiling every engine shader at run time.
	/// </summary>
	[TestMethod]
	public void CacheKeyIsTheSameOnEveryPlatform()
	{
		var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
		var identity = CompileCache.Identity( bin );
		Assert.AreEqual( $"{SlangCompiler.Version}:slang {Borealis.Slang.Native.SlangApi.BuildTag( bin )}", identity );
		StringAssert.Matches( identity, new System.Text.RegularExpressions.Regex( @":slang \d+\.\d+" ) );
		foreach ( var library in Directory.EnumerateFiles( bin ).Where( f => Path.GetFileName( f ).Contains( "slang", StringComparison.OrdinalIgnoreCase ) ) )
		{
			var hash = Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( File.ReadAllBytes( library ) ) );
			Assert.IsFalse( identity.Contains( hash[..16], StringComparison.OrdinalIgnoreCase ), $"the identity holds {Path.GetFileName( library )}'s contents" );
		}
	}

	/// <summary>
	/// What the compiler generates for fixed inputs is as it was when <see cref="SlangCompiler.Version"/> was last raised: a
	/// change to it must raise the version, or caches would keep shaders compiled the old way.
	/// </summary>
	[TestMethod]
	public void GeneratedCodeNeedsAVersion()
	{
		var fingerprint = SlangCompiler.Fingerprint();
		Assert.AreEqual( SlangCompiler.GeneratedFingerprint, fingerprint, $"What SlangCompiler generates changed: raise SlangCompiler.Version and set GeneratedFingerprint to \"{fingerprint}\"" );
	}

	/// <summary>
	/// Surfaces compiled at once from several threads (their stages on the compile threads together) come out as each does
	/// alone.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void ParallelCompilesMatchSerialOnes()
	{
		Compiler();
		var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
		var files = new[] { Path.Combine( Surfaces, "rock.shader" ), Path.Combine( Core, "shaders", "glass.shader" ), Path.Combine( Surfaces, "rock_raw.shader" ) };
		var compiler = new SlangCompiler( bin, [Path.Combine( Core, "shaders" )] );
		CompiledShader Compile( string file ) => file.EndsWith( "_raw.shader", StringComparison.Ordinal ) ? compiler.CompileRaw( file ) : compiler.CompileSurface( file );
		var alone = files.Select( Compile ).ToArray();
		var together = files.AsParallel().AsOrdered().WithDegreeOfParallelism( files.Length ).Select( Compile ).ToArray();
		for ( int i = 0; i < files.Length; i++ )
		{
			CollectionAssert.AreEquivalent( alone[i].Passes.Keys.ToArray(), together[i].Passes.Keys.ToArray(), files[i] );
			foreach ( var (name, pass) in alone[i].Passes )
			{
				CollectionAssert.AreEqual( pass.Vertex.Spirv, together[i].Pass( name ).Vertex.Spirv, $"{files[i]} {name}" );
				if ( pass.Pixel is not null ) CollectionAssert.AreEqual( pass.Pixel.Spirv, together[i].Pass( name ).Pixel.Spirv, $"{files[i]} {name}" );
			}

			CollectionAssert.AreEqual( alone[i].Dependencies.ToArray(), together[i].Dependencies.ToArray(), files[i] );
		}
	}

	/// <summary>
	/// The alpha-tested depth pass writes nothing but coverage: it skips the decals (which don't change opacity), for the
	/// plain shading model and the final combiner alike, so neither reads the decal buffer.
	/// </summary>
	[TestMethod]
	public void AlphaTestedDepthSkipsDecals()
	{
		var compiler = Compiler();
		var rock = compiler.CompileSurface( Path.Combine( Surfaces, "rock.shader" ) );
		var standard = compiler.CompileSurface( Path.Combine( Core, "shaders", "standard.shader" ) );
		foreach ( var (name, shader) in new[] { ("rock", rock), ("standard", standard) } )
		{
			Assert.IsTrue( shader.Pass( ShaderPasses.Forward ).Pixel.Bindings.Any( b => b.Variable == "DecalBuffer" ), $"{name} forward applies decals" );
			Assert.IsFalse( shader.Pass( ShaderPasses.DepthAlphaTest ).Pixel.Bindings.Any( b => b.Variable == "DecalBuffer" ), $"{name} depth" );
			Assert.IsFalse( shader.Pass( ShaderPasses.DepthAlphaTest + ShaderPasses.GpuDriven ).Pixel.Bindings.Any( b => b.Variable == "DecalBuffer" ), $"{name} GPU-driven depth" );
		}
	}

	/// <summary>
	/// A surface whose Evaluate sets <c>o.Unlit = true</c> compiles its lighting out: the unlit template's forward pixel stage
	/// binds none of what the lit template's light loop reads (shadows, probes, DDGI, baked lighting, the BRDF lookup, light
	/// modulators), only what both read.
	/// </summary>
	[TestMethod]
	public void ConstantUnlitCompilesTheLightingOut()
	{
		var compiler = Compiler();
		var templates = Path.Combine( Path.GetDirectoryName( Core ), "templates" );
		static string[] Names( CompiledShader shader ) => [.. shader.Pass( ShaderPasses.Forward ).Pixel.Bindings.Select( b => b.Variable ?? b.Name ).Distinct()];
		var lit = Names( compiler.CompileSurface( Path.Combine( templates, "material.shader" ) ) );
		var unlit = Names( compiler.CompileSurface( Path.Combine( templates, "unlit.shader" ) ) );
		var lighting = lit.Except( unlit ).ToArray();
		CollectionAssert.IsSubsetOf( unlit, lit, $"unlit binds what lit doesn't: {string.Join( ", ", unlit.Except( lit ) )}" );
		Assert.IsTrue( lighting.Any( n => System.Text.RegularExpressions.Regex.IsMatch( n, "Shadow" ) ), $"the lit template's own: {string.Join( ", ", lighting )}" );
		Assert.IsFalse( unlit.Any( n => System.Text.RegularExpressions.Regex.IsMatch( n, "Shadow|Probe|DDGI|BRDF|BakedLighting|LightModulator" ) ), $"the unlit template binds: {string.Join( ", ", unlit )}" );
	}

	/// <summary>Slang's size passes strip unused lighting resources from alpha-tested depth shaders.</summary>
	[TestMethod]
	public void AlphaTestedDepthStripsLightingBindings()
	{
		var standard = FreshCompiler().CompileSurface( Path.Combine( Core, "shaders", "standard.shader" ) );
		foreach ( var suffix in new[] { "", ShaderPasses.GpuDriven } )
		{
			var forward = standard.Pass( ShaderPasses.Forward + suffix ).Pixel;
			var depth = standard.Pass( ShaderPasses.DepthAlphaTest + suffix ).Pixel;
			foreach ( var variable in new[] { "BRDFLookup", "BinnedLightBufferV2" } )
			{
				Assert.IsTrue( forward.Bindings.Any( b => b.Variable == variable ), $"{forward.Entry} uses {variable}" );
				Assert.IsFalse( depth.Bindings.Any( b => b.Variable == variable ), $"{depth.Entry} should omit {variable}" );
			}
		}
	}

	/// <summary>Slang strips code after a constant return and the binding read only by that code.</summary>
	[TestMethod]
	public void OptimizerStripsDeadCodeAndItsBindings()
	{
		Compiler();
		var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );

		var folder = Path.Combine( Path.GetTempPath(), "borealis-optimizer-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var path = Path.Combine( folder, "dead_binding.shader" );
			File.WriteAllText( path, """
				// MODES: Default();
				#include "sbox/pass.slangh"
				#include "system.fxc"
				#include "common.fxc"

				struct PS_INPUT { float4 vPositionSs : SV_Position; };

				#if ( PROGRAM == VFX_PROGRAM_PS )
				Texture2D g_tLive < Attribute( "Live" ); >;
				Texture2D g_tDead < Attribute( "Dead" ); >;
				static const bool kEarly = true;

				[shader( "pixel" )] float4 MainPs( PS_INPUT i ) : SV_Target0
				{
					float4 color = g_tLive.Load( int3( i.vPositionSs.xy, 0 ) );
					if ( kEarly ) return color;
					return color + g_tDead.Load( int3( i.vPositionSs.xy, 0 ) );
				}
				#endif
				""" );

			var compiler = new SlangCompiler( bin, [Path.Combine( Core, "shaders" )] );
			var stage = compiler.CompilePass( PassModule.Read( path, [Path.Combine( Core, "shaders" )] ), StageKind.Pixel, new Dictionary<string, int>() ).Stage;
			Assert.IsTrue( stage.Bindings.Any( b => b.Variable == "g_tLive" ) );
			Assert.IsFalse( stage.Bindings.Any( b => b.Variable == "g_tDead" ), "the binding only dead code read is stripped" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// The converter turns pixel.hlsl-style .shaders into surfaces that compile: the template (Material::Init), bark (a test
	/// copy in Data: the game no longer has it)
	/// (Material.CommonInputs, a helper, a feature global, and its vertex sway as Displace with trunk_bending.hlsl's
	/// functions copied) and water_simple (engine-bound textures as module globals, a helper taking the input, and the
	/// refraction after shading as Composite).
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void ConverterTurnsPixelShadersIntoSurfaces()
	{
		Compiler();
		var game = Path.GetDirectoryName( Core );
		var folder = Path.Combine( Path.GetTempPath(), "borealis-surface-convert-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var bin = EngineFolders.NativeIn( game );
			var shaders = Path.Combine( Core, "shaders" );
			var compiler = new SlangCompiler( bin, [shaders] );
			// A .shader's includes are legacy names, found in the legacy include set as the editor's upgrade finds them
			string Include( string path ) => LegacyShaders.ReadInclude( path, [shaders] );
			foreach ( var (relative, name) in new[] { (Path.Combine( AppContext.BaseDirectory, "Data", "material.shader" ), "material"), (Path.Combine( AppContext.BaseDirectory, "Data", "bark.shader" ), "bark"), (Path.Combine( AppContext.BaseDirectory, "Data", "water_simple.shader" ), "water_simple") } )
			{
				var result = ShaderConverter.Convert( File.ReadAllText( Path.Combine( game, relative ) ), name, Include );
				Assert.IsNotNull( result.Source, name );
				var path = Path.Combine( folder, name + ".shader" );
				File.WriteAllText( path, result.Source );
				var compiled = compiler.CompileSurface( path );
				Assert.IsNotNull( compiled.Pass( ShaderPasses.Forward ), name );
				if ( name == "bark" )
				{
					StringAssert.Contains( result.Source, "public float3 Displace( VertexSurfaceInput v )" );
					Assert.IsFalse( result.Notes.Any( n => n.Contains( "vertex shader", StringComparison.Ordinal ) ), string.Join( "; ", result.Notes ) );
					Assert.IsTrue( compiled.Hooks.HasFlag( SurfaceHooks.Displace ) );
					Assert.IsNotNull( compiled.Material.Field( "SpecularOcclusion" ) );
					Assert.IsNotNull( compiled.Material.Field( "Color" ) );
				}

				if ( name == "water_simple" )
				{
					StringAssert.Contains( result.Source, "public float4 Composite( float4 shaded, SurfaceOutput " );
					Assert.IsTrue( compiled.Hooks.HasFlag( SurfaceHooks.Composite ) );

					// The refraction and reflection textures are bound by attribute, not material fields
					var forward = compiled.Pass( ShaderPasses.Forward ).Pixel;
					Assert.IsTrue( forward.Bindings.Any( b => b.Name == "RefractionTexture" ), "no RefractionTexture binding" );
					Assert.IsTrue( forward.Bindings.Any( b => b.Name == "ReflectionTexture" ), "no ReflectionTexture binding" );
					Assert.IsNull( compiled.Material.Field( "RefractionTexture" ) );
					Assert.IsNotNull( compiled.Material.Field( "BigWaveScale" ) );
				}
			}
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A game project's surface described for its typed class follows the files its reflection read, not only its own text:
	/// a header changing a field's type changes the description, and a description that failed comes back once the header
	/// is fixed.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void GameSurfaceDescriptionsFollowTheirIncludes()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-describe-test-" + Guid.NewGuid().ToString( "N" ) );
		var shaders = Path.Combine( folder, "shaders" );
		Directory.CreateDirectory( shaders );
		try
		{
			var header = Path.Combine( shaders, "describe_rock_types.slangh" );
			File.WriteAllText( header, "typealias DescribeGloss = float;\n" );
			File.WriteAllText( Path.Combine( shaders, "describe_rock.shader" ), "import sbox.surface.v1;\n#include \"describe_rock_types.slangh\"\n\npublic struct DescribeRock : ISurface\n{\n\t[Group( \"Color\" )] DescribeGloss Gloss;\n\n\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o )\n\t{\n\t\to.Albedo = float3( 1, 1, 1 );\n\t\to.Opacity = 1;\n\t\to.Roughness = 0.5;\n\t}\n}\n" );
			var game = Path.GetDirectoryName( Core );
			string Description() => OfflineShaders.DescribeGameSurfaces( game, folder ).Where( d => d.Path == "shaders/describe_rock.shader" ).Select( d => d.Description ).SingleOrDefault();

			var scalar = Description();
			Assert.IsNotNull( scalar, "the surface describes" );

			File.WriteAllText( header, "typealias DescribeGloss = float2;\n" );
			var vector = Description();
			Assert.IsNotNull( vector );
			Assert.AreNotEqual( scalar, vector, "the header's change changes the description" );

			File.WriteAllText( header, "// no type\n" );
			Assert.IsNull( Description(), "a header that breaks it leaves it out" );

			File.WriteAllText( header, "typealias DescribeGloss = float2;\n" );
			Assert.AreEqual( vector, Description(), "fixing the header brings it back" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A surface whose comments name the pass header, a raw entry point and an old <c>[Material]</c> struct is the surface it
	/// declares to every reader (<see cref="ShaderDeclaration"/>): it compiles as one, offline too, and is described for
	/// game code's typed class.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void CommentsDontChangeWhatASurfaceIs()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-noted-test-" + Guid.NewGuid().ToString( "N" ) );
		var shaders = Path.Combine( folder, "shaders" );
		Directory.CreateDirectory( shaders );
		try
		{
			var path = Path.Combine( shaders, "noted.shader" );
			File.WriteAllText( path, "// Not a pass module: those #include \"sbox/pass.slangh\" and declare modes.\n"
				+ "/* A raw module would declare [shader( \"pixel\" )] float4 MainPs() itself. The old version:\n[Material]\npublic struct OldNoted : ISurface\n{\n}\n*/\n"
				+ "import sbox.surface.v1;\n\npublic struct Noted : ISurface\n{\n\t[Group( \"Color\" )] float Glow;\n\n\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o )\n\t{\n\t\to.Albedo = float3( 1, 1, 1 );\n\t\to.Opacity = 1;\n\t\to.Roughness = 0.5;\n\t}\n}\n" );
			var game = Path.GetDirectoryName( Core );
			var bin = EngineFolders.NativeIn( game );

			var compiled = new SlangCompiler( bin, [shaders, Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache1" ), UseOffline = false }.CompileSurface( path );
			Assert.AreEqual( "Noted", compiled.Name );
			Assert.IsTrue( compiled.Passes.ContainsKey( ShaderPasses.Forward ) );

			var log = new List<string>();
			var offline = new SlangCompiler( bin, [shaders, Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache2" ), UseOffline = false };
			Assert.AreEqual( OfflineResult.Compiled, offline.CompileLegacyCacheAsync( path, log: log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );

			var description = OfflineShaders.DescribeGameSurfaces( game, folder ).Where( d => d.Path == "shaders/noted.shader" ).Select( d => d.Description ).SingleOrDefault();
			Assert.IsNotNull( description, "the editor describes it" );
			StringAssert.Contains( description, "type\tNoted\n" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	static string Plain( string name, string attributes = "", string fields = "" ) => "import sbox.surface.v1;\n\n" + (attributes.Length == 0 ? "" : $"[{attributes}]\n") + "public struct " + name + " : ISurface\n{\n\t[Group( \"Color\" )] float Glow;\n" + fields
		+ "\n\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o )\n\t{\n\t\to.Albedo = float3( 1, 1, 1 ) * Glow;\n\t\to.Opacity = 1;\n\t\to.Roughness = 0.5;\n\t}\n}\n";

	/// <summary>
	/// One shader that can't be read right doesn't stop the editor describing the others: a group label naming an
	/// attribute with a count no int holds, and the attribute itself, are a shader's own problem.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void OneBadShaderDoesntStopDiscovery()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-discovery-test-" + Guid.NewGuid().ToString( "N" ) );
		var shaders = Path.Combine( folder, "shaders" );
		Directory.CreateDirectory( shaders );
		try
		{
			File.WriteAllText( Path.Combine( shaders, "a_labelled.shader" ), Plain( "Labelled", fields: "\t[Group( \"ClipDistances(2147483648)\" )] float Label;\n" ) );
			File.WriteAllText( Path.Combine( shaders, "b_counted.shader" ), Plain( "Counted", "ClipDistances( 2147483648 )" ) );
			File.WriteAllText( Path.Combine( shaders, "c_fine.shader" ), Plain( "Fine" ) );
			var described = OfflineShaders.DescribeGameSurfaces( Path.GetDirectoryName( Core ), folder ).Select( d => d.Path ).ToList();
			CollectionAssert.Contains( described, "shaders/a_labelled.shader", "a label is only a label" );
			CollectionAssert.Contains( described, "shaders/c_fine.shader", "the shader after a bad one" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A surface's offline compile made before compiles were of the contract level the source states (its identity without
	/// it) isn't current: it compiles again. One with the level stays current.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void CompilesWithoutTheContractLevelAreStale()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-upgrade-test-" + Guid.NewGuid().ToString( "N" ) );
		var shaders = Path.Combine( folder, "shaders" );
		Directory.CreateDirectory( shaders );
		try
		{
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var compiler = new SlangCompiler( bin, [shaders, Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache" ), UseOffline = false };
			// What the earlier compiler wrote for a surface: its identity then (the compiler's and the tier's, nothing else)
			var before = $"{CompileCache.Identity( bin )}|surface;stages 2";
			OfflineResult Recompiled( string name, string text, string identity )
			{
				var path = Path.Combine( shaders, name + ".shader" );
				File.WriteAllText( path, text );
				SlangOutput.Write( SlangOutput.PathOf( path ), identity, text, true, [], [], null, [(name + ".shader", text)] );
				return compiler.CompileLegacyCacheAsync( path ).GetAwaiter().GetResult();
			}

			Assert.AreEqual( OfflineResult.Compiled, Recompiled( "unlevelled", Plain( "Unlevelled" ), before ) );
			Assert.AreEqual( OfflineResult.UpToDate, Recompiled( "levelled", Plain( "Levelled" ), before + "|surface1" ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A plain surface whose struct is named like the engine's vertex calls (<c>SurfaceStageVertexPaint</c>) has no vertex
	/// hook fresh, from the cache, or from its offline compile. (A lit surface's hook through an older cache:
	/// <see cref="OlderCacheEntriesPublishEveryHook"/>.)
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void HooksSurviveTheCacheAndOfflineCompiles()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-hooks-test-" + Guid.NewGuid().ToString( "N" ) );
		var shaders = Path.Combine( folder, "shaders" );
		Directory.CreateDirectory( shaders );
		try
		{
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var path = Path.Combine( shaders, "vertex_paint.shader" );
			File.WriteAllText( path, Plain( "SurfaceStageVertexPaint" ) );
			SlangCompiler New( string cache, bool offline ) => new( bin, [shaders, Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, cache ), UseOffline = offline };

			var fresh = New( "cache1", false ).CompileSurface( path );
			Assert.AreEqual( SurfaceHooks.None, fresh.Hooks );
			var cached = New( "cache1", false ).CompileSurface( path );
			Assert.IsTrue( cached.FromCache );
			Assert.AreEqual( SurfaceHooks.None, cached.Hooks, "from the cache" );

			Assert.AreEqual( OfflineResult.Compiled, New( "cache2", false ).CompileLegacyCacheAsync( path ).GetAwaiter().GetResult() );
			var offline = New( "cache3", true ).CompileSurface( path );
			Assert.IsTrue( offline.Offline );
			Assert.AreEqual( SurfaceHooks.None, offline.Hooks, "from the offline compile" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>An entry in a disk cache as an engine before hooks were kept wrote it: the same, without the hooks after its passes.</summary>
	static void WithoutHooks( string file )
	{
		var bytes = File.ReadAllBytes( file );
		using var r = new BinaryReader( new MemoryStream( bytes ) );
		r.ReadInt32();
		r.ReadInt32();
		var key = r.ReadString();
		var dependencies = new List<(string, string)>();
		for ( int i = r.ReadInt32(); i > 0; i-- ) dependencies.Add( (r.ReadString(), r.ReadString()) );
		var body = r.ReadBytes( r.ReadInt32() );
		using var unzip = new System.IO.Compression.ZLibStream( new MemoryStream( body ), System.IO.Compression.CompressionMode.Decompress );
		var payload = new MemoryStream();
		unzip.CopyTo( payload );
		var older = payload.ToArray()[..^8];
		File.WriteAllBytes( file, ShaderCacheFile.Write( key, dependencies, w => w.Write( older ) ) );
	}

	/// <summary>
	/// A lit surface whose compile sits in a disk cache from before compiles kept their hooks keeps every hook when an
	/// offline compile is made from that cache: the compiled file alone, loaded elsewhere, is still lit.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void OlderCacheEntriesPublishEveryHook()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-lit-hooks-test-" + Guid.NewGuid().ToString( "N" ) );
		var shaders = Path.Combine( folder, "shaders" );
		Directory.CreateDirectory( shaders );
		try
		{
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var path = Path.Combine( shaders, "rock_lit.shader" );
			File.Copy( Path.Combine( Surfaces, "rock_lit.shader" ), path );
			SlangCompiler New( string cache, bool offline ) => new( bin, [shaders, Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, cache ), UseOffline = offline };

			Assert.IsTrue( New( "older", false ).CompileSurface( path ).Hooks.HasFlag( SurfaceHooks.Light ) );
			var entries = Directory.GetFiles( Path.Combine( folder, "older" ), "rock_lit.*.bin" ).Where( f => !Path.GetFileName( f ).Contains( ".layout.", StringComparison.Ordinal ) ).ToList();
			Assert.AreEqual( 1, entries.Count );
			WithoutHooks( entries[0] );

			Assert.AreEqual( OfflineResult.Compiled, New( "older", false ).CompileLegacyCacheAsync( path ).GetAwaiter().GetResult() );
			var alone = New( "empty", true ).CompileSurface( path );
			Assert.IsTrue( alone.Offline );
			Assert.AreEqual( SurfaceHooks.Light, alone.Hooks, "from the compiled file alone" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// The material compiler and editor take a surface's texture fields by what it reflects, whatever type it declares them
	/// as: <c>Texture2D&lt;float4&gt; Color;</c> and <c>TextureCube Color;</c> make and show <c>g_tColor</c> as bare
	/// <c>Texture2D Color;</c> does, and game code's description has the field.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void TexturesOfEveryDeclaredTypeReachTheMaterial()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-texture-types-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		var slang = SurfaceDeclarations.SlangDirectory;
		try
		{
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			SurfaceDeclarations.SlangDirectory = bin;
			foreach ( var (name, field) in new[] { ("typed_texture", "Texture2D<float4> Color;"), ("cube_texture", "TextureCube Color;") } )
			{
				var path = Path.Combine( folder, name + ".shader" );
				File.WriteAllText( path, Plain( name == "typed_texture" ? "TypedTexture" : "CubeTexture", fields: "\t[Group( \"Color\" )] " + field + "\n" ) );
				var module = PassModule.Read( path, [folder, Path.Combine( Core, "shaders" )] );
				var inputs = MaterialInputs.Read( module, new Dictionary<string, int>() );
				CollectionAssert.Contains( inputs.Textures.Select( t => t.Name ).ToList(), "g_tColor", $"{field}: the material compiler makes it" );
				CollectionAssert.Contains( inputs.ShownTextures.Select( t => t.Name ).ToList(), "g_tColor", $"{field}: the editor shows it" );
				StringAssert.Contains( MaterialEditorDescription.Describe( module, new Dictionary<string, int>() ), "variable	TextureColor	", $"{field}: the editor shows its input" );

				var shader = new SlangCompiler( bin, [folder, Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache" ), UseOffline = false }.ReflectAsync( path ).GetAwaiter().GetResult();
				StringAssert.Contains( MaterialClassWriter.Describe( shader, "shaders/" + name + ".shader" ), "field\tColor\tColor\ttexture\t", $"{field}: game code's class has it" );
			}
		}
		finally
		{
			SurfaceDeclarations.SlangDirectory = slang;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>A field after a label with a brace in it compiles as the field it is: the texture stays a texture through reflection.</summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void FieldsAfterABracedLabelSurviveReflection()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-braced-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var path = Path.Combine( folder, "braced.shader" );
			File.WriteAllText( path, Plain( "Braced", fields: "\t[Group( \"Layer {\" )] float A;\n\t[Group( \"Color\" )] Texture2D Color;\n\tfloat B;\n" ) );
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var layout = new SlangCompiler( bin, [folder, Path.Combine( Core, "shaders" )] ) { UseOffline = false }.ReflectAsync( path ).GetAwaiter().GetResult().Material;
			Assert.AreEqual( MaterialFieldKind.Texture2D, layout.Fields.Single( f => f.Name == "Color" ).Kind );
			Assert.IsTrue( layout.Fields.Any( f => f.Name == "B" ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Through Slang, a field's initializer is its default in the layout: a vector's as the compiler evaluates it (Slang
	/// reflects no vector's), a splat over every component (Slang takes a scalar for a vector), a bool. A scalar's that
	/// neither the compiler nor Slang's reflection evaluates (it folds no expression) is an error naming the field.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void InitializersReachTheLayout()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-initializers-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var compiler = new SlangCompiler( bin, [folder, Path.Combine( Core, "shaders" )] ) { UseOffline = false };
			var path = Path.Combine( folder, "initialized.shader" );
			File.WriteAllText( path, Plain( "Initialized", fields: "\t[Group( \"Color\" ), Color] float3 Tint = float3( 1, 0.5, 0.25 );\n\tfloat3 Splat = 1;\n\tfloat2 Scale = float2( 2, 3 );\n"
				+ "\tbool UseX = true;\n\tbool UseY = false;\n\tint Mode = 2;\n\tfloat Roughness = 0.75;\n\tfloat None;\n" ) );
			var layout = compiler.ReflectAsync( path ).GetAwaiter().GetResult().Material;
			float[] Default( string name ) => layout.Fields.Single( f => f.Name == name ).Default;
			CollectionAssert.AreEqual( new[] { 1f, 0.5f, 0.25f }, Default( "Tint" ) );
			CollectionAssert.AreEqual( new[] { 1f, 1, 1 }, Default( "Splat" ), "Slang takes a scalar for a vector, every component" );
			CollectionAssert.AreEqual( new[] { 2f, 3 }, Default( "Scale" ) );
			CollectionAssert.AreEqual( new[] { 1f }, Default( "UseX" ) );
			CollectionAssert.AreEqual( new[] { 0f }, Default( "UseY" ) );
			CollectionAssert.AreEqual( new[] { 2f }, Default( "Mode" ) );
			CollectionAssert.AreEqual( new[] { 0.75f }, Default( "Roughness" ) );
			Assert.IsNull( Default( "None" ) );

			var unknown = Path.Combine( folder, "unknown_default.shader" );
			File.WriteAllText( unknown, Plain( "UnknownDefault", fields: "\tfloat Half = 1.0 / 2.0;\n" ) );
			var error = Assert.ThrowsException<ShaderCompileException>( () => compiler.ReflectAsync( unknown ).GetAwaiter().GetResult() );
			StringAssert.Contains( error.Message, "UnknownDefault.Half: its initializer (1.0 / 2.0) isn't a constant the compiler evaluates: write a number, true or false" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A vertex-stage surface with neither comments nor strings, calling a function named <c>ClipDistances( 1 )</c>, which
	/// the earlier compiler took for the attribute: a compile made then (with a clip distance) isn't served for it now;
	/// it compiles again with none.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void ClipDistanceCallsFromBeforeCompileAgain()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-clip-call-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			static string Surface( string attributes ) => "import sbox.surface.v1;\n\npublic struct ClipCallVertex\n{\n\tfloat3 Position : POSITION;\n\tfloat3 Normal : NORMAL;\n\tfloat2 Uv : TEXCOORD0;\n}\n\npublic struct ClipCallVaryings\n{\n\tfloat2 Uv;\n}\n\n"
				+ (attributes.Length == 0 ? "" : $"[{attributes}]\n") + "public struct ClipCall : ISurface\n{\n\ttypealias VertexInput = ClipCallVertex;\n\ttypealias Varyings = ClipCallVaryings;\n\n\tfloat Height;\n\n\tstatic float ClipDistances( float n ) { return n; }\n\n"
				+ "\tpublic SurfaceVertex BuildVertex( VertexInput v, VertexStageInput s, out Varyings varyings )\n\t{\n\t\tSurfaceVertex o = {};\n\t\to.Position = mul( s.ObjectToWorld, float4( v.Position, 1 ) );\n\t\to.Normal = normalize( mul( (float3x3)s.ObjectToWorld, v.Normal ) );\n\t\to.TangentU = float3( 1, 0, 0 );\n\t\to.TangentV = float3( 0, 1, 0 );\n\t\to.Uv = v.Uv;\n\t\to.ClipDistance.x = ClipDistances( 1 ) - Height;\n\t\tvaryings.Uv = v.Uv;\n\t\treturn o;\n\t}\n\n"
				+ "\tpublic void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )\n\t{\n\t\to.Albedo = float3( 1, 1, 1 );\n\t\to.Opacity = 1;\n\t\to.Roughness = 0.5;\n\t}\n}\n";

			// What the earlier compiler made of it: as with [ClipDistances( 1 )], under the key it had then (no salt)
			var path = Path.Combine( folder, "clip_call.shader" );
			var withAttribute = Path.Combine( folder, "clip_attribute.shader" );
			File.WriteAllText( withAttribute, Surface( "ClipDistances( 1 )" ) );
			var then = new SlangCompiler( bin, [folder, Path.Combine( Core, "shaders" )] ) { UseOffline = false }.CompileSurface( withAttribute );
			StringAssert.Contains( then.Generated, "SURFACE_CLIP_DISTANCES 1" );

			var text = Surface( "" );
			Assert.IsFalse( text.Contains( '"' ) || text.Contains( "//", StringComparison.Ordinal ) );
			File.WriteAllText( path, text );
			var format = (int)typeof( CompileCache ).GetField( "Format", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static ).GetRawConstantValue();
			var before = CompileCache.Hash( $"{format}|{CompileCache.Identity( bin )}|{ShaderTier.Surface}|clip_call.shader|{false}|{text}" );
			var entry = ShaderCacheFile.WithoutKey( ShaderCacheFile.Write( before, [], w => ShaderBinary.WriteShader( w, then ) ) );
			SlangOutput.Write( SlangOutput.PathOf( path ), "earlier", text, true, [], [new KeyValuePair<string, byte[]>( before, entry )], null, [("clip_call.shader", text)] );

			var now = new SlangCompiler( bin, [folder, Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache" ) }.CompileSurface( path );
			Assert.IsFalse( now.Offline, "the earlier compile isn't served" );
			Assert.IsFalse( now.Generated.Contains( "SURFACE_CLIP_DISTANCES", StringComparison.Ordinal ), "compiled again: a call isn't the attribute" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Material inputs of a surface's own in an <c>#else</c> of <c>#ifndef MATERIAL_INPUTS</c> are what the editor reads,
	/// with nothing generated beside them; a <c>#if !MATERIAL_INPUTS</c> block alone leaves the generated inputs.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void OwnMaterialInputsFollowTheirBranches()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-own-inputs-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		var slang = SurfaceDeclarations.SlangDirectory;
		try
		{
			SurfaceDeclarations.SlangDirectory = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			const string brightness = "\t[Group( \"Color\" ), Range( 0, 4 )] float Brightness = 2;\n";
			string Editor( string name, string tail )
			{
				var path = Path.Combine( folder, name + ".shader" );
				File.WriteAllText( path, Plain( name == "own_else" ? "OwnElse" : "NotInputs", fields: brightness ) + tail );
				return MaterialEditorDescription.Describe( PassModule.Read( path, [folder, Path.Combine( Core, "shaders" )] ), new Dictionary<string, int>() );
			}

			var own = Editor( "own_else", "#ifndef MATERIAL_INPUTS\nstatic const float Unused = 0;\n#else\nfloat OwnKnob < Default( 1.0 ); Range( 0.0, 2.0 ); UiGroup( \"Own\" ); >;\n#endif\n" );
			StringAssert.Contains( own, "OwnKnob" );
			Assert.IsFalse( own.Contains( "Brightness", StringComparison.Ordinal ), "nothing generated beside its own" );

			var generated = Editor( "not_inputs", "#if !MATERIAL_INPUTS\nstatic const float Unused = 0;\n#endif\n" );
			StringAssert.Contains( generated, "Brightness" );
		}
		finally
		{
			SurfaceDeclarations.SlangDirectory = slang;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A surface that only mentions <c>MATERIAL_INPUTS</c> in a comment still gets its generated material inputs: its
	/// fields show in the material editor. Only a block of its own (<c>#if MATERIAL_INPUTS</c>) replaces them.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void ACommentDoesntReplaceTheMaterialInputs()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-inputs-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		var slang = SurfaceDeclarations.SlangDirectory;
		try
		{
			SurfaceDeclarations.SlangDirectory = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var path = Path.Combine( folder, "commented_inputs.shader" );
			File.WriteAllText( path, "// MATERIAL_INPUTS are generated from the fields below\n" + Plain( "CommentedInputs", fields: "\t[Group( \"Color\" ), Range( 0, 4 )] float Brightness = 2;\n" ) );
			var module = PassModule.Read( path, [folder, Path.Combine( Core, "shaders" )] );
			StringAssert.Contains( module.Text, "#if " + SurfaceDeclarations.BlockDefine );
			var editor = MaterialEditorDescription.Describe( module, new Dictionary<string, int>() );
			StringAssert.Contains( editor, "Brightness" );
		}
		finally
		{
			SurfaceDeclarations.SlangDirectory = slang;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A package shader that shares a core shader's name is its own: core surfaces are matched by their whole path
	/// (<c>shaders/water.shader</c>), so <c>shaders/mygame/water.shader</c> draws as the package's surface, with default
	/// conversion on or off, and isn't a core surface. A mounted package's surface named as a core one compiles as itself,
	/// kept by its path.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void PackageShadersSharingACoreNameStayTheirOwn()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-package-names-test-" + Guid.NewGuid().ToString( "N" ) );
		var shaders = Path.Combine( folder, "shaders" );
		Directory.CreateDirectory( Path.Combine( shaders, "mygame" ) );
		Directory.CreateDirectory( Path.Combine( shaders, "sub" ) );
		try
		{
			var rock = File.ReadAllText( Path.Combine( Surfaces, "rock.shader" ) );
			string Surface( string name, string type ) { var path = Path.Combine( shaders, name ); File.WriteAllText( path, rock.Replace( "public struct Rock", $"public struct {type}", StringComparison.Ordinal ) ); return Path.GetFullPath( path ); }
			var water = Surface( Path.Combine( "mygame", "water.shader" ), "PackageWater" );
			var glass = Surface( "glass.shader", "PackageGlass" );
			var nested = Surface( Path.Combine( "sub", "package_nested.shader" ), "PackageNested" );

			using var backend = new BackendDevice( Device );
			backend.Surfaces.UseOffline = false;
			var errors = new List<string>();
			backend.Surfaces.Error = errors.Add;
			backend.Surfaces.CacheFolder = Path.Combine( folder, "cache" );
			backend.Content.Add( folder );

			foreach ( var shader in new[] { "shaders/water.shader", "water", "shaders/complex.shader", "complex.vfx", "shaders/skin.shader_c" } )
				Assert.IsTrue( SurfaceShaders.IsCoreSurface( shader ), shader );
			foreach ( var shader in new[] { "shaders/mygame/water.shader", "shaders/mygame/skin.shader", "shaders/mygame/complex.shader", "materials/glass.shader" } )
				Assert.IsFalse( SurfaceShaders.IsCoreSurface( shader ), shader );

			foreach ( var convert in new[] { true, false } )
			{
				backend.Surfaces.ConvertShaders = convert;
				Assert.AreEqual( water, backend.Surfaces.ConversionFor( "shaders/mygame/water.shader" ), $"the package's own surface, converting {convert}" );
				Assert.AreEqual( water, backend.Surfaces.ConversionFor( "shaders/mygame/water.shader_c" ) );
			}

			backend.Surfaces.ConvertShaders = true;
			var core = backend.Surfaces.ConversionFor( "shaders/water.shader" );
			Assert.IsNotNull( core );
			Assert.AreNotEqual( water, core, "the core water is still the core's" );

			// Converted by path: another folder's shader of that name isn't
			backend.Surfaces.Convert( "shaders/glass.shader", nested );
			Assert.AreEqual( nested, backend.Surfaces.ConversionFor( "shaders/glass.shader" ) );
			Assert.AreNotEqual( nested, backend.Surfaces.ConversionFor( "shaders/mygame/glass.shader" ) );

			// Mounted: the core shaders are searched first, as a lab with -surface-convert has them
			backend.Surfaces.AddFolder( Path.Combine( Core, "shaders" ) );
			var mount = backend.Surfaces.Mount( shaders, "test.package" );
			Assert.IsTrue( mount.Wait( TimeSpan.FromMinutes( 5 ) ) );
			var made = ((System.Threading.Tasks.Task<SurfaceProgram[]>)mount).Result;
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
			CollectionAssert.AreEquivalent( new[] { "PackageGlass" }, made.Select( p => p?.Compiled.Name ).ToArray(), "the package's glass compiled as itself, not the core's" );
			Assert.AreSame( made.Single( p => p.Compiled.Name == "PackageGlass" ).Compiled, backend.Surfaces.Compile( glass ), "kept by path, where its materials find it" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A package's surface shipped only compiled (its Slang <c>.shader_c</c>, no <c>.shader</c>) is the one its materials
	/// select: <see cref="SurfaceShaders.ConversionFor"/> names it by the key its mount compiles it under, and that's the
	/// program the mount made, the same surface as its loose source's. Before, a material found it only by a loose source.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void APackagesCompiledOnlySurfaceIsItsMaterialsSurface()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-compiled-only-test-" + Guid.NewGuid().ToString( "N" ) );
		var loose = Path.Combine( folder, "loose" );
		var package = Path.Combine( folder, "package" );
		Directory.CreateDirectory( Path.Combine( loose, "shaders", "mygame" ) );
		Directory.CreateDirectory( Path.Combine( package, "shaders", "mygame" ) );
		try
		{
			const string name = "shaders/mygame/compiled_only.shader";
			var source = Path.GetFullPath( Path.Combine( loose, name ) );
			File.WriteAllText( source, Plain( "CompiledOnly" ) + """

				#if MATERIAL_INPUTS
				Feature( F_RUNTIME_ATTRIBUTE, 0..1, "Runtime attribute" );
				#if F_RUNTIME_ATTRIBUTE
				BoolAttribute
				(
					RuntimeAttribute,
					true
				);
				#else
				BoolAttribute ( RuntimeAttribute, false );
				#endif
				#endif
				""" );
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var log = new List<string>();
			var offline = new SlangCompiler( bin, [Path.Combine( loose, "shaders" ), Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache0" ), UseOffline = false };
			Assert.AreEqual( OfflineResult.Compiled, OfflineShaders.CompileArchive( offline, source, null, Path.Combine( Core, "shaders" ), log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );
			var shipped = Path.GetFullPath( Path.Combine( package, name ) );
			File.Copy( SlangOutput.PathOf( source ), SlangOutput.PathOf( shipped ) );

			// Its loose source: the surface its materials draw with
			CompiledShader fromSource;
			using ( var backend = new BackendDevice( Device ) )
			{
				backend.Surfaces.UseOffline = false;
				backend.Surfaces.CacheFolder = Path.Combine( folder, "cache1" );
				backend.Content.Add( loose );
				Assert.AreEqual( source, backend.Surfaces.ConversionFor( name ) );
				fromSource = backend.Surfaces.Compile( source );
				Assert.AreEqual( "CompiledOnly", fromSource?.Name );
			}

			File.Delete( source );
			// Only its compile, mounted: found by the key the mount compiled it under, as that program
			using ( var backend = new BackendDevice( Device ) )
			{
				var errors = new List<string>();
				backend.Surfaces.Error = errors.Add;
				backend.Surfaces.CacheFolder = Path.Combine( folder, "cache2" );
				backend.Content.Add( package );
				var mount = backend.Surfaces.Mount( Path.GetDirectoryName( shipped ), "test.package" );
				Assert.IsTrue( mount.Wait( TimeSpan.FromMinutes( 5 ) ) );
				var made = ((System.Threading.Tasks.Task<SurfaceProgram[]>)mount).Result.Single();
				Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );

				Assert.AreEqual( shipped, backend.Surfaces.ConversionFor( name ), "the material selects the mounted surface" );
				Assert.AreEqual( shipped, backend.Surfaces.ConversionFor( name + "_c" ) );
				var compiled = backend.Surfaces.Compile( backend.Surfaces.ConversionFor( name ) );
				Assert.AreSame( made.Compiled, compiled, "the program the mount made" );
				Assert.AreEqual( fromSource.Name, compiled.Name );
				Assert.AreEqual( fromSource.Material.Size, compiled.Material.Size, "the loose source's material layout" );
				CollectionAssert.AreEquivalent( fromSource.Passes.Keys.ToArray(), compiled.Passes.Keys.ToArray(), "and passes" );
				foreach ( var (passName, expected) in fromSource.Passes )
				{
					var actual = compiled.Pass( passName );
					if ( expected.Vertex is not null ) CollectionAssert.AreEqual( expected.Vertex.Spirv, actual.Vertex.Spirv, passName + " vertex" );
					if ( expected.Pixel is not null ) CollectionAssert.AreEqual( expected.Pixel.Spirv, actual.Pixel.Spirv, passName + " pixel" );
				}
				Assert.IsTrue( compiled.Offline );
				Assert.IsNotNull( compiled.Metadata );
				Assert.IsFalse( compiled.Metadata.ResolveAttributes( new Dictionary<string, int> { ["F_RUNTIME_ATTRIBUTE"] = 0 } )["RuntimeAttribute"] );
				Assert.IsTrue( compiled.Metadata.ResolveAttributes( new Dictionary<string, int> { ["F_RUNTIME_ATTRIBUTE"] = 1 } )["RuntimeAttribute"] );
				Assert.IsNull( compiled.Generated, "Generated source is not runtime shader data." );
				Assert.IsFalse( Directory.Exists( Path.Combine( folder, "cache2" ) ), "Loading the cooked surface must not create a compiler cache." );
			}
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A program a hotload dropped goes, its modules with it, once its file has had no compile running for a few frames:
	/// reloading a surface 50 times leaves as many shader modules alive as one load did.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void HotloadedProgramsLetTheirModulesGo()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-surface-reload-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var module = Path.GetFullPath( Path.Combine( folder, "reload_rock.shader" ) );
			File.WriteAllText( module, File.ReadAllText( Path.Combine( Surfaces, "rock.shader" ) ).Replace( "public struct Rock", "public struct ReloadRock", StringComparison.Ordinal ) );
			using var backend = new BackendDevice( Device );
			backend.Surfaces.UseOffline = false;
			backend.Surfaces.CacheFolder = Path.Combine( folder, "cache" );
			backend.Surfaces.AddFolder( folder );

			void Frames()
			{
				for ( int f = 0; f <= SurfaceShaders.RetireFrames; f++ ) backend.Surfaces.BeginFrame();
				backend.Surfaces.WaitForReleased();
			}

			// Module destroys finish on the device's workers
			int Settled( int most )
			{
				var clock = System.Diagnostics.Stopwatch.StartNew();
				while ( Device.Shaders.Count > most && clock.Elapsed.TotalSeconds < 10 ) System.Threading.Thread.Sleep( 20 );
				return Device.Shaders.Count;
			}

			var first = backend.Surfaces.Compile( "reload_rock.shader" );
			Assert.IsNotNull( first );
			Frames();
			var loaded = Device.Shaders.Count;

			for ( int i = 0; i < 50; i++ )
			{
				// The program goes as if its file changed (from the cache: a new program, new modules, the same source)
				backend.Surfaces.Changed( module );
				Assert.IsNotNull( backend.Surfaces.Compile( "reload_rock.shader" ) );
				Frames();
			}

			Assert.IsTrue( backend.Surfaces.Hotloads >= 50, $"{backend.Surfaces.Hotloads} hotloads" );
			Assert.AreEqual( 0, backend.Surfaces.Retired, "every dropped program went" );
			Assert.IsTrue( Settled( loaded ) <= loaded, $"{Device.Shaders.Count} shader modules after 50 reloads, {loaded} after one load" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>Hotload: changing a surface's module drops its program, and the next compile is a fresh one.</summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void ChangedSurfacesHotload()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-surface-hotload-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var module = Path.Combine( folder, "hot_rock.shader" );
			File.WriteAllText( module, File.ReadAllText( Path.Combine( Surfaces, "rock.shader" ) ).Replace( "public struct Rock", "public struct HotRock", StringComparison.Ordinal ) );
			using var backend = new BackendDevice( Device );
			backend.Surfaces.UseOffline = false;
			backend.Surfaces.CacheFolder = Path.Combine( folder, "cache" );
			backend.Surfaces.AddFolder( folder );

			var before = backend.Surfaces.Compile( "hot_rock.shader" );
			Assert.IsNotNull( before );
			Assert.AreSame( before, backend.Surfaces.Compile( "hot_rock.shader" ) );

			File.AppendAllText( module, "\n// changed\n" );
			var clock = System.Diagnostics.Stopwatch.StartNew();
			while ( backend.Surfaces.Hotloads == 0 && clock.Elapsed.TotalSeconds < 10 ) System.Threading.Thread.Sleep( 50 );
			Assert.IsTrue( backend.Surfaces.Hotloads >= 1, "the change wasn't seen" );

			var after = backend.Surfaces.Compile( "hot_rock.shader" );
			Assert.AreNotSame( before, after );
			Assert.IsFalse( after.FromCache );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Surfaces compiled in the background: a material's first draw finds no program and starts its compile instead of
	/// waiting for it (its draws go to the .shader it stands in for meanwhile); its layout comes alone at once; once the
	/// compile is done the program is there, and the device says so (<see cref="GpuDevice.ProgramsVersion"/>).
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void SurfacesCompileInTheBackground()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-surface-background-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			using var backend = new BackendDevice( Device );
			backend.Surfaces.CacheFolder = Path.Combine( folder, "cache" );
			backend.Surfaces.AddFolder( Surfaces );
			backend.Surfaces.UseOffline = false;
			backend.Surfaces.CompileInBackground = true;

			var layout = backend.Surfaces.Layout( "rock_lit.shader" );
			Assert.IsNotNull( layout );
			Assert.AreEqual( 0, layout.Passes.Count, "the layout comes alone" );

			using var material = new Rock();
			var version = backend.ProgramsVersion;
			var clock = System.Diagnostics.Stopwatch.StartNew();
			Assert.IsNull( backend.Surfaces.For( material ), "a draw doesn't wait for the compile" );
			Assert.IsTrue( clock.Elapsed.TotalSeconds < 1, $"the first draw took {clock.Elapsed.TotalSeconds:F1} s" );
			Assert.IsTrue( backend.Surfaces.Compiling >= 1 );

			Assert.IsTrue( backend.Surfaces.WaitForCompiles( TimeSpan.FromMinutes( 2 ) ), "the compiles didn't finish" );
			Assert.AreEqual( 0, backend.Surfaces.Compiling );
			Assert.IsTrue( backend.ProgramsVersion > version );
			var program = backend.Surfaces.For( material );
			Assert.IsNotNull( program );
			Assert.IsNotNull( program.Pass( ShaderPasses.Forward ) );
			Assert.AreSame( program, backend.Surfaces.For( material ) );
			Assert.AreEqual( layout.Material.Size, backend.Surfaces.Layout( "rock_lit.shader" ).Material.Size, "the program's layout is the one reflected alone" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>A material class generated for another layout of rock than the one compiled.</summary>
	sealed class StaleRock() : SurfaceMaterial( "rock_lit.shader", 16, 0x5EA1u );

	/// <summary>
	/// A material class generated for another layout of its surface draws nothing and is told once, also when many threads
	/// draw it at once (recording workers): the first to find it reports it.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void ALayoutMismatchIsToldOnceUnderConcurrentDraws()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-surface-mismatch-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			using var backend = new BackendDevice( Device );
			backend.Surfaces.CacheFolder = Path.Combine( folder, "cache" );
			backend.Surfaces.AddFolder( Surfaces );
			backend.Surfaces.UseOffline = false;
			backend.Surfaces.CompileInBackground = false;
			var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
			backend.Surfaces.Error = message =>
			{
				if ( message.Contains( "was generated for another layout", StringComparison.Ordinal ) ) errors.Enqueue( message );
			};
			using var rock = new Rock();
			Assert.IsNotNull( backend.Surfaces.For( rock ), "rock compiles" );
			Assert.AreNotEqual( rock.LayoutHash, 0x5EA1u );

			for ( int round = 0; round < 20; round++ )
			{
				using var stale = new StaleRock();
				using var start = new System.Threading.Barrier( 8 );
				var drawn = 0;
				var threads = Enumerable.Range( 0, 8 ).Select( _ => new System.Threading.Thread( () =>
				{
					start.SignalAndWait();
					for ( int i = 0; i < 50; i++ )
					{
						if ( backend.Surfaces.For( stale ) is not null ) System.Threading.Interlocked.Increment( ref drawn );
					}
				} ) ).ToList();
				threads.ForEach( t => t.Start() );
				threads.ForEach( t => t.Join() );
				Assert.AreEqual( 0, drawn, "it draws nothing" );
				Assert.IsTrue( errors.Count <= 1, $"told {errors.Count} times: {string.Join( "; ", errors )}" );
			}

			Assert.AreEqual( 1, errors.Count, $"told once for its class: {string.Join( "; ", errors )}" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// An engine draw of a surface that's redrawn every frame (a custom object's, <see cref="RedrawnEveryFrame"/>: a terrain's
	/// grass) doesn't make its pipeline where it's asked for: the device's workers make it and its draws are skipped meanwhile.
	/// A one-off draw's is made at once.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void RedrawnEngineDrawsOfASurfaceMakeTheirPipelineOnWorkers()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-surface-redrawn-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			using var backend = new BackendDevice( Device );
			backend.Surfaces.CacheFolder = Path.Combine( folder, "cache" );
			backend.Surfaces.AddFolder( Surfaces );
			backend.Surfaces.UseOffline = false;
			backend.Surfaces.CompileInBackground = false;
			using var material = new Rock();
			var program = backend.Surfaces.For( material );
			Assert.IsNotNull( program );
			var pass = program.Pass( ShaderPasses.Forward );
			var layout = new VertexLayout( 12, [new VertexLayout.Field( VertexSemantic.Position, 0, VertexFormat.Float3, 0 )] );
			Device.PipelinesOnBuilders = true;

			static int Deferred( Device device ) => device.DeferredPipelines.Made + device.DeferredPipelines.Pending;
			var before = Deferred( Device );
			var redrawn = program.ImmediatePipeline( pass, layout, Format.RGBA16Float, Format.D32Float, 1, null, null, material.RenderState, PrimitiveTopology.TriangleList, false, false, ToolsPass.None, OverlayStencil.None, redrawn: true );
			Assert.AreEqual( before + 1, Deferred( Device ), "the redrawn draw's pipeline went to the workers" );

			var once = program.ImmediatePipeline( pass, layout, Format.RGBA16Float, Format.D32Float, 1, null, null, material.RenderState, PrimitiveTopology.TriangleList, false, false, ToolsPass.None, OverlayStencil.None );
			Assert.IsTrue( Device.IsReady( once ), "a one-off draw's pipeline is made at once" );
			Assert.AreEqual( before + 1, Deferred( Device ) );

			Assert.IsTrue( Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
			Assert.IsTrue( Device.IsReady( redrawn ), "the workers made it" );
			Assert.IsTrue( Device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 60 ) ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A pass module keeps what it read from its preprocessed lines (<see cref="PassModule.DerivedCacheFolder"/>): the next
	/// run's module reads the same entry and render states without preprocessing, and one whose include was edited
	/// preprocesses again. Before, every run preprocessed each module once per combo values.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void PassModuleKeepsItsReadsBetweenRuns()
	{
		var folder = Path.Combine( Path.GetTempPath(), "borealis-pass-derived-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		var interval = PassModule.IncludeCheckMs;
		PassModule.IncludeCheckMs = 0;
		try
		{
			var include = Path.Combine( folder, "states.slangh" );
			File.WriteAllText( include, "RenderState( DepthBias, 4 );\n" );
			var path = Path.Combine( folder, "kept.shader" );
			var text = "#include \"states.slangh\"\n[shader( \"pixel\" )] float4 MainPs() : SV_Target0 { return 1; }\n";
			var cache = Path.Combine( folder, "derived" );
			PassModule Run()
			{
				var module = PassModule.FromText( path, text, [folder] );
				module.DerivedCacheFolder = cache;
				return module;
			}

			var values = new Dictionary<string, int>();
			var first = Run();
			CollectionAssert.AreEqual( new[] { ("DepthBias", "4") }, first.RenderStates( values ).ToArray() );
			Assert.IsTrue( first.Has( StageKind.Pixel, values ) );
			first.SaveDerived();

			var before = PassModule.Preprocesses;
			var second = Run();
			CollectionAssert.AreEqual( new[] { ("DepthBias", "4") }, second.RenderStates( values ).ToArray(), "the kept render states" );
			Assert.IsTrue( second.Has( StageKind.Pixel, values ), "the kept entry" );
			Assert.AreEqual( before, PassModule.Preprocesses, "read, not preprocessed" );

			// Edited within the file system's clock tick: the same time, a different length
			var written = File.GetLastWriteTimeUtc( include );
			File.WriteAllText( include, "RenderState( DepthBias, 16 );\n// longer\n" );
			File.SetLastWriteTimeUtc( include, written );
			CollectionAssert.AreEqual( new[] { ("DepthBias", "16") }, Run().RenderStates( values ).ToArray(), "an edited include preprocesses again" );
		}
		finally
		{
			PassModule.IncludeCheckMs = interval;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A pass module keeps what it preprocessed per combo values only while the includes it read are unchanged: an edited
	/// include's render states are read again (hotload), once its check interval has passed (none here).
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void PassModuleRereadsAnEditedInclude()
	{
		var folder = Path.Combine( Path.GetTempPath(), "borealis-pass-include-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		var interval = PassModule.IncludeCheckMs;
		PassModule.IncludeCheckMs = 0;
		try
		{
			var include = Path.Combine( folder, "states.slangh" );
			File.WriteAllText( include, "RenderState( DepthBias, 4 );\n" );
			var path = Path.Combine( folder, "edited.shader" );
			var module = PassModule.FromText( path, "#include \"states.slangh\"\n[shader( \"pixel\" )] float4 MainPs() : SV_Target0 { return 1; }\n", [folder] );
			var values = new Dictionary<string, int>();
			CollectionAssert.AreEqual( new[] { ("DepthBias", "4") }, module.RenderStates( values ).ToArray() );
			CollectionAssert.AreEqual( new[] { ("DepthBias", "4") }, module.RenderStates( values ).ToArray(), "kept" );

			// Edited within the file system's clock tick (a write takes the clock's last tick as its time): the same time, a
			// different length
			var written = File.GetLastWriteTimeUtc( include );
			File.WriteAllText( include, "RenderState( DepthBias, 16 );\n// longer\n" );
			File.SetLastWriteTimeUtc( include, written );
			CollectionAssert.AreEqual( new[] { ("DepthBias", "16") }, module.RenderStates( values ).ToArray(), "the edited include is read again" );
		}
		finally
		{
			PassModule.IncludeCheckMs = interval;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A cache check trusts a file's last look for <see cref="PassModule.IncludeCheckMs"/>: a variant's stages each check every
	/// include their compile read, and a map's first frame spent ~100 ms asking the file system. A watcher's change
	/// (<see cref="SlangCompiler.SourceChanged"/>) looks again at once.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void FileHashLooksAtAFileOncePerInterval()
	{
		var folder = Path.Combine( Path.GetTempPath(), "borealis-file-hash-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		var interval = PassModule.IncludeCheckMs;
		PassModule.IncludeCheckMs = 60_000;
		try
		{
			var include = Path.Combine( folder, "looked.slangh" );
			File.WriteAllText( include, "// one\n" );
			var first = PassCache.FileHash( include );
			var looks = PassCache.Looks;
			for ( int i = 0; i < 100; i++ ) Assert.AreEqual( first, PassCache.FileHash( include ) );
			Assert.AreEqual( looks, PassCache.Looks, "asked again within the interval" );

			File.WriteAllText( include, "// two, longer\n" );
			SlangCompiler.SourceChanged();
			Assert.AreNotEqual( first, PassCache.FileHash( include ), "a watched change is read at once" );
		}
		finally
		{
			PassModule.IncludeCheckMs = interval;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A compile keeps each file it loaded as Slang compiles it, its annotations with it: another module including the same
	/// file finds the include's sampler state without reading it again, and an edit the watcher reports
	/// (<see cref="SlangCompiler.SourceChanged"/>) is read and rewritten again (hotload).
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	[DoNotParallelize]
	public void LoadedIncludesKeepTheirAnnotationsUntilEdited()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-loaded-include-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var include = Path.Combine( folder, "probe.slangh" );
			File.WriteAllText( include, "SamplerState g_sProbe < Filter( POINT ); AddressU( CLAMP ); >;\n" );
			var raw = File.ReadAllText( Path.Combine( Surfaces, "rock_raw.shader" ) )
				.Replace( "#include \"sbox/engine.slangh\"", "#include \"sbox/engine.slangh\"\n#include \"probe.slangh\"", StringComparison.Ordinal )
				.Replace( "rock.Color.Sample( g_sAniso, uv )", "rock.Color.Sample( g_sProbe, uv )", StringComparison.Ordinal );
			var first = Path.Combine( folder, "first_raw.shader" );
			var second = Path.Combine( folder, "second_raw.shader" );
			File.WriteAllText( first, raw.Replace( "struct RockRaw", "struct FirstRaw", StringComparison.Ordinal ).Replace( "<RockRaw>", "<FirstRaw>", StringComparison.Ordinal ).Replace( "RockRaw rock", "FirstRaw rock", StringComparison.Ordinal ) );
			File.WriteAllText( second, raw.Replace( "struct RockRaw", "struct SecondRaw", StringComparison.Ordinal ).Replace( "<RockRaw>", "<SecondRaw>", StringComparison.Ordinal ).Replace( "RockRaw rock", "SecondRaw rock", StringComparison.Ordinal ) );
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var compiler = new SlangCompiler( bin, [folder, Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache" ) };
			static Annotations Probe( CompiledShader shader ) => shader.Pass( ShaderPasses.Forward ).Pixel.Bindings.Single( b => b.Kind == BindingKind.Sampler && b.Variable == "g_sProbe" ).Annotations;

			Assert.AreEqual( "POINT", Probe( compiler.CompileRaw( first ) ).Filter );
			var kept = Probe( compiler.CompileRaw( second ) );
			Assert.AreEqual( "POINT", kept.Filter, "the kept include's annotations come with it" );
			Assert.AreEqual( "CLAMP", kept.AddressU );

			File.WriteAllText( include, "SamplerState g_sProbe < Filter( BILINEAR ); AddressU( MIRROR ); >;\n" );
			SlangCompiler.SourceChanged();
			var edited = Probe( compiler.CompileRaw( second ) );
			Assert.AreEqual( "BILINEAR", edited.Filter, "the edited include is read again" );
			Assert.AreEqual( "MIRROR", edited.AddressU );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Pass modules compiled in the background: a standalone module has no programs to fall back to, and a skipped compute
	/// dispatch would leave its outputs unwritten, so its variant is waited for (with its offline compile, as shipped, nothing
	/// compiles in game at all). A converted module's would draw its shader's compiled programs meanwhile; none is left in
	/// core to try it with.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void PassModulesCompileInTheBackground()
	{
		var folder = Path.Combine( Path.GetTempPath(), "borealis-pass-background-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			using var backend = new BackendDevice( Device );
			backend.Passes.CacheFolder = Path.Combine( folder, "cache" );
			backend.Passes.UseOffline = false;
			backend.Passes.CompileInBackground = true;
			var errors = new List<string>();
			backend.Passes.Error = errors.Add;
			using var drawer = new ShaderDrawer( backend );

			// Standalone: waited for, the module's at the first ask
			var standalone = backend.Shaders.Load( "shaders/passes/frame/clutter_cull_cs.shader" );
			Assert.IsTrue( standalone is { ModuleOnly: true }, "clutter_cull_cs is standalone" );
			Assert.IsTrue( drawer.Variant( standalone, new ShaderAttributes() ) is { FromModule: true }, "a standalone module's variant is waited for" );
			Assert.AreEqual( 0, backend.Passes.PendingAsks );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Drawn unseen (a loading scene's view behind the loading screen, <see cref="PassModules.Unseen"/>), a standalone
	/// module's variant isn't waited for: its stages compile on the compile threads, nothing draws meanwhile, and the load can
	/// wait for <see cref="PassModules.Compiling"/>. Once they're done its variant is the module's.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void UnseenDrawsDontWaitForPassModules()
	{
		var folder = Path.Combine( Path.GetTempPath(), "borealis-pass-unseen-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			using var backend = new BackendDevice( Device );
			backend.Passes.CacheFolder = Path.Combine( folder, "cache" );
			backend.Passes.UseOffline = false;
			backend.Passes.CompileInBackground = true;
			var errors = new List<string>();
			backend.Passes.Error = errors.Add;
			using var drawer = new ShaderDrawer( backend );

			var standalone = backend.Shaders.Load( "shaders/passes/frame/clutter_cull_cs.shader" );
			Assert.IsTrue( standalone is { ModuleOnly: true }, "clutter_cull_cs is standalone" );
			using ( backend.Passes.Unseen() )
			{
				Assert.IsNull( drawer.Variant( standalone, new ShaderAttributes() ), "an unseen draw doesn't wait for a standalone module" );
			}

			Assert.AreEqual( 1, backend.Passes.PendingAsks );
			Assert.IsTrue( backend.Passes.Compiling >= 1, "its stages compile on the compile threads" );

			var clock = System.Diagnostics.Stopwatch.StartNew();
			while ( backend.Passes.Compiling > 0 && clock.Elapsed.TotalMinutes < 2 ) System.Threading.Thread.Sleep( 10 );
			Assert.AreEqual( 0, backend.Passes.Compiling, "the compiles didn't finish" );
			Assert.IsTrue( drawer.Variant( standalone, new ShaderAttributes() ) is { FromModule: true }, "once compiled, its variant is the module's" );
			Assert.AreEqual( 1, backend.Passes.PendingAsks, "and isn't pending" );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// The stages a run's draws ask for are kept (<see cref="PassModules.StagesFile"/> in the pass cache), and the next run's
	/// <see cref="PassModules.Prewarm"/> reads them ahead on workers: its first draw finds its stages made, so even unseen it
	/// draws. Without <see cref="PassModules.Prewarm"/> (tests, labs) nothing is kept.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void PrewarmReadsTheLastRunsStages()
	{
		var folder = Path.Combine( Path.GetTempPath(), "borealis-pass-prewarm-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var cache = Path.Combine( folder, "cache" );
			using ( var first = new BackendDevice( Device ) )
			{
				first.Passes.CacheFolder = cache;
				first.Passes.UseOffline = false;
				Assert.IsTrue( first.Passes.Prewarm().Wait( TimeSpan.FromMinutes( 1 ) ) );
				Assert.AreEqual( 0, first.Passes.ReadAhead, "nothing kept yet" );
				using var drawer = new ShaderDrawer( first );
				Assert.IsTrue( drawer.Variant( first.Shaders.Load( "shaders/passes/frame/clutter_cull_cs.shader" ), new ShaderAttributes() ) is { FromModule: true } );
				Assert.IsNotNull( first.Shaders.MakeStandIn( first.Shaders.Load( "shaders/postprocess/pp_uber.shader" ), "Default" ) );
				first.Passes.SaveStages();
			}

			var kept = File.ReadAllLines( Path.Combine( cache, PassModules.StagesFile ) );
			Assert.IsTrue( kept.Skip( 1 ).Any( l => l.Contains( "clutter_cull_cs.shader\tCompute\t", StringComparison.Ordinal ) ), string.Join( "\n", kept ) );

			using var second = new BackendDevice( Device );
			second.Passes.CacheFolder = cache;
			second.Passes.UseOffline = false;
			second.Passes.CompileInBackground = true;
			Assert.IsTrue( second.Passes.Prewarm().Wait( TimeSpan.FromMinutes( 2 ) ) );
			Assert.IsTrue( second.Passes.ReadAhead >= 1, "the kept stage is read ahead" );
			var clock = System.Diagnostics.Stopwatch.StartNew();
			while ( second.Passes.Compiling > 0 && clock.Elapsed.TotalMinutes < 2 ) System.Threading.Thread.Sleep( 10 );
			using var again = new ShaderDrawer( second );
			using ( second.Passes.Unseen() )
			{
				Assert.IsTrue( again.Variant( second.Shaders.Load( "shaders/passes/frame/clutter_cull_cs.shader" ), new ShaderAttributes() ) is { FromModule: true }, "the read-ahead stage draws at once" );
			}

			Assert.AreEqual( 0, second.Passes.PendingAsks );
			// The stand-in reads D_OVER at runtime. Prewarming the original source without D_OVER
			// would compile an unused stage and leave the stand-in's pixel stage to the first draw.
			var started = second.Passes.CompilesStarted;
			Assert.IsNotNull( second.Shaders.MakeStandIn( second.Shaders.Load( "shaders/postprocess/pp_uber.shader" ), "Default" ) );
			Assert.AreEqual( started, second.Passes.CompilesStarted );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>A stage no draw asked for in <see cref="PassModules.KeptRuns"/> runs is dropped; a malformed line is skipped.</summary>
	[TestMethod]
	public void KeptStagesAgeOut()
	{
		var path = Path.Combine( Path.GetTempPath(), "borealis-stages-test-" + Guid.NewGuid().ToString( "N" ) + ".txt" );
		try
		{
			var last = 20;
			var stages = new Dictionary<string, int>
			{
				["C:/a.shader\tPixel\tD_X=1;S_MODE_DEPTH=0"] = last,
				["C:/b.shader\tCompute\t"] = last - PassModules.KeptRuns + 1,
				["C:/old.shader\tVertex\tS_MODE_DEPTH=1"] = last - PassModules.KeptRuns,
			};
			File.WriteAllText( path, PassModules.WriteStages( last, stages ) + "garbage line\n" );

			var ahead = PassModules.ReadStages( path, out var run, out var version, out var kept );
			Assert.AreEqual( last + 1, run );
			Assert.AreEqual( SlangCompiler.Version, version );
			CollectionAssert.AreEquivalent( new[] { "C:/a.shader", "C:/b.shader" }, ahead.Select( a => a.Path ).ToArray() );
			var pixel = ahead.Single( a => a.Path == "C:/a.shader" );
			Assert.AreEqual( StageKind.Pixel, pixel.Kind );
			Assert.AreEqual( 1, pixel.Values["D_X"] );
			Assert.AreEqual( 0, pixel.Values["S_MODE_DEPTH"] );
			Assert.AreEqual( 0, ahead.Single( a => a.Path == "C:/b.shader" ).Values.Count );
			Assert.AreEqual( 2, kept.Count );

			Assert.AreEqual( 0, PassModules.ReadStages( path + ".missing", out run, out _, out _ ).Count );
			Assert.AreEqual( 0, run );
		}
		finally
		{
			File.Delete( path );
		}
	}

	/// <summary>
	/// Offline compiles (<see cref="SlangOutput"/>): a surface and a pass module compiled offline are read, not compiled, by
	/// another compiler with an empty cache, the same SPIR-V, wherever the files they read are; not with offline compiles
	/// off, nor once the source changes. An unchanged source isn't compiled offline again.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void OfflineCompilesServeTheGame()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-offline-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var shaders = Path.Combine( Core, "shaders" );
			var module = Path.Combine( folder, "offline_rock.shader" );
			File.WriteAllText( module, File.ReadAllText( Path.Combine( Surfaces, "rock.shader" ) ).Replace( "public struct Rock", "public struct OfflineRock", StringComparison.Ordinal ) );
			var pass = PassModule.Read( Path.Combine( shaders, "passes", "frame", "depthresolve.shader" ), [shaders] );
			var log = new List<string>();
			var offline = new SlangCompiler( bin, [folder, shaders] ) { CacheFolder = Path.Combine( folder, "cache1" ), UseOffline = false };
			Assert.AreEqual( OfflineResult.Compiled, offline.CompileLegacyCacheAsync( module, log: log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );
			Assert.AreEqual( OfflineResult.Compiled, offline.CompileLegacyCacheAsync( pass.Path, Path.Combine( folder, "depthresolve.shader_c" ), log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );
			Assert.AreEqual( OfflineResult.UpToDate, offline.CompileLegacyCacheAsync( module ).GetAwaiter().GetResult() );
			Assert.IsTrue( File.Exists( SlangOutput.PathOf( module ) ) );

			var compiled = offline.CompileSurface( module );
			var compiling = new List<string>();
			var game = new SlangCompiler( bin, [folder, shaders] ) { CacheFolder = Path.Combine( folder, "cache2" ), Compiling = compiling.Add };
			var read = game.CompileSurface( module );
			Assert.IsTrue( read.Offline, "the surface came from its offline compile" );
			foreach ( var (name, p) in compiled.Passes )
			{
				CollectionAssert.AreEqual( p.Vertex.Spirv, read.Pass( name ).Vertex.Spirv, name );
				if ( p.Pixel is not null ) CollectionAssert.AreEqual( p.Pixel.Spirv, read.Pass( name ).Pixel.Spirv, name );
			}

			Assert.IsTrue( read.Dependencies.Any( d => d.EndsWith( "lighting.slangh", StringComparison.OrdinalIgnoreCase ) ), "the files it read, found again" );
			var values = pass.Combos( StageKind.Pixel ).ToDictionary( c => c.Name, c => c.Min );
			Assert.IsTrue( game.CompilePass( pass, StageKind.Pixel, values ).Offline, "the pass stage came from its offline compile" );
			Assert.AreEqual( 0, compiling.Count, string.Join( "; ", compiling ) );

			var off = new SlangCompiler( bin, [folder, shaders] ) { CacheFolder = Path.Combine( folder, "cache3" ), UseOffline = false };
			Assert.IsFalse( off.CompileSurface( module ).Offline );

			File.AppendAllText( module, "\n// changed\n" );
			var changed = new SlangCompiler( bin, [folder, shaders] ) { CacheFolder = Path.Combine( folder, "cache4" ), Compiling = compiling.Add };
			Assert.IsFalse( changed.CompileSurface( module ).Offline, "a changed module compiles again" );
			Assert.AreEqual( 1, compiling.Count, "and says so" );
			Assert.AreEqual( OfflineResult.Compiled, offline.CompileLegacyCacheAsync( module ).GetAwaiter().GetResult() );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A pass module whose pixel entry only combinations between its combos' extremes have (<c>D_A=1 D_B=0</c>): absent with
	/// every combo at its first value and with every one at its last. With <paramref name="inInclude"/> the entry is in a header
	/// beside it that only those values include (<c>#include</c> under <c>#if ( D_A &amp;&amp; !D_B )</c>), so the module's own
	/// text names no entry.
	/// </summary>
	static string ConditionalPixelModule( string folder, bool inInclude )
	{
		const string entry = "[shader( \"pixel\" )] float4 MainPs( PS_INPUT i ) : SV_Target0 { return 1; }";
		var path = Path.Combine( folder, inInclude ? "between_included.shader" : "between.shader" );
		if ( inInclude ) File.WriteAllText( Path.Combine( folder, "between_pixel.slangh" ), entry + "\n" );
		File.WriteAllText( path, $$"""
			#include "sbox/pass.slangh"
			Mode( Default );
			struct VS_INPUT { float3 vPositionSs : POSITION < Semantic( PosXyz ); >; };
			struct PS_INPUT { float4 vPositionPs : SV_Position; };
			#if ( PROGRAM == VFX_PROGRAM_VS )
			[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i ) { PS_INPUT o; o.vPositionPs = float4( i.vPositionSs, 1 ); return o; }
			#endif
			#if ( PROGRAM == VFX_PROGRAM_PS )
			DynamicCombo( D_A, 0..1, Sys( ALL ) );
			DynamicCombo( D_B, 0..1, Sys( ALL ) );
			#if ( D_A && !D_B )
			{{(inInclude ? "#include \"between_pixel.slangh\"" : entry)}}
			#endif
			#endif
			""" );
		return path;
	}

	/// <summary>
	/// A pass module's pixel stage that only a combination between the combo extremes has, in the module or in a header it
	/// includes there (<see cref="ConditionalPixelModule"/>): discovery missed the stage and the offline compile skipped it
	/// before it reached <c>D_A=1 D_B=0</c>. The module may have the stage (nothing goes through its combinations as it
	/// loads), exactly that combination compiles offline, the archive says the stage is there, and a player's compiler with only
	/// the published <c>.shader_c</c> (its embedded sources extracted, a fresh module read from them) reads that variant from
	/// it without compiling.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	[DataRow( false )]
	[DataRow( true )]
	public void OfflineCompileFindsAStageBetweenTheComboExtremes( bool inInclude )
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-offline-between-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var shaders = Path.Combine( Core, "shaders" );
			var path = ConditionalPixelModule( folder, inInclude );

			var module = PassModule.Read( path, [folder, shaders] );
			Assert.IsTrue( module.MayHave( StageKind.Pixel ), "the pixel stage may be there" );
			Assert.IsTrue( module.HasConditionalStage );
			// That combination, CPU-driven and in the GPU-driven form the engine makes for it
			var combinations = SlangCompiler.OfflineCombinations( module, StageKind.Pixel ).ToList();
			Assert.AreEqual( 2, combinations.Count, string.Join( "; ", combinations.Select( c => string.Join( ' ', c ) ) ) );
			Assert.IsTrue( combinations.All( c => c["D_A"] == 1 && c["D_B"] == 0 ) );
			CollectionAssert.AreEquivalent( new[] { 0, 1 }, combinations.Select( c => c[PassModule.GpuDrivenCombo] ).ToArray() );
			combinations = [.. combinations.OrderBy( c => c[PassModule.GpuDrivenCombo] )];
			Assert.IsTrue( module.Has( StageKind.Pixel ), "found by the variant that has it" );

			var log = new List<string>();
			// The project's compiler: the engine's shaders its engine folders, the module's own folder found beside it
			var offline = new SlangCompiler( bin, [shaders] ) { CacheFolder = Path.Combine( folder, "cache1" ), UseOffline = false };
			Assert.AreEqual( OfflineResult.Compiled, offline.CompileLegacyCacheAsync( path, log: log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );
			Assert.AreEqual( OfflineResult.UpToDate, offline.CompileLegacyCacheAsync( path ).GetAwaiter().GetResult() );
			var compiled = SlangOutput.PathOf( path );
			var written = PassModule.DeclaredStages( SlangOutput.Read( File.ReadAllBytes( compiled ) ).DeclarationsOf( ShaderFormat.ModuleText( path, File.ReadAllText( path ) ) ) );
			Assert.IsTrue( written.Contains( StageKind.Pixel ), "the archive says the stage is there" );

			// Published compiled alone: a player's fresh module from the sources it embeds, its compiler reading the archive
			var alone = Path.Combine( folder, "package" );
			Directory.CreateDirectory( alone );
			File.Copy( compiled, Path.Combine( alone, Path.GetFileName( compiled ) ) );
			var source = SlangOutput.SourceOf( Path.Combine( alone, Path.GetFileName( compiled ) ), Path.Combine( folder, "extracted" ), out var problem );
			Assert.IsNotNull( source, problem );
			if ( inInclude ) Assert.IsTrue( File.Exists( Path.Combine( Path.GetDirectoryName( source ), "between_pixel.slangh" ) ), "the header is embedded" );
			var fresh = PassModule.Read( source, [alone, shaders] );
			var compiling = new List<string>();
			var player = new SlangCompiler( bin, [alone, shaders] ) { CacheFolder = Path.Combine( folder, "cache2" ), Compiling = compiling.Add };
			Assert.IsTrue( fresh.MayHave( StageKind.Pixel ) );
			Assert.IsTrue( player.CompilePass( fresh, StageKind.Pixel, combinations[0] ).Offline, "the pixel stage came from the published archive" );
			Assert.AreEqual( 0, compiling.Count, string.Join( "; ", compiling ) );
			Assert.IsFalse( fresh.Has( StageKind.Pixel, new Dictionary<string, int> { ["D_A"] = 1, ["D_B"] = 1, [PassModule.GpuDrivenCombo] = 0 } ), "no entry where the condition fails" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// An archive made before stages between the combo extremes were found: complete, its module's vertex stage alone, under
	/// the identity every pass module had (<c>pass</c>). Rebuilding the unchanged source compiles it again (a pass module's
	/// identity says how its stages were found, <see cref="SlangCompiler.PassStages"/>), and the missing pixel variant is then
	/// read from it. Once compiled, an archive is current.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void AnArchiveWithoutAStageBetweenTheComboExtremesIsRebuilt()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-offline-upgrade-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var shaders = Path.Combine( Core, "shaders" );
			var path = ConditionalPixelModule( folder, inInclude: true );
			var text = ShaderFormat.ModuleText( path, File.ReadAllText( path ) );

			// The old archive, as the old offline compile made it: the vertex stage's entries, the stage list without the pixel stage
			var entries = new Dictionary<string, byte[]>( StringComparer.Ordinal );
			var read = new HashSet<(string Name, string Hash)>();
			var old = new SlangCompiler( bin, [folder, shaders] ) { CacheFolder = Path.Combine( folder, "cache0" ), UseOffline = false };
			typeof( SlangCompiler ).GetField( "saved", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance )
				.SetValue( old, new Action<string, byte[], List<(string Name, string Hash)>>( ( key, bytes, dependencies ) => { entries[key] = bytes; read.UnionWith( dependencies ); } ) );
			var module = PassModule.Read( path, [folder, shaders] );
			old.CompilePass( module, StageKind.Vertex, new Dictionary<string, int>() );
			Assert.IsTrue( entries.Count > 0 );
			SlangOutput.Write( SlangOutput.PathOf( path ), $"{CompileCache.Identity( bin )}|pass", text, true, read, entries );

			var log = new List<string>();
			var offline = new SlangCompiler( bin, [folder, shaders] ) { CacheFolder = Path.Combine( folder, "cache1" ), UseOffline = false };
			Assert.AreEqual( OfflineResult.Compiled, offline.CompileLegacyCacheAsync( path, log: log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );

			var compiling = new List<string>();
			var game = new SlangCompiler( bin, [folder, shaders] ) { CacheFolder = Path.Combine( folder, "cache2" ), Compiling = compiling.Add };
			var values = new Dictionary<string, int> { ["D_A"] = 1, ["D_B"] = 0, [PassModule.GpuDrivenCombo] = 0 };
			Assert.IsTrue( game.CompilePass( PassModule.Read( path, [folder, shaders] ), StageKind.Pixel, values ).Offline, "the missing pixel variant, from the rebuilt archive" );
			Assert.AreEqual( 0, compiling.Count, string.Join( "; ", compiling ) );

			// Any pass module's archive, once compiled, is current
			var plain = Path.Combine( folder, "plain.shader" );
			File.WriteAllText( plain, File.ReadAllText( path ).Replace( "#if ( D_A && !D_B )", "#if ( 1 )", StringComparison.Ordinal ) );
			Assert.IsFalse( PassModule.Read( plain, [folder, shaders] ).HasConditionalStage );
			Assert.AreEqual( OfflineResult.Compiled, offline.CompileLegacyCacheAsync( plain ).GetAwaiter().GetResult() );
			Assert.AreEqual( OfflineResult.UpToDate, offline.CompileLegacyCacheAsync( plain ).GetAwaiter().GetResult() );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A compute stage, or a pixel stage beside a mesh stage every combination has, that only <c>D_A=1 D_B=0</c> has: the
	/// stage is found, that one combination compiles offline, and a game compiler reads it from the archive without compiling.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	[DataRow( "compute" )]
	[DataRow( "mesh" )]
	public void OfflineCompileFindsStagesBetweenTheComboExtremesOfEveryKind( string kind )
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-offline-between-kinds-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var shaders = Path.Combine( Core, "shaders" );
			var path = Path.Combine( folder, $"between_{kind}.shader" );
			var stage = kind == "compute" ? StageKind.Compute : StageKind.Pixel;
			File.WriteAllText( path, kind == "compute" ? """
				#include "sbox/pass.slangh"
				Mode( Default );
				#if ( PROGRAM == VFX_PROGRAM_CS )
				DynamicCombo( D_A, 0..1, Sys( ALL ) );
				DynamicCombo( D_B, 0..1, Sys( ALL ) );
				RWStructuredBuffer<uint> BetweenOutput < Attribute( "BetweenOutput" ); >;
				#if ( D_A && !D_B )
				[numthreads( 8, 1, 1 )]
				[shader( "compute" )] void MainCs( uint3 id : SV_DispatchThreadID ) { BetweenOutput[id.x] = 1; }
				#endif
				#endif
				""" : """
				#include "sbox/pass.slangh"
				Mode( Default );
				struct PS_INPUT { float4 vPositionPs : SV_Position; };
				#if ( PROGRAM == VFX_PROGRAM_MS )
				[numthreads( 1, 1, 1 )]
				[outputtopology( "triangle" )]
				[shader( "mesh" )] void MainMs( out vertices PS_INPUT vertices[3], out indices uint3 triangles[1] )
				{
					SetMeshOutputCounts( 3, 1 );
					vertices[0].vPositionPs = float4( 0, 0, 0, 1 );
					vertices[1].vPositionPs = float4( 1, 0, 0, 1 );
					vertices[2].vPositionPs = float4( 0, 1, 0, 1 );
					triangles[0] = uint3( 0, 1, 2 );
				}
				#endif
				#if ( PROGRAM == VFX_PROGRAM_PS )
				DynamicCombo( D_A, 0..1, Sys( ALL ) );
				DynamicCombo( D_B, 0..1, Sys( ALL ) );
				#if ( D_A && !D_B )
				[shader( "pixel" )] float4 MainPs( PS_INPUT i ) : SV_Target0 { return 1; }
				#endif
				#endif
				""" );

			var module = PassModule.Read( path, [shaders] );
			Assert.IsTrue( module.Has( stage ), $"the {stage} stage may be there" );
			var combinations = SlangCompiler.OfflineCombinations( module, stage ).ToList();
			Assert.AreEqual( 1, combinations.Count, string.Join( "; ", combinations.Select( c => string.Join( ' ', c ) ) ) );
			Assert.AreEqual( 1, combinations[0]["D_A"] );
			Assert.AreEqual( 0, combinations[0]["D_B"] );

			var log = new List<string>();
			var offline = new SlangCompiler( bin, [shaders] ) { CacheFolder = Path.Combine( folder, "cache1" ), UseOffline = false };
			Assert.AreEqual( OfflineResult.Compiled, offline.CompileLegacyCacheAsync( path, log: log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );

			var compiling = new List<string>();
			var game = new SlangCompiler( bin, [shaders] ) { CacheFolder = Path.Combine( folder, "cache2" ), Compiling = compiling.Add };
			Assert.IsTrue( game.CompilePass( PassModule.Read( path, [shaders] ), stage, combinations[0] ).Offline, $"the {stage} stage came from the archive" );
			Assert.AreEqual( 0, compiling.Count, string.Join( "; ", compiling ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A pixel-only header whose <c>MainPs</c> no combination has (under <c>#if 0</c>): only the vertex stage compiles, and no
	/// compile reads the header. Its guard changed to <c>#if ( D_A &amp;&amp; !D_B )</c>, the unchanged module's archive is out of
	/// date (the files that decide its stages are among what it read), and the rebuilt archive serves <c>D_A=1 D_B=0</c>.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void EditingAHeaderThatDecidesAStageCompilesTheArchiveAgain()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-offline-header-edit-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		var interval = PassModule.IncludeCheckMs;
		PassModule.IncludeCheckMs = 0;
		try
		{
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var shaders = Path.Combine( Core, "shaders" );
			var header = Path.Combine( folder, "edit_pixel.slangh" );
			const string entry = "[shader( \"pixel\" )] float4 MainPs( PS_INPUT i ) : SV_Target0 { return 1; }";
			File.WriteAllText( header, $"#if 0\n{entry}\n#endif\n" );
			var path = Path.Combine( folder, "edit.shader" );
			File.WriteAllText( path, """
				#include "sbox/pass.slangh"
				Mode( Default );
				struct VS_INPUT { float3 vPositionSs : POSITION < Semantic( PosXyz ); >; };
				struct PS_INPUT { float4 vPositionPs : SV_Position; };
				#if ( PROGRAM == VFX_PROGRAM_VS )
				[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i ) { PS_INPUT o; o.vPositionPs = float4( i.vPositionSs, 1 ); return o; }
				#endif
				#if ( PROGRAM == VFX_PROGRAM_PS )
				DynamicCombo( D_A, 0..1, Sys( ALL ) );
				DynamicCombo( D_B, 0..1, Sys( ALL ) );
				#include "edit_pixel.slangh"
				#endif
				""" );

			var log = new List<string>();
			var offline = new SlangCompiler( bin, [shaders] ) { CacheFolder = Path.Combine( folder, "cache1" ), UseOffline = false };
			Assert.AreEqual( OfflineResult.Compiled, offline.CompileLegacyCacheAsync( path, log: log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );
			Assert.AreEqual( OfflineResult.UpToDate, offline.CompileLegacyCacheAsync( path ).GetAwaiter().GetResult() );

			File.WriteAllText( header, $"#if ( D_A && !D_B )\n{entry}\n#endif\n" );
			Assert.AreEqual( OfflineResult.Compiled, offline.CompileLegacyCacheAsync( path, log: log.Add ).GetAwaiter().GetResult(), "the edited header makes it out of date. " + string.Join( "\n", log ) );

			var compiling = new List<string>();
			var game = new SlangCompiler( bin, [shaders] ) { CacheFolder = Path.Combine( folder, "cache2" ), Compiling = compiling.Add };
			var values = new Dictionary<string, int> { ["D_A"] = 1, ["D_B"] = 0, [PassModule.GpuDrivenCombo] = 0 };
			Assert.IsTrue( game.CompilePass( PassModule.Read( path, [shaders] ), StageKind.Pixel, values ).Offline, "the newly legal pixel variant, from the rebuilt archive" );
			Assert.AreEqual( 0, compiling.Count, string.Join( "; ", compiling ) );
		}
		finally
		{
			PassModule.IncludeCheckMs = interval;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A kept stage whose module only has it for some values (<see cref="ConditionalPixelModule"/>'s pixel stage, kept for
	/// <c>D_A=1 D_B=0</c>): the next run's <see cref="PassModules.Prewarm"/> reads its fresh module and reads that stage ahead,
	/// checking the kept values, rather than leaving it to the first draw.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void PrewarmReadsAStageOnlySomeValuesHave()
	{
		var folder = Path.Combine( Path.GetTempPath(), "borealis-pass-prewarm-between-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var path = Path.GetFullPath( ConditionalPixelModule( folder, inInclude: false ) );
			var cache = Path.Combine( folder, "cache" );
			Directory.CreateDirectory( cache );
			File.WriteAllText( Path.Combine( cache, PassModules.StagesFile ), $"{SlangCompiler.Version}\t1\n1\t{path}\tPixel\tD_A=1;D_B=0\n" );

			using var device = new BackendDevice( Device );
			device.Passes.CacheFolder = cache;
			device.Passes.UseOffline = false;
			device.Passes.CompileInBackground = true;
			Assert.IsTrue( device.Passes.Prewarm().Wait( TimeSpan.FromMinutes( 2 ) ) );
			Assert.AreEqual( 1, device.Passes.ReadAhead, "the kept pixel stage is read ahead" );
			var clock = System.Diagnostics.Stopwatch.StartNew();
			while ( device.Passes.Compiling > 0 && clock.Elapsed.TotalMinutes < 2 ) System.Threading.Thread.Sleep( 10 );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A package's shader shipped compiled alone compiles again from what it embeds after an engine update. Compiled as the
	/// editor compiles a project's shaders (its assets folder a content root), a shader in a folder of the project's shaders
	/// embeds, by their paths from the project's assets, the header beside it it names through the content root
	/// (<c>fx/tint.slangh</c>), one beside it it names plainly, one above it (<c>../tint.slangh</c>, the same file name as the
	/// first, other symbols) and one elsewhere in the project (<c>shared/common.slangh</c>), and none of the engine's. With its
	/// loose sources gone and another compiler's identity, the written-out tree compiles, every include finding its own file
	/// before another content root's of the same path; a second run reads that compile from the cache. Its written-out source
	/// compiled offline again embeds the same files, and that archive alone compiles after another update.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void CompiledAlonePackageCompilesAgainAfterAnEngineUpdate()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-package-update-test-" + Guid.NewGuid().ToString( "N" ) );
		var assets = Path.Combine( folder, "project", "Assets" );
		var shaders = Path.Combine( assets, "shaders" );
		var fx = Path.Combine( shaders, "fx" );
		Directory.CreateDirectory( fx );
		Directory.CreateDirectory( Path.Combine( assets, "shared" ) );
		var roots = SlangCompiler.ContentRoots;
		var identities = (Dictionary<string, string>)typeof( CompileCache ).GetField( "identities", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static ).GetValue( null );
		var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
		try
		{
			var module = Path.Combine( fx, "pkg_update_rock.shader" );
			var rock = File.ReadAllText( Path.Combine( Surfaces, "rock.shader" ) )
				.Replace( "public struct Rock", "public struct PkgUpdateRock", StringComparison.Ordinal )
				.Replace( "import sbox.surface.v1;", "import sbox.surface.v1;\n#include \"fx/tint.slangh\"\n#include \"glow.slangh\"\n#include \"../tint.slangh\"\n#include \"shared/common.slangh\"", StringComparison.Ordinal )
				.Replace( "m.Roughness = saturate( rma.r * RoughnessScale );", "m.Roughness = saturate( rma.r * RoughnessScale * PkgTint * PkgGlow * PkgOuter * PkgShared );", StringComparison.Ordinal );
			File.WriteAllText( module, rock );
			File.WriteAllText( Path.Combine( fx, "tint.slangh" ), "static const float PkgTint = 1;\n" );
			File.WriteAllText( Path.Combine( fx, "glow.slangh" ), "static const float PkgGlow = 1;\n" );
			File.WriteAllText( Path.Combine( shaders, "tint.slangh" ), "static const float PkgOuter = 1;\n" );
			File.WriteAllText( Path.Combine( assets, "shared", "common.slangh" ), "static const float PkgShared = 1;\n" );

			// The editor's compile: the project's assets are a content root (GameSlangShaders), the engine an older one
			SlangCompiler.ContentRoots = [assets];
			lock ( identities ) identities[bin] = "an older engine";
			var log = new List<string>();
			var editor = new SlangCompiler( bin, [Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache1" ), UseOffline = false };
			Assert.AreEqual( OfflineResult.Compiled, editor.CompileLegacyCacheAsync( module, log: log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );
			var compiled = SlangOutput.PathOf( module );
			var embedded = SlangOutput.Read( File.ReadAllBytes( compiled ) ).Sources;
			Assert.AreEqual( "shaders/fx/pkg_update_rock.shader", embedded[0].Name, "the module first, by its path from the project's assets" );
			CollectionAssert.AreEquivalent( new[] { "shaders/fx/pkg_update_rock.shader", "shaders/fx/tint.slangh", "shaders/fx/glow.slangh", "shaders/tint.slangh", "shared/common.slangh" },
				embedded.Select( s => s.Name ).ToArray(), "the package's files, each once by its own path, and none of the engine's" );

			// Published compiled alone; a player's engine is newer and mounts the package's content after another content root with a
			// header of the same path with something else in it, which mustn't be the one the package's shader gets
			var alone = Path.Combine( folder, "package", "shaders", "fx" );
			Directory.CreateDirectory( alone );
			File.Copy( compiled, Path.Combine( alone, Path.GetFileName( compiled ) ) );
			var other = Path.Combine( folder, "other" );
			Directory.CreateDirectory( Path.Combine( other, "shaders", "fx" ) );
			File.WriteAllText( Path.Combine( other, "shaders", "fx", "tint.slangh" ), "static const float PkgOther = 1;\n" );
			lock ( identities ) identities.Remove( bin );
			SlangCompiler.ContentRoots = [other, Path.Combine( folder, "package" )];
			var source = SlangOutput.SourceOf( Path.Combine( alone, Path.GetFileName( compiled ) ), Path.Combine( folder, "extracted" ), out var problem );
			Assert.IsNotNull( source, problem );

			var compiling = new List<string>();
			var player = new SlangCompiler( bin, [Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache2" ), Compiling = compiling.Add };
			var surface = player.CompileSurface( source );
			Assert.IsFalse( surface.Offline, "another compiler's entries aren't read" );
			Assert.AreEqual( "PkgUpdateRock", surface.Name );
			Assert.IsTrue( surface.Passes.Count > 0 );
			Assert.AreEqual( 1, compiling.Count );

			// The next run: the files it read are named so the cache finds them again, nothing compiles
			var again = new SlangCompiler( bin, [Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache2" ), Compiling = compiling.Add };
			Assert.AreEqual( "PkgUpdateRock", again.CompileSurface( source ).Name );
			Assert.AreEqual( 1, compiling.Count, string.Join( "; ", compiling ) );

			// Its written-out source compiled offline again (as the shader corpus does) embeds the same package files, so that
			// archive alone, its first written-out copy gone, compiles after another update
			lock ( identities ) identities[bin] = "a later engine";
			var second = Path.Combine( folder, "second.shader_c" );
			Assert.AreEqual( OfflineResult.Compiled, new SlangCompiler( bin, [Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache3" ), UseOffline = false }.CompileLegacyCacheAsync( source, second, log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );
			CollectionAssert.AreEqual( embedded.Select( e => e.Name ).ToArray(), SlangOutput.Read( File.ReadAllBytes( second ) ).Sources.Select( e => e.Name ).ToArray(), "the same files, the same names" );
			Directory.Delete( Path.Combine( folder, "extracted" ), true );
			lock ( identities ) identities.Remove( bin );
			var elsewhere = Path.Combine( folder, "package2", "shaders", "fx" );
			Directory.CreateDirectory( elsewhere );
			File.Copy( second, Path.Combine( elsewhere, "pkg_update_rock.shader_c" ) );
			SlangCompiler.ContentRoots = [other, Path.Combine( folder, "package2" )];
			var third = SlangOutput.SourceOf( Path.Combine( elsewhere, "pkg_update_rock.shader_c" ), Path.Combine( folder, "extracted2" ), out problem );
			Assert.IsNotNull( third, problem );
			Assert.AreEqual( "PkgUpdateRock", new SlangCompiler( bin, [Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache4" ) }.CompileSurface( third ).Name );
		}
		finally
		{
			SlangCompiler.ContentRoots = roots;
			lock ( identities ) identities.Remove( bin );
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A compiled file that is current but embeds less than its package's files (as one made before they were embedded by
	/// where they are: the module alone) is made whole by the next offline compile of its unchanged source, its compiles kept
	/// as they were, nothing compiled; then it's up to date.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void IncompleteEnvelopeIsMadeWholeWithoutCompiling()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-package-reseal-test-" + Guid.NewGuid().ToString( "N" ) );
		var assets = Path.Combine( folder, "project", "Assets" );
		var shaders = Path.Combine( assets, "shaders" );
		Directory.CreateDirectory( shaders );
		var roots = SlangCompiler.ContentRoots;
		var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
		try
		{
			var module = Path.Combine( shaders, "pkg_reseal_rock.shader" );
			File.WriteAllText( module, File.ReadAllText( Path.Combine( Surfaces, "rock.shader" ) )
				.Replace( "public struct Rock", "public struct PkgResealRock", StringComparison.Ordinal )
				.Replace( "import sbox.surface.v1;", "import sbox.surface.v1;\n#include \"pkg_reseal_glow.slangh\"", StringComparison.Ordinal )
				.Replace( "m.Roughness = saturate( rma.r * RoughnessScale );", "m.Roughness = saturate( rma.r * RoughnessScale * PkgGlow );", StringComparison.Ordinal ) );
			File.WriteAllText( Path.Combine( shaders, "pkg_reseal_glow.slangh" ), "static const float PkgGlow = 1;\n" );
			SlangCompiler.ContentRoots = [assets];
			var editor = new SlangCompiler( bin, [Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache" ), UseOffline = false };
			var log = new List<string>();
			Assert.AreEqual( OfflineResult.Compiled, editor.CompileLegacyCacheAsync( module, log: log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );

			// As a compile from before wrote it: the same compiles, the module alone in its envelope
			var compiled = SlangOutput.PathOf( module );
			var whole = SlangOutput.Read( File.ReadAllBytes( compiled ) );
			var entries = whole.Keys.ToDictionary( k => k, k => whole.TryGet( k, out var bytes ) ? bytes.ToArray() : null );
			var text = File.ReadAllText( module );
			var identity = (string)typeof( SlangOutput ).GetField( "identity", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance ).GetValue( whole );
			var dependencies = whole.DependencyNames.ToList();
			var hashes = (List<(string Name, string Hash)>)typeof( SlangOutput ).GetField( "dependencies", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance ).GetValue( whole );
			SlangOutput.Write( compiled, identity, text, true, hashes, entries, null, [("pkg_reseal_rock.shader", text)] );
			SlangOutput.Release();
			Assert.AreEqual( 1, SlangOutput.At( compiled ).Sources.Count );

			// Republished from unchanged sources: made whole, nothing compiled, the compiles the same
			var cache = Path.Combine( folder, "cache" );
			Directory.Delete( cache, true );
			Assert.AreEqual( OfflineResult.Compiled, editor.CompileLegacyCacheAsync( module, log: log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );
			Assert.IsFalse( Directory.Exists( cache ) && Directory.EnumerateFiles( cache, "*", SearchOption.AllDirectories ).Any(), "nothing was compiled" );
			var made = SlangOutput.At( compiled );
			CollectionAssert.AreEqual( new[] { "shaders/pkg_reseal_rock.shader", "shaders/pkg_reseal_glow.slangh" }, made.Sources.Select( s => s.Name ).ToArray() );
			CollectionAssert.AreEquivalent( entries.Keys.ToArray(), made.Keys.ToArray() );
			foreach ( var (key, bytes) in entries ) CollectionAssert.AreEqual( bytes, made.TryGet( key, out var kept ) ? kept.ToArray() : null, key );
			Assert.AreEqual( OfflineResult.UpToDate, editor.CompileLegacyCacheAsync( module ).GetAwaiter().GetResult() );
		}
		finally
		{
			SlangCompiler.ContentRoots = roots;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A warm build after the surface stages changed doesn't put an older compile's passes into the new archive: a disk-cache
	/// entry an earlier engine made for an opaque surface with a translucent pass (same compiler, same key) isn't read by the
	/// offline compile, whose archive has no translucent pass; the game reads that archive.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void OfflineCompileDoesntTakeAnOlderStagesCacheEntry()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-stages-cache-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var shaders = Path.Combine( Core, "shaders" );
			var module = Path.Combine( folder, "stages_rock.shader" );
			File.WriteAllText( module, File.ReadAllText( Path.Combine( Surfaces, "rock.shader" ) ).Replace( "public struct Rock", "public struct StagesRock", StringComparison.Ordinal ) );
			var cache = Path.Combine( folder, "cache" );

			// What an earlier engine's build left in the disk cache: the surface with a translucent colour pass
			var compiled = new SlangCompiler( bin, [shaders] ) { CacheFolder = Path.Combine( folder, "scratch" ), UseOffline = false }.CompileSurface( module );
			Assert.IsNull( compiled.Pass( ShaderPasses.Forward + "Translucent" ) );
			var passes = compiled.Passes.ToDictionary( p => p.Key, p => p.Value );
			passes[ShaderPasses.Forward + "Translucent"] = passes[ShaderPasses.Forward];
			var old = new CompiledShader { Name = compiled.Name, Tier = compiled.Tier, Path = compiled.Path, Material = compiled.Material, Passes = passes, Generated = compiled.Generated, Hooks = compiled.Hooks, Dependencies = compiled.Dependencies };
			CompileCache.Save( cache, new DependencyPaths( [shaders], folder ), bin, module, File.ReadAllText( module ), old );

			var log = new List<string>();
			Assert.AreEqual( OfflineResult.Compiled, new SlangCompiler( bin, [shaders] ) { CacheFolder = cache, UseOffline = false }.CompileLegacyCacheAsync( module, log: log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );
			var read = new SlangCompiler( bin, [shaders] ) { CacheFolder = Path.Combine( folder, "game" ) }.CompileSurface( module );
			Assert.IsTrue( read.Offline, "the game reads the archive" );
			Assert.IsNull( read.Pass( ShaderPasses.Forward + "Translucent" ), "no translucent pass from the older entry" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// An unchanged project's shaders, found up to date at startup, read none of their package files for their text: two
	/// surfaces sharing a header compile offline, then each is up to date with no file read for embedding.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void UpToDateArchivesReadNoPackageFiles()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-uptodate-reads-test-" + Guid.NewGuid().ToString( "N" ) );
		var assets = Path.Combine( folder, "Assets" );
		var shaders = Path.Combine( assets, "shaders" );
		Directory.CreateDirectory( shaders );
		var roots = SlangCompiler.ContentRoots;
		try
		{
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			File.WriteAllText( Path.Combine( shaders, "shared_glow.slangh" ), "static const float SharedGlow = 1;\n" );
			var modules = new[] { "shared_a", "shared_b" }.Select( n =>
			{
				var path = Path.Combine( shaders, n + ".shader" );
				File.WriteAllText( path, File.ReadAllText( Path.Combine( Surfaces, "rock.shader" ) )
					.Replace( "public struct Rock", $"public struct Shared{n[^1]}Rock", StringComparison.Ordinal )
					.Replace( "import sbox.surface.v1;", "import sbox.surface.v1;\n#include \"shared_glow.slangh\"", StringComparison.Ordinal )
					.Replace( "m.Roughness = saturate( rma.r * RoughnessScale );", "m.Roughness = saturate( rma.r * RoughnessScale * SharedGlow );", StringComparison.Ordinal ) );
				return path;
			} ).ToArray();
			SlangCompiler.ContentRoots = [assets];
			var editor = new SlangCompiler( bin, [Path.Combine( Core, "shaders" )] ) { CacheFolder = Path.Combine( folder, "cache" ), UseOffline = false };
			foreach ( var module in modules ) Assert.AreEqual( OfflineResult.Compiled, editor.CompileLegacyCacheAsync( module ).GetAwaiter().GetResult() );

			var reads = SlangCompiler.EmbeddedReads;
			foreach ( var module in modules ) Assert.AreEqual( OfflineResult.UpToDate, editor.CompileLegacyCacheAsync( module ).GetAwaiter().GetResult() );
			Assert.AreEqual( reads, SlangCompiler.EmbeddedReads, "no package file read to check the archives are whole" );
		}
		finally
		{
			SlangCompiler.ContentRoots = roots;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Each compile at run time is told once it's done, with why it wasn't read from an offline compile: no <c>_c</c>, a stale
	/// one (the source changed), or a current one without the variant asked for. One read from its <c>_c</c> isn't told.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void RuntimeCompilesSayWhy()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-runtime-cause-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var shaders = Path.Combine( Core, "shaders" );
			var module = Path.Combine( folder, "cause_rock.shader" );
			File.WriteAllText( module, File.ReadAllText( Path.Combine( Surfaces, "rock.shader" ) ).Replace( "public struct Rock", "public struct CauseRock", StringComparison.Ordinal ) );
			var told = new List<RuntimeCompile>();
			SlangCompiler Game( string cache ) => new( bin, [folder, shaders] ) { CacheFolder = Path.Combine( folder, cache ), Compiled = c => { lock ( told ) told.Add( c ); } };

			Game( "cache1" ).CompileSurface( module );
			Assert.AreEqual( 1, told.Count, string.Join( "; ", told ) );
			Assert.AreEqual( RuntimeCompileCause.NoCompiled, told[0].Cause );
			Assert.AreEqual( "cause_rock.shader", told[0].What );
			Assert.IsFalse( told[0].Failed );
			Assert.IsTrue( told[0].Milliseconds > 0 );

			var offline = new SlangCompiler( bin, [folder, shaders] ) { CacheFolder = Path.Combine( folder, "offline" ), UseOffline = false };
			var pass = PassModule.Read( Path.Combine( shaders, "passes", "frame", "depthresolve.shader" ), [shaders] );
			Assert.AreEqual( OfflineResult.Compiled, offline.CompileLegacyCacheAsync( module ).GetAwaiter().GetResult() );
			Assert.AreEqual( OfflineResult.Compiled, offline.CompileLegacyCacheAsync( pass.Path, Path.Combine( folder, "depthresolve.shader_c" ) ).GetAwaiter().GetResult() );

			told.Clear();
			var game = Game( "cache2" );
			Assert.IsTrue( game.CompileSurface( module ).Offline );
			var values = pass.Combos( StageKind.Pixel ).ToDictionary( c => c.Name, c => c.Min );
			Assert.IsTrue( game.CompilePass( pass, StageKind.Pixel, values ).Offline );
			Assert.AreEqual( 0, told.Count, "read from the _c: nothing compiled" );

			// Values the offline compile never compiled: a variant it lacks
			values["D_CAUSE_TEST"] = 1;
			Assert.IsFalse( game.CompilePass( pass, StageKind.Pixel, values ).Offline );
			Assert.AreEqual( 1, told.Count, string.Join( "; ", told ) );
			Assert.AreEqual( RuntimeCompileCause.MissingVariant, told[0].Cause );
			StringAssert.StartsWith( told[0].What, "depthresolve.shader Pixel " );

			told.Clear();
			File.AppendAllText( module, "\n// changed\n" );
			Assert.IsFalse( Game( "cache3" ).CompileSurface( module ).Offline );
			Assert.AreEqual( 1, told.Count, string.Join( "; ", told ) );
			Assert.AreEqual( RuntimeCompileCause.Stale, told[0].Cause );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>A lit surface turns on the light loop's hook and hands it the material; an unlit one leaves the loop alone.</summary>
	[TestMethod]
	public void LitSurfaceHooksTheLightLoop()
	{
		var lit = Compiler().CompileSurface( Path.Combine( Surfaces, "rock_lit.shader" ) );
		StringAssert.Contains( lit.Generated, "#define SURFACE_LIGHT_HOOK 1" );
		StringAssert.Contains( lit.Generated, "extension RockLit : SurfaceHookLight {}" );
		Assert.AreEqual( SurfaceHooks.Light, lit.Hooks );
		Assert.IsNotNull( lit.Pass( ShaderPasses.Forward ).Pixel.Spirv );

		// A sun-lit surface (foliage) lights once, outside the loop, and leaves the loop alone
		var sunLit = Compiler().CompileSurface( Path.Combine( Core, "shaders", "foliage.shader" ) );
		StringAssert.Contains( sunLit.Generated, "#define SURFACE_SUN_LIGHT 1" );
		Assert.IsFalse( sunLit.Generated.Contains( "SURFACE_LIGHT_HOOK", StringComparison.Ordinal ) );
	}
	/// <summary>The generated classes in BorealisLab are what the compiler writes now, and a raw module has the same record.</summary>
	[TestMethod]
	public void GeneratedClassesAreCurrent()
	{
		var compiler = Compiler();
		var rock = compiler.CompileSurface( Path.Combine( Surfaces, "rock.shader" ) );
		var raw = compiler.CompileRaw( Path.Combine( Surfaces, "rock_raw.shader" ) );

		Assert.AreEqual( ShaderTier.Raw, raw.Tier );
		CollectionAssert.AreEqual( rock.Material.Fields.Select( f => (f.Kind, f.Offset) ).ToArray(), raw.Material.Fields.Select( f => (f.Kind, f.Offset) ).ToArray() );
		var lit = compiler.CompileSurface( Path.Combine( Surfaces, "rock_lit.shader" ) );
		var stage = compiler.CompileSurface( Path.Combine( Surfaces, "rock_stage.shader" ) );
		var shaded = compiler.CompileSurface( Path.Combine( Surfaces, "rock_shaded.shader" ) );
		foreach ( var (shader, file) in new[] { (rock, "rock.g.cs"), (raw, "rock_raw.g.cs"), (lit, "rock_lit.g.cs"), (stage, "rock_stage.g.cs"), (shaded, "rock_shaded.g.cs") } )
		{
			var expected = MaterialClassWriter.Write( shader, "Sandbox.BorealisLab.Surfaces" ).Replace( "\r\n", "\n" );
			var actual = File.ReadAllText( Path.Combine( Surfaces, file ) ).Replace( "\r\n", "\n" );
			Assert.AreEqual( expected, actual, $"{file} is stale: run borealislab -surface-parity <folder> -surface-classes" );
		}
	}

	/// <summary>
	/// Material.CommonInputs.hlsl's TextureFiltering (in the USP's glass_scope.shader, a .shader the game still compiles)
	/// takes its filter from an expression on F_TEXTURE_FILTERING, evaluated per material: anisotropic by default, and the
	/// feature's other values pick bilinear, trilinear and point. Materials that differ only in it don't share a variant.
	/// </summary>
	[TestMethod]
	public void ExpressionFilteredSamplersFollowTheirFeature()
	{
		using var backend = new BackendDevice( Device );
		var scope = Core is { } core ? Path.GetFullPath( Path.Combine( core, "..", "addons", "content", "Assets", "weapons", "usp", "materials", "glass_scope.shader_c" ) ) : null;
		if ( scope is null || !File.Exists( scope ) ) Missing.Content( "glass_scope isn't compiled" );
		if ( Borealis.Slang.ShaderFormat.IsSlangCompiledFile( scope ) ) Missing.Content( "glass_scope is a Slang shader: no vfx compile to read" );
		var file = Borealis.Source2.Shaders.Source2ShaderReader.Load( scope );
		List<SamplerInfo> Samplers( int filtering )
		{
			using var glass = new BackendMaterial( $"Glass scope {filtering}", file, null, null );
			var feature = file.FeatureIndex( "F_TEXTURE_FILTERING" );
			Assert.IsTrue( feature >= 0, "glass_scope.shader has no F_TEXTURE_FILTERING" );
			glass.Features[feature] = filtering;
			var variant = glass.Variant( backend.Shaders, "Forward", "Forward", _ => null, _ => null );
			return variant.Resources.Where( r => r.Kind == Borealis.Shaders.ShaderResourceKind.Sampler && r.Set == ShaderAbi.FragmentSet ).Select( r => r.Sampler ).ToList();
		}

		// 0, anisotropic: MaxAniso( 8 ) beside the expression. Unevaluated, it read as point filtering with anisotropy 8
		var anisotropic = Samplers( 0 );
		Assert.IsTrue( anisotropic.Any( s => s.MaxAnisotropy == 8 && s.MinFilter == Filter.Linear && s.MipFilter == Filter.Linear ), "TextureFiltering isn't anisotropic" );
		Assert.IsFalse( anisotropic.Any( s => s.MaxAnisotropy > 1 && s.MinFilter == Filter.Nearest ), "a point sampler with anisotropy" );

		// 1, bilinear: linear within a mip, nearest between them
		Assert.IsTrue( Samplers( 1 ).Any( s => s.MaxAnisotropy == 1 && s.MinFilter == Filter.Linear && s.MagFilter == Filter.Linear && s.MipFilter == Filter.Nearest ), "F_TEXTURE_FILTERING 1 isn't bilinear" );

		// 2, trilinear
		Assert.IsTrue( Samplers( 2 ).Any( s => s.MaxAnisotropy == 1 && s.MinFilter == Filter.Linear && s.MipFilter == Filter.Linear ), "F_TEXTURE_FILTERING 2 isn't trilinear" );

		// 3, point
		var point = Samplers( 3 );
		Assert.IsTrue( point.Any( s => s.MaxAnisotropy == 1 && s.MinFilter == Filter.Nearest && s.MagFilter == Filter.Nearest ), "F_TEXTURE_FILTERING 3 isn't point" );
		Assert.IsFalse( point.Any( s => s.MaxAnisotropy == 8 ), "F_TEXTURE_FILTERING 3 kept the anisotropic sampler (shared the variant)" );
	}

	/// <summary>
	/// Render states given by expressions are evaluated per material too: tools_selection_overlay's CullMode follows
	/// F_NO_CULLING, and materials that differ in it don't share a variant.
	/// </summary>
	[TestMethod]
	public void ExpressionRenderStatesFollowTheirFeature()
	{
		using var backend = new BackendDevice( Device );
		CullMode Cull( int noCulling )
		{
			var overlay = (BackendMaterial)((GpuDevice)backend).CreateMaterial( $"Overlay {noCulling}", "shaders/tools/tools_selection_overlay.shader" );
			if ( overlay.Shader is null ) Missing.Content( "tools_selection_overlay isn't compiled" );
			var feature = overlay.Shader.FeatureIndex( "F_NO_CULLING" );
			Assert.IsTrue( feature >= 0, "tools_selection_overlay has no F_NO_CULLING" );
			overlay.Features[feature] = noCulling;
			return overlay.Variant( backend.Shaders, "Default", "Default", _ => null, _ => null ).State.Cull;
		}

		Assert.AreEqual( CullMode.Back, Cull( 0 ) );
		Assert.AreEqual( CullMode.None, Cull( 1 ) );
	}

	/// <summary>
	/// The expression evaluator runs the stack machine as native's VfxEval does: literals, feature loads, comparisons and
	/// conditional jumps, swizzles and builtins; reads it can't answer fail rather than guess.
	/// </summary>
	[TestMethod]
	public void ShaderExpressionsEvaluateAsNativeDoes()
	{
		static byte[] Literal( float value ) => [7, .. BitConverter.GetBytes( value )];
		var context = new Borealis.Shaders.ShaderExpressionContext { Features = [0, 3] };
		static float Evaluate( byte[] code, Borealis.Shaders.ShaderExpressionContext context ) =>
			Borealis.Shaders.ShaderExpression.TryEvaluate( code, context, out var value ) ? value.X : float.NaN;

		// F_1 == 3 ? 85 : 20, laid out as the builder lays out a ternary: test, conditional jump, else, jump, then
		byte[] ternary = [26, 1, .. Literal( 3 ), 13, 4, 13, 0, 21, 0, .. Literal( 85 ), 2, 26, 0, .. Literal( 20 ), 0];
		Assert.AreEqual( 85f, Evaluate( ternary, context ) );
		Assert.AreEqual( 20f, Evaluate( ternary, new Borealis.Shaders.ShaderExpressionContext { Features = [0, 1] } ) );

		// clamp( 2 * 3, 0, 5 ) + max( 1, -1 ): builtins by table index (clamp 7, max 29)
		byte[] math = [.. Literal( 2 ), .. Literal( 3 ), 21, .. Literal( 0 ), .. Literal( 5 ), 6, 7, 0, .. Literal( 1 ), .. Literal( -1 ), 6, 29, 0, 19, 0];
		Assert.AreEqual( 6f, Evaluate( math, context ) );

		// float2( 1, 2 ).y via a swizzle (yyyy)
		byte[] swizzle = [.. Literal( 1 ), .. Literal( 2 ), 6, 26, 0, 30, 0b01_01_01_01, 0];
		Assert.AreEqual( 2f, Evaluate( swizzle, context ) );

		// A render attribute with nothing to answer it fails; exists() of it is 0
		Assert.IsTrue( float.IsNaN( Evaluate( [25, 1, 2, 3, 4, 0], context ) ) );
		Assert.AreEqual( 0f, Evaluate( [31, 1, 2, 3, 4, 0], context ) );
	}

	/// <summary>
	/// The surface and the raw module draw what the same material written as a .shader draws, set from C# through
	/// their generated classes; changing a field from C# changes the picture.
	/// </summary>
	[TestMethod]
	public void SurfaceAndRawDrawAsTheShaderDoes()
	{
		Compiler();
		using var backend = new BackendDevice( Device, Fixtures.WithCompiledShaders() ) { TimeDraws = true };
		backend.Surfaces.UseOffline = false;
		backend.Surfaces.AddFolder( Surfaces );
		var errors = new List<string>();
		backend.Surfaces.Error = errors.Add;
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			var shader = (BackendMaterial)((GpuDevice)backend).CreateMaterial( "Rock (.shader)", "shaders/surface_test_rock.shader" );
			if ( shader.Shader?.Name.Contains( "surface_test_rock", StringComparison.OrdinalIgnoreCase ) != true ) Missing.Content( "surface_test_rock.shader isn't compiled" );

			var color = backend.LoadTexture( Fixtures.Rope.Color );
			var normal = backend.LoadTexture( Fixtures.Rope.Normal );
			var rma = backend.LoadTexture( Fixtures.Rope.Rma );
			shader.SetTexture( "g_tColor", (BackendTexture)color );
			shader.SetTexture( "g_tNormal", (BackendTexture)normal );
			shader.SetTexture( "g_tRma", (BackendTexture)rma );
			shader.Set( "g_vTint", [1, 0.8f, 0.6f] );

			using var surface = new Rock { Color = color, Normal = normal, Rma = rma, Tint = new Vector3( 1, 0.8f, 0.6f ) };
			using var raw = new RockRaw { Color = color, Normal = normal, Rma = rma, Tint = new Vector3( 1, 0.8f, 0.6f ) };

			var reference = Draw( backend, shader );
			var fromSurface = Draw( backend, surface );
			var fromRaw = Draw( backend, raw );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
			Assert.AreEqual( 0, backend.DrawTimes.Failed.Count, "Draws failed: " + string.Join( ", ", backend.DrawTimes.Failed.Select( f => $"{f.Key} x{f.Value}" ) ) );
			SaveRgb( reference, "surface-shader" );
			SaveRgb( fromSurface, "surface-surface" );
			SaveRgb( fromRaw, "surface-raw" );
			Assert.IsTrue( Lit( reference ) > Width * Height / 4, "The .shader drew too little to compare" );
			Assert.IsTrue( Mean( reference, fromSurface ) < 0.5, $"surface differs by {Mean( reference, fromSurface ):F3}" );
			Assert.IsTrue( Mean( reference, fromRaw ) < 0.5, $"raw differs by {Mean( reference, fromRaw ):F3}" );

			// The record offset passed on per pixel instead of read per draw (a CPU-driven draw's default) draws the same
			Assert.IsFalse( backend.Surfaces.MaterialOffsetPerPixel, "CPU-driven draws should read their record per draw" );
			backend.Surfaces.MaterialOffsetPerPixel = true;
			var perPixel = Draw( backend, surface );
			backend.Surfaces.MaterialOffsetPerPixel = false;
			Assert.IsTrue( Mean( reference, perPixel ) < 0.5, $"per pixel differs by {Mean( reference, perPixel ):F3}" );

			// A field set from C# rewrites the record: a blue tint is a different picture
			surface.Tint = new Vector3( 0.2f, 0.3f, 1 );
			Assert.IsTrue( Mean( reference, Draw( backend, surface ) ) > 2, "Changing Tint didn't change the picture" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A material of complex's that sets both cloth shading and the metalness texture (Needlestack's gloves) draws as complex
	/// draws it: its rule Allow1( F_CLOTH_SHADING, F_METALNESS_TEXTURE ) keeps cloth, so its colour's alpha isn't metalness and
	/// standard draws it as the same material without them, not black as metal.
	/// </summary>
	[TestMethod]
	public void ClothKeepsComplexsMetalnessTextureOff()
	{
		using var backend = new BackendDevice( Device );
		var errors = new List<string>();
		backend.Surfaces.Error = errors.Add;
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			static MaterialFile Complex( string name, string color, params (string Feature, int Value)[] features ) => new()
			{
				Name = name,
				Shader = "shaders/complex.shader",
				Ints = features.ToDictionary( f => f.Feature, f => f.Value, StringComparer.OrdinalIgnoreCase ),
				Floats = new Dictionary<string, float>(),
				Vectors = new Dictionary<string, float[]>(),
				Textures = new Dictionary<string, string> { ["g_tColor"] = color },
				IntAttributes = new Dictionary<string, int>(),
			};

			// A colour whose alpha is opaque, as the gloves' is: the metalness texture alone then reads it as metal
			string[] colors = ["materials/default/white_vmat_g_tcolor_b051cf30.generated.vtex", "materials/default/default_color_tga_4a03ed87.generated.vtex",
				"materials/default/default_color_tga_380558b.generated.vtex", Fixtures.Rope.Color];
			foreach ( var color in colors.Where( c => backend.Content.Find( c ) is not null ) )
			{
				using var plain = backend.LoadMaterial( $"materials/test_glove_plain_{color.GetHashCode():x}.vmat", Complex( "plain", color ) );
				using var metal = backend.LoadMaterial( $"materials/test_glove_metal_{color.GetHashCode():x}.vmat", Complex( "metal", color, ("F_METALNESS_TEXTURE", 1) ) );
				var fromPlain = Draw( backend, plain );
				if ( Mean( fromPlain, Draw( backend, metal ) ) < 2 ) continue;

				using var gloves = backend.LoadMaterial( $"materials/test_glove_cloth_{color.GetHashCode():x}.vmat", Complex( "gloves", color, ("F_CLOTH_SHADING", 1), ("F_METALNESS_TEXTURE", 1) ) );
				Assert.IsInstanceOfType<SurfaceMaterial>( gloves, "complex draws as standard" );
				var fromGloves = Draw( backend, gloves );
				SaveRgb( fromGloves, "surface-cloth-metalness" );
				Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
				Assert.IsTrue( Mean( fromPlain, fromGloves ) < 0.5, $"with cloth it isn't metal: {Mean( fromPlain, fromGloves ):F3} from the plain material ({color})" );
				return;
			}

			Assert.Inconclusive( "no colour texture with an opaque alpha is built" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A surface that owns its vertex stage (rock_stage.shader, BuildVertex): its vertex input is its own struct's,
	/// read in every pass, with the instance transform; its Varyings' float fields get derivatives and its integer ones
	/// don't; its clip distance is in the depth stage too; it has no skinned passes, and its GPU-driven ones (no lightmapped
	/// form: the CPU-driven one is the same stage) place its vertices with the same stage, clip distances included.
	/// </summary>
	[TestMethod]
	public void VertexStageSurfaceOwnsItsPasses()
	{
		var stage = FreshCompiler().CompileSurface( Path.Combine( Surfaces, "rock_stage.shader" ) );
		Assert.IsNull( stage.GpuDrivenError, stage.GpuDrivenError );
		StringAssert.Contains( stage.Generated, "SurfaceStageVertex( v, transform, vertexId, instanceId )" );
		StringAssert.Contains( stage.Generated, "#define SURFACE_CLIP_DISTANCES 1" );
		StringAssert.Contains( stage.Generated, "dx.Uv = ddx( v.Uv );" );
		Assert.IsFalse( stage.Generated.Contains( "dx.Instance", StringComparison.Ordinal ), "an integer field got a derivative" );

		foreach ( var name in new[] { ShaderPasses.Forward, ShaderPasses.Forward + "AlphaTest", ShaderPasses.Depth, ShaderPasses.DepthAlphaTest } )
		{
			foreach ( var suffix in new[] { "", ShaderPasses.Lightmapped } )
			{
				var pass = stage.Pass( name + suffix );
				Assert.IsNotNull( pass, name + suffix );
				var inputs = pass.Vertex.Inputs.Select( i => i.Semantic + i.SemanticIndex ).ToArray();
				foreach ( var semantic in new[] { "POSITION0", "TEXCOORD13" } ) CollectionAssert.Contains( inputs, semantic, $"{name}{suffix} doesn't read {semantic}" );
				Assert.IsTrue( WritesClipDistance( pass.Vertex.Spirv ), $"{name}{suffix}'s vertex stage writes no clip distance" );
			}

			Assert.IsNull( stage.Pass( name + ShaderPasses.Skinned ), $"{name} has a skinned pass" );
			var gpuDriven = stage.Pass( name + ShaderPasses.GpuDriven );
			Assert.IsNotNull( gpuDriven, $"{name} has no GPU-driven pass" );
			Assert.IsTrue( WritesClipDistance( gpuDriven.Vertex.Spirv ), $"GPU-driven {name}'s vertex stage writes no clip distance" );
			Assert.IsNull( stage.Pass( name + ShaderPasses.GpuDriven + ShaderPasses.Lightmapped ), $"{name} has a lightmapped GPU-driven pass" );
		}

		// The forward vertex stage reads what the surface's vertex input declares, nothing of the engine's VertexInput
		var forward = stage.Pass( ShaderPasses.Forward ).Vertex.Inputs.Select( i => i.Semantic + i.SemanticIndex ).ToArray();
		CollectionAssert.AreEquivalent( new[] { "POSITION0", "NORMAL0", "TEXCOORD0", "TANGENT0", "TEXCOORD13" }, forward, string.Join( ", ", forward ) );

		using var backend = new BackendDevice( Device );
		using var program = new SurfaceProgram( backend, stage );
		Assert.IsTrue( program.Displaces );
		Assert.IsNotNull( program.GpuDrivenPass( false, false, false ) );
		Assert.IsNotNull( program.GpuDrivenPass( true, false, true ), "the lightmapped depth pass falls back to the plain one" );

		// A shaded surface (rock_shaded.shader, Shade) is lit by its own Shade
		var shaded = FreshCompiler().CompileSurface( Path.Combine( Surfaces, "rock_shaded.shader" ) );
		StringAssert.Contains( shaded.Generated, "#define SURFACE_SHADE 1" );
		Assert.IsNull( shaded.GpuDrivenError, shaded.GpuDrivenError );
	}

	/// <summary>
	/// terrain_surface.shader (terrain.shader as a surface that owns its vertex stage) compiles: its vertex stage reads the
	/// meshlet mesh's position alone, every pass clips holes, and the layers sample with the local position's derivatives.
	/// Its GPU-driven passes do the same, the meshlet taken by the instance id as the CPU-driven one takes it, so they read draw
	/// ids (and draw GPU-driven only where a draw is one command).
	/// </summary>
	[TestMethod]
	public void TerrainSurfaceCompiles()
	{
		var terrain = Compiler().CompileSurface( Path.Combine( Core, "shaders", "terrain_surface.shader" ) );
		StringAssert.Contains( terrain.Generated, "dx.LocalPosition = ddx( v.LocalPosition );" );
		foreach ( var name in new[] { ShaderPasses.Forward, ShaderPasses.Depth } )
		{
			var pass = terrain.Pass( name );
			var inputs = pass.Vertex.Inputs.Select( i => i.Semantic + i.SemanticIndex ).ToArray();
			Assert.IsTrue( inputs.Contains( "POSITION0" ) && inputs.All( i => i is "POSITION0" or "TEXCOORD13" ), string.Join( ", ", inputs ) );
			Assert.IsTrue( WritesClipDistance( pass.Vertex.Spirv ), $"{name} doesn't clip holes" );
			Assert.IsTrue( pass.Vertex.Bindings.Any( b => b.Name == "TerrainMeshlets" ), $"{name} doesn't read the meshlets" );

			var gpuDriven = terrain.Pass( name + ShaderPasses.GpuDriven );
			Assert.IsNotNull( gpuDriven, $"{name} has no GPU-driven pass: {terrain.GpuDrivenError}" );
			Assert.IsTrue( WritesClipDistance( gpuDriven.Vertex.Spirv ), $"GPU-driven {name} doesn't clip holes" );
			Assert.IsTrue( gpuDriven.Vertex.Bindings.Any( b => b.Name == "TerrainMeshlets" ), $"GPU-driven {name} doesn't read the meshlets" );
			Assert.IsFalse( gpuDriven.Vertex.Inputs.Any(), "GPU-driven vertices are pulled, not bound" );
			Assert.IsTrue( Borealis.Shaders.SpirvReflection.Read( gpuDriven.Vertex.Spirv ).ReadsDrawIds, $"GPU-driven {name} reads the draw's instance id, less the command's first" );
		}

		Assert.IsNull( terrain.Pass( ShaderPasses.Forward + ShaderPasses.GpuDriven + ShaderPasses.Skinned ), "no skinned pass: its vertices are what it places" );

		// The grid is the D_GRID combo, a specialization constant in both stages
		Assert.IsTrue( terrain.Pass( ShaderPasses.Forward ).Pixel.Specializations.Any( s => s.Attribute == "D_GRID" ) );
	}

	/// <summary>
	/// water_surface.shader (water.shader as a surface that owns its vertex stage and shades itself) compiles: its vertex stage
	/// reads the clipmap mesh's cells and levels, its forward pass lights two-sided ([Lighting( "S_DIFFUSE_TWO_SIDED" )])
	/// and shades itself, and its material takes the .vmat's values by name.
	/// </summary>
	[TestMethod]
	public void WaterSurfaceCompiles()
	{
		var water = Compiler().CompileSurface( Path.Combine( Core, "shaders", "water_surface.shader" ) );
		StringAssert.Contains( water.Generated, "#define S_DIFFUSE_TWO_SIDED 1" );
		StringAssert.Contains( water.Generated, "#define SURFACE_SHADE 1" );
		StringAssert.Contains( water.Generated, "#define SURFACE_BUILD_VERTEX 1" );
		StringAssert.Contains( water.Generated, "dx.Rest = ddx( v.Rest );" );
		// Its GPU-driven stage reads neither id, so it draws GPU-driven in every call
		Assert.IsFalse( Borealis.Shaders.SpirvReflection.Read( water.Pass( ShaderPasses.Forward + ShaderPasses.GpuDriven ).Vertex.Spirv ).ReadsDrawIds, "the water's GPU-driven stage reads no draw ids" );
		var inputs = water.Pass( ShaderPasses.Forward ).Vertex.Inputs.Select( i => i.Semantic + i.SemanticIndex ).ToArray();
		foreach ( var semantic in new[] { "TEXCOORD0", "TEXCOORD1" } ) CollectionAssert.Contains( inputs, semantic, string.Join( ", ", inputs ) );
		Assert.AreEqual( "g_fRoughness", water.Material.Field( "Roughness" ).Source );
		Assert.IsTrue( water.Pass( ShaderPasses.Forward ).Pixel.Bindings.Any( b => b.Name == "RefractionTexture" ) );
	}

	/// <summary>Whether SPIR-V declares the ClipDistance capability (OpCapability 32): a stage that writes clip distances.</summary>
	static bool WritesClipDistance( byte[] spirv )
	{
		for ( int i = 20; i + 8 <= spirv.Length; i += 4 )
		{
			if ( BitConverter.ToUInt32( spirv, i ) == 0x00020011u && BitConverter.ToUInt32( spirv, i + 4 ) == 32u ) return true;
		}

		return false;
	}

	/// <summary>
	/// rock.shader written with a vertex stage of its own (rock_stage.shader: the engine's transform, its uv a Varying read with
	/// its derivatives) and shading itself (rock_shaded.shader: the engine's lighting and fog) draws as rock.shader does; the
	/// vertex stage's clip distance cuts the box below its middle.
	/// </summary>
	[TestMethod]
	public void VertexStageAndShadedSurfacesDrawAsTheSurfaceDoes()
	{
		Compiler();
		using var backend = new BackendDevice( Device ) { TimeDraws = true };
		backend.Surfaces.UseOffline = false;
		backend.Surfaces.AddFolder( Surfaces );
		var errors = new List<string>();
		backend.Surfaces.Error = errors.Add;
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			var color = backend.LoadTexture( Fixtures.Rope.Color );
			var normal = backend.LoadTexture( Fixtures.Rope.Normal );
			var rma = backend.LoadTexture( Fixtures.Rope.Rma );
			var tint = new Vector3( 1, 0.8f, 0.6f );
			using var surface = new Rock { Color = color, Normal = normal, Rma = rma, Tint = tint };
			using var stage = new RockStage { Color = color, Normal = normal, Rma = rma, Tint = tint };
			using var shaded = new RockShaded { Color = color, Normal = normal, Rma = rma, Tint = tint };

			var reference = Draw( backend, surface );
			var fromStage = Draw( backend, stage );
			var fromShaded = Draw( backend, shaded );
			stage.ClipHeight = 0;
			var clipped = Draw( backend, stage );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
			Assert.AreEqual( 0, backend.DrawTimes.Failed.Count, "Draws failed: " + string.Join( ", ", backend.DrawTimes.Failed.Select( f => $"{f.Key} x{f.Value}" ) ) );
			SaveRgb( reference, "stage-surface" );
			SaveRgb( fromStage, "stage-stage" );
			SaveRgb( fromShaded, "stage-shaded" );
			SaveRgb( clipped, "stage-clipped" );
			Assert.IsTrue( Lit( reference ) > Width * Height / 4, "The surface drew too little to compare" );

			// Lavapipe picks the rope's mips a little differently for a uv read as a varying (its fine stripes up to 22 of 255
			// apart, under 1 on average): looser there
			var same = Device.Adapter.Software ? 1.5 : 0.5;
			Assert.IsTrue( Mean( reference, fromStage ) < same, $"the own vertex stage differs by {Mean( reference, fromStage ):F3}" );
			Assert.IsTrue( Mean( reference, fromShaded ) < same, $"the shaded surface differs by {Mean( reference, fromShaded ):F3}" );
			Assert.IsTrue( Mean( reference, clipped ) > 2, $"the clip distance cut nothing: {Mean( reference, clipped ):F3} from the whole box" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A surface with its own <c>Shade</c> hook that sets <c>o.ScreenReflections = false</c> (or <c>o.Specular = false</c>)
	/// before calling <c>lighting.LightMaterial( o )</c> suppresses screen-space reflections (and specular) just as an
	/// <c>Evaluate</c>-only surface does through <c>SurfaceShadeCombiner</c>.
	/// </summary>
	[TestMethod]
	public void ShadedSurfaceRespectsScreenReflectionsAndSpecularFlags()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-surface-shade-ssr-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		using var backend = new BackendDevice( Device ) { TimeDraws = true };
		backend.Surfaces.UseOffline = false;
		backend.Surfaces.CacheFolder = Path.Combine( folder, "cache" );
		backend.Surfaces.AddFolder( folder );
		var errors = new List<string>();
		backend.Surfaces.Error = errors.Add;
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );

		TextureHandle ssrTexture = default;
		BufferHandle pipelineTextures = default;
		try
		{
			File.WriteAllText( Path.Combine( folder, "eval_ssr.shader" ), """
				import sbox.surface.v1;

				public struct EvalSsr : ISurface
				{
					bool UseScreenReflections = true;
					bool UseSpecular = true;

					public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
					{
						o.Albedo = float3( 0.05, 0.05, 0.05 );
						o.Roughness = 0.05;
						o.Metalness = 0;
						o.ScreenReflections = UseScreenReflections;
						o.Specular = UseSpecular;
					}
				}
				""" );
			File.WriteAllText( Path.Combine( folder, "shade_ssr.shader" ), """
				import sbox.surface.v1;

				public struct ShadeSsr : ISurface
				{
					bool UseScreenReflections = true;
					bool UseSpecular = true;

					public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
					{
						o.Albedo = float3( 0.05, 0.05, 0.05 );
						o.Roughness = 0.05;
						o.Metalness = 0;
						o.ScreenReflections = UseScreenReflections;
						o.Specular = UseSpecular;
					}

					public float4 Shade<L : ISurfaceLighting>( SurfaceInput i, L lighting, inout SurfaceOutput o )
					{
						Evaluate( i, o );
						return float4( lighting.LightMaterial( o ).Color( o ), o.Opacity );
					}
				}
				""" );

			backend.Surfaces.Convert( "shaders/eval_ssr.shader", "eval_ssr.shader" );
			backend.Surfaces.Convert( "shaders/shade_ssr.shader", "shade_ssr.shader" );

			// When core textures aren't built in the checkout, the BRDF LUT placeholder is black, which zeroes out
			// CalcBRDFReflectionFactor; fill the placeholder so SSR reflects regardless of core .vtex_c presence.
			if ( backend.Content.Find( "textures/dev/ggx_integrate_brdf_lut_schlick.vtex" ) is null )
				backend.Clear( backend.LoadTexture( "textures/dev/ggx_integrate_brdf_lut_schlick.vtex" ), Color.White );

			// Bind a bright green texture to PipelineTextureSlotSSR (slot 1) so DynamicReflections::IsEnabled() is true.
			ssrTexture = Device.CreateTexture( TextureInfo.Texture2D( 4, 4, Format.RGBA16Float, name: "SSR test" ) with { Usage = TextureUsage.Sampled | TextureUsage.ColorTarget } );
			var init = Device.BeginCommandList( QueueType.Graphics, "Clear SSR test" );
			init.Barrier( TextureBarrier.Transition( ssrTexture, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
			init.BeginRendering( [ColorTarget.Of( ssrTexture, new Vector4( 0, 8, 0, 1 ) )] );
			init.EndRendering();
			init.Barrier( TextureBarrier.Transition( ssrTexture, ImageLayout.ColorTarget, ImageLayout.ShaderRead, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite, PipelineStage.FragmentShader, MemoryAccess.ShaderRead ) );
			Device.Wait( Device.Submit( init ) );

			pipelineTextures = Device.CreateBuffer( new BufferInfo { Size = 16, Usage = BufferUsage.Storage, Name = "SSR test pipeline textures" } );
			Device.WriteBuffer<uint>( pipelineTextures, [0u, (uint)Device.BindlessIndex( ssrTexture ), 0u, 0u] );
			Device.SetBindlessBuffer( ShaderAbi.BindlessPipelineTextures, pipelineTextures );

			static MaterialFile FlagsMaterial( string name, string shader, int screenReflections, int specular ) => new()
			{
				Name = name,
				Shader = shader,
				Ints = new Dictionary<string, int>
				{
					["UseScreenReflections"] = screenReflections,
					["UseSpecular"] = specular,
				},
				Floats = new Dictionary<string, float>(),
				Vectors = new Dictionary<string, float[]>(),
				Textures = new Dictionary<string, string>(),
				IntAttributes = new Dictionary<string, int>(),
			};

			using var evalSsrOn = backend.LoadMaterial( "materials/test_eval_ssr_on.vmat", FlagsMaterial( "eval_ssr_on", "shaders/eval_ssr.shader", 1, 1 ) );
			using var evalSsrOff = backend.LoadMaterial( "materials/test_eval_ssr_off.vmat", FlagsMaterial( "eval_ssr_off", "shaders/eval_ssr.shader", 0, 1 ) );
			using var evalSpecOff = backend.LoadMaterial( "materials/test_eval_spec_off.vmat", FlagsMaterial( "eval_spec_off", "shaders/eval_ssr.shader", 1, 0 ) );
			using var shadeSsrOn = backend.LoadMaterial( "materials/test_shade_ssr_on.vmat", FlagsMaterial( "shade_ssr_on", "shaders/shade_ssr.shader", 1, 1 ) );
			using var shadeSsrOff = backend.LoadMaterial( "materials/test_shade_ssr_off.vmat", FlagsMaterial( "shade_ssr_off", "shaders/shade_ssr.shader", 0, 1 ) );
			using var shadeSpecOff = backend.LoadMaterial( "materials/test_shade_spec_off.vmat", FlagsMaterial( "shade_spec_off", "shaders/shade_ssr.shader", 1, 0 ) );

			var stages = new ScreenSpaceEffectsStages();
			var fromEvalOn = Draw( backend, evalSsrOn, stages: stages );
			var fromEvalOff = Draw( backend, evalSsrOff, stages: stages );
			var fromEvalSpecOff = Draw( backend, evalSpecOff, stages: stages );
			var fromShadeOn = Draw( backend, shadeSsrOn, stages: stages );
			var fromShadeOff = Draw( backend, shadeSsrOff, stages: stages );
			var fromShadeSpecOff = Draw( backend, shadeSpecOff, stages: stages );

			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
			Assert.AreEqual( 0, backend.DrawTimes.Failed.Count, "Draws failed: " + string.Join( ", ", backend.DrawTimes.Failed.Select( f => $"{f.Key} x{f.Value}" ) ) );

			var same = Device.Adapter.Software ? 1.5 : 0.5;
			Assert.IsTrue( Mean( fromEvalOn, fromEvalOff ) > 5, $"Evaluate path did not show SSR difference ({Mean( fromEvalOn, fromEvalOff ):F3})" );
			Assert.IsTrue( Mean( fromShadeOn, fromShadeOff ) > 5, $"Shade path ignored ScreenReflections = false ({Mean( fromShadeOn, fromShadeOff ):F3})" );
			Assert.IsTrue( Mean( fromEvalOn, fromShadeOn ) < same, $"Shade with ScreenReflections = true differs from Evaluate by {Mean( fromEvalOn, fromShadeOn ):F3}" );
			Assert.IsTrue( Mean( fromEvalOff, fromShadeOff ) < same, $"Shade with ScreenReflections = false differs from Evaluate by {Mean( fromEvalOff, fromShadeOff ):F3}" );
			Assert.IsTrue( Mean( fromEvalSpecOff, fromShadeSpecOff ) < same, $"Shade with Specular = false differs from Evaluate by {Mean( fromEvalSpecOff, fromShadeSpecOff ):F3}" );
			Assert.IsTrue( Mean( fromShadeOn, fromShadeSpecOff ) > 5, $"Shade path ignored Specular = false ({Mean( fromShadeOn, fromShadeSpecOff ):F3})" );
		}
		finally
		{
			Device.WaitIdle();
			Device.SetBindlessBuffer( ShaderAbi.BindlessPipelineTextures, backend.Defaults.Storage );
			if ( pipelineTextures.IsValid ) Device.Destroy( pipelineTextures );
			if ( ssrTexture.IsValid ) Device.Destroy( ssrTexture );
			RenderHost.Current = previousHost;
			try { Directory.Delete( folder, true ); }
			catch { }
		}
	}

	/// <summary>
	/// The converter turns a .shader of the final combiner shape (simple.shader, kept under Data: the standard processing,
	/// lit by the final combiner) into a combiner surface with its features as fields, colour-alpha occlusion included;
	/// shaders that do more than that shape stay as they are. simple's materials load as standard's surface by default.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void ConverterTurnsStandardCombinerShadersIntoSurfaces()
	{
		var compiler = Compiler();
		var shaders = Path.Combine( Core, "shaders" );
		string Convert( string name, out IReadOnlyList<string> notes )
		{
			// static_overlay.shader, generic.shader and simple.shader are gone (surfaces stand in alone): the test keeps copies
			var data = Path.Combine( AppContext.BaseDirectory, "Data", name + ".shader" );
			var result = ShaderConverter.Convert( File.ReadAllText( File.Exists( data ) ? data : Path.Combine( shaders, name + ".shader" ) ), name );
			notes = result.Notes;
			return result.Source;
		}

		// Shaders that do more than the standard processing: their notes say why
		Assert.IsNull( Convert( "static_overlay", out var notes ), "static_overlay converted" );
		StringAssert.Contains( notes[0], "MainPs works on" );
		Assert.IsNull( Convert( "generic", out notes ), "generic converted" );
		StringAssert.Contains( notes[0], "FinalCombiner" );

		var folder = Path.Combine( Path.GetTempPath(), "borealis-surface-combiner-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		var previousHost = RenderHost.Current;
		try
		{
			var source = Convert( "simple", out notes );
			Assert.IsNotNull( source, string.Join( "; ", notes ) );
			Assert.IsFalse( source.Contains( "[Legacy", StringComparison.Ordinal ), "the header says it's converted" );
			File.WriteAllText( Path.Combine( folder, "simple.shader" ), source );
			var compiled = compiler.CompileSurface( Path.Combine( folder, "simple.shader" ) );
			Assert.AreEqual( SurfaceHooks.None, compiled.Hooks );
			foreach ( var field in new[] { "UseMetalnessTexture", "UseAmbientOcclusionTexture", "Metalness", "MetalnessMap", "AmbientOcclusion", "Color", "Normal" } )
				Assert.IsNotNull( compiled.Material.Field( field ), field );

			// simple.shader doesn't do these: no fields for them
			Assert.IsNull( compiled.Material.Field( "TintMask" ) );
			Assert.IsNull( compiled.Material.Field( "AlphaTestReference" ) );

			// Its render state: opaque, back faces drawn with F_RENDER_BACKFACES (the standard processing's S_RENDER_BACKFACES)
			Assert.IsFalse( source.Contains( "[Legacy", StringComparison.Ordinal ), "the header says it's converted" );
			StringAssert.Contains( source, "Source( \"F_RENDER_BACKFACES\" ), RenderState( \"TwoSided: true\" )" );
			Assert.AreEqual( SurfaceRenderDefaults.None, compiled.Material.RenderState );

			// By default simple's and complex's materials load as standard's surface (they're its names)
			using var defaults = new BackendDevice( Device );
			RenderHost.Current = new BackendRenderHost( defaults );
			Assert.IsTrue( defaults.Surfaces.ConvertShaders );
			Assert.IsInstanceOfType<SurfaceMaterial>( ((GpuDevice)defaults).LoadMaterial( "materials/dev/simple/floor_simple_128.vmat" ), "simple isn't a surface by default" );
			Assert.IsInstanceOfType<SurfaceMaterial>( ((GpuDevice)defaults).LoadMaterial( "materials/default.vmat" ), "complex isn't a surface by default" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// standard takes complex, simple and generic materials, each with its shader's packing (the engine's own name standard,
	/// complex's), and a pipeline specialised for a material's features (its [Specialize] fields as constants) draws what the
	/// unspecialised one does.
	/// </summary>
	[TestMethod]
	public void StandardSurfaceSpecializesForItsMaterials()
	{
		var compiled = Compiler().CompileSurface( Path.Combine( Core, "shaders", "standard.shader" ) );
		Assert.AreEqual( "UseUnlit", string.Join( ", ", compiled.Material.Features.Select( f => f.Name ) ), "only [Specialize] fields are specialised for" );
		StringAssert.Contains( compiled.Generated, "SurfaceSpecialize( m );" );

		// Materials an older engine compiled for simple or generic keep their packing
		foreach ( var (shaderName, expected) in new[] { ("shaders/standard.shader", 0), ("shaders/complex.shader", 0), ("shaders/simple.shader", 1), ("shaders/generic.shader", 2) } )
		{
			var file = new Borealis.Source2.Materials.MaterialFile { Name = "packing", Shader = shaderName, Ints = new Dictionary<string, int>(), Floats = new Dictionary<string, float>(), Vectors = new Dictionary<string, float[]>(), Textures = new Dictionary<string, string>(), IntAttributes = new Dictionary<string, int>() };
			using var made = ConvertedMaterial.Create( compiled, file, "packing", _ => null );
			var bytes = new byte[made.RecordSize];
			made.WriteRecord( bytes, ( _, _ ) => 0 );
			Assert.AreEqual( expected, BitConverter.ToInt32( bytes, compiled.Material.Field( "Packing" ).Offset ), shaderName );
		}

		var previousHost = RenderHost.Current;
		try
		{
			byte[] DrawMaterial( string path, bool specialize, out SurfaceMaterial loaded, out int specialized )
			{
				using var backend = new BackendDevice( Device );
				var errors = new List<string>();
				backend.Surfaces.Error = errors.Add;
				backend.Surfaces.SpecializeFeatures = specialize;
				backend.Surfaces.SpecializeInBackground = false;
				RenderHost.Current = new BackendRenderHost( backend );
				var material = ((GpuDevice)backend).LoadMaterial( path );
				if ( material is not SurfaceMaterial ) Missing.Content( $"{path} isn't compiled, or isn't a surface" );
				loaded = (SurfaceMaterial)material;
				var picture = Draw( backend, loaded );
				specialized = loaded.Program?.Specialized.Made ?? 0;
				Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
				return picture;
			}

			foreach ( var (path, packing) in new[] { ("materials/default.vmat", 0), ("materials/dev/simple/floor_simple_128.vmat", 0), ("materials/dev/primary_blue.vmat", 0), ("materials/dev/sky_helper.vmat", 0) } )
			{
				var plain = DrawMaterial( path, false, out _, out var none );
				var specialized = DrawMaterial( path, true, out var material, out var made );
				StringAssert.EndsWith( material.Shader, "standard.shader", path );
				var record = new byte[material.RecordSize];
				material.WriteRecord( record, ( _, _ ) => 0 );
				Assert.AreEqual( packing, BitConverter.ToInt32( record, material.Program.Compiled.Material.Field( "Packing" ).Offset ), $"{path}: packing" );
				Assert.AreEqual( 0, none, $"{path}: specialised with specialization off" );
				Assert.IsTrue( made > 0, $"{path}: no specialised pipeline" );
				var name = Path.GetFileNameWithoutExtension( path );
				SaveRgb( plain, $"standard-{name}-plain" );
				SaveRgb( specialized, $"standard-{name}-specialized" );
				Assert.IsTrue( Mean( plain, specialized ) < 0.05, $"{path}: specialised differs by {Mean( plain, specialized ):F3}" );
			}
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A material's specialised pipeline, made on a worker, waits while it's held (by default: while a pipeline a draw skips
	/// is pending, <c>SurfaceShaders.SpecializeSlots</c>), the unspecialised one drawing meanwhile, and is made once it isn't.
	/// </summary>
	[TestMethod]
	public void SpecializedPipelinesWaitWhileHeld()
	{
		var previousHost = RenderHost.Current;
		try
		{
			using var backend = new BackendDevice( Device );
			var errors = new List<string>();
			backend.Surfaces.Error = errors.Add;
			backend.Surfaces.SpecializeFeatures = true;
			backend.Surfaces.SpecializeInBackground = true;
			var held = 1;
			backend.Surfaces.SpecializeHeld = () => System.Threading.Volatile.Read( ref held ) == 1;
			RenderHost.Current = new BackendRenderHost( backend );
			if ( ((GpuDevice)backend).LoadMaterial( "materials/default.vmat" ) is not SurfaceMaterial material )
			{
				Missing.Content( "default.vmat isn't compiled, or isn't a surface" );
				return;
			}

			// Its program compiled first, so the draw asks for the specialised pipeline
			Draw( backend, material );
			Assert.IsTrue( backend.Surfaces.WaitForCompiles( TimeSpan.FromSeconds( 120 ) ), "compiled" );
			Draw( backend, material );
			System.Threading.Thread.Sleep( 300 );
			var program = material.Program;
			Assert.IsNotNull( program, "a surface program" );
			Assert.AreEqual( 0, program.Specialized.Made, "made while held" );
			Assert.IsTrue( program.Specialized.Building > 0, "a specialised pipeline asked for" );

			System.Threading.Volatile.Write( ref held, 0 );
			var deadline = Environment.TickCount64 + 60_000;
			while ( program.Specialized.Building > 0 && Environment.TickCount64 < deadline ) System.Threading.Thread.Sleep( 10 );
			Assert.IsTrue( program.Specialized.Made > 0, "made once no longer held" );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A material's specialised pipeline is made on a worker even when nothing holds it: never on the thread whose draw asked
	/// for it, which records a frame (and holds the program's pipelines while it asks).
	/// </summary>
	[TestMethod]
	public void SpecializedPipelinesAreNeverMadeWhereTheyAreAskedFor()
	{
		var previousHost = RenderHost.Current;
		try
		{
			using var backend = new BackendDevice( Device );
			var errors = new List<string>();
			backend.Surfaces.Error = errors.Add;
			backend.Surfaces.SpecializeFeatures = true;
			backend.Surfaces.SpecializeInBackground = true;
			var drawing = Environment.CurrentManagedThreadId;
			var onDrawingThread = 0;
			backend.Surfaces.SpecializeHeld = () =>
			{
				if ( Environment.CurrentManagedThreadId == drawing ) System.Threading.Interlocked.Increment( ref onDrawingThread );
				return false;
			};
			RenderHost.Current = new BackendRenderHost( backend );
			if ( ((GpuDevice)backend).LoadMaterial( "materials/default.vmat" ) is not SurfaceMaterial material )
			{
				Missing.Content( "default.vmat isn't compiled, or isn't a surface" );
				return;
			}

			// Its program compiled first, so the draw asks for the specialised pipeline
			Draw( backend, material );
			Assert.IsTrue( backend.Surfaces.WaitForCompiles( TimeSpan.FromSeconds( 120 ) ), "compiled" );
			Draw( backend, material );
			var program = material.Program;
			Assert.IsNotNull( program, "a surface program" );
			var deadline = Environment.TickCount64 + 60_000;
			while ( program.Specialized.Building > 0 && Environment.TickCount64 < deadline ) System.Threading.Thread.Sleep( 10 );
			Assert.IsTrue( program.Specialized.Made > 0, "a specialised pipeline made" );
			Assert.AreEqual( 0, onDrawingThread, "made on the thread that drew" );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A water_simple material loads as its surface (water_simple has no .shader: the surface is the whole shader), its
	/// fields from the material's values whatever vfx prefix they carry (<c>g_fRoughness</c> for <c>Roughness</c>).
	/// </summary>
	[TestMethod]
	public void SurfaceAloneLoadsItsMaterialsValues()
	{
		using var backend = new BackendDevice( Device );
		var errors = new List<string>();
		backend.Surfaces.Error = errors.Add;
		if ( ((GpuDevice)backend).LoadMaterial( "materials/water/water_canal.vmat" ) is not SurfaceMaterial material )
		{
			Missing.Content( "water_canal.vmat isn't compiled, or isn't a surface" );
			return;
		}

		StringAssert.EndsWith( material.Shader, "water_simple.shader" );
		var compiled = backend.Surfaces.Layout( material.Shader );
		var record = new byte[material.RecordSize];
		material.WriteRecord( record, ( _, _ ) => 0 );
		float Value( string field ) => BitConverter.ToSingle( record, compiled.Material.Field( field ).Offset );
		Assert.AreEqual( 0.014f, Value( "Roughness" ), 1e-4f, "g_fRoughness" );
		Assert.AreEqual( 0.764f, Value( "Metalness" ), 1e-4f, "g_fMetalness" );
		Assert.AreEqual( 1f, Value( "AmbientOcclusion" ), 1e-4f, "g_fAmbientOcclusion" );
		Assert.AreEqual( 0.13f, Value( "NormalScale" ), 1e-4f, "NormalScale" );
		Assert.IsNull( material.Fallback, "no .shader to fall back to" );

		// Material.FromShader of a surface alone is the surface with its defaults (the terrain material preview's)
		var preview = backend.MaterialFromShader( "shaders/terrain_preview.shader" ) as SurfaceMaterial;
		Assert.IsNotNull( preview, "terrain_preview from its shader" );
		StringAssert.EndsWith( preview.Shader, "terrain_preview.shader" );
		Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
	}

	/// <summary>
	/// Surfaces bind the frame's view set themselves: with enough draws, layers record on command lists of their own, a
	/// surface is the first draw of its list, and without the view set it would light and fog as no view does. They draw
	/// what the same frame recorded on one list draws.
	/// </summary>
	[TestMethod]
	public void SurfacesBindTheViewSetOnTheirOwnLists()
	{
		Compiler();
		var previousHost = RenderHost.Current;
		try
		{
			// The reference records on one list, where the frame's first draws bind the view set for the surface
			byte[] DrawMaterial( string path, bool parallel, out GpuMaterial loaded )
			{
				// Drawn the CPU-driven way, so opaque draws record on the worker segments' lists
				using var backend = new BackendDevice( Device ) { GpuDriven = false };
				RenderHost.Current = new BackendRenderHost( backend );
				loaded = ((GpuDevice)backend).LoadMaterial( path );
				return Draw( backend, loaded, boxes: 144, parallel: parallel );
			}

			foreach ( var path in new[] { "materials/dev/primary_white_trans.vmat", "materials/dev/gray_25.vmat" } )
			{
				if ( ContentFiles.FindGame().Find( path ) is null ) Missing.Content( $"{path} isn't compiled" );
				var reference = DrawMaterial( path, false, out var serial );
				var converted = DrawMaterial( path, true, out var surface );
				Assert.IsInstanceOfType<SurfaceMaterial>( surface, $"{path} isn't a surface by default" );
				var name = Path.GetFileNameWithoutExtension( path );
				SaveRgb( reference, $"viewset-{name}-one-list" );
				SaveRgb( converted, $"viewset-{name}-own-lists" );
				Assert.IsTrue( Mean( reference, converted ) < 0.5, $"{path}: on its own lists the surface differs by {Mean( reference, converted ):F3}" );
			}
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A surface's render state: the struct's attributes are every material's defaults, [RenderState] fields change them
	/// per material (in field order), the generated class carries both, and a material resolves its state from its record.
	/// </summary>
	[TestMethod]
	public void SurfacesDeclareTheirRenderState()
	{
		var folder = Fixtures.Folder( "surface-state" );
		try
		{
			var path = Path.Combine( folder, "decal_state.shader" );
			File.WriteAllText( path, "import sbox.surface.v1;\n[NoDepthWrite, DepthBias( 250, 0.5 )]\npublic struct DecalState : ISurface\n{\n"
				+ "\t[Blend] int Blending;\n"
				+ "\t[Feature, Blend( BlendMode.Alpha )] bool Translucent;\n"
				+ "\t[BlendMap( BlendMode.Opaque, BlendMode.Alpha, BlendMode.Opaque, BlendMode.Mod2x ), AlphaTestMap( false, false, true )] int Mode;\n"
				+ "\t[TwoSided] bool Sides;\n"
				+ "\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o ) {}\n}\n" );
			var compiled = Compiler().CompileSurface( path );
			var layout = compiled.Material;
			Assert.AreEqual( new SurfaceRenderDefaults( SurfaceBlend.Opaque, false, true, 250, 0.5f, false, false ), layout.RenderState );
			Assert.AreEqual( 5, layout.States().Fields.Count );

			SurfaceRenderState Resolve( int translucent, int mode, int sides, int blending )
			{
				var record = new byte[layout.Size];
				BitConverter.TryWriteBytes( record.AsSpan( layout.Field( "Translucent" ).Offset ), translucent );
				BitConverter.TryWriteBytes( record.AsSpan( layout.Field( "Mode" ).Offset ), mode );
				BitConverter.TryWriteBytes( record.AsSpan( layout.Field( "Sides" ).Offset ), sides );
				BitConverter.TryWriteBytes( record.AsSpan( layout.Field( "Blending" ).Offset ), blending );
				return layout.States().Resolve( record );
			}

			Assert.AreEqual( new SurfaceRenderState( SurfaceBlend.Opaque, false, true, 250, 0.5f, false, false ), Resolve( 0, 0, 0, 0 ) );
			Assert.AreEqual( SurfaceBlend.Alpha, Resolve( 1, 9, 0, 0 ).Blend );
			Assert.AreEqual( SurfaceBlend.Opaque, Resolve( 1, 0, 0, 0 ).Blend, "later fields win, a by-value list in every value it lists" );
			Assert.AreEqual( SurfaceBlend.Mod2x, Resolve( 1, 3, 0, 0 ).Blend );
			Assert.IsTrue( Resolve( 0, 2, 0, 0 ) is { Blend: SurfaceBlend.Opaque, AlphaTest: true } );
			Assert.IsTrue( Resolve( 0, 9, 1, 0 ) is { Blend: SurfaceBlend.Opaque, TwoSided: true }, "values past the list leave the state" );
			Assert.AreEqual( SurfaceBlend.Additive, Resolve( 0, 9, 0, (int)SurfaceBlend.Additive ).Blend );
			Assert.AreEqual( SurfaceBlend.Alpha, Resolve( 1, 9, 0, (int)SurfaceBlend.Additive ).Blend, "fields apply in order" );

			// The generated class carries the state and types a blend-mode field as one
			var source = MaterialClassWriter.Write( compiled, "Test" );
			StringAssert.Contains( source, "RenderStates = new( new global::Borealis.Slang.SurfaceRenderDefaults( global::Borealis.Slang.SurfaceBlend.Opaque, false, true, 250.0f, 0.5f, false, false )" );
			StringAssert.Contains( source, ", RenderStates )" );
			StringAssert.Contains( source, "public global::Borealis.Slang.SurfaceBlend Blending {" );

			// A material resolves its state from its record, and a blended one is translucent
			using var backend = new BackendDevice( Device );
			backend.Surfaces.UseOffline = false; // This fixture writes source only.
			var material = (SurfaceMaterial)backend.Surfaces.CreateMaterial( path, null, new Dictionary<string, float[]> { ["F_TRANSLUCENT"] = [1], ["Mode"] = [9] } );
			Assert.IsTrue( material.RenderState is { Blend: SurfaceBlend.Alpha, DepthWrite: false } );
			Assert.IsTrue( material.IsTranslucent );

			// A misspelt state is a compile error
			File.WriteAllText( path, File.ReadAllText( path ).Replace( "BlendMode.Alpha )] bool", "BlendMode.Alpah )] bool" ) );
			Assert.ThrowsException<ShaderCompileException>( () => Compiler().CompileSurface( path ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// glass.shader: every glass material draws in the translucent layer whatever its quality, as glass.shader defines
	/// S_TRANSLUCENT itself: refractive glass unblended, simple glass blended by opacity, layered glass premultiplied, all
	/// writing depth as glass.shader does; its depth and shadows dithered by an opacity of its own (IShadowSurface). Its
	/// forward pass reads the frame-buffer copy, the depth chain and the BRDF lookup by attribute; a surface that doesn't
	/// read the view inputs (complex) doesn't bind the copy.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void GlassDrawsTranslucentFromTheFrameBufferCopy()
	{
		var glass = Compiler().CompileSurface( Path.Combine( Core, "shaders", "glass.shader" ) );
		var layout = glass.Material;
		Assert.AreEqual( true, layout.RenderState.DepthWrite );

		SurfaceRenderState Resolve( int quality )
		{
			var record = new byte[layout.Size];
			BitConverter.TryWriteBytes( record.AsSpan( layout.Field( "Quality" ).Offset ), quality );
			return layout.States().Resolve( record );
		}

		Assert.IsTrue( Resolve( 0 ) is { Blend: SurfaceBlend.Opaque, Translucent: true, DepthWrite: true, DrawsTranslucent: true } );
		Assert.IsTrue( Resolve( 1 ) is { Blend: SurfaceBlend.Alpha, DepthWrite: true, DrawsTranslucent: true } );
		Assert.IsTrue( Resolve( 2 ) is { Blend: SurfaceBlend.Premultiplied, DrawsTranslucent: true } );

		var forward = glass.Pass( ShaderPasses.Forward + "Translucent" ).Pixel;
		foreach ( var name in new[] { "FrameBufferCopyTexture", "DepthChainDownsample", "BRDFLookup" } )
			Assert.IsTrue( forward.Bindings.Any( b => b.Name == name ), name );
		Assert.IsNotNull( glass.Pass( ShaderPasses.Forward + "Translucent" + ShaderPasses.GpuDriven ), glass.GpuDrivenError );
		foreach ( var suffix in new[] { "", ShaderPasses.Lightmapped, ShaderPasses.Skinned } )
			Assert.IsTrue( glass.Pass( ShaderPasses.Depth + "Translucent" + suffix ) is { Pixel: { } dithered } && dithered.Bindings.Any( b => b.Name == "BRDFLookup" ), suffix );

		var complex = Compiler().CompileSurface( Path.Combine( Core, "shaders", "standard.shader" ) ).Pass( ShaderPasses.Forward ).Pixel;
		Assert.IsFalse( complex.Bindings.Any( b => b.Name == "FrameBufferCopyTexture" ), string.Join( ", ", complex.Bindings.Select( b => b.Name ) ) );

		// A glass material is translucent without F_TRANSLUCENT
		using var backend = new BackendDevice( Device );
		var material = (SurfaceMaterial)backend.Surfaces.CreateMaterial( Path.Combine( Core, "shaders", "glass.shader" ), null, new Dictionary<string, float[]>() );
		Assert.IsTrue( material.IsTranslucent );
		Assert.IsTrue( material.RenderState is { Blend: SurfaceBlend.Opaque, Translucent: true } );
	}

	/// <summary>
	/// A mode a shader leaves to another (<c>Depth( "depth_only.shader" )</c>, as a package shader with only VrForward has)
	/// draws with the material's features carried over by name, as native's: an alpha-tested material's depth is
	/// depth_only's alpha-tested variant, whose pixel shader cuts the depth where the colour pass clips (Jumper's plant
	/// leaves left their quads' depth in the prepass without it); one that doesn't alpha test has no cut.
	/// </summary>
	[TestMethod]
	public void ModeFallbacksTakeTheMaterialsFeatures()
	{
		using var backend = new BackendDevice( Device );
		var library = backend.Shaders;
		Assert.IsNotNull( library.Load( "shaders/depth_only.shader" ), "no depth_only.shader" );

		var leaves = ShaderFile.FromModule( "leaves",
			[new ShaderMode { Name = "VrForward", Fallback = "", Settings = [] }, new ShaderMode { Name = "Depth", Fallback = "depth_only.shader", Settings = [] }],
			[new ShaderCombo { Name = "F_TEXTURE_FILTERING", Min = 0, Max = 4, FeatureIndex = 0, Strings = [] }, new ShaderCombo { Name = "F_ALPHA_TEST", Min = 0, Max = 1, FeatureIndex = 1, Strings = [] }],
			[] );

		ShaderVariant DepthVariant( int alphaTest )
		{
			var until = DateTime.UtcNow + TimeSpan.FromSeconds( 120 );
			while ( true )
			{
				var variant = library.Variant( leaves, "Depth", [0, alphaTest], null, null, false, out var pending );
				if ( !pending || DateTime.UtcNow > until ) return variant;
				System.Threading.Thread.Sleep( 100 );
			}
		}

		var cut = DepthVariant( 1 );
		Assert.IsNotNull( cut, "no depth variant" );
		Assert.IsTrue( cut.Pixel?.Reflection is { Discards: true }, "an alpha-tested material's fallback depth doesn't cut" );
		Assert.IsFalse( DepthVariant( 0 )?.Pixel?.Reflection is { Discards: true }, "an opaque material's fallback depth cuts" );
	}

	/// <summary>
	/// A translucency feature a material's shader declares but never reads doesn't make it blend, as on native: blendable.shader
	/// had common/features.hlsl's <c>F_ADDITIVE_BLEND</c> and no combo following it, so a blendable material that kept the
	/// value from another shader (Unicycle Frenzy's start pad trim) was opaque there, and package shaders still declare it so.
	/// Such a material is opaque and converts to a surface that doesn't read the feature; one whose shader's static combo
	/// follows the feature (<c>S_ADDITIVE_BLEND</c>) still blends.
	/// </summary>
	[TestMethod]
	public void TranslucencyFeaturesTheShaderDoesntReadDontBlend()
	{
		static MaterialFile MaterialOf( string shader, Dictionary<string, int> ints ) => new()
		{
			Name = "trim",
			Shader = shader,
			Ints = ints,
			Floats = new Dictionary<string, float>(),
			Vectors = new Dictionary<string, float[]>(),
			Textures = new Dictionary<string, string>(),
			IntAttributes = new Dictionary<string, int>(),
		};

		// F_MULTIBLEND picks code; F_ADDITIVE_BLEND only where the shader has S_ADDITIVE_BLEND
		static ShaderFile Described( bool readsAdditive )
		{
			ShaderCombo[] features = [new() { Name = "F_MULTIBLEND", Min = 0, Max = 3, FeatureIndex = 0, Strings = [] }, new() { Name = "F_ADDITIVE_BLEND", Min = 0, Max = 1, FeatureIndex = 1, Strings = [] }];
			var statics = new List<ShaderCombo> { new() { Name = "S_MULTIBLEND", Min = 0, Max = 3, FeatureIndex = 0, Strings = [] } };
			if ( readsAdditive ) statics.Add( new() { Name = "S_ADDITIVE_BLEND", Min = 0, Max = 1, FeatureIndex = 1, Strings = [] } );
			return ShaderFile.FromModule( readsAdditive ? "reads" : "declares", [new ShaderMode { Name = "Forward", Fallback = "", Settings = [] }], features,
				[(ShaderProgramType.Vertex, [], []), (ShaderProgramType.Pixel, [.. statics], [])] );
		}

		var declares = Described( false );
		var reads = Described( true );
		Assert.IsTrue( declares.FeatureIndex( "F_ADDITIVE_BLEND" ) >= 0 );
		Assert.IsFalse( declares.FeatureSelectsCode( declares.FeatureIndex( "F_ADDITIVE_BLEND" ) ) );
		Assert.IsTrue( declares.FeatureSelectsCode( declares.FeatureIndex( "F_MULTIBLEND" ) ) );
		Assert.IsTrue( reads.FeatureSelectsCode( reads.FeatureIndex( "F_ADDITIVE_BLEND" ) ) );

		var trim = MaterialOf( "shaders/blendable.shader", new() { ["F_MULTIBLEND"] = 1, ["F_ADDITIVE_BLEND"] = 1 } );
		using var trimMaterial = new BackendMaterial( "trim", declares, trim, null );
		Assert.IsFalse( trimMaterial.IsTranslucent, "a material blends by a feature its shader doesn't read" );
		var surface = Compiler().CompileSurface( Path.Combine( Core, "shaders", "blendable.shader" ) );
		Assert.IsTrue( ConvertedMaterial.Accepts( surface, trim, declares ), "blendable.shader doesn't take the material" );

		using var additive = new BackendMaterial( "additive", reads, trim, null );
		Assert.IsTrue( additive.IsTranslucent, "a material whose shader reads F_ADDITIVE_BLEND is opaque" );
	}

	/// <summary>
	/// A glass material draws translucent, so the glass of an object that is partly opaque casts no shadow, as on native: a
	/// slab with glass top and bottom and opaque sides, out of the game layers (it only casts), leaves the floor under it
	/// lit by the sun, where an opaque slab shadows it.
	/// </summary>
	[TestMethod]
	public void GlassInAnOpaqueObjectCastsNoShadow()
	{
		Compiler();
		using var backend = new BackendDevice( Device );
		var errors = new List<string>();
		backend.Surfaces.Error = errors.Add;
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			var grey = backend.CreateMaterial( "Glass shadow grey", Color.Gray );
			var glass = backend.Surfaces.CreateMaterial( Path.Combine( Core, "shaders", "glass.shader" ), null, new Dictionary<string, float[]>() );
			Assert.IsTrue( glass.IsTranslucent, "a glass material without F_TRANSLUCENT is translucent" );

			var none = FloorUnder( backend, grey, null );
			var opaque = FloorUnder( backend, grey, grey );
			var glassy = FloorUnder( backend, grey, glass );
			TestContext.WriteLine( $"floor under the slab: none {none:F3}, opaque {opaque:F3}, glass {glassy:F3}" );
			Assert.IsTrue( opaque < none * 0.5f, $"an opaque slab shadows the floor ({opaque:F3} against {none:F3})" );
			Assert.IsTrue( glassy > none * 0.9f, $"the slab's glass casts no shadow ({glassy:F3} against {none:F3})" );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Glass's own shadow (IShadowSurface): an object all of glass casts a shadow dithered by glass.shader's depth-mode
	/// opacity, so the floor under it is darker than in the open and lighter than under an opaque slab.
	/// </summary>
	[TestMethod]
	public void GlassCastsADitheredShadow()
	{
		Compiler();
		using var backend = new BackendDevice( Device );
		var errors = new List<string>();
		backend.Surfaces.Error = errors.Add;
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			var grey = backend.CreateMaterial( "Glass shadow grey", Color.Gray );
			var glass = backend.Surfaces.CreateMaterial( Path.Combine( Core, "shaders", "glass.shader" ), null, new Dictionary<string, float[]>() );

			var none = FloorUnder( backend, grey, null );
			var opaque = FloorUnder( backend, grey, grey );
			var glassy = FloorUnder( backend, glass, glass, grey );
			TestContext.WriteLine( $"floor under the slab: none {none:F3}, opaque {opaque:F3}, all glass {glassy:F3}" );
			Assert.IsTrue( glassy < none * 0.9f, $"the glass casts a shadow ({glassy:F3} against {none:F3})" );
			Assert.IsTrue( glassy > opaque * 1.2f, $"the glass's shadow is lighter than an opaque one ({glassy:F3} against {opaque:F3})" );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// The sun-lit floor's mean brightness at the frame's centre, under a slab whose top and bottom are
	/// <paramref name="faces"/> and sides <paramref name="sides"/> (or none, when <paramref name="faces"/> is null); the floor
	/// is <paramref name="floor"/>, or the sides' material.
	/// </summary>
	float FloorUnder( BackendDevice backend, GpuMaterial sides, GpuMaterial faces, GpuMaterial floor = null )
	{
		const int Size = 128;
		using var system = new RenderSystem { ParallelRecording = false };
		using var target = ViewTarget.Create( new Vector2Int( Size, Size ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Glass shadow test" );
		var world = new RenderWorld();
		world.Lighting.SunDirection = new Vector3( 0.1f, 0.05f, -1 ).Normal;
		world.Lighting.SunColor = new Color( 4, 4, 4 );
		world.Lighting.AmbientColor = new Color( 0.05f, 0.05f, 0.05f, 1 );
		world.Lighting.SunShadowCascades = 1;
		world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, floor ?? sides ), new Transform( new Vector3( 0, 0, -52.5f ), Rotation.Identity, new Vector3( 20, 20, 0.05f ) ) ) );

		if ( faces is not null )
		{
			// BoxMesh's faces: four sides, then top and bottom
			var box = ObjectAttributeTests.BoxMesh( backend, sides );
			var slab = new RenderMesh( box.Geometry, box.Bounds, [[
				new RenderMesh.Draw( 0, 0, 0, 24, 24, 0, sides, Translucent: sides.IsTranslucent ),
				new RenderMesh.Draw( 0, 1, 24, 12, 24, 0, faces, Translucent: faces.IsTranslucent ),
			]] );
			world.Add( new MeshObject( slab, new Transform( new Vector3( 0, 0, 100 ), Rotation.Identity, new Vector3( 3, 3, 0.1f ) ) ) { GameLayers = false } );
		}

		var view = new RenderView { Name = "Glass shadow test", FieldOfView = 60, ZNear = 4, ZFar = 4000, Viewport = new Rect( 0, 0, Size, Size ) };
		view.Rotation = Rotation.From( 60, 90, 0 );
		view.Position = new Vector3( 0, 0, -50 ) - view.Rotation.Forward * 450;

		for ( int frame = 0; frame < 2; frame++ )
		{
			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			system.Render( world, view, target );
		}

		Device.WaitIdle();
		var (texture, layout) = BackendDevice.Unwrap( target.Color );
		var halfs = ReadBack( texture, layout );
		BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
		var rgba = new byte[Size * Size * 4];
		for ( int i = 0; i < rgba.Length; i++ ) rgba[i] = (byte)Math.Clamp( (float)BitConverter.ToHalf( halfs, i * 2 ) * 255, 0, 255 );
		Save( rgba, Size, Size, $"glass-shadow-{(faces is null ? "none" : sides.IsTranslucent ? "all-glass" : faces.IsTranslucent ? "glass" : "opaque")}" );

		float sum = 0;
		var count = 0;
		for ( int y = Size / 2 - 16; y < Size / 2 + 16; y++ )
		{
			for ( int x = Size / 2 - 16; x < Size / 2 + 16; x++ )
			{
				sum += (float)BitConverter.ToHalf( halfs, (y * Size + x) * 8 );
				count++;
			}
		}

		return sum / count;
	}

	/// <summary>
	/// The converter's render state: a .shader's RenderState lines evaluated per feature value become the struct's
	/// attributes and rules on the features' fields, as static_overlay.shader and standard.shader declare them by hand.
	/// </summary>
	[TestMethod]
	public void ConverterTranslatesRenderStates()
	{
		if ( Core is null ) Missing.Content( "No game content" );
		static ShaderConverter.RenderStates Translate( string name )
		{
			// static_overlay.shader and generic.shader are gone (surfaces stand in alone): the test keeps copies
			var data = Path.Combine( AppContext.BaseDirectory, "Data", name + ".shader" );
			var text = File.ReadAllText( File.Exists( data ) ? data : Path.Combine( Core, "shaders", name + ".shader" ) );
			var combos = System.Text.RegularExpressions.Regex.Matches( text, @"StaticCombo\(\s*(S_\w+)\s*,\s*(F_\w+)" ).DistinctBy( m => m.Groups[1].Value ).ToDictionary( m => m.Groups[1].Value, m => m.Groups[2].Value );
			var features = System.Text.RegularExpressions.Regex.Matches( text, @"Feature\(\s*(F_\w+)\s*,\s*(\d+)\s*\.\.\s*(\d+)" ).ToDictionary( m => m.Groups[1].Value, m => (int.Parse( m.Groups[2].Value ), int.Parse( m.Groups[3].Value )) );
			features.TryAdd( "F_RENDER_BACKFACES", (0, 1) );
			return ShaderConverter.TranslateRenderState( text, combos, features );
		}

		var overlay = Translate( "static_overlay" );
		var overlayRules = string.Join( "\n", overlay.Rules.Select( r => $"{r.Feature}: {r.Rule}" ) );
		Assert.AreEqual( "NoDepthWrite, DepthBias( 250, 0.5 )", overlay.Attributes, overlayRules );
		Assert.AreEqual( "F_BLEND_MODE: Blend: Opaque, Alpha, Opaque, Mod2x, Additive, Multiply, ModulateAdd; AlphaTest: false, false, true, false, false, false, false", overlayRules, string.Join( "\n", overlay.Notes ) );

		var generic = Translate( "generic" );
		var genericRules = string.Join( "\n", generic.Rules.Select( r => $"{r.Feature}: {r.Rule}" ) );
		Assert.AreEqual( "", generic.Attributes, genericRules );
		Assert.AreEqual( "F_TRANSLUCENT: Blend: Alpha", genericRules, string.Join( "\n", generic.Notes ) );

		// Additive blending needs translucency on as well in generic.shader: a combination its own rule can't give alone
		Assert.IsTrue( generic.Notes.Any( n => n.Contains( "F_ADDITIVE_BLEND", StringComparison.Ordinal ) ), string.Join( "\n", generic.Notes ) );
	}

	/// <summary>
	/// The surface material records grow while a frame records (more materials than the first buffer holds, drawn at
	/// once, the CPU-driven way: GPU-driven draws read their own table and write no records): draws recorded before the growth
	/// keep the buffer they bound until the GPU is done with it, so validation stays clean.
	/// </summary>
	[TestMethod]
	public void SurfaceRecordsGrowWhileDrawing()
	{
		Compiler();
		using var backend = new BackendDevice( Device ) { GpuDriven = false };
		backend.Surfaces.UseOffline = false;
		backend.Surfaces.AddFolder( Surfaces );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		var materials = new List<Rock>();
		try
		{
			// 64 KiB holds 2048 of Rock's 32-byte records. One box drawn once per rock (a box mesh each took most of the test's
			// time), in a grid of 48 by 48
			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( -0.4f, 0.5f, -0.75f ).Normal;
			for ( int i = 0; i < 2304; i++ ) materials.Add( new Rock { Tint = new Vector3( (i % 48) / 48f, (i / 48) / 48f, 0.5f ) } );
			using var first = new Rock();
			var box = ObjectAttributeTests.BoxMesh( backend, first );
			var draw = box.DrawsForLod( 0 )[0];
			world.Add( new MeshObject( new RenderMesh( box.Geometry, box.Bounds, [[.. materials.Select( m => draw with { Material = m } )]], [] ), new Transform( Vector3.Zero, Rotation.Identity, 2 ) ) );

			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Surface records test" );
			var view = new RenderView { Name = "Surface records test", FieldOfView = 60, ZNear = 4, ZFar = 4000, Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -150, 0, 700 );
			view.Rotation = Rotation.LookAt( -view.Position );
			for ( int frame = 0; frame < 3; frame++ )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
			}

			Device.WaitIdle();
			Assert.IsTrue( backend.Surfaces.Records.Grows > 0 && backend.Surfaces.Records.Use.Size > 64 << 10, $"the records grew past the first buffer: {backend.Surfaces.Records.Use}" );
		}
		finally
		{
			foreach ( var material in materials ) material.Dispose();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A freed surface's record is forgotten (<see cref="SurfaceRecords.Forget"/>): its key no longer holds the surface (and its
	/// textures) for good, so it's collected, while a draw kept from before still reads the record it bound.
	/// </summary>
	[TestMethod]
	public void AForgottenSurfacesRecordLetsItGo()
	{
		using var records = new SurfaceRecords( Device );
		var weak = WriteAndForget( records );
		for ( int i = 0; i < 4 && weak.IsAlive; i++ )
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
		}

		Assert.IsFalse( weak.IsAlive, "the forgotten surface is collected" );
		Assert.AreEqual( 0, records.Materials );
	}

	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
	static WeakReference WriteAndForget( SurfaceRecords records )
	{
		using var rock = new Rock();
		var offset = records.Offset( rock );
		Assert.AreEqual( 1, records.Materials );

		// Freed, as the device frees it: let go of, its record forgotten
		rock.LetGo = true;
		records.Forget( new HashSet<GpuMaterial>( ReferenceEqualityComparer.Instance ) { rock } );
		Assert.AreEqual( 0, records.Materials, "its record's key went" );
		Assert.AreEqual( offset, records.Offset( rock ), "a draw kept from before still reads the record it bound" );
		Assert.AreEqual( 0, records.Materials );

		// Its values change, and the records grow into a new buffer, before it's drawn again: written again, still keyed by nothing
		rock.Tint = new Vector3( 0.2f, 0.4f, 0.6f );
		var rewritten = records.Offset( rock );
		Assert.AreNotEqual( offset, rewritten, "its new values are a new record" );
		Assert.AreEqual( 0, records.Materials, "rewritten, still not held by a key" );
		var grows = records.Grows;
		var others = new List<Rock>();
		try
		{
			while ( records.Grows == grows )
			{
				var other = new Rock { Tint = new Vector3( others.Count / 10000f, 0.5f, 0.5f ) };
				others.Add( other );
				records.Offset( other );
			}

			Assert.AreEqual( rewritten, records.Offset( rock ), "found again after the records grew, at the same offset" );
			Assert.AreEqual( others.Count, records.Materials, "only the live surfaces are held" );
		}
		finally
		{
			foreach ( var other in others ) other.Dispose();
		}

		records.Forget( new HashSet<GpuMaterial>( others, ReferenceEqualityComparer.Instance ) );
		return new WeakReference( rock );
	}

	/// <summary>
	/// A closed map's materials' records go: once most of the records buffer holds records no draw has used for a while, the
	/// records start again in a buffer sized for those still drawn, the materials behind the rest are let go, and the
	/// buffers they moved out of are destroyed. Before, the buffer and every one it grew out of stayed, a map's worth more
	/// each session.
	/// </summary>
	[TestMethod]
	public void UnusedSurfaceRecordsGo()
	{
		using var records = new SurfaceRecords( Device );
		using var kept = new Rock();
		var map = new List<Rock>();
		try
		{
			for ( int i = 0; i < 12000; i++ )
			{
				var rock = new Rock { Tint = new Vector3( i / 12000f, 0.5f, 0.5f ) };
				map.Add( rock );
				records.Offset( rock );
			}

			records.Offset( kept );
			var grown = records.Use.Size;
			Assert.IsTrue( grown >= 256 * 1024, $"{grown} bytes" );
			Assert.IsTrue( records.Retired > 0 );

			for ( int frame = 0; frame < SurfaceRecords.IdleFrames + 120; frame++ )
			{
				records.BeginFrame();
				records.Offset( kept );
			}

			Assert.AreEqual( 1, records.Restarts );
			Assert.AreEqual( 1, records.Materials, "only the material still drawn has a record" );
			Assert.AreEqual( 64 * 1024, records.Use.Size );
			Assert.AreEqual( 0, records.Retired, "the old buffers are destroyed" );
			Assert.AreEqual( 0u, records.Offset( kept ), "the kept material's record was written again at the start" );
		}
		finally
		{
			foreach ( var rock in map ) rock.Dispose();
		}
	}

	/// <summary>
	/// A draw finds its material's record without the records' lock (<see cref="SurfaceRecords.LockFreeReads"/>) once it's
	/// current: a warm lookup takes no lock and gives the offset and buffer the record was written at. The first lookup after
	/// the material changes, the records grow into a new buffer or start again takes the lock and gives the record's new place;
	/// the one after that takes none again.
	/// </summary>
	[TestMethod]
	public void RecordsFoundWithoutTheLockAreTheLocksRecords()
	{
		using var records = new SurfaceRecords( Device );
		using var rock = new Rock();
		var others = new List<Rock>();
		try
		{
			// The first lookup since a move: under the lock, at the records' buffer now, and the next without it, the same
			uint Moved( string when )
			{
				var locked = records.LockedLookups;
				var offset = records.Offset( rock, out var holder );
				Assert.AreEqual( locked + 1, records.LockedLookups, $"{when}: the first lookup takes the lock" );
				Assert.AreEqual( records.Buffer, holder, $"{when}: the records' buffer now" );
				Warm( when, offset, holder );
				return offset;
			}

			void Warm( string when, uint offset, BufferHandle holder )
			{
				var locked = records.LockedLookups;
				Assert.AreEqual( offset, records.Offset( rock, out var again ), $"{when}: a warm lookup's offset" );
				Assert.AreEqual( holder, again, $"{when}: a warm lookup's buffer" );
				Assert.AreEqual( locked, records.LockedLookups, $"{when}: a warm lookup takes no lock" );
			}

			var first = Moved( "written" );

			rock.Tint = new Vector3( 0.2f, 0.4f, 0.6f );
			var changed = Moved( "changed" );
			Assert.AreNotEqual( first, changed, "a changed material's record is written again" );

			var before = records.Buffer;
			for ( int i = 0; i < 12000; i++ )
			{
				var other = new Rock { Tint = new Vector3( i / 12000f, 0.5f, 0.5f ) };
				others.Add( other );
				records.Offset( other );
			}

			Assert.AreNotEqual( before, records.Buffer, "the records grew into a new buffer" );
			Assert.AreEqual( changed, Moved( "grown" ), "a grown buffer keeps the record where it was" );

			for ( int frame = 0; frame < SurfaceRecords.IdleFrames + 120; frame++ )
			{
				records.BeginFrame();
				records.Offset( others[0] );
			}

			// Only others[0] was drawn while the records were idle: rock is written again after it
			Assert.AreEqual( 1, records.Restarts );
			Assert.AreNotEqual( 0u, Moved( "started again" ), "written again in the new buffer" );
		}
		finally
		{
			SurfaceRecords.LockFreeReads = true;
			foreach ( var other in others ) other.Dispose();
		}
	}

	/// <summary>
	/// A material drawn on device A, then once on B, then on A again finds A's record without A's lock again: the lookup
	/// under the lock points the material back at A's record. Each store's records name it by an identity of its own, so the
	/// material keeps no other store alive.
	/// </summary>
	[TestMethod]
	public void AMaterialBackOnItsFirstRecordsFindsThemWithoutTheLock()
	{
		using var a = new SurfaceRecords( Device );
		using var b = new SurfaceRecords( Device );
		using var rock = new Rock();

		var atA = a.Offset( rock, out var bufferA );
		a.Offset( rock );
		b.Offset( rock );
		b.Offset( rock );

		var lockedA = a.LockedLookups;
		Assert.AreEqual( atA, a.Offset( rock, out var again ), "back on A: A's record" );
		Assert.AreEqual( bufferA, again );
		Assert.AreEqual( lockedA + 1, a.LockedLookups, "the first lookup back on A takes A's lock" );
		for ( int i = 0; i < 4; i++ ) Assert.AreEqual( atA, a.Offset( rock ) );
		Assert.AreEqual( lockedA + 1, a.LockedLookups, "and the ones after take none" );
		Assert.IsFalse( typeof( SurfaceRecords.Written ).GetField( nameof( SurfaceRecords.Written.Owner ) ).FieldType.IsAssignableTo( typeof( SurfaceRecords ) ), "a record names its store by an identity, not the store" );
	}

	/// <summary>
	/// Draws on several threads find materials' records, mostly without the lock, while another thread's materials grow the
	/// records into new buffers again and again: every offset and buffer a draw is given holds that material's record. One
	/// material is first written after a growth, past the end of the buffer before it, so only a grown buffer holds it; once
	/// the growing stops, every draw is given the buffer the records are in now, not one they moved out of. A reader's failure
	/// is reported here, after every reader has stopped.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void ParallelReadersFindTheirRecordsWhileTheRecordsGrow()
	{
		using var records = new SurfaceRecords( Device );
		using var rock = new Rock { Tint = new Vector3( 0.25f, 0.5f, 0.75f ) };
		using var late = new Rock { Tint = new Vector3( 0.75f, 0.5f, 0.25f ) };
		var others = new List<Rock>();
		var readers = new List<System.Threading.Thread>();
		var stop = 0;
		Exception failed = null;
		try
		{
			byte[] Record( SurfaceMaterial material )
			{
				var at = records.Offset( material, out var buffer );
				return Device.Map( buffer ).Slice( (int)at, material.RecordSize ).ToArray();
			}

			var expected = Record( rock );
			byte[] expectedLate = null;
			System.Runtime.CompilerServices.StrongBox<BufferHandle> final = null;
			var lockedBefore = records.LockedLookups;
			var grows = records.Grows;
			var writes = 0;
			long reads = 0, lateReads = 0, finalReads = 0;

			void Check( SurfaceMaterial material, byte[] bytes, BufferHandle now )
			{
				var at = records.Offset( material, out var buffer );
				if ( !Device.Map( buffer ).Slice( (int)at, bytes.Length ).SequenceEqual( bytes ) ) throw new InvalidOperationException( $"{material} at {at} in {buffer}: other bytes than its record" );
				if ( now.IsValid && buffer != now ) throw new InvalidOperationException( $"{material} given {buffer} after the records moved to {now}" );
			}

			for ( int r = 0; r < 4; r++ )
			{
				var reader = new System.Threading.Thread( () =>
				{
					try
					{
						while ( System.Threading.Volatile.Read( ref stop ) == 0 )
						{
							var now = System.Threading.Volatile.Read( ref final )?.Value ?? default;
							Check( rock, expected, now );
							if ( System.Threading.Volatile.Read( ref expectedLate ) is { } lateBytes )
							{
								Check( late, lateBytes, now );
								System.Threading.Interlocked.Increment( ref lateReads );
							}

							System.Threading.Interlocked.Increment( ref reads );
							if ( now.IsValid ) System.Threading.Interlocked.Increment( ref finalReads );
						}
					}
					catch ( Exception e )
					{
						System.Threading.Interlocked.CompareExchange( ref failed, e, null );
					}
				} );
				readers.Add( reader );
				reader.Start();
			}

			bool Waited( ref long count, long atLeast )
			{
				var start = System.Diagnostics.Stopwatch.StartNew();
				while ( System.Threading.Volatile.Read( ref count ) < atLeast && System.Threading.Volatile.Read( ref failed ) is null && start.Elapsed.TotalSeconds < 20 ) System.Threading.Thread.Sleep( 1 );

				// A reader that failed meanwhile is the failure to report
				Assert.IsNull( System.Threading.Volatile.Read( ref failed ), failed?.ToString() );
				return System.Threading.Volatile.Read( ref count ) >= atLeast;
			}

			void Write()
			{
				var other = new Rock { Tint = new Vector3( writes++ / 40000f, 0.5f, 0.5f ) };
				others.Add( other );
				records.Offset( other );
			}

			// Grown once; the late material's record then goes past the end of the buffer before, and readers look it up
			var first = records.Use.Size;
			while ( records.Grows == grows ) Write();
			expectedLate = Record( late );
			Assert.IsTrue( records.Offset( late ) >= first, $"the late record at {records.Offset( late )}, past the first buffer's {first} bytes" );
			Assert.IsTrue( Waited( ref lateReads, 100 ), $"readers looked the late material up: {lateReads}" );

			// Grown several times more, no frame passing, so no buffer they moved out of goes meanwhile
			var lateGrows = records.Grows;
			while ( records.Grows - lateGrows < 3 ) Write();

			// Then every lookup is given the buffer the records are in now
			System.Threading.Volatile.Write( ref final, new System.Runtime.CompilerServices.StrongBox<BufferHandle>( records.Buffer ) );
			Assert.IsTrue( Waited( ref finalReads, 400 ), $"readers looked up after the growing stopped: {finalReads}" );

			System.Threading.Volatile.Write( ref stop, 1 );
			foreach ( var reader in readers ) reader.Join();
			Assert.IsNull( failed, failed?.ToString() );
			var readersLocked = records.LockedLookups - lockedBefore - writes - 1;
			Assert.IsTrue( readersLocked < reads / 2, $"most reads took no lock: {readersLocked} of {reads}" );
		}
		finally
		{
			System.Threading.Volatile.Write( ref stop, 1 );
			foreach ( var reader in readers ) reader.Join();
			foreach ( var other in others ) other.Dispose();
		}
	}

	/// <summary>
	/// A draw whose material's record grows the records buffer binds the grown buffer, though earlier draws of the same pass
	/// state bound the old one. Bound as the pass state first resolved it, the draws after the growth read past the old
	/// buffer's end (a GPU page fault where it ended its memory block, a wrong material otherwise).
	/// </summary>
	[TestMethod]
	public void DrawsAfterRecordsGrowReadTheirOwnRecords()
	{
		Compiler();
		using var backend = new BackendDevice( Device ) { GpuDriven = false };
		backend.Surfaces.UseOffline = false;
		backend.Surfaces.AddFolder( Surfaces );
		var errors = new List<string>();
		backend.Surfaces.Error = errors.Add;
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		var materials = new List<Rock>();
		try
		{
			// Small boxes in a grid, a rock material each, drawn the CPU-driven way (GPU-driven draws read their own table): their
			// draws share a pass state (no attributes of their own)
			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( -0.4f, 0.5f, -0.75f ).Normal;
			world.Lighting.SunShadowCascades = 0;
			// One box drawn once per rock, all one object's draws. No depth prepass: its draws would write the records first, and
			// it binds none
			using var first = new Rock();
			var box = ObjectAttributeTests.BoxMesh( backend, first );
			var draw = box.DrawsForLod( 0 )[0];
			MeshObject boxes = null;
			void AddRocks( int from, int to )
			{
				for ( int i = from; i < to; i++ ) materials.Add( new Rock { Tint = new Vector3( (i % 7) / 7f, (i % 5) / 5f, 0.5f ) } );
				if ( boxes is not null ) world.Remove( boxes );
				boxes = new MeshObject( new RenderMesh( box.Geometry, box.Bounds, [[.. materials.Select( m => draw with { Material = m } )]], [] ), new Transform( Vector3.Zero, Rotation.Identity, 2 ) );
				world.Add( boxes );
			}

			using var system = new RenderSystem { ParallelRecording = false, DepthPrepass = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Surface records growth" );
			var view = new RenderView { Name = "Surface records growth", FieldOfView = 60, ZNear = 4, ZFar = 4000, Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -220, 60, 90 );
			view.Rotation = Rotation.LookAt( -view.Position );
			void Frame()
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
			}

			// 2000 settle, then 4000 more grow the records buffer while a frame draws them
			AddRocks( 0, 2000 );
			for ( int frame = 0; frame < 3; frame++ ) Frame();
			Assert.IsNotNull( backend.Surfaces.For( materials[0] ), $"rock draws as a surface: {string.Join( "; ", errors )}" );
			var grows = backend.Surfaces.Records.Grows;
			var stale = backend.StaleRecordBindings;
			AddRocks( 2000, 6000 );
			Frame();
			Device.WaitIdle();
			Assert.IsTrue( backend.Surfaces.Records.Grows > grows, $"the records grew while the frame drew ({grows} before)" );
			Assert.AreEqual( stale, backend.StaleRecordBindings, "every draw bound the buffer its record is in" );
		}
		finally
		{
			Device.WaitIdle();
			foreach ( var material in materials ) material.Dispose();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Surfaces draw skinned meshes: the citizen, whose many-weight meshes skin through the vertex cache and the rest in the
	/// vertex stage, drawn with a surface as the same material written as a .shader draws it (the surface has no .shader
	/// to fall back to, so a skinned draw it can't make is missing from the picture).
	/// </summary>
	[TestMethod]
	public void SurfacesDrawSkinnedMeshes()
	{
		Compiler();
		using var backend = new BackendDevice( Device, Fixtures.WithCompiledShaders() ) { TimeDraws = true };
		backend.Surfaces.UseOffline = false;
		backend.Surfaces.AddFolder( Surfaces );
		var errors = new List<string>();
		backend.Surfaces.Error = errors.Add;
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			var citizen = backend.LoadModel( "models/citizen/citizen.vmdl" );
			if ( citizen is null ) Missing.Content( "models/citizen/citizen.vmdl isn't built" );
			Assert.IsTrue( Enumerable.Range( 0, citizen.ModelMeshCount ).Any( m => citizen.SkinFor( m ) is { UsesVertexCache: true } ), "the citizen skins through the vertex cache" );

			var shader = (BackendMaterial)((GpuDevice)backend).CreateMaterial( "Rock (.shader)", "shaders/surface_test_rock.shader" );
			if ( shader.Shader?.Name.Contains( "surface_test_rock", StringComparison.OrdinalIgnoreCase ) != true ) Missing.Content( "surface_test_rock.shader isn't compiled" );

			var color = backend.LoadTexture( Fixtures.Rope.Color );
			var normal = backend.LoadTexture( Fixtures.Rope.Normal );
			var rma = backend.LoadTexture( Fixtures.Rope.Rma );
			shader.SetTexture( "g_tColor", (BackendTexture)color );
			shader.SetTexture( "g_tNormal", (BackendTexture)normal );
			shader.SetTexture( "g_tRma", (BackendTexture)rma );
			shader.Set( "g_vTint", [1, 0.8f, 0.6f] );
			using var surface = new Rock { Color = color, Normal = normal, Rma = rma, Tint = new Vector3( 1, 0.8f, 0.6f ) };

			var reference = Draw( backend, shader, model: citizen );
			var fromSurface = Draw( backend, surface, model: citizen );
			SaveRgb( reference, "surface-skinned-shader" );
			SaveRgb( fromSurface, "surface-skinned-surface" );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
			Assert.AreEqual( 0, backend.DrawTimes.Failed.Count, "Draws failed: " + string.Join( ", ", backend.DrawTimes.Failed.Select( f => $"{f.Key} x{f.Value}" ) ) );
			Assert.IsTrue( Lit( reference ) > Width * Height / 10, "The .shader drew too little to compare" );
			Assert.IsTrue( Mean( reference, fromSurface ) < 0.5, $"the skinned surface differs by {Mean( reference, fromSurface ):F3}" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A box lit by the sun, filling most of the frame, as 8-bit sRGB-ish bytes (red channel of RGBA16F); or a model in its
	/// bind pose with every draw in the material.
	/// </summary>
	/// <summary>
	/// A draw whose specialised pipeline isn't made yet draws with its pass's generic pipeline, which reads the stages'
	/// <c>SpecializedConstant()</c> values from <c>$Globals</c>: forced to (<c>SurfaceShaders.ForceGeneric</c>, as if the
	/// specialised one weren't ready) once it's made ahead, a rock showing its albedo (<c>ToolsVisMode</c> 10, the view's:
	/// a specialization value, not a tools pass) draws the pixels its specialised pipeline draws, which differ from the lit
	/// rock's, so the value reached the generic stages.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void GenericPipelinesDrawWhatSpecialisedOnesDraw()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-surface-generic-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		var previousHost = RenderHost.Current;
		try
		{
			byte[] Picture( bool generic, int toolsVisMode, out long genericDraws )
			{
				using var backend = new BackendDevice( Device );
				backend.Surfaces.CacheFolder = Path.Combine( folder, "cache" );
				backend.Surfaces.AddFolder( Surfaces );
				backend.Surfaces.UseOffline = false;
				backend.Surfaces.CompileInBackground = false;
				backend.Surfaces.ForceGeneric = generic;
				RenderHost.Current = new BackendRenderHost( backend );
				using var material = new Rock { Color = backend.LoadTexture( Fixtures.Rope.Color ), Normal = backend.LoadTexture( Fixtures.Rope.Normal ), Rma = backend.LoadTexture( Fixtures.Rope.Rma ), Tint = new Vector3( 1, 0.8f, 0.6f ) };
				var program = backend.Surfaces.For( material );
				Assert.IsNotNull( program );
				Assert.IsTrue( program.Pass( ShaderPasses.Forward ).Pass.Pixel.HasGenericForm, "the forward pixel stage has a generic form" );
				var picture = Draw( backend, material, toolsVisMode: toolsVisMode );

				// Its generic pipelines link once the builders have made their parts: drawn again then
				if ( generic )
				{
					Assert.IsTrue( Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 120 ) ), "the generic parts are made" );
					picture = Draw( backend, material, toolsVisMode: toolsVisMode );
				}

				genericDraws = backend.Surfaces.Generic.Draws;
				Device.WaitIdle();
				return picture;
			}

			var lit = Picture( false, 0, out _ );
			var specialised = Picture( false, 10, out var none );
			var generic = Picture( true, 10, out var drew );
			SaveRgb( lit, "generic-lit" );
			SaveRgb( specialised, "generic-albedo-specialised" );
			SaveRgb( generic, "generic-albedo-generic" );
			Assert.AreEqual( 0, none, "specialised pipelines drew" );
			Assert.IsTrue( drew > 0, "the generic pipeline drew" );
			Assert.IsTrue( Mean( lit, specialised ) > 1, $"albedo differs from lit by only {Mean( lit, specialised ):F3}" );
			Assert.IsTrue( Mean( specialised, generic ) < 0.05, $"the generic pipeline's picture differs by {Mean( specialised, generic ):F3}" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			Directory.Delete( folder, true );
		}
	}

	sealed class ScreenSpaceEffectsStages : IRenderStages
	{
		public void Render( RenderStage stage, in StageTarget target ) { }
	}

	byte[] Draw( BackendDevice backend, GpuMaterial material, Color? tint = null, int boxes = 1, RenderMesh model = null, ShaderParameters attributes = null, bool? parallel = null, int toolsVisMode = 0, IRenderStages stages = null )
	{
		using var system = new RenderSystem { ParallelRecording = parallel ?? boxes > 1 };
		using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Surface test" );
		var world = new RenderWorld();
		world.Lighting.SunDirection = new Vector3( -0.4f, 0.5f, -0.75f ).Normal;
		world.Lighting.SunShadowCascades = 1;
		if ( model is not null ) world.Add( new MeshObject( model, new Transform( model.Bounds.Center * -(160 / model.Bounds.Size.Length), Rotation.Identity, 160 / model.Bounds.Size.Length ) ) { MaterialOverride = material, Attributes = attributes } );
		else if ( boxes == 1 ) world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, material ), new Transform( Vector3.Zero, Rotation.FromYaw( 35 ), 2 ) ) { Tint = tint ?? Color.White } );

		// Or a grid of small ones apart, enough draws that each layer records on lists of its own
		var side = (int)MathF.Ceiling( MathF.Sqrt( boxes ) );
		for ( int i = 0; boxes > 1 && i < boxes; i++ )
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, material ), new Transform( new Vector3( 0, (i % side - side / 2) * 18, (i / side - side / 2) * 18 ), Rotation.FromYaw( 35 ), 0.1f ) ) { Tint = tint ?? Color.White } );

		var view = new RenderView { Name = "Surface test", FieldOfView = 60, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.2f, 0.2f, 0.2f ), Viewport = new Rect( 0, 0, Width, Height ), ToolsVisMode = toolsVisMode };
		view.Position = new Vector3( -220, 60, 90 );
		view.Rotation = Rotation.LookAt( -view.Position );

		for ( int frame = 0; frame < 3; frame++ )
		{
			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			system.Render( world, view, target, stages );

			// The pictures compared are the optimised links': fast-linked ones may draw some surfaces differently until then
			if ( frame == 0 ) Assert.IsTrue( Device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 60 ) ), "the optimised pipeline links finish" );
		}

		Device.WaitIdle();
		var (texture, layout) = BackendDevice.Unwrap( target.Color );
		var pixels = ReadBack( texture, layout );
		BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );

		var bytes = new byte[Width * Height * 3];
		for ( int i = 0; i < bytes.Length; i++ ) bytes[i] = (byte)Math.Clamp( MathF.Pow( Math.Max( (float)BitConverter.ToHalf( pixels, (i / 3 * 4 + i % 3) * 2 ), 0 ), 1 / 2.2f ) * 255 + 0.5f, 0, 255 );
		return bytes;
	}

	void SaveRgb( byte[] rgb, string name )
	{
		var rgba = new byte[Width * Height * 4];
		for ( int i = 0; i < Width * Height; i++ )
		{
			rgba[i * 4] = rgb[i * 3];
			rgba[i * 4 + 1] = rgb[i * 3 + 1];
			rgba[i * 4 + 2] = rgb[i * 3 + 2];
			rgba[i * 4 + 3] = 255;
		}

		Save( rgba, Width, Height, name );
	}

	static double Mean( byte[] a, byte[] b )
	{
		long total = 0;
		for ( int i = 0; i < a.Length; i++ ) total += Math.Abs( a[i] - b[i] );
		return total / (double)a.Length;
	}

	/// <summary>Pixels neither black nor the clear colour (54 in these bytes): what a model drew lit.</summary>
	static int Bright( byte[] rgb )
	{
		var bright = 0;
		for ( int i = 0; i < rgb.Length; i += 3 )
		{
			if ( rgb[i] + rgb[i + 1] + rgb[i + 2] > 30 && Math.Abs( rgb[i] - 54 ) + Math.Abs( rgb[i + 1] - 54 ) + Math.Abs( rgb[i + 2] - 54 ) > 6 ) bright++;
		}

		return bright;
	}

	/// <summary>
	/// When an extracted standalone <c>.shader_c</c> updates only an included header (e.g. removing a static combo) while
	/// the root <c>.shader</c> stays identical, <see cref="PassModules"/> must invalidate any cached <see cref="PassModule"/>
	/// and hit the updated offline archive without runtime compiles. <see cref="PassModules.Prewarm"/> must also skip stale
	/// <c>stages.txt</c> combo keys and unmapped <c>borealisslangsource</c> paths.
	/// </summary>
	[TestMethod]
	public void ExtractedIncludeUpdateInvalidatesCachedModuleAndPrewarmSkipsStaleCombos()
	{
		Compiler();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-extracted-include-test-" + Guid.NewGuid().ToString( "N" ) );
		var src = Path.Combine( folder, "src" );
		var pkg = Path.Combine( folder, "pkg" );
		var cache = Path.Combine( folder, "cache" );
		Directory.CreateDirectory( src );
		Directory.CreateDirectory( pkg );
		Directory.CreateDirectory( cache );
		string extractedDir = null;
		try
		{
			var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
			var shaders = Path.Combine( Core, "shaders" );
			var shaderPath = Path.Combine( src, "inc_update.shader" );
			var headerPath = Path.Combine( src, "inc_combos.hlsl" );
			var shaderText = """
				#include "sbox/pass.slangh"
				Mode( Forward );
				Feature( F_OLD, 0..1, "Test" );
				struct VS_INPUT { float3 vPositionSs : POSITION < Semantic( PosXyz ); >; };
				struct PS_INPUT { float4 vPositionPs : SV_Position; };
				#if ( PROGRAM == VFX_PROGRAM_VS )
				[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i ) { PS_INPUT o; o.vPositionPs = float4( i.vPositionSs, 1 ); return o; }
				#endif
				#if ( PROGRAM == VFX_PROGRAM_PS )
				#include "inc_combos.hlsl"
				[shader( "pixel" )] float4 MainPs( PS_INPUT i ) : SV_Target0 { return float4( 1, 0, 0, 1 ); }
				#endif
				""";
			File.WriteAllText( shaderPath, shaderText );
			File.WriteAllText( headerPath, "StaticCombo( S_OLD, F_OLD, Sys( ALL ) );\n" );

			// Offline compile v1 (header declares S_OLD) and copy to published package folder.
			var log = new List<string>();
			var compiler = new SlangCompiler( bin, [shaders] ) { CacheFolder = Path.Combine( folder, "offline1" ), UseOffline = false };
			Assert.AreEqual( OfflineResult.Compiled, compiler.CompileLegacyCacheAsync( shaderPath, log: log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );
			var published = Path.Combine( pkg, "inc_update.shader_c" );
			File.Copy( SlangOutput.PathOf( shaderPath ), published, overwrite: true );

			using var device = new BackendDevice( Device );
			device.Passes.CacheFolder = cache;
			device.Passes.UseOffline = true;
			device.Passes.CompileInBackground = false;
			var runtimeLogs = new List<string>();
			device.Passes.Info = runtimeLogs.Add;

			// Load v1: ModuleBeside extracts and caches the module with S_OLD.
			var v1 = device.Passes.DescribeStandalone( published );
			Assert.IsNotNull( v1 );
			Assert.IsTrue( v1[ShaderProgramType.Pixel].StaticCombos.Any( c => c.Name == "S_OLD" ), "v1 exposes S_OLD" );

			// Update only the included header (remove S_OLD), recompile v2 offline, overwrite published .shader_c.
			File.WriteAllText( headerPath, "// S_OLD removed\n" );
			SlangCompiler.SourceChanged(); // No file watcher in this fixture. Invalidate the cached include timestamp.
			var compiler2 = new SlangCompiler( bin, [shaders] ) { CacheFolder = Path.Combine( folder, "offline2" ), UseOffline = false };
			Assert.AreEqual( OfflineResult.Compiled, compiler2.CompileLegacyCacheAsync( shaderPath, log: log.Add ).GetAwaiter().GetResult(), string.Join( "\n", log ) );
			File.Copy( SlangOutput.PathOf( shaderPath ), published, overwrite: true );

			// Re-extract via SlangOutput.SourceOf (simulating mounting/loading updated .shader_c); cached PassModule must invalidate.
			var extracted = SlangOutput.SourceOf( published, Path.Combine( Path.GetDirectoryName( Core ), ".source2", "borealisslangsource" ), out var problem );
			Assert.IsNotNull( extracted, problem );
			extractedDir = Path.GetDirectoryName( extracted );

			var v2 = device.Passes.DescribeStandalone( published );
			Assert.IsNotNull( v2 );
			Assert.IsFalse( v2[ShaderProgramType.Pixel].StaticCombos.Any( c => c.Name == "S_OLD" ), "v2 must reload updated include without S_OLD" );

			// Compiling v2 must hit the precompiled offline archive with zero runtime compiles.
			var program = device.Passes.Compile( v2, v2.Modes[0], [0], null, null );
			Assert.IsNotNull( program );
			Assert.IsFalse( runtimeLogs.Any( l => l.Contains( "run-time shader compile", StringComparison.Ordinal ) ),
				$"Expected offline archive hit, got runtime compiles: {string.Join( "; ", runtimeLogs )}" );

			// Prewarm with a stale combo key (S_OLD=0) on the updated loose shader must skip it instead of compiling a ghost variant.
			var prewarmCache = Path.Combine( folder, "prewarm-cache" );
			Directory.CreateDirectory( prewarmCache );
			File.WriteAllText( Path.Combine( prewarmCache, PassModules.StagesFile ), $"{SlangCompiler.Version}\t1\n1\t{Path.GetFullPath( shaderPath )}\tPixel\tS_OLD=0\n" );
			using var device2 = new BackendDevice( Device );
			device2.Passes.CacheFolder = prewarmCache;
			device2.Passes.UseOffline = false;
			device2.Passes.CompileInBackground = true;
			Assert.IsTrue( device2.Passes.Prewarm().Wait( TimeSpan.FromMinutes( 1 ) ) );
			Assert.AreEqual( 0, device2.Passes.ReadAhead, "stale S_OLD=0 key must not be prewarmed" );

			// An implicit bare mode (Mode( Depth );) whose S_MODE_DEPTH is declared only in Pixel still propagates
			// S_MODE_DEPTH=1 to the Vertex stage key via Describe/AskedValues; Prewarm must accept it.
			var implicitPath = Path.Combine( src, "implicit_depth.shader" );
			File.WriteAllText( implicitPath, """
				#include "sbox/pass.slangh"
				Mode( Forward );
				Mode( Depth );
				struct VS_INPUT { float3 vPositionSs : POSITION < Semantic( PosXyz ); >; };
				struct PS_INPUT { float4 vPositionPs : SV_Position; };
				#if ( PROGRAM == VFX_PROGRAM_VS )
				[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i ) { PS_INPUT o; o.vPositionPs = float4( i.vPositionSs, 1 ); return o; }
				#endif
				#if ( PROGRAM == VFX_PROGRAM_PS )
				StaticCombo( S_MODE_DEPTH, 0..1, Sys( ALL ) );
				[shader( "pixel" )] float4 MainPs( PS_INPUT i ) : SV_Target0 { return float4( S_MODE_DEPTH, 0, 0, 1 ); }
				#endif
				""" );
			var implicitCache = Path.Combine( folder, "implicit-cache" );
			Directory.CreateDirectory( implicitCache );
			File.WriteAllText( Path.Combine( implicitCache, PassModules.StagesFile ), $"{SlangCompiler.Version}\t1\n1\t{Path.GetFullPath( implicitPath )}\tVertex\tS_MODE_DEPTH=1\n" );
			using var device3 = new BackendDevice( Device );
			device3.Passes.CacheFolder = implicitCache;
			device3.Passes.UseOffline = false;
			device3.Passes.CompileInBackground = true;
			Assert.IsTrue( device3.Passes.Prewarm().Wait( TimeSpan.FromMinutes( 1 ) ) );
			Assert.AreEqual( 1, device3.Passes.ReadAhead, "implicit cross-stage S_MODE_DEPTH=1 vertex key must be prewarmed" );
		}
		finally
		{
			try { Directory.Delete( folder, true ); }
			catch { }
			if ( extractedDir is not null )
			{
				try { Directory.Delete( extractedDir, true ); }
				catch { }
			}
		}
	}

	static int Lit( byte[] rgb )
	{
		var lit = 0;
		for ( int i = 0; i < rgb.Length; i += 3 ) if ( Math.Abs( rgb[i] - 124 ) + Math.Abs( rgb[i + 1] - 124 ) + Math.Abs( rgb[i + 2] - 124 ) > 6 ) lit++;
		return lit;
	}
}
