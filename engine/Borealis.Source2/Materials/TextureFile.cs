using Borealis.Vulkan;
using Borealis.Source2.Compression;
using Borealis.Source2.Resources;
using System.Buffers.Binary;
using System.IO;

namespace Borealis.Source2.Materials;

/// <summary>
/// A compiled texture (<c>.vtex_c</c>) with a <c>VTEX_Header_t</c> header and mip data in smallest-first order.
/// Each mip stores its slices together and can be raw, LZ4 or Zstandard. PNG textures are one mip.
/// </summary>
public sealed class TextureFile
{
	const int FlagNoLod = 0x8, FlagCube = 0x10, FlagVolume = 0x20, FlagArray = 0x40;

	// VTEX_Format_t's PNG_RGBA8888 and PNG_DXT5: a PNG file in place of the mips
	const int PngRgba8888 = 16, PngDxt5 = 18;

	/// <summary>Size of mip 0.</summary>
	public int Width { get; private init; }

	/// <summary>Size of mip 0.</summary>
	public int Height { get; private init; }

	/// <summary>Depth of a volume; 1 otherwise.</summary>
	public int Depth { get; private init; }

	/// <summary>Slices per mip: 6 per cube, the layer count of an array.</summary>
	public int Slices { get; private init; }

	/// <summary>Mip levels.</summary>
	public int Mips { get; private init; }

	/// <summary><c>VTEX_Format_t</c>.</summary>
	public int SourceFormat { get; private init; }

	/// <summary>The Borealis.Vulkan format, or <see cref="Format.Unknown"/> for ones it has no form of (JPEG, ETC).</summary>
	public Format Format { get; private init; }

	/// <summary>Its shape.</summary>
	public TextureDimension Dimension { get; private init; }

	/// <summary>
	/// Each mip's data (all its slices, tightly packed), largest first; null for the mips finer than <see cref="TopMip"/>
	/// when only some were read. Read pooled, each array may be longer than its mip and a mip stored raw is a slice of the
	/// file's array or of the piece its raw mips were moved to (<see cref="Mip"/> is exactly it), and they're gone once
	/// <see cref="Release"/>d.
	/// </summary>
	public byte[][] MipData { get; private init; }

	/// <summary>Whether its mips are in <see cref="ContentBuffers"/> arrays, until <see cref="Release"/>.</summary>
	public bool Pooled { get; private set; }

	// A pooled read's file (ReadPooled), held while a mip is a slice of it or isn't decoded yet; each mip's piece when it's
	// one of its own; where each mip is in its array, and where each is stored in the file and how many bytes
	ContentBuffer file;
	ContentBuffer[] pooledMips;
	int[] mipOffsets, filePositions, fileStored;
	int compression;

	/// <summary>Bytes of the arrays its mips are held in, until <see cref="Release"/> for a pooled read.</summary>
	public long HeldBytes
	{
		get
		{
			if ( packedBytes > 0 ) return packedBytes;
			if ( pooledMips is null )
			{
				long whole = 0;
				foreach ( var mip in MipData ) whole += mip?.Length ?? 0;
				return whole;
			}

			long bytes = file.Capacity;
			foreach ( var piece in pooledMips ) bytes += piece.Capacity;
			return bytes;
		}
	}

	/// <summary>Return all slices of a mip, decoding it on first access if needed.</summary>
	public ReadOnlySpan<byte> Mip( int mip )
	{
		if ( MipData[mip] is null && !file.IsNull && mip >= TopMip ) DecodeMip( mip );
		return MipData[mip].AsSpan( mipOffsets?[mip] ?? 0, MipBytes( mip ) );
	}

	/// <summary>
	/// Return pooled buffers after upload. Call once for a pooled texture, after its final CPU read.
	/// </summary>
	public void Release()
	{
		if ( !Pooled ) return;
		Pooled = false;
		for ( int mip = 0; mip < MipData.Length; mip++ )
		{
			ContentBuffers.Return( pooledMips[mip] );
			pooledMips[mip] = default;
			MipData[mip] = null;
		}

		ContentBuffers.Return( file );
		file = default;
	}

	/// <summary>
	/// Decode every mip <see cref="ReadPooled"/> left to be decoded, into <see cref="ContentBuffers"/> pieces, and let the
	/// file go, its raw mips moved to a piece of their own when they're a small part of it (<see cref="Compact"/>).
	/// </summary>
	public void Decode()
	{
		if ( file.IsNull ) return;
		for ( int mip = TopMip; mip < Mips; mip++ )
		{
			if ( MipData[mip] is null ) DecodeMip( mip );
		}

		Compact();
	}

	void DecodeMip( int mip )
	{
		var size = MipBytes( mip );
		var piece = ContentBuffers.Rent( size );
		try
		{
			Decompress( file.Span.Slice( filePositions[mip], fileStored[mip] ), piece.Span, compression );
		}
		catch
		{
			ContentBuffers.Return( piece );
			throw;
		}

		pooledMips[mip] = piece;
		MipData[mip] = piece.Array;
		mipOffsets[mip] = piece.Offset;
		DecodedBytes += size;
	}

	/// <summary>
	/// Let the file's piece go once only a small part of it is still read: its raw mips (slices of it) and those left
	/// compressed. Mips of 32 KiB or less are stored raw, so nearly every file with compressed mips has some, and held whole
	/// for them it kept the compressed bytes of the mips already decoded too. When they need at most half its piece they're
	/// copied into one of their own; the file goes back at once when nothing is read from it.
	/// </summary>
	void Compact()
	{
		if ( file.IsNull ) return;
		long needed = 0;
		for ( int mip = TopMip; mip < Mips; mip++ )
		{
			if ( pooledMips[mip].IsNull ) needed += MipData[mip] is null ? fileStored[mip] : MipBytes( mip );
		}

		// Moving a tiny tail into another minimum-size rental would save nothing.
		if ( needed > file.Capacity / 2 || (needed > 0 && file.Capacity <= ContentBuffers.MinPieceBytes) ) return;

		var piece = needed > 0 ? ContentBuffers.Rent( (int)needed ) : default;
		var at = 0;
		for ( int mip = TopMip; mip < Mips && needed > 0; mip++ )
		{
			if ( !pooledMips[mip].IsNull ) continue;
			if ( MipData[mip] is null )
			{
				// Left compressed: decoded from the piece when it's needed
				file.Span.Slice( filePositions[mip], fileStored[mip] ).CopyTo( piece.Span[at..] );
				filePositions[mip] = at;
				at += fileStored[mip];
				continue;
			}

			var bytes = MipBytes( mip );
			MipData[mip].AsSpan( mipOffsets[mip], bytes ).CopyTo( piece.Span[at..] );
			MipData[mip] = piece.Array;
			mipOffsets[mip] = piece.Offset + at;
			at += bytes;
		}

		ContentBuffers.Return( file );
		file = piece;
	}

	static void Decompress( ReadOnlySpan<byte> source, Span<byte> into, int compression )
	{
		var size = into.Length;
		if ( source.Length == size || compression == 0 ) source[..Math.Min( source.Length, size )].CopyTo( into );
		else if ( compression == 1 && Lz4.Decompress( source, into ) is var lz4 && lz4 != size ) throw new InvalidDataException( $"LZ4 block held {lz4} bytes, expected {size}" );
		else if ( compression != 1 && Zstd.Decompress( source, into ) is var zstd && zstd != size ) throw new InvalidDataException( $"Zstandard data held {zstd} bytes, expected {size}" );
	}

	/// <summary>Index of the finest loaded mip, or zero for an unsupported format.</summary>
	public int TopMip { get; private init; }

	/// <summary>The file on disk it was read from, when its reader says (null for a package's): its finer mips are read from there.</summary>
	public string Source { get; set; }

	/// <summary>
	/// The finest mip of its tail: the smallest mips that fit <see cref="TailBytes"/> together, at least the last. Texture
	/// streaming keeps them always.
	/// </summary>
	public int TailTop { get; private init; }

	/// <summary>Bytes of mips a tail fits in.</summary>
	public const int TailBytes = 64 << 10;

	/// <summary>Read from <see cref="TailTop"/>, as <see cref="Read(byte[], int)"/>'s top.</summary>
	public const int Tail = -1;

	/// <summary>A mip's decoded bytes, every slice.</summary>
	public int MipBytes( int mip )
	{
		var w = Math.Max( Width >> mip, 1 );
		var h = Math.Max( Height >> mip, 1 );
		var d = Dimension == TextureDimension.Texture3D ? Math.Max( Depth >> mip, 1 ) : 1;
		return Format.RowPitch( w ) * Format.Rows( h ) * d * Slices;
	}

	// A runtime source supplies a contiguous range in the same order as raw VTEX mips.
	// The omitted coarser levels must be copied from the current image before publication.
	int packedBytes;
	internal static TextureFile FromMips( int width, int height, int mips, Format format, int tail, int top, int end,
		byte[] data, ContentBuffer rental = default )
	{
		var file = new TextureFile
		{
			Width = width,
			Height = height,
			Depth = 1,
			Slices = 1,
			Mips = mips,
			Dimension = TextureDimension.Texture2D,
			Format = format,
			TopMip = top,
			TailTop = tail,
			MipData = new byte[mips][],
			mipOffsets = new int[mips],
			Pooled = !rental.IsNull
		};
		if ( file.Pooled )
		{
			file.pooledMips = new ContentBuffer[mips];
			file.pooledMips[top] = rental;
		}
		int offset = rental.Offset;
		for ( int mip = end - 1; mip >= top; mip-- )
		{
			file.MipData[mip] = data;
			file.mipOffsets[mip] = offset;
			offset = checked(offset + file.MipBytes( mip ));
		}
		if ( offset - rental.Offset != (file.Pooled ? rental.Length : data.Length) ) throw new InvalidDataException( "Unexpected mip data size." );
		if ( !file.Pooled ) file.packedBytes = data.Length;
		return file;
	}

	/// <summary>
	/// The finest mip with no side past <paramref name="maxSide"/> (0 or less for any), as far as the last.
	/// </summary>
	internal int TopWithin( int maxSide )
	{
		var top = 0;
		while ( maxSide > 0 && top < Mips - 1 && Math.Max( Width, Height ) >> top > maxSide ) top++;
		return top;
	}

	/// <summary>
	/// As a texture of the mips read alone, <see cref="TopMip"/> its first and its size. Takes this one's mips over.
	/// </summary>
	internal TextureFile WithoutFinerMips()
	{
		if ( TopMip == 0 ) return this;
		var reduced = new TextureFile
		{
			Width = Math.Max( Width >> TopMip, 1 ),
			Height = Math.Max( Height >> TopMip, 1 ),
			Depth = Dimension == TextureDimension.Texture3D ? Math.Max( Depth >> TopMip, 1 ) : Depth,
			Slices = Slices,
			Mips = Mips - TopMip,
			SourceFormat = SourceFormat,
			Format = Format,
			Dimension = Dimension,
			MipData = MipData[TopMip..],
			TailTop = Math.Max( TailTop - TopMip, 0 ),
			Source = Source,
			Pooled = Pooled,
			pooledMips = pooledMips?[TopMip..],
			file = file,
			mipOffsets = mipOffsets?[TopMip..],
			filePositions = filePositions?[TopMip..],
			fileStored = fileStored?[TopMip..],
			compression = compression,
			DecodedBytes = DecodedBytes,
		};
		file = default;
		Pooled = false;
		return reduced;
	}

	/// <summary>
	/// A half float texture as BC6H, an eighth of the size, <see cref="Release"/>ing this one; this one when it's another
	/// format, or has alpha, which BC6H doesn't (it reads as 1). Slow enough to want a worker.
	/// </summary>
	internal TextureFile CompressHdr()
	{
		if ( Format != Format.RGBA16Float || Dimension == TextureDimension.Texture3D || TopMip > 0 ) return this;
		for ( int mip = Mips - 1; mip >= 0; mip-- )
		{
			if ( !Bc6hEncoder.HasNoAlpha( Mip( mip ) ) ) return this;
		}

		var compressed = new TextureFile
		{
			Width = Width,
			Height = Height,
			Depth = Depth,
			Slices = Slices,
			Mips = Mips,
			SourceFormat = 19,
			Format = Format.BC6HUfloat,
			Dimension = Dimension,
			MipData = new byte[Mips][],
			TailTop = TailTop,
			Source = Source,
			Pooled = true,
			pooledMips = new ContentBuffer[Mips],
			mipOffsets = new int[Mips],
			DecodedBytes = DecodedBytes,
		};
		try
		{
			for ( int mip = 0; mip < Mips; mip++ )
			{
				var piece = ContentBuffers.Rent( compressed.MipBytes( mip ) );
				compressed.pooledMips[mip] = piece;
				compressed.MipData[mip] = piece.Array;
				compressed.mipOffsets[mip] = piece.Offset;
				int from = MipBytes( mip ) / Slices, to = piece.Length / Slices;
				for ( int slice = 0; slice < Slices; slice++ )
					Bc6hEncoder.Encode( Mip( mip ).Slice( slice * from, from ), Math.Max( Width >> mip, 1 ), Math.Max( Height >> mip, 1 ), piece.Span.Slice( slice * to, to ) );
			}
		}
		catch
		{
			compressed.Release();
			throw;
		}

		Release();
		return compressed;
	}

	internal static TextureFile ReadTail( ReadOnlySpan<byte> prefix ) => Read( prefix, Tail, false, default, int.MaxValue, hash: true );

	/// <summary>Read a texture from its <c>.vtex_c</c> bytes.</summary>
	public static TextureFile Read( byte[] data ) => Read( data, 0 );

	/// <summary>
	/// For separately stored mips, read from <paramref name="top"/> (or <see cref="Tail"/>) through the coarsest mip.
	/// A prefix must contain the coarsest mip and limits the read to complete mips in the requested range.
	/// </summary>
	public static TextureFile Read( byte[] data, int top ) => Read( data, top, pooled: false );

	/// <summary>
	/// Like <see cref="Read(byte[], int)"/>, with optional pooled mip storage. Call <see cref="Release"/> after upload
	/// when pooling is enabled.
	/// </summary>
	public static TextureFile Read( ReadOnlySpan<byte> data, int top, bool pooled ) => Read( data, top, pooled, default, int.MaxValue, hash: false );

	/// <summary>
	/// Takes ownership of the pooled file buffer and reads raw mips in place. Set <paramref name="decode"/> to false
	/// to defer decompression until <see cref="Stage"/>, <see cref="Decode"/> or <see cref="Mip"/>. Call <see cref="Release"/> after use.
	/// </summary>
	public static TextureFile ReadPooled( ContentBuffer file, int top, bool decode = true )
		=> ReadOwned( file, top, decode ? int.MaxValue : 0, hash: false );

	/// <summary>
	/// Hash stored mip bytes for <see cref="ContentHash"/> and defer separately compressed mips at or coarser than <paramref name="undecodedFrom"/>.
	/// PNG textures decode on read.
	/// </summary>
	public static TextureFile ReadPooledUndecodedFrom( ContentBuffer file, int top, int undecodedFrom )
		=> ReadOwned( file, top, undecodedFrom, hash: true );

	static TextureFile ReadOwned( ContentBuffer file, int top, int undecodedFrom, bool hash )
	{
		try
		{
			return Read( file.Span, top, true, file, undecodedFrom, hash );
		}
		catch
		{
			ContentBuffers.Return( file );
			throw;
		}
	}

	static TextureFile Read( ReadOnlySpan<byte> data, int top, bool pooled, ContentBuffer owned, int undecodedFrom, bool hash )
	{
		var header = new Header( data );
		top = Math.Clamp( top < 0 ? header.TailTop : top, 0, header.Mips - 1 );

		var mipData = new byte[header.Mips][];
		var hashes = hash ? new long[header.Mips] : null;
		long decoded = 0;
		ContentBuffer[] pieces = null;
		int[] offsets = null, positions = null, storedSizes = null;
		var inFile = false;
		if ( header.Png )
		{
			if ( header.HeaderBytes > data.Length ) throw new InvalidDataException( $"Texture's PNG starts at {header.HeaderBytes}, past {data.Length}" );
			var png = data[header.HeaderBytes..];
			if ( pooled )
			{
				var pixels = Png.DecodePooled( png, header.Width, header.Height );
				pieces = [pixels];
				offsets = [pixels.Offset];
				mipData[0] = pixels.Array;
			}
			else
			{
				var (width, height, rgba) = Png.Decode( png );
				if ( width != header.Width || height != header.Height ) throw new InvalidDataException( $"Texture's PNG is {width}x{height}, not {header.Width}x{header.Height}" );
				mipData[0] = rgba;
			}
			top = 0;
		}
		else if ( header.GpuFormat != Format.Unknown )
		{
			if ( pooled )
			{
				pieces = new ContentBuffer[header.Mips];
				offsets = new int[header.Mips];
			}

			if ( !owned.IsNull )
			{
				positions = new int[header.Mips];
				storedSizes = new int[header.Mips];
			}

			try
			{
				var position = header.HeaderBytes;
				for ( int mip = header.Mips - 1; mip >= top; mip-- )
				{
					var size = header.Size( mip );
					var stored = header.Stored( mip );
					if ( header.Compression == 0 && stored < size ) throw new InvalidDataException( $"Uncompressed mip {mip} held {stored} bytes, expected {size}" );
					if ( (long)position + stored > data.Length )
					{
						// A streaming prefix can end mid-mip. Only complete mips are usable.
						if ( mip == header.Mips - 1 ) throw new InvalidDataException( $"Texture data ends before mip {mip}" );
						top = mip + 1;
						break;
					}

					var source = data.Slice( position, stored );
					if ( hash ) hashes[mip] = Hash( source );
					if ( !owned.IsNull )
					{
						positions[mip] = position;
						storedSizes[mip] = stored;
					}

					if ( !owned.IsNull && (stored == size || header.Compression == 0) )
					{
						mipData[mip] = owned.Array;
						offsets[mip] = owned.Offset + position;
						inFile = true;
					}
					else if ( !owned.IsNull && mip >= undecodedFrom )
					{
						inFile = true;
					}
					else if ( pooled )
					{
						var piece = ContentBuffers.Rent( size );
						pieces[mip] = piece;
						mipData[mip] = piece.Array;
						offsets[mip] = piece.Offset;
						Decompress( source, piece.Span, header.Compression );
						if ( stored != size ) decoded += size;
					}
					else
					{
						var bytes = new byte[size];
						mipData[mip] = bytes;
						Decompress( source, bytes, header.Compression );
						if ( stored != size ) decoded += size;
					}

					position += stored;
				}
			}
			catch when ( pooled )
			{
				foreach ( var piece in pieces ) ContentBuffers.Return( piece );
				throw;
			}
		}
		else
		{
			pooled = false;
		}

		// A file nothing is read from any more goes back at once (its caller gave it up)
		if ( !owned.IsNull && !inFile )
		{
			ContentBuffers.Return( owned );
			owned = default;
		}

		var texture = new TextureFile
		{
			Width = header.Width,
			Height = header.Height,
			Depth = header.Volume ? Math.Max( header.Depth, 1 ) : 1,
			Slices = header.Slices,
			Mips = header.Mips,
			SourceFormat = header.SourceFormat,
			Format = header.GpuFormat,
			Dimension = header.Volume ? TextureDimension.Texture3D : header.Cube ? (header.Array ? TextureDimension.TextureCubeArray : TextureDimension.TextureCube) : header.Array ? TextureDimension.Texture2DArray : TextureDimension.Texture2D,
			MipData = mipData,
			TopMip = header.GpuFormat == Format.Unknown ? 0 : top,
			TailTop = header.TailTop,
			Pooled = pooled,
			pooledMips = pooled ? pieces : null,
			file = owned,
			mipOffsets = offsets,
			filePositions = positions,
			fileStored = storedSizes,
			compression = header.Compression,
			mipHashes = hashes,
			DecodedBytes = decoded,
		};

		// The file kept for its raw or undecoded mips: only what they need of it, when that's a small part
		texture.Compact();
		return texture;
	}

	/// <summary>Bytes decompressed into mip storage. This excludes mips decoded into staging scratch space.</summary>
	public long DecodedBytes { get; private set; }

	// Each read mip's stored bytes, hashed as they're read (0 for a PNG's, which are made from it); null when not hashed
	long[] mipHashes;

	static long Hash( ReadOnlySpan<byte> bytes )
	{
		var hash = new HashCode();
		hash.AddBytes( bytes );
		return (long)(uint)hash.ToHashCode() << 32 | (uint)bytes.Length;
	}

	/// <summary>
	/// Process-local hash of the stored bytes from <paramref name="from"/> through the coarsest mip. Returns zero if any
	/// requested mip is missing or unhashed. Only <see cref="ReadPooledUndecodedFrom"/> hashes mips, and it skips PNGs.
	/// </summary>
	public long ContentHash( int from )
	{
		if ( mipHashes is null || from < TopMip || from >= Mips ) return 0;
		var hash = new HashCode();
		for ( int mip = from; mip < Mips; mip++ )
		{
			if ( mipHashes[mip] == 0 ) return 0;
			hash.Add( mipHashes[mip] );
		}

		return (long)(uint)hash.ToHashCode() << 32 | (uint)(Mips - from) | 1L << 31;
	}

	/// <summary>
	/// How many bytes from the start of a file <see cref="Read(byte[], int)"/> needs for mips from <paramref name="top"/>
	/// (or the tail), worked out from what <paramref name="prefix"/> holds. When that's more than the prefix, read that
	/// much and ask again: a prefix shorter than the header only says how long the header is.
	/// </summary>
	public static long PrefixNeeded( byte[] prefix, int top ) => PrefixNeeded( prefix.AsSpan(), top );

	/// <summary>As <see cref="PrefixNeeded(byte[], int)"/>, from the bytes read so far.</summary>
	public static long PrefixNeeded( ReadOnlySpan<byte> prefix, int top )
	{
		if ( prefix.Length < 16 ) return 16;
		var headerSize = BinaryPrimitives.ReadUInt32LittleEndian( prefix );
		if ( prefix.Length < headerSize ) return headerSize;

		var header = new Header( prefix );
		if ( header.GpuFormat == Format.Unknown ) return header.HeaderBytes;
		if ( header.Png ) return prefix.Length <= header.HeaderBytes ? header.HeaderBytes + 8 : header.HeaderBytes + Png.Length( prefix[header.HeaderBytes..] );
		top = Math.Clamp( top < 0 ? header.TailTop : top, 0, header.Mips - 1 );
		long bytes = header.HeaderBytes;
		for ( int mip = top; mip < header.Mips; mip++ ) bytes += header.Stored( mip );
		return bytes;
	}

	/// <summary>The <c>VTEX_Header_t</c>, and each mip's stored size, read from the file's bytes as they're needed.</summary>
	readonly ref struct Header
	{
		public readonly int Width, Height, Depth, SourceFormat, Mips, Slices, Compression, HeaderBytes, TailTop;
		public readonly bool Cube, Array, Volume, Png;
		public readonly Format GpuFormat;

		// Where the compressed mip sizes are listed and how many, if they are
		readonly ReadOnlySpan<byte> compressedSizes;

		public Header( ReadOnlySpan<byte> data )
		{
			var (headerBytes, offset, dataSize) = ResourceFile.FindBlock( data, "DATA"u8 );
			if ( dataSize < 40 ) throw new InvalidDataException( $"Texture header of {dataSize} bytes" );
			HeaderBytes = headerBytes;
			var header = data[offset..];
			var flags = BinaryPrimitives.ReadUInt16LittleEndian( header[2..] );
			Width = BinaryPrimitives.ReadUInt16LittleEndian( header[20..] );
			Height = BinaryPrimitives.ReadUInt16LittleEndian( header[22..] );
			Depth = BinaryPrimitives.ReadUInt16LittleEndian( header[24..] );
			SourceFormat = header[26];
			Mips = Math.Max( (int)header[27], 1 );
			Png = SourceFormat is PngRgba8888 or PngDxt5;
			var extraStart = offset + 32;
			var extraOffset = BinaryPrimitives.ReadInt32LittleEndian( header[32..] );
			var extraCount = BinaryPrimitives.ReadInt32LittleEndian( header[36..] );
			if ( extraCount < 0 || extraCount > data.Length / 12 ) throw new InvalidDataException( $"Texture has {extraCount} extra data entries" );

			Cube = (flags & FlagCube) != 0;
			Array = (flags & FlagArray) != 0;
			Volume = (flags & FlagVolume) != 0;
			Slices = (Array ? Math.Max( Depth, 1 ) : 1) * (Cube ? 6 : 1);
			GpuFormat = Png ? Format.RGBA8Unorm : FormatOf( SourceFormat );

			// A PNG is one image and one mip, as the native loader reads it
			if ( Png ) Mips = 1;

			// Compressed mip sizes, if any
			compressedSizes = default;
			Compression = 0;
			for ( int i = 0; i < extraCount; i++ )
			{
				var entry = Within( data, (long)extraStart + extraOffset + i * 12L, 12 );
				var type = BinaryPrimitives.ReadInt32LittleEndian( data[entry..] );
				if ( type != 4 ) continue;

				var start = Within( data, entry + 4L + BinaryPrimitives.ReadInt32LittleEndian( data[(entry + 4)..] ), 12 );
				Compression = BinaryPrimitives.ReadInt32LittleEndian( data[start..] );
				var sizeCount = BinaryPrimitives.ReadInt32LittleEndian( data[(start + 8)..] );
				if ( sizeCount < 0 ) throw new InvalidDataException( $"Texture lists {sizeCount} compressed mip sizes" );
				var sizesStart = Within( data, start + 4L + BinaryPrimitives.ReadInt32LittleEndian( data[(start + 4)..] ), sizeCount * 4L );
				compressedSizes = data.Slice( sizesStart, sizeCount * 4 );
			}

			TailTop = (flags & FlagNoLod) != 0 ? 0 : Mips - 1;
			if ( TailTop == 0 || GpuFormat == Format.Unknown || Png ) return;

			long tail = 0;
			for ( int mip = Mips - 1; mip >= 0; mip-- )
			{
				tail += Size( mip );
				if ( tail <= TailBytes ) TailTop = mip;
			}
		}

		/// <summary>Where <paramref name="length"/> bytes at <paramref name="at"/> start, when they're all in the data.</summary>
		static int Within( ReadOnlySpan<byte> data, long at, long length )
		{
			if ( at < 0 || at + length > data.Length ) throw new InvalidDataException( $"Texture header field of {length} bytes at {at} runs past {data.Length}" );
			return (int)at;
		}

		/// <summary>A mip's bytes in the file: its compressed size where they're listed, else its decoded size.</summary>
		public int Stored( int mip )
		{
			if ( GpuFormat == Format.Unknown || Png ) return 0;
			if ( mip * 4 >= compressedSizes.Length ) return Size( mip );
			var stored = BinaryPrimitives.ReadUInt32LittleEndian( compressedSizes[(mip * 4)..] );
			if ( stored > int.MaxValue ) throw new InvalidDataException( $"Mip {mip} of {stored} bytes" );
			return (int)stored;
		}

		/// <summary>A mip's decoded bytes, every slice.</summary>
		public int Size( int mip )
		{
			var w = Math.Max( Width >> mip, 1 );
			var h = Math.Max( Height >> mip, 1 );
			var d = Volume ? Math.Max( Depth >> mip, 1 ) : 1;
			var bytes = (long)GpuFormat.RowPitch( w ) * GpuFormat.Rows( h ) * d * Slices;
			if ( bytes > int.MaxValue ) throw new InvalidDataException( $"Mip {mip} of {w}x{h}x{d}, {Slices} slices, is {bytes} bytes" );
			return (int)bytes;
		}
	}

	/// <summary>Whether a texture can be loaded from its mip tail alone.</summary>
	internal static bool CanStream( ReadOnlySpan<byte> prefix )
	{
		var header = new Header( prefix );
		return header.TailTop > 0 && !header.Cube && !header.Volume && !header.Array && header.GpuFormat != Format.Unknown;
	}

	/// <summary>Decode a complete chain straight into the smallest-first layout used for runtime uploads.</summary>
	internal static byte[] ReadMipChain( byte[] bytes, out int mips )
	{
		var header = new Header( bytes );
		mips = header.Mips;
		if ( header.Png ) return Read( bytes ).MipData[0];
		if ( header.GpuFormat == Format.Unknown ) throw new NotSupportedException( $"VTEX format {header.SourceFormat}" );

		int length = 0;
		long end = header.HeaderBytes;
		for ( int mip = 0; mip < mips; mip++ )
		{
			int size = header.Size( mip ), stored = header.Stored( mip );
			if ( header.Compression == 0 && stored < size ) throw new InvalidDataException( $"Incomplete VTEX mip {mip}" );
			length = checked(length + size);
			end += stored;
		}
		if ( end > bytes.Length ) throw new InvalidDataException( "Incomplete VTEX mip chain" );

		var pixels = GC.AllocateUninitializedArray<byte>( length );
		int source = header.HeaderBytes, destination = 0;
		for ( int mip = mips - 1; mip >= 0; mip-- )
		{
			int size = header.Size( mip ), stored = header.Stored( mip );
			Decompress( bytes.AsSpan( source, stored ), pixels.AsSpan( destination, size ), header.Compression );
			source += stored;
			destination += size;
		}
		return pixels;
	}

	/// <summary>Read a <c>.vtex_c</c> from disk.</summary>
	public static TextureFile Load( string path ) => Read( File.ReadAllBytes( path ) );

	static Format FormatOf( int format ) => format switch
	{
		1 => Format.BC1Unorm,
		2 => Format.BC3Unorm,
		3 => Format.R8Unorm,
		4 => Format.RGBA8Unorm,
		5 => Format.R16Unorm,
		6 => Format.RG16Unorm,
		7 => Format.RGBA16Unorm,
		8 => Format.R16Float,
		9 => Format.RG16Float,
		10 => Format.RGBA16Float,
		11 => Format.R32Float,
		12 => Format.RG32Float,
		13 => Format.RGB32Float,
		14 => Format.RGBA32Float,
		19 => Format.BC6HUfloat,
		20 => Format.BC7Unorm,
		21 => Format.BC5Unorm,
		22 => Format.RG8Unorm,
		27 => Format.BC4Unorm,
		28 => Format.BGRA8Unorm,
		_ => Format.Unknown,
	};

	/// <summary>
	/// Create a sampled texture from all loaded mips and slices, with both linear and sRGB views where supported.
	/// Unsupported formats throw. A failed upload releases the texture before propagating the exception.
	/// </summary>
	public TextureHandle Create( Device gpu, string name )
	{
		var texture = CreateEmpty( gpu, name );
		try
		{
			for ( int mip = TopMip; mip < Mips; mip++ ) Write( gpu, texture, mip );
		}
		catch
		{
			gpu.Destroy( texture );
			throw;
		}

		return texture;
	}

	/// <summary>
	/// A sampled texture of the mips read (<see cref="TopMip"/> its first), nothing written yet: fill each with
	/// <see cref="Write"/>.
	/// </summary>
	public TextureHandle CreateEmpty( Device gpu, string name )
	{
		if ( Format == Format.Unknown ) throw new NotSupportedException( $"{name}: VTEX format {SourceFormat} has no Borealis.Vulkan form" );

		return gpu.CreateTexture( new TextureInfo
		{
			Width = Math.Max( Width >> TopMip, 1 ),
			Height = Math.Max( Height >> TopMip, 1 ),
			Depth = Dimension == TextureDimension.Texture3D ? Math.Max( Depth >> TopMip, 1 ) : Depth,
			Layers = Dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray ? Slices / 6 : Slices,
			Mips = Mips - TopMip,
			Samples = 1,
			Dimension = Dimension,
			Format = Format,
			Usage = TextureUsage.Sampled | TextureUsage.CopyDestination | TextureUsage.CopySource,
			Name = name,
			Content = true,
		} );
	}

	/// <summary>Where each mip is stored in a texture's file, how many bytes it's stored in and how many it decodes to; for tests.</summary>
	internal static (int Position, int Stored, int Size)[] StoredMips( ReadOnlySpan<byte> data )
	{
		var header = new Header( data );
		var mips = new (int, int, int)[header.Mips];
		var position = header.HeaderBytes;
		for ( int mip = header.Mips - 1; mip >= 0; mip-- )
		{
			mips[mip] = (position, header.Stored( mip ), header.Size( mip ));
			position += header.Stored( mip );
		}

		return mips;
	}

	/// <summary>Block rows of a mip: what <see cref="WriteRows"/> writes a band of.</summary>
	public int MipRows( int mip ) => Format.Rows( Math.Max( Height >> mip, 1 ) );

	/// <summary>
	/// Write a band of one read mip into <see cref="CreateEmpty"/>'s texture: block rows from <paramref name="firstRow"/>, as
	/// many whole rows as fit <paramref name="maxBytes"/> (at least one with <paramref name="atLeastOne"/>), so a mip larger
	/// than a frame's uploads goes over several. A volume or a texture of several slices goes whole, if it fits or
	/// <paramref name="atLeastOne"/>. The rows written; their bytes in <paramref name="bytes"/>.
	/// </summary>
	public int WriteRows( Device gpu, TextureHandle texture, int mip, int firstRow, long maxBytes, bool atLeastOne, out long bytes )
	{
		bytes = 0;
		var rows = MipRows( mip );
		var data = Mip( mip );
		if ( Slices > 1 || Dimension == TextureDimension.Texture3D )
		{
			if ( data.Length > maxBytes && !atLeastOne ) return 0;
			bytes = Write( gpu, texture, mip );
			return rows;
		}

		var pitch = Format.RowPitch( Math.Max( Width >> mip, 1 ) );
		var count = (int)Math.Min( rows - firstRow, Math.Max( maxBytes, 0 ) / pitch );
		if ( count <= 0 && atLeastOne ) count = 1;
		if ( count <= 0 ) return 0;

		var blockHeight = Format.IsCompressed() ? 4 : 1;
		var height = Math.Max( Height >> mip, 1 );
		var y = firstRow * blockHeight;
		gpu.WriteTextureRows( texture, data.Slice( firstRow * pitch, count * pitch ), mip - TopMip, 0, y, Math.Min( count * blockHeight, height - y ), firstRow == 0 ? ImageLayout.Undefined : ImageLayout.ShaderRead );
		bytes = (long)count * pitch;
		return count;
	}

	/// <summary>Write one read mip, every slice, into <see cref="CreateEmpty"/>'s texture; its bytes.</summary>
	public int Write( Device gpu, TextureHandle texture, int mip )
	{
		var data = Mip( mip );
		var size = data.Length / Slices;
		for ( int slice = 0; slice < Slices; slice++ ) gpu.WriteTexture( texture, data.Slice( slice * size, size ), mip - TopMip, slice );
		return data.Length;
	}

	/// <summary>
	/// As <see cref="Create(Device, string)"/>, with every mip and slice written by <paramref name="list"/> instead of a
	/// submission that waits: readable (<see cref="ImageLayout.ShaderRead"/>) once the list has run.
	/// </summary>
	public TextureHandle Create( Device gpu, string name, CommandList list )
	{
		var texture = CreateEmpty( gpu, name );
		list.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
		for ( int mip = TopMip; mip < Mips; mip++ )
		{
			var data = Mip( mip );
			var size = data.Length / Slices;
			int width = Math.Max( Width >> mip, 1 ), height = Math.Max( Height >> mip, 1 );
			for ( int slice = 0; slice < Slices; slice++ ) list.UpdateTexture( texture, data.Slice( slice * size, size ), mip - TopMip, slice, width, height );
		}

		list.Barrier( TextureBarrier.Transition( texture, ImageLayout.CopyDestination, ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.ShaderRead ) );
		return texture;
	}

	/// <summary>Bytes <see cref="Stage"/> writes: every mip read, each slice from a 16-byte boundary that's a whole texel block too.</summary>
	public long StagedBytes
	{
		get
		{
			long at = 0;
			var alignment = StageAlignment;
			for ( int mip = TopMip; mip < Mips; mip++ )
			{
				var size = MipBytes( mip ) / Slices;
				for ( int slice = 0; slice < Slices; slice++ ) at = Staged( at, alignment ) + size;
			}

			return at;
		}
	}

	/// <summary>
	/// Where each staged slice starts a multiple of: 16 bytes and the format's block (a copy's buffer offset is a whole
	/// block), 48 for 12-byte <see cref="Format.RGB32Float"/> texels.
	/// </summary>
	int StageAlignment
	{
		get
		{
			var block = Format.BytesPerBlock();
			return block <= 0 ? 16 : 16 * (block >> Math.Min( 4, System.Numerics.BitOperations.TrailingZeroCount( block ) ));
		}
	}

	static long Staged( long at, int alignment ) => (at + alignment - 1) / alignment * alignment;

	// An upload buffer's memory, or none where it isn't mapped (it's written through the device then)
	static Span<byte> Mapped( Device gpu, BufferHandle buffer )
	{
		try
		{
			return gpu.Map( buffer );
		}
		catch ( InvalidOperationException )
		{
			return default;
		}
	}

	/// <summary>
	/// Stage all loaded mips and slices in at least <see cref="StagedBytes"/> bytes for <see cref="CopyStaged"/>.
	/// For contiguous deferred mips, the mapped staging path decodes into a rented scratch buffer and copies from there.
	/// </summary>
	public void Stage( Device gpu, BufferHandle staging )
	{
		long at = 0;
		var alignment = StageAlignment;
		var mapped = !file.IsNull ? Mapped( gpu, staging ) : default;
		for ( int mip = TopMip; mip < Mips; mip++ )
		{
			var bytes = MipBytes( mip );
			if ( MipData[mip] is null && !file.IsNull && mapped.Length > 0 && (Slices == 1 || bytes / Slices % alignment == 0) )
			{
				// Decoded in a scratch array given back at once (upload memory is slow to read, and decoders read what they
				// wrote), then copied
				at = Staged( at, alignment );
				var scratch = ContentBuffers.Rent( bytes );
				try
				{
					Decompress( file.Span.Slice( filePositions[mip], fileStored[mip] ), scratch.Span, compression );
					scratch.Span.CopyTo( mapped.Slice( (int)at, bytes ) );
				}
				finally
				{
					ContentBuffers.Return( scratch );
				}

				at += bytes;
				continue;
			}

			var data = Mip( mip );
			var size = data.Length / Slices;
			for ( int slice = 0; slice < Slices; slice++ )
			{
				at = Staged( at, alignment );
				gpu.WriteBuffer( staging, data.Slice( slice * size, size ), at );
				at += size;
			}
		}
	}

	/// <summary>
	/// Record copies of what <see cref="Stage"/> wrote into every mip and slice of <paramref name="texture"/>, as
	/// <see cref="Create(Device, string, CommandList)"/> writes them: readable (<see cref="ImageLayout.ShaderRead"/>) once the
	/// list has run.
	/// </summary>
	public void CopyStaged( CommandList list, BufferHandle staging, TextureHandle texture )
	{
		list.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
		long at = 0;
		var alignment = StageAlignment;
		for ( int mip = TopMip; mip < Mips; mip++ )
		{
			var size = MipBytes( mip ) / Slices;
			int width = Math.Max( Width >> mip, 1 ), height = Math.Max( Height >> mip, 1 );
			for ( int slice = 0; slice < Slices; slice++ )
			{
				at = Staged( at, alignment );
				list.CopyBufferToTexture( staging, at, texture, mip - TopMip, slice, width, height );
				at += size;
			}
		}

		list.Barrier( TextureBarrier.Transition( texture, ImageLayout.CopyDestination, ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.ShaderRead ) );
	}
}
