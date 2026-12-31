using System.Collections.Generic;

namespace SceneTests.Components;

// Material indices come from game code and scene JSON, native stores overrides in an array indexed by them
[TestClass]
public class ModelRendererMaterialIndexTests
{
	[TestMethod]
	[DataRow( -1 )]
	[DataRow( int.MinValue )]
	[DataRow( 1 << 24 )]
	public void OverrideOutsideTheModelsMaterialsIsIgnored( int index )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var renderer = scene.CreateObject().Components.Create<ModelRenderer>();
		renderer.Model = Model.Builder.AddMesh( ResourceTests.CompiledModelBoundsTests.Triangle() ).Create();
		var material = Material.Load( ResourceTests.CompiledModelBoundsTests.MaterialPath );
		scene.GameTick();
		Assert.IsTrue( renderer.SceneObject.IsValid() );

		renderer.Materials.SetOverride( index, material );
		renderer.Materials.SetOverride( 0, material );

		Assert.AreSame( material, renderer.Materials.GetOverride( 0 ) );
	}

	/// <summary>
	/// One mesh of flat triangles side by side along x from <paramref name="x"/>, facing up, with its trace mesh as the importer
	/// gives a model's LOD 0 draws theirs: one each, in draw order. Each triangle's centroid goes in <paramref name="centroids"/>.
	/// With <paramref name="last"/>, the last triangle is a second draw call of the mesh, of that material.
	/// </summary>
	static void AddTriangles( ModelBuilder builder, Material material, int count, float x, List<Vector3> centroids, Material last = null )
	{
		var mesh = new Mesh( material );
		var positions = new Vector3[count * 3];
		var vertices = new Vertex[count * 3];
		var indices = new int[count * 3];
		for ( int i = 0; i < vertices.Length; i++ )
		{
			var corner = i % 3;
			positions[i] = new Vector3( x + i / 3 * 40 + (corner == 1 ? 32 : 0), corner == 2 ? 32 : 0, 0 );
			vertices[i] = new Vertex { Position = positions[i], Normal = Vector3.Up };
			indices[i] = i;
		}

		for ( int t = 0; t < count; t++ )
			centroids.Add( (positions[t * 3] + positions[t * 3 + 1] + positions[t * 3 + 2]) / 3.0f );

		mesh.CreateVertexBuffer( vertices.Length, vertices );
		mesh.CreateIndexBuffer( indices.Length, indices );
		if ( last is not null )
		{
			mesh.SetIndexRange( 0, indices.Length - 3 );
			mesh.AddSubMesh( last, indices.Length - 3, 3 );
		}

		mesh.Bounds = BBox.FromPoints( positions );
		builder.AddMesh( mesh ).AddTraceMesh( positions, indices );
	}

	/// <summary>
	/// A render mesh trace straight down onto a triangle's centroid, as the editor's material drop traces
	/// (<c>UseRenderMeshes( true )</c>, which only the editor may ask for, without the physics world).
	/// </summary>
	static SceneTraceResult Hover( Scene scene, ModelRenderer renderer, Vector3 centroid )
	{
		var trace = scene.Trace.Ray( centroid.WithZ( 100 ), centroid.WithZ( -100 ) ).UsePhysicsWorld( false );
		trace.IncludeRenderMeshes = true;
		trace.CullMode = 2;
		var hit = trace.Run();
		Assert.IsTrue( hit.Hit, $"the trace onto {centroid} hits" );
		Assert.AreSame( renderer, hit.Component, $"the trace onto {centroid} hits the renderer" );
		return hit;
	}

	/// <summary>
	/// <see cref="ModelRenderer.GetMaterial"/> of the triangle a trace onto each centroid hits.
	/// </summary>
	static Material[] Traced( Scene scene, ModelRenderer renderer, List<Vector3> centroids )
	{
		return centroids.Select( centroid => renderer.GetMaterial( Hover( scene, renderer, centroid ).Triangle ) ).ToArray();
	}

	static (Material White, Material Red, Material Dropped) LoadMaterials()
	{
		var white = Material.Load( "materials/dev/primary_white.vmat" );
		var red = Material.Load( "materials/dev/primary_red.vmat" );
		var dropped = Material.Load( ResourceTests.CompiledModelBoundsTests.MaterialPath );
		Assert.IsNotNull( white );
		Assert.IsNotNull( red );
		Assert.IsNotNull( dropped );
		Assert.AreNotSame( white, red );
		Assert.AreNotSame( white, dropped );
		Assert.AreNotSame( red, dropped );
		return (white, red, dropped);
	}

	// The editor's material drop asks for the material on the triangle a render mesh trace hit
	[TestMethod]
	public void GetMaterialReturnsTheTrianglesMaterialWithoutAnOverride()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var (white, red, dropped) = LoadMaterials();

		var builder = Model.Builder;
		var centroids = new List<Vector3>();
		AddTriangles( builder, white, 2, 0, centroids );
		AddTriangles( builder, red, 1, 80, centroids );

		var renderer = scene.CreateObject().Components.Create<ModelRenderer>();
		renderer.Model = builder.Create();
		scene.GameTick();
		Assert.IsTrue( renderer.SceneObject.IsValid() );

		CollectionAssert.AreEqual( new[] { white, white, red }, Traced( scene, renderer, centroids ), "each traced triangle's own material" );
		Assert.IsNull( renderer.GetMaterial( 3 ), "A triangle past the model's has no material" );
		Assert.IsNull( renderer.GetMaterial(), "Without a triangle it's the override, which isn't set" );

		renderer.SetMaterial( dropped, 0 );
		CollectionAssert.AreEqual( new[] { dropped, dropped, dropped }, Traced( scene, renderer, centroids ), "An override is drawn on every triangle" );

		renderer.SetMaterial( null, 0 );
		CollectionAssert.AreEqual( new[] { white, white, red }, Traced( scene, renderer, centroids ), "the override gone" );
	}

	// A slot override or material group changes what a triangle is drawn with, so what the material drop reads off it
	[TestMethod]
	public void GetMaterialReturnsTheMaterialDrawnWithSlotOverridesAndMaterialGroups()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var (white, red, dropped) = LoadMaterials();

		var builder = Model.Builder;
		var centroids = new List<Vector3>();
		AddTriangles( builder, white, 2, 0, centroids );
		AddTriangles( builder, red, 1, 80, centroids );
		builder.AddMaterialGroup( "default" ).AddMaterial( white ).AddMaterial( red );
		builder.AddMaterialGroup( "swapped" ).AddMaterial( white ).AddMaterial( dropped );

		var renderer = scene.CreateObject().Components.Create<ModelRenderer>();
		renderer.Model = builder.Create();
		scene.GameTick();
		Assert.IsTrue( renderer.SceneObject.IsValid() );
		CollectionAssert.AreEqual( new[] { white, white, red }, Traced( scene, renderer, centroids ), "the default group" );

		var slot = renderer.Model.Materials.IndexOf( red );
		Assert.IsTrue( slot >= 0, "red has a slot" );
		renderer.Materials.SetOverride( slot, dropped );
		CollectionAssert.AreEqual( new[] { white, white, dropped }, Traced( scene, renderer, centroids ), "red's slot overridden" );

		renderer.Materials.SetOverride( slot, null );
		CollectionAssert.AreEqual( new[] { white, white, red }, Traced( scene, renderer, centroids ), "the slot override gone" );

		renderer.MaterialGroup = "swapped";
		CollectionAssert.AreEqual( new[] { white, white, dropped }, Traced( scene, renderer, centroids ), "the swapped group" );
	}

	// Without a model a renderer draws the dev box, whether it never had one or it was cleared. Its triangles are numbered here
	// rather than traced, as only the editor traces a file model's render mesh
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void GetMaterialReturnsTheFallbackBoxsMaterialWithoutAModel( bool cleared )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var (white, red, dropped) = LoadMaterials();

		var renderer = scene.CreateObject().Components.Create<ModelRenderer>();
		if ( cleared )
		{
			var builder = Model.Builder;
			AddTriangles( builder, red, 1, 0, new List<Vector3>() );
			renderer.Model = builder.Create();
			Assert.AreSame( red, renderer.GetMaterial( 0 ), "its own model's material" );
			renderer.Model = null;
		}

		Assert.IsNull( renderer.Model );
		Assert.IsTrue( renderer.SceneObject.IsValid() );

		void Check( Material expected, string when )
		{
			var draws = new List<SceneObjectDraw>();
			renderer.SceneObject.GetDraws( draws );
			Assert.AreSame( expected, draws.Single().Material, $"{when}: what the box is drawn with" );

			// Two triangles a side
			for ( int triangle = 0; triangle < 12; triangle++ )
				Assert.AreSame( expected, renderer.GetMaterial( triangle ), $"{when}: triangle {triangle}" );

			Assert.IsNull( renderer.GetMaterial( 12 ), $"{when}: a triangle past the box's" );
		}

		Check( white, "no override" );
		Assert.IsNull( renderer.GetMaterial(), "Without a triangle it's the override, which isn't set" );

		renderer.SetMaterial( dropped, 0 );
		Check( dropped, "an override" );
		Assert.AreSame( dropped, renderer.GetMaterial(), "Without a triangle it's the override" );

		renderer.SetMaterial( null, 0 );
		Check( white, "the override gone" );
	}

	// Lightmapped, a renderer draws a copy of its model with a mesh for each draw call, while a trace of it numbers the model's
	// own triangles. The model has both draw calls in one mesh, so the copy's meshes and draw calls aren't numbered as its are
	[TestMethod]
	public void GetMaterialReturnsTheMaterialALightmappedCopyDraws()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var (white, red, dropped) = LoadMaterials();

		var builder = Model.Builder;
		var centroids = new List<Vector3>();
		AddTriangles( builder, white, 3, 0, centroids, last: red );
		builder.AddMaterialGroup( "default" ).AddMaterial( white ).AddMaterial( red );
		builder.AddMaterialGroup( "swapped" ).AddMaterial( white ).AddMaterial( dropped );

		// A bake's luxel size and the renderer's place in it are what make it draw its copy
		scene.LightingMode = SceneLightingMode.Lightmap;
		scene.Lightmap.LuxelSize = 4;
		var go = scene.CreateObject();
		go.IsStatic = true;
		var renderer = go.Components.Create<ModelRenderer>();
		renderer.Model = builder.Create();
		renderer.LightmapOffset = new Vector2( 16, 32 );
		Assert.IsTrue( renderer.SceneObject.IsValid() );
		Assert.AreEqual( 2, renderer.Model.MeshInfo.Meshes.Single().DrawCalls.Length, "the model's draw calls share a mesh" );

		void Check( Material first, Material last, string when )
		{
			Assert.AreNotSame( renderer.Model, renderer.SceneObject.Model, $"{when}: it draws its lightmapped copy" );
			var draws = new List<SceneObjectDraw>();
			renderer.SceneObject.GetDraws( draws );
			CollectionAssert.AreEqual( new[] { first, last }, draws.Select( x => x.Material ).ToArray(), $"{when}: what the copy draws" );
			CollectionAssert.AreEqual( new[] { first, first, last }, Traced( scene, renderer, centroids ), $"{when}: each traced triangle's material" );
		}

		Check( white, red, "the default group" );

		var slot = renderer.Model.Materials.IndexOf( red );
		Assert.IsTrue( slot >= 0, "red has a slot" );
		renderer.Materials.SetOverride( slot, dropped );
		Check( white, dropped, "red's slot overridden" );

		renderer.Materials.SetOverride( slot, null );
		Check( white, red, "the slot override gone" );

		renderer.MaterialGroup = "swapped";
		Check( white, dropped, "the swapped group" );

		renderer.SetMaterial( red, 0 );
		Check( red, red, "an override of every material" );
	}

	// Dragging a material over a renderer previews it as the override, so cancelling has to put the override back rather than
	// the hovered triangle's material, which would go on every triangle. This is the preview the editor's material drop uses
	[TestMethod]
	public void CancellingAMaterialDropPreviewRestoresTheOverride()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var (white, red, dropped) = LoadMaterials();

		var builder = Model.Builder;
		var centroids = new List<Vector3>();
		AddTriangles( builder, white, 2, 0, centroids );
		AddTriangles( builder, red, 1, 80, centroids );

		var renderer = scene.CreateObject().Components.Create<ModelRenderer>();
		renderer.Model = builder.Create();
		scene.GameTick();
		Assert.IsTrue( renderer.SceneObject.IsValid() );

		void DragAcrossAndCancel( Material original, Material[] drawn, string when )
		{
			CollectionAssert.AreEqual( drawn, Traced( scene, renderer, centroids ), $"{when}: before the drag" );

			var preview = new Editor.MaterialDropPreview();
			foreach ( var centroid in centroids )
			{
				preview.Update( Hover( scene, renderer, centroid ), dropped );
				Assert.AreSame( dropped, renderer.MaterialOverride, $"{when}: previewed at {centroid}" );
			}

			preview.Restore();
			Assert.AreSame( original, renderer.MaterialOverride, $"{when}: the override after cancelling" );
			CollectionAssert.AreEqual( drawn, Traced( scene, renderer, centroids ), $"{when}: after cancelling" );

			// Moving off the renderer takes the preview off it too
			preview.Update( Hover( scene, renderer, centroids[0] ), dropped );
			preview.Update( default, dropped );
			Assert.AreSame( original, renderer.MaterialOverride, $"{when}: the override after moving off" );
		}

		DragAcrossAndCancel( null, new[] { white, white, red }, "no override" );

		// A slot override goes over the renderer's override, so the triangles draw another material than the one to put back
		var slot = renderer.Model.Materials.IndexOf( red );
		Assert.IsTrue( slot >= 0, "red has a slot" );
		renderer.MaterialOverride = red;
		renderer.Materials.SetOverride( slot, white );
		DragAcrossAndCancel( red, new[] { white, white, white }, "an override" );
	}
}
