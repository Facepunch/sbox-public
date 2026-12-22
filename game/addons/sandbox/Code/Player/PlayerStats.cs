using Sandbox.Movement;
using Sandbox.Npcs;

/// <summary>
/// Turns the player's events into stats, for achievements. Stats belong to the player's own machine: events raised
/// there are recorded directly, events raised on the host are sent to it with <see cref="PlayerData.AddStat"/>.
/// </summary>
internal sealed class PlayerStats : Component, Local.IPlayerEvents, IToolActionEvents, Global.IUndoEvents
{
	[RequireComponent] public Player Player { get; set; }

	/// <summary>
	/// Kills this many in one blast for <c>kills.explosion.multi</c>.
	/// </summary>
	const int MultiKillCount = 3;

	float metersTravelled;
	float metersDriven;
	float metersSwum;
	Vector3 lastPosition;
	bool wasSeated;

	float blastTime;
	int blastKills;

	/// <summary>
	/// In a seat. We take a seat to be a vehicle. Unlike <see cref="Player.IsSeated"/> this works on any machine.
	/// </summary>
	static bool InSeat( GameObject go ) => go.IsValid() && go.GetComponentInParent<ISitTarget>( false ) is not null;

	/// <summary>
	/// Record a stat for an event raised on the player's own machine.
	/// </summary>
	void Add( string stat, double amount = 1 )
	{
		if ( IsProxy ) return;

		Sandbox.Services.Stats.Increment( stat, amount );
	}

	/// <summary>
	/// Record a stat for an event raised on the host.
	/// </summary>
	void AddFromHost( string stat )
	{
		if ( !Networking.IsHost ) return;

		Player.PlayerData?.AddStat( stat );
	}

	protected override void OnFixedUpdate()
	{
		if ( IsProxy ) return;

		var delta = WorldPosition - lastPosition;
		lastPosition = WorldPosition;

		var seated = Player.IsSeated;
		if ( seated != wasSeated )
		{
			wasSeated = seated;
			if ( seated ) Add( "seat.sit" );
		}

		// teleports aren't travel
		var distance = delta.Length.InchToMeter();
		if ( distance > 10 ) return;

		if ( seated )
			Accumulate( "meters_driven", ref metersDriven, distance );
		else if ( Player.Controller.IsSwimming )
			Accumulate( "meters_swum", ref metersSwum, distance );
		else if ( Player.Controller.IsOnGround )
			Accumulate( "meters_walked", ref metersTravelled, delta.WithZ( 0 ).Length.InchToMeter() );
	}

	// sent in chunks of 10 meters
	void Accumulate( string stat, ref float meters, float distance )
	{
		meters += distance;
		if ( meters <= 10 ) return;

		Add( stat, meters );
		meters = 0;
	}

	void Local.IPlayerEvents.OnJump() => Add( "jump" );

	void Local.IPlayerEvents.OnDamage( PlayerDamageParams args )
	{
		Add( "damage_taken", args.DamageTaken );

		if ( args.Tags?.Has( DamageTags.Crush ) == true && InSeat( GameObject ) )
			Add( "vehicle.crash" );
	}

	void Local.IPlayerEvents.OnDied( PlayerDiedParams args )
	{
		Add( "deaths" );

		var tags = args.Tags;
		if ( tags is null ) return;

		var instigator = args.Instigator;
		var self = instigator == GameObject;

		if ( tags.Has( DamageTags.Fall ) )
			Add( "player.fall.death" );

		if ( self && tags.Has( DamageTags.Explosion ) )
			Add( "player.death.explosion.self" );

		if ( instigator.IsValid() && instigator.GetComponentInParent<BaseNpc>( true ).IsValid() )
			Add( "player.death.npc" );

		var crashed = tags.Has( DamageTags.Crush ) && InSeat( GameObject );
		var runOver = tags.Has( DamageTags.Impact ) && !self && InSeat( instigator );
		if ( crashed || runOver )
			Add( "player.death.vehicle" );
	}

	void Local.IPlayerEvents.OnSuicide() => Add( "suicides" );

	void Local.IPlayerEvents.OnKill( PlayerKillEvent e )
	{
		var victim = e.Victim;
		var tags = e.DamageInfo.Tags;

		if ( victim.GetComponent<Player>().IsValid() )
		{
			AddFromHost( "kills" );
		}
		else
		{
			AddFromHost( "kills.npc" );

			var faction = victim.GetComponent<BaseNpc>()?.Faction;
			if ( faction is Factions.Ally or Factions.Citizen )
				AddFromHost( "kills.npc.friendly" );
			else if ( faction is Factions.Enemy or Factions.Monster )
				AddFromHost( "kills.npc.hostile" );
		}

		if ( tags.Has( DamageTags.Headshot ) )
			AddFromHost( "kills.headshot" );

		if ( tags.Has( DamageTags.Melee ) )
			AddFromHost( "kills.melee" );

		if ( tags.Has( DamageTags.Impact ) )
			AddFromHost( InSeat( GameObject ) ? "kills.vehicle" : "kills.prop" );

		if ( tags.Has( DamageTags.Explosion ) )
		{
			AddFromHost( "kills.explosion" );

			// a blast damages everything in range in the same tick
			if ( blastTime != Time.Now )
			{
				blastTime = Time.Now;
				blastKills = 0;
			}

			if ( ++blastKills == MultiKillCount )
				AddFromHost( "kills.explosion.multi" );
		}
	}

	void Local.IPlayerEvents.OnPhysgun( PlayerPhysgunEvent e )
	{
		Add( e.Action switch
		{
			PhysgunAction.Grab => "physgun.grab",
			PhysgunAction.Freeze => "physgun.freeze",
			_ => "physgun.launch",
		} );
	}

	void IToolActionEvents.OnPostToolAction( IToolActionEvents.PostActionData e )
	{
		if ( e.Player != Network.Owner || !e.Tool.IsValid() ) return;

		var name = e.Tool.GetType().Name;
		if ( name.EndsWith( "Tool" ) ) name = name[..^4];

		AddFromHost( $"tool.{name.ToLowerInvariant()}.use" );
	}

	void Global.IUndoEvents.OnUndone( UndoEvent e )
	{
		if ( e.Client != Network.Owner ) return;

		AddFromHost( "undo" );
	}
}
