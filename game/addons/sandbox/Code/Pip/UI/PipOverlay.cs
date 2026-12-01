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
	static readonly Color WireColor = new Color32( 105, 213, 255 );
	readonly SpawnMenuHost _host;
	readonly Dictionary<GameObject, PipPanel> _pips = [];
	readonly Dictionary<GameObject, Component> _targets = [];
	readonly List<PipPanel> _visible = [];
	readonly List<Rect> _occupied = [];
	readonly HashSet<GameObject> _selection = [];
	readonly HashSet<PipPanel> _wireTargets = [];
	readonly HashSet<(PipWirePort Output, PipWirePort Input)> _connections = [];
	readonly List<(PipWirePort Output, int Wire, PipWirePort Input)> _wireEnds = [];
	TimeSince _sinceRefresh = 1f;
	PipWirePort _draggedOutput;
	bool _dragWithCursor;
	bool _cursorReleased;
	Panel _cursorPanel;
	Vector2 _wireEnd;

	internal GameObject HoveredTarget { get; private set; }
	internal PipOption HoveredOption { get; private set; }
	internal bool HasPip( GameObject target ) => _pips.ContainsKey( target );

	internal PipOverlay( SpawnMenuHost host ) : base( host.Panel )
	{
		_host = host;
		AddClass( "pip-overlay" );
	}

	internal void UpdatePips( ContextMenuHost context )
	{
		var camera = Scene.Camera;
		var refresh = _sinceRefresh > 0.2f;
		if ( refresh )
		{
			RefreshTargets( camera );
			_sinceRefresh = 0;
		}

		var refreshWires = refresh || !_selection.SetEquals( _host.SelectedObjects );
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
			foreach ( var control in pip.Options )
			{
				if ( control is PipWirePort { Port: SignalInputDescription } ) continue;
				Place( pip, control, viewport );
			}
		}

		foreach ( var pip in _visible )
		{
			foreach ( var control in pip.Options )
			{
				if ( control is not PipWirePort { Port: SignalInputDescription } port ) continue;
				Place( pip, port, viewport );
				port.SetClass( "connected", port.ConnectedToSelection );
			}
		}

		if ( refreshWires )
		{
			_wireEnds.Clear();
			foreach ( var (output, input) in _connections )
			{
				var index = output.FindWire( (SignalInputDescription)input.Port );
				if ( index >= 0 ) _wireEnds.Add( (output, index, input) );
			}
		}

		var option = canPick ? FindOption( pointer ) : null;
		if ( option != HoveredOption )
		{
			if ( HoveredOption.IsValid() ) HoveredOption.RemoveClass( "aimed" );
			option?.AddClass( "aimed" );
			HoveredOption = option;
		}

		var hovered = option?.Parent as PipPanel ?? (canPick ? FindNearest( pointer ) : null);
		HoveredTarget = hovered?.Target;
		foreach ( var pip in _visible )
		{
			pip.SetPipState( pip == hovered, _selection.Contains( pip.Target ), _wireTargets.Contains( pip ) );
			if ( pip.ShowCaption ) Place( pip, pip.Caption, viewport );
		}

		if ( context is null && option is PipWirePort socket && Input.Pressed( "attack2" ) )
			ClearPort( socket );

		if ( _draggedOutput.IsValid() )
		{
			_wireEnd = option is PipWirePort input ? input.SocketPosition : pointer;
			if ( _dragWithCursor ? _cursorReleased : !Input.Down( "attack1" ) )
				FinishWire( option );
		}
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
		_selection.UnionWith( _host.SelectedObjects );
		if ( _selection.Count == 0 ) return;

		foreach ( var root in _selection.Where( x => x.IsValid() ).Select( x => x.Root ).Distinct() )
		{
			foreach ( var wire in SignalSystem.GetWires( root ) )
			{
				if ( wire.Source.Scene != Scene || wire.Target.Scene != Scene ) continue;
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
		while ( !_pips.ContainsKey( target ) && !_selection.Contains( target ) && target.Parent.IsValid() && target.Parent != Scene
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
			&& output.Parent is PipPanel pip && pip.Target.IsValid() && _host.SelectedObjects.Contains( pip.Target );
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

	protected override void OnMouseDown( MousePanelEvent e )
	{
		e.StopPropagation();
		if ( Parent is not Inspector inspector ) return;
		if ( FindOption( MousePosition ) is { } option )
		{
			if ( e.MouseButton == MouseButtons.Left )
			{
				option.Activate();
			}
			else if ( e.MouseButton == MouseButtons.Right && option is PipWirePort socket )
			{
				ClearPort( socket );
			}
			return;
		}

		FindNearest( MousePosition )?.Inspect( inspector, e.MouseButton );
	}

	protected override void OnMouseUp( MousePanelEvent e )
	{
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
			foreach ( var hit in Scene.FindInPhysics( area ) )
			{
				if ( !hit.IsValid() || hit.Tags.Has( "player" ) ) continue;
				var root = Inspector.GetSelectableRoot( hit );
				if ( !root.IsValid() || root.Tags.Has( "player" ) || player.GameObject.IsDescendant( hit ) ) continue;

				_targets.TryAdd( root, null );
			}

			// A registered component can have no collider, or be a separately editable child.
			foreach ( var component in PipRegistry.GetVisible( Scene ) )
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

	/// <summary>
	/// Draws the pip leaders and wire previews behind the controls.
	/// </summary>
	public override void OnDraw( Painter painter )
	{
		using var scope = painter.Scope();
		painter.Stroke = Stroke.Solid( Color.White.WithAlpha( 0.65f ), 1.25f * ScaleToScreen );

		foreach ( var pip in _visible )
		{
			if ( pip.ShowCaption ) DrawLeader( painter, pip, pip.Caption.Bounds );
			foreach ( var option in pip.Options )
				DrawLeader( painter, pip, option.Bounds );
		}

		// A decreasing dash offset moves the pattern from the first point toward the last.
		var offset = (float)(-RealTime.NowDouble * WireFlowSpeed % (WireDashLength + WireDashGap));
		var scale = ScaleToScreen;
		painter.Stroke = Stroke.Dashed( WireColor, 2f * scale, WireDashLength * scale, WireDashGap * scale, offset * scale ) with { Cap = Stroke.LineCap.Round };
		foreach ( var (output, wire, input) in _wireEnds )
		{
			if ( output.IsValid() && input.IsValid() && output.Bounds.Width > 0 && input.Bounds.Width > 0 )
				DrawWire( painter, output, output.WireStart( wire ), input.SocketPosition );
		}

		if ( _draggedOutput.IsValid() )
		{
			DrawWire( painter, _draggedOutput, _draggedOutput.SocketPosition, _wireEnd );
		}
	}

	void DrawWire( Painter painter, PipWirePort output, Vector2 start, Vector2 end )
	{
		var delta = end - start;
		var distance = delta.Length;
		if ( distance < 1f ) return;

		var reach = MathF.Min( distance * 0.4f, 180f * ScaleToScreen );
		var outward = (start - output.SocketCenter).Normal;
		var exit = start + outward * reach;
		var entry = end - new Vector2( reach, 0 );
		var clearance = MathF.Min( -delta.x * 0.5f, 64f * ScaleToScreen ) - MathF.Abs( delta.y ) * 0.25f;
		if ( clearance <= 0 )
		{
			painter.Bezier( start, exit, entry, end );
			return;
		}

		// Bow the middle of a returning wire so it can turn around without folding onto itself.
		// The bow tapers to zero slope at each socket, preserving both attachment directions.
		if ( outward.y < 0 || outward.y == 0 && start.y >= 80f * ScaleToScreen ) clearance = -clearance;
		Span<Vector2> points = stackalloc Vector2[49];
		for ( int i = 0; i < points.Length; i++ )
		{
			var t = (float)i / (points.Length - 1);
			var bow = 4f * t * (1f - t);
			var weight = bow * bow;
			var offset = clearance * weight / (0.25f + 0.75f * weight);
			points[i] = Vector2.CubicBezier( start, end, exit, entry, t ) + new Vector2( 0, offset );
		}

		painter.Line( points );
	}

	void DrawLeader( Painter painter, PipPanel pip, Rect bounds )
	{
		if ( bounds.Width <= 0 ) return;
		var end = bounds.ClosestPoint( pip.Center );
		var delta = end - pip.Center;
		if ( delta.Length <= pip.Radius ) return;

		var start = pip.Center + delta.Normal * pip.Radius;
		painter.Line( start * ScaleToScreen, end * ScaleToScreen );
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
