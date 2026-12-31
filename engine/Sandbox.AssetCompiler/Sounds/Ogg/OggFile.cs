using System.Buffers.Binary;

namespace Sandbox.AssetCompiler.Sounds.Ogg;

/// <param name="Position">How much sound there is up to the end of it, or -1 if the file doesn't say.</param>
/// <param name="Last">Whether the stream ends with it.</param>
readonly record struct OggPacket( ReadOnlyMemory<byte> Data, long Position, bool Last );

/// <summary>One of the streams in an Ogg file.</summary>
/// <param name="part">Which of the file's parts it's in. Streams of a part play together, and parts one after another.</param>
sealed class OggStream( uint serial, int part )
{
	public uint Serial => serial;
	public int Part => part;
	public readonly List<OggPacket> Packets = [];

	/// <summary>How much sound there is, or -1 if the file doesn't say.</summary>
	public long Length = -1;

	/// <summary>Whether it goes on up to its end.</summary>
	public bool Ended;
}

/// <summary>Splits an Ogg file into its streams.</summary>
sealed class OggFile
{
	const int HeaderSize = 27;
	const int CheckOffset = 22;

	static readonly uint[] Checks = MakeChecks();

	public readonly List<OggStream> Streams = [];

	/// <summary>Whether some of the file is missing, or isn't Ogg.</summary>
	public bool Damaged;

	static uint[] MakeChecks()
	{
		var checks = new uint[256];
		for ( var i = 0u; i < 256; i++ )
		{
			var check = i << 24;
			for ( var bit = 0; bit < 8; bit++ ) check = check << 1 ^ ((check & 0x80000000) != 0 ? 0x04c11db7u : 0);
			checks[i] = check;
		}
		return checks;
	}

	public OggFile( ReadOnlyMemory<byte> file )
	{
		var readers = new List<Reader>();
		var part = -1;
		var starting = false;
		for ( var at = 0; at < file.Length; )
		{
			var size = PageSize( file.Span[at..] );
			if ( size == 0 )
			{
				Damaged = true;
				var next = file.Span[(at + 1)..].IndexOf( "OggS"u8 );
				if ( next < 0 ) break;
				at += 1 + next;
				continue;
			}

			var page = file.Slice( at, size );
			at += size;
			var serial = BinaryPrimitives.ReadUInt32LittleEndian( page.Span[14..] );
			var first = (page.Span[5] & 2) != 0;
			if ( first )
			{
				if ( !starting ) part++;
				var stream = new OggStream( serial, part );
				Streams.Add( stream );
				readers.Add( new Reader( stream ) );
			}
			starting = first;
			var reader = readers.FindLast( x => x.Stream.Serial == serial );
			if ( reader is null || !reader.Add( page ) ) Damaged = true;
		}
		foreach ( var stream in Streams ) Damaged |= !stream.Ended;
	}

	/// <summary>How big the page is that starts here, or 0 if none does.</summary>
	static int PageSize( ReadOnlySpan<byte> data )
	{
		if ( data.Length < HeaderSize || !data.StartsWith( "OggS\0"u8 ) ) return 0;
		var size = HeaderSize + data[26];
		if ( data.Length < size ) return 0;
		foreach ( var piece in data[HeaderSize..size] ) size += piece;
		if ( data.Length < size ) return 0;

		var check = Check( 0, data[..CheckOffset] );
		check = Check( check, [0, 0, 0, 0] );
		check = Check( check, data[(CheckOffset + 4)..size] );
		return check == BinaryPrimitives.ReadUInt32LittleEndian( data[CheckOffset..] ) ? size : 0;
	}

	static uint Check( uint check, ReadOnlySpan<byte> data )
	{
		foreach ( var value in data ) check = check << 8 ^ Checks[check >> 24 ^ value];
		return check;
	}

	/// <summary>Joins the pages of a stream into packets.</summary>
	sealed class Reader( OggStream stream )
	{
		public OggStream Stream => stream;

		uint next;

		/// <summary>The start of a packet that goes on in the next page, or null.</summary>
		List<byte> started;

		/// <summary>Adds a page. Returns false if there's something missing before it.</summary>
		public bool Add( ReadOnlyMemory<byte> page )
		{
			var data = page.Span;
			var whole = !stream.Ended;
			var number = BinaryPrimitives.ReadUInt32LittleEndian( data[18..] );
			if ( stream.Packets.Count == 0 && started is null && (data[5] & 2) != 0 ) next = number;
			if ( number != next )
			{
				whole = false;
				started = null;
			}
			next = number + 1;

			var goesOn = (data[5] & 1) != 0;
			if ( !goesOn && started is not null )
			{
				whole = false;
				started = null;
			}
			var lost = goesOn && started is null;
			whole &= !lost;

			var pieces = data.Slice( HeaderSize, data[26] );
			var from = HeaderSize + pieces.Length;
			var size = 0;
			var added = 0;
			foreach ( var piece in pieces )
			{
				size += piece;
				if ( piece == 255 ) continue;
				if ( !lost )
				{
					var packet = page.Slice( from, size );
					if ( started is not null )
					{
						started.AddRange( packet.Span );
						packet = started.ToArray();
						started = null;
					}
					stream.Packets.Add( new OggPacket( packet, -1, false ) );
					added++;
				}
				lost = false;
				from += size;
				size = 0;
			}
			if ( pieces.Length > 0 && pieces[^1] == 255 && !lost ) (started ??= []).AddRange( data.Slice( from, size ) );

			var position = BinaryPrimitives.ReadInt64LittleEndian( data[6..] );
			var last = (data[5] & 4) != 0;
			stream.Ended |= last;
			if ( position != -1 ) stream.Length = position;
			if ( added > 0 ) stream.Packets[^1] = stream.Packets[^1] with { Position = position, Last = last };
			return whole;
		}
	}
}
