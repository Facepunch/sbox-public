namespace SceneTests;

/// <summary>
/// A scene object lit from a bake (<c>SceneObject.SetLightmap</c>), which has no native object: every draw reads its
/// lightmaps and it isn't lit from probe volumes, through material changes too, until it's lit normally again.
/// </summary>
[TestClass]
public class SceneObjectLightmapTests
{
	static System.Collections.Generic.List<SceneObjectDraw> Draws( SceneObject so )
	{
		var draws = new System.Collections.Generic.List<SceneObjectDraw>();
		so.GetDraws( draws );
		return draws;
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void LightmappedModelRendererCanBePicked( bool transformed )
	{
		TestGraphics.Require();

		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			scene.LightingMode = SceneLightingMode.Lightmap;
			scene.Lightmap.LuxelSize = 4;
			scene.Lightmap.Textures = new LightmapTextures( Texture.White, Texture.White, Texture.Black, Texture.White );

			var go = scene.CreateObject();
			go.IsStatic = true;
			go.WorldTransform = transformed
				? new Transform( new Vector3( 100, 200, 300 ), Rotation.From( 20, 30, 10 ), new Vector3( 2, 3, 4 ) )
				: Transform.Zero;
			var renderer = go.AddComponent<ModelRenderer>();
			renderer.Model = Model.Load( "models/dev/box.vmdl" );
			renderer.LightmapOffset = new Vector2( 16, 32 );

			Assert.AreNotSame( renderer.Model, renderer.SceneObject.Model, "draws the unwrapped lightmapped copy" );
			Assert.IsNotNull( renderer.SceneObject.Lightmap );

			var bounds = renderer.Model.Bounds;
			var from = go.WorldTransform.PointToWorld( bounds.Center.WithZ( bounds.Maxs.z + 100 ) );
			var to = go.WorldTransform.PointToWorld( bounds.Center.WithZ( bounds.Mins.z - 100 ) );
			var trace = scene.Trace.Ray( from, to ).UsePhysicsWorld( false );
			trace.IncludeRenderMeshes = true;
			trace.CullMode = 2;

			var hit = trace.Run();
			Assert.IsTrue( hit.Hit, "editor picking hits the lightmapped render mesh without a collider" );
			Assert.AreSame( renderer, hit.Component );
			Assert.AreSame( go, hit.GameObject );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void LightmappedGeometryTracesEveryDraw()
	{
		TestGraphics.Require();

		var material = Material.Load( "materials/default/white.vmat" );
		var draws = Enumerable.Range( 0, 2 ).Select( i => new Sandbox.Rendering.LightmapGeometry.Draw(
			material,
			[
				new Vertex { Position = new Vector3( i * 100, 0, 0 ), Normal = Vector3.Up },
				new Vertex { Position = new Vector3( i * 100 + 32, 0, 0 ), Normal = Vector3.Up },
				new Vertex { Position = new Vector3( i * 100, 32, 0 ), Normal = Vector3.Up }
			],
			[0, 1, 2], i == 1, [Vector2.Zero, Vector2.Right, Vector2.Up] ) ).ToArray();
		var model = Sandbox.Rendering.LightmapGeometry.Build( draws, new Vector2( 16, 32 ), x => x );
		var world = new SceneWorld();
		try
		{
			var so = new SceneObject( world, model );
			for ( int i = 0; i < draws.Length; i++ )
			{
				var hit = world.Trace.Ray( new Vector3( i * 100 + 8, 8, 100 ), new Vector3( i * 100 + 8, 8, -100 ) ).Run();
				Assert.IsTrue( hit.Hit, $"draw {i} has trace geometry" );
			}

			Assert.IsFalse( world.Trace.Ray( new Vector3( 60, 8, 100 ), new Vector3( 60, 8, -100 ) ).Run().Hit,
				"the gap between draws is not selectable" );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void LightmappedObjectsReadTheirLightmapsAndNoProbes()
	{
		var world = new SceneWorld();
		try
		{
			var so = new SceneObject( world, Model.Load( "models/dev/box.vmdl" ) );
			Assert.IsTrue( so.ResolvesDraws, "made by managed code" );
			Assert.IsTrue( so.Flags.NeedsLightProbe, "its material asks for a probe volume" );
			Assert.IsTrue( Draws( so ).Count > 0 && Draws( so ).All( x => !x.Lightmapped ), "a model's draws aren't lightmapped" );

			var bake = new LightmapTextures( Texture.White, Texture.White, Texture.Black, Texture.White );
			so.SetLightmap( bake );
			Assert.AreSame( bake, so.Lightmap );
			Assert.IsFalse( so.Flags.NeedsLightProbe, "lit from the bake, not a probe volume" );
			Assert.IsTrue( Draws( so ).All( x => x.Lightmapped ), "every draw reads the lightmaps" );

			so.UpdateFlagsBasedOnMaterial();
			Assert.IsFalse( so.Flags.NeedsLightProbe, "its materials don't ask for a probe again while it's lightmapped" );

			so.SetLightmap();
			Assert.IsNull( so.Lightmap );
			Assert.IsTrue( so.Flags.NeedsLightProbe, "lit normally again, its materials decide" );
			Assert.IsTrue( Draws( so ).All( x => !x.Lightmapped ) );

			so.SetLightmap( new LightmapTextures( Texture.White, null, Texture.Black, Texture.White ) );
			Assert.IsNull( so.Lightmap, "a bake missing a texture lights nothing" );
			Assert.IsTrue( so.Flags.NeedsLightProbe );
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// A baked mesh or model scaled after the bake would unwrap to charts of another size in the place the bake gave it,
	/// overlapping its neighbours, so it leaves the bake. Moving or turning it doesn't.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void RescalingLeavesTheBake( bool model )
	{
		if ( model ) TestGraphics.Require();

		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			scene.LightingMode = SceneLightingMode.Lightmap;
			scene.Lightmap.LuxelSize = 4;
			scene.Lightmap.Textures = new LightmapTextures( Texture.White, Texture.White, Texture.Black, Texture.White );

			var go = scene.CreateObject();
			go.IsStatic = true;
			Component baked;
			if ( model )
			{
				var renderer = go.AddComponent<ModelRenderer>();
				renderer.Model = Model.Load( "models/dev/box.vmdl" );
				renderer.LightmapOffset = new Vector2( 16, 32 );
				Assert.IsNotNull( renderer.SceneObject.Lightmap );
				baked = renderer;
			}
			else
			{
				var mesh = go.AddComponent<MeshComponent>();
				mesh.Mesh = new PolygonMesh();
				mesh.Mesh.AddFace( mesh.Mesh.AddVertex( Vector3.Zero ), mesh.Mesh.AddVertex( new Vector3( 16, 0, 0 ) ), mesh.Mesh.AddVertex( new Vector3( 16, 16, 0 ) ) );
				mesh.LightmapOffset = new Vector2( 16, 32 );
				baked = mesh;
			}

			Vector2? Offset() => model ? ((ModelRenderer)baked).LightmapOffset : ((MeshComponent)baked).LightmapOffset;

			go.WorldTransform = new Transform( new Vector3( 100, 200, 300 ), Rotation.From( 20, 30, 10 ) );
			Assert.AreEqual( new Vector2( 16, 32 ), Offset(), "moved and turned it keeps its place" );

			go.WorldScale = 2;
			Assert.IsNull( Offset(), "rescaled it leaves the bake" );
		}
		finally
		{
			scene.Destroy();
		}
	}
}
