namespace Sandbox;

/// <summary>
/// A scene object drawing its own vertex buffer with one material (the editor's tool render context: gizmo lines
/// and points). Managed only: its vertices live in a <see cref="GpuBuffer"/>, and Borealis draws them as a custom object draws.
/// </summary>
internal sealed class SceneMeshObject : SceneCustomObject
{
	GpuBuffer _vertices;
	Action<SceneMeshObject, RenderAttributes> _draw;
	Material _material;
	Graphics.PrimitiveType _primitiveType;
	BBox _localBounds;
	int _vertexStart;
	int _vertexCount;

	public int VertexCount => _vertices?.ElementCount ?? 0;

	public new BBox LocalBounds
	{
		get => _localBounds;
		set
		{
			_localBounds = value;
			Bounds = value.Transform( Transform );
		}
	}

	SceneMeshObject( SceneWorld world ) : base( world )
	{
	}

	public static SceneMeshObject Create<T>( SceneWorld world, Material material, Graphics.PrimitiveType primitiveType, Span<T> vertices, BBox bounds ) where T : unmanaged
	{
		ThreadSafe.AssertIsMainThread();
		ArgumentNullException.ThrowIfNull( world );
		ArgumentNullException.ThrowIfNull( material );
		if ( !world.IsValid() )
			throw new ArgumentException( "Scene world is not valid.", nameof( world ) );
		SceneDynamicObject.ThrowIfUndefined( primitiveType );
		ArgumentOutOfRangeException.ThrowIfZero( vertices.Length );

		var vertexBuffer = new GpuBuffer<T>( vertices.Length, GpuBuffer.UsageFlags.Vertex, "SceneMeshObject vertices" );
		vertexBuffer.SetData( vertices );

		var result = new SceneMeshObject( world )
		{
			_vertices = vertexBuffer,
			_material = material,
			_primitiveType = primitiveType,
			_vertexCount = vertices.Length,
			_draw = static ( o, attributes ) => Graphics.Draw( (GpuBuffer<T>)o._vertices, o._material, o._vertexStart, o._vertexCount, attributes, o._primitiveType ),
		};

		// As native's buffer object: placed at the origin, the bounds it was made with
		result.LocalBounds = bounds;
		return result;
	}

	public void SetVertexBufferData<T>( Span<T> vertices ) where T : unmanaged
	{
		ThreadSafe.AssertIsMainThread();
		if ( !this.IsValid() || _vertices is not GpuBuffer<T> buffer )
			throw new InvalidOperationException( "Scene object has been deleted." );
		if ( vertices.Length != VertexCount )
			throw new ArgumentException( "Vertex count must match the existing buffer.", nameof( vertices ) );

		buffer.SetData( vertices );
	}

	public void SetVertexRange( int start, int count )
	{
		ThreadSafe.AssertIsMainThread();
		if ( !this.IsValid() || _vertices is null )
			throw new InvalidOperationException( "Scene object has no buffer geometry." );
		ArgumentOutOfRangeException.ThrowIfNegative( start );
		ArgumentOutOfRangeException.ThrowIfNegative( count );
		if ( (long)start + count > VertexCount )
			throw new ArgumentOutOfRangeException( nameof( count ), "Vertex range is outside the buffer." );

		_vertexStart = start;
		_vertexCount = count;
	}

	/// <summary>Draw the buffers with the object's own attributes (a tool overlay's depth test and order).</summary>
	public override void RenderSceneObject()
	{
		if ( _draw is null || _vertexCount <= 0 || !_material.IsValid() ) return;
		_draw( this, CreatedAttributes?.ManagedSet ?? Graphics.Attributes );
	}

	internal override void OnTransformChanged( in Transform transform )
	{
		base.OnTransformChanged( transform );
		Bounds = _localBounds.Transform( transform );
	}

	internal override void Destroyed()
	{
		base.Destroyed();

		// The renderer has let go of the object by now; the buffers go with it
		_vertices?.Dispose();
		_vertices = null;
		_draw = null;
	}
}
