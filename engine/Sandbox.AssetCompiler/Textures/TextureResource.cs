using System.IO.Compression;
using System.Numerics;

namespace Sandbox.AssetCompiler.Textures;

using Vector4 = System.Numerics.Vector4;

/// <summary>Everything a compiled texture's file says, and how it's written.</summary>
sealed class TextureResource
{
	[Flags]
	public enum Flag : ushort
	{
		ClampS = 1,
		ClampT = 2,
		ClampU = 4,
		NoLod = 8,
		Cube = 0x10,
		Volume = 0x20,
		Array = 0x40,
		DilatedColor = 0x80,
		YCoCg = 0x100,
	}

	enum Extra
	{
		Fallback = 1,
		Sheet = 2,
		Metadata = 3,
		MipSizes = 4,
		Radiance = 5,
	}

	const int HeaderSize = 40, ExtraSize = 12, MetadataSize = 128;

	/// <summary>The engine reads this much of a file before it knows how big the header is.</summary>
	const int LargestHeader = 128 * 1024;

	/// <summary>What compressing a mip has to save. Less isn't worth unpacking it.</summary>
	public const int LeastSaving = 32 * 1024;

	const int MostOfSizePercent = 95;

	const int Zstandard = 2;

	public Flag Flags { get; set; }
	public Vector4 Reflectivity { get; set; }
	public int Width { get; set; }
	public int Height { get; set; }

	/// <summary>Slices of a volume, or how many textures an array has.</summary>
	public int Depth { get; set; }

	/// <summary>The number the header has for the format.</summary>
	public byte Format { get; set; }

	/// <summary>Whether mips are worth compressing. The format's blocks compress as well at a lower level.</summary>
	public bool Compress { get; set; }

	public bool IsBlocks { get; set; }

	/// <summary>A tiny copy the engine shows while the texture loads.</summary>
	public byte[] Fallback { get; set; }

	public byte[] Sheet { get; set; }

	public int DisplayWidth { get; set; }
	public int DisplayHeight { get; set; }
	public int MotionVectorDistance { get; set; }

	/// <summary>Light from around each cube, as <see cref="CubeMaps.Radiance"/> has it.</summary>
	public float[] Radiance { get; set; }

	/// <summary>
	/// Each mip's texels, largest first. A mip can have a form that compresses better, which is used if it's compressed.
	/// </summary>
	public List<(byte[] Plain, byte[] Compressible)> Mips { get; } = [];

	/// <summary>A picture's own file in place of the mips.</summary>
	public byte[] File { get; set; }

	bool HasMetadata => DisplayWidth != 0 && DisplayHeight != 0 && (DisplayWidth != Width || DisplayHeight != Height) || MotionVectorDistance != 0;

	public void Write( CompileContext context, int mipCount )
	{
		context.ResourceVersion = 1;
		var data = context.Data;
		var header = data.Allocate( HeaderSize );
		data.Set( header, (ushort)1 );
		data.Set( header + 2, (ushort)Flags );
		data.Set( header + 4, Reflectivity );
		data.Set( header + 20, checked((ushort)Width) );
		data.Set( header + 22, checked((ushort)Height) );
		data.Set( header + 24, checked((ushort)Depth) );
		data.Set( header + 26, Format );
		data.Set( header + 27, checked((byte)mipCount) );

		var stored = Compress ? CompressMips( context.Token ) : null;
		var extras = new List<(Extra Type, byte[] Data)>();
		if ( Fallback is not null ) extras.Add( (Extra.Fallback, Fallback) );
		if ( Sheet is not null ) extras.Add( (Extra.Sheet, Sheet) );
		if ( HasMetadata )
		{
			var metadata = new byte[MetadataSize];
			BitConverter.TryWriteBytes( metadata.AsSpan( 2 ), checked((ushort)DisplayWidth) );
			BitConverter.TryWriteBytes( metadata.AsSpan( 4 ), checked((ushort)DisplayHeight) );
			BitConverter.TryWriteBytes( metadata.AsSpan( 6 ), checked((ushort)MotionVectorDistance) );
			extras.Add( (Extra.Metadata, metadata) );
		}
		if ( Compress ) extras.Add( (Extra.MipSizes, null) );
		if ( Radiance is not null ) extras.Add( (Extra.Radiance, null) );

		var table = data.Allocate( extras.Count * ExtraSize, 4 );
		data.SetArray( header + 32, table, extras.Count );
		for ( var i = 0; i < extras.Count; i++ )
		{
			var (type, content) = extras[i];
			var entry = table + i * ExtraSize;
			data.Set( entry, (int)type );
			if ( content is not null )
			{
				// Not aligned on its own, but what's in it expects to be
				data.SetArray( entry + 4, data.WriteArray<byte>( content, 4 ), content.Length );
			}
			else if ( type == Extra.MipSizes )
			{
				var sizes = data.Allocate( 12, 4 );
				data.SetArray( entry + 4, sizes, 12 );
				data.Set( sizes, stored.Any( x => x.Packed ) ? Zstandard : 0 );
				data.SetArray( sizes + 4, data.WriteArray<int>( stored.Select( x => x.Data.Length ).ToArray(), 4 ), stored.Count );
			}
			else
			{
				var radiance = data.Allocate( 8, 4 );
				data.SetArray( entry + 4, radiance, 8 );
				data.SetArray( radiance, data.WriteArray<float>( Radiance, 4 ), Radiance.Length );
			}
		}
		if ( data.Length > LargestHeader ) throw new CompileException( $"The texture's header is {data.Length / 1024} KB, and the engine can only load {LargestHeader / 1024} KB. Its sheet has too many frames" );

		if ( File is not null )
		{
			context.Streaming.Write( File );
			return;
		}

		// Smallest first, so the engine can load some of them by reading only the start
		for ( var mip = Mips.Count - 1; mip >= 0; mip-- ) context.Streaming.Write( stored is null ? Mips[mip].Plain : stored[mip].Data );
	}

	List<(byte[] Data, bool Packed)> CompressMips( CancellationToken token )
	{
		var stored = new (byte[], bool)[Mips.Count];
		Parallel.For( 0, Mips.Count, new() { CancellationToken = token }, mip =>
		{
			var (plain, compressible) = Mips[mip];
			compressible ??= plain;
			stored[mip] = (plain, false);
			if ( plain.Length <= LeastSaving ) return;

			var packed = new byte[ZstandardEncoder.GetMaxCompressedLength( compressible.Length )];
			if ( !ZstandardEncoder.TryCompress( compressible, packed, out var size, IsBlocks ? 16 : 17, 0 ) ) return;
			if ( size * 100L < (long)plain.Length * MostOfSizePercent && size < plain.Length - LeastSaving ) stored[mip] = (packed[..size], true);
		} );
		return [.. stored];
	}
}
