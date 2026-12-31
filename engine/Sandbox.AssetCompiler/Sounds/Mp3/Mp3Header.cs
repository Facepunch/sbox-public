using System.Buffers.Binary;

namespace Sandbox.AssetCompiler.Sounds.Mp3;

/// <summary>The four bytes each frame starts with.</summary>
readonly record struct Mp3Header( uint Bits )
{
	public const int Size = 4;

	public static Mp3Header Read( ReadOnlySpan<byte> data ) => new( BinaryPrimitives.ReadUInt32BigEndian( data ) );

	public bool Valid => (Bits >> 20 == 0xfff || Bits >> 17 == 0x7ff1) && Layer != 4 && Bitrate != 15 && RateCode != 3;

	public bool Mpeg1 => (Bits & 0x80000) != 0;
	bool Mpeg25 => (Bits & 0x100000) == 0;
	public int Layer => 4 - (int)(Bits >> 17 & 3);
	public bool Checksummed => (Bits & 0x10000) == 0;
	int Bitrate => (int)(Bits >> 12 & 15);
	public int RateCode => (int)(Bits >> 10 & 3);
	int Mode => (int)(Bits >> 6 & 3);
	int ModeExtension => (int)(Bits >> 4 & 3);

	public int Channels => Mode == 3 ? 1 : 2;
	public bool Joint => Mode == 1;
	public bool MidSide => Joint && (ModeExtension & 2) != 0;
	public bool Intensity => Joint && (ModeExtension & 1) != 0;

	/// <summary>The first band that both channels share, in layers 1 and 2.</summary>
	public int JointBand => Joint ? 4 * ModeExtension + 4 : 32;

	/// <summary>0 when the stream has a rate of its own.</summary>
	public int Kilobits => Mp3Tables.Bitrates[((Mpeg1 ? 3 : 0) + 3 - Layer) * 15 + Bitrate];

	public int Rate => RateCode switch { 0 => 44100, 1 => 48000, _ => 32000 } >> (Mpeg1 ? 0 : Mpeg25 ? 2 : 1);

	/// <summary>Which of the band tables it uses.</summary>
	public int BandTable => Math.Max( 0, RateCode + (Mpeg1 ? 6 : Mpeg25 ? 0 : 3) - 1 );

	/// <summary>MPEG-2.5 at 8000 samples a second has wider bands than all others.</summary>
	public bool Slowest => Mpeg25 && !Mpeg1 && RateCode == 2;

	public int Granules => Mpeg1 ? 2 : 1;

	/// <summary>Samples in each channel.</summary>
	public int Samples => Layer switch { 1 => 384, 3 when !Mpeg1 => 576, _ => 1152 };

	public int Padding => (Bits & 0x200) == 0 ? 0 : Layer == 1 ? 4 : 1;

	/// <summary>Bytes in the frame without padding. A stream with a rate of its own has <paramref name="own"/>.</summary>
	public int Bytes( int own )
	{
		var bytes = Samples * Kilobits * 125 / Rate;
		if ( Layer == 1 ) bytes &= ~3;
		return bytes > 0 ? bytes : own;
	}

	/// <summary>Whether <paramref name="next"/> can be of the same stream.</summary>
	public bool Matches( Mp3Header next )
	{
		return next.Valid && (Bits ^ next.Bits) >> 17 == 0 && RateCode == next.RateCode && Bitrate == 0 == (next.Bitrate == 0);
	}
}
