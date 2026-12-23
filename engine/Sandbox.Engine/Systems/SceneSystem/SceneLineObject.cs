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

	public FaceMode Face { get; set; }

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
	private GpuBuffer<LinePoint> _pointBuffer;
	private GpuBuffer<LineVertex> _vertexBuffer;
	private GpuBuffer<uint> _indexBuffer;
	private static readonly SamplerState WrapSampler = new() { Filter = FilterMode.Anisotropic, MaxAnisotropy = 8, AddressModeU = TextureAddressMode.Wrap, AddressModeV = TextureAddressMode.Wrap };
	private static readonly SamplerState ClampSampler = new() { Filter = FilterMode.Anisotropic, MaxAnisotropy = 8, AddressModeU = TextureAddressMode.Clamp, AddressModeV = TextureAddressMode.Clamp };
	private LinePoint[] _points = [];
	private readonly CommandList _commandList = new( "SceneLine" );
	private Material _drawMaterial;
	private bool _drawLighting;

	// The points' upload and the dispatch making the vertices from them, recorded before the draw (or for a whole run of
	// objects before their draws, PrepareRunDraw), and whether that's been done for the next draw
	private readonly CommandList _generateList = new( "SceneLine vertices" );
	private bool _prepared;
	private BBox _bounds;

	/// <summary>
	/// What the compute shader makes the vertices from, beside the points: the buffers it writes, and its settings.
	/// </summary>
	private readonly record struct VertexSource( GpuBuffer<LinePoint> Points, GpuBuffer<LineVertex> Vertices, GpuBuffer<uint> Indices, int PointCount, FaceMode Face, CapStyle StartCap, CapStyle EndCap, int TessellationLevel, int RoundedCapSegments );

	/// <summary>What the vertices were last asked to be made from (<see cref="_sourcePoints"/> holds its points).</summary>
	private VertexSource _source;

	/// <summary>The points the vertices were last asked to be made from.</summary>
	private LinePoint[] _sourcePoints = [];

	// An older frame can still be generating its vertices while we record a new source.
	// Only the version recorded in the dispatch's own list can become current.
	private int _sourceVersion;
	private volatile int _builtVersion;
	private readonly Action<int> _markBuilt;

	private int _pointCount;
	private int _pointCapacity;

	private int _indexCapacity;
	private int _vertexCapacity;

	public SceneLineObject( SceneWorld sceneWorld ) : base( sceneWorld )
	{
		_markBuilt = version => _builtVersion = version;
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

		if ( _pointCount < 2 )
		{
			ResetCommands();
			return;
		}

		// Cylinders generate no cap geometry. Size the buffers and draw for the same caps the shader sees.
		var startCap = Face == FaceMode.Cylinder ? CapStyle.None : StartCap;
		var endCap = Face == FaceMode.Cylinder ? CapStyle.None : EndCap;
		var indexCount = (_pointCount - 1) * _tessellationLevel * 6 + GetCapIndexCount( startCap ) + GetCapIndexCount( endCap );
		var vertexCount = _pointCount * (_tessellationLevel + 1) + GetCapVertexCount( startCap ) + GetCapVertexCount( endCap );

		if ( _pointCount > _pointCapacity )
		{
			MainThread.QueueDispose( _pointBuffer );

			_pointCapacity = (int)(_pointCount * 1.5);
			_pointBuffer = new GpuBuffer<LinePoint>( _pointCapacity, GpuBuffer.UsageFlags.Structured );
		}

		if ( indexCount > _indexCapacity )
		{
			MainThread.QueueDispose( _indexBuffer );

			_indexCapacity = (int)(indexCount * 1.5);
			_indexBuffer = new GpuBuffer<uint>( _indexCapacity, GpuBuffer.UsageFlags.Index | GpuBuffer.UsageFlags.Structured );
		}

		if ( vertexCount > _vertexCapacity )
		{
			MainThread.QueueDispose( _vertexBuffer );

			_vertexCapacity = (int)(vertexCount * 1.5);
			_vertexBuffer = new GpuBuffer<LineVertex>( _vertexCapacity, GpuBuffer.UsageFlags.Vertex | GpuBuffer.UsageFlags.Structured );
		}

		var source = new VertexSource( _pointBuffer, _vertexBuffer, _indexBuffer, _pointCount, Face, startCap, endCap, _tessellationLevel, _roundedCapSegments );
		BuildCommandList( source, indexCount );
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
		_source = default;
		ResetCommands();
	}

	private void ResetCommands()
	{
		_drawMaterial = null;
		_commandList.Reset();
		_generateList.Reset();
	}

	private void BuildCommandList( in VertexSource source, int indexCount )
	{
		if ( !_pointBuffer.IsValid() || !_vertexBuffer.IsValid() || !_indexBuffer.IsValid() )
		{
			ResetCommands();
			return;
		}

		var sameLayout = source == _source;
		UpdateVertexSource( source, sameLayout );
		_generateList.Reset();

		// Camera-facing vertices depend on the view, even when the points are unchanged.
		if ( Face == FaceMode.Camera || _builtVersion != _sourceVersion )
		{
			// Upload point data to GPU (deferred to render thread)
			_generateList.SetBufferData( _pointBuffer, _points, 0, _pointCount );

			// Compute shader attributes, set for the draw after it too
			SetComputeAttributes( _generateList );
			_generateList.DispatchCompute( _cs, _pointCount, 1, 1 );

			_generateList.ResourceBarrierTransition( (GpuBuffer)_vertexBuffer, ResourceState.UnorderedAccess, ResourceState.VertexOrIndexBuffer );
			_generateList.ResourceBarrierTransition( (GpuBuffer)_indexBuffer, ResourceState.UnorderedAccess, ResourceState.VertexOrIndexBuffer );
			_generateList.AddAction( _markBuilt, _sourceVersion );
		}

		// Moving points only change the upload. The draw references the same buffers and live attributes.
		var lighting = Lighting;
		if ( sameLayout && ReferenceEquals( _drawMaterial, Material ) && _drawLighting == lighting && _commandList.HasCommands )
			return;

		_commandList.Reset();
		_drawLighting = lighting;
		_drawMaterial = Material;
		SetComputeAttributes( _commandList );
		if ( lighting )
		{
			_commandList.SetupLighting( this, Attributes );
		}

		_commandList.DrawIndexed( _vertexBuffer, (GpuBuffer)_indexBuffer, Material, 0, indexCount, Attributes );
	}

	/// <summary>
	/// Takes this frame's points and settings as the vertices' source. When they differ from the last ones, the vertices
	/// aren't current until their dispatch runs again.
	/// </summary>
	private void UpdateVertexSource( in VertexSource source, bool sameLayout )
	{
		var points = _points.AsSpan( 0, _pointCount );

		if ( sameLayout && MemoryMarshal.AsBytes( points ).SequenceEqual( MemoryMarshal.AsBytes( _sourcePoints.AsSpan( 0, _pointCount ) ) ) )
			return;

		if ( _sourcePoints.Length < _pointCount )
			_sourcePoints = new LinePoint[_points.Length];

		points.CopyTo( _sourcePoints );
		_source = source;
		_sourceVersion++;
	}

	void SetComputeAttributes( CommandList list )
	{
		list.Attributes.Set( "PointBuffer", (GpuBuffer)_pointBuffer );
		list.Attributes.Set( "VertexBuffer", (GpuBuffer)_vertexBuffer );
		list.Attributes.Set( "IndexBuffer", (GpuBuffer)_indexBuffer );
		list.Attributes.Set( "PointCount", _pointCount );
		list.Attributes.Set( "FaceMode", (int)_source.Face );
		list.Attributes.Set( "StartCap", (int)_source.StartCap );
		list.Attributes.Set( "EndCap", (int)_source.EndCap );
		list.Attributes.Set( "TessellationLevel", _source.TessellationLevel );
		list.Attributes.Set( "RoundedCapSegments", _source.RoundedCapSegments );
	}

	internal override bool PreparesRunDraw => !IsGameDrawn && _generateList.HasCommands;

	internal override void PrepareRunDraw()
	{
		_generateList.ExecuteOnRenderThread();
		_prepared = true;
	}

	public override void RenderSceneObject()
	{
		base.RenderSceneObject();
		if ( _generateList.HasCommands && !_prepared ) _generateList.ExecuteOnRenderThread();
		_prepared = false;
		_commandList.ExecuteOnRenderThread();
	}
}
