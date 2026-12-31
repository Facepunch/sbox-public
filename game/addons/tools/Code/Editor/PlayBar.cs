namespace Editor;

/// <summary>
/// Play, pause and eject, in the middle of the editor's title bar. They're always all there, so nothing moves when the game starts.
/// </summary>
sealed class PlayBar : Widget
{
	const int BarHeight = 28;
	const int Inset = 3;

	readonly PlayButton _play;
	readonly PlayButton _pause;
	readonly PlayButton _eject;

	public PlayBar() : base( null )
	{
		FixedHeight = BarHeight;

		Layout = Layout.Row();
		Layout.Margin = Inset;
		Layout.Spacing = 2;

		_play = Layout.Add( new PlayButton( 68, EditorScene.TogglePlay ) );
		_pause = Layout.Add( new PlayButton( 30, Pause ) { Symbol = Symbol.Pause } );
		_eject = Layout.Add( new PlayButton( 30, () => SceneViewWidget.Current?.ToggleEject() ) { Symbol = Symbol.Eject } );

		Refresh();
	}

	static bool IsEjected => SceneViewWidget.Current?.CurrentView == SceneViewWidget.ViewMode.GameEjected;

	[Event( "editor.titlebar.center.build" )]
	static void Build( TitleBarButtons center ) => center.Add( new PlayBar() );

	[Shortcut( "editor.pause", "F7", ShortcutType.Window )]
	static void Pause()
	{
		if ( Game.IsPlaying ) Game.IsPaused = !Game.IsPaused;
	}

	protected override void OnPaint()
	{
		Paint.Antialiasing = true;
		Paint.ClearPen();
		Paint.SetBrush( Theme.SurfaceBackground );
		Paint.DrawRect( LocalRect, Theme.ControlRadius + Inset );
	}

	[EditorEvent.Frame]
	void Frame()
	{
		if ( SetContentHash( HashCode.Combine( Game.IsPlaying, Game.IsPaused, IsEjected ), 0 ) ) Refresh();
	}

	[Event( "keybinds.update" )]
	void Refresh()
	{
		var playing = Game.IsPlaying;
		var paused = playing && Game.IsPaused;
		var ejected = playing && IsEjected;

		_play.Symbol = playing ? Symbol.Stop : Symbol.Play;
		_play.Text = playing ? "Stop" : "Play";
		_play.Tint = playing ? Theme.Red : Theme.Green;
		_play.ToolTip = ViewportTools.WithKeys( _play.Text, "editor.toggle-play" );

		_pause.Enabled = playing;
		_pause.Tint = paused ? Theme.Yellow : (Color?)null;
		_pause.ToolTip = ViewportTools.WithKeys( paused ? "Resume" : "Pause", "editor.pause" );

		_eject.Enabled = playing;
		_eject.Tint = ejected ? Theme.Blue : (Color?)null;
		_eject.ToolTip = ViewportTools.WithKeys( ejected ? "Return to Game" : "Eject", "editor.eject" );

		_play.Update();
		_pause.Update();
		_eject.Update();
	}

	enum Symbol
	{
		Play,
		Stop,
		Pause,
		Eject
	}

	/// <summary>
	/// One of the buttons. Its symbol is drawn solid, as the icon font only has outlines.
	/// </summary>
	sealed class PlayButton : Widget
	{
		const float SymbolSize = 10;

		readonly Action _action;

		public Symbol Symbol { get; set; }
		public string Text { get; set; }

		/// <summary>
		/// The colour it's lit with, if it is.
		/// </summary>
		public Color? Tint { get; set; }

		public PlayButton( int width, Action action ) : base( null )
		{
			_action = action;
			FixedSize = new Vector2( width, BarHeight - Inset * 2 );
			Cursor = CursorShape.Finger;
		}

		protected override void OnMousePress( MouseEvent e )
		{
			if ( !e.LeftMouseButton || !Enabled ) return;
			e.Accepted = true;
			_action();
		}

		protected override void OnPaint()
		{
			Paint.Antialiasing = true;

			// The one that's always there has a box, and so does one that's on
			if ( Text is not null || Tint is not null )
				Theme.DrawButtonBox( LocalRect, Theme.ButtonBackground );
			else if ( Enabled )
				Theme.DrawHover( LocalRect );

			var color = Tint ?? (Enabled ? Color.Lerp( Theme.TextControl, Color.White, Paint.HoverAmount ) : Theme.TextDisabled.WithAlpha( 0.6f ));
			var symbol = new Rect( 0, 0, SymbolSize, SymbolSize ) { Position = (LocalRect.Center - SymbolSize / 2).SnapToGrid( 1 ) };

			if ( Text is not null )
			{
				symbol.Position = symbol.Position with { x = 12 };

				Paint.SetPen( Color.Lerp( Theme.Text, Color.White, Paint.HoverAmount ) );
				Paint.SetHeadingFont( 11, 500, sizeInPixels: true );
				Paint.DrawText( LocalRect.Shrink( symbol.Right + 8, 1, 0, 0 ), Text, TextFlag.LeftCenter | TextFlag.SingleLine | TextFlag.DontClip );
			}

			DrawSymbol( symbol, color );
		}

		void DrawSymbol( Rect rect, Color color )
		{
			Paint.SetBrush( color );
			Paint.ClearPen();

			switch ( Symbol )
			{
				case Symbol.Play:
					Paint.SetPen( color, 1 );
					Paint.DrawPolygon( rect.TopLeft + new Vector2( 1, 0 ), rect.TopLeft + new Vector2( SymbolSize, SymbolSize / 2 ), rect.BottomLeft + new Vector2( 1, 0 ) );
					break;

				case Symbol.Stop:
					Paint.DrawRect( rect, 2 );
					break;

				case Symbol.Pause:
					Paint.DrawRect( new Rect( rect.Left + 1, rect.Top, 3, SymbolSize ), 1 );
					Paint.DrawRect( new Rect( rect.Right - 4, rect.Top, 3, SymbolSize ), 1 );
					break;

				case Symbol.Eject:
					Paint.DrawRect( new Rect( rect.Left, rect.Bottom - 2, SymbolSize, 2 ), 1 );
					Paint.SetPen( color, 1 );
					Paint.DrawPolygon( rect.TopLeft + new Vector2( 1, 5 ), rect.TopLeft + new Vector2( SymbolSize / 2, 0.5f ), rect.TopLeft + new Vector2( SymbolSize - 1, 5 ) );
					break;
			}
		}
	}
}
