namespace Editor;

public class SceneOverlayWidget : Widget
{
	public static SceneOverlayWidget Active { get; private set; }

	public Layout Header { get; private set; }

	readonly ViewportBar[] _bars = [];
	readonly ViewportToolRail _rail;
	bool _showBars = true;

	/// <summary>
	/// How far down the buttons along the top of the viewport come.
	/// </summary>
	internal float BarHeight => _bars.Length > 0 && _bars[0].Visible ? _bars[0].Height + 8 : 0;

	internal SceneOverlayWidget( Widget parent ) : base( parent )
	{
		Active = this;

		Layout = Layout.Column();
		Layout.Margin = 8;
		Layout.Spacing = 8;

		if ( parent is SceneViewportWidget viewport )
		{
			_bars = [new ViewportViewBar( viewport ), new ViewportToolsBar( viewport )];

			var top = Layout.AddRow();
			top.Add( _bars[0] );
			top.AddStretchCell( 1 );
			top.Add( _bars[1] );
		}

		var header = Layout.AddRow();
		header.Alignment = TextFlag.Top;
		if ( parent is SceneViewportWidget railed ) _rail = header.Add( new ViewportToolRail( railed ) );
		header.AddStretchCell();
		Header = header.AddRow();
		Header.Spacing = 4;

		Layout.AddStretchCell();

		// doesn't handle floating windows, but there's no way to hook into dockwrapper events right now
		EditorWindow.Moved += UpdateDimensions;
	}

	protected override void OnResize()
	{
		base.OnResize();
		FitBars();
		FitRail();
	}

	void FitBars()
	{
		foreach ( var bar in _bars ) bar.Fit( Width );
	}

	/// <summary>
	/// The game has the whole viewport while it's being played.
	/// </summary>
	internal void ShowBars( bool visible )
	{
		_showBars = visible;
		foreach ( var bar in _bars ) bar.Visible = visible;
		FitRail();
	}

	void FitRail()
	{
		if ( _rail is not null ) _rail.Room = _showBars && Height >= 200 ? Height - Layout.Margin.Top - Layout.Margin.Bottom - BarHeight : 0;
	}

	public override void OnDestroyed()
	{
		base.OnDestroyed();

		if ( EditorWindow.IsValid() )
		{
			EditorWindow.Moved -= UpdateDimensions;
		}
	}

	int lastGeometryHash = -1;

	[EditorEvent.Frame]
	internal void UpdateDimensions()
	{
		if ( !Parent.IsValid() )
			return;

		// this wasn't always being triggered properly when relying on widget events from the parent (causing HUGE jank)
		int geometryHash = HashCode.Combine( Parent.ScreenPosition, Parent.Size );
		if ( lastGeometryHash != geometryHash )
		{
			Position = IsWindow ? Parent.ScreenPosition : Vector2.Zero;
			Size = Parent.Size;
		}

		lastGeometryHash = geometryHash;
	}

	internal RealTimeSince timeSinceNeededRedraw = 0.0f;
	bool paintedOverGame;

	/// <summary>
	/// The color of the line along the top of the viewport the game's in: green while it plays and yellow while it's paused.
	/// </summary>
	Color? PlayColor
	{
		get
		{
			if ( !Game.IsPlaying || Parent is not SceneViewportWidget vw || vw.SceneView.GetGameTarget() != vw ) return null;
			return Game.IsPaused ? Theme.Yellow : Theme.Green;
		}
	}

	bool InGameView => Parent is SceneViewportWidget vw && vw.SceneView.CurrentView == SceneViewWidget.ViewMode.Game;

	/// <summary>
	/// While something draws over the game view (the panel inspector's highlights), repaint every 0.1 s, and once more
	/// after it stops to clear it. A repaint redraws the whole overlay, so there's none on
	/// a timer while nothing draws; the overlay's own widgets repaint themselves when they change.
	/// </summary>
	[EditorEvent.Frame]
	public void Frame()
	{
		SetContentHash( PlayColor?.GetHashCode() ?? 0, 0 );

		if ( timeSinceNeededRedraw <= 0.1f )
			return;

		timeSinceNeededRedraw = 0.0f;

		var paints = InGameView && PanelInspector.PanelInspectorWidget.HighlightsInGameView;
		if ( paints || paintedOverGame )
		{
			Update();
		}

		paintedOverGame = paints;
	}

	protected override void OnPaint()
	{
		Active = this;

		if ( InGameView )
		{
			EditorEvent.Run( "sceneview.paintoverlay" );
			Paint.ResetTransform();
		}

		if ( PlayColor is not { } color ) return;

		Paint.Antialiasing = false;
		Paint.ClearPen();
		Paint.SetBrush( color.WithAlpha( 0.7f ) );
		Paint.DrawRect( new Rect( 0, 0, Width, 2 ) );
	}
}
