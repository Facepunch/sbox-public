using Sandbox.UI;

namespace Sandbox;

/// <summary>
/// A list of MidPips beside the wire dot, shared by the Select tool and the inspect cursor.
/// </summary>
internal sealed class MidPipPicker : Panel
{
	readonly PipWireMarker _anchor;
	readonly List<(Panel Pip, TypeDescription Type)> _choices = [];

	internal MidPipPicker( PipOverlay overlay, PipWireMarker anchor ) : base( overlay )
	{
		_anchor = anchor;
		AddClass( "midpip-picker" );

		foreach ( var type in Game.TypeLibrary.GetTypes<MidPip>().Where( t => !t.IsAbstract && !t.IsGenericType ).OrderBy( t => LocalizedText.Resolve( t.Title ) ) )
		{
			var pip = AddChild<Panel>( "midpip-choice" );
			pip.AddChild<IconPanel>( "choice-icon" ).Text = type.Icon ?? "circle";
			pip.AddChild<Label>( "choice-title" ).Text = LocalizedText.Resolve( type.Title );
			_choices.Add( (pip, type) );
		}
	}

	internal bool CanPick => _anchor.IsValid() && _anchor.CanEdit && _anchor.MidPip is null && _anchor.Style.Display != DisplayMode.None;

	internal void Place( Vector2 viewport, Vector2 pointer, bool canPick )
	{
		var center = _anchor.Center * ScaleFromScreen;
		var size = Box.Rect.Size * ScaleFromScreen;
		var right = center.x + 24f;
		var left = right + size.x <= viewport.x ? right : center.x - 24f - size.x;
		Style.Left = left.Clamp( 0, MathF.Max( 0, viewport.x - size.x ) );
		var above = center.y - 14f - size.y;
		Style.Top = (above >= 0 ? above : center.y + 14f).Clamp( 0, MathF.Max( 0, viewport.y - size.y ) );

		foreach ( var (pip, _) in _choices )
			pip.SetClass( "aimed", canPick && pip.Box.Rect.IsInside( pointer ) );
	}

	internal void DrawLeader( Painter painter, Color color )
	{
		if ( !CanPick || Box.Rect.Width <= 0 ) return;
		var center = _anchor.Center;
		var bounds = Box.Rect;
		var above = bounds.Center.y < center.y;
		var edge = bounds.Center.x > center.x ? bounds.Left : bounds.Right;
		var y = above ? bounds.Bottom - 12f * ScaleToScreen : bounds.Top + 12f * ScaleToScreen;
		var start = center + new Vector2( 0, (above ? -5f : 5f) * ScaleToScreen );
		using var scope = painter.Scope();
		painter.Stroke = Stroke.Solid( color, 1.5f * ScaleToScreen );
		painter.Line( [start, new Vector2( center.x, y ), new Vector2( edge, y )] );
	}

	internal Guid InsertAt( Vector2 pointer )
	{
		if ( !CanPick ) return Guid.Empty;
		foreach ( var (pip, type) in _choices )
		{
			if ( !pip.Box.Rect.IsInside( pointer ) ) continue;
			return _anchor.InsertMidPip( type );
		}
		return Guid.Empty;
	}
}
