using Sandbox.Rendering;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Sandbox;

/// <summary>
/// A scene object which is used to draw lines
/// </summary>
public class SceneLineObject : SceneCustomObject
{
	public enum CapStyle
	{
		None = 0,
		[Icon( "signal_cellular_4_bar" )]
		Triangle = 1,
		[Icon( "label_important" )]
		Arrow = 2,
		[Icon( "fiber_smart_record" )]
		Rounded = 3
	}

	public enum FaceMode
	{
		[Icon( "settings_ethernet" )]
		Camera = 0,
		[Icon( "rotate_90_degrees_cw" )]
		Normal = 1,
		[Icon( "circle" )]
		Cylinder = 2,
	}

	[Obsolete( "Use Material property instead", false )]
	public Texture LineTexture
	{
		get => Attributes.GetTexture( "BaseTexture" );
		set => Attributes.Set( "BaseTexture", value ?? Texture.White );
	}

	private static Material _defaultMaterial = Material.FromShader( "line" );
	public Material Material = _defaultMaterial;

	public CapStyle StartCap
	{
		get => (CapStyle)Attributes.GetInt( "StartCap" );
		set => Attributes.Set( "StartCap", (int)value );
	}

	public CapStyle EndCap
	{
		get => (CapStyle)Attributes.GetInt( "EndCap" );
		set => Attributes.Set( "EndCap", (int)value );
	}

	public FaceMode Face
	{
		get => (FaceMode)_csAttributes.GetInt( "FaceMode" );
		set => _csAttributes.Set( "FaceMode", (int)value );
	}

	public bool Wireframe
	{
		get => Attributes.GetComboBool( "D_WIREFRAME" );
		set => Attributes.SetCombo( "D_WIREFRAME", value );
	}

	public bool Lighting
	{
		get => Attributes.GetComboBool( "D_ENABLE_LIGHTING" );
		set => Attributes.SetCombo( "D_ENABLE_LIGHTING", value );
	}

	[Obsolete( "Use Sampler State property instead" )]
	public bool Clamped
	{
		get => _clamped;
		set
		{
			_clamped = value;
			if ( _clamped )
			{
				Attributes.Set( "SamplerIndex", SamplerState.GetBindlessIndex( ClampSampler ) );
			}
			else
			{
				Attributes.Set( "SamplerIndex", SamplerState.GetBindlessIndex( WrapSampler ) );
			}
		}
	}

	private bool _clamped = false;

	public SamplerState SamplerState
	{
		get => _samplerState;
		set
		{
			_samplerState = value;
			Attributes.Set( "SamplerIndex", SamplerState.GetBindlessIndex( _samplerState ) );
		}
	}

	private SamplerState _samplerState = new() { Filter = FilterMode.Anisotropic, MaxAnisotropy = 8, AddressModeU = TextureAddressMode.Wrap, AddressModeV = TextureAddressMode.Wrap };

	public int Smoothness
	{
		get => Attributes.GetInt( "Smoothness" );
		set => Attributes.Set( "Smoothness", value );
	}

	public bool Opaque
	{
		set
		{
			Attributes.SetCombo( "D_OPAQUE", value ? 1 : 0 );
			Flags.IsOpaque = value;
			Flags.IsTranslucent = !value;
		}
	}

	private int _roundedCapSegments = 8;
	private int _tessellationLevel = 1; // Number of subdivisions between left and right sides of each segment

	/// <summary>
	/// Number of tessellation subdivisions across the width of each line segment.
	/// 1 = no tessellation (just left and right), 2 = one subdivision in the middle, etc.
	/// Higher values create smoother curves and more detailed geometry but use more vertices.
	/// </summary>
	public int TessellationLevel
	{
		get => _tessellationLevel;
		set => _tessellationLevel = Math.Max( 1, value );
	}

	private struct LinePoint( uint offset, in Vector3 position, in Vector3 normal, Color color, float width, float textureCoord )
	{
		public uint Offset = offset;
		public Vector3 Position = position;
		public Vector3 Normal = normal;
		public Color Color = color;
		public float Width = width;
		public float TextureCoord = textureCoord;
	}

	private struct LineVertex()
	{
		[VertexLayout.Position] public Vector3 Position = default;
		[VertexLayout.Normal] public Vector3 Normal = default;
		[VertexLayout.Tangent] public Vector3 Tangent = default;
		[VertexLayout.Color] public Color Color = default;
		[VertexLayout.TexCoord] public Vector2 TextureCoord = default;
	}

	private static ComputeShader _cs = new( "shaders/passes/frame/line_cs.shader" );
	private RenderAttributes _csAttributes = new();
	private GpuBuffer<LinePoint> _pointBuffer;
	private GpuBuffer<LineVertex> _vertexBuffer;
	private GpuBuffer<uint> _indexBuffer;
	private static readonly SamplerState WrapSampler = new() { Filter = FilterMode.Anisotropic, MaxAnisotropy = 8, AddressModeU = TextureAddressMode.Wrap, AddressModeV = TextureAddressMode.Wrap };
	private static readonly SamplerState ClampSampler = new() { Filter = FilterMode.Anisotropic, MaxAnisotropy = 8, AddressModeU = TextureAddressMode.Clamp, AddressModeV = TextureAddressMode.Clamp };
	private LinePoint[] _points = [];
	private readonly CommandList _commandList = new( "SceneLine" );

	// The points' upload and the dispatch making the vertices from them, recorded before the draw (or for a whole run of
	// objects before their draws, PrepareRunDraw), and whether that's been done for the next draw
	private readonly CommandList _generateList = new( "SceneLine vertices" );
	private bool _prepared;
	private BBox _bounds;

	/// <summary>
	/// What the compute shader makes the vertices from, beside the points: the buffers it writes, and its settings.
	/// </summary>
	private readonly record struct VertexSource( GpuBuffer<LineVertex> Vertices, GpuBuffer<uint> Indices, int PointCount, int Face, int StartCap, int EndCap, int TessellationLevel, int RoundedCapSegments );

	/// <summary>What the vertices were last asked to be made from (<see cref="_sourcePoints"/> holds its points).</summary>
	private VertexSource _source;

	/// <summary>The points the vertices were last asked to be made from.</summary>
	private LinePoint[] _sourcePoints = [];

	/// <summary>Whether the vertex buffer holds the vertices of <see cref="_source"/>: their dispatch ran in a view.</summary>
	private bool _hasCurrentVertices;

	/// <summary>
	/// Whether this frame's draws make the vertices first. A line that hasn't changed keeps the ones it has; one facing the
	/// camera makes them in each view, since its dispatch reads the view's camera position.
	/// </summary>
	private bool _buildsVertices;

	private int _pointCount;
	private int _pointCapacity;

	private int _indexCapacity;
	private int _vertexCapacity;

	public SceneLineObject( SceneWorld sceneWorld ) : base( sceneWorld )
	{
#pragma warning disable CS0618
		LineTexture = Texture.White;
#pragma warning restore CS0618
	}

	public void StartLine()
	{
		_pointCount = 0;

		_bounds = BBox.FromPositionAndSize( Transform.Position, 10 );
	}

	public void AddLinePoint( in Vector3 pos, Color color, float width )
	{
		AddLinePoint( pos, color, width, _pointCount / 20.0f );
	}

	public void AddLinePoint( in Vector3 pos, Color color, float width, float textureCoord )
	{
		AddLinePoint( pos, Vector3.Up, color, width, textureCoord );
	}

	public void AddLinePoint( in Vector3 pos, in Vector3 normal, Color color, float width, float textureCoord )
	{
		if ( _pointCount > 0 && _points[_pointCount - 1].Position.DistanceSquared( pos ) < 0.01f )
			return;

		if ( _pointCount >= _points.Length )
		{
			Array.Resize( ref _points, Math.Max( 8, _points.Length * 2 ) );
		}

		_points[_pointCount] = new LinePoint( 0, pos, normal, color, width, textureCoord );

		_pointCount++;
		_bounds = _bounds.AddPoint( pos );
	}

	/// <summary>
	/// Calculate the number of vertices needed for a specific cap type
	/// </summary>
	private int GetCapVertexCount( CapStyle capStyle )
	{
		return capStyle switch
		{
			CapStyle.None => 0,
			CapStyle.Triangle => 1, // 1 additional vertex (center)
			CapStyle.Arrow => 3, // Additional triangle
			CapStyle.Rounded => _roundedCapSegments + 1 + 1, // Multiple vertices for the rounded cap
			_ => 0
		};
	}

	/// <summary>
	/// Calculate the number of indices needed for a specific cap type
	/// </summary>
	private int GetCapIndexCount( CapStyle capStyle )
	{
		return capStyle switch
		{
			CapStyle.None => 0,
			CapStyle.Triangle => 3, // One triangle (3 indices)
			CapStyle.Arrow => 3,    // One triangle (3 indices)
			CapStyle.Rounded => _roundedCapSegments * 3, // Multiple triangles (3 indices each)
			_ => 0
		};
	}

	public void EndLine()
	{
		Bounds = _bounds;

		if ( _pointCount == 0 )
			return;

		var startCap = StartCap;
		var endCap = EndCap;

		if ( _pointCount > _pointCapacity )
		{
			MainThread.QueueDispose( _pointBuffer );

			_pointCapacity = (int)(_pointCount * 1.5);
			_pointBuffer = new GpuBuffer<LinePoint>( _pointCapacity, GpuBuffer.UsageFlags.Structured );
		}

		if ( CalculateIndexCount() > _indexCapacity )
		{
			MainThread.QueueDispose( _indexBuffer );

			_indexCapacity = (int)(CalculateIndexCount() * 1.5);
			_indexBuffer = new GpuBuffer<uint>( _indexCapacity, GpuBuffer.UsageFlags.Index | GpuBuffer.UsageFlags.Structured );
		}

		if ( CalculateVertexCount() > _vertexCapacity )
		{
			MainThread.QueueDispose( _vertexBuffer );

			_vertexCapacity = (int)(CalculateVertexCount() * 1.5);
			_vertexBuffer = new GpuBuffer<LineVertex>( _vertexCapacity, GpuBuffer.UsageFlags.Vertex | GpuBuffer.UsageFlags.Structured );
		}

		if ( Face == FaceMode.Cylinder )
		{
			// Unsupported on Cylinder
			_csAttributes.Set( "StartCap", 0 );
			_csAttributes.Set( "EndCap", 0 );
		}
		else
		{
			_csAttributes.Set( "StartCap", (int)startCap );
			_csAttributes.Set( "EndCap", (int)endCap );
		}

		_csAttributes.Set( "TessellationLevel", _tessellationLevel );
		_csAttributes.Set( "RoundedCapSegments", _roundedCapSegments );

		BuildCommandList();
	}

	public void Clear()
	{
		_pointCount = 0;

		_pointCapacity = 0;
		_vertexCapacity = 0;
		_indexCapacity = 0;

		MainThread.QueueDispose( _pointBuffer );
		MainThread.QueueDispose( _vertexBuffer );
		MainThread.QueueDispose( _indexBuffer );

		_pointBuffer = default;
		_vertexBuffer = default;
		_indexBuffer = default;

		_commandList.Reset();
		_generateList.Reset();
		_prepared = false;
	}

	private int CalculateIndexCount()
	{
		// With tessellation, each segment creates tessellationLevel * 2 triangles
		// (tessellationLevel quads, each quad = 2 triangles, each triangle = 3 indices)
		int indicesPerSegment = _tessellationLevel * 2 * 3;
		int lineIndices = (_pointCount - 1) * indicesPerSegment;

		// Add indices for caps
		int capIndices = GetCapIndexCount( StartCap ) + GetCapIndexCount( EndCap );

		return lineIndices + capIndices;
	}

	private int CalculateVertexCount()
	{
		// Basic line vertices (tessellationLevel + 1 vertices per point to create tessellationLevel segments across width)
		int lineVertices = _pointCount * (_tessellationLevel + 1);

		// Add vertices for caps
		int capVertices = GetCapVertexCount( StartCap ) + GetCapVertexCount( EndCap );

		return lineVertices + capVertices;
	}

	private void BuildCommandList()
	{
		_commandList.Reset();
		_generateList.Reset();
		_prepared = false;
		_buildsVertices = false;

		var indexCount = CalculateIndexCount();

		if ( indexCount < 6 )
			return;

		if ( !_pointBuffer.IsValid() || !_vertexBuffer.IsValid() || !_indexBuffer.IsValid() )
			return;

		UpdateVertexSource();
		_buildsVertices = Face == FaceMode.Camera || !_hasCurrentVertices;

		if ( _buildsVertices )
		{
			// Upload point data to GPU (deferred to render thread)
			_generateList.SetBufferData( _pointBuffer, _points, 0, _pointCount );

			// Compute shader attributes, set for the draw after it too
			SetComputeAttributes( _generateList );
			_generateList.DispatchCompute( _cs, _pointCount, 1, 1 );

			_generateList.ResourceBarrierTransition( (GpuBuffer)_vertexBuffer, ResourceState.UnorderedAccess, ResourceState.VertexOrIndexBuffer );
			_generateList.ResourceBarrierTransition( (GpuBuffer)_indexBuffer, ResourceState.UnorderedAccess, ResourceState.VertexOrIndexBuffer );
		}

		SetComputeAttributes( _commandList );

		// Setup and draw using sceneobjects attributes... this needs a good refactor.
		if ( Lighting )
		{
			_commandList.SetupLighting( this, Attributes );
		}

		_commandList.DrawIndexed( _vertexBuffer, (GpuBuffer)_indexBuffer, Material, 0, indexCount, Attributes );
	}

	/// <summary>
	/// Takes this frame's points and settings as the vertices' source. When they differ from the last ones, the vertices
	/// aren't current until their dispatch runs again.
	/// </summary>
	private void UpdateVertexSource()
	{
		var source = new VertexSource(
			_vertexBuffer,
			_indexBuffer,
			_pointCount,
			_csAttributes.GetInt( "FaceMode" ),
			_csAttributes.GetInt( "StartCap" ),
			_csAttributes.GetInt( "EndCap" ),
			_csAttributes.GetInt( "TessellationLevel" ),
			_csAttributes.GetInt( "RoundedCapSegments" ) );
		var points = _points.AsSpan( 0, _pointCount );

		if ( source == _source && MemoryMarshal.AsBytes( points ).SequenceEqual( MemoryMarshal.AsBytes( _sourcePoints.AsSpan( 0, _pointCount ) ) ) )
			return;

		if ( _sourcePoints.Length < _pointCount )
			_sourcePoints = new LinePoint[_points.Length];

		points.CopyTo( _sourcePoints );
		_source = source;
		_hasCurrentVertices = false;
	}

	/// <summary>Records the points' upload and the dispatch making the vertices from them.</summary>
	private void BuildVertices()
	{
		_generateList.ExecuteOnRenderThread();
		_hasCurrentVertices = true;
	}

	void SetComputeAttributes( CommandList list )
	{
		list.Attributes.Set( "PointBuffer", (GpuBuffer)_pointBuffer );
		list.Attributes.Set( "VertexBuffer", (GpuBuffer)_vertexBuffer );
		list.Attributes.Set( "IndexBuffer", (GpuBuffer)_indexBuffer );
		list.Attributes.Set( "PointCount", _pointCount );
		list.Attributes.Set( "FaceMode", _csAttributes.GetInt( "FaceMode" ) );
		list.Attributes.Set( "StartCap", _csAttributes.GetInt( "StartCap" ) );
		list.Attributes.Set( "EndCap", _csAttributes.GetInt( "EndCap" ) );
		list.Attributes.Set( "TessellationLevel", _csAttributes.GetInt( "TessellationLevel" ) );
		list.Attributes.Set( "RoundedCapSegments", _csAttributes.GetInt( "RoundedCapSegments" ) );
	}

	internal override bool PreparesRunDraw => !IsGameDrawn && _buildsVertices;

	internal override void PrepareRunDraw()
	{
		BuildVertices();
		_prepared = true;
	}

	public override void RenderSceneObject()
	{
		base.RenderSceneObject();
		if ( _buildsVertices && !_prepared ) BuildVertices();
		_prepared = false;
		_commandList.ExecuteOnRenderThread();
	}
}
