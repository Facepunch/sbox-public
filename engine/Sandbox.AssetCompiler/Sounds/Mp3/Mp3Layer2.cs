namespace Sandbox.AssetCompiler.Sounds.Mp3;

/// <summary>Reads a frame of layer 1 or 2, which has a scale and a number of bits for each band.</summary>
sealed class Mp3Layer2
{
	const int Bands = Mp3Synthesis.Bands;

	/// <summary>Slots that share a scale.</summary>
	const int PartSlots = 12;

	/// <summary>Bands from the first on, with how many bits say which size of the allocation table from <c>Start</c> on they have.</summary>
	readonly record struct Range( int Bands, int Bits, int Start );

	static readonly Range[] Layer1 = [new( 32, 4, 76 )];
	static readonly Range[] Mpeg2 = [new( 4, 4, 60 ), new( 7, 3, 44 ), new( 19, 2, 44 )];
	static readonly Range[] Mpeg1 = [new( 3, 4, 0 ), new( 8, 4, 16 ), new( 12, 3, 32 ), new( 7, 2, 40 )];
	static readonly Range[] Mpeg1Low = [new( 2, 4, 44 ), new( 10, 3, 44 )];

	/// <summary>Sizes from this on are of three values in one, which have 3, 5 or 9 steps.</summary>
	const int Grouped = 17;

	/// <summary>The size of the values of each band, for each channel.</summary>
	readonly int[] sizes = new int[2 * Bands];

	/// <summary>Which of its three parts have scales of their own, for the same.</summary>
	readonly int[] shares = new int[2 * Bands];

	readonly float[] scales = new float[2 * Bands * 3];

	int bands;
	int joint;
	int channels;
	int group;

	/// <summary>Reads all before the values. Returns false if they don't fit in the frame.</summary>
	public bool Read( ref BitReader bits, Mp3Header header )
	{
		if ( header.Checksummed ) bits.Position += 16;
		channels = header.Channels;
		group = header.Layer == 1 ? 1 : 3;
		(var ranges, bands) = Ranges( header );
		joint = channels == 1 ? 0 : Math.Min( bands, header.JointBand );
		Array.Clear( sizes );

		var band = 0;
		foreach ( var range in ranges )
		{
			for ( var end = Math.Min( bands, band + range.Bands ); band < end; band++ )
			{
				var size = Mp3Tables.Allocations[range.Start + bits.Read( range.Bits )];
				sizes[2 * band] = size;
				if ( channels == 1 ) continue;
				sizes[2 * band + 1] = band < joint ? Mp3Tables.Allocations[range.Start + bits.Read( range.Bits )] : size;
			}
		}
		for ( var i = 0; i < 2 * bands; i++ )
		{
			if ( sizes[i] > 0 ) shares[i] = header.Layer == 1 ? 2 : bits.Read( 2 );
		}

		var left = 0;
		for ( var i = 0; i < 2 * bands; i++ )
		{
			var size = sizes[i];
			if ( size == 0 ) continue;
			var steps = size < Grouped ? (1 << size) - 1 : (2 << (size - Grouped)) + 1;
			var scale = 0f;
			for ( var part = 0; part < 3; part++ )
			{
				// 0 has three, 1 one for the first two, 2 one, 3 one for the last two
				var own = part switch { 0 => true, 1 => shares[i] is 0 or 3, _ => shares[i] is 0 or 1 };
				if ( own ) scale = 4f / steps * MathF.Pow( 2, bits.Read( 6 ) / -3f );
				scales[3 * i + part] = scale;
			}
			if ( i % 2 == 0 || i / 2 < joint ) left += PartSlots * (size < Grouped ? size * group : GroupBits( size ));
		}
		return bits.Position + left <= bits.Length;
	}

	static (Range[], int) Ranges( Mp3Header header )
	{
		if ( header.Layer == 1 ) return (Layer1, Bands);
		if ( !header.Mpeg1 ) return (Mpeg2, 30);
		var kilobits = header.Kilobits > 0 ? header.Kilobits / header.Channels : 192;
		if ( kilobits < 56 ) return (Mpeg1Low, header.Rate == 32000 ? 12 : 8);
		return (Mpeg1, kilobits >= 96 && header.Rate != 48000 ? 30 : 27);
	}

	static int GroupBits( int size ) => size switch { Grouped => 5, Grouped + 1 => 7, _ => 10 };

	/// <summary>
	/// Reads the values: 32 bands for each slot in <paramref name="lines"/>, for each channel. A frame of layer 2 has three
	/// times as many slots as one of layer 1.
	/// </summary>
	public void ReadValues( ref BitReader bits, float[][] lines )
	{
		Array.Clear( lines[0] );
		Array.Clear( lines[1] );
		for ( var slot = 0; slot < PartSlots * group; slot += group )
		{
			var part = slot / PartSlots;
			for ( var i = 0; i < 2 * bands; i++ )
			{
				var size = sizes[i];
				if ( size == 0 || i % 2 == 1 && i / 2 >= joint ) continue;
				var steps = size < Grouped ? (1 << size) - 1 : (2 << (size - Grouped)) + 1;
				var all = size < Grouped ? 0 : bits.Read( GroupBits( size ) );
				for ( var k = 0; k < group; k++, all /= steps )
				{
					var value = (size < Grouped ? bits.Read( size ) : all % steps) - steps / 2;
					var at = (slot + k) * Bands + i / 2;
					lines[i % 2][at] = value * scales[3 * i + part];
					if ( channels == 2 && i / 2 >= joint ) lines[1][at] = value * scales[3 * i + 3 + part];
				}
			}
		}
	}
}
