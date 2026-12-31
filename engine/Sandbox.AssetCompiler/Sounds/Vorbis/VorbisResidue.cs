namespace Sandbox.AssetCompiler.Sounds.Vorbis;

/// <summary>The details of a spectrum. Parts of it each have a kind, which says what books they add up values from.</summary>
sealed class VorbisResidue
{
	const int Passes = 8;

	/// <summary>0 has the values of an entry spread over a part, 1 next to each other, and 2 also over channels.</summary>
	readonly int layout;

	readonly int start;
	readonly int end;
	readonly int partSize;
	readonly int kinds;
	readonly int chooser;

	/// <summary>The book for each pass of each kind, or -1.</summary>
	readonly int[] used;

	public VorbisResidue( ref VorbisBits bits, VorbisCodebook[] books )
	{
		layout = (int)bits.Read( 16 );
		if ( layout > 2 ) throw new CompileException( "It has a Vorbis residue of an unknown type" );
		start = (int)bits.Read( 24 );
		end = (int)bits.Read( 24 );
		partSize = (int)bits.Read( 24 ) + 1;
		kinds = (int)bits.Read( 6 ) + 1;
		chooser = (int)bits.Read( 8 );
		if ( chooser >= books.Length || books[chooser].Dimensions == 0 ) throw new CompileException( "A Vorbis residue uses a codebook there isn't" );

		Span<int> passes = stackalloc int[kinds];
		foreach ( ref var pass in passes )
		{
			pass = (int)bits.Read( 3 );
			if ( bits.ReadFlag() ) pass |= (int)bits.Read( 5 ) << 3;
		}
		used = new int[kinds * Passes];
		for ( var i = 0; i < used.Length; i++ )
		{
			used[i] = -1;
			if ( (passes[i / Passes] >> (i % Passes) & 1) == 0 ) continue;
			var book = (int)bits.Read( 8 );
			if ( book >= books.Length || books[book].Values is null or [] ) throw new CompileException( "A Vorbis residue uses a codebook there isn't" );
			used[i] = book;
		}
	}

	/// <summary>Reads the spectrum of channels, whose first <paramref name="size"/> values are 0. Silent ones aren't stored.</summary>
	public void Read( ref VorbisBits bits, VorbisCodebook[] books, scoped ReadOnlySpan<float[]> channels, scoped ReadOnlySpan<bool> silent, int size )
	{
		if ( silent.IndexOf( false ) < 0 ) return;
		var together = layout == 2 ? channels.Length : 1;
		var count = channels.Length / together;
		var limit = size * together;
		var (from, to) = (Math.Min( start, limit ), Math.Min( end, limit ));
		var parts = Math.Max( 0, to - from ) / partSize;
		if ( parts == 0 ) return;

		var chooserBook = books[chooser];
		var group = chooserBook.Dimensions;
		var chosen = new int[count * (parts + group)];
		for ( var pass = 0; pass < Passes; pass++ )
		{
			for ( var part = 0; part < parts; )
			{
				for ( var i = 0; pass == 0 && i < count; i++ )
				{
					if ( layout != 2 && silent[i] ) continue;
					var choice = chooserBook.Read( ref bits );
					if ( choice < 0 ) return;
					for ( var j = group - 1; j >= 0; j-- )
					{
						chosen[i * (parts + group) + part + j] = choice % kinds;
						choice /= kinds;
					}
				}
				for ( var last = Math.Min( parts, part + group ); part < last; part++ )
				{
					for ( var i = 0; i < count; i++ )
					{
						if ( layout != 2 && silent[i] ) continue;
						var book = used[chosen[i * (parts + group) + part] * Passes + pass];
						if ( book < 0 ) continue;
						var at = from + part * partSize;
						if ( !(layout == 2 ? ReadTogether( ref bits, books[book], channels, at ) : ReadPart( ref bits, books[book], channels[i].AsSpan( at, partSize ) )) ) return;
					}
				}
			}
		}
	}

	bool ReadPart( ref VorbisBits bits, VorbisCodebook book, Span<float> values )
	{
		var size = book.Dimensions;
		var count = partSize / size;
		for ( var i = 0; i < (layout == 0 ? count : (partSize + size - 1) / size); i++ )
		{
			var entry = book.Read( ref bits );
			if ( entry < 0 ) return false;
			var added = book.Values.AsSpan( entry * size, size );
			if ( layout == 0 )
			{
				for ( var j = 0; j < size; j++ ) values[i + j * count] += added[j];
				continue;
			}
			var to = values[(i * size)..];
			for ( var j = 0; j < Math.Min( size, to.Length ); j++ ) to[j] += added[j];
		}
		return true;
	}

	bool ReadTogether( ref VorbisBits bits, VorbisCodebook book, scoped ReadOnlySpan<float[]> channels, int at )
	{
		var size = book.Dimensions;
		var (channel, slot) = (at % channels.Length, at / channels.Length);
		for ( var left = partSize; left > 0; left -= size )
		{
			var entry = book.Read( ref bits );
			if ( entry < 0 ) return false;
			foreach ( var value in book.Values.AsSpan( entry * size, Math.Min( size, left ) ) )
			{
				channels[channel][slot] += value;
				if ( ++channel < channels.Length ) continue;
				channel = 0;
				slot++;
			}
		}
		return true;
	}
}
