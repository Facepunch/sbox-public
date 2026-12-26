using Sandbox;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

/// <summary>Slang surface functions and the preview shader that calls them.</summary>
internal sealed record GraphPass( string Shader, string Forward = null )
{
	// The standard surface pass needs derivatives for interpolated vertex colors.
	internal const string ColorDerivatives = """
		#if defined( SURFACE_VARYINGS ) && ( PROGRAM == VFX_PROGRAM_PS )
		void SurfaceVaryingsDerivatives( SurfaceVaryings v, out SurfaceVaryings dx, out SurfaceVaryings dy )
		{
		    dx = {}; dy = {};
		    dx.Color = ddx( v.Color ); dy.Color = ddy( v.Color );
		}
		#endif
		""";
}

/// <summary>Borealis compilation shared by the Preview dock and MCP. Hash the source on the generation worker.</summary>
internal readonly struct GraphShader( string source, GraphPass pass = null )
{
	public string Name { get; } = (pass == null ? "shadergraph/" : "shadergraph/preview/") + GraphAssets.Revision( source );

	public Task<Shader> CompileAsync( CancellationToken token = default )
	{
		if ( pass == null ) return Shader.CompileAsync( Name, source, token );

		// Import the generated surface so Borealis reflects its per-draw attributes just as it
		// does for the standard passes. Keep concurrent previews in separate module directories.
		var files = Sandbox.FileSystem.CreateMemoryFileSystem();
		var path = $"{Name}/preview.shader";
		files.CreateDirectory( Name );
		files.WriteAllText( $"{Name}/graph.slang", source );
		if ( pass.Forward != null ) files.WriteAllText( $"{Name}/forward.slang", pass.Forward );
		files.WriteAllText( path, pass.Shader );
		return Shader.CompileFileAsync( files, path, token );
	}
}

internal sealed partial class SurfaceCompiler
{
	private enum PreviewPixel { Albedo, Lit, Masked }
	private static readonly GraphPass AlbedoPass = BuildPass( PreviewPixel.Albedo );
	private static readonly GraphPass LitPass = BuildPass( PreviewPixel.Lit );

	private GraphPass PreviewPass( bool socket )
	{
		var blend = socket ? BlendMode.Opaque : settings.Blend;
		bool albedoOnly = socket || settings.Shading == ShadingModel.Unlit && blend == BlendMode.Opaque;
		if ( blend == BlendMode.Opaque && !usesMeshColor && !usesSecondaryUv && !usesDerivatives &&
			settings.Shading != ShadingModel.Advanced )
			return albedoOnly ? AlbedoPass : LitPass;

		var defines = new StringBuilder();
		if ( usesSecondaryUv ) defines.AppendLine( "#define SURFACE_SECONDARY_UV 1" );
		if ( !socket && settings.Shading == ShadingModel.Advanced )
		{
			var output = graph.MaterialOutput;
			if ( HasMaterialWire( output, "Light" ) ) defines.AppendLine( "#define SURFACE_LIGHT_HOOK 1" );
			if ( HasMaterialWire( output, "Composite" ) ) defines.AppendLine( "#define SURFACE_COMPOSITE 1" );
			if ( HasMaterialWire( output, "SssMask" ) ) defines.AppendLine( "#define S_SUBSURFACE_SCATTERING SUBSURFACE_SCATTERING_WRAP" );
			if ( HasMaterialWire( output, "Transmission" ) ) defines.AppendLine( "#define S_TRANSMISSIVE 1" );
			if ( HasMaterialWire( output, "TwoLobeSpecularRatio" ) || HasMaterialWire( output, "SecondLobeRoughness" ) )
				defines.AppendLine( "#define S_TWO_LOBE_SPECULAR 1" );
		}

		if ( usesMeshColor ) defines.AppendLine( "#define SURFACE_VARYINGS 1" );
		var pixel = albedoOnly ? PreviewPixel.Albedo : blend == BlendMode.Masked ? PreviewPixel.Masked : PreviewPixel.Lit;
		return BuildPass( pixel, defines.ToString(), SecondaryUvStream, usesDerivatives, usesMeshColor );
	}

	private const string EvaluateSurface = """
		    SurfacePixelInput input = SurfaceInputOf( i );
		    SurfaceOutput output = SurfaceStart( input );
		    LoadMaterial<SurfaceType>().Evaluate( input, output );
		""";

	// Match the color pass's coverage so a hole in a cutout never occludes the ground behind it.
	private const string MaskedDepth = $$"""
		[shader( "pixel" )]
		float4 DepthPs( SurfaceVertexOutput i, bool front : SV_IsFrontFace ) : SV_Target0
		{
		    s_SurfaceFrontFace = front;
		{{EvaluateSurface}}
		    return float4( 0, 0, 0, SurfaceAlphaTest( output, output.Opacity, input.Uv ) );
		}
		""";

	private static string PixelBody( PreviewPixel pixel ) => pixel switch
	{
		PreviewPixel.Albedo => EvaluateSurface + "\n    return float4( output.Albedo, 1 );",
		_ => $"    return SurfaceForward( i, LoadMaterial<SurfaceType>(), 0, {(pixel == PreviewPixel.Masked ? "true" : "false")} );"
	};

	// Keep lighting, vertex transforms and normal mapping in the engine's standard surface functions.
	private static GraphPass BuildPass( PreviewPixel pixel, string defines = null, string secondaryUv = null,
		bool screenDerivatives = false, bool color = false )
	{
		bool masked = pixel == PreviewPixel.Masked;
		// Keep engine includes in a Slang module. The material metadata reader
		// only needs the entry points and flags, even after an editor restart.
		var forward = $$"""
			{{defines}}
			#define S_ALPHA_TEST {{(masked ? 1 : 0)}}
			import graph;
			typealias SurfaceType = GraphSurface;
			#include "sbox/surface_passes.slangh"

			{{GraphPass.ColorDerivatives}}
			""";

		var shader = $$"""
			#if MATERIAL_INPUTS
			BoolAttribute( ScreenDerivatives, {{(screenDerivatives ? "true" : "false")}} );
			#endif

			import graph;
			import forward;
			import sbox.surface;
			import sbox.material;
			[Material]{{secondaryUv}}{{(masked ? "[AlphaTest]" : "")}} public struct GraphPreview {}

			#if ( PROGRAM == 1 ) // Vertex stage
			[shader( "vertex" )]
			SurfaceVertexOutput MainVs( VS_INPUT i{{(color ? ", float4 color : COLOR0" : "")}} )
			{
			    SurfaceVaryings v = {};
			    {{(color ? "v.Color = color;" : "")}}
			    return SurfaceVertexMain( i, v );
			}
			#else
			{{(masked ? MaskedDepth : "")}}
			[shader( "pixel" )]
			float4 MainPs( SurfaceVertexOutput i, bool front : SV_IsFrontFace ) : SV_Target0
			{
			    s_SurfaceFrontFace = front;
			{{PixelBody( pixel )}}
			}
			#endif
			""";
		return new( shader, forward );
	}
}
