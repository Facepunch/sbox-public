namespace Sandbox.AssetCompiler.Meshes;

/// <summary>
/// How far one morph target, or half of one, moves each vertex. Vertices are texels of a grid, each with eight channels:
/// what's added to its position and speed, then to its normal and wrinkle. They're stored as bytes, scaled to what the
/// target uses of each channel.
/// </summary>
sealed class MorphTarget
{
	public const int Channels = 8;

	public string Name { get; }

	/// <summary>What a byte of 0 is in each channel.</summary>
	public float[] Offsets { get; } = new float[Channels];

	/// <summary>How much more a byte of 255 is.</summary>
	public float[] Ranges { get; } = new float[Channels];

	/// <summary>The parts of the grid with vertices it moves.</summary>
	public List<TexelRect> Rectangles { get; }

	readonly byte[] texels;
	readonly int width;

	/// <param name="deltas">Each channel's values for each vertex.</param>
	/// <param name="width">How wide the grid is. Its height is enough for all of them.</param>
	public MorphTarget( string name, float[][] deltas, int width, int height, MorphOptions options )
	{
		(Name, this.width) = (name, width);
		texels = new byte[width * height * Channels];
		var used = new bool[width * height];
		for ( var channel = 0; channel < Channels; channel++ )
		{
			if ( deltas[channel] is not { } values ) continue;
			var (low, high) = (0f, 0f);
			foreach ( var value in values ) (low, high) = (Math.Min( low, value ), Math.Max( high, value ));
			if ( low == high ) continue;

			// What isn't moved has to stay exactly where it is, so 0 is one of the bytes. That can take one of them more
			var step = (high - low) / (low < 0 && high > 0 ? byte.MaxValue - 1 : byte.MaxValue);
			var zero = MathF.Round( -low / step );
			(Offsets[channel], Ranges[channel]) = (-zero * step, step * byte.MaxValue);
			for ( var i = 0; i < values.Length; i++ )
			{
				var code = (byte)Math.Clamp( MathF.Round( values[i] / step ) + zero, 0, byte.MaxValue );
				texels[i * Channels + channel] = code;
				used[i] |= code != (byte)zero;
			}
			for ( var i = values.Length; i < used.Length; i++ ) texels[i * Channels + channel] = (byte)zero;
		}
		Rectangles = MorphRectangles.Find( used, width, options.CutMin, options.CutMax );
	}

	/// <summary>Copies the first or last four channels of a rectangle into a texture.</summary>
	public void CopyTo( Span<byte> texture, int size, (int X, int Y) place, TexelRect rectangle, int bundle )
	{
		for ( var y = 0; y < rectangle.Height; y++ )
		{
			var from = ((rectangle.Y + y) * width + rectangle.X) * Channels + bundle * 4;
			var to = ((place.Y + y) * size + place.X) * 4;
			for ( var x = 0; x < rectangle.Width; x++ ) texels.AsSpan( from + x * Channels, 4 ).CopyTo( texture[(to + x * 4)..] );
		}
	}
}
