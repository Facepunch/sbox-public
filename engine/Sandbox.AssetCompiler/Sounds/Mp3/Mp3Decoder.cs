namespace Sandbox.AssetCompiler.Sounds.Mp3;

/// <summary>Decodes frames one after another.</summary>
sealed class Mp3Decoder( Mp3Stream stream )
{
	/// <summary>Frames decoded at the same time as others, with as many before as go on into them.</summary>
	const int TogetherFrames = 128;

	const int Before = 2;

	readonly Mp3Layer2 layer2 = new();
	readonly Mp3Layer3 layer3 = new();
	readonly Mp3Synthesis[] synthesis = [new(), new()];
	readonly float[][] slots = [new float[36 * Mp3Synthesis.Bands], new float[36 * Mp3Synthesis.Bands]];
	readonly float[][] samples = [new float[1152], new float[1152]];

	/// <summary>Decodes <paramref name="count"/> samples of each channel from <paramref name="start"/> on.</summary>
	public static float[] Decode( Mp3Stream stream, int channels, int start, int count )
	{
		var made = new float[count * channels];
		var frames = stream.Frames;
		Parallel.For( 0, (frames.Count + TogetherFrames - 1) / TogetherFrames, i =>
		{
			var decoder = new Mp3Decoder( stream );
			var first = i * TogetherFrames;
			for ( var j = Math.Max( 0, first - Before ); j < Math.Min( frames.Count, first + TogetherFrames ); j++ )
			{
				decoder.Decode( frames[j] );
				if ( j < first ) continue;
				var from = Math.Max( 0, start - frames[j].Start );
				var to = Math.Min( frames[j].Header.Samples, start + count - frames[j].Start );
				if ( from < to ) decoder.Copy( frames[j].Header.Channels, from, made.AsSpan( (frames[j].Start + from - start) * channels, (to - from) * channels ), channels );
			}
		} );
		return made;
	}

	void Decode( in Mp3Frame frame )
	{
		if ( frame.Fresh )
		{
			layer3.Clear();
			foreach ( var channel in synthesis ) channel.Clear();
		}
		var header = frame.Header;
		var data = stream.File.AsSpan( frame.Offset + Mp3Header.Size, frame.Size - Mp3Header.Size );
		if ( header.Layer == 3 )
		{
			layer3.Read( data, header, new BitReader( stream.Sound( frame ) ), slots );
		}
		else
		{
			var bits = new BitReader( data );
			layer2.Read( ref bits, header );
			layer2.ReadValues( ref bits, slots );
		}
		for ( var i = 0; i < header.Channels; i++ )
		{
			for ( var at = 0; at < header.Samples; at += Mp3Synthesis.Bands )
			{
				synthesis[i].Add( slots[i].AsSpan( at, Mp3Synthesis.Bands ), samples[i].AsSpan( at, Mp3Synthesis.Bands ) );
			}
		}
	}

	/// <summary>Copies what's decoded, for a stream that can change between mono and stereo.</summary>
	void Copy( int from, int start, Span<float> to, int channels )
	{
		var count = to.Length / channels;
		var left = samples[0].AsSpan( start, count );
		var right = samples[from - 1].AsSpan( start, count );
		if ( channels == 1 )
		{
			for ( var i = 0; i < count; i++ ) to[i] = from == 1 ? left[i] : (left[i] + right[i]) * .5f;
			return;
		}
		for ( var i = 0; i < count; i++ ) (to[2 * i], to[2 * i + 1]) = (left[i], right[i]);
	}
}
