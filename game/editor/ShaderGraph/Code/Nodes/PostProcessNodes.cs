namespace Editor.ShaderGraph;

public static class PostProcessNodes
{
	/// <summary>Separate red and blue away from the screen center. Shift is measured in pixels at the left and right edges.</summary>
	[ShaderNode( IsPure = true, Domain = NodeDomain.PostProcess ), Category( "Post Process" ), Alias( "RGB Split", "Color Fringing" )]
	public static ShaderFunction ChromaticAberration() => new( 3,
		[ShaderInput.Uv(), new( "Shift", 1, "2" ), new( "Center", 2, "0.5" )],
		"""
		float2 offset = (Coords - Center) * 2.0 * Shift / g_vViewportSize;
		float r = g_tPostSceneColor.SampleLevel( g_sAniso, saturate( Coords + offset ), 0 ).r;
		float g = g_tPostSceneColor.SampleLevel( g_sAniso, saturate( Coords ), 0 ).g;
		float b = g_tPostSceneColor.SampleLevel( g_sAniso, saturate( Coords - offset ), 0 ).b;
		return float3( r, g, b );
		""" )
	{ ReadsSceneColor = true };

	/// <summary>Filter the scene with a weighted 3 by 3 kernel. Radius is the distance in pixels between samples.</summary>
	[ShaderNode( IsPure = true, Domain = NodeDomain.PostProcess ), Category( "Post Process" ), Alias( "Gaussian Blur" )]
	public static ShaderFunction SceneBlur() => new( 3, [ShaderInput.Uv(), new( "Radius", 1, "1" )],
		"""
		float2 stepSize = Radius / g_vViewportSize;
		float3 color = 0.0;
		for ( int y = -1; y <= 1; ++y )
		for ( int x = -1; x <= 1; ++x )
		{
		    float2 uv = saturate( Coords + float2( x, y ) * stepSize );
		    color += g_tPostSceneColor.SampleLevel( g_sAniso, uv, 0 ).rgb * ((2 - abs( x )) * (2 - abs( y )));
		}
		return color / 16.0;
		""" )
	{ ReadsSceneColor = true };

	/// <summary>Detect edges in scene luminance with a Sobel filter. Radius is measured in pixels. Use Strength to control the mask contrast.</summary>
	[ShaderNode( IsPure = true, Domain = NodeDomain.PostProcess ), Category( "Post Process" ), Alias( "Edge Detection", "Sobel", "Outline" )]
	public static ShaderFunction SceneEdges() => new( 1,
		[ShaderInput.Uv(), new( "Radius", 1, "1" ), new( "Strength", 1, "1" )],
		"""
		float2 gradient = 0.0;
		for ( int y = -1; y <= 1; ++y )
		for ( int x = -1; x <= 1; ++x )
		{
		    if ( x == 0 && y == 0 ) continue;
		    float2 uv = saturate( Coords + float2( x, y ) * Radius / g_vViewportSize );
		    float3 sampleColor = g_tPostSceneColor.SampleLevel( g_sAniso, uv, 0 ).rgb;
		    float luma = dot( sampleColor, float3( 0.2126, 0.7152, 0.0722 ) );
		    gradient += luma * float2( x * (2 - abs( y )), y * (2 - abs( x )) );
		}
		return saturate( length( gradient ) * Strength );
		""" )
	{ ReadsSceneColor = true };

	/// <summary>Boost fine detail by subtracting the four neighboring pixels from the center. Zero amount leaves the scene unchanged.</summary>
	[ShaderNode( IsPure = true, Domain = NodeDomain.PostProcess ), Category( "Post Process" ), Alias( "Sharpen", "Unsharp Mask" )]
	public static ShaderFunction SceneSharpen() => new( 3, [ShaderInput.Uv(), new( "Amount", 1, "0.5" )],
		"""
		float2 dx = float2( 1.0 / g_vViewportSize.x, 0.0 );
		float2 dy = float2( 0.0, 1.0 / g_vViewportSize.y );
		float3 center = g_tPostSceneColor.SampleLevel( g_sAniso, saturate( Coords ), 0 ).rgb;
		float3 ring = g_tPostSceneColor.SampleLevel( g_sAniso, saturate( Coords + dx ), 0 ).rgb
		            + g_tPostSceneColor.SampleLevel( g_sAniso, saturate( Coords - dx ), 0 ).rgb
		            + g_tPostSceneColor.SampleLevel( g_sAniso, saturate( Coords + dy ), 0 ).rgb
		            + g_tPostSceneColor.SampleLevel( g_sAniso, saturate( Coords - dy ), 0 ).rgb;
		return center + Amount * (center - ring * 0.25);
		""" )
	{ ReadsSceneColor = true };
}
