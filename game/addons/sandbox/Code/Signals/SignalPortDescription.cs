/// <summary>
/// The shared metadata exposed by both ends of a signal connection.
/// </summary>
internal abstract class SignalPortDescription
{
	internal SignalValueKind? ValueKind { get; }

	/// <summary>
	/// The component that owns the port.
	/// </summary>
	public Component Component { get; }

	/// <summary>
	/// The identifier stored in a wire.
	/// </summary>
	public string Id { get; }

	/// <summary>
	/// The display name of the port.
	/// </summary>
	public string Title { get; }

	/// <summary>
	/// The display name of the component that owns the port.
	/// </summary>
	public string ComponentTitle { get; }

	/// <summary>
	/// The icon shown for the port.
	/// </summary>
	public string Icon => string.IsNullOrWhiteSpace( _icon ) ? Kind : _icon;

	/// <summary>
	/// Whether this port is the component's default choice.
	/// </summary>
	public bool IsDefault { get; }

	/// <summary>
	/// The port's position in the displayed sort order.
	/// </summary>
	public int Order { get; }

	/// <summary>
	/// Component ports: the component type this port provides or accepts. Null for signal ports.
	/// </summary>
	public Type ComponentType { get; }

	/// <summary>
	/// The direction of the port, either input or output.
	/// </summary>
	public string Kind => this is SignalOutputDescription ? "output" : "input";

	private readonly string _icon;

	protected SignalPortDescription( Component component, SignalPort port )
	{
		Component = component;
		Id = port.Id;
		Title = port.Title;
		ComponentTitle = SignalSystem.GetComponentTitle( component );
		_icon = port.Icon;
		IsDefault = port.IsDefault;
		Order = port.Order;
		ComponentType = port.ComponentType;
		ValueKind = port.ValueKind;
	}
}

/// <summary>
/// An output port found on a component: its name and how to reach it.
/// </summary>
internal sealed class SignalOutputDescription : SignalPortDescription
{
	readonly PropertyDescription _property;

	/// <summary>
	/// Reads the current output, including replacements received from the host.
	/// </summary>
	public SignalOutput Port => _property?.GetValue( Component ) as SignalOutput;

	internal SignalOutputDescription( Component component, SignalPort port ) : base( component, port )
	{
		_property = port.Property;
	}
}

/// <summary>
/// An input port found on a component: its name and how to reach it.
/// </summary>
internal sealed class SignalInputDescription : SignalPortDescription
{
	internal SignalInputDescription( Component component, SignalPort port ) : base( component, port )
	{
		Binding = port.Binding;
	}

	internal SignalInputBinding Binding { get; }
}

/// <summary>
/// One input or output declared on a component type.
/// </summary>
internal readonly record struct SignalPort( string Id, string Title, string Icon, bool IsDefault, int Order )
{
	internal SignalValueKind? ValueKind { get; init; }

	/// <summary>
	/// Outputs: the property holding the SignalOutput.
	/// </summary>
	public PropertyDescription Property { get; init; }

	/// <summary>
	/// Inputs: what to run when a signal arrives.
	/// </summary>
	public SignalInputBinding Binding { get; init; }

	/// <summary>
	/// Component ports: the component type this port provides or accepts.
	/// </summary>
	public Type ComponentType { get; init; }
}
