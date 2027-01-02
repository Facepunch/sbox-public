using System;
using System.Collections.Generic;

namespace PhysicsTests;

/// <summary>
/// <see cref="Box3dWorld"/> raises the same contact events as native physics did, with the same details.
/// </summary>
[TestClass]
public class Box3dEventTests
{
	record struct ContactEvent( int Step, string Kind, int Self, int Other, Vector3 Point, Vector3 Normal, float Speed, float Impulse );

	static List<ContactEvent> Record( bool persists, int count, int steps )
	{
		var world = Box3dWorldTests.CreateWorld();
		var events = new List<ContactEvent>();

		try
		{
			var bodies = Box3dWorldTests.Populate( world, count );
			var indices = new Dictionary<PhysicsBody, int> { [world.Body] = -1 };
			for ( int i = 0; i < count; i++ )
			{
				indices[bodies[i]] = i;
				if ( persists && i % 3 == 0 ) bodies[i].EnableTouchPersists = true;
			}

			var step = 0;
			void Add( string kind, PhysicsBody a, PhysicsBody b, PhysicsContact c ) =>
				events.Add( new ContactEvent( step, kind, indices[a], indices[b], c.Point, c.Normal, c.NormalSpeed, c.Impulse ) );

			var inner = world._world;
			inner.OnIntersectionStart = c => Add( "start", c.Self.Body, c.Other.Body, c.Contact );
			inner.OnIntersectionHit = c => Add( "hit", c.Self.Body, c.Other.Body, c.Contact );
			inner.OnIntersectionUpdate = c => Add( "update", c.Self.Body, c.Other.Body, c.Contact );
			inner.OnIntersectionEnd = c => Add( "end", c.Self.Body, c.Other.Body, default );
			inner.OnBodyFellAsleep = b => events.Add( new ContactEvent( step, "asleep", indices[b], 0, default, default, 0, 0 ) );
			inner.OnBodyOutOfBounds = b => events.Add( new ContactEvent( step, "outside", indices[b], 0, default, default, 0, 0 ) );
			bodies[1].OnIntersectionStart = x => events.Add( new ContactEvent( step, "body start", indices[x.Self.Body], indices[x.Other.Body], default, default, 0, 0 ) );
			bodies[1].OnIntersectionEnd = x => events.Add( new ContactEvent( step, "body end", indices[x.Self.Body], indices[x.Other.Body], default, default, 0, 0 ) );

			for ( step = 1; step <= steps; step++ )
			{
				// Something touching disappears, which ends its contacts
				if ( step == steps / 2 ) bodies[2].Shapes.First().Remove();
				if ( step == steps / 2 + 1 ) bodies[3].Remove();
				world.Step( step / 60.0, 1 / 60f, 1 );
			}
		}
		finally
		{
			world.Delete();
		}

		// Updates came out of a hash table in native
		return events.Select( ( e, i ) => (Event: e, Order: e.Kind == "update" ? int.MaxValue : i) )
			.OrderBy( x => x.Event.Step ).ThenBy( x => x.Order )
			.ThenBy( x => x.Event.Self ).ThenBy( x => x.Event.Other ).ThenBy( x => x.Event.Point.x )
			.Select( x => x.Event ).ToList();
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ContactEventsMatchNative( bool persists )
	{
		var events = Record( persists, 60, 180 );

		string[] kinds = persists ? ["start", "hit", "end", "asleep", "body start", "update"] : ["start", "hit", "end", "asleep", "body start"];
		foreach ( var kind in kinds )
			Assert.IsTrue( events.Any( x => x.Kind == kind ), $"The scene has no {kind} events" );

		var recording = new PhysicsRecording();
		foreach ( var e in events.Where( x => x.Kind != "update" || x.Step % 15 == 0 ) )
			recording.Add( $"{e.Step} {e.Kind} {e.Self} {e.Other}", e.Point.x, e.Point.y, e.Point.z, e.Normal.x, e.Normal.y, e.Normal.z, e.Speed, e.Impulse );
		recording.Check( 0.001f, $"{nameof( ContactEventsMatchNative )}.{(persists ? "persists" : "starts")}" );
	}

	/// <summary>
	/// Handlers can remove bodies, step again or delete the world, and one that throws doesn't stop the rest.
	/// </summary>
	[TestMethod]
	public void HandlersCanChangeTheWorld()
	{
		var world = Box3dWorldTests.CreateWorld();
		var bodies = Box3dWorldTests.Populate( world, 100 );

		var starts = 0;
		var nested = false;
		world._world.OnIntersectionStart = c =>
		{
			starts++;
			if ( starts % 5 == 0 ) (c.Self.Body == world.Body ? c.Other : c.Self).Body.Remove();
			if ( starts % 7 == 0 && c.Other.Body.IsValid() && c.Other.Body != world.Body ) c.Other.Body.Shapes.First().Remove();
			if ( starts == 10 )
			{
				nested = true;
				world.Step( 1 / 60f );
			}
			if ( starts % 3 == 0 ) throw new Exception( "test" );
		};

		for ( int i = 0; i < 120 && world.IsValid; i++ )
		{
			world.Step( 1 / 60f );
			if ( i == 100 )
			{
				bodies.First( x => x.IsValid() ).Sleeping = false;
				world._world.OnBodyFellAsleep = _ => world.Delete();
			}
		}

		Assert.IsTrue( nested );
		Assert.IsTrue( starts > 20 );
		if ( world.IsValid ) world.Delete();
	}
}
