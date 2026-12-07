/// <summary>
/// An output port that players can wire to inputs on other entities. Call whichever
/// <c>Emit</c> overload matches what you have — the receiving end converts as needed.
/// State providers should emit every tick while active; this keeps continuous inputs push-driven.
/// Only does anything on the host.
///
/// Credit follows automatically: whoever last pressed or signaled this component is
/// passed along with the emit. Pass an instigator explicitly only to override that.
/// </summary>
public sealed partial class SignalOutput
{
	/// <summary>
	/// The wires that carry this output to other components.
	/// </summary>
	[Property]
	public List<SignalConnection> Connections { get; set; } = new();

	private bool _lastDown;
	private float _lastAnalog;

	internal SignalEvent CurrentState( Component source ) => new( _lastAnalog, _lastDown, false, false, SignalSystem.InstigatorFor( source ) );

	internal void PublishChanges( Component source, PropertyDescription property )
	{
		if ( property.CanWrite && property.HasAttribute<SyncAttribute>() )
		{
			// Sync tracks assignments. Keep the same connections so signals already in flight
			// can still tell whether their wire has been disconnected.
			property.SetValue( source, new SignalOutput
			{
				Connections = Connections,
				_lastDown = _lastDown,
				_lastAnalog = _lastAnalog
			} );
		}
		else
		{
			source.GameObject.Network?.Refresh();
		}
	}

	/// <summary>
	/// Fire a one-shot pulse — "something happened once".
	/// </summary>
	public void Emit( Component source, Player instigator = null )
	{
		instigator ??= SignalSystem.InstigatorFor( source );
		SignalSystem.Emit( source, this, new SignalEvent( 1f, true, true, false, instigator ) );
		SignalSystem.Emit( source, this, new SignalEvent( 0f, false, false, true, instigator ) );
		_lastDown = false;
		_lastAnalog = 0f;
	}

	/// <summary>
	/// Emit an on/off state.
	/// </summary>
	public void Emit( Component source, bool value, Player instigator = null )
	{
		var idle = !value && !_lastDown;
		var pressed = value && !_lastDown;
		var released = !value && _lastDown;
		_lastDown = value;
		_lastAnalog = value ? 1f : 0f;

		instigator ??= SignalSystem.InstigatorFor( source );
		SignalSystem.Emit( source, this, new SignalEvent( _lastAnalog, value, pressed, released, instigator ), idle );
	}

	/// <summary>
	/// Emit a number. Values above 0.5 count as "on".
	/// </summary>
	public void Emit( Component source, float value, Player instigator = null )
	{
		var idle = value.AlmostEqual( 0f ) && _lastAnalog.AlmostEqual( 0f );
		var down = value > 0.5f;
		var pressed = down && !_lastDown;
		var released = !down && _lastDown;
		_lastDown = down;
		_lastAnalog = value;

		instigator ??= SignalSystem.InstigatorFor( source );
		SignalSystem.Emit( source, this, new SignalEvent( value, down, pressed, released, instigator ), idle );
	}
}
