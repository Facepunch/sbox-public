internal sealed partial class SignalSystem
{
	readonly record struct PendingSignal( Component Source, SignalOutput Output, SignalConnection Connection, SignalEvent Value );

	// The sequence number keeps a pulse's press ahead of its release when both are due on the same tick.
	readonly PriorityQueue<PendingSignal, (double Due, long Sequence)> _delayed = new();
	long _sequence;
	bool _listeningForDelays;

	internal static void Emit( Component source, SignalOutput output, SignalEvent value, bool idle = false )
	{
		if ( !Networking.IsHost || output.Connections is null ) return;

		foreach ( var connection in output.Connections )
			EmitToWire( source, output, connection, value, idle );
	}

	static void EmitToWire( Component source, SignalOutput output, SignalConnection connection, SignalEvent value, bool idle )
	{
		if ( connection?.Target.IsValid() != true ) return;
		if ( !CanDrive( source, connection.Target ) )
		{
			// Losing access turns off what the wire already turned on
			if ( connection.SentActive ) SendRelease( source, output, connection );
			return;
		}

		var signal = value;
		var delay = 0d;
		if ( connection.MidPips is { Count: > 0 } midPips )
		{
			foreach ( var entry in midPips )
			{
				if ( entry.Value is not { } midPip ) continue;
				var seconds = midPip.Process( ref signal );
				if ( float.IsFinite( seconds ) && seconds > 0 ) delay += seconds;
			}
		}

		// An idle button can still drive a thruster continuously through an inverter.
		var active = IsActive( signal );
		if ( idle && !active && !connection.SentActive ) return;

		// Editing an inverter can change the wire's state while the button is held.
		if ( idle || (!signal.Pressed && !signal.Released) )
			signal = signal with { Pressed = signal.Down && !connection.SentDown, Released = !signal.Down && connection.SentDown };
		connection.SentDown = signal.Down;
		connection.SentActive = active;
		if ( delay > 0 || connection.LastDue > 0 )
		{
			source.Scene.GetSystem<SignalSystem>().Schedule( new( source, output, connection, signal ), delay );
		}
		else
		{
			DeliverWire( connection, signal );
		}
	}

	static void SendRelease( Component source, SignalOutput output, SignalConnection connection )
	{
		var release = new SignalEvent( 0f, false, false, connection.SentDown, null );
		connection.SentDown = false;
		connection.SentActive = false;
		if ( connection.LastDue > 0 )
			source.Scene.GetSystem<SignalSystem>().Schedule( new( source, output, connection, release ), 0 );
		else
			DeliverWire( connection, release );
	}

	// A wire only drives what its source's owner could change themselves
	internal static bool CanDrive( Component source, Component target )
	{
		var ownable = source.GameObject.Components.Get<Ownable>( FindMode.Enabled | FindMode.Disabled | FindMode.InSelf | FindMode.InAncestors );
		return ownable?.Owner is not { } owner || target.GameObject.HasAccess( owner );
	}

	void Schedule( PendingSignal pending, double delay )
	{
		if ( !_listeningForDelays )
		{
			Listen( Stage.StartFixedUpdate, 0, DeliverDelayedSignals, "DeliverDelayedSignals" );
			_listeningForDelays = true;
		}

		var due = Math.Max( pending.Connection.LastDue, Time.NowDouble + delay );
		pending.Connection.LastDue = due;
		pending.Connection.LastSequence = ++_sequence;
		_delayed.Enqueue( pending, (due, _sequence) );
	}

	void DeliverDelayedSignals()
	{
		while ( _delayed.TryPeek( out var pending, out var priority ) && priority.Due <= Time.NowDouble )
		{
			_delayed.Dequeue();
			var connection = pending.Connection;
			if ( priority.Sequence <= connection.IgnoreThroughSequence ) continue;
			if ( connection.LastSequence == priority.Sequence ) connection.LastDue = 0;
			// A release already in flight must still arrive if its source disappears.
			if ( !Networking.IsHost || !connection.Target.IsValid() ) continue;
			if ( pending.Output.Connections?.Contains( connection ) != true ) continue;
			// Access can change while a signal waits; a release, which only turns the target off, doesn't need it
			if ( IsActive( pending.Value ) && !(pending.Source.IsValid() && CanDrive( pending.Source, connection.Target )) ) continue;
			DeliverWire( connection, pending.Value );
		}
	}

	static bool IsActive( SignalEvent signal ) => signal.Down || !signal.Analog.AlmostEqual( 0f );

	static void DeliverWire( SignalConnection connection, SignalEvent signal )
	{
		if ( !TryResolveInput( connection, out var input, out var call ) ) return;
		connection.DeliveredDown = signal.Down;
		connection.DeliveredActive = IsActive( signal );
		Deliver( connection.Target, input, signal, call );
	}

	/// <summary>
	/// The input a wire feeds and the direct call to it, kept on the wire between deliveries. A hotload makes new
	/// ports for the type, which drops what was kept.
	/// </summary>
	static bool TryResolveInput( SignalConnection connection, out SignalPort input, out Delegate call )
	{
		var target = connection.Target;
		var ports = GetTypePorts( target );

		if ( ports is not null && ReferenceEquals( connection.ResolvedPorts, ports )
			&& ReferenceEquals( connection.ResolvedTarget, target ) && ReferenceEquals( connection.ResolvedInputId, connection.Input ) )
		{
			input = connection.ResolvedInput;
			call = connection.ResolvedCall;
			return true;
		}

		call = null;
		if ( !TryFindInput( target, connection.Input, out input ) ) return false;

		connection.ResolvedPorts = ports;
		connection.ResolvedTarget = target;
		connection.ResolvedInputId = connection.Input;
		connection.ResolvedInput = input;
		connection.ResolvedCall = call = input.Binding.CreateCall( target );
		return true;
	}

	static void PublishMidPipEdit( WireInfo wire, PropertyDescription property, SignalOutput port, SignalConnection connection )
	{
		// Samples queued under the old settings must not arrive after the edited wire takes effect.
		connection.IgnoreThroughSequence = connection.LastSequence;
		connection.LastDue = 0;
		connection.SentDown = connection.DeliveredDown;
		connection.SentActive = connection.DeliveredActive;
		var current = port.CurrentState( wire.Source );
		EmitToWire( wire.Source, port, connection, current, idle: true );
		port.PublishChanges( wire.Source, property );
	}

	static SignalConnection FindEditableWire( WireInfo wire, out PropertyDescription property, out SignalOutput port )
	{
		property = null;
		port = null;
		if ( !wire.Source.IsValid() || !wire.Target.IsValid() ) return null;
		if ( !wire.Source.GameObject.HasAccess( Rpc.Caller ) || !wire.Target.GameObject.HasAccess( Rpc.Caller ) ) return null;
		if ( !TryFindOutput( wire.Source, wire.OutputId, out var output ) ) return null;
		property = output.Property;
		port = property?.GetValue( wire.Source ) as SignalOutput;
		return FindConnection( port, wire.Target, wire.InputId );
	}

	[Rpc.Host]
	internal static void InsertMidPip( WireInfo wire, float position, string typeName, Guid id )
	{
		var connection = FindEditableWire( wire, out var property, out var port );
		if ( connection is null || id == Guid.Empty || !(position > 0 && position < 1) ) return;
		var midPips = connection.MidPips ??= [];
		if ( midPips.Any( entry => entry.Value?.Id == id ) ) return;
		midPips.RemoveAll( entry => entry.Value is null );
		var index = midPips.FindIndex( entry => entry.Value?.Position >= position );
		if ( index < 0 ) index = midPips.Count;

		// Only accept the midpoint of a current gap. Two players can click the same dot.
		var before = index > 0 ? midPips[index - 1].Value.Position : 0f;
		var after = index < midPips.Count ? midPips[index].Value.Position : 1f;
		if ( position <= before || position >= after || position != (before + after) * 0.5f ) return;

		var type = Game.TypeLibrary.GetType<MidPip>( typeName );
		if ( type is null || type.IsAbstract || type.IsGenericType ) return;
		var midPip = type.Create<MidPip>();
		midPip.Id = id;
		midPip.Position = position;
		midPips.Insert( index, new MidPipEntry( midPip ) );
		PublishMidPipEdit( wire, property, port, connection );
	}

	[Rpc.Host]
	internal static void RemoveMidPip( WireInfo wire, Guid id )
	{
		var connection = FindEditableWire( wire, out var property, out var port );
		if ( connection?.MidPips?.RemoveAll( entry => entry.Value?.Id == id ) > 0 )
			PublishMidPipEdit( wire, property, port, connection );
	}

	[Rpc.Host]
	internal static void SetMidPipProperty( WireInfo wire, Guid id, string propertyName, object value )
	{
		var connection = FindEditableWire( wire, out var outputProperty, out var port );
		var midPip = connection?.MidPips?.Find( entry => entry.Value?.Id == id ).Value;
		if ( midPip is null || value is null ) return;
		var property = Game.TypeLibrary.GetType( midPip.GetType() )?.GetProperty( propertyName );
		if ( property is not { CanWrite: true, IsStatic: false, ReadOnly: false } ) return;
		if ( !property.HasAttribute<PropertyAttribute>() || property.HasAttribute<HideAttribute>() ) return;
		if ( !value.GetType().IsAssignableTo( property.PropertyType ) ) return;

		property.SetValue( midPip, value );
		PublishMidPipEdit( wire, outputProperty, port, connection );
	}
}
