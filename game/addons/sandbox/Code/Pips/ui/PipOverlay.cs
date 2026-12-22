using Sandbox.UI;

namespace Sandbox;

/// <summary>
/// Places inspect pips over nearby objects and moves crowded pips apart.
/// </summary>
internal sealed class PipOverlay : Panel
{
	internal const float PickRadiusPixels = 100f;
	const float PipGap = 6f;
	const float WireDashLength = 9f;
	const float WireDashGap = 6f;
	const float WireFlowSpeed = 30f;
	internal static readonly Color WireColor = new Color32( 20, 152, 232 );
	readonly Dictionary<GameObject, PipPanel> _pips = [];
	readonly Dictionary<GameObject, Component> _targets = [];
	readonly List<PipPanel> _visible = [];
	readonly List<Rect> _occupied = [];
	readonly HashSet<GameObject> _selection = [];
	readonly HashSet<PipPanel> _wireTargets = [];
	readonly HashSet<(PipWirePort Output, PipWirePort Input)> _connections = [];
	readonly Dictionary<(PipWirePort Output, PipWirePort Input), PipSignalWire> _wires = [];
	readonly PipWireCurve _preview = new();
	TimeSince _sinceRefresh = 1f;
	PipWirePort _draggedOutput;
	bool _dragWithCursor;
	bool _cursorReleased;
	Panel _cursorPanel;
	Vector2 _wireEnd;
	MidPipPicker _picker;
	PipFloatScrub _hoveredScrub;
	PipFloatScrub _draggedScrub;
	bool _scrubWithCursor;
	float _lastCursorX;

	internal SpawnMenuHost Host { get; }
	internal bool IsScrubbing => _draggedScrub.IsValid();

	internal GameObject HoveredTarget { get; private set; }
	PipOption HoveredOption { get; set; }
	PipWireMarker HoveredMarker { get; set; }
	internal bool HasPip( GameObject target ) => _pips.ContainsKey( target );

	internal PipOverlay( SpawnMenuHost host ) : base( host.Panel )
	{
		Host = host;
		AddClass( "pip-overlay" );
	}

	internal void UpdatePips( ContextMenuHost context )
	{
		var camera = this.Scene.Camera;
		var refresh = _sinceRefresh > 0.2f;
		if ( refresh )
		{
			RefreshTargets( camera );
			_sinceRefresh = 0;
		}

		var refreshWires = refresh || !_selection.SetEquals( Host.SelectedObjects );
		if ( refreshWires ) RefreshSelectedWires();

		SetClass( "interactive", context is not null );
		var dragSource = _draggedOutput?.Parent as PipPanel;
		if ( _dragWithCursor != (context is not null) || !IsSelectedOutput( _draggedOutput ) || refresh && !dragSource.Nearby && !CanReveal( dragSource.Target ) )
		{
			_draggedOutput = null;
			dragSource = null;
		}

		_visible.Clear();
		var viewport = camera.ScreenRect.Size * ScaleFromScreen;
		foreach ( var pip in _pips.Values )
		{
			var connected = _wireTargets.Contains( pip );
			if ( !pip.Nearby && !connected && pip != dragSource ) continue;
			if ( pip.Project( camera, viewport, pinToScreen: connected || pip == dragSource ) )
				_visible.Add( pip );
		}

		var step = 1f - MathF.Exp( -12f * RealTime.Delta );
		var crosshair = InspectCursor.ActiveSelectTool?.CrosshairPosition ?? camera.ScreenRect.Size * 0.5f;
		// While a button is held, the UI still sends mouse-over events but suppresses :hover on new panels.
		var canPick = context is null || (_draggedOutput is null ? HasHovered : _cursorPanel.IsValid());
		var pointer = context is null ? crosshair : MousePosition;
		var source = _draggedOutput ?? (canPick ? HoveredOption as PipWirePort : null);
		if ( !IsVisibleOutput( source ) ) source = null;

		foreach ( var (target, pip) in _pips )
		{
			if ( pip.Nearby || pip == dragSource || _wireTargets.Contains( pip ) ) continue;
			pip.Delete( true );
			_pips.Remove( target );
		}

		foreach ( var pip in _visible )
		{
			var sameRoot = source is not null && pip.Target.Root == source.Component.GameObject.Root;
			var inputSource = sameRoot || pip.PreviewOnly ? null : source;
			pip.UpdateOptions( _selection.Contains( pip.Target ), inputSource, refreshWires, sameRoot || pip.PreviewOnly );
		}

		SeparatePips( viewport, step );
		_occupied.Clear();
		foreach ( var pip in _visible )
			_occupied.Add( new Rect( pip.Center - pip.Radius, new Vector2( pip.Radius * 2 ) ).Grow( 4f ) );

		// Give selected controls their positions first so revealing inputs doesn't move the output under the pointer.
		foreach ( var pip in _visible )
		{
			// Child chips first, so ports hanging off them know where they are.
			foreach ( var control in pip.Options.OrderBy( x => x is PipGroupOption ? 0 : 1 ) )
			{
				if ( control is PipWirePort { Port: SignalInputDescription } ) continue;
				Place( pip, control, viewport );
			}
		}

		foreach ( var pip in _visible )
			PlaceInputs( pip, viewport );

		if ( refreshWires )
		{
			foreach ( var (ends, wire) in _wires )
			{
				if ( _connections.Contains( ends ) ) continue;
				wire.Delete();
				_wires.Remove( ends );
			}

			foreach ( var (output, input) in _connections )
			{
				var index = output.FindWire( (SignalInputDescription)input.Port );
				if ( index < 0 )
				{
					if ( _wires.Remove( (output, input), out var missing ) ) missing.Delete();
					continue;
				}
				if ( !_wires.TryGetValue( (output, input), out var wire ) )
					_wires[(output, input)] = wire = new PipSignalWire( this, output, input );
				wire.Refresh( index );
			}
		}

		foreach ( var wire in _wires.Values ) wire.Update();
		if ( _picker is not null )
		{
			if ( _picker.CanPick )
			{
				_picker.Place( viewport, pointer, canPick );
			}
			else
			{
				ClosePicker();
			}
		}

		UpdateScrubDrag( context is not null, pointer );
		var selected = Host.SelectedMarker;
		var canPickScrub = canPick && _picker is null && _draggedOutput is null;
		_hoveredScrub = selected.IsValid() ? selected.UpdateScrubs( pointer, viewport, canPickScrub, _draggedScrub ) : null;
		var pickWire = canPick && _picker is null && !IsScrubbing && _hoveredScrub is null;
		var marker = pickWire && _draggedOutput is null ? FindMarker( pointer ) : null;
		if ( marker != HoveredMarker )
		{
			if ( HoveredMarker.IsValid() ) HoveredMarker.RemoveClass( "aimed" );
			marker?.AddClass( "aimed" );
			HoveredMarker = marker;
		}

		var option = pickWire && marker is null ? FindOption( pointer ) : null;
		if ( option != HoveredOption )
		{
			if ( HoveredOption.IsValid() ) HoveredOption.RemoveClass( "aimed" );
			option?.AddClass( "aimed" );
			HoveredOption = option;
		}

		var hovered = option?.Parent as PipPanel ?? (pickWire && marker is null ? FindNearest( pointer ) : null);
		HoveredTarget = hovered?.Target;
		foreach ( var pip in _visible )
		{
			pip.SetPipState( pip == hovered, _selection.Contains( pip.Target ), _wireTargets.Contains( pip ) );
			if ( pip.ShowCaption ) Place( pip, pip.Caption, viewport );
		}

		if ( context is null && Input.Pressed( "attack2" ) )
			SecondaryClick( marker, option );

		if ( _draggedOutput.IsValid() )
		{
			_wireEnd = option is PipWirePort input ? input.SocketPosition : pointer;
			if ( _dragWithCursor ? _cursorReleased : !Input.Down( "attack1" ) )
				FinishWire( option );
		}
	}

	internal bool TryActivateHovered()
	{
		if ( _picker is null && !_hoveredScrub.IsValid() && !HoveredMarker.IsValid() && !HoveredOption.IsValid() ) return false;
		// With the inspect cursor open the mouse event handles this click.
		if ( InspectCursor.IsOpen ) return true;

		var crosshair = InspectCursor.ActiveSelectTool?.CrosshairPosition ?? this.Scene.Camera.ScreenRect.Size * 0.5f;
		return PrimaryClick( crosshair, HoveredMarker, HoveredOption );
	}

	bool PrimaryClick( Vector2 pointer, PipWireMarker marker, PipOption option )
	{
		if ( _picker is not null )
		{
			Host.PendingMidPipId = _picker.InsertAt( pointer );
			ClosePicker();
			_sinceRefresh = 1f;
			return true;
		}

		if ( _hoveredScrub.IsValid() && _hoveredScrub.Box.Rect.IsInside( pointer ) )
		{
			_draggedScrub = _hoveredScrub;
			_scrubWithCursor = InspectCursor.IsOpen;
			_lastCursorX = pointer.x;
			_draggedScrub.BeginDrag();
			return true;
		}

		if ( marker.IsValid() )
		{
			if ( marker.MidPip is null )
			{
				if ( !marker.CanEdit ) return true;
				_picker = new MidPipPicker( this, marker );
				AddClass( "choosing-midpip" );
			}
			else
			{
				Host.SelectMidPip( marker, inspect: true );
			}
			return true;
		}

		if ( !option.IsValid() ) return false;
		option.Activate();
		return true;
	}

	void UpdateScrubDrag( bool withCursor, Vector2 pointer )
	{
		if ( !IsScrubbing || withCursor != _scrubWithCursor || Host.SelectedMarker?.Style.Display == DisplayMode.None )
		{
			_draggedScrub = null;
			return;
		}

		if ( !withCursor && !Input.Down( "attack1" ) )
		{
			_draggedScrub.Commit();
			_draggedScrub = null;
			return;
		}

		var delta = withCursor ? pointer.x - _lastCursorX : Input.MouseDelta.x;
		_lastCursorX = pointer.x;
		var fine = Input.Keyboard.Down( "SHIFT" ) || Input.Keyboard.Down( "RSHIFT" );
		_draggedScrub.Drag( delta * ScaleFromScreen, fine );
	}

	bool SecondaryClick( PipWireMarker marker, PipOption option )
	{
		if ( _picker is not null )
		{
			ClosePicker();
			return true;
		}

		if ( marker.IsValid() )
		{
			if ( marker.MidPip is not null ) marker.RemoveMidPip();
			return true;
		}

		if ( option is PipWirePort socket ) ClearPort( socket );
		return option.IsValid();
	}

	void ClosePicker()
	{
		_picker.Delete( true );
		_picker = null;
		RemoveClass( "choosing-midpip" );
	}

	void RefreshSelectedWires()
	{
		foreach ( var (output, input) in _connections )
		{
			output.ConnectedToSelection = false;
			input.ConnectedToSelection = false;
		}

		_connections.Clear();
		_wireTargets.Clear();
		_selection.Clear();
		_selection.UnionWith( Host.SelectedObjects );
		if ( _selection.Count == 0 ) return;

		foreach ( var root in _selection.Where( x => x.IsValid() ).Select( x => x.Root ).Distinct() )
		{
			foreach ( var wire in SignalSystem.GetWires( root ) )
			{
				if ( wire.Source.Scene != this.Scene || wire.Target.Scene != this.Scene ) continue;
				var from = FindPipTarget( wire.Source.GameObject );
				var to = FindPipTarget( wire.Target.GameObject );
				// A single root can contain several independently selectable pips.
				if ( !_selection.Contains( from ) && !_selection.Contains( to ) ) continue;
				if ( !CanReveal( from ) || !CanReveal( to ) ) continue;

				var source = GetWirePip( from );
				var target = GetWirePip( to );
				var output = source.RevealPort( wire.Source, wire.OutputId, output: true );
				var input = target.RevealPort( wire.Target, wire.InputId, output: false );
				if ( output is null || input is null ) continue;

				output.ConnectedToSelection = true;
				input.ConnectedToSelection = true;
				_connections.Add( (output, input) );
				_wireTargets.Add( source );
				_wireTargets.Add( target );
			}
		}
	}

	GameObject FindPipTarget( GameObject target )
	{
		while ( !_pips.ContainsKey( target ) && !_selection.Contains( target ) && target.Parent.IsValid() && target.Parent != this.Scene
			&& target.NetworkMode != NetworkMode.Object && target.GetComponent<IPip>() is null )
		{
			target = target.Parent;
		}

		return target;
	}

	PipPanel GetWirePip( GameObject target )
	{
		if ( !_pips.TryGetValue( target, out var pip ) )
		{
			pip = new PipPanel( this, target );
			_pips.Add( target, pip );
		}

		if ( !pip.Nearby && !_wireTargets.Contains( pip ) )
			pip.RefreshAnchor( target.GetComponent<IPip>() as Component );
		return pip;
	}

	static bool CanReveal( GameObject target )
	{
		return !target.Tags.Has( "world" ) && !target.Tags.Has( "player" )
			&& ToolMode.AllowsSelection( target, Player.FindLocalPlayer()?.Network.Owner );
	}

	bool IsSelectedOutput( PipWirePort output )
	{
		return output.IsValid() && output.Port is SignalOutputDescription && output.Component.IsValid() && output.Component.Active
			&& output.Parent is PipPanel pip && pip.Target.IsValid() && Host.SelectedObjects.Contains( pip.Target );
	}

	bool IsVisibleOutput( PipWirePort output ) => IsSelectedOutput( output ) && _visible.Contains( (PipPanel)output.Parent );

	internal void BeginWire( PipWirePort output )
	{
		if ( !IsVisibleOutput( output ) ) return;
		_draggedOutput = output;
		_dragWithCursor = InspectCursor.IsOpen;
		_cursorReleased = false;
		_wireEnd = output.SocketPosition;
	}

	void FinishWire( PipOption option )
	{
		if ( IsVisibleOutput( _draggedOutput ) && _draggedOutput.Port is SignalOutputDescription output
			&& option is PipWirePort { Port: SignalInputDescription input } && input.Component.IsValid() && input.Component.Active
			&& output.Component.GameObject.Root != input.Component.GameObject.Root && SignalSystem.AreCompatible( output, input ) )
		{
			SignalSystem.CreateLink( output, input );
		}

		_draggedOutput = null;
	}

	void ClearPort( PipWirePort socket )
	{
		// Releasing primary after clearing an input mustn't reconnect the dragged wire.
		_draggedOutput = null;
		SignalSystem.ClearPort( socket.Component, socket.Port.Id, socket.Port is SignalOutputDescription );
		_sinceRefresh = 1f;
	}

	PipOption FindOption( Vector2 pixels )
	{
		var point = pixels * ScaleFromScreen;
		foreach ( var pip in _visible )
		{
			if ( pip.PreviewOnly ) continue;
			foreach ( var option in pip.Options )
			{
				if ( _draggedOutput is not null && option is not PipWirePort { Port: SignalInputDescription } ) continue;
				if ( option.Component.IsValid() && option.Component.Active && option.Bounds.Width > 0 && option.Bounds.IsInside( point ) )
					return option;
			}
		}

		return null;
	}

	PipPanel FindNearest( Vector2 pixels )
	{
		PipPanel nearest = null;
		var bestDistance = PickRadiusPixels * PickRadiusPixels;
		foreach ( var pip in _visible )
		{
			if ( pip.PreviewOnly || !pip.Target.IsValid() ) continue;
			var distance = (pip.Center * ScaleToScreen - pixels).LengthSquared;
			if ( distance > bestDistance ) continue;
			if ( distance == bestDistance && nearest is not null && pip.Target != HoveredTarget ) continue;

			nearest = pip;
			bestDistance = distance;
		}

		return nearest;
	}

	PipWireMarker FindMarker( Vector2 pixels )
	{
		PipWireMarker nearest = null;
		var distance = 14f * ScaleToScreen;
		foreach ( var wire in _wires.Values )
		{
			foreach ( var marker in wire.Markers )
			{
				if ( marker.Style.Display == DisplayMode.None ) continue;
				var d = pixels.Distance( marker.Center );
				if ( d > distance ) continue;
				distance = d;
				nearest = marker;
			}
		}
		return nearest;
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		e.StopPropagation();
		if ( Parent is not Inspector inspector ) return;
		_hoveredScrub = e.Target as PipFloatScrub;
		if ( _hoveredScrub is not null && e.MouseButton != MouseButtons.Left ) return;
		var marker = _draggedOutput is null ? FindMarker( MousePosition ) : null;
		var option = marker is null ? FindOption( MousePosition ) : null;
		if ( e.MouseButton == MouseButtons.Left && PrimaryClick( MousePosition, marker, option ) ) return;
		if ( e.MouseButton == MouseButtons.Right && SecondaryClick( marker, option ) ) return;

		var nearest = FindNearest( MousePosition );
		if ( nearest is not null ) nearest.Inspect( inspector, e.MouseButton );
		else if ( e.MouseButton == MouseButtons.Left ) inspector.SelectObject( null );
	}

	protected override void OnMouseUp( MousePanelEvent e )
	{
		if ( e.MouseButton == MouseButtons.Left && IsScrubbing && _scrubWithCursor )
		{
			_draggedScrub.Drag( (MousePosition.x - _lastCursorX) * ScaleFromScreen, e.HasShift );
			_draggedScrub.Commit();
			_draggedScrub = null;
			e.StopPropagation();
			return;
		}
		if ( e.MouseButton != MouseButtons.Left || _draggedOutput is null || !_dragWithCursor ) return;
		e.StopPropagation();
		// Mouse-up is delivered to the pressed output. Pick the input after this frame's hover events and layout.
		_cursorReleased = true;
	}

	protected override void OnMouseOver( MousePanelEvent e ) => _cursorPanel = e.Target;

	protected override void OnMouseOut( MousePanelEvent e )
	{
		if ( _cursorPanel == e.Target ) _cursorPanel = null;
	}

	void RefreshTargets( CameraComponent camera )
	{
		foreach ( var pip in _pips.Values ) pip.Nearby = false;
		_targets.Clear();
		var area = new Sphere( camera.WorldPosition, PipPanel.MaxDistance );
		var player = Player.FindLocalPlayer();
		if ( player.IsValid() )
		{
			foreach ( var hit in this.Scene.FindInPhysics( area ) )
			{
				if ( !hit.IsValid() || hit.Tags.Has( "player" ) ) continue;
				var root = Inspector.GetSelectableRoot( hit );
				if ( !root.IsValid() || root.Tags.Has( "player" ) || player.GameObject.IsDescendant( hit ) ) continue;

				_targets.TryAdd( root, null );
			}

			// A registered component can have no collider, or be a separately editable child.
			foreach ( var component in PipRegistry.GetVisible( this.Scene ) )
			{
				if ( component.WorldPosition.Distance( area.Center ) < area.Radius )
					_targets[component.GameObject] = component;
			}
		}

		foreach ( var (target, component) in _targets )
		{
			if ( !ToolMode.AllowsSelection( target, player.Network.Owner ) )
				continue;

			if ( !_pips.TryGetValue( target, out var pip ) )
			{
				pip = new PipPanel( this, target );
				_pips.Add( target, pip );
			}

			pip.RefreshAnchor( component );
			pip.Nearby = true;
		}
	}

	void Place( PipPanel pip, PipCallout callout, Vector2 viewport )
	{
		_occupied.Add( callout.Place( pip, viewport, _occupied ).Grow( 4f ) );
	}

	void PlaceInputs( PipPanel pip, Vector2 viewport )
	{
		var inputs = pip.Inputs;
		if ( inputs.Count == 0 ) return;

		// Move the whole column around obstructions so rows never trade places.
		var size = Vector2.Zero;
		for ( int i = 0; i < inputs.Count; i++ )
		{
			var row = inputs[i].Box.Rect.Size * ScaleFromScreen;
			size.x = MathF.Max( size.x, row.x );
			size.y += row.y;
		}
		size.y += (inputs.Count - 1) * PipCallout.RowGap;

		var step = inputs[0].Box.Rect.Height * ScaleFromScreen + PipCallout.RowGap;
		var column = PipCallout.FindBounds( pip, PipCallout.Placement.Left, size, step, viewport, _occupied, inputs[0].Anchor );
		var position = column.Position;
		for ( int i = 0; i < inputs.Count; i++ )
		{
			var input = inputs[i];
			var row = new Rect( position, input.Box.Rect.Size * ScaleFromScreen );
			input.PlaceAt( pip, row );
			input.SetClass( "connected", input.ConnectedToSelection );
			position.y += row.Height + PipCallout.RowGap;
		}
		_occupied.Add( column.Grow( 4f ) );
	}

	/// <summary>
	/// Draws the pip leaders and wire previews behind the controls.
	/// </summary>
	public override void OnDraw( Painter painter )
	{
		using var scope = painter.Scope();
		painter.Stroke = Stroke.Solid( Color.White.WithAlpha( 0.65f ), 1.25f * ScaleToScreen );

		foreach ( var pip in _visible )
		{
			if ( pip.ShowCaption ) DrawLeader( painter, pip, pip.Caption );
			foreach ( var option in pip.Options )
			{
				if ( option.Bounds.Width <= 0 ) continue;
				if ( option.Anchor is { } anchor && anchor.IsValid() && anchor.Bounds.Width > 0 )
				{
					var end = RoundedClosestPoint( option.Bounds, anchor.Bounds.Center );
					painter.Line( RoundedClosestPoint( anchor.Bounds, end ) * ScaleToScreen, end * ScaleToScreen );
				}
				else DrawLeader( painter, pip, option );
			}
		}

		// A decreasing dash offset moves the pattern from the first point toward the last.
		var offset = (float)(-RealTime.NowDouble * WireFlowSpeed % (WireDashLength + WireDashGap));
		var scale = ScaleToScreen;
		painter.Stroke = Stroke.Dashed( WireColor, 2f * scale, WireDashLength * scale, WireDashGap * scale, offset * scale ) with { Cap = Stroke.LineCap.Round };
		foreach ( var wire in _wires.Values ) wire.Draw( painter );
		if ( Host.SelectedMarker.IsValid() ) Host.SelectedMarker.DrawScrubLeader( painter );
		_picker?.DrawLeader( painter, WireColor );

		if ( _draggedOutput.IsValid() )
		{
			_preview.Update( _draggedOutput.SocketPosition, _wireEnd, _draggedOutput.SocketCenter, scale );
			_preview.Draw( painter );
		}
	}

	/// <summary>
	/// The point on a chip's rounded edge nearest to a point outside it. Chips have 12px corners, so the
	/// corner of their rect leaves a gap.
	/// </summary>
	static Vector2 RoundedClosestPoint( Rect rect, Vector2 point )
	{
		var radius = MathF.Min( 12f, MathF.Min( rect.Width, rect.Height ) * 0.5f );
		var inner = rect.Shrink( radius, radius );
		var core = inner.ClosestPoint( point );
		var away = point - core;
		return away.Length <= radius ? point : core + away.Normal * radius;
	}

	void DrawLeader( Painter painter, PipPanel pip, PipCallout callout )
	{
		var bounds = callout.Bounds;
		if ( bounds.Width <= 0 ) return;
		var end = bounds.ClosestPoint( pip.Center );
		var delta = end - pip.Center;
		if ( delta.Length <= pip.Radius ) return;

		var start = pip.Center + delta.Normal * pip.Radius;
		var reveal = callout.ComputedStyle?.Opacity ?? 0f;
		using var scope = painter.Scope();
		painter.Opacity *= reveal;
		painter.Line( start * ScaleToScreen, Vector2.Lerp( start, end, reveal ) * ScaleToScreen );
	}

	void SeparatePips( Vector2 viewport, float step )
	{
		// Only compare neighbours close enough horizontally to touch.
		_visible.Sort( ( a, b ) => (a.Center.x - a.Radius).CompareTo( b.Center.x - b.Radius ) );
		for ( int i = 0; i < _visible.Count; i++ )
		{
			var a = _visible[i];
			for ( int j = i + 1; j < _visible.Count; j++ )
			{
				var b = _visible[j];
				var delta = b.Center - a.Center;
				var spacing = a.Radius + b.Radius + PipGap;
				if ( delta.x >= spacing ) break;

				var distance = delta.Length;
				if ( distance >= spacing ) continue;

				// Even pips with exactly the same anchor need a stable direction to separate in.
				var direction = distance > 0.01f ? delta / distance : (a.TieBreaker - b.TieBreaker).Normal;
				var push = direction * ((spacing - distance) * 0.5f);
				a.Push -= push;
				b.Push += push;
			}
		}

		foreach ( var pip in _visible )
			pip.Move( viewport, step );
	}
}
