using System.Collections.Generic;
using System.Reflection;

namespace SceneTests;

/// <summary>
/// An object whose model changes to one still being made (async models): a rigid mesh keeps drawing the mesh its model
/// replaces until the new one is made, then draws that; a skinned one draws nothing meanwhile, as its pose, morphs and bounds
/// would be the new model's.
/// </summary>
[TestClass]
public class ModelSwapTests
{
	static readonly System.Type RenderType = System.Type.GetType( "Sandbox.Rendering.Bridge.WorldRender, Sandbox.Rendering", true );
	const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

	/// <summary>A box built in code: a new one is made on a worker the first time it's drawn.</summary>
	static Model Box( float size )
	{
		var mesh = new Mesh( Material.Load( "materials/default/white.vmat" ) );
		var vertices = new List<Vertex>
		{
			new( new Vector3( 0, -size, -size ), Vector3.Backward, Vector3.Up, new Vector4( 0, 0, 0, 0 ) ),
			new( new Vector3( 0, size, -size ), Vector3.Backward, Vector3.Up, new Vector4( 1, 0, 0, 0 ) ),
			new( new Vector3( 0, 0, size ), Vector3.Backward, Vector3.Up, new Vector4( 0.5f, 1, 0, 0 ) ),
		};
		mesh.CreateVertexBuffer( vertices.Count, vertices );
		mesh.CreateIndexBuffer( 6, new List<int> { 0, 2, 1, 0, 1, 2 } );
		mesh.Bounds = new BBox( new Vector3( -1, -size, -size ), new Vector3( 1, size, size ) );
		return Model.Builder.AddMesh( mesh ).Create();
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void AMeshDrawsUntilItsNewModelIsMade( bool skinned )
	{
		TestGraphics.Require();
		typeof( ThreadSafe ).GetMethod( "MarkMainThread", Any ).Invoke( null, null );
		var gpu = Sandbox.Rendering.Bridge.MirrorContent.Gpu;
		var original = gpu.AsyncModels;
		gpu.AsyncModels = true;

		var world = new SceneWorld();
		var render = (System.IDisposable)System.Activator.CreateInstance( RenderType, [world] );
		try
		{
			var prepare = RenderType.GetMethod( "Prepare", Any );
			var find = RenderType.GetMethod( "Find", Any );
			SceneObject sceneObject = skinned ? new SceneModel( world, Model.Load( "models/citizen/citizen.vmdl" ), Transform.Zero ) : new SceneObject( world, Box( 32 ) );
			Borealis.RenderMesh Drawn() => ((Borealis.MeshObject)find.Invoke( render, [sceneObject] ))?.Mesh;
			// A frame at a time, as the game's: the device's frame moves the model reads on
			bool Until( System.Func<bool> done )
			{
				var waited = System.Diagnostics.Stopwatch.StartNew();
				while ( !done() && waited.Elapsed.TotalSeconds < 60 )
				{
					Application.FrameCount++;
					gpu.BeginFrame();
					prepare.Invoke( render, null );
					System.Threading.Thread.Sleep( 5 );
				}

				return done();
			}

			Assert.IsTrue( Until( () => Drawn() is not null ), "drawn once its model is made" );
			var old = Drawn();
			Assert.AreEqual( skinned, old.IsSkinned );

			// A box no one has drawn yet: made on a worker from here
			var replacement = Box( 48 );
			sceneObject.Model = replacement;
			if ( skinned ) Assert.IsNull( Drawn(), "a skinned mesh isn't kept while the new model is made" );
			else Assert.AreSame( old, Drawn(), "the mesh it replaces draws while the new model is made" );

			Assert.IsTrue( Until( () => Drawn() is { } now && now != old ), "the new model draws once it's made" );
			Assert.IsFalse( Drawn().IsSkinned );
		}
		finally
		{
			render.Dispose();
			world.Delete();
			gpu.AsyncModels = original;
		}
	}
}
