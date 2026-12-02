using Borealis.Backend;
using Borealis.Source2;
using Sandbox.ShaderCompiler;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// A <c>.shader</c> written flat (docs/reference/borealis-pass-modules.md): its vertex, pixel and compute entry points side by
/// side with no <c>PROGRAM</c> conditionals. Each stage's compile leaves out the other stages' entries and the functions and
/// globals it doesn't use (<see cref="EntryStages"/>); combos declared inside an entry are that stage's. Compiles only; no device.
/// </summary>
[TestClass]
public class FlatShaderTests
{
	const string Flat = """
		#include "sbox/pass.slangh"
		Mode( Default );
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

		#include "sbox/vertex.slangh"
		#include "sbox/pixel.slangh"

		float4 g_vTint < Attribute( "Tint" ); Default4( 1, 1, 1, 1 ); >;
		float g_flPush < Attribute( "Push" ); >;

		float3 Pushed( float3 position ) { return position + g_flPush; }
		float4 Tinted( float4 color ) { return color * g_vTint; }

		[shader( "vertex" )] PixelInput MainVs( VertexInput i )
		{
			DynamicCombo( D_PUSH, 0..1, Sys( ALL ) );
			PixelInput o = ProcessVertex( i );
			#if D_PUSH
				o.vPositionWs = Pushed( o.vPositionWs );
			#endif
			return FinalizeVertex( o );
		}

		[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
		{
			DynamicCombo( D_TINT, 0..1, Sys( ALL ) );
			float4 color = float4( i.vPositionWithOffsetWs, i.face ? 1 : 0 );
			#if D_TINT
				color = Tinted( color );
			#endif
			return color;
		}
		""";

	[TestMethod]
	public void EachStageReadsItsOwnEntryAndWhatItUses()
	{
		var vertex = EntryStages.For( Flat, StageKind.Vertex );
		var pixel = EntryStages.For( Flat, StageKind.Pixel );
		Assert.AreEqual( Flat.Split( '\n' ).Length, vertex.Split( '\n' ).Length, "lines number as written" );

		StringAssert.Contains( vertex, "MainVs" );
		Assert.IsFalse( vertex.Contains( "MainPs", StringComparison.Ordinal ) );
		StringAssert.Contains( vertex, "g_flPush" );
		Assert.IsFalse( vertex.Contains( "g_vTint", StringComparison.Ordinal ), "the pixel stage's global isn't the vertex stage's" );
		Assert.IsFalse( vertex.Contains( "Tinted", StringComparison.Ordinal ) );

		StringAssert.Contains( pixel, "MainPs" );
		Assert.IsFalse( pixel.Contains( "MainVs", StringComparison.Ordinal ) );
		StringAssert.Contains( pixel, "g_vTint" );
		Assert.IsFalse( pixel.Contains( "g_flPush", StringComparison.Ordinal ) );
		Assert.IsFalse( pixel.Contains( "Pushed", StringComparison.Ordinal ) );

		// Types and declarations stay in both
		StringAssert.Contains( vertex, "struct PixelInput" );
		StringAssert.Contains( pixel, "Mode( Default );" );
	}

	[TestMethod]
	public void CombosInAnEntryAreItsStages()
	{
		var module = PassModule.FromText( "flat.shader", Flat, Shaders() );
		Assert.IsTrue( module.Has( StageKind.Vertex ) );
		Assert.IsTrue( module.Has( StageKind.Pixel ) );
		Assert.IsFalse( module.Has( StageKind.Compute ) );
		Assert.IsTrue( module.Combos( StageKind.Vertex ).Any( c => c.Name == "D_PUSH" ) );
		Assert.IsFalse( module.Combos( StageKind.Vertex ).Any( c => c.Name == "D_TINT" ) );
		Assert.IsTrue( module.Combos( StageKind.Pixel ).Any( c => c.Name == "D_TINT" ) );
		Assert.IsFalse( module.Combos( StageKind.Pixel ).Any( c => c.Name == "D_PUSH" ) );

		// The vertex headers' combo stays the vertex stage's, the pixel stage including them beside it
		Assert.IsFalse( module.Combos( StageKind.Pixel ).Any( c => c.Name == "D_BAKED_LIGHTING_FROM_LIGHTMAP" ) );
		Assert.IsTrue( module.Combos( StageKind.Vertex ).Any( c => c.Name == "D_BAKED_LIGHTING_FROM_LIGHTMAP" ) );
	}

	[TestMethod]
	public void FlatModuleCompilesEveryStageAndCombo()
	{
		var (compiler, shaders) = Compiler();
		var module = PassModule.FromText( Path.Combine( Path.GetTempPath(), "flat_shader_test.shader" ), Flat, [shaders] );
		foreach ( var (stage, combo) in new[] { (StageKind.Vertex, "D_PUSH"), (StageKind.Pixel, "D_TINT") } )
		{
			foreach ( var value in new[] { 0, 1 } )
			{
				var compiled = compiler.CompilePass( module, stage, new Dictionary<string, int> { [combo] = value } ).Stage;
				Assert.IsTrue( compiled.Spirv.Length > 0, $"{stage} {combo}={value}" );
			}
		}
	}

	/// <summary>An entry with two signatures in #if branches is left out whole, its branches balanced.</summary>
	[TestMethod]
	public void EntryInConditionalBranchesKeepsThemBalanced()
	{
		const string text = """
			#include "sbox/pass.slangh"
			[shader( "vertex" )] float4 MainVs() : SV_Position { return 0; }
			#if ( D_X )
			[shader( "pixel" )] float4 MainPs( out float depth : SV_Depth ) : SV_Target0
			#else
			[shader( "pixel" )] float4 MainPs() : SV_Target0
			#endif
			{
				return 1;
			}
			""";
		var vertex = EntryStages.For( text, StageKind.Vertex );
		Assert.IsFalse( vertex.Contains( "MainPs", StringComparison.Ordinal ) );
		StringAssert.Contains( vertex, "#if ( D_X )" );
		StringAssert.Contains( vertex, "#else" );
		StringAssert.Contains( vertex, "#endif" );
	}

	/// <summary>A module with PROGRAM conditionals (converted vfx, packages) keeps everything its conditionals keep.</summary>
	[TestMethod]
	public void ModuleWithProgramConditionalsIsReadAsWritten()
	{
		const string text = """
			#include "sbox/pass.slangh"
			float g_flUnused;
			#if ( PROGRAM == VFX_PROGRAM_PS )
			[shader( "pixel" )] float4 MainPs() : SV_Target0 { return 1; }
			#endif
			""";
		Assert.AreEqual( text, EntryStages.For( text, StageKind.Pixel ) );
		StringAssert.Contains( EntryStages.For( text, StageKind.Vertex ), "g_flUnused" );
	}

	static string[] Shaders() => [Compiler().Shaders];

	static (SlangCompiler Compiler, string Shaders) Compiler()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );
		var shaders = Path.Combine( core, "shaders" );
		return (new SlangCompiler( native, [shaders] ), shaders);
	}
}
