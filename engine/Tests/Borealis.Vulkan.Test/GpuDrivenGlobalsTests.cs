using Borealis.Backend;
using Borealis.Content;
using Borealis.Shaders;
using Borealis.Slang;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// An engine module's stage in its own GPU-driven form has no <c>$Globals</c> (docs/reference/borealis-gpu-driven.md,
/// "An engine module's own form"): one that reads it fails to compile, naming the stage, its combos and the members read, rather
/// than reading zeros; the CPU-driven form of the same stage, and <c>ProcessVertex</c> with the tangent frame's encoding set
/// from the draw, compile. Every other module's form is generated, and an author's module naming the switch is an error.
/// Compiles only; no device.
/// </summary>
[TestClass]
public class GpuDrivenGlobalsTests
{
	static (SlangCompiler Compiler, string Shaders) Compiler( bool useOffline = true, bool share = false )
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "gpu_driven.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );
		var shaders = Path.Combine( core, "shaders" );
		return (new SlangCompiler( native, [shaders] ) { UseOffline = useOffline, SameCode = share ? new( StringComparer.Ordinal ) : null }, shaders);
	}

	// A graphics pass module (game/templates/graphics_pass.shader) with a GPU-driven vertex stage that calls ProcessVertex; READS_GLOBALS
	// makes it scale positions by a material value and an attribute
	const string Module = """
		#include "sbox/pass.slangh"
		Mode( Forward );
		#include "sbox/common_features.slangh"
		#include "sbox/shared.slangh"
		struct VertexInput
		{
			#include "sbox/common_vertex_input.slangh"
		};
		struct PixelInput
		{
			#include "sbox/common_pixel_input.slangh"
		};
		#if ( PROGRAM == VFX_PROGRAM_VS )
		#include "sbox/vertex.slangh"
		GpuDrivenVariant( 1 );
		#if READS_GLOBALS
		float g_flScale < Default( 2.0 ); >;
		float g_flWobble < Attribute( "TestWobble" ); >;
		#endif
		PixelInput Shaded( VertexInput i )
		{
			PixelInput o = ProcessVertex( i );
		#if READS_GLOBALS
			o.vPositionWs *= g_flScale + g_flWobble;
		#endif
			return FinalizeVertex( o );
		}
		#if ( BOREALIS_GPU_DRIVEN )
		#include "sbox/gpu_driven.slangh"
		struct GpuDrivenOutput
		{
			nointerpolation uint nDraw : BOREALIS_DRAW;
			nointerpolation uint2 vIds : BOREALIS_VERTEX;
			PixelInput o;
		};
		[shader( "vertex" )] GpuDrivenOutput MainVs( uint nVertex : SV_VulkanVertexID, uint nInstance : SV_VulkanInstanceID )
		{
			uint2 vInstance = BorealisGpuDrivenInstance( nInstance );
			uint4 vDraw = BorealisGpuDrivenDraw( vInstance.y );
			g_bUncompressedTangentFrame = BorealisGpuDrivenUncompressedTangentFrame( vDraw );
			VertexInput i = (VertexInput)0;
			i.vPositionOs = asfloat( BorealisGpuDrivenFetch( vDraw.x, 0, nVertex, true ).xyz );	// POSITION
			i.vNormalOs = asfloat( BorealisGpuDrivenFetch( vDraw.x, 48, nVertex, true ) );		// NORMAL
			i.vTexCoord = asfloat( BorealisGpuDrivenFetch( vDraw.x, 80, nVertex, true ).xy );	// TEXCOORD0
			i.nBoneIndex = BorealisGpuDrivenFetch( vDraw.x, 32, nVertex, false ).x;			// BLENDINDICES
			i.nInstanceTransformID = vInstance.x;
			GpuDrivenOutput o;
			o.o = Shaded( i );
			o.nDraw = vInstance.y;
			o.vIds = BorealisGpuDrivenIds( nInstance, nVertex );
			return o;
		}
		#else
		[shader( "vertex" )] PixelInput MainVs( VertexInput i ) { return Shaded( i ); }
		#endif
		#endif
		#if ( PROGRAM == VFX_PROGRAM_PS )
		[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0 { return 1; }
		#endif
		""";

	static Dictionary<string, int> Values( PassModule module, int gpuDriven, int readsGlobals )
	{
		var values = module.Combos( StageKind.Vertex ).ToDictionary( c => c.Name, c => c.Min );
		values[PassModule.GpuDrivenCombo] = gpuDriven;
		values["READS_GLOBALS"] = readsGlobals;
		return values;
	}

	/// <summary>A GPU-driven vertex stage reading $Globals fails, naming the stage, its combos and what it reads.</summary>
	[TestMethod]
	public void AGpuDrivenStageReadingGlobalsIsAnError()
	{
		var (compiler, shaders) = Compiler();
		var module = PassModule.FromText( Path.Combine( shaders, "gpu_driven_globals_test.shader" ), Module, [shaders] );
		Assert.IsTrue( module.HasGpuDriven( StageKind.Vertex ) );

		var error = Assert.ThrowsException<ShaderCompileException>( () => compiler.CompilePass( module, StageKind.Vertex, Values( module, 1, 1 ) ) );
		StringAssert.Contains( error.Errors, "MainVs (Vertex" );
		StringAssert.Contains( error.Errors, "BOREALIS_GPU_DRIVEN=1" );
		StringAssert.Contains( error.Errors, "READS_GLOBALS=1" );
		StringAssert.Contains( error.Errors, "reads $Globals (g_flScale, g_flWobble)", "the members read, ProcessVertex's tangent frame flag not among them" );

		// The CPU-driven form reads them from its constant buffer
		var cpuDriven = compiler.CompilePass( module, StageKind.Vertex, Values( module, 0, 1 ) );
		Assert.IsTrue( cpuDriven.Stage.Globals.Members.Any( m => m.Name == "g_flScale" ) );
	}

	/// <summary>
	/// ProcessVertex in a GPU-driven stage reads no $Globals once the stage sets the tangent frame's encoding from the draw;
	/// its CPU-driven form still reads it as the UncompressedTangentFrame attribute.
	/// </summary>
	[TestMethod]
	public void ProcessVertexHasAGpuDrivenForm()
	{
		var (compiler, shaders) = Compiler();
		var module = PassModule.FromText( Path.Combine( shaders, "gpu_driven_globals_test.shader" ), Module, [shaders] );

		var gpuDriven = compiler.CompilePass( module, StageKind.Vertex, Values( module, 1, 0 ) );
		Assert.IsFalse( gpuDriven.Stage.Bindings.Any( b => b.Kind == BindingKind.Globals ), "no $Globals binding" );

		var cpuDriven = compiler.CompilePass( module, StageKind.Vertex, Values( module, 0, 0 ) );
		Assert.IsTrue( cpuDriven.Stage.Globals.Members.Any( m => m.Name == "g_bUncompressedTangentFrame" && m.Annotations?.Attribute == "UncompressedTangentFrame" ) );
	}

	/// <summary>
	/// Every GPU-driven form the engine's own modules declare (depth_only's today) compiles in every combination its offline
	/// compile makes: none reads $Globals.
	/// </summary>
	[TestMethod]
	public void CoreGpuDrivenFormsReadNoGlobals()
	{
		var (compiler, shaders) = Compiler();
		var checkedForms = 0;
		var problems = new List<string>();
		foreach ( var file in Directory.EnumerateFiles( shaders, "*.shader" ) )
		{
			var text = File.ReadAllText( file );
			if ( !text.Contains( "GpuDrivenVariant", StringComparison.Ordinal ) || ShaderDeclaration.KindOf( text ) != ShaderModuleKind.Pass ) continue;
			var module = PassModule.Read( file, [shaders] );
			foreach ( var stage in new[] { StageKind.Vertex, StageKind.Pixel } )
			{
				foreach ( var values in SlangCompiler.OfflineCombinations( module, stage ).Where( v => v.GetValueOrDefault( PassModule.GpuDrivenCombo ) == 1 ) )
				{
					checkedForms++;
					try
					{
						compiler.CompilePass( module, stage, values );
					}
					catch ( ShaderCompileException e )
					{
						problems.Add( e.Errors );
					}
				}
			}
		}

		Assert.IsTrue( checkedForms > 0, "depth_only has GPU-driven forms" );
		Assert.AreEqual( 0, problems.Count, string.Join( "\n", problems ) );
	}
	// A package's vertex program, as its compiled file embeds it, taking a system value inside its input struct
	const string InstanceVertexProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		struct VertexInput
		{
			#include "common/vertexinput.hlsl"
			uint nTestInstance : SV_InstanceID;
		};
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/vertex.hlsl"
		PixelInput MainVs( VertexInput i )
		{
			PixelInput o = ProcessVertex( i );
			if ( i.nTestInstance == 7u ) o.vPositionWs += 1.0;
			return FinalizeVertex( o );
		}
		""";

	const string PlainVertexProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		struct VertexInput
		{
			#include "common/vertexinput.hlsl"
		};
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/vertex.hlsl"
		PixelInput MainVs( VertexInput i )
		{
			return FinalizeVertex( ProcessVertex( i ) );
		}
		""";

	// A package's pixel program reading a material texture array
	const string ArrayPixelProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/pixel.hlsl"
		SamplerState g_sTestSampler < Filter( ANISO ); AddressU( WRAP ); AddressV( WRAP ); >;
		Texture2D g_tLayers[2];
		float4 MainPs( PixelInput i ) : SV_Target0
		{
			return g_tLayers[0].Sample( g_sTestSampler, i.vTextureCoords.xy ) + g_tLayers[1].Sample( g_sTestSampler, i.vTextureCoords.xy );
		}
		""";

	// A package's pixel program reading matrix material constants (a 4x4 and a 3x4), as decal_generic's World does
	const string MatrixPixelProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/pixel.hlsl"
		float4x4 g_mTestFull;
		float3x4 g_mTestAffine;
		float4 g_vTestAfter;
		float4 MainPs( PixelInput i ) : SV_Target0 { return mul( g_mTestFull, float4( mul( g_mTestAffine, float4( i.vPositionWs.xyz, 1 ) ), 1 ) ) + g_vTestAfter; }
		""";

	/// <summary>
	/// A converted package's stage reading matrix material constants has a GPU-driven form: each matrix loads whole from the
	/// material record at its <c>$Globals</c> offset, as the type it's declared with (the record holds $Globals' bytes), so the
	/// form reads no <c>$Globals</c>; before, it read them there, which is an error, and had none.
	/// </summary>
	[TestMethod]
	public void AConvertedStageReadingMatricesHasAGpuDrivenForm()
	{
		var (compiler, shaders) = Compiler();
		var module = Converted( shaders, "embedded_matrix_test", PlainVertexProgram, MatrixPixelProgram );
		var cpuDriven = compiler.CompilePass( module, StageKind.Pixel, GpuDrivenValues( module, StageKind.Pixel, 0 ) ).Stage;
		Assert.IsNotNull( cpuDriven.Spirv, "the CPU-driven stage compiles" );
		var members = cpuDriven.Globals.Members.ToDictionary( m => m.Name );
		Assert.AreEqual( 16, members["g_mTestFull"].Components );
		Assert.AreEqual( 12, members["g_mTestAffine"].Components );

		var gpuDriven = compiler.CompilePass( module, StageKind.Pixel, GpuDrivenValues( module, StageKind.Pixel, 1 ) ).Stage;
		Assert.IsNotNull( gpuDriven.Spirv, "the GPU-driven form compiles: a form reading $Globals is an error (GpuDrivenGlobalsError)" );
	}

	// A package pixel program with an unused row_major matrix (reflected, not rewritten) beside the tint it reads, and a 2x2
	const string QualifiedMatrixPixelProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/pixel.hlsl"
		row_major float3x4 g_mTestUnused;
		row_major
		float4x4 g_mTestUnusedSplit;
		bool2x2 g_bTestUnused;
		float2x2 g_mTestSmall;
		float g_flTestTint;
		float4 MainPs( PixelInput i ) : SV_Target0 { return float4( mul( g_mTestSmall, i.vTextureCoords.xy ), 0, 1 ) * g_flTestTint; }
		""";

	// Matrices the record's writer can't encode: a float2x3 and an int4x4
	const string UnwritableMatrixPixelProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/pixel.hlsl"
		float2x3 g_mTestWide;
		int4x4 g_mTestCounts;
		float g_flTestLead;
		float3x3 g_mTestPacked;
		float4 MainPs( PixelInput i ) : SV_Target0 { return float4( mul( g_mTestWide, i.vPositionWs.xyz ), g_mTestCounts[1][2], mul( g_mTestPacked, i.vPositionWs.xyz ).x + g_flTestLead ); }
		""";

	/// <summary>
	/// A matrix the converter can't rewrite as a static (declared <c>row_major</c>) and the stage doesn't read doesn't keep the
	/// form from compiling (no load is made for it: before, the load's out argument wasn't an l-value), nor does one whose
	/// qualifier is on the line before, nor an unused bool2x2; a float2x2 loads as a matrix, not a float4. Matrices the record's
	/// writer can't encode (a float2x3, an int4x4, a float3x3 packed after a float) are left in $Globals, so a stage reading
	/// them has no form, naming them.
	/// </summary>
	[TestMethod]
	public void MatricesTheRecordCantHoldAreLeftOutAndUnusedOnesDontMatter()
	{
		var (compiler, shaders) = Compiler();
		var module = Converted( shaders, "embedded_qualified_matrix_test", PlainVertexProgram, QualifiedMatrixPixelProgram );
		Assert.IsNotNull( compiler.CompilePass( module, StageKind.Pixel, GpuDrivenValues( module, StageKind.Pixel, 1 ) ).Stage.Spirv, "the form compiles" );

		var unwritable = Converted( shaders, "embedded_unwritable_matrix_test", PlainVertexProgram, UnwritableMatrixPixelProgram );
		Assert.IsNotNull( compiler.CompilePass( unwritable, StageKind.Pixel, GpuDrivenValues( unwritable, StageKind.Pixel, 0 ) ).Stage.Spirv, "the CPU-driven stage compiles" );
		var error = Assert.ThrowsException<ShaderCompileException>( () => compiler.CompilePass( unwritable, StageKind.Pixel, GpuDrivenValues( unwritable, StageKind.Pixel, 1 ) ) );
		StringAssert.Contains( error.Errors, "g_mTestWide" );
		StringAssert.Contains( error.Errors, "g_mTestCounts" );
		StringAssert.Contains( error.Errors, "g_mTestPacked" );
	}

	// A package pixel program whose material values follow a comment holding a ';', a graph export's annotation line, and
	// the block comment the converter leaves in place of an annotation
	const string CommentedConstantsPixelProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/pixel.hlsl"
		Texture2D g_tTestMoss < Attribute( "TestMoss" ); >;
		// The value the motion fades by. 0 = off; set it to rely on the distance alone
		float g_flTestThreshold < Default( 0.0 ); Range( 0.0, 2000.0 ); >;
		TextureAttribute( RepresentativeTexture, g_tTestMoss )
		float g_flTestScale < Default1( 500 ); Range1( 0, 2000 ); >;
		#if 1
			/* LightSim_Opacity_A: the compiled file's */
			float g_flTestCutoff < Default( 0.5 ); >;
		#endif
		float4 MainPs( PixelInput i ) : SV_Target0 { return float4( g_flTestThreshold, g_flTestScale, g_flTestCutoff, 1 ); }
		""";

	/// <summary>
	/// A material value declared after a line comment holding a ';', after a graph export's <c>TextureAttribute( ... )</c>
	/// line (no ';'), or after the block comment the converter leaves for an annotation still starts a statement: the form
	/// loads it from the record. Before, none was rewritten, so the form read them from $Globals and the draws stayed
	/// classic (a foliage depth prepass drawing classic under a GPU-driven DepthFunc EQUAL colour pass flickered).
	/// </summary>
	[TestMethod]
	public void ValuesAfterACommentSemicolonOrAnAnnotationLineHaveAGpuDrivenForm()
	{
		var (compiler, shaders) = Compiler();
		var module = Converted( shaders, "embedded_commented_constants_test", PlainVertexProgram, CommentedConstantsPixelProgram );
		Assert.IsNotNull( compiler.CompilePass( module, StageKind.Pixel, GpuDrivenValues( module, StageKind.Pixel, 1 ) ).Stage.Spirv, "the form compiles" );
	}

	// A package pixel program reading material constant arrays, a member after them
	const string ArrayConstantsPixelProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/pixel.hlsl"
		float4 g_vTestRows[3] < UiGroup( "Rows" ); >;
		uniform float g_flTestWeights[2][2];
		float4 g_vTestAfterArrays;
		static const float g_flTestKept[2] = { 1, 2 };
		float4 MainPs( PixelInput i ) : SV_Target0 { return g_vTestRows[1] + g_flTestWeights[1][0] + g_vTestAfterArrays * g_flTestKept[1]; }
		""";

	/// <summary>
	/// A converted package's stage reading material constant arrays has a GPU-driven form: an array is a static (zero, as the
	/// CPU-driven stage reads it: the record's writer fills only reflected members, which arrays aren't), a member after the arrays
	/// still loads from the record, and a static const array keeps its values. Before, the arrays kept $Globals and the form
	/// failed.
	/// </summary>
	[TestMethod]
	public void AConvertedStageReadingConstantArraysHasAGpuDrivenForm()
	{
		var (compiler, shaders) = Compiler();
		var module = Converted( shaders, "embedded_array_constants_test", PlainVertexProgram, ArrayConstantsPixelProgram );
		var cpuDriven = compiler.CompilePass( module, StageKind.Pixel, GpuDrivenValues( module, StageKind.Pixel, 0 ) ).Stage;
		Assert.IsNotNull( cpuDriven.Spirv, "the CPU-driven stage compiles" );
		Assert.IsFalse( cpuDriven.Globals.Members.Any( m => m.Name.StartsWith( "g_vTestRows", StringComparison.Ordinal ) ), "arrays aren't reflected members, so nothing writes them: zero" );
		Assert.IsNotNull( compiler.CompilePass( module, StageKind.Pixel, GpuDrivenValues( module, StageKind.Pixel, 1 ) ).Stage.Spirv, "the GPU-driven form compiles" );
		var rewritten = EmbeddedGpuDriven.UniformArrays( ArrayConstantsPixelProgram );
		StringAssert.Contains( rewritten, "static float4 g_vTestRows[3] = {};" );
		StringAssert.Contains( rewritten, "static float g_flTestWeights[2][2] = {};" );
		StringAssert.Contains( rewritten, "static const float g_flTestKept[2] = { 1, 2 };" );
		Assert.AreEqual( ArrayConstantsPixelProgram.Split( '\n' ).Length, rewritten.Split( '\n' ).Length, "lines are kept" );
	}

	const string PlainPixelProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/pixel.hlsl"
		float4 MainPs( PixelInput i ) : SV_Target0 { return 1; }
		""";

	static PassModule Converted( string shaders, string name, string vertex, string pixel )
	{
		var text = PassConverter.FromEmbedded( new Dictionary<string, string> { ["VFX_PROGRAM_VS"] = vertex, ["VFX_PROGRAM_PS"] = pixel }, [], name );
		Assert.IsTrue( EmbeddedGpuDriven.Generates( text ), "the converter gives it a GPU-driven form to try" );
		return PassModule.FromText( Path.Combine( shaders, name + ".shader" ), text, [shaders] );
	}

	static Dictionary<string, int> GpuDrivenValues( PassModule module, StageKind stage, int gpuDriven )
	{
		var values = module.Combos( stage ).ToDictionary( c => c.Name, c => c.Min );
		values[PassModule.GpuDrivenCombo] = gpuDriven;
		return values;
	}

	// A package's vertex program taking the vertex's number as a parameter of MainVs
	const string VertexIdProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		struct VertexInput
		{
			#include "common/vertexinput.hlsl"
		};
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/vertex.hlsl"
		PixelInput MainVs( VertexInput i, uint nTestVertex : SV_VertexID )
		{
			PixelInput o = ProcessVertex( i );
			o.vPositionWs.z += nTestVertex * 0.001;
			return FinalizeVertex( o );
		}
		""";

	/// <summary>
	/// A converted package's vertex stage that reads its draw's instance number from a member of its input struct (as the
	/// terrain conversion's EmbeddedInstanceId does) or its vertex number as a parameter of <c>MainVs</c> has a GPU-driven
	/// form, which reads them as the draw has them (<c>SV_InstanceID</c>, <c>SV_VertexID</c>: less the base) and says so in its
	/// reflection (<see cref="SpirvReflection.ReadsDrawIds"/>), so a culled call leaves it CPU-driven. One reading neither doesn't.
	/// </summary>
	[TestMethod]
	public void AConvertedStageReadingDrawSystemValuesHasAGpuDrivenFormThatReadsThem()
	{
		var (compiler, shaders) = Compiler();
		foreach ( var (name, program) in new[] { ("embedded_instance_test", InstanceVertexProgram), ("embedded_vertex_id_test", VertexIdProgram) } )
		{
			var module = Converted( shaders, name, program, PlainPixelProgram );
			Assert.IsNotNull( compiler.CompilePass( module, StageKind.Vertex, GpuDrivenValues( module, StageKind.Vertex, 0 ) ).Stage.Spirv, $"{name}: the CPU-driven stage compiles" );
			var gpuDriven = compiler.CompilePass( module, StageKind.Vertex, GpuDrivenValues( module, StageKind.Vertex, 1 ) ).Stage.Spirv;
			Assert.IsNotNull( gpuDriven, $"{name}: the GPU-driven form compiles" );
			Assert.IsTrue( SpirvReflection.Read( gpuDriven ).ReadsDrawIds, $"{name}: and reads the draw's numbers" );
		}

		var plain = Converted( shaders, "embedded_plain_test", PlainVertexProgram, PlainPixelProgram );
		var plainForm = compiler.CompilePass( plain, StageKind.Vertex, GpuDrivenValues( plain, StageKind.Vertex, 1 ) ).Stage.Spirv;
		Assert.IsNotNull( plainForm, "without them, the GPU-driven form compiles" );
		Assert.IsFalse( SpirvReflection.Read( plainForm ).ReadsDrawIds, "and reads neither" );
	}

	// A package's vertex program returning its position by its own semantic, from its vertex's number
	const string PositionReturnProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		float4 MainVs( uint nTestVertex : SV_VertexID ) : SV_Position { return float4( nTestVertex * 0.1, 0, 0, 1 ); }
		""";

	/// <summary>
	/// A <c>MainVs</c> returning its position by its own semantic (<c>float4 MainVs( ... ) : SV_Position</c>) keeps it in its
	/// GPU-driven form: the wrapper's field carries the semantic, so the stage writes the position built-in, as the CPU-driven
	/// stage does, rather than an output location.
	/// </summary>
	[TestMethod]
	public void AGpuDrivenFormKeepsTheReturnedPositionsSemantic()
	{
		var (compiler, shaders) = Compiler();
		var module = Converted( shaders, "embedded_position_test", PositionReturnProgram, PlainPixelProgram );
		const int position = 0;
		var cpuDriven = compiler.CompilePass( module, StageKind.Vertex, GpuDrivenValues( module, StageKind.Vertex, 0 ) ).Stage.Spirv;
		Assert.IsTrue( Spirv.BuiltIns( cpuDriven ).Contains( position ), "the CPU-driven stage writes the position" );
		var gpuDriven = compiler.CompilePass( module, StageKind.Vertex, GpuDrivenValues( module, StageKind.Vertex, 1 ) ).Stage.Spirv;
		Assert.IsTrue( Spirv.BuiltIns( gpuDriven ).Contains( position ), "and so does its GPU-driven form" );
	}

	// A package's vertex input struct with two definitions, one an #if branch each, swapping which member is which id
	const string SwappedBranchesProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		#if defined( S_TEST_SWAP )
		struct VertexInput
		{
			#include "common/vertexinput.hlsl"
			uint nA : SV_InstanceID;
			uint nB : SV_VertexID;
		};
		#else
		struct VertexInput
		{
			#include "common/vertexinput.hlsl"
			uint nA : SV_VertexID;
			uint nB : SV_InstanceID;
		};
		#endif
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/vertex.hlsl"
		PixelInput MainVs( VertexInput i )
		{
			PixelInput o = ProcessVertex( i );
			o.vPositionWs.z += i.nA * 0.001 + i.nB * 0.002;
			return FinalizeVertex( o );
		}
		""";

	// A package's vertex input struct declaring its instance id only under an #if inside the struct
	const string ConditionalMemberProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		struct VertexInput
		{
			#include "common/vertexinput.hlsl"
			#if defined( S_TEST_INSTANCE )
			uint nTestInstance : SV_InstanceID;
			#endif
		};
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/vertex.hlsl"
		PixelInput MainVs( VertexInput i )
		{
			PixelInput o = ProcessVertex( i );
			#if defined( S_TEST_INSTANCE )
			o.vPositionWs.z += i.nTestInstance * 0.001;
			#endif
			return FinalizeVertex( o );
		}
		""";

	/// <summary>
	/// Draw ids declared differently by <c>#if</c> branches (one struct definition a branch swapping which member is which, or
	/// a member only some combos have) have no GPU-driven form: one assignment for every combo would give a combo the wrong
	/// id, or a member it doesn't have. The compile fails saying so, and the CPU-driven stage compiles.
	/// </summary>
	[TestMethod]
	public void DrawIdsThatDifferBetweenBranchesHaveNoGpuDrivenForm()
	{
		var (compiler, shaders) = Compiler();
		foreach ( var (name, program) in new[] { ("embedded_swapped_test", SwappedBranchesProgram), ("embedded_conditional_test", ConditionalMemberProgram) } )
		{
			var module = Converted( shaders, name, program, PlainPixelProgram );
			Assert.IsNotNull( compiler.CompilePass( module, StageKind.Vertex, GpuDrivenValues( module, StageKind.Vertex, 0 ) ).Stage.Spirv, $"{name}: the CPU-driven stage compiles" );
			var error = Assert.ThrowsException<ShaderCompileException>( () => compiler.CompilePass( module, StageKind.Vertex, GpuDrivenValues( module, StageKind.Vertex, 1 ) ), name );
			StringAssert.Contains( error.Errors, "SV_VertexID or SV_InstanceID", name );
		}
	}

	/// <summary>
	/// A converted package's pixel stage reading a material texture array has no GPU-driven form: a material record has no
	/// slots for one, so it stayed bound by a bucket's first material for every material of the bucket. Its compile fails
	/// naming the array.
	/// </summary>
	[TestMethod]
	public void AConvertedStageReadingATextureArrayHasNoGpuDrivenForm()
	{
		var (compiler, shaders) = Compiler();
		var module = Converted( shaders, "embedded_array_test", PlainVertexProgram, ArrayPixelProgram );
		Assert.IsNotNull( compiler.CompilePass( module, StageKind.Pixel, GpuDrivenValues( module, StageKind.Pixel, 0 ) ).Stage.Spirv, "the CPU-driven stage compiles" );
		var error = Assert.ThrowsException<ShaderCompileException>( () => compiler.CompilePass( module, StageKind.Pixel, GpuDrivenValues( module, StageKind.Pixel, 1 ) ) );
		StringAssert.Contains( error.Errors, "g_tLayers[2] is an array" );
	}

	// D_DETAIL and D_SCALE are read only by conditions with block comments, the first also needing the compiler's own defines
	// (VULKAN and the generated form's); D_UNUSED is read by nothing
	const string SharedCombosPixelProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/pixel.hlsl"
		DynamicCombo( D_DETAIL, 0..1, Sys( ALL ) );
		DynamicCombo( D_SCALE, 0..1, Sys( ALL ) );
		DynamicCombo( D_UNUSED, 0..1, Sys( ALL ) );
		float g_flTestTint;
		float4 MainPs( PixelInput i ) : SV_Target0
		{
			float flTint = g_flTestTint;
		#if defined( VULKAN ) /* a comment */ && defined( BOREALIS_EMBEDDED_GPU_DRIVEN ) && D_DETAIL
			flTint += 1.0;
		#endif
		#if /* a leading comment */ D_SCALE
			flTint *= 3.0;
		#endif
			return flTint;
		}
		""";

	/// <summary>
	/// Sharing stages of the same code (<see cref="SlangCompiler.SameCode"/>) gives GPU-driven forms the same bytes as compiling
	/// each, while those differing only in an unused combo aren't compiled twice.
	/// </summary>
	[TestMethod]
	public void GpuDrivenFormsDifferingInUnusedCombosAreSharedUnchanged()
	{
		var (separate, shaders) = Compiler( useOffline: false );
		var (sharing, _) = Compiler( useOffline: false, share: true );
		var module = Converted( shaders, "embedded_shared_combos_test", PlainVertexProgram, SharedCombosPixelProgram );

		for ( var i = 0; i < 8; i++ )
		{
			var values = GpuDrivenValues( module, StageKind.Pixel, 1 );
			values["D_DETAIL"] = i & 1;
			values["D_SCALE"] = (i >> 1) & 1;
			values["D_UNUSED"] = i >> 2;
			CollectionAssert.AreEqual( Bytes( separate.CompilePass( module, StageKind.Pixel, values ) ), Bytes( sharing.CompilePass( module, StageKind.Pixel, values ) ),
				string.Join( ' ', values.Select( v => $"{v.Key}={v.Value}" ) ) );
		}

		Assert.AreEqual( 0, separate.SharedStages );
		// The CPU-driven stages they're made from don't read D_DETAIL either: 2 compiles of 8
		Assert.AreEqual( 4 + 6, sharing.SharedStages, "the D_UNUSED=1 half is taken from the other" );
	}

	static byte[] Bytes( CompiledPassStage stage )
	{
		var stream = new MemoryStream();
		using var writer = new BinaryWriter( stream );
		ShaderBinary.WritePassStage( writer, stage );
		return stream.ToArray();
	}

	/// <summary>What <see cref="PickModule"/>'s modules import and include, written once: tests run together.</summary>
	[ClassInitialize]
	public static void WritePickFiles( TestContext _ )
	{
		File.WriteAllText( Path.Combine( AuthorFolder(), "pick_test_module.slang" ), "public float Picked() { return D_PICK; }\n" );
		foreach ( var name in new[] { "cpu", "a", "b" } ) File.WriteAllText( Path.Combine( AuthorFolder(), $"pick_test_{name}.slangh" ), "// nothing\n" );
	}

	// A module of an author's with a D_PICK combo, which picks declarations before its pixel entry
	static PassModule PickModule( string shaders, string body, string picked = "", string other = "" ) => PassModule.FromText( Path.Combine( AuthorFolder(), "pick_test.shader" ), $$"""
		#include "sbox/pass.slangh"
		Mode( Forward );
		#if ( PROGRAM == VFX_PROGRAM_VS )
		[shader( "vertex" )] float4 MainVs( float3 p : POSITION ) : SV_Position { return float4( p, 1 ); }
		#endif
		#if ( PROGRAM == VFX_PROGRAM_PS )
		DynamicCombo( D_PICK, 0..1, Sys( ALL ) );
		#if D_PICK
		{{picked}}
		#else
		{{other}}
		#endif
		[shader( "pixel" )] float4 MainPs() : SV_Target0
		{
		{{body}}
		}
		#endif
		""", [shaders] );

	// What a compile comes to: the stage's bytes, or its errors
	static string Result( SlangCompiler compiler, PassModule module, int gpuDriven, int pick )
	{
		var values = GpuDrivenValues( module, StageKind.Pixel, gpuDriven );
		values["D_PICK"] = pick;
		try
		{
			return Convert.ToHexString( Bytes( compiler.CompilePass( module, StageKind.Pixel, values ) ) );
		}
		catch ( ShaderCompileException e )
		{
			return e.Errors;
		}
	}

	/// <summary>
	/// What D_PICK changes in a way that's easy to miss (through comments, macros, a module, spacing, an annotation, or only
	/// its errors' lines) comes out of a compiler sharing stages as it does alone, in either form.
	/// </summary>
	[TestMethod]
	[DataRow( "#if VULKAN && ( 1 / 2 )\nreturn 0;\n#else\nreturn D_PICK;\n#endif", DisplayName = "integer division" )]
	[DataRow( "#define SUM 1 + 1\n#if SUM * 2 == 3\nreturn D_PICK;\n#else\nreturn 5;\n#endif", DisplayName = "a macro put in an expression as written" )]
	[DataRow( "#if defined( __SLANG_COMPILER__ ) && D_PICK\nreturn 1;\n#else\nreturn 0;\n#endif", DisplayName = "Slang's own defines" )]
	[DataRow( "#define PASTE( a, b ) a ## b\nreturn PASTE( D_, PICK );", DisplayName = "a pasted name" )]
	[DataRow( "/*\n/*/ return D_PICK; /**/\nreturn 0;", DisplayName = "a comment closed by /*/" )]
	[DataRow( "/*\n// */ return D_PICK;\nreturn 0;", DisplayName = "a comment closed after //" )]
	[DataRow( "RenderState( DepthEnable, true ); /*\n// */ return D_PICK;\nreturn 0;", DisplayName = "a comment opened after a render state" )]
	[DataRow( "#if 0 /*\n*/ || D_PICK\nreturn 1;\n#else\nreturn 0;\n#endif", DisplayName = "a condition going on after a comment" )]
	[DataRow( "#if D_PICK\nreturn __LINE__; /* a */\n#else\nreturn __LINE__; /* b */\n#endif", DisplayName = "__LINE__" )]
	[DataRow( "return g_flTint;", "float g_flTint < Default( 1 ); /* Default( 2 ); */ >;", "float g_flTint < Default( 1 ); /* Default( 3 ); */ >;", DisplayName = "an annotation in a block comment" )]
	[DataRow( "return g_flTint;", "float g_flTint < Default( 1 );\n// Default( 2 );\n>;", "float g_flTint < Default( 1 );\n// Default( 3 );\n>;", DisplayName = "an annotation in a line comment" )]
	[DataRow( "return Picked();", "import pick_test_module;", "import pick_test_module;", DisplayName = "a module" )]
	[DataRow( "return ( 1, 2 );", "#language slang 2026", "", DisplayName = "a language version" )]
	[DataRow( "return s.A;", "struct S { float A; } s;", "struct S { float A; }\ns;", DisplayName = "a variable on its type's line" )]
	[DataRow( "return Sum<Has>();", "interface IHas { static const int K; }\nstruct Has : IHas { static const int K = 1; };\nfloat Sum<T : IHas>() { return ( T::K )+3; }", "interface IHas { static const int K; }\nstruct Has : IHas { static const int K = 1; };\nfloat Sum<T : IHas>() { return ( T::K ) +3; }", DisplayName = "a sum spaced as a cast" )]
	[DataRow( "return Sum<Has>();", "interface IHas { static const int K; }\nstruct Has : IHas { static const int K = 1; };\nfloat Sum<T : IHas>() { return ( T::K )*3; }", "interface IHas { static const int K; }\nstruct Has : IHas { static const int K = 1; };\nfloat Sum<T : IHas>() { return ( T::K ) *3; }", DisplayName = "a product spaced as a cast" )]
	[DataRow( "return s.A;", "#define END }\nstruct S { float A; END s;", "#define END }\nstruct S { float A; END\ns;", DisplayName = "a variable after a macro's }" )]
	[DataRow( "return set.A;", "struct S { float A; } set;", "struct S { float A; }\nset;", DisplayName = "a variable with a keyword's name" )]
	[DataRow( "return s.A;", "#define NOTHING\nstruct S { float A; }\nNOTHING s;", "#define NOTHING\nstruct S { float A; }\ns;", DisplayName = "a variable after a macro of nothing" )]
	[DataRow( "return ( 1, 2 );", "static const string Path = \"/*\";\n#language slang 2026\n// */", "static const string Path = \"/*\";\n// */", DisplayName = "a language version after a comment in a string" )]
	[DataRow( "return Old();", "#define disable error\n#pragma warning( disable : 31200 )\n#undef disable\n[deprecated( \"use New\" )] float Old() { return 1; }", "#pragma warning( disable : 31200 )\n[deprecated( \"use New\" )] float Old() { return 1; }", DisplayName = "a warning made an error by a macro" )]
	[DataRow( "#if D_PICK\nMissing();\n#else\nMissing();\n#endif\nreturn 0;", DisplayName = "an error's line" )]
	public void SharingChangesNothing( string body, string picked = "", string other = "" )
	{
		var (separate, shaders) = Compiler( useOffline: false );
		var module = PickModule( shaders, body, picked, other );
		Assert.IsTrue( module.GeneratesGpuDriven );

		foreach ( var gpuDriven in new[] { 0, 1 } )
		{
			var alone = new[] { Result( separate, module, gpuDriven, 0 ), Result( separate, module, gpuDriven, 1 ) };
			Assert.AreNotEqual( alone[0], alone[1], $"GPU-driven {gpuDriven}: D_PICK changes the result" );

			// Whichever compiles first
			foreach ( var order in new[] { new[] { 0, 1 }, [1, 0] } )
			{
				var (sharing, _) = Compiler( useOffline: false, share: true );
				foreach ( var pick in order ) Assert.AreEqual( alone[pick], Result( sharing, module, gpuDriven, pick ), $"GPU-driven {gpuDriven}, D_PICK {pick} of {string.Join( ", ", order )}" );
			}
		}
	}

	/// <summary>Each of several variants failing in the same code tells its own error.</summary>
	[TestMethod]
	public void SharedCodesErrorsAreEachOwn()
	{
		var (separate, shaders) = Compiler( useOffline: false );
		var (sharing, _) = Compiler( useOffline: false, share: true );
		var module = PickModule( shaders, "#if D_PICK == 0\n#line 100\n#elif D_PICK == 1\n#line 200\n#else\n#line 300\n#endif\nreturn Missing();" );
		var alone = Enumerable.Range( 0, 3 ).Select( pick => Result( separate, module, 0, pick ) ).ToList();
		CollectionAssert.AllItemsAreUnique( alone );
		CollectionAssert.AreEqual( alone, Enumerable.Range( 0, 3 ).Select( pick => Result( sharing, module, 0, pick ) ).ToList() );
	}

	/// <summary>Values that change only render states, comments or a macro nothing uses share a compile, in either form.</summary>
	[TestMethod]
	[DataRow( "RenderState( DepthEnable, false ); // off", "// on\nRenderState( DepthEnable, true );", DisplayName = "render states" )]
	[DataRow( "#define UNUSED D_PICK", "", DisplayName = "an unused macro" )]
	[DataRow( "RenderState( DepthEnable, false );\n#endif\nstruct A { float X; }\nstruct B { float Y; }\nstatic const float Other = 1;\n#if 0", "", DisplayName = "types without a ;" )]
	[DataRow( "RenderState( DepthEnable, false );\nRenderState( CullMode, NONE );", "RenderState( DepthEnable, true );", DisplayName = "more render states" )]
	public void WhatCompilesToNothingIsShared( string picked, string other )
	{
		var (sharing, shaders) = Compiler( useOffline: false, share: true );
		var module = PickModule( shaders, "return 1;", picked, other );
		foreach ( var gpuDriven in new[] { 0, 1 } )
		{
			var before = sharing.SharedStages;
			Assert.AreEqual( Result( sharing, module, gpuDriven, 0 ), Result( sharing, module, gpuDriven, 1 ) );
			// The GPU-driven forms' CPU-driven stages are shared with the ones compiled already
			Assert.AreEqual( gpuDriven == 0 ? 1 : 3, sharing.SharedStages - before, $"GPU-driven {gpuDriven}" );
		}
	}

	/// <summary>
	/// What stages are compared by leaves out only a <c>;</c> that declares nothing, and is null where the tokens alone don't
	/// decide what compiles.
	/// </summary>
	[TestMethod]
	[DataRow( "; ; ; int a ; ;", "; int a ; " )]
	[DataRow( "void F ( struct S s ) { for ( ; ; ) { } if ( a ) ; ; else b ; } int c ;", "void F ( struct S s ) { for ( ; ; ) { } if ( a ) ; ; else b ; } int c ; " )]
	[DataRow( "a = \"{ \\\" ; ;\" ; ; b", "a = \"{ \\\" ; ;\" ; b " )]
	[DataRow( "struct S { float A ; } ; enum E { B } ; ( a ) * 3", "struct S { float A ; } ; enum E { B } ; ( a ) * 3 " )]
	[DataRow( "a = R\"({)\" ; ; b", null )]
	[DataRow( "__ignored_block { ) } void F ( ) { ; ; }", null )]
	[DataRow( "( P < ( 1 ) > :: K ) & a", null )]
	[DataRow( "import a ;", null )]
	public void ComparableTellsWhatCompiles( string code, string expected ) => Assert.AreEqual( expected, SlangCompiler.Comparable( code, () => throw new InvalidOperationException( "no type's body to mark lines for" ) ) );

	/// <summary>
	/// What follows a type's body is told by the line it starts, and is null where the marks don't tell it: a macro's token, or
	/// marks that changed what Slang made of the text.
	/// </summary>
	[TestMethod]
	public void ComparableTellsLinesAfterTypes()
	{
		const string code = "struct S < let N : int = ( 3 ) > { float A ; } s ;";
		string With( string before ) => SlangCompiler.Comparable( code, () => code.Replace( " s ;", $" {before}s ;" ) );
		const string first = "__Line_00000000_00000001_s ", second = "__Line_00000000_00000002_s ";
		Assert.IsNotNull( With( "" ) );
		Assert.AreEqual( With( first ), With( first ) );
		Assert.AreEqual( 3, new[] { With( "" ), With( first ), With( second ) }.Distinct().Count() );
		Assert.IsNull( With( "__Line_00000000_00000001_MACRO " ) );
		Assert.IsNull( With( "other " ) );
		Assert.IsNull( SlangCompiler.Comparable( code, () => null ) );
	}

	/// <summary>
	/// A generated GPU-driven form depends on what its CPU-driven stage read, which its record's layout comes from, and each
	/// of two stages sharing a compile on its own files.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void StagesDependOnAllTheyAreMadeFrom( bool share )
	{
		var (compiler, shaders) = Compiler( useOffline: false, share: share );
		var module = PickModule( shaders, "return 1;\n}\n#ifndef SURFACE_GPU_DRIVEN\n#include \"pick_test_cpu.slangh\"\n#endif\nvoid Unused() {", "#include \"pick_test_a.slangh\"", "#include \"pick_test_b.slangh\"" );
		foreach ( var pick in new[] { 0, 1 } )
		{
			var values = GpuDrivenValues( module, StageKind.Pixel, 1 );
			values["D_PICK"] = pick;
			var files = compiler.CompilePass( module, StageKind.Pixel, values ).Dependencies.Select( Path.GetFileName ).ToList();
			CollectionAssert.Contains( files, "pick_test_cpu.slangh" );
			CollectionAssert.Contains( files, pick == 1 ? "pick_test_a.slangh" : "pick_test_b.slangh" );
			CollectionAssert.DoesNotContain( files, pick == 1 ? "pick_test_b.slangh" : "pick_test_a.slangh" );
		}
	}

	// An engine module whose pixel code is the same in both forms, so only the form's define tells them apart
	const string SharedGlobalsModule = """
		#include "sbox/pass.slangh"
		Mode( Forward );
		#if ( PROGRAM == VFX_PROGRAM_VS )
		[shader( "vertex" )] float4 MainVs() : SV_Position { return 0; }
		#endif
		#if ( PROGRAM == VFX_PROGRAM_PS )
		GpuDrivenVariant( 1 );
		DynamicCombo( D_UNUSED, 0..1, Sys( ALL ) );
		float g_flTestTint < Default( 2.0 ); >;
		[shader( "pixel" )] float4 MainPs() : SV_Target0 { return g_flTestTint; }
		#endif
		""";

	/// <summary>
	/// Sharing stages doesn't give a GPU-driven form the CPU-driven one's compile, which reads <c>$Globals</c>: each fails as
	/// it does alone, naming its own combos.
	/// </summary>
	[TestMethod]
	public void SharedStagesKeepTheGlobalsError()
	{
		var (separate, shaders) = Compiler( useOffline: false );
		var (sharing, _) = Compiler( useOffline: false, share: true );
		var module = PassModule.FromText( Path.Combine( shaders, "gpu_driven_shared_globals_test.shader" ), SharedGlobalsModule, [shaders] );

		foreach ( var unused in new[] { 0, 1 } )
		{
			var cpuDriven = GpuDrivenValues( module, StageKind.Pixel, 0 );
			var gpuDriven = GpuDrivenValues( module, StageKind.Pixel, 1 );
			cpuDriven["D_UNUSED"] = gpuDriven["D_UNUSED"] = unused;
			Assert.IsNotNull( sharing.CompilePass( module, StageKind.Pixel, cpuDriven ).Stage.Spirv, "the CPU-driven stage compiles first" );

			var expected = Assert.ThrowsException<ShaderCompileException>( () => separate.CompilePass( module, StageKind.Pixel, gpuDriven ) );
			var error = Assert.ThrowsException<ShaderCompileException>( () => sharing.CompilePass( module, StageKind.Pixel, gpuDriven ) );
			StringAssert.Contains( expected.Errors, "reads $Globals (g_flTestTint)" );
			Assert.AreEqual( expected.Errors, error.Errors );
		}
	}

	/// <summary>A folder outside the engine's shaders, where an author's modules are.</summary>
	static string AuthorFolder()
	{
		var folder = Path.Combine( Path.GetTempPath(), "sbox-author-gpudriven-test" );
		Directory.CreateDirectory( folder );
		return folder;
	}

	/// <summary>A new-shader template's text (game/templates, beside the engine's content).</summary>
	static string Template( string shaders, string name )
	{
		var path = Path.Combine( Path.GetDirectoryName( Path.GetDirectoryName( shaders ) ), "templates", name );
		if ( !File.Exists( path ) ) Missing.Content( $"No {name} template" );
		return File.ReadAllText( path );
	}

	/// <summary>
	/// The GPU-driven split is engine-internal: an author's module, or a file it includes, that names the GPU-driven define or
	/// directive doesn't compile, and says why. A comment naming them is fine, and the engine's own modules declare their forms as before.
	/// </summary>
	[TestMethod]
	public void AnAuthorNamingTheGpuDrivenSwitchIsAnError()
	{
		var (_, shaders) = Compiler();
		var folder = AuthorFolder();
		var path = Path.Combine( folder, "author_gpu_driven_test.shader" );

		var define = Assert.ThrowsException<ShaderCompileException>( () => PassModule.FromText( path, Module.Replace( "GpuDrivenVariant( 1 );", "" ), [shaders] ) );
		StringAssert.Contains( define.Errors, "BOREALIS_GPU_DRIVEN is engine-internal" );
		var directive = Assert.ThrowsException<ShaderCompileException>( () => PassModule.FromText( path, Module, [shaders] ) );
		StringAssert.Contains( directive.Errors, "line 15: GpuDrivenVariant is engine-internal" );

		var plain = Template( shaders, "graphics_pass.shader" );
		Assert.IsNotNull( PassModule.FromText( path, "// Not BOREALIS_GPU_DRIVEN, nor /* GpuDrivenVariant */\n" + plain, [shaders] ), "a comment naming them compiles" );

		File.WriteAllText( Path.Combine( folder, "author_gpu_driven_test.slangh" ), "#if BOREALIS_GPU_DRIVEN\n#endif\n" );
		var included = Module.Replace( "GpuDrivenVariant( 1 );", "" ).Replace( "#if ( BOREALIS_GPU_DRIVEN )", "#if 0" ).Replace( "#include \"sbox/vertex.slangh\"", "#include \"sbox/vertex.slangh\"\n#include \"author_gpu_driven_test.slangh\"" );
		var include = Assert.ThrowsException<ShaderCompileException>( () => PassModule.FromText( path, included, [shaders] ) );
		StringAssert.EndsWith( include.Path, "author_gpu_driven_test.slangh" );
		StringAssert.Contains( include.Errors, "BOREALIS_GPU_DRIVEN is engine-internal" );

		var engine = PassModule.FromText( Path.Combine( shaders, "gpu_driven_globals_test.shader" ), Module, [shaders] );
		Assert.IsTrue( engine.HasGpuDriven( StageKind.Vertex ) && !engine.GeneratesGpuDriven, "an engine module declares its own form" );
	}

	/// <summary>
	/// An author's graphics pass (the new-shader template) gets a GPU-driven form it never wrote: generated from its own vertex
	/// and pixel stages as a package shader's is, compiling in each mode with no <c>$Globals</c>. A compute module and surfaces get none.
	/// </summary>
	[TestMethod]
	public void AnAuthorsGraphicsPassGetsAGeneratedGpuDrivenForm()
	{
		var (compiler, shaders) = Compiler();
		var folder = AuthorFolder();
		var module = PassModule.FromText( Path.Combine( folder, "author_graphics_pass_test.shader" ), Template( shaders, "graphics_pass.shader" ), [shaders] );
		Assert.IsTrue( module.GeneratesGpuDriven );
		Assert.IsTrue( module.HasGpuDriven( StageKind.Vertex ) && module.HasGpuDriven( StageKind.Pixel ) );

		foreach ( var stage in new[] { StageKind.Vertex, StageKind.Pixel } )
		{
			var gpuDriven = SlangCompiler.OfflineCombinations( module, stage ).Where( v => v.GetValueOrDefault( PassModule.GpuDrivenCombo ) == 1 ).ToList();
			Assert.IsTrue( gpuDriven.Count > 0, $"{stage}: the offline compile makes its GPU-driven form" );
			foreach ( var values in gpuDriven )
			{
				var compiled = compiler.CompilePass( module, stage, values ).Stage;
				Assert.IsNotNull( compiled.Spirv, $"{stage} {string.Join( ' ', values.Select( v => $"{v.Key}={v.Value}" ) )}: the generated form compiles" );
				Assert.IsFalse( compiled.Bindings.Any( b => b.Kind == BindingKind.Globals ), $"{stage}: and reads no $Globals" );
			}
		}

		foreach ( var other in new[] { "compute.shader", "material.shader", "unlit.shader" } )
			Assert.IsFalse( PassModule.FromText( Path.Combine( folder, "author_" + other ), Template( shaders, other ), [shaders] ).GeneratesGpuDriven, $"{other} gets no GPU-driven form" );
	}
}

