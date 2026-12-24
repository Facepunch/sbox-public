using Word = Sandbox.SubtitleTrack.Word;

namespace Editor.SoundEditor;

/// <summary>Zoomable waveform and timed regions. Positions are always derived from seconds.</summary>
internal sealed class TimelineView : AssetCanvas
{
	private const float Row = 24;
	private readonly Timeline track;
	private float pixelsPerSecond = 1000;
	private readonly HashSet<Item> selected = [];
	private readonly Dictionary<Item, Span> originals = [];
	private float dragStart;
	private Drag drag;

	private enum Drag { None, Scrub, Move, Left, Right }
	private readonly record struct Item( bool Word, int Index );
	private readonly record struct Span( float Start, float End );

	internal TimelineView( Timeline track )
	{
		this.track = track;
		AddClass( "sound-track" );
	}

	private float X( float time ) => time * pixelsPerSecond;
	private float Seconds( float x ) => x / pixelsPerSecond;
	private float ViewWidth => Parent.Box.Rect.Width * ScaleFromScreen;
	private float Left => Parent.ScrollOffset.x * ScaleFromScreen;

	internal void Resize()
	{
		Style.Width = MathF.Ceiling( X( track.Duration ) );
	}

	internal void CenterCursor()
	{
		var max = MathF.Max( 0, X( track.Duration ) - ViewWidth );
		Parent.ScrollOffset = Vector2.Right * (X( track.Time ) - ViewWidth * 0.5f).Clamp( 0, max ) * ScaleToScreen;
	}

	public override void OnMouseWheel( Vector2 delta )
	{
		pixelsPerSecond = (pixelsPerSecond * MathF.Pow( 1.15f, -delta.y )).Clamp( 500, 10000 );
		Resize();
		CenterCursor();
	}

	protected override void DrawCanvas( Painter painter )
	{
		if ( track.Duration <= 0 ) return;

		var right = MathF.Min( Left + ViewWidth, X( track.Duration ) );
		DrawWaveform( painter, right );

		painter.TextStyle = new() { FontSize = 11, Color = Color.White.WithAlpha( 0.75f ), Alignment = TextFlag.LeftCenter };
		for ( int i = (int)(Seconds( Left ) * 10); X( i / 10f ) <= right; ++i )
		{
			float x = X( i / 10f );
			painter.Fill = Color.White.WithAlpha( 0.18f );
			painter.Rect( new Rect( x, 0, 1, Row ) );
			if ( x >= Left && x + 46 <= right ) painter.Text( $"{i / 10f:0.0}s", new Rect( x + 4, 0, 46, Row ) );
		}

		for ( int i = 0; i < track.Words.Count; i++ )
			DrawItem( painter, new Item( true, i ), track.Words[i].Text, right );
		for ( int i = 0; i < track.Frames.Count; i++ )
		{
			var id = track.Frames[i].Viseme;
			DrawItem( painter, new Item( false, i ), (uint)id < LipSyncGenerator.Count ? LipSyncGenerator.Label( id ) : "?", right );
		}

		painter.Fill = Color.Orange;
		painter.Rect( new Rect( X( track.Time ), 0, 2, Size.y ) );
		painter.Rect( new Rect( X( track.Time ) - 4, 0, 10, 7 ), 2 );
	}

	// Scan only the samples in view. A full-scale signal fills the available height.
	private void DrawWaveform( Painter painter, float right )
	{
		if ( track.Samples is not { Length: > 0 } samples ) return;
		float step = samples.Length / X( track.Duration );
		float height = MathF.Max( 0, Size.y - 2 * Row );
		painter.Fill = Color.FromBytes( 64, 140, 221 );
		for ( float x = MathF.Floor( Left / 4 ) * 4; x < right; x += 4 )
		{
			int start = (int)(x * step);
			int end = Math.Min( samples.Length, Math.Max( start + 1, (int)((x + 4) * step) ) );
			int low = 0, high = 0;
			for ( int i = start; i < end; ++i )
			{
				low = Math.Min( low, samples[i] );
				high = Math.Max( high, samples[i] );
			}
			float h = MathF.Max( 1, (high - low) * height / 65536 );
			painter.Rect( new Rect( x, Size.y - (height + h) / 2, 3, h ) );
		}
	}

	private void DrawItem( Painter painter, Item item, string label, float right )
	{
		var span = Read( item );
		if ( X( span.End ) < Left || X( span.Start ) > right ) return;
		var rect = Region( item, span );
		var active = track.Time >= span.Start && track.Time < span.End;
		var color = item.Word ? Color.FromBytes( 42, 173, 136 ) : Color.FromBytes( 69, 135, 240 );
		bool highlight = selected.Contains( item ) || (HasHovered && rect.IsInside( Pointer ));
		painter.Fill = color.WithAlpha( active ? 0.75f : highlight ? 0.55f : 0.23f );
		painter.Stroke = selected.Contains( item ) ? Stroke.Solid( color ) : default;
		painter.Rect( rect.Shrink( 0.5f ), 2 );
		painter.Stroke = default;
		if ( rect.Width < 8 ) return;
		using var scope = painter.Scope();
		rect.Height = Row;
		painter.Clip( rect );
		painter.Text( label, rect.Shrink( 3 ) );
	}

	private Rect Region( Item item, Span span ) => new( X( span.Start ), item.Word ? Row : Row * 2,
		MathF.Max( 2, X( span.End - span.Start ) ), item.Word ? Row : MathF.Max( 0, Size.y - Row * 2 ) );

	private Span Read( Item item )
	{
		if ( item.Word )
		{
			var word = track.Words[item.Index];
			return new( word.StartTime, word.EndTime );
		}
		var frame = track.Frames[item.Index];
		return new( frame.StartTime, frame.EndTime );
	}

	private void Write( Item item, float start, float end )
	{
		if ( item.Word ) track.Words[item.Index] = track.Words[item.Index] with { StartTime = start, EndTime = end };
		else track.Frames[item.Index] = track.Frames[item.Index] with { StartTime = start, EndTime = end };
		track.TrackChanged( item.Word );
	}

	private Item? Hit( Vector2 point )
	{
		bool word = point.y < 2 * Row;
		for ( int i = (word ? track.Words.Count : track.Frames.Count) - 1; i >= 0; i-- )
		{
			var item = new Item( word, i );
			if ( Region( item, Read( item ) ).IsInside( point ) ) return item;
		}
		return null;
	}

	internal void ClearSelection()
	{
		CancelPointer();
		drag = Drag.None;
		selected.Clear();
		originals.Clear();
	}

	private Drag Handle( Item item )
	{
		var rect = Region( item, Read( item ) );
		var edge = MathF.Min( rect.Width / 3, 5 );
		if ( Pointer.x < rect.Left + edge ) return Drag.Left;
		if ( Pointer.x > rect.Right - edge ) return Drag.Right;
		return Drag.Move;
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		if ( Tracking || e.Button != "mouseleft" || track.Duration <= 0 ) return;
		Focus();
		dragStart = Seconds( Pointer.x );
		if ( Hit( Pointer ) is { } item )
		{
			if ( e.HasCtrl && selected.Remove( item ) ) return;
			if ( !e.HasCtrl && !selected.Contains( item ) ) selected.Clear();
			selected.Add( item );
			drag = Handle( item );
			originals.Clear();
			foreach ( var key in selected )
				if ( drag == Drag.Move || key == item ) originals.Add( key, Read( key ) );
		}
		else
		{
			ClearSelection();
			drag = Drag.Scrub;
			track.Scrub( dragStart );
		}
		TrackPointer( e );
	}

	protected override void OnMouseMove( MousePanelEvent e )
	{
		if ( !Tracking )
		{
			Style.Cursor = Hit( Pointer ) is { } hit ? (Handle( hit ) == Drag.Move ? "move" : "ew-resize") : "default";
			return;
		}
		float time = Seconds( Pointer.x );
		if ( drag == Drag.Scrub ) { track.Scrub( time ); return; }

		float delta = time - dragStart;
		foreach ( var (key, span) in originals )
		{
			float start = span.Start, end = span.End;
			float minLength = MathF.Min( Seconds( 8 ), end - start );
			switch ( drag )
			{
				case Drag.Left: start = (start + delta).Clamp( 0, end - minLength ); break;
				case Drag.Right: end = (end + delta).Clamp( start + minLength, track.Duration ); break;
				case Drag.Move:
					start = (start + delta).Clamp( 0, MathF.Max( 0, track.Duration - (end - start) ) );
					end = MathF.Min( track.Duration, start + (span.End - span.Start) );
					break;
			}
			Write( key, start, end );
		}
	}

	protected override void PointerReleased( MousePanelEvent e )
	{
		if ( e.Button != "mouseleft" ) return;
		drag = Drag.None;
		originals.Clear();
	}

	protected override void PointerCancelled()
	{
		foreach ( var (key, span) in originals ) Write( key, span.Start, span.End );
		originals.Clear();
		drag = Drag.None;
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( e.Button != "delete" ) { base.OnButtonTyped( e ); return; }
		CancelPointer();
		foreach ( var item in selected.OrderByDescending( x => x.Index ) )
		{
			if ( item.Word ) track.Words.RemoveAt( item.Index );
			else track.Frames.RemoveAt( item.Index );
			track.TrackChanged( item.Word );
		}
		ClearSelection();
		e.StopPropagation = true;
	}

	protected override void OnRightClick( MousePanelEvent e )
	{
		var time = Seconds( Pointer.x );
		if ( time < 0 || time >= track.Duration ) return;
		var target = Hit( Pointer );
		PanelAssetEditor.ContextMenu( this, menu =>
		{
			var visemes = menu.AddMenu( "Create Viseme", "record_voice_over" );
			for ( int i = 1; i < LipSyncGenerator.Count; i++ )
			{
				int id = i;
				visemes.AddOption( LipSyncGenerator.Label( id ), () =>
				{
					track.Frames.Add( new() { Viseme = id, StartTime = time, EndTime = MathF.Min( track.Duration, time + 0.1f ) } );
					track.TrackChanged( false );
				} );
			}
			if ( target is { Word: true } item )
				menu.AddOption( "Edit Word...", "edit", () => EditWord( time, item.Index ) );
			menu.AddOption( "Add Word...", "title", () => EditWord( time ) );
			menu.AddOption( "Set Subtitles...", "subtitles", track.EditTranscript );
		} );
	}

	private void EditWord( float time, int index = -1 )
	{
		var word = index >= 0 ? track.Words[index] : new Word { StartTime = time, EndTime = MathF.Min( time + 0.3f, track.Duration ) };
		AssetDialog.Ask( this, index >= 0 ? "Edit Word" : "Add Word", "Word spoken here", word.Text ?? "", index >= 0 ? "Apply" : "Add", text =>
		{
			if ( string.IsNullOrWhiteSpace( text ) ) return;
			word.Text = text;
			if ( index >= 0 ) track.Words[index] = word;
			else track.Words.Add( word );
			track.TrackChanged( true );
		} );
	}
}
