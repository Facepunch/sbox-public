using System;

namespace Editor;

/// <summary>
/// Whether there are changes to save, in the editor's status bar. Clicking it saves them.
/// </summary>
internal sealed class UnsavedStatus : Widget
{
	const int IconSize = 14;
	const string Saved = "All Saved";

	int _unsaved;
	RealTimeSince _sinceChecked = 1;

	string Text => _unsaved > 0 ? $"{_unsaved} Unsaved" : Saved;

	public UnsavedStatus( Widget parent ) : base( parent )
	{
		FixedHeight = Theme.ControlHeight;
		ToolTip = "Save all";
	}

	protected override Vector2 SizeHint()
	{
		Paint.SetDefaultFont();
		return new Vector2( MathF.Ceiling( MathF.Max( Paint.MeasureText( Saved ).x, Paint.MeasureText( "10 Unsaved" ).x ) ) + IconSize + 22, Theme.ControlHeight );
	}

	[EditorEvent.Frame]
	void Frame()
	{
		if ( !Visible || _sinceChecked < 0.2f ) return;
		_sinceChecked = 0;

		var unsaved = MaterialSession.Unsaved.Count;
		foreach ( var session in SceneEditorSession.All )
		{
			if ( session.HasUnsavedChanges ) unsaved++;
		}

		if ( unsaved == _unsaved ) return;
		_unsaved = unsaved;
		Update();
	}

	protected override void OnMousePress( MouseEvent e )
	{
		e.Accepted = true;
		if ( e.LeftMouseButton && _unsaved > 0 ) EditorScene.SaveAllSessions();
	}

	protected override void OnPaint()
	{
		if ( _unsaved > 0 ) Theme.DrawHover( LocalRect );

		var rect = LocalRect.Shrink( 8, 0 );
		Paint.SetPen( _unsaved > 0 ? Theme.Yellow : Theme.TextLight );
		Paint.DrawIcon( rect with { Width = IconSize }, _unsaved > 0 ? "save" : "check_circle", IconSize );

		rect.Left += IconSize + 6;
		Paint.SetPen( _unsaved > 0 ? Theme.TextControl : Theme.TextLight );
		Paint.SetDefaultFont();
		Paint.DrawText( rect, Text, TextFlag.LeftCenter | TextFlag.SingleLine );
	}
}
