using System;
using System.Linq;
using Borealis.Source2.Models;

namespace ResourceTests;

/// <summary>
/// A mesh made in code keeps its vertices and indices itself: a model built from it reads its draws back, returns its
/// vertices and saves without Source 2's render device holding the buffers (the game's is the empty one).
/// </summary>
[TestClass]
public class ProceduralMeshBufferTests
{
	static Vertex At( float x, float y, byte shade ) => new( new Vector3( x, y, 0 ), new Color32( shade, shade, shade, 255 ) ) { Normal = Vector3.Up, Tangent = new Vector4( 1, 0, 0, 1 ) };

	static Vertex[] Strip( int count ) => Enumerable.Range( 0, count ).Select( i => At( i, i * 2, (byte)(i * 10) ) ).ToArray();

	static Material White => Material.Load( "materials/default/white.vmat" );

	static Mesh MeshOf( Vertex[] vertices, int[] indices )
	{
		var mesh = new Mesh( White );
		mesh.CreateVertexBuffer( vertices.Length, vertices.AsSpan() );
		mesh.CreateIndexBuffer( indices.Length, indices.AsSpan() );
		mesh.Bounds = new BBox( new Vector3( -100 ), new Vector3( 100 ) );
		return mesh;
	}

	/// <summary>
	/// Source 2's model holds no buffer of a mesh made in code: its draws name buffer 0 with no device buffer behind it,
	/// so native's readers find nothing, and the model's geometry comes from the mesh.
	/// </summary>
	[TestMethod]
	public void SourceTwoHoldsNoBuffersOfTheMesh()
	{
		var mesh = MeshOf( Strip( 4 ), [0, 1, 2, 2, 1, 3] );
		mesh.SetVertexBufferSize( 6 );
		mesh.SetIndexBufferSize( 9 );
		var model = Model.Builder.AddMesh( mesh ).Create();

		Assert.AreEqual( 0, NativeEngine.MeshGlue.GetModelNumVertices( model.native ) );
		Assert.AreEqual( 0, NativeEngine.MeshGlue.GetModelNumIndices( model.native ) );
		Assert.AreEqual( 6, model.GetVertices().Length );
		Assert.AreEqual( 9, model.GetIndices().Length );
	}

	[TestMethod]
	public void DrawCallReadsBackItsUsedVerticesCompacted()
	{
		var vertices = Strip( 6 );
		var model = Model.Builder.AddMesh( MeshOf( vertices, [0, 1, 2, 2, 1, 5] ) ).Create();

		Assert.IsTrue( model.TryReadDrawCall( 0, 0, out var read, out var indices, out var streams ) );
		CollectionAssert.AreEqual( new uint[] { 0, 1, 2, 2, 1, 3 }, indices );
		Assert.AreEqual( 4, read.Length );
		var used = new[] { 0, 1, 2, 5 };
		for ( int i = 0; i < used.Length; i++ )
		{
			Assert.AreEqual( vertices[used[i]].Position, read[i].Position );
			Assert.AreEqual( vertices[used[i]].Color, read[i].Color );
			Assert.AreEqual( vertices[used[i]].Normal, read[i].Normal );
		}

		Assert.IsTrue( streams.HasFlag( VertexStreams.Position ) && streams.HasFlag( VertexStreams.Color ) && streams.HasFlag( VertexStreams.Normal ) && streams.HasFlag( VertexStreams.Tangent ) );
	}

	[TestMethod]
	public void DrawCallOutsideItsVerticesDoesNotReadBack()
	{
		var mesh = MeshOf( Strip( 3 ), [0, 1, 2] );
		mesh.SetVertexRange( 0, 2 );
		var model = Model.Builder.AddMesh( mesh ).Create();

		Assert.IsFalse( model.TryReadDrawCall( 0, 0, out _, out _, out _ ) );
		Assert.IsFalse( model.TryReadDrawCall( 0, 1, out _, out _, out _ ) );
		Assert.IsFalse( model.TryReadDrawCall( 1, 0, out _, out _, out _ ) );
	}

	[TestMethod]
	public void SubMeshesKeepTheirRangesInsideTheBuffers()
	{
		var mesh = MeshOf( Strip( 6 ), [0, 1, 2, 3, 4, 5] );
		mesh.AddSubMesh( White, 0, 3 );
		mesh.AddSubMesh( White, 3, 99, 0, 0 );
		var model = Model.Builder.AddMesh( mesh ).Create();

		// The mesh's own draw (it has a material) and the two added
		var draws = model.MeshInfo.Meshes[0].DrawCalls;
		Assert.AreEqual( 3, draws.Length );
		Assert.AreEqual( 6, draws[0].Indices );
		Assert.AreEqual( 3, draws[1].Indices );
		Assert.AreEqual( 3, draws[2].StartIndex );
		Assert.AreEqual( 3, draws[2].Indices );
		Assert.AreEqual( 6, draws[2].Vertices );

		Assert.IsTrue( model.TryReadDrawCall( 0, 2, out var read, out var indices, out _ ) );
		CollectionAssert.AreEqual( new uint[] { 0, 1, 2 }, indices );
		Assert.AreEqual( new Vector3( 3, 6, 0 ), read[0].Position );
	}

	[TestMethod]
	public void LockedBuffersAreWhatTheModelReturns()
	{
		var mesh = new Mesh( White );
		mesh.CreateVertexBuffer<Vertex>( 4 );
		mesh.SetIndexBufferSize( 6 );
		mesh.LockVertexBuffer<Vertex>( v =>
		{
			for ( int i = 0; i < v.Length; i++ ) v[i] = At( i, -i, 200 );
		} );
		mesh.LockIndexBuffer( i => new[] { 0, 1, 2, 0, 2, 3 }.CopyTo( i ) );
		mesh.SetVertexBufferData( new[] { At( 7, 7, 1 ) }.AsSpan(), 3 );

		var second = MeshOf( Strip( 3 ), [2, 1, 0] );
		var model = Model.Builder.AddMesh( mesh ).AddMesh( second ).Create();

		var vertices = model.GetVertices();
		Assert.AreEqual( 7, vertices.Length );
		Assert.AreEqual( new Vector3( 2, -2, 0 ), vertices[2].Position );
		Assert.AreEqual( new Vector3( 7, 7, 0 ), vertices[3].Position );
		Assert.AreEqual( new Vector3( 1, 2, 0 ), vertices[5].Position );
		CollectionAssert.AreEqual( new uint[] { 0, 1, 2, 0, 2, 3, 6, 5, 4 }, model.GetIndices() );
	}

	[TestMethod]
	public void LockedRegionStartsFromZero()
	{
		var mesh = MeshOf( Strip( 4 ), [0, 1, 2] );
		mesh.LockVertexBuffer<Vertex>( 1, 2, v => v[1].Position = new Vector3( 9, 9, 9 ) );
		var vertices = Model.Builder.AddMesh( mesh ).Create().GetVertices();

		Assert.AreEqual( new Vector3( 0, 0, 0 ), vertices[0].Position );
		Assert.AreEqual( default, vertices[1].Position );
		Assert.AreEqual( new Vector3( 9, 9, 9 ), vertices[2].Position );
		Assert.AreEqual( new Vector3( 3, 6, 0 ), vertices[3].Position );
	}

	/// <summary>
	/// The model keeps its meshes' buffers, not the meshes: a mesh the game lets go is collected (S&amp;Miner's chunks kept
	/// tens of thousands alive), and the model still reads its geometry.
	/// </summary>
	[TestMethod]
	public void ModelKeepsTheBuffersNotTheMesh()
	{
		var (model, weakMesh) = BuildAndDrop();
		for ( int i = 0; i < 3 && weakMesh.IsAlive; i++ )
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
		}

		Assert.IsFalse( weakMesh.IsAlive );
		var vertices = model.GetVertices();
		Assert.AreEqual( 4, vertices.Length );
		Assert.AreEqual( new Vector3( 3, 6, 0 ), vertices[3].Position );
		CollectionAssert.AreEqual( new uint[] { 0, 1, 2, 2, 1, 3 }, model.GetIndices() );
		Assert.IsTrue( model.TryReadDrawCall( 0, 0, out var read, out _, out _ ) );
		Assert.AreEqual( 4, read.Length );
	}

	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
	static (Model, WeakReference) BuildAndDrop()
	{
		var mesh = MeshOf( Strip( 4 ), [0, 1, 2, 2, 1, 3] );
		return (Model.Builder.AddMesh( mesh ).Create(), new WeakReference( mesh ));
	}

	/// <summary>
	/// A model lists the materials it was built with, in native handles that don't keep them alive. One its mesh has since
	/// replaced keeps its native binding as long as the model does: freed, the binding goes to the next resource made in
	/// code, and an object given the listed material reads that resource as a material.
	/// </summary>
	[TestMethod]
	public void ModelKeepsTheListedMaterialItsMeshReplaced()
	{
		// What earlier tests let go of is freed first, so few bindings are free besides this one's
		FreeUnreferenced();
		var (mesh, model, binding) = BuildAndReplaceMaterial();
		FreeUnreferenced();

		// The binding freed last is used first. Checked before the list is read, which would go through a freed binding
		var others = Enumerable.Range( 0, 64 ).Select( _ => White.CreateCopy() ).ToArray();
		Assert.IsFalse( others.Any( m => Binding( m ) == binding ), "The binding the model lists was freed, and another material has it" );

		var listed = model.Materials[0];
		Assert.AreEqual( binding, Binding( listed ) );
		Assert.AreNotEqual( 0, listed.native.GetIntAttributeOrDefault( "translucent", 0 ), "The listed material's own attributes" );

		var world = new SceneWorld();
		try
		{
			// Its draw has the material the mesh has now. The list's comes to a draw when it's given to the object, which
			// reads the draw's flags from it
			var so = new SceneObject( world, model );
			var draws = new System.Collections.Generic.List<SceneObjectDraw>();
			so.GetDraws( draws );
			Assert.AreSame( White, draws.Single().Material );

			so.SetMaterialOverride( listed );
			so.GetDraws( draws );
			Assert.AreSame( listed, draws.Single().Material );
			Assert.IsTrue( draws.Single().Translucent );
		}
		finally
		{
			world.Delete();
		}

		GC.KeepAlive( mesh );
		GC.KeepAlive( others );
	}

	static long Binding( Material material ) => material.native.GetBindingPtr().ToInt64();

	// Collects what nothing holds, past the resource cache's short retention, and has native free it as a frame's end does
	static void FreeUnreferenced()
	{
		NativeResourceCache.ClearCache();
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		MainThread.RunQueues();
		NativeEngine.g_pResourceSystem.UpdateSimple();
	}

	// Out of line, so nothing in the test keeps the replaced material alive once it returns: only its binding's address
	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
	static (Mesh, Model, long) BuildAndReplaceMaterial()
	{
		var mesh = MeshOf( Strip( 3 ), [0, 1, 2] );
		var replaced = Material.Load( "models/citizen_human/heads/citizen_human_femalehead01/eyelashes_01_opacity.vmat" ).CreateCopy();
		Assert.IsNotNull( replaced );
		mesh.Material = replaced;
		var model = Model.Builder.AddMesh( mesh ).Create();
		mesh.Material = White;
		return (mesh, model, Binding( replaced ));
	}

	/// <summary>A mesh the game keeps and writes to after building its model: the model reads what it wrote.</summary>
	[TestMethod]
	public void EditsAfterBuildingReachTheModel()
	{
		var mesh = MeshOf( Strip( 4 ), [0, 1, 2, 2, 1, 3] );
		var model = Model.Builder.AddMesh( mesh ).Create();

		mesh.SetVertexBufferData( new[] { At( 5, 5, 1 ) }.AsSpan(), 1 );
		mesh.LockIndexBuffer( i => new[] { 3, 2, 1, 1, 2, 0 }.CopyTo( i ) );
		Assert.AreEqual( new Vector3( 5, 5, 0 ), model.GetVertices()[1].Position );
		CollectionAssert.AreEqual( new uint[] { 3, 2, 1, 1, 2, 0 }, model.GetIndices() );

		mesh.SetVertexBufferSize( 6 );
		Assert.AreEqual( 6, model.GetVertices().Length );
	}

	[TestMethod]
	public void ResizedBuffersStartAgain()
	{
		var mesh = MeshOf( Strip( 3 ), [0, 1, 2] );
		mesh.SetVertexBufferSize( 5 );
		mesh.SetIndexBufferSize( 9 );

		Assert.AreEqual( 5, mesh.VertexCount );
		Assert.AreEqual( 9, mesh.IndexCount );
		var model = Model.Builder.AddMesh( mesh ).Create();
		Assert.IsTrue( model.GetVertices().All( v => v.Position == default ) );
		Assert.IsTrue( model.GetIndices().All( i => i == 0 ) );
	}

	[TestMethod]
	public void SavedModelCarriesTheMeshBuffers()
	{
		var vertices = Strip( 5 );
		int[] indices = [0, 1, 2, 2, 3, 4];
		var model = Model.Builder.AddMesh( MeshOf( vertices, indices ) ).Create();

		var file = ModelFile.Read( model.SaveToVmdl() );
		Assert.AreEqual( 1, file.Meshes.Count );
		var mesh = file.Meshes[0];
		var vb = mesh.VertexBuffers.Single();
		Assert.AreEqual( 5, vb.Count );
		Assert.AreEqual( System.Runtime.CompilerServices.Unsafe.SizeOf<Vertex>(), vb.Stride );
		CollectionAssert.AreEqual( System.Runtime.InteropServices.MemoryMarshal.AsBytes( vertices.AsSpan() ).ToArray(), vb.Data );
		CollectionAssert.AreEqual( new[] { "position", "color", "normal", "texcoord", "texcoord", "tangent" }, vb.Fields.Select( f => f.Semantic ).ToArray() );
		CollectionAssert.AreEqual( new[] { 0, 0, 0, 0, 1, 0 }, vb.Fields.Select( f => f.SemanticIndex ).ToArray() );

		var ib = mesh.IndexBuffers.Single();
		CollectionAssert.AreEqual( indices.Select( i => (uint)i ).ToArray(), Enumerable.Range( 0, ib.Count ).Select( i => ib[i] ).ToArray() );

		var draw = mesh.DrawCalls.Single();
		CollectionAssert.AreEqual( new[] { (0, 0) }, draw.VertexBuffers.ToArray() );
		Assert.AreEqual( 6, draw.IndexCount );
		Assert.AreEqual( 5, draw.VertexCount );
	}

	/// <summary>
	/// The renderer can read a runtime model on a worker without serializing its physics. Its geometry is independent of
	/// edits to the source mesh after the read.
	/// </summary>
	[TestMethod]
	public void RenderModelKeepsGeometryWithoutPhysics()
	{
		var vertices = Strip( 5 );
		int[] indices = [0, 1, 2, 2, 3, 4];
		var source = MeshOf( vertices, indices );
		var model = Model.Builder.AddMesh( source ).AddCollisionBox( new Vector3( 10 ) ).Create();

		Assert.IsTrue( ModelFile.Read( model.SaveToVmdl() ).HasPhysics, "the whole model keeps its physics" );

		var file = model.ReadRenderModel( null );
		file.ReleaseBuffers();
		GC.Collect( 0, GCCollectionMode.Forced );
		source.SetVertexBufferData( new[] { At( -10, -10, 1 ) }.AsSpan() );
		source.SetIndexBufferData( new[] { 4, 3, 2 }.AsSpan() );

		Assert.IsFalse( file.HasPhysics );
		var mesh = file.Meshes.Single();
		var vb = mesh.VertexBuffers.Single();
		var ib = mesh.IndexBuffers.Single();
		CollectionAssert.AreEqual( System.Runtime.InteropServices.MemoryMarshal.AsBytes( vertices.AsSpan() ).ToArray(), vb.Data );
		CollectionAssert.AreEqual( indices.Select( i => (uint)i ).ToArray(), Enumerable.Range( 0, ib.Count ).Select( i => ib[i] ).ToArray() );
		Assert.AreEqual( 6, mesh.DrawCalls.Single().IndexCount );
	}

	/// <summary>A model being saved on a worker can be destroyed on the main thread: the writer has its own handle.</summary>
	[TestMethod]
	public void WriterSurvivesModelDestruction()
	{
		var model = Model.Builder.AddMesh( MeshOf( Strip( 4 ), [0, 1, 2, 2, 1, 3] ) ).AddBone( "root", Vector3.Zero, Rotation.Identity ).Create();
		using var writer = model.CreateWriter( render: true );
		model.Destroy();
		MainThread.RunQueues();

		var saved = Task.Run( writer.Write ).GetAwaiter().GetResult();
		var mesh = ModelFile.ReadWithMeshBuffers( saved, null, i => model.BuilderMeshes[i].SnapshotRenderBuffers() ).Meshes.Single();
		Assert.AreEqual( "root", mesh.Bones.Single().Name );
		Assert.AreEqual( 6, mesh.DrawCalls.Single().IndexCount );

		Assert.IsNull( model.ReadRenderModel( null ), "a destroyed model has nothing to read" );
		Assert.ThrowsException<InvalidOperationException>( () => model.SaveToVmdl() );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void UnindexedModelHasNoSourceIndexBuffer( bool forRendering )
	{
		var mesh = new Mesh( White );
		mesh.CreateVertexBuffer( 3, Strip( 3 ).AsSpan() );
		var model = Model.Builder.AddMesh( mesh ).Create();
		var file = forRendering ? model.ReadRenderModel( null ) : ModelFile.Read( model.SaveToVmdl() );

		Assert.AreEqual( 0, file.Meshes[0].IndexBuffers.Count( b => !b.Generated ), "the file holds no index buffer" );
		Assert.AreEqual( 3, file.Meshes[0].VertexBuffers[0].Count );
	}

	/// <summary>
	/// A mesh of the engine's <see cref="Vertex"/> has four-component texture coordinates. Native's reader takes only
	/// two-component ones and leaves them out; read as drawn (what the renderer draws a model made in code from), they're
	/// there whole, as its draws give them to shaders.
	/// </summary>
	[TestMethod]
	public void VertexTexCoordsReadAsDrawn()
	{
		var vertices = Strip( 3 );
		for ( int i = 0; i < vertices.Length; i++ )
		{
			vertices[i].TexCoord0 = new Vector4( 0.25f * i, 0.75f, 0.5f, 1 );
			vertices[i].TexCoord1 = new Vector4( 2, 3, 4, i );
		}

		var model = Model.Builder.AddMesh( MeshOf( vertices, [0, 1, 2] ) ).Create();

		Assert.IsTrue( model.TryReadDrawCall( 0, 0, out var native, out _, out var nativeStreams ) );
		Assert.IsFalse( nativeStreams.HasFlag( VertexStreams.TexCoord0 ), "native's reader leaves four-component coordinates out" );
		Assert.AreEqual( default, native[1].TexCoord0 );

		Assert.IsTrue( model.TryReadDrawCall( 0, 0, out var drawn, out _, out var streams, asDrawn: true ) );
		Assert.IsTrue( streams.HasFlag( VertexStreams.TexCoord0 ) && streams.HasFlag( VertexStreams.TexCoord1 ) );
		for ( int i = 0; i < vertices.Length; i++ )
		{
			Assert.AreEqual( vertices[i].TexCoord0, drawn[i].TexCoord0 );
			Assert.AreEqual( vertices[i].TexCoord1, drawn[i].TexCoord1 );
			Assert.AreEqual( vertices[i].Position, drawn[i].Position );
		}
	}

#pragma warning disable CS0618 // the layout-array overloads are obsolete but still public
	[TestMethod]
	public void AttributeLayoutsKeepTheirFields()
	{
		var mesh = new Mesh( White );
		var data = new[] { new SimpleVertex( new Vector3( 1, 2, 3 ), Vector3.Up, Vector3.Forward, new Vector2( 0.25f, 0.75f ) ), default, default };
		mesh.CreateVertexBuffer( 3, SimpleVertex.Layout, data.AsSpan() );
		mesh.CreateIndexBuffer( 3, new[] { 0, 1, 2 } );

		var model = Model.Builder.AddMesh( mesh ).Create();
		Assert.IsTrue( model.TryReadDrawCall( 0, 0, out var read, out _, out var streams ) );
		Assert.AreEqual( new Vector3( 1, 2, 3 ), read[0].Position );
		Assert.AreEqual( Vector3.Up, read[0].Normal );
		Assert.AreEqual( new Vector4( 0.25f, 0.75f, 0, 0 ), read[0].TexCoord0 );
		Assert.IsTrue( streams.HasFlag( VertexStreams.TexCoord0 ) );
	}
#pragma warning restore CS0618
}
