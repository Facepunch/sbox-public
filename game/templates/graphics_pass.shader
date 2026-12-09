// A graphics pass: a shader that owns its stages and entry points. For a material that just draws a colour, start from
// unlit.shader, a surface. Name it in a material as shaders/<this file's name>.shader.
import sbox.pass.v1;

// A feature the material turns on (F_WIREFRAME), compiled as its own variant: if ( Wireframe ) folds away
[Feature] bool Wireframe;

// A material value, shown under its group
[Group( "Color" ), Color] float3 Tint = 1;

[shader( "vertex" )]
PixelInput MainVs( VertexInput i )
{
	PixelInput o = ProcessVertex( i );
	// Add your vertex manipulation functions here
	return FinalizeVertex( o );
}

[Blend( BlendMode.Alpha )]
[shader( "pixel" )]
float4 MainPs( PixelInput i ) : SV_Target0
{
	if ( Wireframe ) return float4( Tint, 0.5 );
	return float4( Tint, 1 );
}
