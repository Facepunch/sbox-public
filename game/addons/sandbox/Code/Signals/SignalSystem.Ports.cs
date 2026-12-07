internal sealed partial class SignalSystem
{
	/// <summary>
	/// Port id of the synthetic output a class-level <see cref="SignalOutputAttribute"/> creates.
	/// Can't collide with member names — C# identifiers can't contain '$'.
	/// </summary>
	internal const string ComponentOutputId = "$component";

	/// <summary>
	/// Lists the outputs exposed by a component.
	/// </summary>
	public static IEnumerable<SignalOutputDescription> GetOutputs( Component component )
	{
		if ( !component.IsValid() ) yield break;

		foreach ( var port in GetOutputPorts( component ) )
		{
			if ( port.ComponentType is not null || port.Property.GetValue( component ) is SignalOutput )
				yield return new SignalOutputDescription( component, port );
		}
	}

	/// <summary>
	/// Lists the inputs exposed by a component.
	/// </summary>
	public static IEnumerable<SignalInputDescription> GetInputs( Component component )
	{
		if ( !component.IsValid() ) yield break;

		foreach ( var port in GetInputPorts( component ) )
			yield return new SignalInputDescription( component, port );
	}

	/// <summary>
	/// Lists an object's ports in display order.
	/// </summary>
	public static IEnumerable<SignalPortDescription> GetPorts( GameObject gameObject )
	{
		if ( !gameObject.IsValid() ) return [];

		return gameObject.Root.GetComponentsInChildren<Component>( true )
			.Where( component => component.Enabled && HasPorts( component ) )
			.SelectMany( component => GetOutputs( component ).Cast<SignalPortDescription>().Concat( GetInputs( component ) ) )
			.OrderBy( port => port.Order )
			.ThenByDescending( port => port.IsDefault )
			.ThenBy( port => LocalizedText.Resolve( port.ComponentTitle ), StringComparer.CurrentCultureIgnoreCase )
			.ThenBy( port => LocalizedText.Resolve( port.Title ), StringComparer.CurrentCultureIgnoreCase );
	}

	/// <summary>
	/// Lists the object's ports that can connect to the selected port.
	/// </summary>
	public static IEnumerable<SignalPortDescription> GetCompatiblePorts( GameObject gameObject, SignalPortDescription source )
	{
		return GetPorts( gameObject ).Where( port => AreCompatible( source, port ) );
	}

	internal static string GetComponentTitle( Component component )
	{
		if ( component is ISignalDisplayName named && !string.IsNullOrWhiteSpace( named.SignalDisplayName ) )
			return named.SignalDisplayName;

		var title = Game.TypeLibrary.GetType( component.GetType() )?.Title ?? component.GetType().Name;
		return Game.Language.GetPhrase( title.TrimStart( '#' ) );
	}

	/// <summary>
	/// Any signal output can wire to any signal input. Component outputs wire to component
	/// inputs whose property type the component satisfies — or to boolean inputs, which they
	/// hold on for as long as the link exists.
	/// </summary>
	public static bool AreCompatible( SignalOutputDescription output, SignalInputDescription input )
	{
		if ( output is null || input is null ) return false;

		if ( output.ComponentType is null )
			return input.ComponentType is null;

		if ( input.ComponentType is not null )
			return output.Component.GetType().IsAssignableTo( input.ComponentType );

		return IsPresenceBindable( input.Binding );
	}

	private static bool IsPresenceBindable( SignalInputBinding binding )
	{
		return binding.Kind is SignalInputKind.BoolProperty or SignalInputKind.BoolMethod;
	}

	/// <summary>
	/// Checks whether the two ports can connect, in either selection order.
	/// </summary>
	public static bool AreCompatible( SignalPortDescription first, SignalPortDescription second )
	{
		return TryResolve( first, second, out _, out _ );
	}

	private static bool TryResolve( SignalPortDescription first, SignalPortDescription second, out SignalOutputDescription output, out SignalInputDescription input )
	{
		output = first as SignalOutputDescription ?? second as SignalOutputDescription;
		input = first as SignalInputDescription ?? second as SignalInputDescription;
		return AreCompatible( output, input );
	}

	/// <summary>
	/// Every output on this object's contraption (anything joined by welds, joints or links).
	/// Tools and UI should use this so they all agree on what's wireable.
	/// </summary>
	public static IEnumerable<SignalOutputDescription> GetContraptionOutputs( GameObject gameObject )
	{
		return GetContraptionComponents( gameObject ).SelectMany( GetOutputs );
	}

	/// <summary>
	/// Every input on this object's contraption.
	/// </summary>
	public static IEnumerable<SignalInputDescription> GetContraptionInputs( GameObject gameObject )
	{
		return GetContraptionComponents( gameObject ).SelectMany( GetInputs );
	}

	private static IEnumerable<Component> GetContraptionComponents( GameObject gameObject )
	{
		if ( !gameObject.IsValid() ) yield break;

		var linked = new LinkedGameObjectBuilder();
		linked.AddConnected( gameObject );

		foreach ( var root in linked.Objects )
		{
			foreach ( var component in root.GetComponentsInChildren<Component>( true ) )
			{
				if ( component.IsValid() ) yield return component;
			}
		}
	}

	/// <summary>
	/// A type's signal ports. Ids declared twice are listed once, and lookups by id refuse to choose between them.
	/// </summary>
	private sealed class TypePorts
	{
		/// <summary>
		/// The type revision used to discover these ports.
		/// </summary>
		public int Revision;

		/// <summary>
		/// The inputs declared on this component type.
		/// </summary>
		public SignalPort[] Inputs = [];

		/// <summary>
		/// The outputs declared on this component type.
		/// </summary>
		public SignalPort[] Outputs = [];

		/// <summary>
		/// Input identifiers declared more than once on this component type.
		/// </summary>
		public readonly HashSet<string> AmbiguousInputs = new( StringComparer.OrdinalIgnoreCase );

		/// <summary>
		/// Output identifiers declared more than once on this component type.
		/// </summary>
		public readonly HashSet<string> AmbiguousOutputs = new( StringComparer.OrdinalIgnoreCase );
	}

	// Ports only depend on the type. A hotload reinitialises the same type description and bumps its revision.
	private static readonly Dictionary<TypeDescription, TypePorts> _portsByType = new();

	private static TypePorts GetTypePorts( Component component )
	{
		var type = Game.TypeLibrary.GetType( component.GetType() );
		if ( type is null ) return null;

		if ( !_portsByType.TryGetValue( type, out var ports ) || ports.Revision != type.Revision )
			_portsByType[type] = ports = CreateTypePorts( type );

		return ports;
	}

	private static TypePorts CreateTypePorts( TypeDescription type )
	{
		var ports = new TypePorts { Revision = type.Revision };

		var outputs = new List<SignalPort>();
		var ids = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		if ( type.GetAttribute<SignalOutputAttribute>() is { } classAttribute )
			outputs.Add( CreateComponentOutput( type, classAttribute ) );

		foreach ( var property in type.Properties )
		{
			var attribute = property.GetCustomAttribute<SignalOutputAttribute>();
			if ( attribute is null ) continue;
			if ( !TryCreateOutput( type, property, attribute, out var port ) ) continue;

			if ( !ids.Add( port.Id ) )
			{
				Log.Warning( $"Signal output '{port.Id}' is declared twice on {type.FullName}; the duplicate was ignored." );
				ports.AmbiguousOutputs.Add( port.Id );
				continue;
			}

			outputs.Add( port );
		}

		var inputs = new List<SignalPort>();
		ids.Clear();
		foreach ( var method in type.Methods )
		{
			var attribute = method.GetCustomAttribute<SignalInputAttribute>();
			if ( attribute is null ) continue;
			if ( !TryCreateInput( type, method, attribute, out var port ) ) continue;
			AddInput( type, ids, ports, inputs, port );
		}

		foreach ( var property in type.Properties )
		{
			var attribute = property.GetCustomAttribute<SignalInputAttribute>();
			if ( attribute is null ) continue;
			if ( !TryCreateInput( type, property, attribute, out var port ) ) continue;
			AddInput( type, ids, ports, inputs, port );
		}

		ports.Outputs = outputs.ToArray();
		ports.Inputs = inputs.ToArray();
		return ports;
	}

	private static void AddInput( TypeDescription type, HashSet<string> ids, TypePorts ports, List<SignalPort> inputs, SignalPort port )
	{
		if ( ids.Add( port.Id ) )
		{
			inputs.Add( port );
			return;
		}

		Log.Warning( $"Signal input '{port.Id}' is declared twice on {type.FullName}; the duplicate was ignored." );
		ports.AmbiguousInputs.Add( port.Id );
	}

	// Most components have no ports, skipping them saves the per component iterators
	private static bool HasPorts( Component component ) => GetTypePorts( component ) is { } ports && (ports.Inputs.Length > 0 || ports.Outputs.Length > 0);

	private static SignalPort[] GetOutputPorts( Component component ) => GetTypePorts( component )?.Outputs ?? [];

	private static SignalPort[] GetInputPorts( Component component ) => GetTypePorts( component )?.Inputs ?? [];

	private static bool TryFindOutput( Component component, string id, out SignalPort result )
	{
		return TryFindPort( component, id, false, out result );
	}

	private static bool TryFindInput( Component component, string id, out SignalPort result )
	{
		return TryFindPort( component, id, true, out result );
	}

	private static bool TryFindPort( Component component, string id, bool input, out SignalPort result )
	{
		result = default;
		var ports = GetTypePorts( component );
		if ( ports is null ) return false;

		if ( (input ? ports.AmbiguousInputs : ports.AmbiguousOutputs).Contains( id ) )
		{
			Log.Warning( $"Signal {(input ? "input" : "output")} '{id}' is declared twice on {component.GetType().FullName}; refusing to choose one." );
			return false;
		}

		foreach ( var port in input ? ports.Inputs : ports.Outputs )
		{
			if ( !string.Equals( port.Id, id, StringComparison.OrdinalIgnoreCase ) ) continue;

			result = port;
			return true;
		}

		return false;
	}

	private static SignalPort CreateComponentOutput( TypeDescription type, SignalOutputAttribute attribute )
	{
		// The component itself is the port; it lists ahead of its signal ports.
		return new SignalPort(
			ComponentOutputId,
			attribute.Name ?? type.Title ?? type.Name,
			type.Icon,
			attribute.Default,
			-1 )
		{ ComponentType = type.TargetType };
	}

	private static bool TryCreateOutput( TypeDescription type, PropertyDescription property, SignalOutputAttribute attribute, out SignalPort port )
	{
		port = default;
		if ( property.PropertyType != typeof( SignalOutput ) || !property.CanRead )
		{
			Log.Warning( $"Signal output {type.FullName}.{property.Name} must be a readable SignalOutput property." );
			return false;
		}

		port = new SignalPort(
			property.Name,
			attribute.Name ?? property.Title ?? property.Name,
			property.Icon,
			attribute.Default,
			property.Order )
		{ Property = property, ValueKind = attribute.ValueKind };
		return true;
	}

	private static bool TryCreateInput( TypeDescription type, MethodDescription method, SignalInputAttribute attribute, out SignalPort port )
	{
		port = default;
		if ( method.ReturnType != typeof( void ) || !TryBindMethod( method, out var binding ) )
		{
			Log.Warning( $"Signal input {type.FullName}.{method.Name} has an unsupported signature. Use no parameters, or one bool / float / SignalEvent parameter, and return void." );
			return false;
		}

		var id = attribute.Id ?? method.Name;
		var declaredPort = type.Properties.FirstOrDefault( property => string.Equals( property.Name, id, StringComparison.OrdinalIgnoreCase ) );
		port = new SignalPort(
			id,
			attribute.Name ?? declaredPort?.Title ?? id,
			method.Icon ?? declaredPort?.Icon,
			attribute.Default,
			method.Order )
		{ Binding = binding, ValueKind = binding.ValueKind ?? attribute.ValueKind };
		return true;
	}

	private static bool TryCreateInput( TypeDescription type, PropertyDescription property, SignalInputAttribute attribute, out SignalPort port )
	{
		port = default;
		if ( !TryBindProperty( property, attribute, out var binding ) )
		{
			Log.Warning( $"Signal input {type.FullName}.{property.Name} has an unsupported type. Use bool, float, a Component type, or register an ISignalAdapter." );
			return false;
		}

		var id = attribute.Id ?? property.Name;
		port = new SignalPort(
			id,
			attribute.Name ?? property.Title ?? id,
			property.Icon,
			attribute.Default,
			property.Order )
		{
			Binding = binding,
			ValueKind = binding.ValueKind ?? attribute.ValueKind,
			ComponentType = binding.Kind == SignalInputKind.ComponentProperty ? property.PropertyType : null
		};
		return true;
	}

	private static bool TryBindMethod( MethodDescription method, out SignalInputBinding binding )
	{
		binding = default;
		var parameters = method.Parameters;

		if ( parameters.Length == 0 )
		{
			binding = new SignalInputBinding( method, null, SignalInputKind.TriggerMethod );
			return true;
		}

		if ( parameters.Length > 1 ) return false;

		var parameterType = parameters[0].ParameterType;

		var kind = parameterType == typeof( SignalEvent ) ? SignalInputKind.EventMethod
			: parameterType == typeof( bool ) ? SignalInputKind.BoolMethod
			: parameterType == typeof( float ) ? SignalInputKind.FloatMethod
			: (SignalInputKind?)null;
		if ( kind is null ) return false;

		binding = new SignalInputBinding( method, null, kind.Value );

		return true;
	}

	private static bool TryBindProperty( PropertyDescription property, SignalInputAttribute attribute, out SignalInputBinding binding )
	{
		binding = default;

		if ( property.PropertyType == typeof( bool ) && property.CanWrite )
		{
			binding = new SignalInputBinding( null, property, SignalInputKind.BoolProperty );
			return true;
		}

		if ( property.PropertyType == typeof( float ) && property.CanWrite )
		{
			binding = new SignalInputBinding( null, property, SignalInputKind.FloatProperty );
			return true;
		}

		if ( property.PropertyType.IsAssignableTo( typeof( Component ) ) && property.CanWrite )
		{
			binding = new SignalInputBinding( null, property, SignalInputKind.ComponentProperty );
			return true;
		}

		if ( FindAdapter( property.PropertyType ) is { } adapter )
		{
			try
			{
				return adapter.TryBind( new SignalInputContext( property, attribute ), out binding );
			}
			catch ( Exception exception )
			{
				Log.Warning( $"Signal adapter for {property.PropertyType.FullName} failed to bind {property.Name}: {exception.Message}" );
			}
		}

		return false;
	}

	private static ISignalAdapter FindAdapter( Type targetType )
	{
		ISignalAdapter result = null;

		foreach ( var description in Game.TypeLibrary.GetTypes<ISignalAdapter>().Where( type => !type.IsAbstract ).OrderBy( type => type.FullName, StringComparer.Ordinal ) )
		{
			var adapter = Game.TypeLibrary.Create<ISignalAdapter>( description.TargetType );
			if ( adapter?.TargetType is null )
			{
				Log.Warning( $"Signal adapter {description.FullName} could not be created. Adapters need a parameterless constructor and a TargetType." );
				continue;
			}

			if ( adapter.TargetType != targetType ) continue;
			if ( result is not null )
			{
				Log.Warning( $"Signal adapters for {targetType.Name} are ambiguous; refusing to choose one." );
				return null;
			}

			result = adapter;
		}

		return result;
	}
}
