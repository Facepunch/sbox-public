using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Physics;

namespace PhysicsTests;

/// <summary>
/// <see cref="Box3dWorld"/> draws the same debug overlay as native physics did.
/// </summary>
[TestClass]
public class Box3dDebugDrawTests
{
	static readonly string[] ConVars = ["physics_debug_draw", "physics_debug_draw_mass", "physics_debug_draw_contacts", "physics_debug_draw_joints", "physics_debug_draw_bounds"];

	static void Populate( PhysicsWorld world )
	{
		Box3dBodyTests.SetMaterial( world.Body.AddBoxShape( Vector3.Down * 10, Rotation.Identity, new Vector3( 500, 500, 10 ) ) );

		PhysicsBody Add( Vector3 position, Func<PhysicsBody, PhysicsShape> shape )
		{
			var body = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Dynamic, Position = position };
			Box3dBodyTests.SetMaterial( shape( body ) );
			return body;
		}

		var box = Add( new Vector3( 0, 0, 12 ), x => x.AddBoxShape( Vector3.Zero, Rotation.Identity, 10 ) );
		var sphere = Add( new Vector3( 50, 0, 12 ), x => x.AddSphereShape( new Vector3( 1, 2, 3 ), 8 ) );
		Add( new Vector3( 100, 0, 20 ), x => x.AddCapsuleShape( Vector3.Down * 8, Vector3.Up * 8, 6 ) );
		PhysicsJoint.CreateHinge( new PhysicsPoint( box, new Vector3( 25, 0, 0 ) ), new PhysicsPoint( sphere, new Vector3( -25, 0, 0 ) ) );
	}

	static Dictionary<string, (int Count, BBox Bounds)> Draw( string conVar, Action<PhysicsWorld> populate )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var world = Box3dWorldTests.CreateWorld();
		try
		{
			world._world.Scene = scene;
			populate( world );
			for ( int i = 0; i < 5; i++ ) world.Step( 1 / 60f );

			ConVarSystem.SetValue( conVar, "1", true );
			world.DebugDraw();

			var drawn = new Dictionary<string, (int, BBox)>();
			foreach ( var so in scene.SceneWorld.InternalSceneObjects.Where( x => x.IsValid() && x.RenderingEnabled ) )
			{
				if ( so is SceneDynamicObject { ManagedVertices: { Count: > 0 } vertices } lines )
					drawn.Add( $"{lines.ManagedPrimitiveType} {lines.RenderLayer}", (vertices.Count, BBox.FromPoints( vertices.Select( x => x.Position ) )) );
				else if ( so is SceneMeshObject mesh )
					drawn.Add( $"mesh {mesh.IndexCount}", (mesh.IndexCount, mesh.Bounds) );
				else if ( so is SceneCustomObject )
					drawn["text"] = (drawn.GetValueOrDefault( "text" ).Item1 + 1, default);
			}
			return drawn;
		}
		finally
		{
			ConVarSystem.SetValue( conVar, "0", true );
			world.Delete();
			scene.Destroy();
		}
	}

	static void Add( PhysicsRecording recording, string conVar, Action<PhysicsWorld> populate )
	{
		var drawn = Draw( conVar, populate );
		Assert.IsTrue( drawn.Count > 0, $"{conVar} drew nothing" );
		foreach ( var (name, (count, bounds)) in drawn.OrderBy( x => x.Key, StringComparer.Ordinal ) )
			recording.Add( $"{conVar} {name}", count, bounds.Mins.x, bounds.Mins.y, bounds.Mins.z, bounds.Maxs.x, bounds.Maxs.y, bounds.Maxs.z );
	}

	[TestMethod]
	public void DebugDrawMatchesNative()
	{
		var recording = new PhysicsRecording();
		foreach ( var conVar in ConVars )
			Add( recording, conVar, Populate );
		recording.Check( 0.05f );
	}

	[TestMethod]
	public void CollisionMeshesMatchNative()
	{
		TestGraphics.Require();

		var recording = new PhysicsRecording();
		Add( recording, ConVars[0], world => world.Body.AddMeshShape( (List<Vector3>)[new( -20, -20, 0 ), new( 20, -20, 0 ), new( 20, 20, 5 ), new( -20, 20, 0 )], (List<int>)[0, 1, 2, 0, 2, 3] ) );

		var heights = Enumerable.Range( 0, 64 ).Select( x => (ushort)(x * 500) ).ToArray();
		Add( recording, ConVars[0], world => world.Body.AddHeightFieldShape( heights, new byte[64], 8, 8, 20, 0.01f ) );
		recording.Check( 0.05f );
	}
}
