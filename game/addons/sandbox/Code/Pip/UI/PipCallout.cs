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

	internal Rect Bounds { get; private set; }
	internal Label Caption { get; }

	internal PipCallout( PipPanel pip, string style ) : base( pip )
	{
		AddClass( style );
		Caption = AddChild<Label>();
		Caption.Tokenize = false;
	}

	internal Rect Place( PipPanel pip, Vector2 viewport, List<Rect> occupied )
	{
		var center = pip.Center;
		var size = Box.Rect.Size * ScaleFromScreen;
		var best = default( Rect );
		var bestScore = float.MaxValue;
		var maxPosition = Vector2.Max( Vector2.Zero, viewport - size );
		var distance = pip.Radius + Gap;
		var rowHeight = size.y + RowGap;
		var x = Side switch
		{
			Placement.Left => center.x - distance - size.x,
			Placement.Right => center.x + distance,
			_ => (center.x - size.x * 0.5f).Clamp( 0, maxPosition.x )
		};
		var minY = Side == Placement.Below ? center.y + distance : 0f;
		var maxY = Side == Placement.Above ? MathF.Max( 0f, center.y - distance - size.y ) : MathF.Max( minY, maxPosition.y );

		// Titles and controls search away from the pip. Ports can use rows on either side of its centerline.
		var sidePort = Side is Placement.Left or Placement.Right;
		var slotCount = 1 + (int)MathF.Ceiling( (maxY - minY) / rowHeight ) * (sidePort ? 2 : 1);
		for ( int slot = 0; slot < slotCount; slot++ )
		{
			var row = slot % 2 == 0 ? slot / 2 : -(slot + 1) / 2;
			var y = Side switch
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

		Bounds = best;
		var pixels = (Bounds.Position - center) * ScaleToScreen + pip.Box.Rect.Center - Box.Rect.Position;
		if ( _drawPosition != pixels )
		{
			_drawPosition = pixels;
			PipPanel.TranslatePixels( this, pixels );
		}

		return Bounds;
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
		if ( !output ) SetChildIndex( _socket, 0 );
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
	static readonly Color OutputColor = new Color32( 36, 166, 220 );
	static readonly Color InputColor = new Color32( 255, 189, 100 );
	bool IsOutput => port.Port is SignalOutputDescription;
	float Radius => Box.Rect.Width * 0.5f;

	internal Vector2 RimOffset( int index, int count )
	{
		if ( !IsOutput ) return new Vector2( -Radius, 0 );
		var angle = count <= 1 ? 0f : MathF.PI * ((float)index / (count - 1) - 0.5f);
		return new Vector2( MathF.Cos( angle ), MathF.Sin( angle ) ) * Radius;
	}

	/// <summary>
	/// Paints the rim markers behind the socket and a direction chevron on outputs.
	/// </summary>
	public override void OnDraw( Painter painter )
	{
		using var scope = painter.Scope();
		var center = painter.Bounds.Center;
		var color = IsOutput ? OutputColor : InputColor;
		var count = IsOutput ? port.Wires.Count : port.HasClass( "connected" ) ? 1 : 0;
		var markerRadius = MathF.Min( Radius * 0.32f, MathF.PI * Radius / (2 * Math.Max( 1, count )) );
		for ( int i = 0; i < count; i++ )
		{
			var marker = center + RimOffset( i, count );
			painter.Fill = color;
			painter.Circle( marker, markerRadius );
			painter.Fill = Color.White;
			painter.Circle( marker, markerRadius * 0.65f );
		}

		painter.Fill = color;
		painter.Circle( center, Radius );
		if ( !IsOutput ) return;

		painter.Stroke = Stroke.Solid( Color.White, 1.8f * ScaleToScreen ) with { Cap = Stroke.LineCap.Round };
		painter.Line( [center + new Vector2( -0.18f, -0.42f ) * Radius, center + new Vector2( 0.32f, 0 ) * Radius, center + new Vector2( -0.18f, 0.42f ) * Radius] );
	}
}
