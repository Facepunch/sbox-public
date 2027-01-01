using System;

namespace Editor.ShaderGraph;

internal sealed partial class SurfaceCompiler
{
	private const string SkyProjection = "i.Uv = float2( atan2( -i.View.y, -i.View.x ) * 0.15915494 + 0.5, acos( clamp( -i.View.z, -1.0, 1.0 ) ) * 0.31830989 );";

	// The sky layer draws a position-only cube with a standalone pass. It has no
	// surface material record, so bind the graph's parameters and textures directly.
	private string GenerateSky( GraphNode material )
	{
		Import( "sbox.surface" );
		Include( "sbox/pass.slangh" );
		Include( "sbox/view_environment.slangh" );
		Include( "sbox/sky.slangh" );
		header.AppendLine( """

			Mode( Forward );
			BoolAttribute( sky, true );
			RenderState( DepthWriteEnable, false );
			RenderState( DepthFunc, GREATER_EQUAL );
			RenderState( CullMode, NONE );
			float3 sg_skyTint < Attribute( "SkyTint" ); Default3( 1, 1, 1 ); >;

			""" );

		body.AppendLine( """
			struct SkyVertex
			{
			    float4 position : SV_Position;
			    float3 direction : TEXCOORD0;
			};

			[shader( "vertex" )]
			SkyVertex MainVs( float3 position : POSITION )
			{
			    SkyVertex v;
			    v.position = Position3WsToPs( g_vCameraPositionWs.xyz + position * (g_flNearPlane + g_flFarPlane) );
			    v.direction = ComputeSkyLookupInterpolant( position, false );
			    return v;
			}

			[shader( "pixel" )]
			float4 MainPs( SkyVertex v ) : SV_Target0
			{
			    SurfaceInput<NoVaryings> i = {};
			    i.View = -normalize( v.direction );
			    i.Camera = g_vCameraPositionWs.xyz;
			    i.CameraDirection = g_vCameraDirWs.xyz;
			    i.NearPlane = g_flNearPlane;
			    i.FarPlane = g_flFarPlane;
			    i.ProjectionToView = g_matProjectionToView;
			    i.Position = i.Camera - i.View * g_flFarPlane;
			    i.Time = g_flTime;
			    i.FrontFace = true;
			    i.SunDirection = g_DirectionalLightDirection.xyz;
			    i.SunColor = g_DirectionalLightColor.rgb;
			    i.ViewportSize = g_vViewportSize;
			    i.ViewportOffset = g_vViewportOffset;
			    i.DepthRange = float2( g_flViewportMinZ, g_flViewportMaxZ );
			    i.ScreenPosition = v.position;
			    i.ScreenUv = (v.position.xy - i.ViewportOffset) / i.ViewportSize;
			""" );
		body.Append( "    " ).AppendLine( SkyProjection );
		var color = MaterialInput( material, MaterialInputs.Albedo );
		body.AppendLine( $"    return float4( ({color}) * sg_skyTint, 1.0 );" ).AppendLine( "}" );
		WriteTextureFields();
		return Finish();
	}

	private void WriteSkyParameter( GraphNode model, string name, string key, int width, string literal, NumberKind kind )
	{
		// The material schema reads numeric defaults even for checkboxes.
		if ( kind == NumberKind.Bool ) literal = literal == "true" ? "1" : "0";
		var type = kind.SlangType( width );
		var value = width == 1 ? $"Default( {literal} )" : $"Default{width}{literal.AsSpan( type.Length )}";
		fields.Append( $"{type} {key} < {value}; " );
		if ( model.UsesRenderAttribute ) fields.Append( $"Attribute( \"{Escape( name )}\" ); " );
		else
		{
			fields.Append( $"UiGroup( \"{Escape( model.MaterialGroup( "Parameters" ) )}\" ); " );
			if ( model.ControlType == NumericControl.Color ) fields.Append( "UiType( Color ); " );
			AppendParameterSettings( model, width, kind );
		}
		fields.AppendLine( ">;" );
	}

	private void WriteSkyTexture( GraphNode node, TextureSlot slot, string name )
	{
		var kind = slot.Source.Kind == "TextureSampler" ? "Texture2D" : slot.Source.Kind;
		var read = slot.SrgbRead ? "true" : "false";
		if ( slot.Attribute || kind is "Texture3D" or "Texture2DArray" )
		{
			fields.AppendLine( $"{kind} {slot.Field} < Attribute( \"{Escape( name )}\" ); SrgbRead( {read} ); >;" );
			return;
		}

		var suffix = node.TextureSuffix;
		GraphDocument.CheckTextureSuffix( node, suffix );
		if ( suffix.Length > 0 ) suffix = "_" + suffix;
		var processor = TextureProcessor.Options[TextureProcessor.Read( node )];
		if ( processor is "Automatic" or "None" ) processor = "";
		var format = TextureFormat.Options[TextureFormat.Read( node )];
		var input = "Texture" + name;
		var space = slot.SrgbInput ? "Srgb" : "Linear";
		var color = slot.Source.Fallback;
		var file = slot.Source.Path;
		var fallback = file.Length > 0 ? $"DefaultFile( \"{Escape( file )}\" )" :
			$"Default4( {Number( color.r )}, {Number( color.g )}, {Number( color.b )}, {Number( color.a )} )";
		fields.AppendLine( $"CreateInput{kind}( {input}, {space}, 8, \"{processor}\", \"{suffix}\", \"{Escape( node.MaterialGroup( "Textures" ) )}\", {fallback} );" );
		fields.AppendLine( $"Create{kind}( {slot.Field} ) < Channel( RGBA, Box( {input} ), {(slot.SrgbRead ? "Srgb" : "Linear")} ); OutputFormat( {format} ); SrgbRead( {read} ); >;" );
	}
}
