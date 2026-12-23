using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using System.IO;
using System.Runtime.InteropServices;

namespace BorealisVulkanTests;

/// <summary>
/// The view environment (the view set's one cbuffer) is laid out from one description (<c>ShaderAbi.ViewEnvironmentBlocks</c>):
/// every struct that fills a block is the block's size, and the shader's cbuffer, compiled here, has each block where the
/// description puts it and is the description's size. A block that drifted was cut short or zero-filled without a word.
/// </summary>
[TestClass]
public class ViewEnvironmentTests : GpuTest
{
	static readonly (string Block, Type Struct)[] Producers =
	[
		("PerViewConstantBufferVR_t", typeof( Borealis.ViewEnvironment.ViewConstantsVRData )),
		("ViewLightingConfigV2", typeof( Borealis.ViewEnvironment.LightingConfigData )),
		("DirectionalLightCB", typeof( Borealis.Shadows.GPUDirectionalLight )),
		("ClusteredLightingConstants", typeof( Borealis.Features.LightBinnerFeature.ClusterConstants )),
		("FogConstants", typeof( Borealis.FogConstants )),
		("DistantShadowCB", typeof( Borealis.Shadows.DistantShadowConstants )),
	];

	[TestMethod]
	public void EveryBlockIsFilledByAStructOfItsSize()
	{
		CollectionAssert.AreEqual( ShaderAbi.ViewEnvironmentBlocks.Select( b => b.Attribute ).ToArray(), Producers.Select( p => p.Block ).ToArray(), "every block has its struct" );
		foreach ( var (block, type) in Producers )
		{
			var size = ShaderAbi.ViewEnvironmentBlocks.Single( b => b.Attribute == block ).Size;
			Assert.AreEqual( size, Marshal.SizeOf( type ), $"{type.Name} fills {block}" );
		}

		var last = ShaderAbi.ViewEnvironmentBlocks[^1];
		Assert.AreEqual( 5520, ShaderAbi.ViewEnvironmentLookupsOffset, "keep the lookup offset for existing shaders" );
		Assert.AreEqual( ShaderAbi.ViewEnvironmentLookupsOffset + 16, last.Offset );
		Assert.AreEqual( last.Offset + last.Size, ShaderAbi.ViewEnvironmentSize );
	}

	/// <summary>A read of every member of <c>sbox/view_environment.slangh</c>'s cbuffer, summed as floats: its first element and component.</summary>
	static string EveryMember( Borealis.Content.ContentFiles content )
	{
		// The header the backend compiles against: the first content root that has it (a game/core checkout's, or an
		// installation's core folder)
		var header = content.Roots.Select( root => Path.Combine( root, "shaders", "sbox", "view_environment.slangh" ) ).FirstOrDefault( File.Exists );
		if ( header is null ) Missing.Content( "no content root has shaders/sbox/view_environment.slangh" );
		var text = File.ReadAllText( header );
		var start = text.IndexOf( "cbuffer ViewEnvironment", StringComparison.Ordinal );
		var body = text[start..text.IndexOf( "};", start, StringComparison.Ordinal )];
		var reads = new List<string>();
		foreach ( System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches( body, @"^\s*(bool|int|uint|float)(\d)?(x\d)?\s+(\w+)\s*(\[[^\]]*\])?\s*;", System.Text.RegularExpressions.RegexOptions.Multiline ) )
		{
			var read = m.Groups[4].Value + (m.Groups[5].Success ? "[0]" : "");
			if ( m.Groups[3].Success ) read += "[0][0]";
			else if ( m.Groups[2].Success ) read += ".x";
			reads.Add( $"(float)( {read} )" );
		}

		Assert.IsTrue( reads.Count > 50, $"found {reads.Count} members in the header" );
		return string.Join( " + ", reads );
	}

	/// <summary>
	/// Shader members whose names aren't the producer field's with the usual prefix (<see cref="BindingChecks.SameMember"/>,
	/// or the block's own prefix), and where in them the field is: by struct and field name. Lanes of a vector and elements
	/// of an array name their byte within the member.
	/// </summary>
	static readonly Dictionary<string, (string Member, int Byte)> Aliases = new()
	{
		["ViewConstantsVRData.VolumetricFogEnabled"] = ("g_bFogTypeEnabled", 0),
		["ViewConstantsVRData.GradientFogEnabled"] = ("g_bFogTypeEnabled", 4),
		["ViewConstantsVRData.CubemapFogEnabled"] = ("g_bFogTypeEnabled", 8),
		["ViewConstantsVRData.SphericalVignetteEnabled"] = ("g_bFogTypeEnabled", 12),
		["ViewConstantsVRData.AmbientOcclusionProxiesEnabled"] = ("g_bOtherFxEnabled", 0),
		["ViewConstantsVRData.ReflectionEnabled"] = ("g_bOtherFxEnabled", 4),
		["ViewConstantsVRData.Unused0"] = ("g_bOtherFxEnabled", 8),
		["ViewConstantsVRData.Unused1"] = ("g_bOtherFxEnabled", 12),
		["ViewConstantsVRData.CubeFogTextureIndex"] = ("g_nCubeFogTextureIndex", 0),
		["ViewConstantsVRData.Unused3"] = ("g_vXenAnimation", 0),
		["ViewConstantsVRData.GradientFogExponent"] = ("m_vGradientFogExponents", 0),
		["ViewConstantsVRData.GradientFogColorOpacity"] = ("g_vGradientFogColor_Opacity", 0),
		["ViewConstantsVRData.CubeFogOffsetScaleBiasExponent"] = ("g_vCubeFog_Offset_Scale_Bias_Exponent", 0),
		["ViewConstantsVRData.CubeFogHeightOffsetScaleExponentLog2Mip"] = ("g_vCubeFog_Height_Offset_Scale_Exponent_Log2Mip", 0),
		["ViewConstantsVRData.CubeFogSkyWsToOs"] = ("g_matvCubeFogSkyWsToOs", 0),
		["ViewConstantsVRData.SphericalVignetteOriginExponent"] = ("g_vSphericalVignetteOrigin_Exponent", 0),
		["ViewConstantsVRData.SphericalVignetteColorOpacity"] = ("g_vSphericalVignetteColor_Opacity", 0),
		["ViewConstantsVRData.VolFogVolumeScaleShiftNearRange"] = ("g_vVolFog_VolumeScale_Shift_Near_Range", 0),
		["ViewConstantsVRData.VolFogFromWorld0"] = ("g_mVolFogFromWorld", 0),
		["ViewConstantsVRData.VolFogFromWorld1"] = ("g_mVolFogFromWorld", 64),
		["GPUDirectionalLight.WorldToShadowMatrices0"] = ("g_DirectionalLightWorldToShadowViewMatrices", 0),
		["GPUDirectionalLight.WorldToShadowMatrices1"] = ("g_DirectionalLightWorldToShadowViewMatrices", 64),
		["GPUDirectionalLight.WorldToShadowMatrices2"] = ("g_DirectionalLightWorldToShadowViewMatrices", 128),
		["GPUDirectionalLight.WorldToShadowMatrices3"] = ("g_DirectionalLightWorldToShadowViewMatrices", 192),
		["GPUDirectionalLight.ShadowMapIndex"] = ("g_DirectionalLightShadowMapTextureIndex", 0),
		["GPUDirectionalLight.ShadowMaskTextureIndex"] = ("g_DirectionalLightScreenSpaceShadowIndex", 0),
		["GPUDirectionalLight.CascadeSphere0"] = ("g_DirectionalLightCascadeSpheres", 0),
		["GPUDirectionalLight.CascadeSphere1"] = ("g_DirectionalLightCascadeSpheres", 16),
		["GPUDirectionalLight.CascadeSphere2"] = ("g_DirectionalLightCascadeSpheres", 32),
		["GPUDirectionalLight.CascadeSphere3"] = ("g_DirectionalLightCascadeSpheres", 48),
		["ClusterConstants.Capacities"] = ("ClusterCapacitiesVec", 0),
	};

	// The prefix a block's members put before its producer's field names, beyond SameMember's
	static readonly Dictionary<string, string> BlockPrefixes = new()
	{
		["DirectionalLightCB"] = "g_DirectionalLight",
		["ClusteredLightingConstants"] = "Cluster",
		["FogConstants"] = "Fog",
		["DistantShadowCB"] = "g_Distant",
	};

	/// <summary>
	/// Where a producer's fields aren't where the shader reads them, within its block: each field is found by alias, by the
	/// block's prefix or by name (<see cref="BindingChecks.SameMember"/>), and one that isn't found is a problem too, so
	/// every field is accounted for.
	/// </summary>
	static List<string> Drift( Type type, (string Attribute, int Offset, int Size) block, Borealis.Shaders.SpirvMember[] members, string producer = null )
	{
		producer ??= type.Name;
		var problems = new List<string>();
		var fields = BindingChecks.FieldOffsets( type );
		Assert.IsNotNull( fields, $"{type.Name} has a fixed layout" );
		var inBlock = members.Where( m => m.Offset >= block.Offset && m.Offset < block.Offset + block.Size ).ToArray();
		var prefix = BlockPrefixes.GetValueOrDefault( block.Attribute );
		foreach ( var (name, offset) in fields )
		{
			var (memberName, extra) = Aliases.TryGetValue( $"{producer}.{name}", out var alias ) ? alias : (null, 0);
			var member = memberName is not null ? inBlock.FirstOrDefault( m => m.Name == memberName )
				: inBlock.FirstOrDefault( m => prefix is not null && m.Name == prefix + name || BindingChecks.SameMember( m.Name, name ) );
			if ( member.Name is null )
			{
				problems.Add( $"{block.Attribute}: {producer}.{name} has no member of the shader's to be checked against" );
				continue;
			}

			if ( member.Offset + extra != block.Offset + offset ) problems.Add( $"{block.Attribute}: {producer}.{name} is at {block.Offset + offset}, the shader reads it at {member.Name}{(extra != 0 ? $"+{extra}" : "")} ({member.Offset + extra})" );
		}

		return problems;
	}

	// FogConstants with its two sky texture indices swapped: two ints, so every size and block start is the same
	[StructLayout( LayoutKind.Sequential )]
	struct SwappedFogIndices
	{
		public System.Numerics.Vector4 Control, Distance, Height;
		public System.Numerics.Vector3 Color;
		public float OpacityScale;
		public System.Numerics.Vector4 HeightColor;
		public System.Numerics.Vector2 LayerParams, Sky;
		public System.Numerics.Vector4 SkyBlurRamp;
		public System.Numerics.Vector2 Sun, HeightSky;
		public System.Numerics.Vector4 SunSettings;
		public System.Numerics.Vector2 SkyFormat, HeightSkyFormat;
		public int HeightSkyTextureIndex, SkyTextureIndex;
		public float HeightSkyShared, DistanceMetric;
		public System.Numerics.Matrix4x4 SkyTransform, HeightSkyTransform;
	}

	// ViewConstantsVRData with its wind fields swapped: the same sizes and block starts, other bytes where the shader reads wind
	[StructLayout( LayoutKind.Sequential )]
	struct SwappedWind
	{
		public int VolumetricFogEnabled, GradientFogEnabled, CubemapFogEnabled, SphericalVignetteEnabled;
		public int AmbientOcclusionProxiesEnabled, ReflectionEnabled, Unused0, Unused1;
		public System.Numerics.Vector3 CubeFogTint;
		public int CubeFogTextureIndex;
		public System.Numerics.Vector4 Unused3;
		public System.Numerics.Vector4 WindStrengthFreqMulHighStrength, WindDirection;
	}

	// Reads every member of the cbuffer (READ_EVERY_MEMBER, from the header), so the compile keeps each one where it is
	const string ReadsEnvironment = """
		#include "sbox/pass.slangh"
		Mode( Default );
		#include "sbox/system.slangh"
		#if ( PROGRAM == VFX_PROGRAM_CS )
		#include "sbox/view.slangh"
		#include "sbox/view_environment.slangh"
		RWTexture2D<float4> Output < Attribute( "Output" ); >;
		[numthreads( 1, 1, 1 )]
		[shader( "compute" )] void MainCs( uint3 id : SV_DispatchThreadID )
		{
			Output[id.xy] = float4( READ_EVERY_MEMBER, 0, 0, 1 );
		}
		#endif
		""";

	[TestMethod]
	[TestCategory( "Slow" )]
	public void TheShadersCbufferFollowsTheDescription()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-view-environment-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		try
		{
			using var backend = new BackendDevice( Device );
			File.WriteAllText( Path.Combine( folder, "shaders", "reads_environment_test.shader" ), ReadsEnvironment.Replace( "READ_EVERY_MEMBER", EveryMember( backend.Content ) ) );
			backend.Passes.CacheFolder = Path.Combine( folder, "cache" );
			backend.Passes.UseOffline = false;
			backend.Content.Add( folder );
			using var drawer = new ShaderDrawer( backend );
			var shader = backend.Shaders.Load( "shaders/reads_environment_test.shader" );
			Assert.IsNotNull( shader, "the test module loads" );
			var compute = drawer.Variant( shader, new ShaderAttributes() ).Compute;

			var environment = compute.Reflection.Blocks.Single( b => b.Set == ShaderAbi.ViewSet && b.Binding == ShaderAbi.ConstantBuffer( 0 ) );
			var members = environment.Members;
			var end = members.Max( m => m.Offset + m.Size );
			Assert.AreEqual( ShaderAbi.ViewEnvironmentSize, (end + 15) & ~15, "the cbuffer's size" );

			var firsts = new[] { "g_bFogTypeEnabled", "NumLights", "g_DirectionalLightColor", "ClusterCounts", "FogControl", "g_DistantRight0" };
			for ( int i = 0; i < firsts.Length; i++ )
			{
				var block = ShaderAbi.ViewEnvironmentBlocks[i];
				Assert.AreEqual( block.Offset, members.Single( m => m.Name == firsts[i] ).Offset, $"{block.Attribute} starts with {firsts[i]}" );
			}

			Assert.AreEqual( ShaderAbi.ViewEnvironmentLookupsOffset, members.Single( m => m.Name == "g_vViewLookupIndices" ).Offset );

			// Every producer field is where the shader reads it
			var problems = new List<string>();
			foreach ( var (block, type) in Producers )
				problems.AddRange( Drift( type, ShaderAbi.ViewEnvironmentBlocks.Single( b => b.Attribute == block ), members ) );
			Assert.AreEqual( 0, problems.Count, string.Join( "\n", problems ) );

			// Two fields of one size swapped keep every size and block start: the field check is what sees it
			var wind = Drift( typeof( SwappedWind ), ShaderAbi.ViewEnvironmentBlocks[0], members, "ViewConstantsVRData" ).Where( p => !p.Contains( "no member", StringComparison.Ordinal ) ).ToList();
			Assert.AreEqual( 2, wind.Count, string.Join( "\n", wind ) );
			Assert.IsTrue( wind.All( p => p.Contains( "Wind", StringComparison.Ordinal ) ) );
			var fog = Drift( typeof( SwappedFogIndices ), ShaderAbi.ViewEnvironmentBlocks.Single( b => b.Attribute == "FogConstants" ), members, "FogConstants" );
			Assert.AreEqual( 2, fog.Count, string.Join( "\n", fog ) );
			Assert.IsTrue( fog.All( p => p.Contains( "SkyTextureIndex", StringComparison.Ordinal ) ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
