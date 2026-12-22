using NativeEngine;
using System.Buffers;
using System.Runtime.InteropServices;

namespace Sandbox;

public partial class Texture
{
	// The renderer can observe a CPU update a frame later, after it invalidated a deferred copy.
	internal int LastPartialUpdate;

	/// <summary>
	/// Clear this texture with a solid color
	/// </summary>
	public void Clear( Color color )
	{
		DirtyVersion++; // Layer caches hash this

		// Other devices clear their copies too, or make them from this colour when they next use it
		TextureServices.DetachStream( this, Mips );
		TextureServices.ClearEverywhere( this, color );
		InitialPixels = null;
		InitialColor = color;
	}

	/// <summary>
	/// Update this texture with given raw data.
	/// </summary>
	/// <param name="data">The raw data pixels, appropriate for this textures format.</param>
	/// <param name="x">If updating a subsegment of the texture, this will be start coordinates on the target texture. (Top Left)</param>
	/// <param name="y">If updating a subsegment of the texture, this will be start coordinates on the target texture. (Top Left)</param>
	/// <param name="width">Width of the supplied region. Zero extends to the right edge.</param>
	/// <param name="height">Height of the supplied region. Zero extends to the bottom edge.</param>
	public void Update( ReadOnlySpan<byte> data, int x = 0, int y = 0, int width = 0, int height = 0 )
	{
		UpdateInternal( data, x, y, 0, width, height, 1 );
	}

	/// <summary>
	/// Update this texture with given raw data.
	/// </summary>
	/// <param name="data">The raw data pixels, appropriate for this textures format.</param>
	/// <param name="x">If updating a subsegment of the texture, this will be start coordinates on the target texture. (Top Left)</param>
	/// <param name="y">If updating a subsegment of the texture, this will be start coordinates on the target texture. (Top Left)</param>
	/// <param name="width">Width of the supplied region. Zero extends to the right edge.</param>
	/// <param name="height">Height of the supplied region. Zero extends to the bottom edge.</param>
	public void Update<T>( ReadOnlySpan<T> data, int x = 0, int y = 0, int width = 0, int height = 0 ) where T : struct
	{
		UpdateInternal( MemoryMarshal.Cast<T, byte>( data ), x, y, 0, width, height, 1 );
	}

	/// <summary>
	/// Update this texture with given raw data.
	/// </summary>
	/// <param name="data">The raw data pixels, appropriate for this textures format.</param>
	/// <param name="x">If updating a subsegment of the texture, this will be start coordinates on the target texture. (Top Left)</param>
	/// <param name="y">If updating a subsegment of the texture, this will be start coordinates on the target texture. (Top Left)</param>
	/// <param name="width">Width of the supplied region. Zero extends to the right edge.</param>
	/// <param name="height">Height of the supplied region. Zero extends to the bottom edge.</param>
	public void Update( ReadOnlySpan<Color32> data, int x = 0, int y = 0, int width = 0, int height = 0 )
	{
		UpdateInternal( MemoryMarshal.Cast<Color32, byte>( data ), x, y, 0, width, height, 1 );
	}

	/// <summary>
	/// Update this texture from the bitmap
	/// </summary>
	public unsafe void Update( Bitmap source )
	{
		lock ( source.Sync )
		{
			UpdateInternal( source.GetBuffer(), 0, 0, 0, source.Width, source.Height, 1 );
		}
	}

	/// <summary>
	/// Update this 3D texture with given raw data.
	/// </summary>
	/// <param name="data">The raw data pixels, appropriate for this textures format.</param>
	/// <param name="x">If updating a subsegment of the texture, this will be start coordinates on the target texture. (Top Left)</param>
	/// <param name="y">If updating a subsegment of the texture, this will be start coordinates on the target texture. (Top Left)</param>
	/// <param name="z">If updating a subsegment of the texture, this will be start coordinates on the target texture.</param>
	/// <param name="width">Width of the supplied region. Zero extends to the right edge.</param>
	/// <param name="height">Height of the supplied region. Zero extends to the bottom edge.</param>
	/// <param name="depth">Depth of the image contained in <paramref name="data"/>.</param>
	public void Update3D( ReadOnlySpan<byte> data, int x = 0, int y = 0, int z = 0, int width = 0, int height = 0, int depth = 0 )
	{
		UpdateInternal( data, x, y, z, width, height, depth );
	}

	private unsafe void UpdateInternal( ReadOnlySpan<byte> data, int x, int y, int z, int width, int height, int depth )
	{
		if ( destroyed ) throw new ObjectDisposedException( "Texture" );

		if ( x < 0 || y < 0 || z < 0 || width < 0 || height < 0 || depth < 0 )
			throw new ArgumentException( "Update region can't be negative" );

		if ( width == 0 ) width = Width - x;
		if ( height == 0 ) height = Height - y;
		if ( width <= 0 || height <= 0 || (long)x + width > Width || (long)y + height > Height || (long)z + depth > Math.Max( Depth, 1 ) )
			throw new ArgumentException( "Update region is outside the texture" );

		// A block-compressed texture takes whole 4x4 blocks: from a block's corner, to a block's edge or the texture's. Refused
		// before anything changes, so the texture keeps its pixels and its devices their copies
		bool compressed = ImageFormat is ImageFormat.DXT1 or ImageFormat.DXT1_ONEBITALPHA or ImageFormat.DXT3 or ImageFormat.DXT5 or ImageFormat.DXT5_NM
			or ImageFormat.ATI1N or ImageFormat.ATI2N or ImageFormat.BC6H or ImageFormat.BC7;
		if ( compressed )
		{
			if ( x % 4 != 0 || y % 4 != 0 || (width % 4 != 0 && x + width != Width) || (height % 4 != 0 && y + height != Height) )
				throw new ArgumentException( $"A {ImageFormat} texture is updated in whole 4x4 blocks: {x},{y} {width}x{height} isn't" );
		}

		var memRequired = TextureDataSize.GetBytes( width, height, depth, ImageFormat, false );
		if ( data.Length < memRequired )
		{
			throw new ArgumentException( $"Texture update needs {memRequired} bytes, got {data.Length}.", nameof( data ) );
		}

		// The devices take the same bytes into their copies, or drop them
		// Upload regenerates uncompressed mips. Compressed levels beyond the base must survive the write.
		bool whole = width == Width && height == Height;
		int preserveFrom = whole ? (compressed ? 1 : Mips) : 0;
		TextureServices.DetachStream( this, preserveFrom );
		DirtyVersion++; // A failed source read must leave the old contents and caches intact.
		if ( !whole ) LastPartialUpdate = DirtyVersion;
		TextureServices.UpdateEverywhere( this, data, x, y, z, width, height, depth );
		InitialPixels = null;
		InitialColor = null;
	}

	/// <summary>
	/// Write a coloured rectangle to the texture
	/// </summary>
	public void Update( Color32 color, Rect rect )
	{
		rect.Left = rect.Left.Clamp( 0, Width ).FloorToInt();
		rect.Top = rect.Top.Clamp( 0, Height ).FloorToInt();
		rect.Right = rect.Right.Clamp( 0, Width ).FloorToInt();
		rect.Bottom = rect.Bottom.Clamp( 0, Height ).FloorToInt();

		if ( rect.Width < 1.0f || rect.Height < 1.0f )
			return;

		int pixels = (int)(rect.Width * rect.Height);
		var bytes = ArrayPool<Color32>.Shared.Rent( pixels );

		// I know there's a faster way than this
		for ( int i = 0; i < pixels; i++ )
		{
			bytes[i] = color;
		}

		Update( bytes.AsSpan().Slice( 0, pixels ), (int)rect.Left, (int)rect.Top, (int)rect.Width, (int)rect.Height );

		ArrayPool<Color32>.Shared.Return( bytes );
	}

	/// <summary>
	/// Write a coloured pixel to the texture
	/// </summary>
	public void Update( Color32 color, float x, float y )
	{
		x = x.FloorToInt();
		y = y.FloorToInt();

		if ( x < 0 ) return;
		if ( y < 0 ) return;
		if ( x > Width - 1 ) return;
		if ( y > Height - 1 ) return;

		var bytes = ArrayPool<Color32>.Shared.Rent( 1 );
		bytes[0] = color;

		Update( bytes.AsSpan().Slice( 0, 1 ), (int)x, (int)y, (int)1, (int)1 );

		ArrayPool<Color32>.Shared.Return( bytes );
	}

}
