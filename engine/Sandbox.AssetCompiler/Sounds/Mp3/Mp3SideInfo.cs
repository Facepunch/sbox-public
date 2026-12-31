namespace Sandbox.AssetCompiler.Sounds.Mp3;

/// <summary>How 576 samples of a channel are stored.</summary>
sealed class Mp3Granule
{
	/// <summary>Bits of scale factors and values.</summary>
	public int Length;

	/// <summary>Values at the start that are stored two at a time.</summary>
	public int Pairs;

	public int Gain;
	public int ScaleCode;

	/// <summary>0 normal, 1 before short blocks, 2 short, 3 after them.</summary>
	public int Block;

	/// <summary>Whether the lowest bands are a normal block's.</summary>
	public bool Mixed;

	public readonly int[] Tables = new int[3];

	/// <summary>Bands that use each table, but one. The last goes on to the end.</summary>
	public readonly int[] Regions = new int[3];

	/// <summary>How much quieter each short block is.</summary>
	public readonly int[] BlockGains = new int[3];

	public bool HighBoost;
	public int ScaleShift;
	public bool PlainFours;
	public int LongBands;
	public int ShortBands;

	public bool Short => Block == 2;

	/// <summary>Reads it, or returns false if it can't be right.</summary>
	public bool Read( ref BitReader bits, Mp3Header header )
	{
		Length = bits.Read( 12 );
		Pairs = bits.Read( 9 );
		if ( Pairs > 288 ) return false;
		Gain = bits.Read( 8 );
		ScaleCode = bits.Read( header.Mpeg1 ? 4 : 9 );
		Block = 0;
		Mixed = false;
		LongBands = 22;
		ShortBands = 0;
		if ( bits.Read( 1 ) != 0 )
		{
			Block = bits.Read( 2 );
			if ( Block == 0 ) return false;
			Mixed = bits.Read( 1 ) != 0;
			if ( Short ) (LongBands, ShortBands) = !Mixed ? (0, 39) : header.Mpeg1 ? (8, 30) : (6, 30);
			Tables[0] = bits.Read( 5 );
			Tables[1] = bits.Read( 5 );
			for ( var i = 0; i < 3; i++ ) BlockGains[i] = bits.Read( 3 );
			Regions[0] = Short && !Mixed ? 8 : 7;
			Regions[1] = 255;
		}
		else
		{
			for ( var i = 0; i < 3; i++ ) Tables[i] = bits.Read( 5 );
			Regions[0] = bits.Read( 4 );
			Regions[1] = bits.Read( 3 );
			Regions[2] = 255;
		}
		HighBoost = header.Mpeg1 ? bits.Read( 1 ) != 0 : ScaleCode >= 500;
		ScaleShift = 1 + bits.Read( 1 );
		PlainFours = bits.Read( 1 ) != 0;
		return true;
	}
}

/// <summary>What a layer 3 frame has before its sound.</summary>
sealed class Mp3SideInfo
{
	/// <summary>Those of each channel, then of each channel for the second half.</summary>
	public readonly Mp3Granule[] Granules = [new(), new(), new(), new()];

	/// <summary>Which scale factors the second half has in common with the first, for each channel.</summary>
	public readonly int[] Shared = new int[2];

	/// <summary>How many bytes before the frame's own its sound starts.</summary>
	public int Before;

	/// <summary>Bits of sound.</summary>
	public int Length;

	/// <summary>Reads it from after the header, or returns false if the frame is damaged.</summary>
	public bool Read( ref BitReader bits, Mp3Header header )
	{
		var channels = header.Channels;
		if ( header.Checksummed ) bits.Position += 16;
		Before = bits.Read( header.Mpeg1 ? 9 : 8 );
		bits.Position += header.Mpeg1 ? channels == 1 ? 5 : 3 : channels;
		for ( var i = 0; i < channels; i++ ) Shared[i] = header.Mpeg1 ? bits.Read( 4 ) : 0;
		Length = 0;
		for ( var i = 0; i < header.Granules * channels; i++ )
		{
			if ( !Granules[i].Read( ref bits, header ) ) return false;
			if ( Granules[i].Short ) Shared[i % channels] = 0;
			Length += Granules[i].Length;
		}
		return bits.Position <= bits.Length && Length <= bits.Length - bits.Position + Before * 8;
	}
}
