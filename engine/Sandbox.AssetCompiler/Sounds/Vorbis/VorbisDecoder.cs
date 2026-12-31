namespace Sandbox.AssetCompiler.Sounds.Vorbis;

/// <summary>A packet of sound.</summary>
/// <param name="Size">Samples in its block, half of which are also in the next.</param>
/// <param name="Start">How many samples are before those it ends the block before it with.</param>
readonly record struct VorbisPacket( ReadOnlyMemory<byte> Data, int Size, int Start );

/// <summary>Decodes the packets of a stream one after another.</summary>
sealed class VorbisDecoder
{
	/// <summary>Packets decoded at the same time as others, with the one before that goes on into them.</summary>
	const int TogetherPackets = 128;

	/// <summary>The order channels have in other files, for each number of them.</summary>
	static readonly int[][] Orders =
	[
		[], [0], [0, 1], [0, 2, 1], [0, 1, 2, 3], [0, 2, 1, 3, 4], [0, 2, 1, 5, 3, 4], [0, 2, 1, 6, 5, 3, 4], [0, 2, 1, 7, 5, 6, 3, 4],
	];

	readonly VorbisSetup setup;

	/// <summary>The spectrum of each channel, then what it turns into.</summary>
	readonly float[][] blocks;

	/// <summary>The second half of the last block of each.</summary>
	readonly float[][] tails;

	readonly float[][] shapes;
	readonly bool[] silent;
	readonly (CosineTransform Transform, float[] Window) small;
	readonly (CosineTransform Transform, float[] Window) large;
	int last;

	VorbisDecoder( VorbisSetup setup )
	{
		this.setup = setup;
		blocks = [.. Enumerable.Range( 0, setup.Channels ).Select( _ => new float[setup.Long / 2] )];
		tails = [.. blocks.Select( x => new float[x.Length] )];
		shapes = [.. blocks.Select( _ => new float[VorbisFloor.MostValues] )];
		silent = new bool[setup.Channels];
		small = (new CosineTransform( setup.Short / 2 ), MakeWindow( setup.Short / 2 ));
		large = setup.Long == setup.Short ? small : (new CosineTransform( setup.Long / 2 ), MakeWindow( setup.Long / 2 ));
	}

	static float[] MakeWindow( int size )
	{
		var window = new float[size];
		for ( var i = 0; i < size; i++ )
		{
			var sine = Math.Sin( (i + .5) / size * Math.PI / 2 );
			window[i] = (float)Math.Sin( Math.PI / 2 * sine * sine );
		}
		return window;
	}

	/// <summary>Decodes samples from <paramref name="start"/> on, until there's no room or no more.</summary>
	public static void Decode( VorbisSetup setup, IReadOnlyList<VorbisPacket> packets, int start, Memory<float> samples )
	{
		var channels = setup.Channels;
		var end = start + samples.Length / channels;
		Parallel.For( 0, (packets.Count + TogetherPackets - 1) / TogetherPackets, i =>
		{
			var decoder = new VorbisDecoder( setup );
			var first = i * TogetherPackets;
			var block = new float[setup.Long / 2 * channels];
			for ( var j = Math.Max( 0, first - 1 ); j < Math.Min( packets.Count, first + TogetherPackets ); j++ )
			{
				var count = decoder.Decode( packets[j], block );
				if ( j < first ) continue;
				var from = Math.Max( 0, start - packets[j].Start );
				var to = Math.Min( count, end - packets[j].Start );
				if ( from >= to ) continue;
				var made = block.AsSpan( from * channels, (to - from) * channels );
				var result = samples.Span.Slice( (packets[j].Start + from - start) * channels, made.Length );

				// Damaged ones can be louder than fits in a number
				for ( var k = 0; k < made.Length; k++ ) result[k] = float.IsFinite( made[k] ) ? made[k] : 0;
			}
		} );
	}

	/// <summary>Decodes a packet into the samples from the middle of the last block to the middle of its own.</summary>
	int Decode( in VorbisPacket packet, float[] samples )
	{
		var size = packet.Size / 2;
		Read( packet.Data.Span, size );
		var (transform, _) = packet.Size == setup.Short ? small : large;
		var count = last == 0 ? 0 : (last + size) / 2;
		var order = setup.Channels < Orders.Length ? Orders[setup.Channels] : null;
		for ( var i = 0; i < setup.Channels; i++ )
		{
			var channel = order is null ? i : order[i];
			transform.Run( blocks[channel], 1 );
			if ( last > 0 ) Join( tails[channel].AsSpan( 0, last ), blocks[channel].AsSpan( 0, size ), samples.AsSpan( i, count * setup.Channels - i ), setup.Channels );

			// The second half of the block has the first half of the transform both ways
			var (block, tail) = (blocks[channel], tails[channel]);
			for ( var j = 0; j < size / 2; j++ ) tail[j] = tail[size - 1 - j] = -block[size / 2 - 1 - j];
		}
		last = size;
		return count;
	}

	/// <summary>Fades from the last block into this one over half of the shorter, in the middle.</summary>
	void Join( ReadOnlySpan<float> tail, ReadOnlySpan<float> block, Span<float> samples, int channels )
	{
		var (shorter, half) = (Math.Min( tail.Length, block.Length ), block.Length / 2);
		var window = shorter == setup.Short / 2 ? small.Window : large.Window;
		var count = (tail.Length + block.Length) / 2;
		var from = (tail.Length - shorter) / 2;
		var into = (block.Length - shorter) / 2;
		for ( var i = 0; i < from; i++ ) samples[i * channels] = tail[i];
		for ( var i = 0; i < shorter; i++ ) samples[(from + i) * channels] = tail[from + i] * window[shorter - 1 - i] + Rise( block, half, into + i ) * window[i];
		for ( var i = from + shorter; i < count; i++ ) samples[i * channels] = Rise( block, half, into + i - from );
	}

	/// <summary>A sample of the first half of a block, which has the second half of the transform both ways.</summary>
	static float Rise( ReadOnlySpan<float> block, int half, int i ) => i < half ? block[half + i] : -block[3 * half - 1 - i];

	/// <summary>Reads the spectrum of each channel.</summary>
	void Read( ReadOnlySpan<byte> data, int size )
	{
		foreach ( var block in blocks ) Array.Clear( block );
		var bits = new VorbisBits( data );
		if ( !setup.TryReadMode( ref bits, out var mode ) ) return;

		// Which sizes the blocks around it have, which they say themselves
		if ( mode.Long ) bits.Skip( 2 );

		var mapping = setup.Mappings[mode.Mapping];
		for ( var i = 0; i < blocks.Length; i++ ) silent[i] = !setup.Floors[mapping.Floors[i]].Read( ref bits, setup.Books, shapes[i] );

		// Both of a pair are stored unless both are silent
		var still = silent.ToArray();
		foreach ( var (one, other) in mapping.Pairs )
		{
			if ( !still[one] || !still[other] ) still[one] = still[other] = false;
		}
		foreach ( var (channels, residue) in mapping.Parts )
		{
			setup.Residues[residue].Read( ref bits, setup.Books, [.. channels.Select( x => blocks[x] )], [.. channels.Select( x => still[x] )], size );
		}
		for ( var i = mapping.Pairs.Length - 1; i >= 0; i-- ) Uncouple( blocks[mapping.Pairs[i].One].AsSpan( 0, size ), blocks[mapping.Pairs[i].Other].AsSpan( 0, size ) );
		for ( var i = 0; i < blocks.Length; i++ )
		{
			if ( silent[i] ) Array.Clear( blocks[i] );
			else setup.Floors[mapping.Floors[i]].Scale( shapes[i], blocks[i].AsSpan( 0, size ) );
		}
	}

	/// <summary>Gets two channels back from the larger of each two values and how the other differs.</summary>
	static void Uncouple( Span<float> size, Span<float> angle )
	{
		for ( var i = 0; i < size.Length; i++ )
		{
			var (a, b) = (size[i], angle[i]);
			if ( a > 0 ) (size[i], angle[i]) = b > 0 ? (a, a - b) : (a + b, a);
			else (size[i], angle[i]) = b > 0 ? (a, a + b) : (a - b, a);
		}
	}
}
