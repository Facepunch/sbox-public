namespace Sandbox.AssetCompiler.Textures;

/// <summary>One of the 14 ways a BC6H block can store its lines of colors.</summary>
/// <param name="Code">Says which way the block is stored, in its first <paramref name="CodeBits"/>.</param>
/// <param name="Precision">How many bits the first line's first end has for each channel.</param>
/// <param name="Red">How many the other ends have. They're steps from the first when <paramref name="Steps"/> is set.</param>
readonly record struct Bc6hMode( int Code, int CodeBits, bool TwoLines, bool Steps, int Precision, int Red, int Green, int Blue, byte[] Layout );

static class Bc6hModes
{
	/// <summary>
	/// The layouts name the bits after the code in the order they're in: a channel, then w and x for the ends of the first line
	/// and y and z for the second's, and which of the end's bits. The partition is d.
	/// </summary>
	public static readonly Bc6hMode[] All =
	[
		new( 0x00, 2, true, true, 10, 5, 5, 5, Parse( "gy4 by4 bz4 rw0-9 gw0-9 bw0-9 rx0-4 gz4 gy0-3 gx0-4 bz0 gz0-3 bx0-4 bz1 by0-3 ry0-4 bz2 rz0-4 bz3 d0-4" ) ),
		new( 0x01, 2, true, true, 7, 6, 6, 6, Parse( "gy5 gz4-5 rw0-6 bz0-1 by4 gw0-6 by5 bz2 gy4 bw0-6 bz3 bz5-4 rx0-5 gy0-3 gx0-5 gz0-3 bx0-5 by0-3 ry0-5 rz0-5 d0-4" ) ),
		new( 0x02, 5, true, true, 11, 5, 4, 4, Parse( "rw0-9 gw0-9 bw0-9 rx0-4 rw10 gy0-3 gx0-3 gw10 bz0 gz0-3 bx0-3 bw10 bz1 by0-3 ry0-4 bz2 rz0-4 bz3 d0-4" ) ),
		new( 0x06, 5, true, true, 11, 4, 5, 4, Parse( "rw0-9 gw0-9 bw0-9 rx0-3 rw10 gz4 gy0-3 gx0-4 gw10 gz0-3 bx0-3 bw10 bz1 by0-3 ry0-3 bz0 bz2 rz0-3 gy4 bz3 d0-4" ) ),
		new( 0x0a, 5, true, true, 11, 4, 4, 5, Parse( "rw0-9 gw0-9 bw0-9 rx0-3 rw10 by4 gy0-3 gx0-3 gw10 bz0 gz0-3 bx0-4 bw10 by0-3 ry0-3 bz1-2 rz0-3 bz4-3 d0-4" ) ),
		new( 0x0e, 5, true, true, 9, 5, 5, 5, Parse( "rw0-8 by4 gw0-8 gy4 bw0-8 bz4 rx0-4 gz4 gy0-3 gx0-4 bz0 gz0-3 bx0-4 bz1 by0-3 ry0-4 bz2 rz0-4 bz3 d0-4" ) ),
		new( 0x12, 5, true, true, 8, 6, 5, 5, Parse( "rw0-7 gz4 by4 gw0-7 bz2 gy4 bw0-7 bz3-4 rx0-5 gy0-3 gx0-4 bz0 gz0-3 bx0-4 bz1 by0-3 ry0-5 rz0-5 d0-4" ) ),
		new( 0x16, 5, true, true, 8, 5, 6, 5, Parse( "rw0-7 bz0 by4 gw0-7 gy5-4 bw0-7 gz5 bz4 rx0-4 gz4 gy0-3 gx0-5 gz0-3 bx0-4 bz1 by0-3 ry0-4 bz2 rz0-4 bz3 d0-4" ) ),
		new( 0x1a, 5, true, true, 8, 5, 5, 6, Parse( "rw0-7 bz1 by4 gw0-7 by5 gy4 bw0-7 bz5-4 rx0-4 gz4 gy0-3 gx0-4 bz0 gz0-3 bx0-5 by0-3 ry0-4 bz2 rz0-4 bz3 d0-4" ) ),
		new( 0x1e, 5, true, false, 6, 6, 6, 6, Parse( "rw0-5 gz4 bz0-1 by4 gw0-5 gy5 by5 bz2 gy4 bw0-5 gz5 bz3 bz5-4 rx0-5 gy0-3 gx0-5 gz0-3 bx0-5 by0-3 ry0-5 rz0-5 d0-4" ) ),
		new( 0x03, 5, false, false, 10, 10, 10, 10, Parse( "rw0-9 gw0-9 bw0-9 rx0-9 gx0-9 bx0-9" ) ),
		new( 0x07, 5, false, true, 11, 9, 9, 9, Parse( "rw0-9 gw0-9 bw0-9 rx0-8 rw10 gx0-8 gw10 bx0-8 bw10" ) ),
		new( 0x0b, 5, false, true, 12, 8, 8, 8, Parse( "rw0-9 gw0-9 bw0-9 rx0-7 rw11-10 gx0-7 gw11-10 bx0-7 bw11-10" ) ),
		new( 0x0f, 5, false, true, 16, 4, 4, 4, Parse( "rw0-9 gw0-9 bw0-9 rx0-3 rw15-10 gx0-3 gw15-10 bx0-3 bw15-10" ) ),
	];

	/// <summary>Which end the partition's bits go in: a thirteenth, after four of three channels each.</summary>
	public const int Partition = 12;

	/// <summary>Each bit's field, which is the end times 3 and the channel, times 16, and the bit in it.</summary>
	static byte[] Parse( string layout )
	{
		var bits = new List<byte>();
		foreach ( var word in layout.Split( ' ' ) )
		{
			var isPartition = word[0] == 'd';
			var field = isPartition ? Partition : (word[1] - 'w' + 4) % 4 * 3 + "rgb".IndexOf( word[0] );
			var range = word[(isPartition ? 1 : 2)..].Split( '-' );
			var first = int.Parse( range[0] );
			var last = int.Parse( range[^1] );
			for ( var bit = first; ; bit += Math.Sign( last - first ) )
			{
				bits.Add( (byte)(field * 16 + bit) );
				if ( bit == last ) break;
			}
		}
		return [.. bits];
	}
}
