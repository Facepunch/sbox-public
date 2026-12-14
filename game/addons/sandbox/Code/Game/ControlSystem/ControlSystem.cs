/// <summary>
/// Runs <see cref="IPlayerControllable.OnControl"/> once per component for both input sources.
/// </summary>
public sealed class ControlSystem : GameObjectSystem<ControlSystem>
{
	private readonly List<(Player Player, BaseChair Seat)> _drivers = new();
	private readonly List<IPlayerControllable> _controls = new();
	private readonly List<Player> _players = new();
	private readonly Dictionary<Connection, Player> _creators = new();
	private HashSet<Component> _previous = new();
	private HashSet<Component> _current = new();
	private readonly HashSet<GameObject> _driven = new();
	private readonly LinkedGameObjectBuilder _linked = new() { ComponentSnapshot = new() };

	/// <summary>
	/// Runs player controls before the contraption's fixed update.
	/// </summary>
	public ControlSystem( Scene scene ) : base( scene )
	{
		Listen( Stage.StartFixedUpdate, 10, OnTick, "ControlSystem" );
	}

	/// <summary>
	/// Keeps occupied seats in entry order. The first driver on a linked contraption gets control.
	/// </summary>
	internal void SetSeat( Player player, BaseChair seat )
	{
		for ( var i = 0; i < _drivers.Count; i++ )
		{
			if ( _drivers[i].Player != player ) continue;
			if ( _drivers[i].Seat == seat ) return;

			// A callback can eject a later driver. Clear their slot without moving anyone else's turn.
			_drivers[i] = default;
			break;
		}

		if ( seat is not null )
			_drivers.Add( (player, seat) );
	}

	private void OnTick()
	{
		_drivers.RemoveAll( static driver => driver.Player is null );
		if ( !Networking.IsHost || Scene != Game.ActiveScene )
			return;

		try
		{
			// Drivers who enter during a callback get their first turn next tick.
			var count = _drivers.Count;
			for ( var i = 0; i < count; i++ )
			{
				var (player, seat) = _drivers[i];
				RunControl( player, seat );
			}

			// A seated contraption already read both sources in the same callback.
			Scene.GetAll( _controls );
			foreach ( var control in _controls )
			{
				if ( control is not Component component || !component.IsValid() || !component.Active || component.GameObject.IsDestroyed ) continue;
				if ( _current.Contains( component ) ) continue;

				RunComponent( component, control, default );
			}

			// Release held inputs when a driver leaves, a creator disconnects or the last binding is cleared.
			using var scope = ControlContext.Push( null );
			foreach ( var component in _previous )
			{
				if ( _current.Contains( component ) || !component.IsValid() || component.GameObject.IsDestroyed ) continue;
				if ( component is IPlayerControllable control ) control.OnControl();
			}

			(_previous, _current) = (_current, _previous);
		}
		finally
		{
			_current.Clear();
			_players.Clear();
			_creators.Clear();
			_controls.Clear();
			_driven.Clear();
			_linked.Clear();
		}
	}

	private ControlContext.Controller FindCreator( Component component )
	{
		var owner = component.GetComponentInParent<Ownable>( true )?.Owner;
		if ( owner is null ) return default;

		// Only look up players when something actually uses a creator binding.
		if ( _players.Count == 0 )
		{
			Scene.GetAll( _players );
			foreach ( var player in _players )
			{
				if ( player.Controller is { Active: true } && player.Network.Owner is { } connection )
					_creators[connection] = player;
			}
		}

		_creators.TryGetValue( owner, out var creator );
		return creator.IsValid() && !creator.GameObject.IsDestroyed ? new( creator, owner ) : default;
	}

	private void RunComponent( Component component, IPlayerControllable control, ControlContext.Controller driver )
	{
		var creator = control.HasCreatorInput ? FindCreator( component ) : default;
		if ( driver.Player is null && creator.Player is null ) return;
		if ( !_current.Add( component ) ) return;

		using var scope = ControlContext.PushControls( driver, creator );
		control.OnControl();
	}

	private void RunControl( Player player, BaseChair seat )
	{
		if ( !seat.IsValid() || !seat.Active || seat.GameObject.IsDestroyed ) return;
		if ( !player.IsValid() || player.GameObject.IsDestroyed || player.Controller is not { Active: true } ) return;
		if ( _driven.Contains( seat.GameObject.Root ) ) return;

		if ( player.Network?.Owner is not { } connection ) return;
		var driver = new ControlContext.Controller( player, connection );

		_linked.Clear();
		_linked.AddConnected( seat.GameObject );

		foreach ( var obj in _linked.Objects )
		{
			if ( _driven.Contains( obj ) ) return;
		}

		foreach ( var obj in _linked.Objects )
			_driven.Add( obj );

		foreach ( var component in _linked.ComponentSnapshot )
		{
			if ( !component.IsValid() || component.GameObject.IsDestroyed ) continue;
			if ( component is not IPlayerControllable controllable ) continue;
			if ( !controllable.CanControl( player ) ) continue;

			RunComponent( component, controllable, driver );
		}
	}
}
