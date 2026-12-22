using System.Reflection;

namespace SceneTests;

/// <summary>
/// A scene model whose pose changes frame after frame draws each new pose: the bones it's posed with reach its mesh object
/// at the next prepare, every frame, however it was posed.
/// </summary>
[TestClass]
public class SkinnedPoseFrameTests
{
	static readonly System.Type RenderType = System.Type.GetType( "Sandbox.Rendering.Bridge.WorldRender, Sandbox.Rendering", true );
	const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

	/// <summary>
	/// Animated on the main thread (a sequence playing), posed bone by bone (a ragdoll's bones, a tool's pose) and with bone
	/// overrides: after each frame's prepare, the mesh object draws the matrices the model has, which moved since the frame
	/// before.
	/// </summary>
	[TestMethod]
	public void EachFramesPoseIsDrawn()
	{
		typeof( ThreadSafe ).GetMethod( "MarkMainThread", Any ).Invoke( null, null );

		var world = new SceneWorld();
		var render = (System.IDisposable)System.Activator.CreateInstance( RenderType, [world] );
		try
		{
			var human = new SceneModel( world, Model.Load( "models/citizen_human/human.vmdl" ), new Transform( new Vector3( 50, 0, 0 ) ) );
			human.UseAnimGraph = false;
			human.CurrentSequence.Name = "Jump_Standing";
			human.CurrentSequence.Looping = true;

			var prepare = RenderType.GetMethod( "Prepare", Any );
			prepare.Invoke( render, null );
			var mesh = (Borealis.MeshObject)human.RenderObject;

			// No device makes the human's mesh here: it draws a skinned stand-in with as many bones
			var bones = human.Model.BoneCount;
			var standIn = new Borealis.RenderMesh( new BBox( new Vector3( -10 ), new Vector3( 10 ) ), [[]] );
			standIn.SetSkinning( [new Borealis.RenderMesh.MeshSkin { BlendWeightCount = 1, VertexCount = 1, InverseBindPoses = new Matrix3x4[bones], MasterBones = new int[bones] }], new Matrix3x4[bones] );
			mesh.Mesh = standIn;

			var head = human.Model.Bones.GetBone( (StringToken)"head" ).Index;
			var drawnBefore = default( Matrix3x4 );
			for ( int frame = 0; frame < 6; frame++ )
			{
				var how = frame % 3;
				if ( how == 0 ) human.Update( 0.15f );
				else if ( how == 1 ) human.SetBoneWorldTransform( head, human.GetBoneWorldTransform( head ).WithPosition( human.GetBoneWorldTransform( head ).Position + Vector3.Up * (frame + 1) ) );
				else
				{
					human.SetBoneOverride( head, new Transform( new Vector3( 0, frame, 70 ) ) );
					human.Update( 0.05f );
				}

				prepare.Invoke( render, null );

				var expected = new Matrix3x4[mesh.Mesh.BindPose.Length];
				human.GetBoneWorldMatrices( expected );
				CollectionAssert.AreEqual( expected, mesh.BoneMatrices.ToArray(), $"frame {frame}: the pose the model has is drawn" );
				Assert.AreNotEqual( drawnBefore, mesh.BoneMatrices[head], $"frame {frame}: the head moved since the frame before" );
				drawnBefore = mesh.BoneMatrices[head];
				if ( how == 2 ) human.ClearBoneOverrides();
			}
		}
		finally
		{
			render.Dispose();
			world.Delete();
		}
	}
}
