using Borealis.Backend;
using Borealis.Source2;
using Sandbox.ShaderCompiler;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// A vertex stage that walks the light clusters (vertex-lit ambient) compiled as a device without wave operations in vertex
/// shaders asks for it (<see cref="PassModules.NoVertexWaves"/>): no subgroup operations, and the envmap cube it reads at a
/// cluster item (per lane there, not wave-uniform) is read at a non-uniform index. Compiled as other devices ask, the wave
/// path keeps its subgroup operations. Compiles only; no device.
/// </summary>
[TestClass]
public class ClusterVertexWavesTests
{
	const string Module = """
		#include "sbox/pass.slangh"
		Mode( Default );
		#include "sbox/system.slangh"
		#include "sbox/view.slangh"
		#include "sbox/math.slangh"
		#include "sbox/classes/env_map.slangh"
		#include "sbox/classes/light.slangh"
		#include "sbox/classes/ambient_light.slangh"
		struct VS_INPUT { float3 vPositionWs : POSITION < Semantic( PosXyz ); >; float3 vNormalWs : NORMAL < Semantic( Normal ); >; };
		struct PS_INPUT { float4 vPositionPs : SV_Position; float3 vColor : COLOR0; };
		#if ( PROGRAM == VFX_PROGRAM_VS )
		[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i )
		{
			PS_INPUT o;
			o.vPositionPs = float4( i.vPositionWs, 1.0 );
			o.vColor = CLUSTER_WALK;
			return o;
		}
		#endif
		#if ( PROGRAM == VFX_PROGRAM_PS )
		[shader( "pixel" )] float4 MainPs( PS_INPUT i ) : SV_Target0 { return float4( i.vColor, 1.0 ); }
		#endif
		""";

	/// <summary>Each cluster walk a vertex stage can make: the envmaps' specular, and the vertex ambient (BoBiCo's).</summary>
	[TestMethod]
	[DataRow( "EnvMap::From( i.vPositionWs, o.vPositionPs, i.vNormalWs, float2( 1.0, 1.0 ) )" )]
	[DataRow( "AmbientLight::FromEnvMapProbe( i.vPositionWs, o.vPositionPs, i.vNormalWs )" )]
	public void VertexClusterWalkWithoutWavesReadsCubesNonUniform( string walk )
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "classes", "cluster_culling.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );
		var shaders = Path.Combine( core, "shaders" );

		var module = PassModule.FromText( Path.Combine( Path.GetTempPath(), "cluster_vertex_waves.shader" ), Module.Replace( "CLUSTER_WALK", walk, StringComparison.Ordinal ), [shaders] );
		var compiler = new SlangCompiler( native, [shaders] );

		var without = Count( compiler.CompilePass( module, StageKind.Vertex, new Dictionary<string, int> { [PassModules.NoVertexWaves] = 1 } ).Stage.Spirv );
		Assert.AreEqual( 0, without.GroupOps, "no subgroup operations in the vertex stage" );
		Assert.IsTrue( without.NonUniform > 0, "the cube is read at a non-uniform index" );

		var with = Count( compiler.CompilePass( module, StageKind.Vertex, new Dictionary<string, int>() ).Stage.Spirv );
		Assert.IsTrue( with.GroupOps > 0, "the wave path steps the wave together" );
	}

	/// <summary>The subgroup instructions (OpGroupNonUniform*) and NonUniform decorations in a SPIR-V module.</summary>
	static (int GroupOps, int NonUniform) Count( byte[] spirv )
	{
		var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( spirv );
		Assert.AreEqual( 0x07230203u, words[0], "SPIR-V" );
		int groupOps = 0, nonUniform = 0;
		for ( var i = 5; i < words.Length; )
		{
			var count = (int)(words[i] >> 16);
			var opcode = words[i] & 0xFFFF;
			if ( opcode is >= 333 and <= 366 ) groupOps++;
			if ( opcode == 71 && count >= 3 && words[i + 2] == 5300 ) nonUniform++;
			i += Math.Max( count, 1 );
		}
		return (groupOps, nonUniform);
	}
}
