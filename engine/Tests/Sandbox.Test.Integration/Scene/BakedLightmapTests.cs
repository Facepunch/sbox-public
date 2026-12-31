using System;
using Sandbox.Tasks;

namespace SceneTests;

/// <summary>
/// A whole bake on the GPU (<see cref="BakedLightmap"/>), kept in memory.
/// </summary>
[TestClass]
public class BakedLightmapTests
{
	/// <summary>
	/// A terrain is traced like any other surface though it isn't lightmapped: one over a floor shadows it from the sun.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void TerrainShadowsTheFloor( bool terrain )
	{
		TestGraphics.Require();

		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			scene.LightingMode = SceneLightingMode.Lightmap;
			var lightmap = scene.Lightmap;
			lightmap.Size = BakedLightmap.LightmapSize.Size512;
			lightmap.Quality = BakedLightmap.BakeQuality.Low;
			lightmap.Denoise = false;
			lightmap.Bounces = 0;

			var sun = scene.CreateObject();
			sun.WorldRotation = Rotation.LookAt( Vector3.Down );
			sun.AddComponent<DirectionalLight>();

			var floor = scene.CreateObject().AddComponent<MeshComponent>();
			var mesh = floor.Mesh = new PolygonMesh();
			mesh.AddFace( mesh.AddVertex( new Vector3( -128, -128, 0 ) ), mesh.AddVertex( new Vector3( 128, -128, 0 ) ), mesh.AddVertex( new Vector3( 128, 128, 0 ) ), mesh.AddVertex( new Vector3( -128, 128, 0 ) ) );

			if ( terrain )
			{
				var storage = new TerrainStorage();
				storage.SetResolution( 32 );
				storage.TerrainSize = 1024;
				storage.TerrainHeight = 100;

				var go = scene.CreateObject();
				go.WorldPosition = new Vector3( -512, -512, 64 );
				go.AddComponent<Terrain>().Storage = storage;
			}

			SyncContext.RunBlocking( lightmap.Bake( null ) );

			// Every luxel, the ones with the sun (light 0) in their first channel, which holds how much of it reaches them
			var indices = lightmap.Textures.Indices.GetPixels();
			var strengths = lightmap.Textures.Strengths.GetPixels();
			var luxels = Enumerable.Range( 0, indices.Length ).Where( i => indices[i].r == 0 ).Select( i => (int)strengths[i].r ).ToArray();
			Assert.IsTrue( luxels.Length > 1 << 16, $"more luxels than one row of the resolve dispatch ({luxels.Length})" );

			if ( terrain ) Assert.IsTrue( luxels.Max() < 8, $"the terrain overhead shadows the floor ({luxels.Max()})" );
			else Assert.IsTrue( luxels.Min() > 240, $"the sun reaches all of the open floor ({luxels.Min()})" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// A self illuminated surface lights what it faces, with no lights in the scene.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void EmissionLightsTheFloor( bool emissive )
	{
		InBake( ( scene, lightmap, floor ) =>
		{
			var material = Material.Create( "bake_panel", "shaders/standard.shader" );
			if ( emissive ) material.SetFeature( "F_SELF_ILLUM", 1 );

			// Facing down at the floor
			var panel = scene.CreateObject().AddComponent<MeshComponent>();
			var mesh = panel.Mesh = new PolygonMesh();
			var face = mesh.AddFace( mesh.AddVertex( new Vector3( -64, 64, 64 ) ), mesh.AddVertex( new Vector3( 64, 64, 64 ) ), mesh.AddVertex( new Vector3( 64, -64, 64 ) ), mesh.AddVertex( new Vector3( -64, -64, 64 ) ) );
			mesh.SetFaceMaterial( face, material );
		}, ( lightmap, floor ) =>
		{
			var lit = lightmap.Textures.Irradiance.GetPixels().Max( x => Math.Max( x.r, Math.Max( x.g, x.b ) ) );
			if ( emissive ) Assert.IsTrue( lit > 16, $"the panel lights the floor ({lit})" );
			else Assert.AreEqual( 0, (int)lit, "nothing lights the floor" );
		} );
	}

	/// <summary>
	/// Undo can bring back a place in the lightmap from before the bake, which is another's in this one: it leaves the bake.
	/// </summary>
	[TestMethod]
	public void AnOldPlaceLeavesTheBake()
	{
		InBake( null, ( lightmap, floor ) =>
		{
			var placed = floor.LightmapOffset;
			Assert.IsNotNull( placed );

			floor.LightmapOffset = placed.Value + 8;
			Assert.IsNull( floor.LightmapOffset, "a place this bake didn't give it" );

			floor.LightmapOffset = placed;
			Assert.AreEqual( placed, floor.LightmapOffset, "the place this bake gave it" );
		} );
	}

	// A floor 256 units across at the origin, baked
	static void InBake( Action<Scene, BakedLightmap, MeshComponent> setup, Action<BakedLightmap, MeshComponent> check )
	{
		TestGraphics.Require();

		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			scene.LightingMode = SceneLightingMode.Lightmap;
			var lightmap = scene.Lightmap;
			lightmap.Size = BakedLightmap.LightmapSize.Size512;
			lightmap.Quality = BakedLightmap.BakeQuality.Low;
			lightmap.Denoise = false;
			lightmap.Bounces = 0;

			var floor = scene.CreateObject().AddComponent<MeshComponent>();
			var mesh = floor.Mesh = new PolygonMesh();
			mesh.AddFace( mesh.AddVertex( new Vector3( -128, -128, 0 ) ), mesh.AddVertex( new Vector3( 128, -128, 0 ) ), mesh.AddVertex( new Vector3( 128, 128, 0 ) ), mesh.AddVertex( new Vector3( -128, 128, 0 ) ) );

			setup?.Invoke( scene, lightmap, floor );
			SyncContext.RunBlocking( lightmap.Bake( null ) );
			check( lightmap, floor );
		}
		finally
		{
			scene.Destroy();
		}
	}
}
