using Sandbox.Engine;
using System;
using System.Threading;

namespace Editor;

/// <summary>
/// A pixel map, or just a simple image.
/// </summary>
/// <remarks>
/// The pixels are kept in memory, on the GPU or both, whichever was last changed, and copied across when they're needed on the
/// other side. Loading, changing and saving pixels works on any thread. Drawing, and painting into one, needs the main thread.
/// </remarks>
public partial class Pixmap
{
	readonly Lock _lock = new();

	// At least one of these holds the pixels. A solid colour is only put anywhere once something asks for it.
	Color? _solid;
	Bitmap _bitmap;
	bool _bitmapCurrent;
	bool _textureCurrent;

	int _width;
	int _height;

	/// <summary>
	/// Create a new empty pixel map. It can then be drawn to via the <see cref="Paint"/> class, like so:
	/// <code>
	/// var myPixMap = new Pixmap( 16, 16 );
	///
	/// using ( Paint.ToPixmap( myPixMap ) )
	/// {
	///  Paint.Antialiasing = true;
	///  Paint.ClearPen();
	///  Paint.SetBrush( Color.Red );
	///  Paint.DrawRect( new Rect( 0, myPixMap.Size ), 2 );
	/// }
	/// </code>
	/// </summary>
	public Pixmap( int width, int height )
	{
		if ( width <= 0 || height <= 0 ) return;

		_width = width;
		_height = height;
		_solid = Color.Transparent;
	}

	/// <inheritdoc cref="Pixmap.Pixmap(int, int)"/>
	public Pixmap( Vector2 size ) : this( (int)size.x, (int)size.y )
	{
	}

	/// <summary>
	/// Takes ownership of an 8 bit bitmap.
	/// </summary>
	internal Pixmap( Bitmap bitmap )
	{
		SetBitmap( bitmap );
	}

	~Pixmap()
	{
		Release();
	}

	/// <summary>
	/// Let go of the pixels without waiting for a garbage collection, leaving an empty pixmap. The texture goes once the
	/// frame using it has been drawn.
	/// </summary>
	internal void Dispose()
	{
		lock ( _lock )
		{
			_width = 0;
			_height = 0;
			_solid = null;
			_bitmapCurrent = false;
			_textureCurrent = false;
			Release();
		}
	}

	void Release()
	{
		ReleaseTextures();
		_bitmap?.Dispose();
		_bitmap = null;
		UpdateMemoryPressure();
	}

	/// <summary>
	/// Width of the pixel map.
	/// </summary>
	public int Width => _width;

	/// <summary>
	/// Height of the pixel map.
	/// </summary>
	public int Height => _height;

	bool IsEmpty => _width == 0;

	/// <summary>
	/// Whether any of the pixels are see-through.
	/// </summary>
	public bool HasAlpha
	{
		get
		{
			if ( IsEmpty ) return false;
			if ( _solid is Color color ) return color.a < 1;

			PreparePixels();
			lock ( _lock )
			{
				return !GetBitmap().IsOpaque();
			}
		}
	}

	/// <summary>
	/// THe size of this pixel map.
	/// </summary>
	public Vector2 Size => new( Width, Height );

	/// <summary>
	/// Fill the pixel map with given color.
	/// </summary>
	public void Clear( Color color )
	{
		if ( IsEmpty ) return;

		lock ( _lock )
		{
			_solid = color;
			_bitmapCurrent = false;
			_textureCurrent = false;
		}
	}

	/// <summary>
	/// Duplicate a sub-rectangle of the image at re-draw it at given coordinates.
	/// </summary>
	/// <param name="x">Position to re-draw the duplicated image at on the X axis, from the left edge.</param>
	/// <param name="y">Position to re-draw the duplicated image at on the Y axis, from the top edge.</param>
	/// <param name="r">The area on the image to duplicate.</param>
	public void Scroll( int x, int y, Rect r )
	{
		if ( IsEmpty || (x == 0 && y == 0) || _solid.HasValue ) return;

		// Nothing outside the area moves or is drawn over
		var area = RectInt.FromPoints(
			new Vector2Int( Math.Clamp( (int)r.Left, 0, _width ), Math.Clamp( (int)r.Top, 0, _height ) ),
			new Vector2Int( Math.Clamp( (int)r.Left + (int)r.Width, 0, _width ), Math.Clamp( (int)r.Top + (int)r.Height, 0, _height ) ) );

		int left = Math.Max( area.Left, area.Left + x );
		int top = Math.Max( area.Top, area.Top + y );
		int width = area.Width - Math.Abs( x );
		int height = area.Height - Math.Abs( y );
		if ( width <= 0 || height <= 0 ) return;

		// What was painted stays on the GPU
		if ( !_bitmapCurrent && ThreadSafe.IsMainThread )
		{
			ScrollTexture( x, y, new Rect( left, top, width, height ) );
			return;
		}

		PreparePixels();
		lock ( _lock )
		{
			var pixels = GetPixels( GetBitmap() );
			for ( int i = 0; i < height; i++ )
			{
				// Go the way that reads each row before it's written over
				var row = y > 0 ? top + height - 1 - i : top + i;
				var source = pixels.Slice( (row - y) * _width + left - x, width );
				source.CopyTo( pixels.Slice( row * _width + left, width ) );
			}
			_textureCurrent = false;
		}
	}

	/// <summary>
	/// Duplicate the entire image and re-draw it at given coordinates.
	/// </summary>
	/// <param name="x">Position to re-draw the duplicated image at on the X axis, from the left edge.</param>
	/// <param name="y">Position to re-draw the duplicated image at on the Y axis, from the top edge.</param>
	public void Scroll( int x, int y )
	{
		Scroll( x, y, new Rect( 0, 0, Width, Height ) );
	}

	/// <summary>
	/// Returns a new pixel map that contains resized version of this image with given dimensions.
	/// Will try to preserve aspect ratio.
	/// </summary>
	public Pixmap Resize( Vector2 size )
	{
		int width = (int)size.x;
		int height = (int)size.y;
		if ( IsEmpty || width <= 0 || height <= 0 ) return new Pixmap( 0, 0 );

		// Cover the size asked for, going over it on one axis to keep the shape
		var scaledWidth = (int)((long)height * _width / _height);
		if ( scaledWidth >= width ) width = scaledWidth;
		else height = (int)((long)width * _height / _width);

		if ( _solid is Color color )
		{
			var filled = new Pixmap( width, height );
			filled.Clear( color );
			return filled;
		}

		PreparePixels();
		lock ( _lock )
		{
			return new Pixmap( Scale( GetBitmap(), width, height ) );
		}
	}

	/// <inheritdoc cref="Resize(Vector2)"/>
	public Pixmap Resize( int x, int y ) => Resize( new( x, y ) );

	/// <summary>
	/// The colour of one pixel.
	/// </summary>
	public Color GetPixel( int x, int y )
	{
		PreparePixels();
		lock ( _lock )
		{
			return IsEmpty ? default : GetPixels( GetBitmap() )[x + (y * Width)];
		}
	}

	/// <summary>
	/// Read back what was painted, if that's the only copy. Call before taking the lock: off the main thread this waits
	/// for the main thread, which might want the lock itself.
	/// </summary>
	void PreparePixels()
	{
		if ( IsEmpty || _bitmapCurrent || _solid.HasValue ) return;

		if ( ThreadSafe.IsMainThread )
		{
			ReadTexture();
			return;
		}

		if ( !MainThread.Run( 10000, () => { ReadTexture(); return true; } ) )
			throw new TimeoutException( "The main thread was too busy to read a pixmap's pixels." );
	}

	/// <summary>
	/// The pixels in memory. Hold the lock, having called <see cref="PreparePixels"/>.
	/// </summary>
	Bitmap GetBitmap()
	{
		if ( _bitmapCurrent ) return _bitmap;
		if ( _solid is not Color color ) throw new InvalidOperationException( "The pixmap was painted while its pixels were being read." );

		EnsureBitmap();
		_bitmap.Clear( color );
		_bitmapCurrent = true;
		_solid = null;
		return _bitmap;
	}

	void EnsureBitmap()
	{
		if ( _bitmap is not null && _bitmap.Width == _width && _bitmap.Height == _height ) return;

		_bitmap?.Dispose();
		_bitmap = new Bitmap( _width, _height );
		UpdateMemoryPressure();
	}

	/// <summary>
	/// Replace the pixels, and the size with them.
	/// </summary>
	void SetBitmap( Bitmap bitmap )
	{
		lock ( _lock )
		{
			if ( _bitmap != bitmap ) _bitmap?.Dispose();
			_bitmap = bitmap;
			_width = bitmap.Width;
			_height = bitmap.Height;
			_solid = null;
			_bitmapCurrent = true;
			_textureCurrent = false;
			UpdateMemoryPressure();
		}
	}

	static Span<Color32> GetPixels( Bitmap bitmap ) => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Color32>( bitmap.GetBuffer() );

	long _pressure;

	/// <summary>
	/// Tell the garbage collector how much this holds that it can't see, so unused pixmaps go in time.
	/// </summary>
	void UpdateMemoryPressure()
	{
		long bytes = _bitmap?.ByteCount ?? 0;
		if ( _texture is not null ) bytes += (long)_texture.Width * _texture.Height * 4;
		if ( _spare is not null ) bytes += (long)_spare.Width * _spare.Height * 4;

		if ( bytes == _pressure ) return;
		if ( bytes > _pressure ) GC.AddMemoryPressure( bytes - _pressure );
		else GC.RemoveMemoryPressure( _pressure - bytes );
		_pressure = bytes;
	}
}
