using Sandbox.UI;

namespace Sandbox;

/// <summary>
/// Places a label or control near its pip without covering other pips and callouts.
/// </summary>
internal class PipCallout : Panel
{
	internal enum Placement { Above, Below, Left, Right }
	internal virtual Placement Side => Placement.Above;
	internal const float Gap = 10f;
	internal const float RowGap = 6f;
	Vector2? _drawPosition;

	internal Rect Bounds { get; set; }
	internal Label Caption { get; }

	internal PipCallout( PipPanel pip, string style ) : base( pip )
	{
		AddClass( style );
		Caption = AddChild<Label>();
		Caption.Tokenize = false;
	}

	internal Rect Place( PipPanel pip, Vector2 viewport, List<Rect> occupied )
	{
		var size = Box.Rect.Size * ScaleFromScreen;
		var bounds = FindBounds( pip, Side, size, size.y + RowGap, viewport, occupied, (this as PipOption)?.Anchor );
		PlaceAt( pip, bounds );
		return bounds;
	}

	internal static Rect FindBounds( PipPanel pip, Placement side, Vector2 size, float rowHeight, Vector2 viewport, List<Rect> occupied, PipGroupOption anchor = null )
	{
		var center = pip.Center;
		var distance = pip.Radius + Gap;
		if ( anchor.IsValid() && anchor.Bounds.Width > 0 )
		{
			// Ports of a picked child come out of its chip, not the pip.
			center = anchor.Bounds.Center;
			distance = anchor.Bounds.Width * 0.5f + Gap;
		}

		var best = default( Rect );
		var bestScore = float.MaxValue;
		var maxPosition = Vector2.Max( Vector2.Zero, viewport - size );
		var x = side switch
		{
			Placement.Left => center.x - distance - size.x,
			Placement.Right => center.x + distance,
			_ => (center.x - size.x * 0.5f).Clamp( 0, maxPosition.x )
		};
		var minY = side == Placement.Below ? center.y + distance : 0f;
		var maxY = side == Placement.Above ? MathF.Max( 0f, center.y - distance - size.y ) : MathF.Max( minY, maxPosition.y );

		// Titles and controls search away from the pip. Ports can use rows on either side of its centerline.
		var sidePort = side is Placement.Left or Placement.Right;
		var slotCount = 1 + (int)MathF.Ceiling( (maxY - minY) / rowHeight ) * (sidePort ? 2 : 1);
		for ( int slot = 0; slot < slotCount; slot++ )
		{
			var row = slot % 2 == 0 ? slot / 2 : -(slot + 1) / 2;
			var y = side switch
			{
				Placement.Above => maxY - slot * rowHeight,
				Placement.Below => minY + slot * rowHeight,
				_ => center.y - size.y * 0.5f + row * rowHeight
			};
			var candidate = new Rect( new Vector2( x, y.Clamp( minY, maxY ) ), size );
			float score = 0;
			foreach ( var obstacle in occupied )
			{
				var overlap = Rect.Intersect( candidate, obstacle );
				if ( overlap.Width > 0 && overlap.Height > 0 )
					score += overlap.Width * overlap.Height;
			}

			if ( score >= bestScore ) continue;
			bestScore = score;
			best = candidate;
			if ( score == 0 ) break;
		}

		return best;
	}

	internal void PlaceAt( PipPanel pip, Rect bounds )
	{
		Bounds = bounds;
		var pixels = (bounds.Position - pip.Center) * ScaleToScreen + pip.Box.Rect.Center - Box.Rect.Position;
		if ( _drawPosition != pixels )
		{
			_drawPosition = pixels;
			PipPanel.TranslatePixels( this, pixels );
		}
	}
}

/// <summary>
/// An interactive callout for a member on a selected object's component.
/// </summary>
internal abstract class PipOption : PipCallout
{
	internal override Placement Side => Placement.Below;
	internal Component Component { get; }
	internal bool Discovered { get; set; }

	/// <summary>
	/// The child chip this option hangs off, when it belongs to a picked child.
	/// </summary>
	internal PipGroupOption Anchor
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			// Its old spot belongs to the old anchor - don't draw it there until it's placed again.
			Bounds = default;
		}
	}

	protected PipOption( PipPanel pip, Component component ) : base( pip, "pip-option" )
	{
		Component = component;
	}

	internal abstract void Activate();
}

/// <summary>
/// A switch that displays the current property value and sends clicks to the host.
/// </summary>
internal sealed class PipToggleOption : PipOption
{
	readonly Label _switch;
	internal PropertyDescription Property { get; }

	internal PipToggleOption( PipPanel pip, Component component, PropertyDescription property ) : base( pip, component )
	{
		Property = property;
		_switch = AddChild<IconPanel>( "toggle-icon" );
	}

	internal void UpdateValue()
	{
		if ( !Component.IsValid() || !Component.Active ) return;
		var enabled = (bool)Property.GetValue( Component );
		_switch.Text = enabled ? "toggle_on" : "toggle_off";
		SetClass( "on", enabled );
	}

	internal override void Activate()
	{
		if ( Component.IsValid() && Component.Active )
			GameManager.TogglePipProperty( Component, Property.Name );
	}
}

/// <summary>
/// Picks which child object's ports a crowded pip shows.
/// </summary>
internal sealed class PipGroupOption : PipOption
{
	internal GameObject Group { get; }

	internal PipGroupOption( PipPanel pip, Component component, GameObject group ) : base( pip, component )
	{
		Group = group;
		AddClass( "group" );
	}

	internal override void Activate()
	{
		if ( Parent is PipPanel pip ) pip.SelectGroup( Group );
	}
}

/// <summary>
/// A wire socket beside its pip. Outputs start a drag and inputs receive the drop.
/// </summary>
internal sealed class PipWirePort : PipOption
{
	readonly PipWireSocket _socket;
	internal List<SignalSystem.WireInfo> Wires { get; }
	internal SignalPortDescription Port { get; set; }
	internal bool ConnectedToSelection { get; set; }
	internal override Placement Side => Port is SignalOutputDescription ? Placement.Right : Placement.Left;
	internal Vector2 SocketCenter => Bounds.Position * ScaleToScreen + (_socket.Box.Rect.Center - Box.Rect.Position);
	internal Vector2 SocketPosition => SocketCenter + _socket.RimOffset( 0, 1 );

	internal PipWirePort( PipPanel pip, SignalPortDescription port ) : base( pip, port.Component )
	{
		Port = port;
		var output = port is SignalOutputDescription;
		AddClass( output ? "wire-output" : "wire-input" );
		if ( output ) Wires = [];
		_socket = new PipWireSocket( this );
		_socket.AddClass( "wire-socket" );
	}

	internal void RefreshWires()
	{
		if ( Port is not SignalOutputDescription output ) return;
		SignalSystem.GetOutgoingWires( output, Wires );
	}

	internal Vector2 WireStart( int index ) => SocketCenter + _socket.RimOffset( index, Wires.Count );

	internal int FindWire( SignalInputDescription input )
	{
		for ( int i = 0; i < Wires.Count; i++ )
		{
			var wire = Wires[i];
			if ( wire.Target == input.Component && wire.InputId == input.Id ) return i;
		}

		return -1;
	}

	internal override void Activate()
	{
		if ( Port is SignalOutputDescription && Parent?.Parent is PipOverlay overlay )
			overlay.BeginWire( this );
	}
}

/// <summary>
/// Draws a full-height socket with connection markers along its exposed edge.
/// </summary>
internal sealed class PipWireSocket( PipWirePort port ) : Panel( port )
{
	// The socket is 33 by 20. The points along the nose also anchor outgoing wires.
	static readonly Vector2[] Outline =
	[
		new( 0, 0 ), new( 24, 0 ), new( 26, 0.4f ), new( 28, 2.3f ),
		new( 31.7f, 7.3f ), new( 32.7f, 8.8f ), new( 33, 10 ), new( 32.7f, 11.2f ),
		new( 31.7f, 12.7f ), new( 28, 17.7f ), new( 26, 19.6f ), new( 24, 20 ), new( 0, 20 )
	];

	static readonly Vector2 SocketCenter = new( 16.5f, 10 );
	bool IsOutput => port.Port is SignalOutputDescription;

	internal Vector2 RimOffset( int index, int count )
	{
		return (RimPoint( index, count ) - SocketCenter) * (Box.Rect.Height / 20f);
	}

	Vector2 RimPoint( int index, int count )
	{
		if ( !IsOutput ) return new Vector2( 0, 10 );
		if ( count <= 1 ) return new Vector2( 33, 10 );

		// Spread multiple wires over the nose, leaving room at the corners for their dots.
		float y = 2f + 16f * index / (count - 1);
		for ( int i = 2; i < Outline.Length - 1; i++ )
		{
			var from = Outline[i - 1];
			var to = Outline[i];
			if ( y <= to.y )
				return Vector2.Lerp( from, to, (y - from.y) / (to.y - from.y) );
		}

		return Outline[^2];
	}

	/// <summary>
	/// Draws the blue socket and the white glyph for the signal it sends or reads.
	/// </summary>
	public override void OnDraw( Painter painter )
	{
		using var scope = painter.Scope();
		painter.Translate( painter.Bounds.Position );
		painter.Scale( painter.Bounds.Height / 20f );
		var count = IsOutput ? port.Wires.Count : port.HasClass( "connected" ) ? 1 : 0;
		var markerRadius = MathF.Min( 3.2f, 8f / Math.Max( 1, count - 1 ) );
		for ( int i = 0; i < count; i++ )
		{
			var marker = RimPoint( i, count );
			painter.Fill = PipOverlay.WireColor;
			painter.Circle( marker, markerRadius );
			painter.Fill = Color.White;
			painter.Circle( marker, markerRadius * 0.65f );
		}

		painter.Fill = PipOverlay.WireColor;
		painter.Polygon( Outline );

		switch ( port.Port.ValueKind )
		{
			case SignalValueKind.Pulse:
				painter.Fill = Color.White;
				painter.Polygon( [new( 12, 3 ), new( 18, 3 ), new( 14, 9 ), new( 17, 9 ), new( 8, 17 ), new( 11, 11 ), new( 8, 11 )] );
				break;
			case SignalValueKind.Bool:
				painter.Stroke = Stroke.Solid( Color.White, 1.8f );
				painter.Line( [new( 7, 12.5f ), new( 12, 12.5f ), new( 12, 7.5f ), new( 17, 7.5f )] );
				break;
			case SignalValueKind.Analog:
				painter.Stroke = Stroke.Solid( Color.White, 1.8f ) with { Cap = Stroke.LineCap.Round };
				painter.Bezier( new( 6, 10 ), new( 10, -2 ), new( 14, 22 ), new( 18, 10 ) );
				break;
		}
	}
}
