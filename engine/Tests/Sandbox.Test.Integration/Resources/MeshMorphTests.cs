using System;

namespace ResourceTests;

[TestClass]
public class MeshMorphTests
{
	[TestMethod]
	public void AddMorphRejectsTooManyTargets()
	{
		var mesh = new Mesh();
		var deltas = new[] { new MorphDelta( 0, Vector3.Up, Vector3.Zero ) };

		for ( var i = 0; i < 4096; i++ )
			mesh.AddMorph( $"morph{i}", deltas );

		Assert.ThrowsException<InvalidOperationException>( () => mesh.AddMorph( "one_too_many", deltas ) );

		mesh.AddMorph( "morph0", deltas );
		Assert.AreEqual( 4096, mesh.MorphTargets.Count );
	}

	/// <summary>
	/// The deltas stay with the mesh; Source 2's morph set, made without a texture, still gives the model its morph
	/// controllers by name.
	/// </summary>
	[TestMethod]
	public void ModelBuilderKeepsMorphControllers()
	{
		var mesh = new Mesh( Material.Load( "materials/default/white.vmat" ) );
		mesh.CreateVertexBuffer( 3, new Vertex[3].AsSpan() );
		mesh.CreateIndexBuffer( 3, new[] { 0, 1, 2 } );
		mesh.Bounds = new BBox( new Vector3( -16 ), new Vector3( 16 ) );
		mesh.AddMorph( "smile", new[] { new MorphDelta( 0, Vector3.Up, Vector3.Zero ) } );
		mesh.AddMorph( "blink", new[] { new MorphDelta( 1, Vector3.Up, Vector3.Zero ), new MorphDelta( 2, Vector3.Down, Vector3.Zero ) } );

		var model = Model.Builder.AddMesh( mesh ).Create();
		Assert.IsNotNull( model );
		Assert.AreEqual( 2, model.MorphCount );

		var names = new[] { model.GetMorphName( 0 ), model.GetMorphName( 1 ) };
		CollectionAssert.AreEquivalent( new[] { "smile", "blink" }, names );
	}

	// The native morph set is made by the first model and never replaced, so later models must see the same morphs
	[TestMethod]
	public void MorphsCantChangeAfterAModelUsesThem()
	{
		var mesh = new Mesh( Material.Load( "materials/default/white.vmat" ) );
		mesh.CreateVertexBuffer( 3, new Vertex[3].AsSpan() );
		mesh.CreateIndexBuffer( 3, new[] { 0, 1, 2 } );
		mesh.Bounds = new BBox( new Vector3( -16 ), new Vector3( 16 ) );
		mesh.AddMorph( "smile", new[] { new MorphDelta( 0, Vector3.Up, Vector3.Zero ) } );

		Assert.AreEqual( 1, Model.Builder.AddMesh( mesh ).Create().MorphCount );

		Assert.ThrowsException<InvalidOperationException>( () => mesh.AddMorph( "blink", new[] { new MorphDelta( 1, Vector3.Up, Vector3.Zero ) } ) );
		Assert.ThrowsException<InvalidOperationException>( () => mesh.AddMorph( "smile", new[] { new MorphDelta( 2, Vector3.Up, Vector3.Zero ) } ) );

		var again = Model.Builder.AddMesh( mesh ).Create();
		Assert.AreEqual( 1, again.MorphCount );
		Assert.AreEqual( "smile", again.GetMorphName( 0 ) );
	}

	[TestMethod]
	public void ModelBuilderSkipsMorphsThatExceedAtlas()
	{
		const int vertexCount = 2560;

		var mesh = new Mesh( Material.Load( "materials/default/white.vmat" ) );
		mesh.CreateVertexBuffer( vertexCount, new Vertex[vertexCount].AsSpan() );
		mesh.CreateIndexBuffer( 3, new[] { 0, 1, 2 } );
		mesh.Bounds = new BBox( new Vector3( -16 ), new Vector3( 16 ) );

		var deltas = new[] { new MorphDelta( vertexCount - 1, Vector3.Up, Vector3.Zero ) };
		for ( var i = 0; i < 4096; i++ )
			mesh.AddMorph( $"morph{i}", deltas );

		var model = Model.Builder.AddMesh( mesh ).Create();
		Assert.IsNotNull( model );
		Assert.AreEqual( 0, model.MorphCount );
	}
}
