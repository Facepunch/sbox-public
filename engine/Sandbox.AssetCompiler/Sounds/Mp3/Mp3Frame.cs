namespace Sandbox.AssetCompiler.Sounds.Mp3;

/// <summary>A frame that has sound.</summary>
/// <param name="Offset">Where it is in the stream.</param>
/// <param name="Size">How many bytes it has.</param>
/// <param name="Data">Where its sound starts in the sound of all frames, for layer 3.</param>
/// <param name="Start">How many samples are before it.</param>
/// <param name="Fresh">Whether nothing goes on from the frame before.</param>
readonly record struct Mp3Frame( Mp3Header Header, int Offset, int Size, int Data, int Start, bool Fresh );

/// <summary>The frames of a stream.</summary>
sealed class Mp3Stream
{
	/// <summary>How far back a frame's sound can start.</summary>
	const int MostBefore = 511;

	/// <summary>How many frames in a row show that a stream starts.</summary>
	const int EnoughFrames = 10;

	/// <summary>The biggest frame in a stream with a rate of its own.</summary>
	const int MostBytes = 2304;

	public readonly byte[] File;
	public readonly List<Mp3Frame> Frames = [];

	/// <summary>The sound of all layer 3 frames without what's before it in each.</summary>
	readonly byte[] sounds;

	public int Samples { get; }

	/// <summary>Finds the frames from <paramref name="start"/> to <paramref name="end"/>, skipping what isn't one.</summary>
	public Mp3Stream( byte[] file, int start, int end )
	{
		File = file;
		sounds = new byte[end - start];
		var side = new Mp3SideInfo();
		var rates = new Mp3Layer2();
		var used = 0;
		var kept = 0;
		var own = 0;
		var fresh = true;
		var last = default( Mp3Header );
		for ( var position = start; position < end; )
		{
			var rest = file.AsSpan( position, end - position );
			var size = last.Valid ? Next( rest, last, own ) : 0;
			if ( size == 0 )
			{
				var skipped = Search( rest, out own, out size );
				if ( size == 0 ) break;
				position += skipped;
				rest = rest[skipped..];
				fresh = true;
				kept = 0;
			}

			var header = last = Mp3Header.Read( rest );
			var bits = new BitReader( rest[Mp3Header.Size..size] );
			var offset = position;
			position += size;
			var data = 0;
			if ( header.Layer != 3 )
			{
				if ( !rates.Read( ref bits, header ) )
				{
					last = default;
					continue;
				}
			}
			else
			{
				if ( !side.Read( ref bits, header ) )
				{
					last = default;
					continue;
				}
				var sound = rest[(Mp3Header.Size + bits.Position / 8)..size];
				sound.CopyTo( sounds.AsSpan( used ) );
				data = used - side.Before;
				used += sound.Length;

				// After a gap, the sound a frame starts with can be missing
				var whole = side.Before <= kept;
				kept = Math.Min( MostBefore, Math.Min( kept, side.Before ) + sound.Length - (whole ? (side.Length + 7) / 8 : 0) );
				if ( !whole ) continue;
			}
			if ( Samples > int.MaxValue - header.Samples ) throw new CompileException( "The sound is too long" );
			Frames.Add( new Mp3Frame( header, offset, size, data, Samples, fresh ) );
			Samples += header.Samples;
			fresh = false;
		}
	}

	/// <summary>What a layer 3 frame plays, and a little of what follows.</summary>
	public ReadOnlySpan<byte> Sound( in Mp3Frame frame )
	{
		return sounds.AsSpan( frame.Data, Math.Min( MostBefore + frame.Size, sounds.Length - frame.Data ) );
	}

	/// <summary>The size of a frame that goes on from <paramref name="last"/>, or 0 if it doesn't.</summary>
	static int Next( ReadOnlySpan<byte> data, Mp3Header last, int own )
	{
		if ( data.Length <= Mp3Header.Size ) return 0;
		var header = Mp3Header.Read( data );
		if ( !last.Matches( header ) ) return 0;
		var size = header.Bytes( own ) + header.Padding;
		if ( size == data.Length ) return size;
		return size + Mp3Header.Size <= data.Length && header.Matches( Mp3Header.Read( data[size..] ) ) ? size : 0;
	}

	/// <summary>Finds a frame that others follow. Returns how many bytes are before it.</summary>
	static int Search( ReadOnlySpan<byte> data, out int own, out int size )
	{
		own = 0;
		for ( var i = 0; i < data.Length - Mp3Header.Size; i++ )
		{
			if ( data[i] != 0xff ) continue;
			var header = Mp3Header.Read( data[i..] );
			if ( !header.Valid ) continue;
			own = header.Kilobits > 0 ? 0 : OwnBytes( data[i..], header );
			var bytes = header.Bytes( own );
			size = bytes + header.Padding;
			if ( bytes > 0 && i + size <= data.Length && Follows( data[i..], header, own ) || i == 0 && size == data.Length ) return i;
		}
		own = 0;
		size = 0;
		return data.Length;
	}

	static bool Follows( ReadOnlySpan<byte> data, Mp3Header first, int own )
	{
		var at = 0;
		for ( var i = 0; i < EnoughFrames; i++ )
		{
			var header = Mp3Header.Read( data[at..] );
			at += header.Bytes( own ) + header.Padding;
			if ( at + Mp3Header.Size > data.Length ) return i > 0;
			if ( !first.Matches( Mp3Header.Read( data[at..] ) ) ) return false;
		}
		return true;
	}

	/// <summary>How far apart frames are that don't say how big they are, without padding, or 0.</summary>
	static int OwnBytes( ReadOnlySpan<byte> data, Mp3Header first )
	{
		for ( var i = Mp3Header.Size; i < MostBytes && 2 * i < data.Length - Mp3Header.Size; i++ )
		{
			if ( data[i] != 0xff ) continue;
			var second = Mp3Header.Read( data[i..] );
			if ( !first.Matches( second ) ) continue;
			var bytes = i - first.Padding;
			var next = i + bytes + second.Padding;
			if ( bytes > 0 && next + Mp3Header.Size <= data.Length && first.Matches( Mp3Header.Read( data[next..] ) ) ) return bytes;
		}
		return 0;
	}
}
