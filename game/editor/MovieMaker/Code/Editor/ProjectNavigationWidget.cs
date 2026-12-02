
using System.IO;
using Editor.MovieMaker.BlockDisplays;
using Sandbox.MovieMaker;

namespace Editor.MovieMaker;

#nullable enable

public sealed class ProjectNavigationWidget : Widget
{
	public TrackListWidget TrackList { get; }
	public Session Session { get; }

	public bool IsActive { get; }

	protected override Vector2 SizeHint() => 32f;

	public ProjectNavigationWidget( TrackListWidget trackList, Session session, bool isActive )
		: base( trackList )
	{
		TrackList = trackList;
		Session = session;
		IsActive = isActive;

		FixedHeight = 32f;

		Cursor = IsActive ? CursorShape.Arrow : CursorShape.Finger;

		var location = session.Resource switch
		{
			MovieResource res => $"<p><code>{Path.GetFileName( res.ResourcePath )}</code></p>",
			_ => ""
		};

		var description = IsActive ? "Currently open movie clip." : "Parent movie clip containing the currently open one.";

		ToolTip = $"<p>{description}</p>{location}";
	}

	protected override void OnMouseClick( MouseEvent e )
	{
		base.OnMouseClick( e );

		if ( IsActive ) return;

		while ( Session.Editor.Session != Session && Session.Editor.Session?.Parent is not null )
		{
			Session.Editor.ExitSequence();
		}
	}

	protected override void OnContextMenu( ContextMenuEvent e )
	{
		var menu = new ContextMenu( this );

		menu.TryAddValueEdit( "Icon", () => Session.Project.Icon, value =>
		{
			Session.Project.Icon = value;
			Session.ClipModified();
			Update();
		}, [new IconNameAttribute()] );
		menu.TryAddValueEdit( "Color", () => Session.Project.Color, value =>
		{
			Session.Project.Color = value;
			Session.ClipModified();
			Update();
		} );

		menu.OpenAtCursor();
	}

	protected override void OnPaint()
	{
		Paint.Antialiasing = false;

		var color = SequenceBlockItem.GetBackgroundColor( Session.Project.Color, isSelected: IsActive, isHovered: IsUnderMouse );

		PaintExtensions.PaintFilmStrip( new Rect( 0f, 1f, LocalRect.Width, 30f ), color );

		Paint.ClearBrush();
		Paint.SetPen( color.ReadableTextColor() );

		var textRect = LocalRect.Shrink( 16f, 4f );

		SequenceBlockItem.TryDrawText( ref textRect, Session.Title, icon: Session.Project.Icon );
	}
}
