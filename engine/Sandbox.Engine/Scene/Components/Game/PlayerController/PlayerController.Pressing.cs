namespace Sandbox;

public sealed partial class PlayerController : Component
{
	/// <summary>
	/// The object we're currently looking at
	/// </summary>
	public Component Hovered { get; set; }

	/// <summary>
	/// The object we're currently using by holding down USE
	/// </summary>
	public Component Pressed { get; set; }

	/// <summary>
	/// The tooltip of the currently hovered Pressable object
	/// </summary>
	public List<IPressable.Tooltip> Tooltips { get; } = new List<IPressable.Tooltip>();

	/// <summary>
	/// Called in Update when Using is enabled
	/// </summary>
	public void UpdateLookAt()
	{
		Tooltips.Clear();

		if ( !EnablePressing )
			return;

		if ( Pressed.IsValid() )
		{
			UpdatePressed();
			return;
		}

		UpdateHovered();
	}

	/// <summary>
	/// Called every frame to update our pressed object
	/// </summary>
	void UpdatePressed()
	{
		if ( string.IsNullOrWhiteSpace( UseButton ) )
			return;

		var pressedTarget = Pressed;
		if ( !pressedTarget.IsValid() || pressedTarget.GameObject.IsDestroyed )
		{
			StopPressing();
			return;
		}

		//DebugOverlay.Text( Pressed.WorldPosition, $"Using: {Pressed}" );

		// keep pressing while use is down
		bool keepPressing = Input.Down( UseButton );

		// unless the IPressable says it wants to stop
		if ( keepPressing && pressedTarget is IPressable pressable )
		{
			var @event = new IPressable.Event { Ray = EyeTransform.ForwardRay, Source = this };
			var tooltipResult = pressable.GetTooltip( @event );
			if ( Pressed != pressedTarget ) return;
			if ( !pressedTarget.IsValid() || pressedTarget.GameObject.IsDestroyed )
			{
				StopPressing();
				return;
			}
			if ( tooltipResult is { } tooltip )
			{
				tooltip.Pressable = pressable;
				Tooltips.Add( tooltip );
			}
			keepPressing = pressable.Pressing( @event );
		}

		if ( Pressed != pressedTarget ) return;
		if ( !pressedTarget.IsValid() || pressedTarget.GameObject.IsDestroyed )
		{
			StopPressing();
			return;
		}

		if ( GetDistanceFromGameObject( pressedTarget.GameObject, EyePosition ) > ScaledReachLength )
		{
			keepPressing = false;
		}

		if ( !keepPressing )
		{
			StopPressing();
		}
	}

	/// <summary>
	/// <see cref="ReachLength"/> scaled with the player.
	/// </summary>
	float ScaledReachLength => ReachLength * MathF.Abs( WorldTransform.UniformScale );

	float GetDistanceFromGameObject( GameObject obj, Vector3 point )
	{
		float distance = Vector3.DistanceBetween( obj.WorldPosition, EyePosition );

		foreach ( var c in Pressed.GetComponentsInChildren<Collider>() )
		{
			var closestPoint = c.FindClosestPoint( EyePosition );
			var dist = Vector3.DistanceBetween( closestPoint, EyePosition );

			if ( dist < distance )
			{
				distance = dist;
			}
		}

		return distance;
	}

	/// <summary>
	/// Called every frame to update our hovered status, unless it's being pressed
	/// </summary>
	void UpdateHovered()
	{
		SwitchHovered( TryGetLookedAt() );

		//DebugOverlay.Text( Hovered.WorldPosition, $"Looking: {Hovered}" );

		// We are pressing "use", so press our hovered component
		if ( Input.Pressed( UseButton ) )
		{
			StartPressing( Hovered );
		}
	}

	/// <summary>
	/// Stop pressing. Pressed will become null.
	/// </summary>
	public void StopPressing()
	{
		if ( !Pressed.IsValid() )
			return;

		IEvents.PostToGameObject( GameObject, x => x.StopPressing( Pressed ) );

		if ( Pressed is IPressable pressable )
		{
			pressable.Release( new IPressable.Event { Ray = EyeTransform.ForwardRay, Source = this } );
		}

		Pressed = default;
	}

	/// <summary>
	/// Start pressing a target component. This is called automatically when Use is pressed.
	/// </summary>
	public void StartPressing( Component obj )
	{
		StopPressing();

		if ( !obj.IsValid() )
		{
			IEvents.PostToGameObject( GameObject, x => x.FailPressing() );
			return;
		}

		var pressable = obj.GetComponent<IPressable>();
		if ( pressable is not null )
		{
			if ( !pressable.CanPress( new IPressable.Event { Ray = EyeTransform.ForwardRay, Source = this } ) )
			{
				IEvents.PostToGameObject( GameObject, x => x.FailPressing() );
				return;
			}

			pressable.Press( new IPressable.Event { Ray = EyeTransform.ForwardRay, Source = this } );
		}

		Pressed = obj;

		IEvents.PostToGameObject( GameObject, x => x.StartPressing( obj ) );
	}

	/// <summary>
	/// Called every frame with the component we're looking at - even if it's null
	/// </summary>
	void SwitchHovered( Component obj )
	{
		var ev = new IPressable.Event { Ray = EyeTransform.ForwardRay, Source = this };

		// Didn't change
		if ( Hovered == obj )
		{
			if ( Hovered is IPressable stillHovering )
			{
				stillHovering.Look( ev );
			}

			return;
		}

		// Stop hovering old one
		if ( Hovered is IPressable stoppedHovering )
		{
			stoppedHovering.Blur( ev );
			Hovered = default;
		}

		Hovered = obj;

		// Start hovering new one
		if ( Hovered is IPressable startedHovering )
		{
			startedHovering.Hover( ev );
			startedHovering.Look( ev );
		}
	}

	readonly List<SceneTraceResult> _lookHits = new();
	readonly List<IPressable> _pressables = new();
	GameObject _lookHitObject;
	Component _lookFound;

	/// <summary>
	/// Get the best component we're looking at. We don't just return any old component, by default
	/// we only return components that implement IPressable. Components can implement GetUsableComponent
	/// to search and provide better alternatives.
	/// </summary>
	Component TryGetLookedAt()
	{
		// Search with a ray first, and if that doesn't hit anything
		// use a bigger sphere until it's 4inches wide. This means that
		// when looking through holes we'll be able to use stuff, but also
		// when trying to use smaller things it won't be so fiddly. This is
		// what we did in Rust and it worked great.
		var forward = Mode is null ? EyeAngles.Forward : EyeTransform.Forward;

		// How far the ray pass got before a solid stopped it. The sphere passes mustn't sweep past that.
		var reach = ScaledReachLength;

		for ( float f = 0.0f; f <= 4.0f; f += 2.0f )
		{
			// A sphere's surface leads its center by its radius, so stop the center that far short of the reach.
			// Otherwise a sphere pass sweeps its surface past a solid the ray stopped at, and finds pressables behind it.
			var length = MathF.Min( ScaledReachLength, reach ) - f;

			// No room for this sphere in front of the solid (or no reach at all). Bigger spheres would have even less.
			if ( length <= 0.0f )
				break;

			var hits = _lookHits;
			Scene.RunTraceAll( Scene.Trace
							.Ray( EyePosition, EyePosition + forward * length )
							.IgnoreGameObjectHierarchy( GameObject )
							.Radius( f )
							.HitTriggers(), hits );

			foreach ( var hit in hits )
			{
				// Get the GameObject of the collider, not the physics body
				var hitObject = hit.Collider?.GameObject ?? hit.GameObject;

				if ( !hitObject.IsValid() )
					continue;

				// Allow our other components to provide something
				_lookHitObject = hitObject;
				_lookFound = default;
				GameObject.Components.ExecuteEnabledInSelfAndDescendants<IEvents, PlayerController>( this, static ( x, pc ) => pc._lookFound = x.GetUsableComponent( pc._lookHitObject ) ?? pc._lookFound );
				var foundComponent = _lookFound;
				_lookHitObject = null;
				_lookFound = null;

				if ( foundComponent.IsValid() )
					return foundComponent;

				// Check for IPressable components
				// Into reusable storage: this runs every frame for every player
				_pressables.Clear();
				hitObject.Components.GetAll( _pressables, FindMode.InSelf | FindMode.InAncestors | FindMode.Enabled );
				for ( int i = 0; i < _pressables.Count; i++ )
				{
					var c = _pressables[i];
					var @event = new IPressable.Event { Ray = EyeTransform.ForwardRay, Source = this };

					var canPress = c.CanPress( @event );

					if ( c.GetTooltip( @event ) is { } tt )
					{
						tt.Enabled = tt.Enabled && canPress;
						tt.Pressable = c;

						Tooltips.Add( tt );
					}

					if ( !canPress )
						continue;

					return c as Component;
				}

				// If we hit a non-trigger and found nothing pressable, we should stop
				// This prevents looking through solid objects
				// WorldPhysics is not a standard Collider
				if ( f == 0.0f && (hit.Collider is null || !hit.Collider.IsTrigger) )
					reach = hit.Distance; // The ray stopped at this solid, so the sphere passes can't reach past it

				if ( hit.Collider is null || !hit.Collider.IsTrigger )
					break;
			}
		}

		return default;
	}
}
