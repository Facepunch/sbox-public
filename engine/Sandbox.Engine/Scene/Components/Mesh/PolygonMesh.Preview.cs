using System.Runtime.InteropServices;

namespace Sandbox;

partial class PolygonMesh
{
	// During a drag only the affected face ranges change. Keep the normal model for
	// picking and physics, and draw the editable buffers until the final model is ready.
	internal sealed class Preview : SceneCustomObject
	{
		readonly SceneObject _source;
		readonly Material _material;
		internal readonly GpuBuffer<MeshVertex> Vertices;
		internal readonly GpuBuffer<int> Indices;

		internal Preview( SceneObject source, Mesh mesh, Material material ) : base( source.World )
		{
			_source = source;
			_material = material;
			Transform = source.Transform;
			ColorTint = source.ColorTint;
			Tags.SetFrom( source.Tags );
			Flags.IsOpaque = !_material.Flags.IsTranslucent;
			Flags.IsTranslucent = !Flags.IsOpaque;

			var buffers = mesh.Buffers;
			Vertices = new( buffers.VertexCount, GpuBuffer.UsageFlags.Vertex );
			Indices = new( buffers.IndexCount, GpuBuffer.UsageFlags.Index );
		}

		internal bool Matches( Mesh mesh, Material material ) => _material == material
			&& Vertices.ElementCount == mesh.Buffers.VertexCount && Indices.ElementCount == mesh.Buffers.IndexCount;

		internal void Upload( Mesh mesh, BBox bounds )
		{
			var buffers = mesh.Buffers;
			Vertices.SetData( MemoryMarshal.Cast<byte, MeshVertex>( buffers.Vertices.Data.Span ) );
			Indices.SetData( MemoryMarshal.Cast<byte, int>( buffers.Indices.Data.Span ) );
			LocalBounds = bounds;
		}

		public override void RenderSceneObject()
		{
			if ( _source.Component is MeshComponent { PreviewFinished: false } )
				Graphics.Draw( Vertices, Indices, _material, attributes: _source.CreatedAttributes );
		}

		internal override void Destroyed()
		{
			base.Destroyed();
			Vertices.Dispose();
			Indices.Dispose();
		}
	}

	internal bool HasGeometryEdits => _dirtyVertexFaces.ContainsValue( VertexChange.Geometry ) || _dirtyVertexFaces.ContainsValue( VertexChange.Surface );

	internal void UpdatePreview( SceneObject source, ref Preview[] parts )
	{
		if ( parts?.Length != _submeshes.Count )
		{
			if ( parts is not null )
				foreach ( var old in parts ) old?.Delete();
			parts = new Preview[_submeshes.Count];
		}

		foreach ( var part in _submeshes )
		{
			ref var preview = ref parts[part.Index];
			var material = part.Material ?? DefaultMaterial;
			if ( part.Mesh is null || preview?.Matches( part.Mesh, material ) != true )
			{
				preview?.Delete();
				preview = part.Mesh is null ? null : new Preview( source, part.Mesh, material );
			}
			preview?.Upload( part.Mesh, part.Bounds );
		}
	}
}
