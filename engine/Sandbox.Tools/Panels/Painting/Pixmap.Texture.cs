using Sandbox.Engine;
using Sandbox.Rendering;
using Sandbox.UI;
using System;

namespace Editor;

public partial class Pixmap
{
	Texture _texture;

	// What was swapped out by the last repaint, to paint into next time
	Texture _spare;

	// Frames the textures were last drawn in. Commands recorded in a frame read a texture when the frame is drawn, so
	// changing it before then would change what's already been recorded.
	ulong _textureFrame = ulong.MaxValue;
	ulong _spareFrame = ulong.MaxValue;

	/// <summary>
	/// The texture to draw this with now, or null if there's nothing to draw. Its alpha is premultiplied if its flags say so.
	/// </summary>
	internal Texture GetTexture()
	{
		ThreadSafe.AssertIsMainThread();
		if ( IsEmpty || !UIHost.GraphicsAvailable() ) return null;

		lock ( _lock )
		{
			if ( !_textureCurrent || !_texture.IsValid() ) Upload();
			_textureFrame = UIHost.FrameCount();
			return _texture;
		}
	}

	void Upload()
	{
		var bitmap = GetBitmap();
		bool reuse = CanChange( _texture, _textureFrame ) && !_texture.IsRenderTarget;
		if ( reuse )
		{
			_texture.Update( bitmap );
		}
		else
		{
			Retire( ref _texture );
			_texture = bitmap.ToTexture( mips: false );
			UpdateMemoryPressure();
		}
		_textureCurrent = true;
	}

	/// <summary>
	/// Start painting over the pixels. Ending the painter puts the result in the texture.
	/// </summary>
	internal Painter BeginPaint()
	{
		ThreadSafe.AssertIsMainThread();
		if ( IsEmpty ) throw new InvalidOperationException( "Can't paint into an empty pixmap." );

		lock ( _lock )
		{
			Painter painter;
			if ( _textureCurrent && CanChange( _texture, _textureFrame ) && _texture.IsRenderTarget )
			{
				painter = Painter.Begin( _texture );
			}
			else if ( _solid is Color color )
			{
				var target = TakeTarget();
				painter = Painter.Begin( target );
				painter.Clear( color );
				Swap( target );
			}
			else
			{
				if ( !_textureCurrent || !_texture.IsValid() ) Upload();
				var target = TakeTarget();
				painter = Painter.Begin( target );
				painter.Clear( Color.Transparent );
				painter.ActiveContext.State.HardEdges = true;
				painter.Texture( _texture, new Rect( 0, Size ), Color.White, FilterMode.Point );
				Swap( target );
			}

			OnPainted();
			return painter;
		}
	}

	/// <summary>
	/// Move pixels already on the GPU, by painting them again with one area shifted.
	/// </summary>
	void ScrollTexture( int x, int y, Rect to )
	{
		lock ( _lock )
		{
			var target = TakeTarget();
			using ( var painter = Painter.Begin( target ) )
			{
				painter.Clear( Color.Transparent );
				painter.ActiveContext.State.HardEdges = true;
				DrawShifted( painter, new Rect( 0, 0, _width, to.Top ), 0, 0 );
				DrawShifted( painter, new Rect( 0, to.Bottom, _width, _height - to.Bottom ), 0, 0 );
				DrawShifted( painter, new Rect( 0, to.Top, to.Left, to.Height ), 0, 0 );
				DrawShifted( painter, new Rect( to.Right, to.Top, _width - to.Right, to.Height ), 0, 0 );
				DrawShifted( painter, to, x, y );
			}
			Swap( target );
			OnPainted();
		}
	}

	/// <summary>
	/// Draw the part of the texture that covers an area once the whole of it has been moved.
	/// </summary>
	void DrawShifted( Painter painter, Rect area, float x, float y )
	{
		if ( area.Width <= 0 || area.Height <= 0 ) return;

		painter.Fill = Fill.Image( _texture, Color.White, _width, _height, x - area.Left, y - area.Top, filter: FilterMode.Point );
		painter.Rect( area );
	}

	void OnPainted()
	{
		_solid = null;
		_bitmapCurrent = false;
		_textureCurrent = true;
	}

	/// <summary>
	/// Copy what was painted into memory, waiting for the GPU to finish with it.
	/// </summary>
	void ReadTexture()
	{
		lock ( _lock )
		{
			if ( _bitmapCurrent || _solid.HasValue || IsEmpty ) return;

			var bitmap = _texture.GetBitmap();
			_bitmap?.Dispose();
			_bitmap = bitmap;
			_bitmapCurrent = true;
			UpdateMemoryPressure();
		}
	}

	bool CanChange( Texture texture, ulong lastDrawn )
	{
		return texture.IsValid() && texture.Width == _width && texture.Height == _height && lastDrawn != UIHost.FrameCount();
	}

	Texture TakeTarget()
	{
		if ( CanChange( _spare, _spareFrame ) )
		{
			var spare = _spare;
			_spare = null;
			return spare;
		}

		return Texture.CreateRenderTarget().WithSize( _width, _height ).Create();
	}

	/// <summary>
	/// Use a freshly painted texture, keeping the old one to paint into later.
	/// </summary>
	void Swap( Texture target )
	{
		if ( _texture.IsValid() && _texture.IsRenderTarget )
		{
			Retire( ref _spare );
			_spare = _texture;
			_spareFrame = _textureFrame;
			_texture = null;
		}

		Retire( ref _texture );
		_texture = target;
		_textureFrame = ulong.MaxValue;
		UpdateMemoryPressure();
	}

	void ReleaseTextures()
	{
		Retire( ref _texture );
		Retire( ref _spare );
	}

	/// <summary>
	/// Free a texture once the frame has been drawn, as commands already recorded might use it.
	/// </summary>
	static void Retire( ref Texture texture )
	{
		if ( texture is not null ) EngineLoop.DisposeAtFrameEnd( texture );
		texture = null;
	}

	string _cursorName;

	/// <summary>
	/// A cursor name that shows this image, with its center on the mouse. Null if a cursor can't be made.
	/// The cursor keeps the image it was first made with.
	/// </summary>
	internal string GetCursorName()
	{
		ThreadSafe.AssertIsMainThread();
		if ( IsEmpty ) return null;
		if ( _cursorName is not null && SdlCursors.HasUserCursor( _cursorName ) ) return _cursorName;

		PreparePixels();
		lock ( _lock )
		{
			var name = _cursorName ?? $"pixmap-{Guid.NewGuid()}";
			if ( !SdlCursors.CreateCursor( name, GetBitmap().GetBuffer(), _width, _height, _width / 2, _height / 2 ) ) return null;
			return _cursorName = name;
		}
	}
}
