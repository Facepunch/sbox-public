using Borealis.Source2.Models;
using System.Text.Json.Nodes;
using File = Borealis.Source2.Models.ModelFile;

namespace Sandbox.Mounting;

/// <summary>Model dependencies, including material lookup relative to the source model.</summary>
public interface IModelSource : IResourceSource
{
	Material ResolveMaterial( string path );

	/// <summary>Resolve an authored surface name hash in the model's own content.</summary>
	Surface ResolveSurface( uint hash );
}

/// <summary>A model source that translates game-specific metadata during import.</summary>
public interface IModelDataSource : IModelSource
{
	/// <summary>
	/// Resolve game data and its dependencies before the model is created.
	/// Only added or changed non-null top-level values are applied. Removing a top-level key
	/// or setting it to null leaves the original value intact.
	/// </summary>
	void ResolveModelData( JsonObject data );
}

/// <summary>Load a compiled model or inspect and build individual draws.</summary>
public sealed class CompiledModel
{
	readonly File file;
	readonly DrawCall[] draws;

	CompiledModel( File file )
	{
		this.file = file;
		draws = file.Meshes.SelectMany( ( mesh, index ) => mesh.DrawCalls.Select( draw => new DrawCall( mesh, index, draw ) ) ).ToArray();
	}

	/// <summary>Create a model from a compiled VMDL. Dependency paths omit the _c suffix.</summary>
	public static Model Load( string name, byte[] bytes, IModelSource source )
	{
		ThreadSafe.AssertIsMainThread();
		ArgumentNullException.ThrowIfNull( source );
		return VmdlImporter.Prepare( name, bytes, source.ReadDependency, source.ResolveMaterial, source.ResolveSurface,
			source is IModelDataSource resolver ? resolver.ResolveModelData : null ).Last();
	}

	/// <summary>Read a VMDL and its referenced meshes.</summary>
	public static CompiledModel Read( byte[] bytes, IResourceSource source )
	{
		ArgumentNullException.ThrowIfNull( source );
		return new( File.Read( bytes, source.ReadDependency ) );
	}

	/// <summary>Read all embedded or referenced physics groups in order. Each has its own surface table.</summary>
	public static IReadOnlyList<Dictionary<string, object>> ReadPhysics( byte[] bytes, IResourceSource source )
	{
		ArgumentNullException.ThrowIfNull( source );
		var result = new List<Dictionary<string, object>>();
		new File.ImportData( result.Add ).Read( bytes, source.ReadDependency );
		return result;
	}

	public static Vector3[] CollisionVertices( Dictionary<string, object> shape ) => VmdlImporter.CollisionVertices( shape );

	/// <summary>Add a mesh with triangle materials relative to its group's range in the combined surface table.</summary>
	public static void AddCollisionMesh( PhysicsBodyBuilder body, Dictionary<string, object> mesh, int surfaceCount, int surfaceOffset = 0 )
	{
		ArgumentNullException.ThrowIfNull( body );
		ArgumentNullException.ThrowIfNull( mesh );
		ArgumentOutOfRangeException.ThrowIfNegative( surfaceCount );
		ArgumentOutOfRangeException.ThrowIfNegative( surfaceOffset );
		VmdlImporter.AddCollisionMesh( body, mesh, surfaceCount, surfaceOffset );
	}

	public ulong DefaultMeshGroupMask => file.DefaultMeshGroupMask;
	public IReadOnlyList<DrawCall> Draws => draws;

	/// <summary>Look up a fragment by its authored draw descriptor, which may differ from draw order.</summary>
	public DrawCall AggregateDrawCall( int descriptor )
	{
		int index = file.AggregateDrawCall( descriptor );
		return (uint)index < draws.Length ? draws[index] : null;
	}

	/// <summary>Resolve a material through a named skin, falling back to the original slot.</summary>
	public string MaterialFor( string material, string skin )
	{
		if ( !string.IsNullOrEmpty( skin ) )
			for ( int i = 1; i < file.MaterialGroups.Count; i++ )
				if ( string.Equals( file.MaterialGroups[i].Name, skin, StringComparison.OrdinalIgnoreCase ) )
					return file.MaterialFor( material, i );
		return material;
	}

	/// <summary>One indexed draw from a compiled mesh.</summary>
	public sealed class DrawCall
	{
		readonly ModelMesh Mesh;
		readonly MeshDrawCall Draw;
		readonly MeshVertexBuffer positions;
		readonly VertexField? position;
		readonly int vertexOffset;
		readonly MeshIndexBuffer indices;
		readonly int startIndex;

		internal DrawCall( ModelMesh mesh, int index, MeshDrawCall draw )
		{
			Mesh = mesh;
			MeshIndex = index;
			Draw = draw;
			if ( draw.IndexCount <= 0 || draw.VertexBuffers.Count == 0 ) return;
			indices = mesh.IndexBuffers[draw.IndexBuffer.Buffer];
			if ( draw.IndexBuffer.Offset < 0 || draw.IndexBuffer.Offset % indices.Size != 0 )
				throw new System.IO.InvalidDataException( "Invalid index buffer offset" );
			startIndex = checked(draw.StartIndex + draw.IndexBuffer.Offset / indices.Size);
			if ( startIndex < 0 || draw.IndexCount > indices.Count - startIndex )
				throw new System.IO.InvalidDataException( "Draw exceeds its index buffer" );

			foreach ( var binding in draw.VertexBuffers )
			{
				var buffer = mesh.VertexBuffers[binding.Buffer];
				if ( buffer.Find( "POSITION" ) is not { } field ) continue;
				positions = buffer;
				position = field;
				vertexOffset = binding.Offset;
				break;
			}
		}

		public int MeshIndex { get; }
		public IReadOnlyList<(int Buffer, int Offset)> VertexBuffers => Draw.VertexBuffers;
		public int IndexCount => Draw.IndexCount;
		public bool HasPositions => position.HasValue;

		/// <summary>Vertex index relative to the bound streams.</summary>
		public int GetIndex( int index )
		{
			if ( indices is null || (uint)index >= Draw.IndexCount ) throw new ArgumentOutOfRangeException( nameof( index ) );
			return checked((int)indices[startIndex + index] + Draw.BaseVertex);
		}

		public Vector3 GetPosition( int vertex )
		{
			if ( position is not { } field ) throw new InvalidOperationException( "The draw has no positions" );
			ArgumentOutOfRangeException.ThrowIfNegative( vertex );
			var row = positions.Data.AsSpan( vertexOffset ).Slice( checked(vertex * positions.Stride), positions.Stride );
			var v = field.Read( row[field.Offset..] );
			return new Vector3( v.X, v.Y, v.Z );
		}

		public string Material => Draw.Material;
		public Color Tint => new( Draw.Tint.X, Draw.Tint.Y, Draw.Tint.Z );
		public byte LodMask => Mesh.LodMask;
		public ulong MeshGroupMask => Mesh.MeshGroupMask;
		public bool Lightmapped => (Draw.Flags & MeshDrawFlags.BakedLightingFromLightmap) != 0;
		public bool VertexLit => (Draw.Flags & MeshDrawFlags.BakedLightingFromVertexStream) != 0;
		public BBox MeshBounds => new( Mesh.Mins, Mesh.Maxs );

		/// <summary>
		/// Build vertex and index buffers for indices from these streams. Takes ownership of
		/// the index array and remaps it in place. Index order and submesh ranges are preserved.
		/// </summary>
		public Mesh CreateMesh( Material material, int[] indices )
		{
			ArgumentNullException.ThrowIfNull( indices );
			if ( indices.Length == 0 || Draw.VertexBuffers.Count == 0 )
				throw new ArgumentException( "An indexed mesh needs vertices and indices.", nameof( indices ) );

			int first = indices.Min();
			if ( first < 0 ) throw new ArgumentOutOfRangeException( nameof( indices ) );
			int count = checked(indices.Max() - first + 1);
			List<int> selection = null;
			if ( count > indices.Length )
			{
				selection = VmdlImporter.CompactIndices( indices );
				count = selection.Count;
				first = 0;
			}
			else if ( first != 0 )
			{
				for ( int i = 0; i < indices.Length; i++ ) indices[i] -= first;
			}

			var mesh = new Mesh( material );
			foreach ( var binding in Draw.VertexBuffers )
			{
				var vb = Mesh.VertexBuffers[binding.Buffer];
				var data = vb.Data.AsMemory( binding.Offset );
				var rows = vb.Fields.Any( field => field.PerInstance ) ? data
					: VmdlImporter.DrawVertices( data, vb.Stride, first, count, 0, selection );
				mesh.AddVertexStream( vb.Fields, vb.Stride, rows.Span );
			}
			mesh.CreateIndexBuffer( indices.Length, indices );
			return mesh;
		}
	}
}
