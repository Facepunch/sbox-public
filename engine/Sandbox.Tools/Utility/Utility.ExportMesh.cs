using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Editor;

public static partial class EditorUtility
{
	/// <summary>
	/// Export scene meshes as OBJ, FBX or DMX, relative to the first mesh's world position.
	/// </summary>
	public static int ExportMeshComponents( IReadOnlyList<MeshComponent> components, string path, bool overwrite = true )
	{
		ArgumentNullException.ThrowIfNull( components );
		ArgumentException.ThrowIfNullOrWhiteSpace( path );
		var extension = Path.GetExtension( path ).ToLowerInvariant();
		if ( extension is not (".obj" or ".fbx" or ".dmx") ) throw new ArgumentException( "Choose an OBJ, FBX or DMX file.", nameof( path ) );

		var meshes = components.Where( x => x.IsValid() && x.Mesh is { } mesh && mesh.FaceHandles.Any() ).ToArray();
		if ( meshes.Length == 0 ) throw new ArgumentException( "Select at least one mesh with faces.", nameof( components ) );

		// The native writer selects the encoding from the extension. Replace the destination only after it succeeds.
		var temp = Path.Combine( Path.GetDirectoryName( Path.GetFullPath( path ) )!, Guid.NewGuid().ToString( "N" ) + extension );
		var document = CMeshExportDocument.Create();
		try
		{
			foreach ( var component in meshes )
				AddExportMesh( document, component, meshes[0].WorldPosition );

			if ( !document.Save( temp ) )
				throw new IOException( $"Could not write {path}." );

			File.Move( temp, path, overwrite );
			return meshes.Length;
		}
		finally
		{
			document.DeleteThis();
			File.Delete( temp );
		}
	}

	private static unsafe void AddExportMesh( CMeshExportDocument document, MeshComponent component, Vector3 origin )
	{
		var mesh = component.Mesh;
		var transform = component.WorldTransform;
		var scale = transform.Scale;
		bool mirrored = scale.x * scale.y * scale.z < 0;
		// Cofactors give the inverse-transpose direction under non-uniform scale.
		var normalScale = new Vector3( scale.y * scale.z, scale.z * scale.x, scale.x * scale.y ) * (mirrored ? -1 : 1);
		var positions = new List<Vector3>();
		var remap = new Dictionary<int, int>();
		foreach ( var vertex in mesh.VertexHandles )
		{
			remap.Add( vertex.Index, positions.Count );
			positions.Add( transform.PointToWorld( mesh.GetVertexPosition( vertex ) ) - origin );
		}

		var normals = mesh.GetFaceVertexNormals().ToArray();
		var vertices = new int[normals.Length];
		var uvs = new Vector2[normals.Length];
		var colors = new Color32[normals.Length];
		var faceSets = new Dictionary<string, List<int>>();
		int corner = 0;
		foreach ( var face in mesh.FaceHandles )
		{
			mesh.GetFaceVerticesConnectedToFace( face, out var edges );
			var material = mesh.GetFaceMaterial( face )?.ResourcePath ?? "materials/dev/reflectivity_30.vmat";
			var faces = faceSets.GetOrCreate( material );
			for ( int i = 0; i < edges.Length; i++ )
				faces.Add( corner + (mirrored ? edges.Length - 1 - i : i) );
			faces.Add( -1 );

			foreach ( var edge in edges )
			{
				vertices[corner] = remap[edge.Vertex.Index];
				normals[corner] = transform.Rotation * (normals[corner] * normalScale).Normal;
				var uv = mesh.GetTextureCoord( edge );
				uvs[corner] = new Vector2( uv.x, 1 - uv.y );
				colors[corner++] = mesh.GetVertexColor( edge );
			}
		}

		fixed ( Vector3* p = CollectionsMarshal.AsSpan( positions ), n = normals )
		fixed ( int* v = vertices )
		fixed ( Vector2* uv = uvs )
		fixed ( Color32* c = colors )
			document.AddMesh( component.GameObject.Name.ReplaceLineEndings( " " ), positions.Count, (IntPtr)p, corner, (IntPtr)v, (IntPtr)n, (IntPtr)uv, (IntPtr)c );

		foreach ( var (material, indices) in faceSets )
		{
			fixed ( int* i = CollectionsMarshal.AsSpan( indices ) )
				document.AddFaceSet( material, indices.Count, (IntPtr)i );
		}
	}
}
