using Sandbox.UI;

namespace Sandbox;

/// <summary>
/// The same sampled curve positions the dashes, MidPips and insertion dots.
/// </summary>
internal sealed class PipWireCurve
{
	readonly Vector2[] _points = new Vector2[49];
	readonly float[] _lengths = new float[49];

	(Vector2 Start, Vector2 End, Vector2 Socket, float Scale) _geometry;

	internal void Update( Vector2 start, Vector2 end, Vector2 socket, float scale )
	{
		var geometry = (start, end, socket, scale);
		if ( _geometry == geometry ) return;
		_geometry = geometry;

		var delta = end - start;
		var reach = MathF.Min( delta.Length * 0.4f, 180f * scale );
		var outward = (start - socket).Normal;
		var exit = start + outward * reach;
		var entry = end - new Vector2( reach, 0 );
		var clearance = MathF.Max( 0, MathF.Min( -delta.x * 0.5f, 64f * scale ) - MathF.Abs( delta.y ) * 0.25f );
		if ( outward.y < 0 || outward.y == 0 && start.y >= 80f * scale ) clearance = -clearance;

		_points[0] = start;
		for ( int i = 1; i < _points.Length; i++ )
		{
			var t = (float)i / (_points.Length - 1);
			// Bow returning wires away from the sockets, tapering to zero slope at each end.
			var bow = 4f * t * (1f - t);
			var weight = bow * bow;
			var offset = clearance * weight / (0.25f + 0.75f * weight);
			_points[i] = Vector2.CubicBezier( start, end, exit, entry, t ) + new Vector2( 0, offset );
			_lengths[i] = _lengths[i - 1] + _points[i].Distance( _points[i - 1] );
		}
	}

	internal Vector2 PointAt( float fraction )
	{
		var distance = _lengths[^1] * fraction;
		for ( int i = 1; i < _points.Length; i++ )
		{
			if ( _lengths[i] <= distance ) continue;
			var t = (distance - _lengths[i - 1]) / (_lengths[i] - _lengths[i - 1]);
			return Vector2.Lerp( _points[i - 1], _points[i], t );
		}

		return _points[^1];
	}

	internal void Draw( Painter painter ) => painter.Line( _points );
}

/// <summary>
/// The controls on one visible wire. A dot halfway between each pair of neighbours opens its insertion menu.
/// </summary>
internal sealed class PipSignalWire( PipOverlay overlay, PipWirePort output, PipWirePort input )
{
	readonly PipWireCurve _curve = new();
	readonly Dictionary<float, PipWireMarker> _markers = [];
	readonly SignalSystem.WireInfo _wire = new( output.Component, output.Port.Id, input.Component, input.Port.Id );
	int _index;
	bool _visible;

	internal Dictionary<float, PipWireMarker>.ValueCollection Markers => _markers.Values;

	internal void Refresh( int index )
	{
		_index = index;
		foreach ( var marker in Markers ) marker.Used = false;

		var port = ((SignalOutputDescription)output.Port).Port;
		if ( SignalSystem.FindConnection( port, input.Component, input.Port.Id ) is { } connection )
		{
			var previous = 0f;
			if ( connection.MidPips is { } midPips )
			{
				foreach ( var entry in midPips )
				{
					if ( entry.Value is not { } midPip ) continue;
					AddDot( previous, midPip.Position );
					SetMarker( midPip.Position, midPip );
					previous = midPip.Position;
				}
			}
			AddDot( previous, 1f );
		}

		foreach ( var (position, marker) in _markers )
		{
			if ( marker.Used ) continue;
			marker.Delete( true );
			_markers.Remove( position );
		}
	}

	void AddDot( float before, float after )
	{
		var midpoint = (before + after) * 0.5f;
		if ( midpoint > before && midpoint < after ) SetMarker( midpoint, null );
	}

	void SetMarker( float position, MidPip midPip )
	{
		if ( !_markers.TryGetValue( position, out var marker ) )
			_markers[position] = marker = new PipWireMarker( overlay, _wire, position );
		marker.SetMidPip( midPip, overlay.Host );
		marker.Used = true;
	}

	internal void Update()
	{
		_visible = output.IsValid() && input.IsValid() && output.Bounds.Width > 0 && input.Bounds.Width > 0;
		if ( _visible )
			_curve.Update( output.WireStart( _index ), input.SocketPosition, output.SocketCenter, overlay.ScaleToScreen );

		foreach ( var marker in Markers )
		{
			marker.Style.Display = _visible ? DisplayMode.Flex : DisplayMode.None;
			if ( _visible ) marker.Place( _curve.PointAt( marker.Fraction ) );
		}
	}

	internal void Draw( Painter painter )
	{
		if ( !_visible ) return;

		using var scope = painter.Scope();
		painter.Opacity *= MathF.Min( input.ComputedStyle?.Opacity ?? 0f, output.ComputedStyle?.Opacity ?? 0f );
		_curve.Draw( painter );
	}

	internal void Delete()
	{
		foreach ( var marker in Markers ) marker.Delete( true );
	}
}

/// <summary>
/// A clickable insertion point or MidPip on the wire.
/// </summary>
internal sealed class PipWireMarker : Panel
{
	readonly SignalSystem.WireInfo _wire;
	readonly IconPanel _icon;
	List<SerializedProperty> _properties;
	Panel _scrubs;
	Guid _requestedId;
	internal bool CanEdit => _wire.Source.IsValid() && _wire.Target.IsValid() && _wire.Source.GameObject.HasAccess( Connection.Local ) && _wire.Target.GameObject.HasAccess( Connection.Local );
	internal bool Used { get; set; }
	internal float Fraction { get; }
	internal Vector2 Center { get; private set; }
	internal MidPip MidPip { get; private set; }
	internal string Title { get; private set; }

	internal PipWireMarker( PipOverlay overlay, SignalSystem.WireInfo wire, float fraction ) : base( overlay )
	{
		_wire = wire;
		Fraction = fraction;
		AddClass( "wire-marker" );
		_icon = AddChild<IconPanel>( "marker-icon" );
	}

	internal void SetMidPip( MidPip midPip, SpawnMenuHost host )
	{
		if ( MidPip == midPip ) return;
		var sameNode = midPip is not null && MidPip?.Id == midPip.Id;
		// Replication replaces the whole output. Keep the active drag bound until mouse-up.
		if ( sameNode && host.SelectedMarker == this && host.IsScrubbing ) return;

		MidPip = midPip;
		_properties = null;
		var type = midPip is null ? null : Game.TypeLibrary.GetType( midPip.GetType() );
		Title = type?.Title;
		_icon.Text = type?.Icon ?? "";
		SetClass( "midpip", midPip is not null );
		if ( midPip is not null && midPip.Id == _requestedId && host.PendingMidPipId == _requestedId )
		{
			host.SelectMidPip( this );
			return;
		}

		if ( host.SelectedMarker != this ) return;
		if ( !sameNode )
		{
			host.SelectedMarker = null;
		}
		else
		{
			SetSelected( true );
		}
	}

	internal void SetSelected( bool selected )
	{
		SetClass( "selected", selected );
		_scrubs?.Delete( true );
		_scrubs = null;
		if ( !selected || MidPip is null ) return;

		foreach ( var property in GetProperties() )
		{
			if ( !PipFloatScrub.CanEdit( property ) ) continue;
			_scrubs ??= AddChild<Panel>( "midpip-scrubs" );
			_ = new PipFloatScrub( _scrubs, property );
		}
	}

	internal bool HasScrubs => _scrubs is not null;

	internal PipFloatScrub UpdateScrubs( Vector2 pointer, Vector2 viewport, bool canPick, PipFloatScrub dragging )
	{
		if ( _scrubs is null || Style.Display == DisplayMode.None ) return null;
		var size = _scrubs.Box.Rect.Size * ScaleFromScreen;
		var center = Center * ScaleFromScreen;
		var left = (center.x - size.x * 0.5f).Clamp( 0f, MathF.Max( 0f, viewport.x - size.x ) );
		_scrubs.Style.Left = left - center.x + 14f;
		_scrubs.Style.Top = center.y >= size.y + 21f ? -7f - size.y : 35f;

		PipFloatScrub hovered = null;
		foreach ( PipFloatScrub scrub in _scrubs.Children )
		{
			if ( scrub != dragging ) scrub.RefreshValue();
			if ( canPick && scrub.Box.Rect.IsInside( pointer ) ) hovered = scrub;
			scrub.SetClass( "aimed", scrub == (dragging ?? hovered) );
		}
		return hovered;
	}

	internal void DrawScrubLeader( Painter painter )
	{
		if ( _scrubs is null || Style.Display == DisplayMode.None || _scrubs.Box.Rect.Width <= 0 ) return;
		using var scope = painter.Scope();
		Color color = new Color32( 147, 216, 233 );
		painter.Stroke = Stroke.Solid( color, ScaleToScreen );
		painter.Line( Center, _scrubs.Box.Rect.ClosestPoint( Center ) );
	}

	internal void Place( Vector2 center )
	{
		Center = center;
		Style.Left = center.x * ScaleFromScreen - 14f;
		Style.Top = center.y * ScaleFromScreen - 14f;
	}

	internal Guid InsertMidPip( TypeDescription type )
	{
		_requestedId = Guid.NewGuid();
		SignalSystem.InsertMidPip( _wire, Fraction, type.ClassName, _requestedId );
		return _requestedId;
	}

	internal List<SerializedProperty> GetProperties()
	{
		if ( _properties is not null ) return _properties;
		var id = MidPip.Id;
		return _properties = Game.TypeLibrary.GetSerializedObject( MidPip )
			.Where( p => p.HasAttribute<PropertyAttribute>() && !p.HasAttribute<HideAttribute>() )
			.Select( p => (SerializedProperty)new MidPipProperty( p, this, id ) ).ToList();
	}

	// Both editors read the replicated value. Only the host changes it.
	sealed class MidPipProperty( SerializedProperty property, PipWireMarker marker, Guid id ) : SerializedProperty.Proxy
	{
		protected override SerializedProperty ProxyTarget => property;

		/// <summary>
		/// Requests an edit to the same MidPip that supplied this property.
		/// </summary>
		public override void SetValue<T>( T value )
		{
			if ( marker.CanEdit && property.IsEditable )
				SignalSystem.SetMidPipProperty( marker._wire, id, Name, value );
		}
	}

	internal void RemoveMidPip()
	{
		if ( CanEdit && MidPip is not null ) SignalSystem.RemoveMidPip( _wire, MidPip.Id );
	}
}
