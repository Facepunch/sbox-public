/// <summary>
/// Delivers signals from outputs to the inputs they're wired to. Everything runs on the host;
/// clients just see the results through normal networking. TypeLibrary owns member caching and
/// hotload invalidation; this system resolves ports from its current descriptions when needed.
/// </summary>
internal sealed partial class SignalSystem : GameObjectSystem<SignalSystem>, IContextMenuEvent
{
	private SignalPortDescription _contextSource;

	// Who last pressed or signaled each component, so gates that re-emit later still
	// pass the credit along without hand-carrying it. Pruned as components die.
	private static readonly Dictionary<Component, Player> _instigators = new();
	private readonly List<Component> _deadInstigators = new();
	private RealTimeSince _sinceInstigatorPrune;

	/// <summary>
	/// Starts tracking the players responsible for signals in this scene.
	/// </summary>
	public SignalSystem( Scene scene ) : base( scene )
	{
		Listen( Stage.StartFixedUpdate, 0, PruneInstigators, "PruneSignalInstigators" );
	}

	void IContextMenuEvent.PopulateContextMenu( IContextMenuEvent.Event e )
	{
		if ( !e.Target.IsValid() ) return;
		if ( _contextSource?.Component.IsValid() != true ) _contextSource = null;

		if ( _contextSource is null )
		{
			AddContextPorts( e, e.Target );
			AddContextUnlinks( e, e.Target );
			return;
		}

		var ports = GetCompatiblePorts( e.Target, _contextSource ).ToArray();

		if ( ports.Length > 0 && e.Target.Root != _contextSource.Component.GameObject.Root )
		{
			e.AddSubmenu( "link", "#signal.link", submenu =>
			{
				foreach ( var port in ports )
					submenu.AddOption( port.Title, port.Icon, () => CompleteContextLink( port ) );
			} );
		}

		e.AddOption( "link_off", "#signal.cancel_link", () => _contextSource = null );
	}

	private void AddContextPorts( IContextMenuEvent.Event e, GameObject target )
	{
		var ports = GetPorts( target ).ToArray();
		if ( ports.Length == 0 ) return;

		var defaults = ports.Where( port => port.IsDefault ).ToArray();
		if ( ports.Length == 1 || defaults.Length == 1 )
		{
			var port = ports.Length == 1 ? ports[0] : defaults[0];
			e.AddOption( "link", "#signal.link", () => _contextSource = port );
			return;
		}

		e.AddSubmenu( "link", "#signal.link", submenu =>
		{
			foreach ( var port in ports )
				submenu.AddOption( port.Title, port.Icon, () => _contextSource = port );
		} );
	}

	private void CompleteContextLink( SignalPortDescription target )
	{
		CreateLink( _contextSource, target );
		_contextSource = null;
	}

	private static void AddContextUnlinks( IContextMenuEvent.Event e, GameObject target )
	{
		var wires = GetWires( target ).ToArray();
		if ( wires.Length == 0 ) return;

		var root = target.Root;

		e.AddSubmenu( "link_off", "#signal.unlink", submenu =>
		{
			foreach ( var wire in wires )
			{
				var outgoing = wire.Source.GameObject.Root == root;
				var captured = wire;
				submenu.AddOption( DescribeWire( wire ), outgoing ? "arrow_forward" : "arrow_back", () => Unlink( captured ) );
			}

			if ( wires.Length > 1 )
			{
				submenu.AddSeparator();
				submenu.AddOption( "#signal.unlink_all", "link_off", () =>
				{
					foreach ( var wire in wires ) Unlink( wire );
				} );
			}
		} );
	}

	/// <summary>
	/// "Button: Pressed → Thruster: Activate"
	/// </summary>
	private static string DescribeWire( WireInfo wire )
	{
		var output = TryFindOutput( wire.Source, wire.OutputId, out var outPort ) ? LocalizedText.Resolve( outPort.Title ) : wire.OutputId;
		var input = TryFindInput( wire.Target, wire.InputId, out var inPort ) ? LocalizedText.Resolve( inPort.Title ) : wire.InputId;

		return Game.Language.GetPhrase( "signal.wire_label", new()
		{
			{ "source", GetComponentTitle( wire.Source ) },
			{ "output", output },
			{ "target", GetComponentTitle( wire.Target ) },
			{ "input", input }
		} );
	}

	/// <summary>
	/// The player who last pressed or signaled this component, or null.
	/// </summary>
	internal static Player InstigatorFor( Component component )
	{
		if ( component.IsValid() && _instigators.TryGetValue( component, out var player ) && player.IsValid() )
			return player;

		return null;
	}

	private static void RememberInstigator( Component component, Player player )
	{
		if ( !component.IsValid() || !player.IsValid() ) return;

		_instigators[component] = player;
	}

	private void PruneInstigators()
	{
		if ( Scene != Game.ActiveScene || !Networking.IsHost ) return;
		if ( _sinceInstigatorPrune < 1f ) return;
		_sinceInstigatorPrune = 0;

		foreach ( var entry in _instigators )
		{
			if ( !entry.Key.IsValid() || !entry.Value.IsValid() )
				_deadInstigators.Add( entry.Key );
		}

		foreach ( var component in _deadInstigators )
			_instigators.Remove( component );

		_deadInstigators.Clear();
	}

	private static void Deliver( Component component, SignalPort input, SignalEvent value )
	{
		RememberInstigator( component, value.Instigator );

		try
		{
			using var scope = ControlContext.Push( value.Instigator );
			input.Binding.Invoke( component, value );
		}
		catch ( Exception exception )
		{
			Log.Warning( $"Signal input {component}.{input.Id} failed: {exception.Message}" );
		}
	}
}
