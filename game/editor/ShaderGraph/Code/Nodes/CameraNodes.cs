namespace Editor.ShaderGraph;

public enum ScreenCoordinateMode
{
	[Title( "UV" ), Icon( "texture" ), Description( "Viewport coordinates from 0 to 1, starting at the top left." )] UV,
	[Icon( "center_focus_strong" ), Description( "Move the origin to the center. The edges are at -1 and 1." )] Center,
	[Icon( "grid_on" ), Description( "Repeat square tiles around the center, twice along the viewport height." )] Tiled,
	[Icon( "straighten" ), Description( "Render target pixels, including the viewport offset. Use for scene depth." )] Pixel
}

public enum SceneDepthMode
{
	[Icon( "layers" ), Description( "Read the depth buffer before conversion to distance." )] Raw,
	[Icon( "visibility" ), Description( "Distance along the camera's forward axis in world units." )] Eye,
	[Title( "Linear 0-1" ), Icon( "gradient" ), Description( "Divide eye depth by the far plane distance and clamp to 0 through 1." )] Linear01
}

internal static class CameraNodes
{
	internal static NodeDefinition Camera => new( "Camera", [], ["WorldPosition", "Direction", "NearPlane", "FarPlane"],
		(c, _, output) => output switch
		{
			"WorldPosition" => new( c.PostProcess ? "g_vCameraPositionWs" : "i.Camera", 3 ),
			"Direction" => new( c.PostProcess ? "g_vCameraDirWs" : "i.CameraDirection", 3 ),
			"NearPlane" => new( c.PostProcess ? "g_flNearPlane" : "i.NearPlane" ),
			_ => new( c.PostProcess ? "g_flFarPlane" : "i.FarPlane" )
		}, OutputWidths: [3, 3, 1, 1], Category: "Camera" )
		{
			IsContextInput = true, PixelOutputs = ["Direction", "NearPlane", "FarPlane"],
			PortLabels = new() { [("WorldPosition", true)] = "World Position", [("NearPlane", true)] = "Near Plane", [("FarPlane", true)] = "Far Plane" },
			Description = "Read the camera position and direction in world space and the distances to its near and far planes.",
			OutputDescriptions = new()
			{
				["WorldPosition"] = "Camera origin in world space.",
				["Direction"] = "Camera forward direction in world space.",
				["NearPlane"] = "Distance from the camera to its near clipping plane in world units.",
				["FarPlane"] = "Distance from the camera to its far clipping plane in world units."
			}
		};

	internal static NodeDefinition ScreenCoordinate => new( "ScreenCoordinate", [], ["Result"],
		(c, node, _) => c.ScreenCoordinates( node ), ResultWidth: 2, Category: "Input", Title: "Screen Coordinate",
		Aliases: ["Screen UV", "Centered Screen Position", "Tiled Screen Position"] )
		{
			PixelOnly = true, Choices = [Coordinates],
			Description = "Get viewport UVs, coordinates relative to the center, square tiles or pixel coordinates."
		};

	internal static readonly ShaderChoice Coordinates = new ShaderChoice<ScreenCoordinateMode>( "CoordinateMode" )
		{ Description = "Choose the origin, range and units for the screen coordinates." };

	internal static NodeDefinition ScreenPosition => new( "ScreenPosition", [], ["XYZ", "XY", "Z", "W", "Raw"],
		(c, _, output) => c.ScreenPosition( output ), OutputWidths: [3, 2, 1, 1, 4], Category: "Camera" )
		{
			PixelOnly = true, Description = "Read the pixel position and depth. Use Screen Coordinate for centered or tiled UVs.",
			OutputDescriptions = new()
			{
				["XYZ"] = "Pixel position in XY and depth in Z.",
				["XY"] = "Pixel coordinates for the Pixel Position input on depth nodes.",
				["Z"] = "Depth of this pixel in the viewport depth range. Use Linear Depth for view-space distance.",
				["W"] = "Reciprocal clip-space W at this pixel.",
				["Raw"] = "Projective screen position before division by W. Divide XY by W to recover viewport UVs."
			}
		};

	internal static readonly ShaderChoice DepthUnits = new ShaderChoice<SceneDepthMode>( "DepthMode" )
		{ Description = "Choose raw depth, distance in world units or a fraction of the far plane distance." };

	internal static NodeDefinition Depth( bool linear ) => new NodeDefinition( linear ? "LinearDepth" : "Depth", ["UV"], ["Out"],
		(c, node, _) => c.SceneDepth( node, linear ), InputWidth: 2, ResultWidth: 1, Category: "Camera",
		Aliases: linear ? ["Eye Depth"] : ["Scene Depth", "Linear 01", "Raw Depth"] )
		{
			PixelOnly = true, Choices = linear ? [] : [DepthUnits],
			PortLabels = new() { [("UV", false)] = "Pixel Position" },
			InputDescriptions = new() { ["UV"] = "Render target pixels. Connect Screen Position XY or leave empty for the current pixel." },
			Description = linear ? "Read scene depth along the camera's forward axis in world units."
				: "Sample scene depth as raw depth, eye distance or linear depth from 0 to 1."
		};
}

internal sealed partial class SurfaceCompiler
{
	private string Pixel => PostProcess ? "i.Position" : "i.ScreenPosition";
	private string PixelCoordinates => PostProcess ? "i.Position.xy" : "i.ScreenPosition.xy";
	private string ViewportUv => PostProcess ? "i.Uv" : "(i.ScreenPosition.xy - i.ViewportOffset) / i.ViewportSize";

	internal Value ScreenPosition( string output ) => output == "Raw"
		? new( $"float4( {ViewportUv}, {Pixel}.z, 1.0 ) / {Pixel}.w", 4 )
		: new( $"{Pixel}.{output.ToLowerInvariant()}", output.Length );

	internal Value ScreenCoordinates( GraphNode node ) =>
		new( SelectChoice( node, CameraNodes.Coordinates, CoordinateExpression ), 2 );

	private string CoordinateExpression( int index )
	{
		var size = PostProcess ? "g_vViewportSize" : "i.ViewportSize";
		return (ScreenCoordinateMode)index switch
		{
			ScreenCoordinateMode.Center => $"{ViewportUv} * 2.0 - 1.0",
			ScreenCoordinateMode.Tiled => $"frac( ({ViewportUv} * 2.0 - 1.0) * float2( {size}.x / {size}.y, 1.0 ) )",
			ScreenCoordinateMode.Pixel => PixelCoordinates,
			_ => ViewportUv
		};
	}

	internal Value SceneDepth( GraphNode node, bool linear )
	{
		// The legacy socket is named UV, but its coordinates are render-target pixels.
		var pixel = ConnectedInput( node, "UV" )?.As( 2 ) ?? PixelCoordinates;
		if ( !PostProcess ) Declare( "resource:depth", Sky
			? "Texture2D sg_depth < Attribute( \"DepthChainDownsample\" ); >;"
			: "[Attribute( \"DepthChainDownsample\" )] Texture2D sg_depth;" );
		var depth = PostProcess ? $"Depth::Get( {pixel} )" : $"sg_depth.Load( int3( {pixel}, 0 ) ).r";
		if ( linear ) return new( EyeDepth( pixel, depth ) );

		var mode = CameraNodes.DepthUnits;
		if ( !preview && mode.Read( node ) == (int)SceneDepthMode.Raw ) return new( depth );

		// One depth sample serves every mode in the live preview.
		if ( preview ) depth = Local( new( depth ) ).Code;
		var eye = EyeDepth( pixel, depth );
		if ( preview ) eye = Local( new( eye ) ).Code;
		var far = PostProcess ? "g_flFarPlane" : "i.FarPlane";
		return new( SelectChoice( node, mode, index => (SceneDepthMode)index switch
		{
			SceneDepthMode.Eye => eye,
			SceneDepthMode.Linear01 => $"saturate( {eye} / {far} )",
			_ => depth
		} ) );
	}

	private string EyeDepth( string pixel, string depth )
	{
		// Oblique projections also depend on the sampled pixel's position in the viewport.
		if ( PostProcess ) return $"Depth::Linearize( Depth::Normalize( {depth} ), {pixel} - g_vViewportOffset )";
		var xy = $"(({pixel} - i.ViewportOffset) / i.ViewportSize) * float2( 2, -2 ) + float2( -1, 1 )";
		var z = $"saturate( ({depth} - i.DepthRange.x) / max( i.DepthRange.y - i.DepthRange.x, 1e-6 ) )";
		var view = Local( new( $"mul( i.ProjectionToView, float4( {xy}, {z}, 1 ) )", 4 ) );
		return $"-{view.Code}.z / {view.Code}.w";
	}
}
