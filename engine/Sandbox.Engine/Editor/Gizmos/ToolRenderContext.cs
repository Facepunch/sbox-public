namespace Sandbox;

public sealed class ToolRenderContext
{
	static Material LineMaterial => field ??= Material.Load( "materials/gizmo/line.vmat" );
	static Material PointMaterial => field ??= Material.Load( "materials/gizmo/sprite.vmat" );
	static Material ScreenLineMaterial => field ??= Material.Load( "materials/dev/debug_wireframe_2d.vmat" );
	readonly SceneWorld _world;
	readonly List<Batch> _batches = [];
	Transform _transform;
	bool _enabled;
	int _cursor;

	internal int Version { get; set; }
	internal bool Dirty { get; set; } = true;
	public ToolRenderView View { get; private set; }
	public Color Color { get; set; }
	public float LineThickness { get; set; }
	internal bool IgnoreDepth { get; set; }
	public int RenderOrder { get; set; }
	internal Component Component { get; set; }
	public string Tag { get; set; }

	internal ToolRenderContext( SceneWorld world ) => _world = world;

	internal void Begin( Transform transform, bool enabled, ToolRenderView view )
	{
		_transform = transform;
		_enabled = enabled;
		View = view;
		_cursor = 0;
		Color = Color.White;
		LineThickness = 1;
		IgnoreDepth = true;
		RenderOrder = 0;
		Component = null;
		Tag = null;
	}

	internal void End()
	{
		for ( var i = _cursor; i < _batches.Count; ++i )
			_batches[i].Dispose();
		_batches.RemoveRange( _cursor, _batches.Count - _cursor );
	}

	internal void SetTransform( Transform transform )
	{
		_transform = transform;
		foreach ( var batch in _batches )
		{
			if ( batch.Kind == Primitive.Points )
				Dirty = true;
			else if ( batch.Kind is (Primitive.Lines or Primitive.Triangles) && batch.Object.IsValid() )
				batch.Object.Transform = transform;
		}
	}

	internal void SetEnabled( bool enabled )
	{
		_enabled = enabled;
		foreach ( var batch in _batches )
		{
			if ( batch.Object.IsValid() )
				batch.Object.RenderingEnabled = enabled;
		}
	}

	public void DrawLines( ReadOnlySpan<Vector3> positions ) => Draw( positions, default, Primitive.Lines, LineThickness, LineMaterial );

	internal void DrawIndexedLines( ReadOnlySpan<Vector3> positions, ReadOnlySpan<int> indices )
	{
		if ( !indices.IsEmpty )
			Draw( positions, indices, Primitive.Lines, LineThickness, LineMaterial );
	}

	internal void DrawIndexedTriangles( ReadOnlySpan<Vector3> positions, ReadOnlySpan<int> indices, Material material )
	{
		if ( !indices.IsEmpty )
			Draw( positions, indices, Primitive.Triangles, 1, material );
	}

	/// <summary>Draw depth-tested triangles over the finished scene.</summary>
	public void DrawTriangles( ReadOnlySpan<Vector3> positions, Material material )
	{
		if ( positions.Length % 3 != 0 ) throw new ArgumentException( "Triangles require triples of vertices.", nameof( positions ) );
		ArgumentNullException.ThrowIfNull( material );
		Draw( positions, default, Primitive.Triangles, 1, material );
	}

	public void DrawPoints( ReadOnlySpan<Vector3> positions, float size = 8 ) => Draw( positions, default, Primitive.Points, size, PointMaterial );

	public void DrawScreenLines( ReadOnlySpan<Vector2> positions )
	{
		if ( positions.IsEmpty )
			return;
		if ( positions.Length % 2 != 0 )
			throw new ArgumentException( "Lines require pairs of vertices.", nameof( positions ) );
		if ( View.Size.x <= 0 || View.Size.y <= 0 )
			throw new InvalidOperationException( "Screen drawing requires a view with a positive size." );

		if ( _cursor == _batches.Count )
			_batches.Add( new Batch( _world ) );
		var batch = _batches[_cursor++];
		var vertexCount = VertexCapacity( batch, positions.Length, 2 );
		using var buffer = new PooledSpan<ScreenVertex>( vertexCount );
		var vertices = buffer.Span;
		var scale = new Vector2( 2 / View.Size.x, -2 / View.Size.y );
		var offset = new Vector2( -1, 1 );
		Color32 color = Color;
		for ( var i = 0; i < positions.Length; i += 2 )
		{
			var start = positions[i] * scale + offset;
			var end = positions[i + 1] * scale + offset;
			var first = new Vector4( start.x, start.y, 0.5f, 1 );
			vertices[i] = new ScreenVertex
			{
				Position = first,
				Color = color,
				FirstLinePosition = first
			};
			vertices[i + 1] = vertices[i] with { Position = new Vector4( end.x, end.y, 0.5f, 1 ) };
		}
		vertices[positions.Length..].Clear();
		Submit( batch, vertices, Primitive.ScreenLines, positions.Length, BBox.FromPositionAndSize( 0, float.MaxValue ), ScreenLineMaterial );
	}

	static int VertexCapacity( Batch batch, int count, int verticesPerPrimitive )
	{
		const int maxSpareVertices = 1024;
		var capacity = batch.Object.IsValid() ? batch.Object.VertexCount : 0;
		var spare = Math.Min( count / 4, maxSpareVertices / 2 );
		return count <= capacity && capacity - count <= maxSpareVertices && capacity % verticesPerPrimitive == 0
			? capacity
			: checked(count + spare - spare % verticesPerPrimitive);
	}

	void Draw( ReadOnlySpan<Vector3> positions, ReadOnlySpan<int> indices, Primitive kind, float size, Material material )
	{
		if ( !indices.IsEmpty && positions.IsEmpty )
			throw new ArgumentException( "Indices require vertex positions.", nameof( positions ) );
		if ( positions.IsEmpty )
			return;
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( size );

		var points = kind == Primitive.Points;
		var count = indices.IsEmpty ? positions.Length : indices.Length;
		if ( kind == Primitive.Lines && count % 2 != 0 )
			throw new ArgumentException( "Lines require pairs of vertices or indices." );

		if ( _cursor == _batches.Count )
			_batches.Add( new Batch( _world ) );
		var batch = _batches[_cursor++];
		var vertexCount = points ? count : VertexCapacity( batch, count, kind == Primitive.Triangles ? 3 : 2 );

		using var buffer = new PooledSpan<ToolVertex>( vertexCount );
		var vertices = buffer.Span;
		var vertex = new ToolVertex
		{
			Color = Color,
			Normal = Vector3.Up,
			TexCoord = new Vector4( size, size, 0, 0 )
		};
		var bounds = points ? BBox.FromPositionAndSize( 0, float.MaxValue ) : new BBox( positions[0], positions[0] );
		for ( var i = 0; i < count; ++i )
		{
			var position = positions[indices.IsEmpty ? i : indices[i]];
			if ( !points )
			{
				if ( !position.IsFinite )
					throw new ArgumentException( "Vertex positions must be finite.", nameof( positions ) );
				bounds = bounds.AddPoint( position );
			}
			vertices[i] = vertex with { Position = points ? _transform.PointToWorld( position ) : position };
		}
		vertices[count..].Clear();
		Submit( batch, vertices, kind, count, bounds, material );
		if ( kind == Primitive.Lines )
			batch.Object.Attributes.Set( "LineThickness", size );
		if ( points )
			batch.Object.Attributes.Set( "TextureColor", Texture.White );
	}

	void Submit<T>( Batch batch, Span<T> vertices, Primitive kind, int count, BBox bounds, Material material ) where T : unmanaged
	{
		batch.Upload( vertices, kind, bounds, material );
		var sceneObject = batch.Object;
		var screenSpace = kind == Primitive.ScreenLines;
		var opaque = kind == Primitive.Lines && !IgnoreDepth;
		sceneObject.SetVertexRange( 0, count );
		sceneObject.Transform = kind is Primitive.Lines or Primitive.Triangles ? _transform : Transform.Zero;
		sceneObject.RenderLayer = kind switch
		{
			Primitive.ScreenLines => SceneRenderLayer.ToolScreenOverlay,
			// Through-wall markers draw after both edge passes. Lines control depth testing in their material.
			Primitive.Points when IgnoreDepth => SceneRenderLayer.OverlayWithoutDepth,
			_ => SceneRenderLayer.OverlayWithDepth
		};
		sceneObject.Component = Component;
		sceneObject.Tags.RemoveAll();
		if ( !string.IsNullOrEmpty( Tag ) )
			sceneObject.Tags.Add( Tag );
		sceneObject.Flags.CastShadows = false;
		sceneObject.Flags.IsOpaque = opaque;
		sceneObject.Flags.IsTranslucent = !opaque;
		sceneObject.Attributes.SetCombo( "D_NO_ZTEST", screenSpace || (kind != Primitive.Triangles && IgnoreDepth) ? 1 : 0 );
		sceneObject.Attributes.Set( "RenderOrder", RenderOrder );
		sceneObject.RenderingEnabled = _enabled;
	}

	internal void Clear()
	{
		foreach ( var batch in _batches )
			batch.Dispose();
		_batches.Clear();
	}

	sealed class Batch( SceneWorld world ) : IDisposable
	{
		public SceneMeshObject Object { get; private set; }
		public Primitive Kind { get; private set; }

		Material _material;

		public void Upload<T>( Span<T> vertices, Primitive kind, BBox bounds, Material material ) where T : unmanaged
		{
			if ( !Object.IsValid() || Object.VertexCount != vertices.Length || Kind != kind || _material != material )
			{
				DeleteObject();
				_material = material;
				var topology = kind switch
				{
					Primitive.Points => Graphics.PrimitiveType.Points,
					Primitive.Triangles => Graphics.PrimitiveType.Triangles,
					_ => Graphics.PrimitiveType.Lines
				};
				Object = SceneMeshObject.Create( world, material, topology, vertices, bounds );
			}
			else
			{
				Object.SetVertexBufferData( vertices );
				Object.LocalBounds = bounds;
			}
			Kind = kind;
		}

		void DeleteObject()
		{
			if ( world.IsValid() && Object.IsValid() )
			{
				Object.RenderingEnabled = false;
				Object.Delete();
			}
			Object = null;
		}

		public void Dispose() => DeleteObject();
	}

	enum Primitive
	{
		Lines,
		Triangles,
		Points,
		ScreenLines
	}

	struct ToolVertex
	{
		[VertexLayout.Position] public Vector3 Position;
		[VertexLayout.Color] public Color32 Color;
		[VertexLayout.Normal] public Vector3 Normal;
		[VertexLayout.TexCoord] public Vector4 TexCoord;
	}

	struct ScreenVertex
	{
		[VertexLayout.Position] public Vector4 Position;
		[VertexLayout.Color] public Color32 Color;
		[VertexLayout.TexCoord( 1 )] public Vector4 FirstLinePosition;
	}
}
