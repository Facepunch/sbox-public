namespace Sandbox;

/// <summary>
/// What an area light's surface gives off, with the mips the light it casts is blurred by. A texture that has none, as a web
/// panel's, a camera's or one made in code may not, is read from a copy that does.
/// </summary>
internal sealed class AreaLightPicture : IDisposable
{
	// Wider than this and only a mirror could tell
	const uint MostTexels = 512;

	static ComputeShader shader;

	RenderAttributes attributes;
	Texture source;
	Texture copy;
	int copied;

	/// <summary>
	/// The picture to light with, copied again when it may have changed. Not in a render block, as it makes textures.
	/// </summary>
	public Texture Get( Texture picture )
	{
		if ( !picture.IsValid() || picture.IsError || picture.Mips > 1 || (picture.Width <= 1 && picture.Height <= 1) || Application.IsHeadless )
		{
			Dispose();
			return picture;
		}

		// One made in code can be drawn or written to at any time
		if ( ReferenceEquals( source, picture ) && !picture.MadeAtRunTime && !picture.IsAnimated && copied == picture.ContentsVersion )
			return copy;

		// Square whatever the picture's shape: GenerateMipMaps stops when the shorter side has halved to one texel
		var size = (int)Math.Min( System.Numerics.BitOperations.RoundUpToPowerOf2( (uint)Math.Max( picture.Width, picture.Height ) ), MostTexels );
		if ( copy is null || copy.Width != size )
		{
			copy?.Dispose();
			copy = Texture.Create( size, size, ImageFormat.RGBA16161616F )
				.WithUAVBinding()
				.WithMips( 1 + System.Numerics.BitOperations.Log2( (uint)size ) )
				.WithName( "area_light_picture" )
				.Finish();
		}

		source = picture;
		copied = picture.ContentsVersion;

		shader ??= new ComputeShader( "shaders/passes/lighting/area_light_picture_cs.shader" );
		attributes ??= RenderAttributes.CreateManaged();
		attributes.Set( "Picture", picture );
		attributes.Set( "Copy", copy );
		shader.DispatchWithAttributes( attributes, size, size, 1 );
		Graphics.Backend.GenerateMipMaps( copy, Graphics.DownsampleMethod.Box, 0 );

		return copy;
	}

	public void Dispose()
	{
		copy?.Dispose();
		copy = null;
		source = null;
	}
}
