using Native;
using System;

namespace Editor;

public class ColorSampler
{
	public Action<Color> OnPicked;
	public Action OnCancelled;

	const string PositionPickerObsolete = "Picking positions moved to ScenePositionPicker.Start";

	[Obsolete( PositionPickerObsolete )] public Action<Vector2> OnPositionPreview;
	[Obsolete( PositionPickerObsolete )] public Func<Vector2, bool> OnPositionPicked;
	[Obsolete( PositionPickerObsolete )] public Action<Vector2, Rect> OnPositionPaint;

	/// <summary>
	/// No longer supported: cancels straight away.
	/// </summary>
	[Obsolete( PositionPickerObsolete )]
	public void ShowPositionPicker( Func<Rect> screenRect ) => OnCancelled?.Invoke();

	readonly List<ColorSamplerOverlay> _overlays = new();

	public void Show()
	{
		if ( _overlays.Count > 0 ) return;

		for ( int i = 0; i < QApp.ScreenCount(); i++ )
		{
			_overlays.Add( new ColorSamplerOverlay( i ) { OnFinished = Finish } );
		}
	}

	public void Hide()
	{
		// Destroying a focused window can synchronously blur another overlay.
		foreach ( var overlay in _overlays )
			overlay.OnFinished = null;

		foreach ( var overlay in _overlays )
			overlay.Destroy();

		_overlays.Clear();
	}

	void Finish( Color? color )
	{
		Hide();

		if ( color is { } picked )
			OnPicked?.Invoke( picked );
		else
			OnCancelled?.Invoke();
	}
}

internal class ColorSamplerOverlay : Widget
{
	public Action<Color?> OnFinished;

	readonly Pixmap _pixmap;

	public ColorSamplerOverlay( int screenNumber ) : base()
	{
		Cursor = CursorShape.Blank;

		IsFramelessWindow = true;
		DeleteOnClose = true;

		QScreen screen = QApp.GetScreen( screenNumber );

		_pixmap = new Pixmap( screen.getCapture() );

		Show();
		Raise();

		Rect rect = screen.geometry().Rect;
		Position = rect.Position;
		Size = rect.Size;

		MouseTracking = true;
	}

	public Color CurrentColor()
	{
		// The capture is in native pixels, so sample it at the native cursor position like the zoomed grid does
		Vector3 curPos = _widget.mapFromGlobal( Native.QApp.NativeCursorPosition() );
		if ( curPos.x < 0 || curPos.y < 0 || curPos.x >= _pixmap.Width || curPos.y >= _pixmap.Height )
		{
			return Color.Black;
		}

		return _pixmap.GetPixel( (int)curPos.x, (int)curPos.y );
	}

	protected override void OnMouseClick( MouseEvent e )
	{
		base.OnMouseClick( e );

		OnFinished?.Invoke( CurrentColor() );
		e.Accepted = true;
	}

	protected override void OnMouseRightClick( MouseEvent e )
	{
		base.OnMouseRightClick( e );

		OnFinished?.Invoke( null );
		e.Accepted = true;
	}

	protected override void OnMouseMove( MouseEvent e )
	{
		base.OnMouseMove( e );
		Update();
	}

	protected override void OnPaint()
	{
		base.OnPaint();

		Paint.Draw( ScreenRect.WithoutPosition, _pixmap );

		Vector3 curPos = _widget.mapFromGlobal( Native.QApp.CursorPosition() );
		Vector3 nativePos = _widget.mapFromGlobal( Native.QApp.NativeCursorPosition() );
		if ( curPos.x < 0 || curPos.y < 0 || curPos.x >= _pixmap.Width || curPos.y >= _pixmap.Height )
		{
			return;
		}

		const int SAMPLE_RADIUS = 6;
		const int PREVIEW_PIXEL_SIZE = 7;

		Paint.Pen = new Color( 128, 128, 128 );
		Paint.Antialiasing = true;
		Paint.TextAntialiasing = true;

		Vector3 drawPos = curPos - (new Vector3( PREVIEW_PIXEL_SIZE, PREVIEW_PIXEL_SIZE ) / 2);
		int previewSize = PREVIEW_PIXEL_SIZE * (SAMPLE_RADIUS * 2);

		Color current = CurrentColor();
		Paint.SetBrush( current );
		Rect previreRect = new Rect( drawPos.x - (previewSize / 2), drawPos.y + (previewSize / 2) + 16, previewSize + PREVIEW_PIXEL_SIZE, 32 );
		Paint.DrawRect( previreRect, 4 );
		Paint.DrawText( previreRect, $"{current.Hex}", TextFlag.Center );

		Paint.Antialiasing = false;

		const int Y_OFFSET = 0;
		for ( int dy = -SAMPLE_RADIUS; dy <= SAMPLE_RADIUS; ++dy )
		{
			for ( int dx = -SAMPLE_RADIUS; dx <= SAMPLE_RADIUS; ++dx )
			{
				Vector2 pos = new Vector2( nativePos.x + dx, nativePos.y + dy );
				if ( pos.x < 0 || pos.y < 0 || pos.x >= _pixmap.Width || pos.y >= _pixmap.Height )
				{
					continue;
				}

				Paint.Pen = new Color( 128, 128, 128 );
				Paint.SetBrush( _pixmap.GetPixel( (int)pos.x, (int)pos.y ) );
				Paint.DrawRect( new Rect( drawPos.x + dx * PREVIEW_PIXEL_SIZE, drawPos.y + Y_OFFSET + dy * PREVIEW_PIXEL_SIZE, PREVIEW_PIXEL_SIZE, PREVIEW_PIXEL_SIZE ) );
			}
		}

		Paint.Pen = Color.Black;
		Paint.PenSize = 2;
		Paint.ClearBrush();
		Paint.DrawRect( new Rect( drawPos.x, drawPos.y + Y_OFFSET, PREVIEW_PIXEL_SIZE, PREVIEW_PIXEL_SIZE ) );
		Paint.PenSize = 1;

	}

	protected override void OnBlur( FocusChangeReason reason )
	{
		base.OnBlur( reason );

		// Moving to another monitor is still part of the same pick.
		if ( Application.FocusWidget is not ColorSamplerOverlay )
			OnFinished?.Invoke( null );
	}
}
