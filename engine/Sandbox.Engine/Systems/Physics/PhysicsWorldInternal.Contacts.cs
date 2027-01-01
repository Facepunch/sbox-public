namespace Sandbox;

internal abstract partial class PhysicsWorldInternal
{
	internal enum IntersectionEventType_t
	{
		TouchBegin,
		TouchEnd,
		TouchPersists,
		Hit,
		TriggerBegin,
		TriggerEnd,
	}

	internal Action<Collision> OnIntersectionStart { get; set; }
	internal Action<Collision> OnIntersectionHit { get; set; }
	internal Action<CollisionStop> OnIntersectionEnd { get; set; }
	internal Action<Collision> OnIntersectionUpdate { get; set; }
	internal Action<PhysicsBody> OnBodyOutOfBounds { get; set; }
	internal Action<PhysicsBody> OnBodyFellAsleep { get; set; }

	/// <summary>
	/// Tell the world's and both bodies' listeners about a contact or trigger event.
	/// </summary>
	private protected void DispatchIntersection( IntersectionEventType_t reason, in PhysicsContact.Target a, in PhysicsContact.Target b, in PhysicsContact c )
	{
		// A handler earlier in the batch may have deleted one of these, so skip the event
		if ( !a.Body.IsValid() || !b.Body.IsValid() || !a.Shape.IsValid() || !b.Shape.IsValid() )
			return;

		// Resolve each side once, the scene and both bodies get the same sources
		var sa = new CollisionSource( a );
		var sb = new CollisionSource( b );

		if ( reason == IntersectionEventType_t.TouchBegin )
		{
			var ab = new Collision( sa, sb, c );
			OnIntersectionStart?.InvokeWithWarning( ab );
			a.Body.DispatchIntersectionStart( ab );
			b.Body.DispatchIntersectionStart( new Collision( sb, sa, c ) { Normal = -c.Normal } );
		}
		else if ( reason == IntersectionEventType_t.Hit )
		{
			OnIntersectionHit?.InvokeWithWarning( new Collision( sa, sb, c ) );
		}
		else if ( reason == IntersectionEventType_t.TouchEnd )
		{
			var ab = new CollisionStop( sa, sb );
			OnIntersectionEnd?.InvokeWithWarning( ab );
			a.Body.DispatchIntersectionEnd( ab );
			b.Body.DispatchIntersectionEnd( new CollisionStop( sb, sa ) );
		}
		else if ( reason == IntersectionEventType_t.TouchPersists )
		{
			var ab = new Collision( sa, sb, c );
			OnIntersectionUpdate?.InvokeWithWarning( ab );
			a.Body.DispatchIntersectionUpdate( ab );
			b.Body.DispatchIntersectionUpdate( new Collision( sb, sa, c ) { Normal = -c.Normal } );
		}
		else if ( reason == IntersectionEventType_t.TriggerBegin )
		{
			a.Body.DispatchTriggerBegin( sa, sb );
			b.Body.DispatchTriggerBegin( sb, sa );
		}
		else if ( reason == IntersectionEventType_t.TriggerEnd )
		{
			a.Body.DispatchTriggerEnd( sa, sb );
			b.Body.DispatchTriggerEnd( sb, sa );
		}
	}
}
