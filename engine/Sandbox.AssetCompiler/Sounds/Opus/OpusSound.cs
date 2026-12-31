using Borealis.Source2.Sounds;

namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>Opus packets as compiled sounds have them: one after another, with where each starts.</summary>
static class OpusSound
{
	/// <param name="skip">Samples the decoder makes before the sound's first.</param>
	/// <param name="gain">What to turn the decoded sound up by, in 256ths of a dB.</param>
	public static CompiledSound Create( ReadOnlySpan<ReadOnlyMemory<byte>> packets, int channels, int frames, int skip, int gain )
	{
		var size = 0L;
		foreach ( var packet in packets ) size += packet.Length;
		if ( size > Array.MaxLength ) throw new CompileException( "It's too long" );

		var data = new byte[size];
		var table = new uint[(packets.Length + 1) * 2];
		var (at, sample) = (0, 0u);
		Span<short> sizes = stackalloc short[OpusPacket.MostFrames];
		for ( var i = 0; i < packets.Length; i++ )
		{
			(table[i * 2], table[i * 2 + 1]) = ((uint)at, sample);
			if ( !OpusPacket.TryRead( packets[i].Span, sizes, out var packet ) ) throw new CompileException( "It has an Opus packet that isn't valid" );
			packets[i].Span.CopyTo( data.AsSpan( at ) );
			at += packets[i].Length;
			sample += (uint)packet.Samples;
		}
		(table[^2], table[^1]) = ((uint)at, sample);

		byte[] header = [.. BitConverter.GetBytes( skip ), .. BitConverter.GetBytes( gain )];
		return new CompiledSound( SoundEncoding.Opus, OpusEncoder.Rate, channels, frames, data ) { Header = header, SeekTable = table };
	}

	/// <summary>Decodes a sound <see cref="Create"/> made.</summary>
	public static float[] Decode( CompiledSound sound )
	{
		var skip = BitConverter.ToInt32( sound.Header );
		var gain = MathF.Pow( 10, BitConverter.ToInt32( sound.Header, 4 ) / (20f * 256) );
		var data = sound.Data.ToArray();
		var decoder = new OpusDecoder( sound.Channels );
		var decoded = new float[OpusPacket.MostSamples * sound.Channels];
		var result = new float[sound.Frames * sound.Channels];
		var at = -skip * sound.Channels;
		for ( var i = 0; i + 3 < sound.SeekTable.Length && at < result.Length; i += 2 )
		{
			var start = (int)sound.SeekTable[i];
			var count = decoder.Decode( data, start, (int)sound.SeekTable[i + 2] - start, decoded );
			if ( count < 0 ) throw new CompileException( "It has an Opus packet that isn't valid" );
			count *= sound.Channels;

			var from = Math.Clamp( -at, 0, count );
			var length = Math.Min( count - from, result.Length - Math.Max( at, 0 ) );
			if ( length > 0 ) Vectors.Scale( decoded.AsSpan( from, length ), gain, result.AsSpan( Math.Max( at, 0 ) ) );
			at += count;
		}
		return result;
	}
}
