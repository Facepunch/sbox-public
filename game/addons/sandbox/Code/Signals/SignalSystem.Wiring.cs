internal sealed partial class SignalSystem
{
	/// <summary>
	/// One existing wire touching an object, as listed in the Unlink menu.
	/// </summary>
	internal readonly record struct WireInfo( Component Source, string OutputId, Component Target, string InputId );

	/// <summary>
	/// Collects the destinations of one output, counting a wire once even when both ends store it.
	/// </summary>
	internal static void GetOutgoingWires( SignalOutputDescription output, List<WireInfo> wires )
	{
		wires.Clear();
		var source = output.Component;
		void Add( Component target, string id )
		{
			if ( !target.IsValid() || !TryFindInput( target, id, out var input ) ) return;
			var wire = new WireInfo( source, output.Id, target, input.Id );
			if ( !wires.Contains( wire ) ) wires.Add( wire );
		}

		if ( output.Port?.Connections is { } connections )
		{
			foreach ( var connection in connections )
			{
				if ( connection is not null ) Add( connection.Target, connection.Input );
			}
		}

		foreach ( var link in source.GameObject.Root.GetComponentsInChildren<ManualLink>( true ) )
		{
			if ( link.SignalSource == source && string.Equals( link.SignalOutputId, output.Id, StringComparison.OrdinalIgnoreCase ) )
				Add( link.SignalTarget, link.SignalInputId );
		}

		// A component reference between welded objects can exist without a stamped link.
		if ( output.ComponentType is null ) return;
		foreach ( var input in GetContraptionInputs( source.GameObject ) )
		{
			if ( input.ComponentType is not null && IsConnected( output, input ) )
				Add( input.Component, input.Id );
		}
	}

	/// <summary>
	/// Every wire going into or out of this object's root: stamped link pairs, signal
	/// connections (including ones between welded objects that have no pair) and component references.
	/// </summary>
	internal static IEnumerable<WireInfo> GetWires( GameObject gameObject )
	{
		if ( !gameObject.IsValid() ) return [];

		var root = gameObject.Root;
		var seen = new HashSet<(Component, string, Component, string)>();
		var result = new List<WireInfo>();

		void Add( Component source, string outputId, Component target, string inputId )
		{
			if ( !source.IsValid() || !target.IsValid() ) return;
			if ( string.IsNullOrEmpty( outputId ) || string.IsNullOrEmpty( inputId ) ) return;
			if ( seen.Add( (source, outputId.ToLowerInvariant(), target, inputId.ToLowerInvariant()) ) )
				result.Add( new WireInfo( source, outputId, target, inputId ) );
		}

		// Wires carried by link pairs on this object
		foreach ( var link in root.GetComponentsInChildren<ManualLink>( true ) )
		{
			if ( link.HasWire ) Add( link.SignalSource, link.SignalOutputId, link.SignalTarget, link.SignalInputId );
		}

		// Signal outputs store their destinations, while component inputs store their source.
		foreach ( var component in GetContraptionComponents( root ) )
		{
			var onRoot = component.GameObject.Root == root;
			foreach ( var output in GetOutputs( component ) )
			{
				if ( output.Port?.Connections is not { } connections ) continue;
				foreach ( var connection in connections )
				{
					if ( connection?.Target.IsValid() != true ) continue;
					if ( onRoot || connection.Target.GameObject.Root == root )
						Add( component, output.Id, connection.Target, connection.Input );
				}
			}

			foreach ( var input in GetInputs( component ) )
			{
				if ( input.ComponentType is null ) continue;
				if ( input.Binding.Property?.GetValue( component ) is Component source && source.IsValid() && (onRoot || source.GameObject.Root == root) )
					Add( source, ComponentOutputId, component, input.Id );
			}
		}

		return result;
	}

	/// <summary>
	/// Disconnect one wire, removing the link pair that carries it (if any).
	/// </summary>
	internal static void Unlink( WireInfo wire )
	{
		UnlinkRpc( wire.Source, wire.OutputId, wire.Target, wire.InputId );
	}

	/// <summary>
	/// Clears one socket, including wires whose other end is outside the player's view.
	/// </summary>
	[Rpc.Host]
	internal static void ClearPort( Component component, string portId, bool isOutput )
	{
		if ( !component.IsValid() || !component.GameObject.HasAccess( Rpc.Caller ) ) return;

		if ( isOutput )
		{
			var output = GetOutputs( component ).FirstOrDefault( x => string.Equals( x.Id, portId, StringComparison.OrdinalIgnoreCase ) );
			if ( output is null ) return;

			var wires = new List<WireInfo>();
			GetOutgoingWires( output, wires );
			foreach ( var wire in wires ) UnlinkOnHost( wire );
		}
		else
		{
			foreach ( var wire in GetWires( component.GameObject ) )
			{
				if ( wire.Target == component && string.Equals( wire.InputId, portId, StringComparison.OrdinalIgnoreCase ) )
					UnlinkOnHost( wire );
			}
		}
	}

	[Rpc.Host]
	private static void UnlinkRpc( Component source, string outputId, Component target, string inputId )
	{
		UnlinkOnHost( new WireInfo( source, outputId, target, inputId ) );
	}

	private static void UnlinkOnHost( WireInfo wire )
	{
		var (source, outputId, target, inputId) = wire;
		if ( !source.IsValid() || !target.IsValid() ) return;
		if ( !source.GameObject.HasAccess( Rpc.Caller ) || !target.GameObject.HasAccess( Rpc.Caller ) ) return;
		if ( !TryFindOutput( source, outputId, out var output ) || !TryFindInput( target, inputId, out var input ) ) return;

		// Destroying the carrying pair disconnects the wire through ManualLink.OnDestroy.
		// Both ends are stamped, so finding one end is enough — it takes its partner with it.
		var carrier = source.GameObject.Root.GetComponentsInChildren<ManualLink>( true )
			.FirstOrDefault( link => link.IsValid() && link.HasWire
				&& link.SignalSource == source && link.SignalTarget == target
				&& string.Equals( link.SignalOutputId, outputId, StringComparison.OrdinalIgnoreCase )
				&& string.Equals( link.SignalInputId, inputId, StringComparison.OrdinalIgnoreCase ) );

		if ( carrier.IsValid() )
		{
			carrier.GameObject.Destroy();
		}
		else if ( !SetConnectedInternal( source, output, target, input, false ) )
		{
			// Unstamped wires (e.g. between welded objects) have no pair to destroy
			return;
		}

		SendConnectionNotice( Rpc.Caller, source, output, target, input, false );
	}

	/// <summary>
	/// Checks whether the output is connected to the input.
	/// </summary>
	public static bool IsConnected( SignalOutputDescription output, SignalInputDescription input )
	{
		if ( output is null || input is null ) return false;

		if ( input.ComponentType is not null )
			return input.Binding.Property?.GetValue( input.Component ) as Component == output.Component;

		return FindConnection( output.Port, input.Component, input.Id ) is not null;
	}

	/// <summary>
	/// Asks the host to connect or disconnect the two ports.
	/// </summary>
	public static void SetConnected( SignalOutputDescription output, SignalInputDescription input, bool connected )
	{
		if ( output is null || input is null ) return;
		SetConnectionRpc( output.Component, output.Id, input.Component, input.Id, connected );
	}

	/// <summary>
	/// Create a logical object link and connect the selected signal ports in one host operation.
	/// </summary>
	public static void CreateLink( SignalOutputDescription output, SignalInputDescription input )
	{
		if ( output is null || input is null ) return;
		CreateLinkRpc( output.Component, output.Id, input.Component, input.Id );
	}

	/// <summary>
	/// Creates a link between compatible ports selected in either order.
	/// </summary>
	public static void CreateLink( SignalPortDescription first, SignalPortDescription second )
	{
		if ( TryResolve( first, second, out var output, out var input ) )
			CreateLink( output, input );
	}

	[Rpc.Host]
	private static void CreateLinkRpc( Component source, string outputId, Component target, string inputId )
	{
		if ( !source.IsValid() || !target.IsValid() ) return;
		if ( !source.GameObject.HasAccess( Rpc.Caller ) || !target.GameObject.HasAccess( Rpc.Caller ) ) return;
		if ( !TryFindOutput( source, outputId, out var output ) || !TryFindInput( target, inputId, out var input ) ) return;
		if ( IsConnectedInternal( source, output, target, input ) ) return;

		var sourceRoot = source.GameObject.Root;
		var targetRoot = target.GameObject.Root;
		if ( !sourceRoot.IsValid() || !targetRoot.IsValid() || sourceRoot == targetRoot ) return;

		// A component input holds one reference — relinking replaces the old wire entirely.
		if ( input.ComponentType is not null )
			DestroyStampedWires( target, input.Id );

		var player = Player.FindForConnection( Rpc.Caller );
		var links = ManualLink.CreatePair( sourceRoot, targetRoot );

		if ( !SetConnectedInternal( source, output, target, input, true, player ) )
		{
			links[0].Destroy();
			return;
		}

		links[0].GetComponent<ManualLink>()?.SetWire( source, outputId, target, inputId );

		SendConnectionNotice( Rpc.Caller, source, output, target, input, true );

		if ( player.IsValid() )
		{
			var undo = player.Undo.Create();
			undo.Name = "#tool.undo.link";
			undo.Add( links[0] );
		}
	}

	[Rpc.Host]
	private static void SetConnectionRpc( Component source, string outputId, Component target, string inputId, bool connected )
	{
		if ( !source.IsValid() || !target.IsValid() ) return;
		if ( !source.GameObject.HasAccess( Rpc.Caller ) || !target.GameObject.HasAccess( Rpc.Caller ) ) return;

		// Wires can't leave the contraption.
		var linked = new LinkedGameObjectBuilder();
		linked.AddConnected( source.GameObject );
		if ( !linked.Objects.Contains( target.GameObject.Root ) ) return;

		if ( !TryFindOutput( source, outputId, out var output ) || !TryFindInput( target, inputId, out var input ) ) return;

		// A component input holds one reference — relinking replaces the old wire entirely.
		if ( connected && input.ComponentType is not null )
			DestroyStampedWires( target, input.Id );

		if ( !SetConnectedInternal( source, output, target, input, connected, Player.FindForConnection( Rpc.Caller ) ) ) return;

		if ( connected )
			StampWire( source, outputId, target, inputId );

		SendConnectionNotice( Rpc.Caller, source, output, target, input, connected );
	}

	/// <summary>
	/// Record the wire on the ManualLink pair that carries it, so destroying the link
	/// also disconnects the wire. Wires between objects
	/// joined some other way (welds, same root) have no pair — that's fine.
	/// </summary>
	private static void StampWire( Component source, string outputId, Component target, string inputId )
	{
		var targetRoot = target.GameObject.Root;

		foreach ( var link in source.GameObject.Root.GetComponentsInChildren<ManualLink>( true ) )
		{
			if ( link.HasWire || link.Body?.Root != targetRoot ) continue;

			link.SetWire( source, outputId, target, inputId );
			return;
		}
	}

	/// <summary>
	/// Disconnect the wire a dying ManualLink was carrying.
	/// </summary>
	internal static void DisconnectWire( ManualLink link )
	{
		if ( !Networking.IsHost || !link.HasWire ) return;
		if ( !link.SignalTarget.IsValid() ) return;

		// Component wires can let go of a dead source; signal wires need a live one to prune.
		if ( !link.IsComponentWire && !link.SignalSource.IsValid() ) return;

		SetConnectedInternal( link.SignalSource, link.SignalOutputId, link.SignalTarget, link.SignalInputId, false, dying: link );
	}

	private static void SendConnectionNotice( Connection caller, Component source, SignalPort output, Component target, SignalPort input, bool connected )
	{
		// Keep component and port phrase references intact until they reach the recipient.
		var sourceName = Game.TypeLibrary.GetType( source.GetType() )?.Title ?? source.GetType().Name;
		var targetName = Game.TypeLibrary.GetType( target.GetType() )?.Title ?? target.GetType().Name;

		Sandbox.UI.Notices.SendLocalizedNotice(
			caller,
			connected ? "link" : "link_off",
			connected ? Color.Green : Color.Yellow,
			connected ? "#signal.linked" : "#signal.unlinked",
			new()
			{
				{ "source", sourceName },
				{ "output", output.Title },
				{ "target", targetName },
				{ "input", input.Title }
			},
			3f );
	}

	private static bool SetConnectedInternal( Component source, string outputId, Component target, string inputId, bool connected, Player instigator = null, ManualLink dying = null )
	{
		if ( !TryFindOutput( source, outputId, out var output ) ) return false;
		if ( !TryFindInput( target, inputId, out var input ) ) return false;

		return SetConnectedInternal( source, output, target, input, connected, instigator, dying );
	}

	private static bool SetConnectedInternal( Component source, SignalPort output, Component target, SignalPort input, bool connected, Player instigator = null, ManualLink dying = null )
	{
		if ( output.ComponentType is not null || input.ComponentType is not null )
			return SetComponentLinkInternal( source, output, target, input, connected, instigator, dying );

		if ( output.Property.GetValue( source ) is not SignalOutput port ) return false;

		var connections = port.Connections ??= new();
		var wasConnected = FindConnection( port, target, input.Id ) is not null;
		if ( connected && wasConnected ) return true;
		connections.RemoveAll( connection => connection is null
			|| !connection.Target.IsValid()
			|| connection.ConnectsTo( target, input.Id ) );

		if ( connected )
		{
			connections.Add( new SignalConnection { Target = target, Input = input.Id } );
		}
		else if ( wasConnected )
		{
			// Let go of anything the wire was holding on.
			Deliver( target, input, new SignalEvent( 0f, false, false, true, null ) );
		}

		port.PublishChanges( source, output.Property );
		return true;
	}

	internal static SignalConnection FindConnection( SignalOutput port, Component target, string inputId )
	{
		return port?.Connections?.Find( connection => connection?.ConnectsTo( target, inputId ) == true );
	}

	/// <summary>
	/// Component links set the input property to the source component directly — there is
	/// no connection list and nothing ever travels; the reference is the whole wire.
	/// Into a boolean input, the reference implicitly reads as a bool instead: on while
	/// anything is wired in, off when the last wire dies.
	/// </summary>
	private static bool SetComponentLinkInternal( Component source, SignalPort output, Component target, SignalPort input, bool connected, Player instigator, ManualLink dying )
	{
		if ( output.ComponentType is null || !target.IsValid() ) return false;

		if ( input.ComponentType is null )
		{
			if ( !IsPresenceBindable( input.Binding ) ) return false;

			if ( connected )
			{
				Deliver( target, input, new SignalEvent( 1f, true, true, false, instigator ) );
			}
			else
			{
				// Presence wires only die with their ManualLink pair — refuse anything else,
				// or the input would stay held with no wire left to release it.
				if ( dying is null ) return false;
				if ( FindPresenceWire( target, input.Id, exclude: dying ) ) return true;

				Deliver( target, input, new SignalEvent( 0f, false, false, true, instigator ) );
			}

			target.GameObject.Network?.Refresh();
			return true;
		}

		if ( input.Binding.Property is not { } property ) return false;

		if ( connected )
		{
			if ( !source.IsValid() || !source.GetType().IsAssignableTo( input.ComponentType ) ) return false;
			property.SetValue( target, source );
		}
		else
		{
			// Only let go if we still hold this source (or a dead one) — a relink may have replaced it.
			if ( property.GetValue( target ) is not Component current ) return false;
			if ( current != source && current.IsValid() ) return false;

			property.SetValue( target, null );
		}

		// The mutated state lives on the target for component links.
		target.GameObject.Network?.Refresh();
		return true;
	}

	/// <summary>
	/// Is there a stamped component wire into this input? Optionally from one specific
	/// source, optionally ignoring a link that's currently being destroyed.
	/// </summary>
	private static bool FindPresenceWire( Component target, string inputId, Component source = null, ManualLink exclude = null )
	{
		foreach ( var link in target.GameObject.Root.GetComponentsInChildren<ManualLink>( true ) )
		{
			if ( link == exclude || !link.HasWire || !link.IsComponentWire ) continue;
			if ( link.SignalTarget != target || !link.SignalSource.IsValid() ) continue;
			if ( source is not null && link.SignalSource != source ) continue;
			if ( !string.Equals( link.SignalInputId, inputId, StringComparison.OrdinalIgnoreCase ) ) continue;

			return true;
		}

		return false;
	}

	private static bool IsConnectedInternal( Component source, SignalPort output, Component target, SignalPort input )
	{
		if ( input.ComponentType is not null )
			return input.Binding.Property?.GetValue( target ) as Component == source;

		if ( output.ComponentType is not null )
			return FindPresenceWire( target, input.Id, source );

		return output.Property?.GetValue( source ) is SignalOutput port && FindConnection( port, target, input.Id ) is not null;
	}

	/// <summary>
	/// Destroy the stamped ManualLink pairs carrying wires into this input.
	/// </summary>
	private static void DestroyStampedWires( Component target, string inputId )
	{
		foreach ( var link in target.GameObject.Root.GetComponentsInChildren<ManualLink>( true ).ToArray() )
		{
			if ( !link.IsValid() || link.SignalTarget != target ) continue;
			if ( !string.Equals( link.SignalInputId, inputId, StringComparison.OrdinalIgnoreCase ) ) continue;

			link.GameObject.Destroy();
		}
	}
}
