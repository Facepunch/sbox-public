using HalfEdgeMesh;

namespace Editor.MeshEditor;

/// <summary>Build the shell once. Both caps move from their original positions throughout the edit.</summary>
public sealed class ThickenPreview
{
	readonly PolygonMesh.FaceOffset _front;
	readonly PolygonMesh.FaceOffset _back;
	readonly List<FaceHandle> _changed = [];

	public PolygonMesh Mesh { get; }
	public IReadOnlyList<FaceHandle> Faces { get; }

	ThickenPreview( PolygonMesh mesh, List<FaceHandle> front, List<FaceHandle> back )
	{
		Mesh = mesh;
		Faces = front;
		var frame = Transform.Zero.WithScale( mesh.Transform.Scale.Abs() );
		_front = new( mesh, front, frame );
		_back = new( mesh, back, frame );
		_changed.AddRange( front );
	}

	public static ThickenPreview Create( PolygonMesh original, FaceHandle[] faces, float thickness, bool fromCenter )
	{
		var scale = original.Transform.Scale.Abs();
		if ( !scale.IsFinite || scale.x < 1e-6f || scale.y < 1e-6f || scale.z < 1e-6f ) return null;

		var mesh = new PolygonMesh { Transform = original.Transform };
		mesh.MergeMesh( original, Transform.Zero, out _, out _, out var map );
		var selected = faces.Select( f => map.GetValueOrDefault( f ) ).ToArray();
		if ( !mesh.BuildShell( selected, out var front, out var back, out var added ) || front.Count != selected.Length || back.Count != front.Count )
			return null;

		var preview = new ThickenPreview( mesh, front, back );
		preview.Update( thickness, fromCenter );
		foreach ( var face in added )
		{
			mesh.TextureAlignToGrid( mesh.Transform, face );
			preview._changed.Add( face );
		}

		return preview;
	}

	public void Update( float thickness, bool fromCenter )
	{
		var front = fromCenter ? thickness * 0.5f : 0;
		_front.Apply( front );
		_back.Apply( thickness - front );
		Mesh.ComputeFaceTextureCoordinatesFromParameters( _changed );
	}
}
