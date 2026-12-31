using System;
using System.Buffers.Binary;
using System.IO;

namespace Editor;

public partial class Pixmap
{
	/// <summary>
	/// Load an image from a file on disk, specifically from "core/tools/images". An empty image if it can't be loaded.
	/// </summary>
	public static Pixmap FromFile( string filename )
	{
		var path = ToolImages.Find( filename );
		if ( path is null ) return new Pixmap( 0, 0 );

		try
		{
#pragma warning disable CA2000 // The pixmap keeps it
			var bitmap = path.EndsWith( ".svg", StringComparison.OrdinalIgnoreCase )
				? Bitmap.CreateFromSvgString( File.ReadAllText( path ), null, null )
				: Bitmap.CreateFromBytes( File.ReadAllBytes( path ) );

			if ( bitmap is null ) return new Pixmap( 0, 0 );
			if ( !bitmap.IsFloatingPoint ) return new Pixmap( bitmap );

			using ( bitmap ) return new Pixmap( ToBytes( bitmap ) );
#pragma warning restore CA2000
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Couldn't load image {path}" );
			return new Pixmap( 0, 0 );
		}
	}

	/// <summary>
	/// Create a pixmap from a bitmap
	/// </summary>
	public static Pixmap FromBitmap( Bitmap bitmap )
	{
		Pixmap p = new Pixmap( bitmap.Width, bitmap.Height );
		p.UpdateFromPixels( bitmap );
		return p;
	}

	/// <summary>
	/// Create a pixmap from a texture.
	/// </summary>
	public static Pixmap FromTexture( Texture texture, bool withAlpha = true )
	{
		if ( texture is null || !texture.IsValid )
			return null;

		var (width, height) = texture.ReadSize( 0 );
		if ( width <= 0 || height <= 0 )
			return null;

		var bitmap = new Bitmap( width, height );
		try
		{
			texture.GetPixels( (0, 0, width, height), 0, 0, GetPixels( bitmap ), ImageFormat.RGBA8888 );
		}
		catch ( Exception )
		{
			bitmap.Dispose();
			return null;
		}

		if ( !withAlpha )
		{
			foreach ( ref var pixel in GetPixels( bitmap ) ) pixel.a = 255;
		}
		else if ( texture.Flags.HasFlag( TextureFlags.PremultipliedAlpha ) )
		{
			foreach ( ref var pixel in GetPixels( bitmap ) ) pixel = Unpremultiply( pixel );
		}

		return new Pixmap( bitmap );
	}

	static Color32 Unpremultiply( Color32 color )
	{
		if ( color.a is 0 or 255 ) return color.a == 0 ? default : color;

		int half = color.a / 2;
		return new Color32(
			(byte)Math.Min( (color.r * 255 + half) / color.a, 255 ),
			(byte)Math.Min( (color.g * 255 + half) / color.a, 255 ),
			(byte)Math.Min( (color.b * 255 + half) / color.a, 255 ),
			color.a );
	}

	static Bitmap ToBytes( Bitmap source )
	{
		var bitmap = new Bitmap( source.Width, source.Height );
		source.GetPixels32().CopyTo( GetPixels( bitmap ) );
		return bitmap;
	}

	static Bitmap Scale( Bitmap source, int width, int height )
	{
		return source.Width == width && source.Height == height ? source.Clone() : source.Resize( width, height );
	}

	/// <summary>
	/// Writes raw pixels to the pixel map. The pixel map takes the size of the image.
	/// </summary>
	/// <param name="data">The raw image data in given <paramref name="format"/>.</param>
	/// <param name="width">Width of the image in the raw data.</param>
	/// <param name="height">Height of the image in the raw data.</param>
	/// <param name="format">The format the <paramref name="data"/> is in.</param>
	/// <returns>Whether the process was successful or not.</returns>
	/// <exception cref="System.ArgumentException">Thrown when <paramref name="data"/> is too small for the given size.</exception>
	/// <exception cref="System.Exception">Thrown when given an unsupported <paramref name="format"/>.</exception>
	public bool UpdateFromPixels( ReadOnlySpan<byte> data, int width, int height, ImageFormat format = ImageFormat.BGRA8888 )
	{
		int pixelSize = format switch
		{
			ImageFormat.BGRA8888 or ImageFormat.RGBA8888 => 4,
			ImageFormat.BGR888 or ImageFormat.RGB888 => 3,
			_ => throw new System.Exception( $"Unhandled format {format}" )
		};

		if ( width <= 0 || height <= 0 ) return false;

		// Counted in pixels, as the size in bytes of two huge dimensions doesn't fit a long
		if ( (long)width * height > data.Length / pixelSize )
			throw new ArgumentException( $"{data.Length} bytes is too small for a {width}x{height} {format} image.", nameof( data ) );

		lock ( _lock )
		{
			if ( _bitmap is null || _bitmap.Width != width || _bitmap.Height != height )
			{
				_bitmap?.Dispose();
				_bitmap = new Bitmap( width, height );
			}

			var pixels = GetPixels( _bitmap );
			data = data[..(pixels.Length * pixelSize)];

			switch ( format )
			{
				case ImageFormat.RGBA8888:
					data.CopyTo( _bitmap.GetBuffer() );
					break;

				case ImageFormat.BGRA8888:
					var source = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( data );
					var target = System.Runtime.InteropServices.MemoryMarshal.Cast<Color32, uint>( pixels );
					for ( int i = 0; i < target.Length; i++ )
					{
						// Swap red and blue
						var pixel = source[i];
						target[i] = (pixel & 0xFF00FF00) | ((pixel >> 16) & 0xFF) | ((pixel & 0xFF) << 16);
					}
					break;

				case ImageFormat.RGB888:
					for ( int i = 0; i < pixels.Length; i++ ) pixels[i] = new Color32( data[i * 3], data[i * 3 + 1], data[i * 3 + 2], 255 );
					break;

				case ImageFormat.BGR888:
					for ( int i = 0; i < pixels.Length; i++ ) pixels[i] = new Color32( data[i * 3 + 2], data[i * 3 + 1], data[i * 3], 255 );
					break;
			}

			SetBitmap( _bitmap );
		}

		return true;
	}

	/// <summary>
	/// Copy from a bitmap
	/// </summary>
	public bool UpdateFromPixels( Bitmap bitmap )
	{
		if ( bitmap.IsFloatingPoint )
			return false;

		lock ( bitmap.Sync )
		{
			return UpdateFromPixels( bitmap.GetBuffer(), bitmap.Width, bitmap.Height, ImageFormat.RGBA8888 );
		}
	}

	/// <summary>
	/// Writes raw pixels to the pixel map. The pixel map takes the size of the image.
	/// </summary>
	/// <param name="data">The raw image data in given <paramref name="format"/>.</param>
	/// <param name="size">Size of the image in the raw data.</param>
	/// <param name="format">The format the <paramref name="data"/> is in.</param>
	/// <returns>Whether the process was successful or not.</returns>
	/// <exception cref="System.ArgumentException">Thrown when <paramref name="data"/> is too small for the given size.</exception>
	/// <exception cref="System.Exception">Thrown when given an unsupported <paramref name="format"/>.</exception>
	public bool UpdateFromPixels( ReadOnlySpan<byte> data, Vector2 size, ImageFormat format = ImageFormat.BGRA8888 ) => UpdateFromPixels( data, (int)size.x, (int)size.y, format );

	/// <summary>
	/// Returns the raw bytes of a PNG file that contains this pixel maps image.
	/// </summary>
	public byte[] GetPng() => Encode( bitmap => bitmap.ToPng() );

	/// <summary>
	/// Returns the raw bytes of a JPEG file that contains this pixel maps image.
	/// </summary>
	/// <param name="quality">JPEG quality, 0 to 100.</param>
	public byte[] GetJpeg( int quality ) => Encode( bitmap => bitmap.ToJpg( Math.Clamp( quality, 0, 100 ) ) );

	/// <summary>
	/// Returns the raw bytes of a BMP file that contains this pixel maps image. The format has no quality to set.
	/// </summary>
	public byte[] GetBmp( int quality ) => Encode( EncodeBmp );

	/// <summary>
	/// Save the pixel map as a PNG file at given location.
	/// </summary>
	/// <param name="filename">A full, valid absolute target path. Will not create directories on its own.</param>
	/// <returns>Whether the file was created or not.</returns>
	public bool SavePng( string filename ) => Save( filename, GetPng() );

	/// <summary>
	/// Save the pixel map as a JPEG file at given location.
	/// </summary>
	/// <param name="filename">A full, valid absolute target path. Will not create directories on its own.</param>
	/// <param name="quality">JPEG quality, 0 to 100.</param>
	/// <returns>Whether the file was created or not.</returns>
	public bool SaveJpg( string filename, int quality = 70 ) => Save( filename, GetJpeg( quality ) );

	static bool Save( string filename, byte[] data )
	{
		if ( data.Length == 0 ) return false;

		try
		{
			File.WriteAllBytes( filename, data );
			return true;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException )
		{
			return false;
		}
	}

	byte[] Encode( Func<Bitmap, byte[]> encode )
	{
		PreparePixels();
		lock ( _lock )
		{
			return IsEmpty ? [] : encode( GetBitmap() );
		}
	}

	/// <summary>
	/// Uncompressed rows from the bottom up, with an alpha channel only if it's used. Skia reads these but doesn't write them.
	/// </summary>
	static byte[] EncodeBmp( Bitmap bitmap )
	{
		const int headerSize = 14 + 40;
		int pixelSize = bitmap.IsOpaque() ? 3 : 4;
		int stride = (bitmap.Width * pixelSize + 3) & ~3;
		var file = new byte[headerSize + stride * bitmap.Height];

		var header = file.AsSpan();
		header[0] = (byte)'B';
		header[1] = (byte)'M';
		BinaryPrimitives.WriteInt32LittleEndian( header[2..], file.Length );
		BinaryPrimitives.WriteInt32LittleEndian( header[10..], headerSize );
		BinaryPrimitives.WriteInt32LittleEndian( header[14..], 40 );
		BinaryPrimitives.WriteInt32LittleEndian( header[18..], bitmap.Width );
		BinaryPrimitives.WriteInt32LittleEndian( header[22..], bitmap.Height );
		BinaryPrimitives.WriteInt16LittleEndian( header[26..], 1 );
		BinaryPrimitives.WriteInt16LittleEndian( header[28..], (short)(pixelSize * 8) );
		BinaryPrimitives.WriteInt32LittleEndian( header[34..], stride * bitmap.Height );

		var pixels = GetPixels( bitmap );
		for ( int y = 0; y < bitmap.Height; y++ )
		{
			var row = file.AsSpan( headerSize + (bitmap.Height - 1 - y) * stride, stride );
			for ( int x = 0; x < bitmap.Width; x++ )
			{
				var pixel = pixels[y * bitmap.Width + x];
				row[x * pixelSize] = pixel.b;
				row[x * pixelSize + 1] = pixel.g;
				row[x * pixelSize + 2] = pixel.r;
				if ( pixelSize == 4 ) row[x * pixelSize + 3] = pixel.a;
			}
		}

		return file;
	}
}
