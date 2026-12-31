using System;

namespace Editor;

/// <summary>
/// A small picture on a dock's title bar or tab to click.
/// </summary>
internal sealed class DockButton : Widget
{
	readonly string _image;
	readonly string _dimImage;
	readonly int _imageSize;
	readonly Action _clicked;

	/// <param name="image">The picture, in the dockmanager folder.</param>
	/// <param name="imageSize">How big it is. The button is as big as it's made.</param>
	/// <param name="clicked">What it does.</param>
	/// <param name="dimImage">The picture when the mouse isn't on it, instead of having something behind it when it is.</param>
	public DockButton( string image, int imageSize, Action clicked, string dimImage = null )
	{
		_image = $"dockmanager/{image}.png";
		_dimImage = dimImage is null ? null : $"dockmanager/{dimImage}.png";
		_imageSize = imageSize;
		_clicked = clicked;
	}

	protected override void OnMousePress( MouseEvent e )
	{
		if ( e.LeftMouseButton ) e.Accepted = true;
		Update();
	}

	protected override void OnMouseReleased( MouseEvent e )
	{
		if ( !e.LeftMouseButton ) return;
		e.Accepted = true;
		Update();

		if ( LocalRect.IsInside( e.LocalPosition ) ) _clicked();
	}

	protected override void OnPaint()
	{
		if ( _dimImage is null ) Theme.DrawHover( LocalRect );

		Paint.Draw( LocalRect.Align( _imageSize, TextFlag.Center ), _dimImage is null || Paint.HasMouseOver ? _image : _dimImage );
	}
}
