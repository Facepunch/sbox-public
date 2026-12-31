using System.Buffers.Binary;

namespace Sandbox.AssetCompiler.Sounds.Vorbis;

/// <summary>How a stream's packets are coded, from its first and third.</summary>
sealed class VorbisSetup
{
	/// <param name="Mapping">Which of the ways to code channels it uses.</param>
	public readonly record struct Mode( bool Long, int Mapping );

	/// <summary>How channels are coded.</summary>
	/// <param name="Pairs">Channels coded as one and how the other differs.</param>
	/// <param name="Floors">The floor of each channel.</param>
	/// <param name="Parts">Channels whose residues are coded together, and which residue that is.</param>
	public sealed record Mapping( (int One, int Other)[] Pairs, int[] Floors, (int[] Channels, int Residue)[] Parts );

	/// <summary>All codebooks together can have this many numbers and values.</summary>
	const long MostValues = 1 << 24;

	public readonly int Channels;
	public readonly int Rate;

	/// <summary>Samples in a short block and in a long one.</summary>
	public readonly int Short, Long;

	public readonly VorbisCodebook[] Books;
	public readonly VorbisFloor[] Floors;
	public readonly VorbisResidue[] Residues;
	public readonly Mapping[] Mappings;
	public readonly Mode[] Modes;

	public static ReadOnlySpan<byte> HeaderStart => "\u0001vorbis"u8;

	public VorbisSetup( ReadOnlySpan<byte> header, ReadOnlySpan<byte> setup )
	{
		if ( header.Length < 30 || !header.StartsWith( HeaderStart ) || header[7..11].ContainsAnyExcept( (byte)0 ) || (header[29] & 1) == 0 )
		{
			throw new CompileException( "Its Vorbis header isn't valid" );
		}
		Channels = header[11];
		Rate = BinaryPrimitives.ReadInt32LittleEndian( header[12..] );
		var (small, large) = (header[28] & 15, header[28] >> 4);
		if ( Channels == 0 || Rate <= 0 || small < 6 || large > 13 || small > large ) throw new CompileException( "Its Vorbis header isn't valid" );
		(Short, Long) = (1 << small, 1 << large);

		if ( !setup.StartsWith( "\u0005vorbis"u8 ) ) throw new CompileException( "It has no Vorbis setup" );
		var bits = new VorbisBits( setup[7..] );
		var room = MostValues;
		Books = new VorbisCodebook[bits.Read( 8 ) + 1];
		for ( var i = 0; i < Books.Length; i++ ) Books[i] = new VorbisCodebook( ref bits, ref room );

		var unused = bits.Read( 6 ) + 1;
		for ( var i = 0; i < unused; i++ )
		{
			if ( bits.Read( 16 ) != 0 ) throw new CompileException( "Its Vorbis setup isn't valid" );
		}

		Floors = new VorbisFloor[bits.Read( 6 ) + 1];
		for ( var i = 0; i < Floors.Length; i++ ) Floors[i] = VorbisFloor.Read( ref bits, Books );
		Residues = new VorbisResidue[bits.Read( 6 ) + 1];
		for ( var i = 0; i < Residues.Length; i++ ) Residues[i] = new VorbisResidue( ref bits, Books );
		Mappings = new Mapping[bits.Read( 6 ) + 1];
		for ( var i = 0; i < Mappings.Length; i++ ) Mappings[i] = ReadMapping( ref bits );
		Modes = new Mode[bits.Read( 6 ) + 1];
		for ( var i = 0; i < Modes.Length; i++ )
		{
			var isLong = bits.ReadFlag();
			var type = bits.Read( 32 );
			Modes[i] = new Mode( isLong, (int)bits.Read( 8 ) );
			if ( type != 0 || Modes[i].Mapping >= Mappings.Length ) throw new CompileException( "Its Vorbis setup isn't valid" );
		}
		if ( !bits.ReadFlag() || bits.Ended ) throw new CompileException( "Its Vorbis setup isn't whole" );
	}

	Mapping ReadMapping( ref VorbisBits bits )
	{
		if ( bits.Read( 16 ) != 0 ) throw new CompileException( "It has a Vorbis mapping of an unknown type" );
		var count = bits.ReadFlag() ? (int)bits.Read( 4 ) + 1 : 1;
		var pairs = new (int One, int Other)[bits.ReadFlag() ? bits.Read( 8 ) + 1 : 0];
		var size = VorbisCodebook.Bits( Channels - 1 );
		foreach ( ref var pair in pairs.AsSpan() )
		{
			pair = ((int)bits.Read( size ), (int)bits.Read( size ));
			if ( pair.One == pair.Other || pair.One >= Channels || pair.Other >= Channels ) throw new CompileException( "A Vorbis mapping isn't valid" );
		}
		if ( bits.Read( 2 ) != 0 ) throw new CompileException( "A Vorbis mapping isn't valid" );
		var chosen = new int[Channels];
		if ( count > 1 )
		{
			foreach ( ref var part in chosen.AsSpan() ) part = (int)bits.Read( 4 );
		}
		var floors = new int[Channels];
		var parts = new (int[] Channels, int Residue)[count];
		for ( var i = 0; i < count; i++ )
		{
			bits.Skip( 8 );
			var (floor, residue) = ((int)bits.Read( 8 ), (int)bits.Read( 8 ));
			parts[i] = ([.. Enumerable.Range( 0, Channels ).Where( x => chosen[x] == i )], residue);
			foreach ( var channel in parts[i].Channels ) floors[channel] = floor;
			if ( floor >= Floors.Length || residue >= Residues.Length ) throw new CompileException( "A Vorbis mapping isn't valid" );
		}
		return chosen.Max() < count ? new Mapping( pairs, floors, parts ) : throw new CompileException( "A Vorbis mapping isn't valid" );
	}

	/// <summary>Reads which mode a packet has. Returns false if it isn't sound.</summary>
	public bool TryReadMode( ref VorbisBits bits, out Mode mode )
	{
		mode = default;
		if ( bits.ReadFlag() ) return false;
		var index = bits.Read( VorbisCodebook.Bits( Modes.Length - 1 ) );
		if ( index >= Modes.Length || bits.Ended ) return false;
		mode = Modes[index];
		return true;
	}

	public int Size( Mode mode ) => mode.Long ? Long : Short;
}
