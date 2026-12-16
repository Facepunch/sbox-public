internal readonly record struct SignalInputContext( PropertyDescription Property, SignalInputAttribute Attribute );

/// <summary>
/// What actually runs when a signal arrives at an input.
/// </summary>
internal readonly record struct SignalInputBinding(
	MethodDescription Method,
	PropertyDescription Property,
	SignalInputKind Kind,
	Action<Component, SignalEvent> Custom = null )
{
	internal SignalValueKind? ValueKind => Kind switch
	{
		SignalInputKind.TriggerMethod => SignalValueKind.Pulse,
		SignalInputKind.BoolMethod or SignalInputKind.BoolProperty => SignalValueKind.Bool,
		SignalInputKind.FloatMethod or SignalInputKind.FloatProperty => SignalValueKind.Analog,
		_ => null
	};

	// Property setters take an object. These save boxing a bool for every delivery.
	static readonly object BoxedTrue = true;
	static readonly object BoxedFalse = false;

	/// <summary>
	/// A direct call to this input's method on one component, for <see cref="Invoke"/>. A wire delivers every tick
	/// while it's on, and calling the method through reflection allocates each time. Null when there's no method to
	/// call directly.
	/// </summary>
	internal Delegate CreateCall( Component component )
	{
		try
		{
			return Kind switch
			{
				SignalInputKind.TriggerMethod => Method.CreateDelegate<Action>( component ),
				SignalInputKind.EventMethod => Method.CreateDelegate<Action<SignalEvent>>( component ),
				SignalInputKind.BoolMethod => Method.CreateDelegate<Action<bool>>( component ),
				SignalInputKind.FloatMethod => Method.CreateDelegate<Action<float>>( component ),
				_ => null
			};
		}
		catch ( Exception )
		{
			// A static method, say. Reflection still reaches it
			return null;
		}
	}

	/// <summary>
	/// Delivers the event to the bound method, property, or adapter. <paramref name="call"/> is what
	/// <see cref="CreateCall"/> made for this component, if anything.
	/// </summary>
	public void Invoke( Component component, SignalEvent value, Delegate call = null )
	{
		switch ( Kind )
		{
			case SignalInputKind.TriggerMethod:
				if ( !value.Pressed ) break;
				if ( call is Action trigger ) trigger();
				else Method.Invoke( component, null );
				break;
			case SignalInputKind.EventMethod:
				if ( call is Action<SignalEvent> onEvent ) onEvent( value );
				else Method.Invoke( component, [value] );
				break;
			case SignalInputKind.BoolMethod:
				if ( call is Action<bool> onBool ) onBool( value.Down );
				else Method.Invoke( component, [value.Down] );
				break;
			case SignalInputKind.FloatMethod:
				if ( call is Action<float> onFloat ) onFloat( value.Analog );
				else Method.Invoke( component, [value.Analog] );
				break;
			case SignalInputKind.BoolProperty:
				Property.SetValue( component, value.Down ? BoxedTrue : BoxedFalse );
				break;
			case SignalInputKind.FloatProperty:
				Property.SetValue( component, value.Analog );
				break;
			case SignalInputKind.ComponentProperty:
				// Direct component link — nothing travels through it, the wire set the property.
				break;
			case SignalInputKind.Custom:
				Custom?.Invoke( component, value );
				break;
		}
	}
}

internal enum SignalInputKind
{
	TriggerMethod,
	EventMethod,
	BoolMethod,
	FloatMethod,
	BoolProperty,
	FloatProperty,
	ComponentProperty,
	Custom
}

/// <summary>
/// Lets a custom property type act as a signal input. Just implement this anywhere —
/// it's found automatically.
/// </summary>
internal interface ISignalAdapter
{
	Type TargetType { get; }
	bool TryBind( SignalInputContext context, out SignalInputBinding binding );
}
