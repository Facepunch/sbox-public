using NativeEngine;
using System.Runtime.InteropServices;

namespace Sandbox
{
	/// <summary>
	/// Possible primitive types of a <see cref="Mesh"/>.
	/// </summary>
	[Expose]
	public enum MeshPrimitiveType
	{
		Points,
		Lines,
		LineStrip,
		Triangles,
		TriangleStrip
	}

	/// <summary>
	/// A <a href="https://en.wikipedia.org/wiki/Polygon_mesh">mesh</a> is a basic version of a <see cref="Model"/>,
	/// containing a set of vertices and indices which make up faces that make up a shape.
	///
	/// <para>A set of meshes can be used to create a <see cref="Model"/> via the <see cref="ModelBuilder"/> class.</para>
	/// </summary>
	[Expose]
	public partial class Mesh : IValid
	{
		internal IMesh native;
		internal long instanceId;
		private int renderPrimType = (int)RenderPrimitiveType.RENDER_PRIM_TRIANGLES;

		// Whether the models built with the native mesh have bones or attachments, or null before one was built (BuildingModel)
		private bool? rigged;

		// What made the native mesh (every constructor sets it), and each edit since in order, for RebuildNative. Edits of different
		// kinds set different fields, so one replaces the last of its kind unless a sub mesh came between: what one makes reads them.
		private readonly Func<IMesh> createNative;
		private readonly List<(NativeEdit Kind, Action<IMesh> Apply)> nativeEdits = [];
		private enum NativeEdit { SubMesh, PrimitiveType, Material, Bounds, UvDensity, VertexRange, IndexRange, IndexBuffer }

		// The models built with the native mesh, and each native mesh RebuildNative moved from with its models, which draw its
		// buffers too: edits reach it, and it's kept, until they're all collected or destroyed. Each had the vertex buffer.
		private List<WeakReference<Model>> nativeModels = [];
		private readonly List<(IMesh Native, List<WeakReference<Model>> Models)> earlierNatives = [];

		public Mesh() : this( null, MeshPrimitiveType.Triangles )
		{

		}

		public Mesh( Material material, MeshPrimitiveType primType = MeshPrimitiveType.Triangles ) : this( "mesh", material, primType )
		{
		}

		public Mesh( string name, Material material, MeshPrimitiveType primType = MeshPrimitiveType.Triangles )
		{
			if ( string.IsNullOrWhiteSpace( name ) )
				name = "mesh";

			renderPrimType = (int)MeshPrimTypeToRenderPrimType( primType );
			createNative = () => MeshGlue.CreateRenderMesh( material != null ? material.native : IntPtr.Zero, (int)MeshPrimTypeToRenderPrimType( primType ), name );
			native = createNative();

			if ( native.IsNull ) throw new Exception( "RenderMesh pointer cannot be null!" );

			Buffers.Materials.Add( material );

			instanceId = native.GetBindingPtr().ToInt64();
		}

		// Edit the native mesh, and each one it moved from that a model still draws, as the one all its models shared before
		private void EditNative( NativeEdit kind, Action<IMesh> apply )
		{
			ReleaseEarlierNatives();
			apply( native );
			foreach ( var (earlier, _) in earlierNatives ) apply( earlier );
			var last = nativeEdits.FindLastIndex( e => e.Kind == kind || e.Kind == NativeEdit.SubMesh );
			if ( kind != NativeEdit.SubMesh && last >= 0 && nativeEdits[last].Kind == kind )
				nativeEdits.RemoveAt( last );
			nativeEdits.Add( (kind, apply) );
		}

		private void ReleaseEarlierNatives() => earlierNatives.RemoveAll( e =>
		{
			if ( e.Models.Exists( Alive ) ) return false;
			MainThread.Queue( () => e.Native.DestroyStrongHandle() );
			return true;
		} );

		private static bool Alive( WeakReference<Model> model ) => model.TryGetTarget( out var m ) && m.IsValid;

		// ModelBuilder is building a model: only models without bones or attachments share a native mesh. Each maps its bones by a table
		// sized then, and points at the native mesh's attachments, which adding another can move.
		internal void BuildingModel( bool withRig )
		{
			if ( rigged is { } was && (was || withRig) ) RebuildNative();
			rigged = withRig;
		}

		// ModelBuilder built the model with the native mesh, which edits reach while it's alive. Those let go of leave as the list fills.
		internal void BuiltModel( Model model )
		{
			if ( nativeModels.Count == nativeModels.Capacity ) nativeModels.RemoveAll( m => !Alive( m ) );
			nativeModels.Add( new( model ) );
		}

		// Move to a new native mesh made as this one was, without its bones and attachments. Models built with the old one keep those and its edits.
		private void RebuildNative()
		{
			var rebuilt = createNative();
			if ( rebuilt.IsNull ) throw new Exception( "RenderMesh pointer cannot be null!" );
			foreach ( var (_, apply) in nativeEdits ) apply( rebuilt );
			// The vertices are ours: this only has every draw read buffer 0, as every draw of the old one does
			if ( Buffers.Vertices.IsValid ) MeshGlue.SetMeshVertexBuffer( rebuilt );
			earlierNatives.Add( (native, nativeModels) );
			nativeModels = [];
			ReleaseEarlierNatives();
			native = rebuilt;
			instanceId = rebuilt.GetBindingPtr().ToInt64();
		}

		~Mesh()
		{
			var natives = earlierNatives.Select( e => e.Native ).Append( native ).ToArray();
			native = default;

			MainThread.Queue( () => Array.ForEach( natives, n => n.DestroyStrongHandle() ) );
		}

		/// <inheritdoc cref="IValid.IsValid"/>
		public bool IsValid => native.IsValid && native.IsStrongHandleValid();

		/// <summary>
		/// Sets the primitive type for this mesh.
		/// </summary>
		public MeshPrimitiveType PrimitiveType
		{
			set
			{
				renderPrimType = (int)MeshPrimTypeToRenderPrimType( value );
				EditNative( NativeEdit.PrimitiveType, n => MeshGlue.SetMeshPrimType( n, (int)MeshPrimTypeToRenderPrimType( value ) ) );
			}
		}

		/// <summary>
		/// Sets material for this mesh.
		/// </summary>
		public Material Material
		{
			set
			{
				EditNative( NativeEdit.Material, n => MeshGlue.SetMeshMaterial( n, value != null ? value.native : IntPtr.Zero ) );
				Buffers.Materials[0] = value;
			}
		}

		/// <summary>
		/// Add a sub mesh, drawing a range of the index buffer with its own <paramref name="material"/>.
		/// Create the vertex and index buffers before adding sub meshes.
		/// </summary>
		/// <param name="material">Material to draw this range with.</param>
		/// <param name="startIndex">First index of the range to draw.</param>
		/// <param name="indexCount">Number of indices to draw.</param>
		/// <param name="startVertex">Base vertex offset. Defaults to the whole vertex buffer when zero.</param>
		/// <param name="vertexCount">Number of vertices referenced. Defaults to the whole vertex buffer when zero.</param>
		public Mesh AddSubMesh( Material material, int startIndex, int indexCount, int startVertex = 0, int vertexCount = 0 )
		{
			// The range kept inside the buffers, which only the managed mesh has
			var vertices = VertexCount;
			var indices = IndexCount;
			if ( vertexCount <= 0 )
			{
				startVertex = 0;
				vertexCount = vertices;
			}

			startVertex = Math.Clamp( startVertex, 0, vertices );
			vertexCount = Math.Clamp( vertexCount, 0, vertices - startVertex );
			startIndex = Math.Clamp( startIndex, 0, indices );
			indexCount = Math.Clamp( indexCount, 0, indices - startIndex );

			var primType = renderPrimType;
			EditNative( NativeEdit.SubMesh, n => MeshGlue.AddMeshDrawCall( n, material != null ? material.native : IntPtr.Zero, primType, startIndex, indexCount, startVertex, vertexCount ) );

			// The first takes the place of a mesh's own draw without a material
			if ( Buffers.Materials is [null] ) Buffers.Materials[0] = material;
			else Buffers.Materials.Add( material );
			return this;
		}

		/// <summary>
		/// Sets AABB bounds for this mesh.
		/// </summary>
		public BBox Bounds
		{
			set
			{
				EditNative( NativeEdit.Bounds, n => MeshGlue.SetMeshBounds( n, value.Mins, value.Maxs ) );
			}

			// TODO - get
		}

		/// <summary>
		/// Used to calculate texture size for texture streaming.
		/// </summary>
		public float UvDensity
		{
			set
			{
				EditNative( NativeEdit.UvDensity, n => MeshGlue.SetMeshUvDensity( n, value ) );
			}
		}

		/// <summary>
		/// Set how many vertices this mesh draws (if there's no index buffer)
		/// </summary>
		public void SetVertexRange( int start, int count )
		{
			EditNative( NativeEdit.VertexRange, n => MeshGlue.SetMeshVertexRange( n, start, count ) );
		}

		/// <summary>
		/// Set how many indices this mesh draws
		/// </summary>
		public void SetIndexRange( int start, int count )
		{
			EditNative( NativeEdit.IndexRange, n => MeshGlue.SetMeshIndexRange( n, start, count ) );
		}

		/// <summary>
		/// Create vertex and index buffers.
		/// </summary>
		/// <param name="vb">Input vertex buffer. If it is indexed (<see cref="VertexBuffer.Indexed"/>), then index buffer will also be created.</param>
		/// <param name="calculateBounds">Whether to recalculate bounds from the vertex buffer.</param>
		public void CreateBuffers( VertexBuffer vb, bool calculateBounds = true )
		{
			var vertices_span = CollectionsMarshal.AsSpan( vb.Vertex );
			CreateVertexBuffer( vb.Vertex.Count, vertices_span );

			if ( vb.Indexed )
			{
				// This sucks but probably temp
				var indices = new int[vb.Index.Count];
				for ( int i = 0; i < indices.Length; ++i )
				{
					indices[i] = vb.Index[i];
				}

				CreateIndexBuffer( vb.Index.Count, indices );
			}

			if ( calculateBounds )
			{
				var bounds = new BBox();
				foreach ( var v in vb.Vertex )
				{
					bounds = bounds.AddPoint( v.Position );
				}

				Bounds = bounds;
			}
		}

		private static RenderPrimitiveType MeshPrimTypeToRenderPrimType( MeshPrimitiveType primType )
		{
			RenderPrimitiveType renderPrimType;
			switch ( primType )
			{
				case MeshPrimitiveType.Points:
					renderPrimType = RenderPrimitiveType.RENDER_PRIM_POINTS;
					break;
				case MeshPrimitiveType.Lines:
					renderPrimType = RenderPrimitiveType.RENDER_PRIM_LINES;
					break;
				case MeshPrimitiveType.LineStrip:
					renderPrimType = RenderPrimitiveType.RENDER_PRIM_LINE_STRIP;
					break;
				case MeshPrimitiveType.Triangles:
					renderPrimType = RenderPrimitiveType.RENDER_PRIM_TRIANGLES;
					break;
				case MeshPrimitiveType.TriangleStrip:
					renderPrimType = RenderPrimitiveType.RENDER_PRIM_TRIANGLE_STRIP;
					break;
				default:
					renderPrimType = RenderPrimitiveType.RENDER_PRIM_TRIANGLES;
					break;
			}

			return renderPrimType;
		}

		/// <summary>
		/// Triangulate a polygon made up of points, returns triangle indices into the list of vertices.
		/// </summary>
		public static unsafe Span<int> TriangulatePolygon( Span<Vector3> vertices )
		{
			if ( vertices.Length < 3 )
				return default;

			var indices = new int[(vertices.Length - 2) * 3];
			return TriangulatePolygon( vertices, indices );
		}

		internal static unsafe Span<int> TriangulatePolygon( scoped Span<Vector3> vertices, Span<int> indices )
		{
			fixed ( int* pIndices = indices )
			fixed ( Vector3* pVertices = vertices )
			{
				int count = MeshGlue.TriangulatePolygon( (IntPtr)pVertices, vertices.Length, (IntPtr)pIndices, indices.Length );
				return indices[..count];
			}
		}

		internal static void ClipPolygon( Span<Vector3> vertices, Vector3 a, Vector3 b, out Vector3[] outVertices )
		{
			unsafe
			{
				fixed ( Vector3* pVertices = vertices )
				{
					var arrVectors = CUtlVectorVector.Create( 0, 0 );
					MeshGlue.ClipPolygonLineSegment( (IntPtr)pVertices, vertices.Length, a, b, arrVectors );

					outVertices = new Vector3[arrVectors.Count()];
					for ( var i = 0; i < outVertices.Length; ++i )
						outVertices[i] = arrVectors.Element( i );

					arrVectors.DeleteThis();
				}
			}
		}
	}
}
