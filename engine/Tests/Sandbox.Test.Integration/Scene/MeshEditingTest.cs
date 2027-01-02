using Editor;
using Editor.MeshEditor;
using static Editor.ScenePasteSpecialDialog;

namespace SceneTests;

[TestClass]
public class MeshEditingTest
{
	[TestMethod]
	public void ThickenPreservesSourceAndMeasuresWorldDistance()
	{
		ThreadSafe.MarkMainThread();
		var mesh = new PolygonMesh { Transform = Transform.Zero.WithScale( new Vector3( 1, 2, 4 ) ) };
		var vertices = mesh.AddVertices( [Vector3.Zero, Vector3.Forward * 32, Vector3.Left * 32] );
		var face = mesh.AddFace( vertices );
		var preview = ThickenPreview.Create( mesh, [face], 16, false );
		var shell = preview.Mesh;
		Assert.AreEqual( 1, mesh.FaceHandles.Count() );
		Assert.AreEqual( 5, shell.FaceHandles.Count() );
		Assert.IsFalse( shell.HalfEdgeHandles.Any( shell.IsEdgeOpen ) );
		Assert.AreEqual( -4f, shell.CalculateBounds().Mins.z, 0.001f );

		preview.Update( 8, true );
		Assert.AreEqual( 1f, shell.CalculateBounds().Maxs.z, 0.001f );
		Assert.AreEqual( -1f, shell.CalculateBounds().Mins.z, 0.001f );
		preview.Update( 16, false );
		Assert.AreEqual( 0f, shell.CalculateBounds().Maxs.z, 0.001f );
		Assert.IsNull( ThickenPreview.Create( shell, shell.FaceHandles.ToArray(), 8, false ) );

		Assert.IsTrue( mesh.ThickenFaces( [face], 4, out _ ) );
		Assert.AreEqual( -4f, mesh.CalculateBounds().Mins.z, 0.001f );
	}

	[TestMethod]
	public void ThickenPreviewMatchesOneShotOnWarpedFaces()
	{
		ThreadSafe.MarkMainThread();
		var mesh = new PolygonMesh { Transform = Transform.Zero };
		var face = mesh.AddFace( mesh.AddVertices( [Vector3.Zero, new( 32, 0, 0 ), new( 32, 32, 8 ), new( 0, 32, 0 )] ) );
		var preview = ThickenPreview.Create( mesh, [face], 4, true );
		preview.Update( 16, false );

		Assert.IsTrue( mesh.ThickenFaces( [face], 16, out _ ) );
		var points = preview.Mesh.VertexHandles.Select( v => preview.Mesh.GetVertexPosition( v ) ).ToArray();
		Assert.AreEqual( mesh.VertexHandles.Count(), points.Length );
		foreach ( var vertex in mesh.VertexHandles )
			Assert.IsTrue( points.Any( p => p.AlmostEqual( mesh.GetVertexPosition( vertex ) ) ) );
	}

	[TestMethod]
	public void PasteUsesOneFrameForTheWholeSelection()
	{
		var options = new PasteSpecialOptions
		{
			Alignment = WorkPlaneAlignment.Clipboard,
			CenterOriginal = false,
			Copies = 2,
			Offset = Vector3.Up * 8,
			RelativeToLast = true
		};

		var plane = new Transform( Vector3.Forward * 100, Rotation.FromRoll( 90 ) );
		var clipboard = Rotation.FromYaw( 90 );
		var source = new Transform( Vector3.Left * 32, clipboard, new Vector3( 2, 3, 4 ) );
		var copies = options.Placements( source, clipboard, plane, Vector3.Zero ).ToArray();
		Assert.IsTrue( copies[0].Position.AlmostEqual( plane.PointToWorld( new Vector3( 32, 0, 8 ) ) ) );
		Assert.IsTrue( copies[1].Position.AlmostEqual( plane.PointToWorld( new Vector3( 32, 0, 16 ) ) ) );
		Assert.IsTrue( copies[1].Rotation.Forward.AlmostEqual( plane.Rotation.Forward ) );
		Assert.AreEqual( source.Scale, copies[1].Scale );

		options.Alignment = WorkPlaneAlignment.World;
		options.CenterOriginal = true;
		var rotated = options.Placements( source, clipboard, plane, Vector3.Zero ).First();
		Assert.IsTrue( rotated.Position.AlmostEqual( Vector3.Up * 32 ) );

		options.Alignment = WorkPlaneAlignment.Ignore;
		Assert.AreEqual( source, options.Placements( source, clipboard, plane ).First() );
	}
}
