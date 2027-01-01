using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Clutter;

namespace SceneTests.Components;

/// <summary>Where clutter grows on a terrain, by its materials.</summary>
[TestClass]
public class ClutterScattererTests
{
	const float Size = 6400;

	readonly TerrainMaterial _west = new(), _east = new();

	// Flat ground, half of it each material
	Terrain Ground( Scene scene )
	{
		var storage = new TerrainStorage();
		storage.SetResolution( 64 );
		storage.TerrainSize = Size;
		storage.TerrainHeight = 1000;
		storage.HeightMap.AsSpan().Fill( ushort.MaxValue / 2 );
		storage.Materials.Add( _west );
		storage.Materials.Add( _east );
		for ( int i = 0; i < storage.ControlMap.Length; i++ )
			storage.ControlMap[i] = new CompactTerrainMaterial( (byte)(i % 64 >= 32 ? 1 : 0) ).Packed;

		var terrain = scene.CreateObject().Components.Create<Terrain>();
		terrain.Storage = storage;
		return terrain;
	}

	TerrainMaterialScatterer Scatterer( float west = 1, float east = 1 ) => new()
	{
		Density = 1,
		UseFallback = false,
		Mappings = [new() { Material = _west, Density = west, EntryIndices = [0] }, new() { Material = _east, Density = east, EntryIndices = [0] }],
	};

	static void WithScene( Action<Scene> test )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			test( scene );
		}
		finally
		{
			scene.Destroy();
			scene.ProcessDeletes();
		}
	}

	List<ClutterInstance> Scatter( TerrainMaterialScatterer scatterer )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			Ground( scene );
			var clutter = new ClutterDefinition { Entries = [new() { Model = Model.Cube }], Scatterer = scatterer };
			return scatterer.Scatter( new BBox( Vector3.Zero, new Vector3( Size, Size, 1000 ) ), clutter, 5, scene, new BBox( new Vector3( -100 ), new Vector3( Size ) ) );
		}
		finally
		{
			scene.Destroy();
			scene.ProcessDeletes();
		}
	}

	static int East( IEnumerable<ClutterInstance> instances ) => instances.Count( x => x.Transform.Position.x > Size / 2 );

	[TestMethod]
	public void MaterialsHaveTheirOwnDensities()
	{
		var full = Scatter( Scatterer() );
		Assert.IsTrue( full.Count > 1000, $"{full.Count} instances" );
		Assert.AreEqual( 0.5f, East( full ) / (float)full.Count, 0.05f );

		var thinner = Scatter( Scatterer( east: 0.25f ) );
		Assert.AreEqual( East( full ) * 0.25f, East( thinner ), full.Count * 0.03f );
		Assert.AreEqual( full.Count - East( full ), thinner.Count - East( thinner ), full.Count * 0.02f, "the other one's is the same" );

		Assert.AreEqual( 0, East( Scatter( Scatterer( east: 0 ) ) ) );
	}

	[TestMethod]
	public void PartlyCoveredGroundHasClearings()
	{
		var full = Scatter( Scatterer() );
		var scatterer = Scatterer();
		(scatterer.Coverage, scatterer.PatchSize, scatterer.PatchSeed) = (0.4f, 1000, 3);
		var some = Scatter( scatterer );

		// Fewer than the covered ground has room for, as patches thin out at their edges
		Assert.IsTrue( some.Count > full.Count * 0.2f && some.Count < full.Count * 0.42f, $"{some.Count} of {full.Count}" );

		var patches = TerrainMaterialScatterer.CreatePatches( 3, 1000 );
		foreach ( var position in some.Select( x => x.Transform.Position ) )
			Assert.IsTrue( TerrainMaterialScatterer.PatchDensity( patches.Sample( position.x, position.y ), 0.4f ) > 0, $"{position} is in a clearing" );
	}

	[TestMethod]
	public void ClutterBetweenPatchesFillsInRoundThem()
	{
		var full = Scatter( Scatterer() );
		var scatterer = Scatterer();
		(scatterer.Coverage, scatterer.PatchSize, scatterer.PatchSeed) = (0.4f, 1000, 3);
		var inside = Scatter( scatterer );
		scatterer.BetweenPatches = true;
		var between = Scatter( scatterer );

		Assert.AreEqual( full.Count, inside.Count + between.Count, full.Count * 0.05f, "together they're as dense as without patches" );

		var patches = TerrainMaterialScatterer.CreatePatches( 3, 1000 );
		foreach ( var position in between.Select( x => x.Transform.Position ) )
			Assert.IsTrue( TerrainMaterialScatterer.PatchDensity( patches.Sample( position.x, position.y ), 0.4f ) < 1, $"{position} is in the middle of a patch" );
	}

	/// <summary>Clutter scatters again when its definition's hash changes.</summary>
	[TestMethod]
	public void ChangesToPatchesAndDensitiesScatterAgain()
	{
		var hashes = new HashSet<int>();
		var scatterer = Scatterer();
		void Changed( string what ) => Assert.IsTrue( hashes.Add( new ClutterDefinition { Scatterer = scatterer }.GetHashCode() ), what );

		Changed( "to begin with" );
		scatterer.Coverage = 0.5f;
		Changed( "coverage" );
		scatterer.PatchSize = 900;
		Changed( "patch size" );
		scatterer.PatchSeed = 9;
		Changed( "patch seed" );
		scatterer.BetweenPatches = true;
		Changed( "between patches" );
		scatterer.Mappings[1].Density = 0.5f;
		Changed( "a material's density" );
	}

	/// <summary>Clutter scattered for one terrain doesn't grow on another that has the same materials.</summary>
	[TestMethod]
	public void ClutterCanKeepToItsTerrain()
	{
		WithScene( scene =>
		{
			var terrain = Ground( scene );
			Ground( scene ).WorldPosition = new Vector3( Size, 0, 0 );
			var child = new GameObject( terrain.GameObject );

			var scatterer = Scatterer();
			var clutter = new ClutterDefinition { Entries = [new() { Model = Model.Cube }], Scatterer = scatterer };
			int Beside( GameObject parent )
			{
				var bounds = new BBox( Vector3.Zero, new Vector3( Size * 2, Size, 1000 ) );
				var instances = parent is null ? scatterer.Scatter( bounds, clutter, 5, scene, bounds.Grow( 100 ) ) : scatterer.ScatterUnder( parent, bounds, clutter, 5, bounds.Grow( 100 ) );
				return instances.Count( x => x.Transform.Position.x > Size );
			}

			Assert.IsTrue( Beside( child ) > 100 );
			scatterer.ParentTerrainOnly = true;
			Assert.AreEqual( 0, Beside( child ) );
			Assert.AreEqual( 0, Beside( scene.CreateObject() ), "it isn't on a terrain" );
			Assert.IsTrue( Beside( null ) > 100, "it's placed by hand" );
		} );
	}

	// Clutter that has collision, on a terrain with a camera over the middle of it
	ClutterComponent Solid( Terrain terrain, ClutterComponent.ClutterMode mode )
	{
		var camera = terrain.Scene.CreateObject().Components.Create<CameraComponent>();
		camera.WorldPosition = new Vector3( Size / 2, Size / 2, 1500 );
		terrain.Scene.UpdateMainCamera();

		var scatterer = Scatterer();
		scatterer.Density = 0.2f;
		var clutter = new GameObject( terrain.GameObject ).Components.Create<ClutterComponent>();
		clutter.Mode = mode;
		clutter.Clutter = new ClutterDefinition
		{
			TileSizeEnum = ClutterDefinition.TileSizeOption.Size1024,
			TileRadius = 2,
			Entries = [new() { Model = Model.Builder.AddCollisionBox( new Vector3( 8 ) ).Create() }],
			Scatterer = scatterer,
		};
		return clutter;
	}

	// Where its collision is once it's all there
	static Vector3[] Bodies( Scene scene )
	{
		for ( int i = 0; i < 40; i++ ) scene.GameTick();
		return [.. scene.PhysicsWorld.Bodies.Where( x => x.Shapes.Any( s => s.Tags.Has( "clutter" ) ) ).Select( x => x.Position )];
	}

	[TestMethod]
	public void VolumesCanBeGeneratedAgain()
	{
		WithScene( scene =>
		{
			var clutter = Solid( Ground( scene ), ClutterComponent.ClutterMode.Volume );
			clutter.Bounds = new BBox( Vector3.Zero, new Vector3( Size / 2, Size / 2, 1000 ) );
			clutter.Generate();
			int count = Bodies( scene ).Length;
			Assert.IsTrue( count > 50, $"{count} bodies" );
			Assert.AreEqual( clutter.Storage.TotalCount, count );

			clutter.Generate();
			Assert.AreEqual( count, Bodies( scene ).Length );

			clutter.Clear();
			Assert.AreEqual( 0, Bodies( scene ).Length );
		} );
	}

	/// <summary>Streamed clutter follows ground that's replaced or moved, as well as ground that's painted.</summary>
	[TestMethod]
	[DataRow( 0 )]
	[DataRow( 45 )]
	public void ClutterFollowsItsTerrain( float pitch )
	{
		WithScene( scene =>
		{
			var terrain = Ground( scene );
			terrain.WorldRotation = Rotation.FromPitch( pitch );
			var clutter = Solid( terrain, ClutterComponent.ClutterMode.Infinite );
			scene.Camera.WorldPosition = terrain.WorldTransform.PointToWorld( new Vector3( Size / 2, Size / 2, 1500 ) );

			void AreAt( float height )
			{
				var bodies = Bodies( scene );
				Assert.IsTrue( bodies.Length > 100, $"{bodies.Length} bodies" );
				foreach ( var position in bodies ) Assert.AreEqual( height, terrain.WorldTransform.PointToLocal( position ).z, 1 );
			}

			AreAt( 500 );
			terrain.TerrainHeight = 6000;
			AreAt( 3000 );

			terrain.Storage.TerrainHeight = 800;
			terrain.Create();
			AreAt( 400 );

			// What was on the old ground goes with it
			terrain.Storage.TerrainSize = Size / 16;
			terrain.Create();
			Assert.AreEqual( 0, Bodies( scene ).Length );
			terrain.Storage.TerrainSize = Size;
			terrain.Create();
			AreAt( 400 );

			terrain.WorldPosition += new Vector3( 0, 0, 222 );
			AreAt( 400 );

			terrain.Enabled = false;
			Assert.AreEqual( 0, Bodies( scene ).Length );
			terrain.Enabled = true;
			AreAt( 400 );

			var storage = terrain.Storage;
			terrain.Storage = null;
			Assert.AreEqual( 0, Bodies( scene ).Length );
			terrain.Storage = storage;
			AreAt( 400 );

			// Other ground of the same size, by the time anything looks
			var other = new TerrainStorage();
			other.SetResolution( storage.Resolution );
			(other.TerrainSize, other.TerrainHeight) = (storage.TerrainSize, storage.TerrainHeight);
			other.Materials.AddRange( storage.Materials );
			other.SetMaps( [.. storage.HeightMap.Select( x => (ushort)(x / 2) )], storage.ControlMap );
			terrain.Enabled = false;
			terrain.Storage = other;
			terrain.Enabled = true;
			AreAt( 200 );
			terrain.Storage = storage;
			AreAt( 400 );

			// However much is said to have changed, only what's there is scattered again
			scene.GetSystem<ClutterGridSystem>().InvalidateTilesInBounds( BBox.FromPositionAndSize( 0, 1e9f ) );
			AreAt( 400 );

			// Without its terrain it doesn't grow on what's under that
			((TerrainMaterialScatterer)clutter.Clutter.Scatterer.Value).ParentTerrainOnly = true;
			Ground( scene ).WorldPosition = new Vector3( 0, 0, -9000 );
			AreAt( 400 );
			clutter.GameObject.SetParent( null );
			Assert.AreEqual( 0, Bodies( scene ).Length );
			clutter.GameObject.SetParent( terrain.GameObject );
			AreAt( 400 );
			terrain.Destroy();
			Assert.AreEqual( 0, Bodies( scene ).Length );
		} );
	}

	/// <summary>
	/// A wood's collision is too much for a frame. What's near the camera has it at once, and the rest get it when there's time.
	/// </summary>
	[TestMethod]
	public void BodiesAwayFromTheCameraWait()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var clutter = new ClutterDefinition { TileSizeEnum = ClutterDefinition.TileSizeOption.Size4096 };
			var layer = new ClutterLayer( new ClutterSettings( 0, clutter ), null, scene.GetSystem<ClutterGridSystem>() );
			var solid = new ClutterEntry { Model = Model.Builder.AddCollisionBox( new Vector3( 8 ) ).Create() };
			for ( int i = 0; i < 40; i++ )
			{
				layer.AddModelInstance( default, new ClutterInstance { Transform = new( new Vector3( i * 100, 0, 0 ) ), Entry = solid } );
				layer.AddModelInstance( default, new ClutterInstance { Transform = new( new Vector3( i * 100, 0, 0 ) ), Entry = new() { Model = solid.Model, EnablePhysics = false } } );
			}

			Vector3 away = new( 50000, 0, 0 );
			int others = scene.PhysicsWorld.Bodies.Count();
			int Update( Vector3? camera, bool time )
			{
				layer.UpdateCollision( camera, 4096, time ? long.MaxValue : 0 );
				return scene.PhysicsWorld.Bodies.Count() - others;
			}

			Assert.AreEqual( 11, Update( Vector3.Zero, time: false ) );
			Assert.AreEqual( 11, Update( Vector3.Zero, time: false ) );
			Assert.AreEqual( 31, Update( new Vector3( 2050, 0, 0 ), time: false ), "it's come near others" );
			Assert.AreEqual( 40, Update( Vector3.Zero, time: true ) );

			Assert.AreEqual( 0, Update( away, time: true ) );
			Assert.AreEqual( 11, Update( Vector3.Zero, time: false ) );
			Assert.AreEqual( 0, Update( away, time: true ), "those that were waiting don't get one" );

			Assert.AreEqual( 40, Update( null, time: false ), "there's no camera to be near" );

			// Those waiting get what was scattered, whatever becomes of its entry
			Assert.AreEqual( 0, Update( away, time: true ) );
			Assert.AreEqual( 11, Update( Vector3.Zero, time: false ) );
			(solid.Model, solid.EnablePhysics) = (null, false);
			Assert.AreEqual( 40, Update( Vector3.Zero, time: true ) );

			layer.ClearAllTiles();
			Assert.AreEqual( 0, Update( null, time: true ) );
		}
		finally
		{
			scene.Destroy();
			scene.ProcessDeletes();
		}
	}
}
