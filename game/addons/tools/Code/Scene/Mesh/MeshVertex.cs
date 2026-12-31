using HalfEdgeMesh;
using System.Text.Json.Serialization;

namespace Editor.MeshEditor;

/// <summary>
/// References a vertex handle and the mesh component it belongs to.
/// </summary>
public struct MeshVertex : IMeshElement, IEquatable<MeshVertex>
{
	[Hide, JsonInclude] public MeshComponent Component { get; private init; }
	[Hide, JsonIgnore] public readonly VertexHandle Handle => Component.IsValid() ? Component.Mesh.VertexHandleFromIndex( HandleIndex ) : default;
	[Hide, JsonInclude] public int HandleIndex { get; set; }

	[Hide, JsonIgnore] public readonly bool IsValid => Component.IsValid() && Handle.IsValid;
	[Hide, JsonIgnore] public readonly Transform Transform => IsValid ? Component.WorldTransform : Transform.Zero;

	[Hide, JsonIgnore] public readonly Vector3 PositionLocal => IsValid ? Component.Mesh.GetVertexPosition( Handle ) : Vector3.Zero;
	[Hide, JsonIgnore] public readonly Vector3 PositionWorld => IsValid ? Transform.PointToWorld( PositionLocal ) : Vector3.Zero;

	public MeshVertex( MeshComponent component, VertexHandle handle )
	{
		Component = component;
		HandleIndex = handle.Index;
	}

	/// <summary>Average the incident face normals around a control vertex in local space.</summary>
	internal static Vector3 ComputeNormal( PolygonMesh mesh, VertexHandle vertex )
	{
		var first = vertex.Edge;
		if ( !first.IsValid ) return Vector3.Up;

		var sum = Vector3.Zero;
		var edge = first;
		do
		{
			if ( edge.Face.IsValid )
			{
				mesh.ComputeFaceNormal( edge.Face, out var normal );
				sum += normal;
			}
			edge = edge.OppositeEdge.NextEdge;
		}
		while ( edge != first );

		return sum.LengthSquared > 0 ? sum.Normal : Vector3.Up;
	}

	public readonly bool Equals( MeshVertex other ) => Component == other.Component && HandleIndex == other.HandleIndex;
	public readonly override bool Equals( object obj ) => obj is MeshVertex other && Equals( other );
	public readonly override int GetHashCode() => HashCode.Combine( Component, HandleIndex );
	public override readonly string ToString() => IsValid ? $"{Component.GameObject.Name} Vertex {Handle}" : "Invalid Vertex";
}
