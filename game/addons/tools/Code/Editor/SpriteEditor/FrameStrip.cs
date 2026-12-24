using UI = Sandbox.UI;

namespace Editor.SpriteEditor;

internal sealed class FrameStrip : AssetCanvas
{
	private readonly Window editor;
	private readonly UI.SliderControl zoom;
	private readonly HashSet<int> selected = [];
	private int anchor;
	private int insert = -1;
	private Vector2 down;
	private enum Drag { None, Frames, Start, End }
	private Drag drag;
	private int loopStart, loopEnd;

	private Sprite.Animation Animation => editor.Animation;
	private int Count => editor.FrameCount;
	private float Width => 32 + zoom.Value * 112;
	private int Index( float x ) => (int)MathF.Floor( (x - 8) / Width );

	internal FrameStrip( Window editor, UI.SliderControl zoom )
	{
		this.editor = editor;
		this.zoom = zoom;
		AddClass( "frame-strip" );
	}

	internal void Resize() => Style.Width = 16 + Count * Width;

	internal void Refresh()
	{
		CancelPointer();
		selected.Clear();
		anchor = Math.Clamp( editor.Frame, 0, Math.Max( 0, Count - 1 ) );
		if ( Count > 0 ) selected.Add( anchor );
		insert = -1;
		drag = Drag.None;
		Resize();
	}

	protected override void DrawCanvas( Painter painter )
	{
		if ( Count == 0 )
		{
			painter.TextStyle = new() { FontSize = 12, Color = Color.White.WithAlpha( 0.6f ), Alignment = TextFlag.Center };
			painter.Text( Animation == null ? "Add an animation to begin" : "Use Add to import images or create a frame", Bounds );
			return;
		}

		var accent = Color.FromBytes( 83, 161, 255 );
		var offset = Parent.ScrollOffset.x * ScaleFromScreen;
		var first = Math.Max( 0, Index( offset ) );
		var last = Math.Min( Count - 1, Index( offset + Parent.Box.Rect.Width * ScaleFromScreen ) );
		var h = MathF.Min( Width, MathF.Max( 4, Size.y - 52 ) );
		for ( int i = first; i <= last; i++ )
		{
			var frame = Animation.Frames[i];
			var rect = new Rect( 10 + i * Width, 22, Width - 4, h );
			bool loop = Animation.LoopMode != Sprite.LoopMode.None && Count > 1;
			bool outside = loop && (i < Animation.EffectiveLoopStart || i > Animation.EffectiveLoopEnd);
			painter.Fill = selected.Contains( i ) ? Color.FromBytes( 44, 73, 128 ) : Color.FromBytes( 47, 47, 47 );
			painter.Stroke = editor.Frame == i ? Stroke.Solid( accent, 2 ) : default;
			painter.Rect( rect, 4 );
			painter.Stroke = default;

			if ( frame.Texture is { Width: > 0, Height: > 0 } texture && h > 10 )
			{
				float scale = Math.Min( (rect.Width - 8) / texture.Width, (h - 8) / texture.Height );
				var size = new Vector2( texture.Width, texture.Height ) * scale;
				painter.Texture( texture, new Rect( rect.Center - size / 2, size ), Color.White.WithAlpha( outside ? 0.35f : 1 ), Preview.Filter( editor.Filter ) );
			}

			painter.TextStyle = new() { FontSize = 11, Color = i == editor.Frame ? accent : Color.White, Alignment = TextFlag.Center };
			painter.Text( i.ToString(), new Rect( rect.Left, rect.Bottom + 3, rect.Width, 18 ) );
			if ( frame.BroadcastMessages is { Count: > 0 } events )
			{
				int shown = Math.Min( events.Count, (int)(rect.Width / 18) );
				painter.TextStyle = new() { FontName = "Material Symbols Outlined", FontSize = 14, Alignment = TextFlag.Center };
				for ( int j = 0; j < shown; ++j )
				{
					var icon = events[j].Type switch
					{
						Sprite.BroadcastEventType.PlaySound => "volume_up",
						Sprite.BroadcastEventType.SpawnPrefab => "library_add",
						_ => "message"
					};
					var badge = new Rect( rect.Left + 2 + j * 18, rect.Top + 2, 17, 17 );
					painter.Fill = Color.Black.WithAlpha( 0.72f );
					painter.Rect( badge, 3 );
					painter.Text( icon, badge );
				}
			}
			if ( loop && !outside )
			{
				painter.Fill = accent;
				painter.Rect( new Rect( rect.Left - 2, 11, Width, 2 ) );
				if ( i == Animation.EffectiveLoopStart ) painter.Rect( new Rect( rect.Left - 2, 5, 9, 14 ), 2 );
				if ( i == Animation.EffectiveLoopEnd ) painter.Rect( new Rect( rect.Right - 7, 5, 9, 14 ), 2 );
			}
		}
		if ( insert < 0 ) return;
		painter.Fill = Color.Orange;
		painter.Rect( new Rect( 7 + insert * Width, 18, 2, h + 8 ) );
	}

	public override void OnMouseWheel( Vector2 value )
	{
		if ( WheelModifiers.Contains( KeyboardModifiers.Ctrl ) )
		{
			zoom.Value = (zoom.Value - value.y * 0.06f).Clamp( zoom.Min, zoom.Max );
			zoom.OnValueChanged?.Invoke( zoom.Value );
		}
		else Parent.ScrollOffset += Vector2.Right * value.y * 40 * ScaleToScreen;
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		if ( Tracking || e.Button != "mouseleft" || Count == 0 ) return;
		Focus();
		down = Pointer;
		int index = Index( down.x );
		if ( down.y < 22 && Animation.IsAnimated && Animation.LoopMode != Sprite.LoopMode.None )
		{
			loopStart = Animation.LoopStart;
			loopEnd = Animation.LoopEnd;
			if ( MathF.Abs( down.x - (12 + Width * Animation.EffectiveLoopStart) ) <= 8 ) drag = Drag.Start;
			else if ( MathF.Abs( down.x - (4 + Width * (Animation.EffectiveLoopEnd + 1)) ) <= 8 ) drag = Drag.End;
			else return;
		}
		else
		{
			if ( index < 0 || index >= Count ) return;
			if ( e.HasShift )
			{
				selected.Clear();
				for ( int i = Math.Min( index, anchor ); i <= Math.Max( index, anchor ); i++ ) selected.Add( i );
			}
			else
			{
				if ( e.HasCtrl && selected.Remove( index ) ) return;
				if ( !e.HasCtrl && !selected.Contains( index ) ) selected.Clear();
				selected.Add( index );
				anchor = index;
			}
			editor.Frame = index;
			drag = Drag.Frames;
		}
		TrackPointer( e );
	}

	protected override void OnMouseMove( MousePanelEvent e )
	{
		if ( !Tracking ) return;
		var index = Index( Pointer.x );
		if ( drag == Drag.Start ) Animation.LoopStart = Math.Clamp( index, 0, Animation.EffectiveLoopEnd );
		if ( drag == Drag.End ) Animation.LoopEnd = Math.Clamp( index, Animation.EffectiveLoopStart, Count - 1 );
		if ( drag == Drag.Frames && MathF.Abs( Pointer.x - down.x ) > 4 )
			insert = Math.Clamp( Index( Pointer.x + Width / 2 ), 0, Count );
	}

	protected override void PointerCancelled()
	{
		if ( drag == Drag.Start ) Animation.LoopStart = loopStart;
		if ( drag == Drag.End ) Animation.LoopEnd = loopEnd;
		insert = -1;
		drag = Drag.None;
	}

	protected override void PointerReleased( MousePanelEvent e )
	{
		if ( drag == Drag.Frames )
		{
			if ( insert >= 0 ) Move();
			else if ( !e.HasCtrl && !e.HasShift )
			{
				selected.Clear();
				selected.Add( anchor );
			}
		}
		else if ( drag is Drag.Start or Drag.End )
			editor.Record( drag == Drag.Start ? "Move Loop Start" : "Move Loop End" );
		insert = -1;
		drag = Drag.None;
	}

	protected override void OnDoubleClick( MousePanelEvent e )
	{
		if ( Index( Pointer.x ) >= 0 && Index( Pointer.x ) < Count ) Edit();
	}

	protected override void OnRightClick( MousePanelEvent e )
	{
		int index = Index( Pointer.x );
		if ( index < 0 || index >= Count ) return;
		if ( !selected.Contains( index ) )
		{
			selected.Clear();
			selected.Add( index );
			anchor = index;
		}
		PanelAssetEditor.ContextMenu( this, menu =>
		{
			menu.AddOption( "Edit Frame...", "edit", Edit );
			menu.AddOption( "Duplicate", "content_copy", Duplicate ).Shortcut = "Ctrl+D";
			menu.AddOption( "Delete", "delete", DeleteSelection ).Shortcut = "Delete";
		} );
	}

	private void Edit()
	{
		if ( selected.Count > 0 )
			editor.EditFrames( selected.Order().Select( i => Animation.Frames[i] ).ToArray() );
	}

	private void Move()
	{
		var frames = Animation.Frames;
		var moving = selected.Order().Select( i => frames[i] ).ToArray();
		int at = insert - selected.Count( i => i < insert );
		editor.Edit( "Reorder Frames", () =>
		{
			foreach ( int i in selected.OrderDescending() ) frames.RemoveAt( i );
			frames.InsertRange( at, moving );
		} );
		selected.Clear();
		for ( int i = at; i < at + moving.Length; i++ ) selected.Add( i );
		editor.Frame = anchor = at;
	}

	internal void Duplicate()
	{
		if ( selected.Count == 0 ) return;
		var copies = selected.Order().Select( i => Json.Deserialize<Sprite.Frame>( Json.Serialize( Animation.Frames[i] ) ) ).ToArray();
		int at = selected.Count == 1 ? selected.First() + 1 : Count;
		editor.Edit( "Duplicate Frames", () => Animation.Frames.InsertRange( at, copies ) );
	}

	internal void DeleteSelection()
	{
		if ( selected.Count == 0 ) return;
		editor.Edit( "Delete Frames", () =>
		{
			foreach ( int i in selected.OrderDescending() ) Animation.Frames.RemoveAt( i );
		} );
	}
}
