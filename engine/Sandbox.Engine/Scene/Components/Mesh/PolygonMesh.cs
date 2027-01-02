using HalfEdgeMesh;
using System.Runtime.InteropServices;

namespace Sandbox;

/// <summary>
/// An editable mesh made up of polygons, triangulated into a model
/// </summary>
[Expose]
public sealed partial class PolygonMesh : IJsonConvert
{
	internal HalfEdgeMesh.Mesh Topology { get; private init; } = new();

	// Hammer triangulates transformed positions. Keep the import placement so moving the mesh preserves its diagonals.
	internal Transform? TriangulationTransform { get; set; }
	internal float CollisionTolerance { get; set; }

	private readonly List<FaceHandle> _badFaces = new();
	private readonly List<int> _meshIndices = new();
	private readonly List<Vector3> _meshVertices = new();
	// Built in topology order. Both face indices and triangle offsets are sorted, even with hidden faces.
	private readonly List<FaceMesh> _meshFaces = new();
	private readonly Dictionary<int, Material> _materialsById = new();
	private readonly Dictionary<string, int> _materialIdsByName = new();
	private int _materialId = 0;
	private float _smoothingThreshold;
	private bool FlatShading => _smoothingThreshold > 1.0f - 0.00001f;

	// Editor only face visibility, not serialized. Hidden faces are skipped
	// when rebuilding the model so they don't render, trace or collide.
	private readonly HashSet<int> _hiddenFaces = new();

	private static readonly float CollinearTolerance = MathF.Cos( 1f.DegreeToRadian() );

	[Expose]
	public enum EdgeSmoothMode
	{
		Default,
		Hard,
		Soft
	}

	private struct FaceMesh : IComparable<FaceMesh>
	{
		public readonly int CompareTo( FaceMesh other ) => FaceIndex.CompareTo( other.FaceIndex );

		public int FaceIndex;
		public int VertexStart;
		public int RenderStart;
		public int RenderIndexStart;
		public int SubmeshIndex;
		public int IndexStart;
		public int VertexCount;
		public int IndexCount;
	}

	private class Submesh
	{
		public Mesh Mesh { get; set; }
		public BBox Bounds;
		public List<MeshVertex> Vertices = Diagnostics.ObjectPool<List<MeshVertex>>.Get();
		public List<int> Indices = Diagnostics.ObjectPool<List<int>>.Get();
		public List<float> UvDensity = Diagnostics.ObjectPool<List<float>>.Get();

		public void ReleaseBuffers()
		{
			Release( ref Vertices );
			Release( ref Indices );
			Release( ref UvDensity );

			static void Release<T>( ref List<T> list )
			{
				if ( list is null ) return;
				// Don't pin terrain-sized backing arrays in the shared pool.
				const int MaxPooledBytes = 1024 * 1024;
				if ( list.Capacity <= MaxPooledBytes / System.Runtime.CompilerServices.Unsafe.SizeOf<T>() )
				{
					list.Clear();
					Diagnostics.ObjectPool<List<T>>.Return( list );
				}
				list = null;
			}
		}

		public Material Material { get; set; }
		public int Index { get; set; }
		public int VertexCount { get; set; }
		public int IndexCount { get; set; }
	}

	private struct FaceData
	{
		public Vector3 TextureUAxis { get; set; }
		public Vector3 TextureVAxis { get; set; }
		public Vector2 TextureScale { get; set; }
		public Vector2 TextureOffset { get; set; }
		public int MaterialId { get; set; }
	}

	private Material DefaultMaterial = Material.Load( "materials/dev/reflectivity_30.vmat" );
	private Vector2 DefaultTextureSize => CalculateTextureSize( DefaultMaterial );

	private VertexData<Vector3> Positions { get; init; }
	private HalfEdgeData<Color32> Blends { get; init; }
	private HalfEdgeData<Vector3> CornerNormals;
	private HalfEdgeData<Vector3> EnsureCornerNormals() => CornerNormals ??= Topology.CreateHalfEdgeData<Vector3>( nameof( CornerNormals ) );
	internal void SetCornerNormal( HalfEdgeHandle corner, Vector3 normal )
	{
		EnsureCornerNormals()[corner] = normal;
		_isDirty = true;
	}

	private HalfEdgeData<Color32> SecondaryBlends;
	private HalfEdgeData<Color32> EnsureSecondaryBlends() => SecondaryBlends ??= Topology.CreateHalfEdgeData<Color32>( nameof( SecondaryBlends ) );
	private HalfEdgeData<Color32> Colors { get; init; }
	private HalfEdgeData<Vector2> TextureCoord { get; init; }
	private FaceData<Vector3> TextureUAxis { get; init; }
	private FaceData<Vector3> TextureVAxis { get; init; }
	private FaceData<Vector2> TextureScale { get; init; }
	private FaceData<Vector2> TextureOffset { get; init; }
	private FaceData<int> MaterialIndex { get; init; }
	private HalfEdgeData<bool> EdgeSmoothing { get; init; }
	private HalfEdgeData<int> EdgeFlags { get; init; }

	public VertexHandle VertexHandleFromIndex( int index ) => new( index, Topology );
	public HalfEdgeHandle HalfEdgeHandleFromIndex( int index ) => new( index, Topology );
	public FaceHandle FaceHandleFromIndex( int index ) => new( index, Topology );

	public void MergeMesh( PolygonMesh sourceMesh, Transform transform,
		out Dictionary<VertexHandle, VertexHandle> newVertices,
		out Dictionary<HalfEdgeHandle, HalfEdgeHandle> newHalfEdges,
		out Dictionary<FaceHandle, FaceHandle> newFaces )
		=> MergeMesh( sourceMesh, transform, true, out newVertices, out newHalfEdges, out newFaces );

	internal void MergeMesh( PolygonMesh sourceMesh, Transform transform, bool preserveNormals,
		out Dictionary<VertexHandle, VertexHandle> newVertices,
		out Dictionary<HalfEdgeHandle, HalfEdgeHandle> newHalfEdges,
		out Dictionary<FaceHandle, FaceHandle> newFaces )
	{
		Topology.AppendComponentsFromMesh( sourceMesh.Topology,
			out newVertices, out newHalfEdges, out newFaces );

		foreach ( var pair in newVertices )
		{
			Positions[pair.Value] = transform.PointToWorld( sourceMesh.Positions[pair.Key] );
		}

		var normalScale = GetNormalDivisor( transform );
		foreach ( var pair in newHalfEdges )
		{
			TextureCoord[pair.Value] = sourceMesh.TextureCoord[pair.Key];
			EdgeFlags[pair.Value] = sourceMesh.EdgeFlags[pair.Key];
			Colors[pair.Value] = sourceMesh.Colors[pair.Key];
			Blends[pair.Value] = sourceMesh.Blends[pair.Key];
			if ( preserveNormals && sourceMesh.CornerNormals?[pair.Key] is { LengthSquared: > 0 } normal )
				EnsureCornerNormals()[pair.Value] = transform.Rotation * (normal / normalScale).Normal;
			if ( sourceMesh.SecondaryBlends is not null ) EnsureSecondaryBlends()[pair.Value] = sourceMesh.SecondaryBlends[pair.Key];
		}

		foreach ( var pair in newFaces )
		{
			if ( sourceMesh.GetSubdivisionLevel( pair.Key ) > 0 )
				CopySubdivision( sourceMesh, pair.Key, pair.Value, transform );

			TextureUAxis[pair.Value] = sourceMesh.TextureUAxis[pair.Key];
			TextureVAxis[pair.Value] = sourceMesh.TextureVAxis[pair.Key];
			TextureScale[pair.Value] = sourceMesh.TextureScale[pair.Key];
			TextureOffset[pair.Value] = sourceMesh.TextureOffset[pair.Key];

			SetFaceMaterial( pair.Value, sourceMesh.GetFaceMaterial( pair.Key ) );
			SetFaceHidden( pair.Value, sourceMesh.IsFaceHidden( pair.Key ) );
		}

		IsDirty = true;
	}

	internal int GetFaceMaterialIndex( FaceHandle hFace )
	{
		return MaterialIndex[hFace];
	}

	private void SetFaceMaterialIndex( FaceHandle hFace, int materialIndex )
	{
		MaterialIndex[hFace] = materialIndex;
	}

	internal IEnumerable<Material> Materials => Enumerable.Range( 0, _materialsById.Count )
				.Select( x => _materialsById[x] );

	// Face handles index the topology directly. Only smoothing and baking need these normals.
	Vector3[] _faceNormalCache;

	readonly ref struct FaceNormalCache
	{
		readonly PolygonMesh _mesh;
		readonly PooledSpan<Vector3> _normals;

		public FaceNormalCache( PolygonMesh mesh )
		{
			_mesh = mesh;
			_normals = new( mesh.Topology.FaceCount );
			foreach ( var face in mesh.Topology.FaceHandles )
				mesh.PlaneEquation( face, out _normals.Span[face.Index], out _ );
			mesh._faceNormalCache = _normals.Array;
		}

		public void Dispose()
		{
			if ( _mesh is null ) return;
			_mesh._faceNormalCache = null;
			_normals.Dispose();
		}
	}

	internal void SetIndexedCornerNormals( ReadOnlySpan<System.Numerics.Vector3> normals, ReadOnlySpan<int> indices )
	{
		using var cache = new FaceNormalCache( this );
		foreach ( var corner in HalfEdgeHandles )
		{
			if ( !corner.Face.IsValid ) continue;
			var normal = ((Vector3)normals[indices[corner.Index]]).Normal;
			if ( normal.LengthSquared > 0 && !normal.AlmostEqual( ComputeFaceVertexNormal( corner ), 0.00001f ) )
				SetCornerNormal( corner, normal );
		}
	}

	internal IEnumerable<Vector3> GetFaceVertexNormals()
	{
		using var cache = new FaceNormalCache( this );

		var normals = new List<Vector3>();

		foreach ( var hFace in Topology.FaceHandles )
		{
			GetFaceVerticesConnectedToFace( hFace, out var hEdges );
			foreach ( var hEdge in hEdges )
				normals.Add( ComputeFaceVertexNormal( hEdge ) );
		}

		return normals;
	}

	internal IEnumerable<Vector2> GetFaceVertexTexCoords()
	{
		foreach ( var hFace in Topology.FaceHandles )
		{
			GetFaceVerticesConnectedToFace( hFace, out var hEdges );
			foreach ( var hEdge in hEdges )
				yield return TextureCoord[hEdge];
		}
	}

	/// <summary>
	/// Has there been changes to the mesh that need rebuilding?
	/// </summary>
	public bool IsDirty
	{
		get => _isDirty;
		internal set
		{
			_isDirty = value;
			if ( value )
				TopologyVersion++;
		}
	}

	bool _isDirty;
	internal int TopologyVersion { get; private set; }

	/// <summary>
	/// Whether the current render buffers have pending paint or sculpt edits.
	/// </summary>
	internal bool IsVertexDataDirty => _dirtyVertexFaces.Count > 0;

	private Transform _transform = Transform.Zero;

	/// <summary>
	/// Where is the mesh in worldspace.
	/// </summary>
	public Transform Transform
	{
		get => _transform;
		set
		{
			if ( _transform == value )
				return;

			_transform = value;

			ComputeFaceTextureParametersFromCoordinates();

			_isDirty = true;
		}
	}

	/// <summary>
	/// Set transform without computing texture parameters from coordinates.
	/// </summary>
	public void SetTransform( Transform transform )
	{
		_transform = transform;
	}

	public PolygonMesh()
	{
		Positions = Topology.CreateVertexData<Vector3>( nameof( Positions ) );
		Blends = Topology.CreateHalfEdgeData<Color32>( nameof( Blends ) );
		Colors = Topology.CreateHalfEdgeData<Color32>( nameof( Colors ) );
		TextureCoord = Topology.CreateHalfEdgeData<Vector2>( nameof( TextureCoord ) );
		TextureUAxis = Topology.CreateFaceData<Vector3>( nameof( TextureUAxis ) );
		TextureVAxis = Topology.CreateFaceData<Vector3>( nameof( TextureVAxis ) );
		TextureScale = Topology.CreateFaceData<Vector2>( nameof( TextureScale ) );
		TextureOffset = Topology.CreateFaceData<Vector2>( nameof( TextureOffset ) );
		MaterialIndex = Topology.CreateFaceData<int>( nameof( MaterialIndex ) );
		EdgeSmoothing = Topology.CreateHalfEdgeData<bool>( nameof( EdgeSmoothing ) );
		EdgeFlags = Topology.CreateHalfEdgeData<int>( nameof( EdgeFlags ) );

		Topology.OnCopyFaceVertexData = ( dst, src ) =>
		{
			if ( CornerNormals is not null ) CornerNormals[dst] = CornerNormals[src];
			Colors[dst] = Colors[src];
			Blends[dst] = Blends[src];
			if ( SecondaryBlends is not null ) SecondaryBlends[dst] = SecondaryBlends[src];
			TextureCoord[dst] = TextureCoord[src];
		};

		Topology.OnClearFaceVertexData = ( hEdge ) =>
		{
			if ( CornerNormals is not null ) CornerNormals[hEdge] = default;
			Colors[hEdge] = default;
			Blends[hEdge] = default;
			if ( SecondaryBlends is not null ) SecondaryBlends[hEdge] = default;
			TextureCoord[hEdge] = default;
		};

		IsDirty = true;
	}

	/// <summary>
	/// Called on serialize, goes through and cleans up any unused materials, and remaps material indices
	/// </summary>
	private void CleanupUnusedMaterials()
	{
		var usedIds = new HashSet<int>();
		foreach ( var face in Topology.FaceHandles )
		{
			int id = MaterialIndex[face];
			if ( id >= 0 ) usedIds.Add( id );
		}

		if ( usedIds.Count == _materialsById.Count )
			return;

		var remap = new int[_materialsById.Count];
		var newMaterials = new Dictionary<int, Material>( usedIds.Count );

		int newId = 0;
		foreach ( var oldId in usedIds )
		{
			remap[oldId] = newId;
			newMaterials[newId] = _materialsById[oldId];
			newId++;
		}

		foreach ( var face in Topology.FaceHandles )
		{
			int oldId = MaterialIndex[face];
			if ( oldId >= 0 )
				MaterialIndex[face] = remap[oldId];
		}

		_materialsById.Clear();
		_materialIdsByName.Clear();
		foreach ( var kv in newMaterials )
		{
			_materialsById[kv.Key] = kv.Value;
			_materialIdsByName[kv.Value.Name] = kv.Key;
		}

		_materialId = newId;
		_isDirty = true;
	}

	/// <summary>
	/// All of the vertex handles being used
	/// </summary>
	public IEnumerable<VertexHandle> VertexHandles => Topology.VertexHandles;

	internal ReadOnlySpan<Vector3> VertexPositions => Positions.AsSpan();

	/// <summary>Collect control vertices inside a world-space sphere, replacing the previous results.</summary>
	public void GetVerticesInSphere( Sphere sphere, List<VertexHandle> results )
	{
		results.Clear();
		var center = Transform.PointToLocal( sphere.Center );
		var scale = Transform.Scale;
		var radiusSq = sphere.Radius * sphere.Radius;
		var positions = Positions.AsSpan();
		for ( int i = 0; i < positions.Length; i++ )
		{
			if ( ((positions[i] - center) * scale).LengthSquared > radiusSq ) continue;
			if ( Topology.IsVertexAllocated( i ) ) results.Add( new VertexHandle( i, Topology ) );
		}
	}

	/// <summary>
	/// All of the face handles being used
	/// </summary>
	public IEnumerable<FaceHandle> FaceHandles => Topology.FaceHandles;

	/// <summary>
	/// All of the half edge handles being used
	/// </summary>
	public IEnumerable<HalfEdgeHandle> HalfEdgeHandles => Topology.HalfEdgeHandles;

	/// <summary>
	/// Faces that failed to triangulate during the last rebuild
	/// </summary>
	public IReadOnlyList<FaceHandle> BadFaces => _badFaces;

	/// <summary>
	/// Add a vertex to the topology
	/// </summary>
	public VertexHandle AddVertex( Vector3 position )
	{
		var hVertex = Topology.AddVertex();
		Positions[hVertex] = position;

		IsDirty = true;

		return hVertex;
	}

	/// <summary>
	/// Add multiple vertices to the topology
	/// </summary>
	public VertexHandle[] AddVertices( params Vector3[] positions )
	{
		if ( positions.Length <= 0 )
			return default;

		var hVertices = Topology.AddVertices( positions.Length ).ToArray();
		for ( int i = 0; i < positions.Length; i++ )
			Positions[hVertices[i]] = positions[i];

		IsDirty = true;

		return hVertices;
	}

	/// <summary>
	/// Connect these vertices to make a face
	/// </summary>
	public FaceHandle AddFace( params VertexHandle[] hVertices )
	{
		var hFace = Topology.AddFace( hVertices );
		if ( !hFace.IsValid )
			return hFace;

		MaterialIndex[hFace] = -1;

		IsDirty = true;

		return hFace;
	}

	/// <summary>
	/// Calculate bounds of all vertices
	/// </summary>
	public BBox CalculateBounds()
	{
		return CalculateBounds( null );
	}

	/// <summary>
	/// Calculate bounds of all transformed vertices
	/// </summary>
	public BBox CalculateBounds( Transform transform ) => CalculateBounds( (Transform?)transform );

	BBox CalculateBounds( Transform? transform )
	{
		BBox bounds = default;
		bool empty = true;
		for ( int i = 0; i < Topology.VertexCount; i++ )
		{
			var vertex = VertexHandleFromIndex( i );
			if ( vertex.IsValid ) Include( Positions[vertex] );
		}

		// The cage alone can miss a sculpted peak during brush culling.
		if ( _detail is not null )
		{
			foreach ( var (index, detail) in _detail )
			{
				if ( detail.Offsets is null ) continue;
				var face = FaceHandleFromIndex( index );
				int level = GetSubdivisionLevel( face );
				if ( level == 0 ) continue;
				if ( !_isDirty && TryGetFaceMesh( face, out _ ) )
				{
					if ( transform is null && _subdivisionBounds is not null && _subdivisionBounds.TryGetValue( index, out var gridBounds ) )
					{
						Include( gridBounds.Mins );
						Include( gridBounds.Maxs );
					}
					else
					{
						foreach ( var point in GetSubdivisionSurface( face ).Positions ) Include( point );
					}
					continue;
				}

				var grid = GridFor( face, level );
				using var samples = new PooledSpan<MeshVertex>( grid.VertexCount );
				EvaluateSubdivision( face, grid, samples.Span );
				foreach ( ref var point in samples.Span ) Include( point.Position );
			}
		}
		return bounds;

		void Include( Vector3 point )
		{
			if ( transform is { } t ) point = t.PointToWorld( point );
			bounds = empty ? new BBox( point, point ) : bounds.AddPoint( point );
			empty = false;
		}
	}

	/// <summary>
	/// Scale all vertices
	/// </summary>
	public void Scale( Vector3 scale )
	{
		foreach ( var hVertex in Topology.VertexHandles )
		{
			Positions[hVertex] = Positions[hVertex] * scale;
		}
		if ( _detail is not null )
		{
			foreach ( var data in _detail.Values )
				if ( data.Offsets is not null )
					foreach ( ref var offset in data.Offsets.AsSpan() ) offset *= scale;
		}
		if ( CornerNormals is not null )
		{
			var normalScale = GetNormalDivisor( Transform.Zero.WithScale( scale ) );
			foreach ( var edge in HalfEdgeHandles )
				CornerNormals[edge] = (CornerNormals[edge] / normalScale).Normal;
		}

		_isDirty = true;
	}

	// An odd number of reflected axes reverses the face winding.
	private static Vector3 GetNormalDivisor( Transform transform )
	{
		var scale = transform.SafeScale;
		return (scale.x < 0) ^ (scale.y < 0) ^ (scale.z < 0) ? -scale : scale;
	}

	/// <summary>
	/// Assign a material to a face
	/// </summary>
	public void SetFaceMaterial( FaceHandle hFace, Material material )
	{
		var id = AddMaterial( material );
		if ( id == MaterialIndex[hFace] )
			return;

		MaterialIndex[hFace] = id;

		_isDirty = true;
	}

	/// <summary>
	/// Assign a material to a list of faces, and update their texture coordinates to match.
	/// </summary>
	public void AssignMaterialToFaces( IEnumerable<FaceHandle> faces, Material material )
	{
		var id = AddMaterial( material );
		List<FaceHandle> changedFaces = null;

		foreach ( var hFace in faces )
		{
			if ( !hFace.IsValid || MaterialIndex[hFace] == id )
				continue;

			MaterialIndex[hFace] = id;
			changedFaces ??= [];
			changedFaces.Add( hFace );
		}

		if ( changedFaces is null )
			return;

		ComputeFaceTextureCoordinatesFromParameters( changedFaces );

		_isDirty = true;
	}

	/// <summary>
	/// Assign a material to a face
	/// </summary>
	public void SetFaceMaterial( FaceHandle hFace, string material )
	{
		SetFaceMaterial( hFace, Material.Load( material ) );
	}

	/// <summary>
	/// Get a material a face is using
	/// </summary>
	public Material GetFaceMaterial( FaceHandle hFace )
	{
		return GetMaterial( MaterialIndex[hFace] );
	}

	/// <summary>
	/// Are any faces hidden?
	/// </summary>
	public bool HasHiddenFaces => _hiddenFaces.Count > 0;

	/// <summary>
	/// Is this face hidden?
	/// </summary>
	public bool IsFaceHidden( FaceHandle hFace ) => _hiddenFaces.Contains( hFace.Index );

	/// <summary>
	/// Hide or show a face. Hidden faces are editor only and not saved, they are
	/// excluded from the rebuilt model so they don't render or trace.
	/// </summary>
	public void SetFaceHidden( FaceHandle hFace, bool hidden )
	{
		if ( hidden ? _hiddenFaces.Add( hFace.Index ) : _hiddenFaces.Remove( hFace.Index ) )
			IsDirty = true;
	}

	/// <summary>
	/// Is every face using this edge hidden?
	/// </summary>
	public bool IsEdgeHidden( HalfEdgeHandle hEdge )
	{
		if ( _hiddenFaces.Count == 0 )
			return false;

		GetFacesConnectedToEdge( hEdge, out var hFaceA, out var hFaceB );

		var hasFaceA = hFaceA.IsValid;
		var hasFaceB = hFaceB.IsValid;

		if ( hasFaceA && !IsFaceHidden( hFaceA ) )
			return false;

		if ( hasFaceB && !IsFaceHidden( hFaceB ) )
			return false;

		// An edge with no face at all was never drawn by a face being hidden
		return hasFaceA || hasFaceB;
	}

	/// <summary>
	/// Is every face using this vertex hidden?
	/// </summary>
	public bool IsVertexHidden( VertexHandle hVertex )
	{
		if ( _hiddenFaces.Count == 0 )
			return false;

		var hFirstEdge = hVertex.Edge;
		if ( !hFirstEdge.IsValid )
			return false;

		var hEdge = hFirstEdge;
		var hasFace = false;

		do
		{
			var hFace = hEdge.Face;
			if ( hFace.IsValid )
			{
				if ( !IsFaceHidden( hFace ) )
					return false;

				hasFace = true;
			}

			hEdge = hEdge.OppositeEdge.NextEdge;
		}
		while ( hEdge != hFirstEdge );

		// A loose vertex was never drawn by a face being hidden
		return hasFace;
	}

	/// <summary>
	/// Get the smoothing of this edge
	/// </summary>
	public EdgeSmoothMode GetEdgeSmoothing( HalfEdgeHandle hEdge )
	{
		return (EdgeSmoothMode)EdgeFlags[hEdge];
	}

	/// <summary>
	/// Set the smoothing of this edge
	/// </summary>
	public void SetEdgeSmoothing( HalfEdgeHandle hEdge, EdgeSmoothMode mode )
	{
		if ( CornerNormals is not null && EdgeFlags[hEdge] != (int)mode )
		{
			if ( hEdge.Face.IsValid ) ClearCornerNormals( hEdge );
			if ( hEdge.OppositeEdge.Face.IsValid ) ClearCornerNormals( hEdge.OppositeEdge );
		}
		EdgeFlags[hEdge] = (int)mode;
		_isDirty = true;
	}

	public void SetSmoothingAngle( float smoothingAngle )
	{
		var threshold = MathF.Cos( MathF.Min( smoothingAngle, 180.0f ).DegreeToRadian() );
		if ( threshold != _smoothingThreshold )
		{
			_smoothingThreshold = threshold;
			_isDirty = true;
		}
	}

	/// <summary>
	/// Convert a triangle index to a face handle
	/// </summary>
	public FaceHandle TriangleToFace( int triangle )
	{
		if ( (uint)triangle >= (uint)(_meshIndices.Count / 3) )
			return FaceHandle.Invalid;

		// Each visible face emits one contiguous run. Degenerate faces can have an empty run.
		int index = triangle * 3;
		int low = 0, high = _meshFaces.Count;
		while ( low < high )
		{
			int mid = low + (high - low) / 2;
			var range = _meshFaces[mid];
			if ( index >= range.IndexStart + range.IndexCount )
				low = mid + 1;
			else
				high = mid;
		}

		var face = FaceHandleFromIndex( _meshFaces[low].FaceIndex );
		return face.IsValid ? face : FaceHandle.Invalid;
	}

	bool TryGetFaceMesh( FaceHandle face, out FaceMesh range )
	{
		range = default;
		if ( face.Mesh != Topology || face.Index < 0 ) return false;

		// Packed meshes need no search. Hidden or deleted faces leave gaps in the face indices.
		int index = face.Index;
		if ( index >= _meshFaces.Count || _meshFaces[index].FaceIndex != index )
			index = _meshFaces.BinarySearch( new FaceMesh { FaceIndex = index } );

		if ( index < 0 ) return false;
		range = _meshFaces[index];
		return true;
	}

	/// <summary>
	/// Extrude multiple faces along an offset
	/// </summary>
	public void ExtrudeFaces( FaceHandle[] faces, out List<FaceHandle> newFaces, out List<FaceHandle> connectingFaces, Vector3 offset = default )
	{
		BevelFaces( faces, out newFaces, out connectingFaces, out _, true, offset );
	}

	/// <summary>
	/// Detatch multiple faces
	/// </summary>
	public void DetachFaces( FaceHandle[] faces, out List<FaceHandle> newFaces )
	{
		BevelFaces( faces, out newFaces, out _, out _, false );
	}

	private void BevelFaces( FaceHandle[] faces, out List<FaceHandle> newFaces, out List<FaceHandle> connectingFaces, out List<HalfEdgeHandle> connectingEdges, bool createConnectingFaces, Vector3 offset = default )
	{
		connectingEdges = [];

		var numFaces = faces.Length;
		var faceDataIndices = new int[numFaces];

		var numTotalFaceDataSamples = 0;
		for ( var i = 0; i < numFaces; ++i )
		{
			faceDataIndices[i] = numTotalFaceDataSamples;
			numTotalFaceDataSamples += Topology.ComputeNumEdgesInFace( faces[i] );
		}

		var vertexPositions = new Vector3[numTotalFaceDataSamples];
		var vertexColors = new Color32[numTotalFaceDataSamples];
		var vertexBlends = new Color32[numTotalFaceDataSamples];
		var secondaryBlends = SecondaryBlends is null ? null : new Color32[numTotalFaceDataSamples];
		var faceData = new FaceData[numFaces];

		for ( var i = 0; i < numFaces; ++i )
		{
			var hFace = faces[i];
			faceData[i] = new FaceData
			{
				TextureUAxis = TextureUAxis[hFace],
				TextureVAxis = TextureVAxis[hFace],
				TextureScale = TextureScale[hFace],
				TextureOffset = TextureOffset[hFace],
				MaterialId = MaterialIndex[hFace],
			};

			var hStartFaceVertex = Topology.GetFirstEdgeInFaceLoop( hFace );
			var hCurrentFaceVertex = hStartFaceVertex;
			var vertexIndex = 0;
			do
			{
				var hCurrentVertex = Topology.GetEndVertexConnectedToEdge( hCurrentFaceVertex );
				var nDstDataIndex = faceDataIndices[i] + vertexIndex;
				vertexPositions[nDstDataIndex] = GetVertexPosition( hCurrentVertex );
				vertexColors[nDstDataIndex] = Colors[hCurrentFaceVertex];
				vertexBlends[nDstDataIndex] = Blends[hCurrentFaceVertex];
				if ( secondaryBlends is not null ) secondaryBlends[nDstDataIndex] = SecondaryBlends[hCurrentFaceVertex];
				hCurrentFaceVertex = Topology.GetNextEdgeInFaceLoop( hCurrentFaceVertex );

				++vertexIndex;
			}
			while ( hCurrentFaceVertex != hStartFaceVertex );
		}

		if ( !Topology.BevelFaces( faces, faces.Length, createConnectingFaces,
			out newFaces,
			out connectingFaces,
			out var connectingTargetFaces,
			out var connectingOriginFaces ) )
		{
			return;
		}

		for ( var i = 0; i < numFaces; ++i )
		{
			var hNewFace = newFaces[i];
			if ( !hNewFace.IsValid )
				continue;

			if ( _subdivisionLevels is not null )
			{
				// BevelFaces copies corners in order, so the cap can take ownership of the original samples.
				_subdivisionLevels[hNewFace] = _subdivisionLevels[faces[i]];
				if ( _detail is not null && _detail.Remove( faces[i].Index, out var detail ) )
					_detail[hNewFace.Index] = detail;
			}
			var newFaceData = faceData[i];
			TextureUAxis[hNewFace] = newFaceData.TextureUAxis;
			TextureVAxis[hNewFace] = newFaceData.TextureVAxis;
			TextureScale[hNewFace] = newFaceData.TextureScale;
			TextureOffset[hNewFace] = newFaceData.TextureOffset;
			MaterialIndex[hNewFace] = newFaceData.MaterialId;

			var vertexIndex = 0;
			var hStartFaceVertex = Topology.GetFirstEdgeInFaceLoop( hNewFace );
			var hCurrentFaceVertex = hStartFaceVertex;

			do
			{
				var hCurrentVertex = Topology.GetEndVertexConnectedToEdge( hCurrentFaceVertex );
				var nSrcDataIndex = faceDataIndices[i] + vertexIndex;
				SetVertexPosition( hCurrentVertex, vertexPositions[nSrcDataIndex] + offset );
				Colors[hCurrentFaceVertex] = vertexColors[nSrcDataIndex];
				Blends[hCurrentFaceVertex] = vertexBlends[nSrcDataIndex];
				if ( secondaryBlends is not null ) SecondaryBlends[hCurrentFaceVertex] = secondaryBlends[nSrcDataIndex];
				hCurrentFaceVertex = Topology.GetNextEdgeInFaceLoop( hCurrentFaceVertex );

				++vertexIndex;
			}
			while ( hCurrentFaceVertex != hStartFaceVertex );
		}

		ComputeFaceTextureCoordinatesFromParameters( newFaces );

		var numConnectingFaces = connectingFaces.Count;
		Assert.True( connectingOriginFaces.Count == numConnectingFaces );

		for ( var i = 0; i < numConnectingFaces; ++i )
		{
			var hConnectingFace = connectingFaces[i];
			var hOriginFace = connectingOriginFaces[i];

			if ( !hOriginFace.IsValid )
				hOriginFace = connectingTargetFaces[i];

			SetFaceMaterialIndex( hConnectingFace, GetFaceMaterialIndex( hOriginFace ) );
			TextureAlignToGrid( Transform, hConnectingFace );
		}

		connectingEdges.EnsureCapacity( numConnectingFaces );
		for ( int iFace = 0; iFace < numConnectingFaces; ++iFace )
		{
			var hConnectingFace = connectingFaces[iFace];
			var hTargetFace = connectingTargetFaces[iFace];
			var hTargetEdge = FindEdgeConnectingFaces( hConnectingFace, hTargetFace );
			var hConnectingEdge = FindOppositeEdgeInFace( hConnectingFace, hTargetEdge );
			connectingEdges.Add( hConnectingEdge );
		}

		IsDirty = true;
	}

	void OffsetFacesAlongNormal( List<FaceHandle> faces, float flOffset )
	{
		var faceCount = faces.Count;

		Topology.FindVerticesConnectedToFaces( faces, faceCount, out var connectedVertices );

		var vertexToIndex = new Dictionary<VertexHandle, int>( connectedVertices.Length );
		for ( var i = 0; i < connectedVertices.Length; i++ )
			vertexToIndex[connectedVertices[i]] = i;

		var facePlanes = new Plane[faceCount];
		for ( var i = 0; i < faceCount; ++i )
		{
			GetFacePlane( faces[i], Transform.Zero, out var plane );
			plane.Distance += flOffset;
			facePlanes[i] = plane;
		}

		var offsetPositions = new Vector3[connectedVertices.Length];
		for ( var i = 0; i < connectedVertices.Length; i++ )
			offsetPositions[i] = GetVertexPosition( connectedVertices[i] );

		for ( var i = 0; i < faceCount; ++i )
		{
			var hFace = faces[i];
			var hStart = GetFirstVertexInFace( hFace );
			var hCurrent = hStart;

			do
			{
				var hVertex = GetVertexConnectedToFaceVertex( hCurrent );
				offsetPositions[vertexToIndex[hVertex]] += facePlanes[i].Normal * flOffset;
				hCurrent = GetNextVertexInFace( hCurrent );
			}
			while ( hCurrent != hStart );
		}

		for ( var i = 0; i < faceCount; ++i )
		{
			var hFace = faces[i];
			var hStart = GetFirstVertexInFace( hFace );
			var hCurrent = hStart;

			do
			{
				var hVertex = GetVertexConnectedToFaceVertex( hCurrent );
				var index = vertexToIndex[hVertex];
				var original = GetVertexPosition( hVertex );
				var offset = offsetPositions[index];
				var intersection = facePlanes[i].IntersectLine( original, offset );
				if ( intersection.HasValue )
				{
					offsetPositions[index] = intersection.Value;
				}

				hCurrent = GetNextVertexInFace( hCurrent );
			}
			while ( hCurrent != hStart );
		}

		for ( int i = 0; i < connectedVertices.Length; ++i )
		{
			SetVertexPosition( connectedVertices[i], offsetPositions[i] );
		}
	}

	private void CopyEdgeFlagsToFace( HalfEdgeHandle sourceEdge, FaceHandle face )
	{
		var flags = EdgeFlags[Topology.GetFullEdgeForHalfEdge( sourceEdge )];
		Topology.GetFullEdgesConnectedToFace( face, out var edges );

		foreach ( var edge in edges )
			EdgeFlags[edge] = flags;
	}

	private bool ExtendEdges( IReadOnlyList<HalfEdgeHandle> edges, out List<HalfEdgeHandle> newEdges, out List<HalfEdgeHandle> originalEdges )
	{
		if ( !Topology.ExtendEdges( edges, edges.Count, out newEdges, out originalEdges, out _, out _ ) )
			return false;

		for ( int i = 0; i < newEdges.Count; ++i )
		{
			var face = FindFaceConnectingEdges( originalEdges[i], newEdges[i] );
			var sourceFace = Topology.GetOppositeFaceConnectedToFullEdge( originalEdges[i], face );

			if ( sourceFace.IsValid )
				SetFaceMaterialIndex( face, GetFaceMaterialIndex( sourceFace ) );

			CopyEdgeFlagsToFace( originalEdges[i], face );
		}

		return true;
	}

	public bool ExtendEdges( IReadOnlyList<HalfEdgeHandle> edges, float amount, out List<HalfEdgeHandle> newEdges, out List<FaceHandle> newFaces )
	{
		newFaces = new();

		if ( !ExtendEdges( edges, out newEdges, out var originalEdges ) )
			return false;

		if ( originalEdges.Count == newEdges.Count )
		{
			int nNumEdges = newEdges.Count;
			newFaces = new List<FaceHandle>( nNumEdges );

			for ( int iEdge = 0; iEdge < nNumEdges; ++iEdge )
			{
				var hNewEdge = newEdges[iEdge];
				var hOriginalEdge = originalEdges[iEdge];

				Topology.GetFacesConnectedToFullEdge( hNewEdge, out var hFaceA, out var hFaceB );
				var hNewFace = (hFaceA == FaceHandle.Invalid) ? hFaceB : hFaceA;

				GetVerticesConnectedToEdge( hOriginalEdge, out var hVertexA, out var hVertexB );

				var vVertexPositionA = Vector3.Zero;
				var vVertexPositionB = Vector3.Zero;
				var hOriginalFace = FaceHandle.Invalid;

				hFaceA = Topology.FindFaceWithEdgeConnectingVertices( hVertexA, hVertexB );
				hFaceB = Topology.FindFaceWithEdgeConnectingVertices( hVertexB, hVertexA );
				if ( hFaceA == hNewFace )
				{
					vVertexPositionA = GetVertexPosition( hVertexA );
					vVertexPositionB = GetVertexPosition( hVertexB );
					hOriginalFace = hFaceB;
				}
				else if ( hFaceB == hNewFace )
				{
					vVertexPositionA = GetVertexPosition( hVertexB );
					vVertexPositionB = GetVertexPosition( hVertexA );
					hOriginalFace = hFaceA;
				}

				Assert.True( hOriginalFace != FaceHandle.Invalid );
				if ( hOriginalFace != FaceHandle.Invalid )
				{
					// Compute the position of the new edge base on the orginal face
					GetFacePlane( hOriginalFace, Transform.Zero, out var facePlane );

					var vEdgeDirection = vVertexPositionB - vVertexPositionA;
					vEdgeDirection = vEdgeDirection.Normal;

					var vExtendDirection = facePlane.Normal.Cross( vEdgeDirection );

					GetVerticesConnectedToEdge( hNewEdge, out var hNewVertexA, out var hNewVertexB );

					if ( Topology.FindFaceWithEdgeConnectingVertices( hNewVertexB, hNewVertexA ) != hNewFace )
					{
						(hNewVertexB, hNewVertexA) = (hNewVertexA, hNewVertexB);
						Assert.True( Topology.FindFaceWithEdgeConnectingVertices( hNewVertexB, hNewVertexA ) == hNewFace );
					}

					var vNewPositionA = GetVertexPosition( hNewVertexA );
					var vNewPositionB = GetVertexPosition( hNewVertexB );

					var vEdgeA = vNewPositionA - vVertexPositionA;
					var vEdgeB = vNewPositionB - vVertexPositionB;

					vNewPositionA += (vExtendDirection * vEdgeA.Dot( vExtendDirection )) + (vExtendDirection * amount);
					vNewPositionB += (vExtendDirection * vEdgeB.Dot( vExtendDirection )) + (vExtendDirection * amount);

					SetVertexPosition( hNewVertexA, vNewPositionA );
					SetVertexPosition( hNewVertexB, vNewPositionB );

					TextureUAxis[hNewFace] = TextureUAxis[hOriginalFace];
					TextureVAxis[hNewFace] = TextureVAxis[hOriginalFace];
					TextureScale[hNewFace] = TextureScale[hOriginalFace];
					TextureOffset[hNewFace] = TextureOffset[hOriginalFace];
					MaterialIndex[hNewFace] = MaterialIndex[hOriginalFace];

					newFaces.Add( hNewFace );
				}
			}

			ComputeFaceTextureCoordinatesFromParameters( newFaces );
		}

		IsDirty = true;

		return true;
	}

	private bool DissolveEdge( HalfEdgeHandle hFullEdge, out FaceHandle hOutFace )
	{
		using var edit = BeginSubdivisionEdit();
		var a = hFullEdge.Face;
		var b = hFullEdge.OppositeEdge.Face;
		_subdivisionEdit?.Capture( a );
		_subdivisionEdit?.Capture( b );
		if ( !Topology.DissolveEdge( hFullEdge, out hOutFace ) ) return false;
		_subdivisionEdit?.Merge( a, b, hOutFace );
		return true;
	}

	private void GetEdgeVertexPositions( HalfEdgeHandle hEdge, out Vector3 pOutVertexA, out Vector3 pOutVertexB )
	{
		if ( !hEdge.IsValid )
		{
			pOutVertexA = default;
			pOutVertexB = default;

			return;
		}

		Topology.GetVerticesConnectedToFullEdge( hEdge, out var hVertexA, out var hVertexB );
		pOutVertexA = GetVertexPosition( hVertexA );
		pOutVertexB = GetVertexPosition( hVertexB );
	}

	public bool AreEdgesCoLinear( HalfEdgeHandle hEdgeA, HalfEdgeHandle hEdgeB, float flAngleToleranceInDegrees )
	{
		float flTolerance = MathF.Cos( MathF.Min( flAngleToleranceInDegrees, 180.0f ).DegreeToRadian() );

		if ( (hEdgeA == HalfEdgeHandle.Invalid) || (hEdgeB == HalfEdgeHandle.Invalid) )
			return false;

		GetEdgeVertexPositions( hEdgeA, out var vPositionA1, out var vPositionA2 );
		GetEdgeVertexPositions( hEdgeB, out var vPositionB1, out var vPositionB2 );

		var vEdgeA = vPositionA2 - vPositionA1;
		vEdgeA = vEdgeA.Normal;

		var vEdgeB = vPositionB2 - vPositionB1;
		vEdgeB = vEdgeB.Normal;

		float flCosAngle = MathF.Abs( vEdgeA.Dot( vEdgeB ) );
		return flCosAngle > flTolerance;
	}

	public void CombineFaces( IReadOnlyList<FaceHandle> faces )
	{
		FindEdgesConnectedToFaces( faces, faces.Count, out var connectedEdges, out var edgeFaceCounts );

		connectedEdges = connectedEdges
			.Where( ( edge, i ) => edgeFaceCounts[i] >= 2 )
			.ToArray();

		DissolveEdges( connectedEdges, true, DissolveRemoveVertexCondition.Colinear );

		IsDirty = true;
	}

	public void DissolveEdge( HalfEdgeHandle edge )
	{
		if ( DissolveEdge( edge, out _ ) )
			IsDirty = true;
	}

	public void DissolveEdges( IReadOnlyList<HalfEdgeHandle> edges, bool bFaceMustBePlanar, DissolveRemoveVertexCondition removeCondition )
	{
		using var edit = BeginSubdivisionEdit();
		const float flColinearTolerance = 5.0f; // Edges may be at an angle of up to this many degrees and still be considered co-linear
		const float flPlanarTolerance = 0.01f;

		var nNumEdges = edges.Count;

		var verticesToRemove = new List<VertexHandle>( nNumEdges );
		var combinedFaces = new List<FaceHandle>( nNumEdges );

		for ( var iEdge = 0; iEdge < nNumEdges; ++iEdge )
		{
			var hEdge = edges[iEdge];

			// Get the two faces connected to the edge, if the faces are not in the same plane then any two 
			// edge vertices will left behind will be removed to prevent the creation of a non-planar polygon.
			Topology.GetFacesConnectedToFullEdge( hEdge, out var hFaceA, out var hFaceB );
			if ( (hFaceA == FaceHandle.Invalid) || (hFaceB == FaceHandle.Invalid) )
				continue;

			ComputeFaceNormal( hFaceA, out var planeA );
			ComputeFaceNormal( hFaceB, out var planeB );

			float flFaceAngle = planeA.Normal.Dot( planeB.Normal );
			if ( bFaceMustBePlanar && (flFaceAngle < (1.0f - flPlanarTolerance)) )
				continue;

			// Get the vertices connected to the edge
			Topology.GetVerticesConnectedToFullEdge( hEdge, out var hVertexA, out var hVertexB );

			// Dissolve the edge
			DissolveEdge( hEdge, out var hFace );

			// Determine if the vertices at the ends of the edge should be removed. A vertex should be 
			// removed if after the edge is dissolved it has only 2 edges connected to it and it passes
			// the specified removal criteria. Note the vertices are not removed here, but are placed
			// in a list of vertices to be removed, this is because removing the vertices might result
			// in removing one of the edges in the list of edges to be dissolved.

			if ( ShouldDissolveRemoveVertex( hVertexA, removeCondition, flColinearTolerance ) )
			{
				verticesToRemove.Add( hVertexA );
			}

			if ( ShouldDissolveRemoveVertex( hVertexB, removeCondition, flColinearTolerance ) )
			{
				verticesToRemove.Add( hVertexB );
			}

			combinedFaces.Add( hFace );
		}

		// Now that all of the edges have been dissolved remove all of the vertices that were
		// determined should be removed while dissolving the edges.
		int nNumVerticesToRemove = verticesToRemove.Count;
		for ( int iVertex = 0; iVertex < nNumVerticesToRemove; ++iVertex )
		{
			_subdivisionEdit?.Capture( verticesToRemove[iVertex] );
			Topology.RemoveVertex( verticesToRemove[iVertex], true );
		}

		// Make sure there are no remaining co-linear edges in the face, this may happen if removing
		// the edge cause there to be a loose edge in the face that is subsequently removed.
		if ( removeCondition != DissolveRemoveVertexCondition.None )
		{
			int nNumFaces = combinedFaces.Count;
			for ( int iFace = 0; iFace < nNumFaces; ++iFace )
			{
				RemoveVerticesFromColinearEdgesInFace( combinedFaces[iFace], flColinearTolerance );
			}
		}

		IsDirty = true;
	}

	public bool ComputeClosestPointOnEdge( VertexHandle hVertexA, VertexHandle hVertexB, Vector3 vTargetPoint, out float pOutBaseEdgeParam )
	{
		pOutBaseEdgeParam = 0.0f;
		var hEdge = FindEdgeConnectingVertices( hVertexA, hVertexB );
		if ( hEdge == HalfEdgeHandle.Invalid )
			return false;

		var vEdgePositions = new Vector3[2];
		vEdgePositions[0] = GetVertexPosition( hVertexA );
		vEdgePositions[1] = GetVertexPosition( hVertexB );
		int nNumPositions = vEdgePositions.Length;

		float flEdgeLength = 0.0f;
		for ( int iPos = 1; iPos < nNumPositions; ++iPos )
		{
			flEdgeLength += vEdgePositions[iPos - 1].Distance( vEdgePositions[iPos] );
		}

		Vector3 vClosestPointOnEdge = Vector3.Zero;
		float flClosestPointParam = 0.0f;
		float flMinDistanceSqr = float.MaxValue;
		float flClosestSegmentParam = 0.0f;
		float flBaseEdgeParam = 0.0f;
		int nClosestSegment = -1;

		float flSegmentStart = 0.0f;
		for ( int iPos = 1; iPos < nNumPositions; ++iPos )
		{
			var vEdgePosA = vEdgePositions[iPos - 1];
			var vEdgePosB = vEdgePositions[iPos];

			var vSegment = vEdgePosB - vEdgePosA;
			float flSegmentLength = vSegment.Length;
			float flSegmentEnd = flSegmentStart + flSegmentLength;

			CalcClosestPointOnLineSegment( vTargetPoint, vEdgePosA, vEdgePosB, out var vClosestPointOnSegment, out var flSegmentParam );

			float flDistSqr = vClosestPointOnSegment.DistanceSquared( vTargetPoint );
			if ( flDistSqr < flMinDistanceSqr )
			{
				flMinDistanceSqr = flDistSqr;
				vClosestPointOnEdge = vClosestPointOnSegment;
				flClosestSegmentParam = flSegmentParam;
				nClosestSegment = iPos - 1;
				float flPointDistance = flSegmentStart + flSegmentParam * flSegmentLength;
				flClosestPointParam = flPointDistance / flEdgeLength;

				flBaseEdgeParam = MathX.Lerp( (iPos - 1) / (float)(nNumPositions - 1), iPos / (float)(nNumPositions - 1), flSegmentParam );
			}

			flSegmentStart = flSegmentEnd;
		}

		Assert.True( nClosestSegment >= 0 );
		if ( nClosestSegment < 0 )
			return false;

		pOutBaseEdgeParam = flBaseEdgeParam;

		return true;
	}

	private void RemoveVerticesFromColinearEdgesInFace( FaceHandle hFace, float flColinearAngleTolerance )
	{
		// Get all of the vertices in the face
		Topology.GetVerticesConnectedToFace( hFace, out var verticesInFace );
		if ( verticesInFace is null || verticesInFace.Length == 0 )
			return;

		// Iterate over all of the vertices connected to the face, find the ones which are only connected
		// to two edges and determine if those two edges are co-linear, if so remove the vertex.
		int nNumVertices = verticesInFace.Length;
		for ( var iVertex = 0; iVertex < nNumVertices; ++iVertex )
		{
			RemoveColinearVertex( verticesInFace[iVertex], flColinearAngleTolerance );
		}
	}

	bool RemoveColinearVertex( VertexHandle hVertex, float flColinearAngleTolerance )
	{
		return RemoveColinearVertexAndUpdateTable( hVertex, null, flColinearAngleTolerance );
	}

	public bool RemoveColinearVertexAndUpdateTable( VertexHandle hVertex, SortedSet<HalfEdgeHandle> edgeTable, float flColinearAngleTolerance = 5.0f )
	{
		Topology.GetFullEdgesConnectedToVertex( hVertex, out var edgesConnectedToVertex );

		if ( edgesConnectedToVertex is not null && edgesConnectedToVertex.Count == 2 )
		{
			if ( AreEdgesCoLinear( edgesConnectedToVertex[0], edgesConnectedToVertex[1], flColinearAngleTolerance ) )
			{
				// Were either of the edges in the table
				bool bEdgeInTable = false;
				if ( edgeTable is not null )
				{
					if ( edgeTable.Contains( edgesConnectedToVertex[0] ) ||
						 edgeTable.Contains( edgesConnectedToVertex[1] ) )
					{
						bEdgeInTable = true;
					}
				}

				// Get the vertices at the ends of each edge opposite the vertex about to be removed.
				GetVerticesConnectedToEdge( edgesConnectedToVertex[0], out var hVertexA, out var hVertexB );
				var hVertex0 = (hVertexA == hVertex) ? hVertexB : hVertexA;

				GetVerticesConnectedToEdge( edgesConnectedToVertex[1], out hVertexA, out hVertexB );
				var hVertex1 = (hVertexA == hVertex) ? hVertexB : hVertexA;

				// Remove the vertex, combining the two edges into a single edge
				_subdivisionEdit?.Capture( hVertex );
				if ( Topology.RemoveVertex( hVertex, true ) )
				{
					IsDirty = true;
					// Remove the two old edges from the table and add the new edge
					if ( bEdgeInTable )
					{
						edgeTable.Remove( edgesConnectedToVertex[0] );
						edgeTable.Remove( edgesConnectedToVertex[1] );
						var hCombinedEdge = FindEdgeConnectingVertices( hVertex0, hVertex1 );
						if ( hCombinedEdge != HalfEdgeHandle.Invalid )
						{
							edgeTable.Add( hCombinedEdge );
						}
					}

					return true;
				}
			}
		}

		return false;
	}

	public bool GetEdgesConnectedToVertex( VertexHandle hVertex, out List<HalfEdgeHandle> edges )
	{
		return Topology.GetFullEdgesConnectedToVertex( hVertex, out edges );
	}

	static float CalcClosestPointToLineT( Vector3 P, Vector3 vLineA, Vector3 vLineB, out Vector3 vDir )
	{
		vDir = vLineB - vLineA;
		var div = vDir.Dot( vDir );
		return div < 0.00001f ? 0.0f : (vDir.Dot( P ) - vDir.Dot( vLineA )) / div;
	}

	static void CalcClosestPointOnLine( Vector3 P, Vector3 vLineA, Vector3 vLineB, out Vector3 vClosest, out float outT )
	{
		outT = CalcClosestPointToLineT( P, vLineA, vLineB, out var vDir );
		vClosest = vLineA + vDir * outT;
	}

	public VertexHandle CreateEdgesConnectingVertexToPoint( VertexHandle hStartVertex, Vector3 vTargetPosition, out List<HalfEdgeHandle> pOutEdgeList, out bool pOutIsLastEdgeConnector, SortedSet<HalfEdgeHandle> pEdgeTable )
	{
		const float flTolerance = 0.001f;

		pOutEdgeList = [];
		pOutIsLastEdgeConnector = false;

		var hCurrentVertex = hStartVertex;
		var hTargetVertex = VertexHandle.Invalid;
		var remainingEdges = Topology.HalfEdgeCount;

		while ( hTargetVertex == VertexHandle.Invalid && remainingEdges-- > 0 )
		{
			var hNextVertex = VertexHandle.Invalid;

			if ( FindCutEdgeIntersection( hCurrentVertex, vTargetPosition, out var hIntersectionEdge, out var hIntersectionFace, out var vIntersectionPoint ) )
			{
				GetVerticesConnectedToEdge( hIntersectionEdge, out var hVertexA, out var hVertexB );

				var vPositionA = GetVertexPosition( hVertexA );
				var vPositionB = GetVertexPosition( hVertexB );

				CalcClosestPointOnLineSegment( vIntersectionPoint, vPositionA, vPositionB, out _, out var flParam );

				if ( flParam < flTolerance )
				{
					hNextVertex = hVertexA;
				}
				else if ( flParam > (1.0f - flTolerance) )
				{
					hNextVertex = hVertexB;
				}
				else
				{
					AddVertexToEdgeAndUpdateTable( hVertexA, hVertexB, flParam, out hNextVertex, pEdgeTable );
				}
			}

			if ( hNextVertex == VertexHandle.Invalid )
				break;

			var hTargetEdge = FindEdgeConnectingVertices( hCurrentVertex, hNextVertex );
			var hConnectorEdge = HalfEdgeHandle.Invalid;

			if ( hTargetEdge == HalfEdgeHandle.Invalid )
			{
				if ( IsLineBetweenVerticesInsideFace( hIntersectionFace, hCurrentVertex, hNextVertex ) )
				{
					AddEdgeToFace( hIntersectionFace, hCurrentVertex, hNextVertex, out hTargetEdge );
				}

				if ( pEdgeTable is not null && (hTargetEdge != HalfEdgeHandle.Invalid) )
				{
					pEdgeTable.Add( hTargetEdge );
				}
			}

			if ( hTargetEdge != HalfEdgeHandle.Invalid )
			{
				var vPositionA = GetVertexPosition( hCurrentVertex );
				var vPositionB = GetVertexPosition( hNextVertex );

				CalcClosestPointOnLine( vTargetPosition, vPositionA, vPositionB, out _, out var flParam );
				if ( (flParam > -flTolerance) && (flParam < (1.0f + flTolerance)) )
				{
					if ( flParam < flTolerance )
					{
						hTargetVertex = hCurrentVertex;
					}
					else if ( flParam > (1.0f - flTolerance) )
					{
						hTargetVertex = hNextVertex;
					}
					else
					{
						if ( AddVertexToEdgeAndUpdateTable( hCurrentVertex, hNextVertex, flParam, out hTargetVertex, pEdgeTable ) )
						{
							hTargetEdge = FindEdgeConnectingVertices( hCurrentVertex, hTargetVertex );
							hConnectorEdge = FindEdgeConnectingVertices( hTargetVertex, hNextVertex );

							if ( pEdgeTable is not null && pEdgeTable.Contains( hConnectorEdge ) )
							{
								pOutIsLastEdgeConnector = true;
							}
						}
						else
						{
							Assert.True( hTargetVertex != VertexHandle.Invalid );
							break;
						}
					}
				}
			}

			if ( hTargetEdge != HalfEdgeHandle.Invalid )
			{
				pOutEdgeList.Add( hTargetEdge );
			}
			if ( hConnectorEdge != HalfEdgeHandle.Invalid )
			{
				pOutEdgeList.Add( hConnectorEdge );
			}

			Assert.True( hNextVertex != hStartVertex );
			Assert.True( hNextVertex != hCurrentVertex );
			if ( (hNextVertex == hStartVertex) || (hNextVertex == hCurrentVertex) )
				break;

			hCurrentVertex = hNextVertex;
		}

		return hTargetVertex;
	}

	public enum DissolveRemoveVertexCondition
	{
		None,               // Never remove vertices
		Colinear,           // Remove vertices with only 2 edges attached that are colinear
		InteriorOrColinear, // Remove vertices with only 2 edges attached that are interior edges (not open) or are colinear
		All                 // Remove all vertices with only 2 edges attached
	};

	private bool ShouldDissolveRemoveVertex( VertexHandle hVertex, DissolveRemoveVertexCondition removeCondition, float flColinearTolerance )
	{
		if ( removeCondition == DissolveRemoveVertexCondition.None )
			return false;

		if ( Topology.ComputeNumEdgesConnectedToVertex( hVertex ) != 2 )
			return false;

		Topology.GetFullEdgesConnectedToVertex( hVertex, out var connectedEdges );
		var bInterior = !IsEdgeOpen( connectedEdges[0] );
		var bColinear = AreEdgesCoLinear( connectedEdges[0], connectedEdges[1], flColinearTolerance );

		return removeCondition switch
		{
			DissolveRemoveVertexCondition.InteriorOrColinear => bInterior || bColinear,
			DissolveRemoveVertexCondition.Colinear => bColinear,
			DissolveRemoveVertexCondition.All => true,
			_ => false,
		};
	}

	private bool AddFace( HalfEdgeHandle hOpenEdge, out FaceHandle hOutFace )
	{
		hOutFace = FaceHandle.Invalid;

		var hStartHalfEdge = Topology.GetHalfEdgeForFaceEdge( FaceHandle.Invalid, hOpenEdge );
		if ( !hStartHalfEdge.IsValid )
			return false;

		// Count the number of edges in the loop
		int numEdgesInLoop = 0;
		var hCurrentEdge = hStartHalfEdge;
		do
		{
			++numEdgesInLoop;
			hCurrentEdge = Topology.GetNextEdgeInFaceLoop( hCurrentEdge );
		}
		while ( hCurrentEdge != hStartHalfEdge );

		// Construct the list of vertices
		var hVertices = new VertexHandle[numEdgesInLoop];
		var nVertexCount = 0;
		hCurrentEdge = hStartHalfEdge;
		do
		{
			hVertices[nVertexCount++] = Topology.GetEndVertexConnectedToEdge( hCurrentEdge );
			hCurrentEdge = Topology.GetNextEdgeInFaceLoop( hCurrentEdge );
		}
		while ( hCurrentEdge != hStartHalfEdge );

		// Create the face using the vertices
		hOutFace = AddFace( hVertices );
		return hOutFace.IsValid;
	}

	public HalfEdgeHandle FindEdgeConnectingVertices( VertexHandle hVertexA, VertexHandle hVertexB )
	{
		return Topology.FindFullEdgeConnectingVertices( hVertexA, hVertexB );
	}

	public bool MergeEdges( HalfEdgeHandle hEdgeA, HalfEdgeHandle hEdgeB, out HalfEdgeHandle hOutNewEdge )
	{
		return MergeEdges( hEdgeA, hEdgeB, 0.5f, out hOutNewEdge );
	}

	/// <summary>Weld two boundary edges, interpolating their endpoints from A (0) to B (1).</summary>
	public bool MergeEdges( HalfEdgeHandle hEdgeA, HalfEdgeHandle hEdgeB, float fraction, out HalfEdgeHandle hOutNewEdge )
	{
		hOutNewEdge = HalfEdgeHandle.Invalid;

		if ( !Topology.GetEdgeMergeVertexPairs( hEdgeA, hEdgeB, out var hVertexPairA1, out var hVertexPairA2, out var hVertexPairB1, out var hVertexPairB2 ) )
			return false;

		// Check to see of the edges share a single vertex, 
		// if so just merge the other vertex instead of the edge.
		var hSharedVertex = VertexHandle.Invalid;
		var hMergeVertexA = VertexHandle.Invalid;
		var hMergeVertexB = VertexHandle.Invalid;

		if ( hVertexPairA1 == hVertexPairA2 )
		{
			hSharedVertex = hVertexPairA1;
			hMergeVertexA = hVertexPairB1;
			hMergeVertexB = hVertexPairB2;
		}
		else if ( hVertexPairB1 == hVertexPairB2 )
		{
			hSharedVertex = hVertexPairB1;
			hMergeVertexA = hVertexPairA1;
			hMergeVertexB = hVertexPairA2;
		}

		if ( hSharedVertex != VertexHandle.Invalid )
		{
			if ( !MergeVertices( hMergeVertexA, hMergeVertexB, fraction, out var hNewVertex ) )
				return false;

			hOutNewEdge = FindEdgeConnectingVertices( hNewVertex, hSharedVertex );

			IsDirty = true;

			return true;
		}

		// No vertices are shared between the edges, merge them.
		var a = Vector3.Lerp( GetVertexPosition( hVertexPairA1 ), GetVertexPosition( hVertexPairA2 ), fraction );
		var b = Vector3.Lerp( GetVertexPosition( hVertexPairB1 ), GetVertexPosition( hVertexPairB2 ), fraction );

		using var edit = BeginSubdivisionEdit();
		_subdivisionEdit?.Capture( hVertexPairA1 );
		_subdivisionEdit?.Capture( hVertexPairA2 );
		_subdivisionEdit?.Capture( hVertexPairB1 );
		_subdivisionEdit?.Capture( hVertexPairB2 );
		if ( Topology.MergeEdges( hEdgeA, hEdgeB, out var hNewVertexA, out var hNewVertexB ) )
		{
			SetVertexPosition( hNewVertexA, a );
			SetVertexPosition( hNewVertexB, b );

			hOutNewEdge = FindEdgeConnectingVertices( hNewVertexA, hNewVertexB );

			IsDirty = true;

			return true;
		}

		return false;
	}

	private bool MergeVertices( VertexHandle hVertexA, VertexHandle hVertexB, float flParam, out VertexHandle hOutNewVertex )
	{
		// If there is an edge connecting the vertices, just call edge collapse so that 
		// the proper interpolation is done for the face vertices of the merged edge.
		var hEdge = Topology.FindHalfEdgeConnectingVertices( hVertexA, hVertexB );
		if ( hEdge != HalfEdgeHandle.Invalid )
		{
			return CollapseEdge( hEdge, flParam, out hOutNewVertex );
		}

		// Interpolate the data on the two vertices and store a copy before they are destroyed
		var newVertex = GetVertexPosition( hVertexA ).LerpTo( GetVertexPosition( hVertexB ), flParam );

		// Merge the two vertices and create a new one with
		// the interpolated values of the original vertices.
		using var edit = BeginSubdivisionEdit();
		_subdivisionEdit?.Capture( hVertexA );
		_subdivisionEdit?.Capture( hVertexB );
		if ( Topology.MergeVertices( hVertexA, hVertexB, out hOutNewVertex ) )
		{
			IsDirty = true;
			SetVertexPosition( hOutNewVertex, newVertex );
			return true;
		}

		return false;
	}

	private static bool IsVertexInMesh( VertexHandle hVertex ) => hVertex.IsValid;
	private static bool IsHalfEdgeInMesh( HalfEdgeHandle hHalfEdge ) => hHalfEdge.IsValid;
	private static bool IsFaceInMesh( FaceHandle hFace ) => hFace.IsValid;

	public void FlipAllFaces()
	{
		// Reversing a face moves each edge's endpoint to its predecessor. Shift
		// the corner samples once around the loop so paint stays on the same vertex.
		foreach ( var face in FaceHandles )
		{
			var first = face.Edge;
			if ( !first.IsValid ) continue;
			var edge = first;
			var color = Colors[first];
			var blend = Blends[first];
			var normal = CornerNormals?[first] ?? default;
			var secondary = SecondaryBlends?[first] ?? default;
			do
			{
				edge = edge.NextEdge;
				(Colors[edge], color) = (color, Colors[edge]);
				(Blends[edge], blend) = (blend, Blends[edge]);
				if ( CornerNormals is not null ) (CornerNormals[edge], normal) = (-normal, CornerNormals[edge]);
				if ( SecondaryBlends is not null ) (SecondaryBlends[edge], secondary) = (secondary, SecondaryBlends[edge]);
			} while ( edge != first );

			if ( GetSubdivisionLevel( face ) is > 0 and var level )
				FlipSubdivision( face, level );
		}
		Topology.FlipAllFaces();

		ComputeFaceTextureCoordinatesFromParameters();

		IsDirty = true;
	}

	public int MergeVerticesWithinDistance( IReadOnlyList<VertexHandle> originalVertices, float flMaxDistance, bool bPreConnect, bool bAveragePositions, out List<VertexHandle> pOutFinalVertices )
	{
		using var edit = BeginSubdivisionEdit();
		pOutFinalVertices = new();
		var bUseDistance = (flMaxDistance >= 0.0f);
		var vDistance = new Vector3( flMaxDistance, flMaxDistance, flMaxDistance );
		var nMaxIterations = 10;
		var flMaxDistSq = bUseDistance ? (flMaxDistance * flMaxDistance) : float.MaxValue;

		var verticesToMerge = new List<VertexHandle>();
		verticesToMerge.EnsureCapacity( originalVertices.Count );
		foreach ( var hVertex in originalVertices )
		{
			if ( IsVertexInMesh( hVertex ) )
			{
				verticesToMerge.Add( hVertex );
			}
		}

		int nNumOriginalVertices = verticesToMerge.Count;
		if ( nNumOriginalVertices < 2 )
			return 0;

		var nNumTotalVerticesMerged = 0;

		pOutFinalVertices.EnsureCapacity( nNumOriginalVertices );

		// Assign the vertices to groups based on their positions. Each group will contain all of the 
		// vertices within the specified maximum distance of the first vertex in the group.
		var verticesSortedByGroup = new List<VertexHandle>( nNumOriginalVertices );
		var groupVertexCounts = new int[nNumOriginalVertices];
		var groupOffsets = new int[nNumOriginalVertices];

		for ( int iIteration = 0; iIteration < nMaxIterations; ++iIteration )
		{
			// Stop if there are not at least two vertices left.
			var nNumVerticesToMerge = verticesToMerge.Count;
			if ( nNumVerticesToMerge < 2 )
				break;

			var vertexGroupAssignments = new List<int>( nNumVerticesToMerge );
			vertexGroupAssignments.AddRange( Enumerable.Repeat( -1, nNumVerticesToMerge ) );
			verticesSortedByGroup.Clear();

			var nNumGroups = 0;

			if ( bUseDistance )
			{
				// Build an array of the positions specifically for the vertices 
				// to merge instead of all the positions in the mesh
				var vertexPositions = new List<Vector3>( nNumVerticesToMerge );
				for ( var iVertex = 0; iVertex < nNumVerticesToMerge; ++iVertex )
				{
					vertexPositions.Add( GetVertexPosition( verticesToMerge[iVertex] ) );
				}

				// Build a kd-tree of the vertex positions that we can use to find nearby vertices more efficiently
				var vertexPositionTree = new VertexKDTree();
				vertexPositionTree.BuildMidpoint( vertexPositions );

				for ( var iVertex = 0; iVertex < nNumVerticesToMerge; ++iVertex )
				{
					// Check to see if the vertex has already been added to a group.
					if ( vertexGroupAssignments[iVertex] >= 0 )
						continue;

					// If the vertex has not been assigned to a group assign it the next available group.
					var hVertexA = verticesToMerge[iVertex];
					var vGroupPosition = GetVertexPosition( hVertexA );
					var nGroupIndex = nNumGroups++;
					vertexGroupAssignments[iVertex] = nGroupIndex;

					// Set the index of the start of the group in the sorted vertex array.
					groupOffsets[nGroupIndex] = verticesSortedByGroup.Count;

					// Add the vertex to the sorted array
					verticesSortedByGroup.Add( hVertexA );

					// Search the the rest of the vertices to see if there are any which have not yet been 
					// assigned a group that are close enough to the current vertex to be grouped with it.
					var vGroupMin = vGroupPosition - vDistance;
					var vGroupMax = vGroupPosition + vDistance;
					var verticesInBox = vertexPositionTree.FindVertsInBox( vGroupMin, vGroupMax );
					var nNumVerticesInBox = verticesInBox.Count;

					// There are some cases where the behavior of merging is order dependent, ideally it
					// wouldn't be, but it is due to the constraint of not being able to connect more 
					// than two faces at a single vertex by merging. So to maintain the same behavior 
					// as the old approach we need to add the vertices in the order they were supplied
					// in the input list.
					verticesInBox.Sort();

					for ( var iVertexInBox = 0; iVertexInBox < nNumVerticesInBox; ++iVertexInBox )
					{
						var nVertexIndexB = verticesInBox[iVertexInBox];
						var pVertexPosition = vertexPositions[nVertexIndexB];

						if ( pVertexPosition.DistanceSquared( vGroupPosition ) < flMaxDistSq )
						{
							if ( vertexGroupAssignments[nVertexIndexB] < 0 )
							{
								var hVertexB = verticesToMerge[nVertexIndexB];
								verticesSortedByGroup.Add( hVertexB );
								vertexGroupAssignments[nVertexIndexB] = nGroupIndex;
							}
						}
					}

					// Compute the number of vertices that were assigned to the group
					groupVertexCounts[nGroupIndex] = verticesSortedByGroup.Count - groupOffsets[nGroupIndex];
				}
			}
			else
			{
				// If not using the distance just add all the vertices to a single group for merging
				nNumGroups = 1;
				verticesSortedByGroup = new( verticesToMerge );

				for ( var i = 0; i < vertexGroupAssignments.Count; i++ )
				{
					vertexGroupAssignments[i] = 0;
				}

				groupVertexCounts[0] = nNumVerticesToMerge;
				groupOffsets[0] = 0;
			}

			var groupsMergedVertexCount = new int[nNumGroups]; // Number of vertices in each group that were successfully merged
			var groupsSumPosition = new Vector3[nNumGroups]; // Average position of the vertices in the group that were merged
			var groupsTargetVertex = new VertexHandle[nNumGroups]; // Target vertex with which other vertices in the group should be merged.

			for ( var iGroup = 0; iGroup < nNumGroups; ++iGroup )
			{
				var nGroupVertexOffset = groupOffsets[iGroup];
				var hFirstVertex = verticesSortedByGroup[nGroupVertexOffset];

				groupsMergedVertexCount[iGroup] = 1;
				groupsTargetVertex[iGroup] = hFirstVertex;
				groupsSumPosition[iGroup] = GetVertexPosition( hFirstVertex );

				// Clear the first vertex in the group, it does not need to be merged.
				verticesSortedByGroup[nGroupVertexOffset] = VertexHandle.Invalid;
			}

			// Merge all of the vertices in each group. Multiple iterations are done until all of the vertices
			// in all of the groups have been merged or until no vertices were merged in the previous iteration.
			for ( var iGroupPass = 0; iGroupPass < nNumVerticesToMerge; ++iGroupPass )
			{
				var nNumMerged = 0;
				var nNumUnmerged = 0;

				for ( var iGroup = 0; iGroup < nNumGroups; ++iGroup )
				{
					var nGroupVertexCount = groupVertexCounts[iGroup];
					if ( nGroupVertexCount < 2 )
						continue;

					var nGroupVertexOffset = groupOffsets[iGroup];
					var nNumUnmergedInGroup = 0;

					var hTargetVertex = groupsTargetVertex[iGroup];

					for ( var iVertex = 1; iVertex < nGroupVertexCount; ++iVertex )
					{
						var hMergeVertex = verticesSortedByGroup[nGroupVertexOffset + iVertex];
						if ( IsVertexInMesh( hMergeVertex ) == false )
							continue;

						// Get the position of the vertex to be merged before
						// merging it, which will delete the vertex.			
						var vMergeVertexPosition = GetVertexPosition( hMergeVertex );

						// If bPreConnect is specified connect vertices that share a face allowing them to
						// be merged even if they did not originally have a common edge.
						if ( bPreConnect )
						{
							var hSharedFace = Topology.FindFaceSharedByVertices( hTargetVertex, hMergeVertex );
							if ( hSharedFace != FaceHandle.Invalid )
							{
								AddEdgeToFace( hSharedFace, hTargetVertex, hMergeVertex, out _ );
							}
						}

						// If averaging positions, set the merge interpolation parameter to 0.5f, 
						// otherwise set it to 1.0 so that the data of the merge vertex is preserved.
						var flParam = bAveragePositions ? 0.5f : 1.0f;

						if ( MergeVertices( hTargetVertex, hMergeVertex, flParam, out var hNewVertex ) )
						{
							// Add the position of the vertex to the group sum position
							groupsSumPosition[iGroup] += vMergeVertexPosition;
							groupsMergedVertexCount[iGroup] += 1;

							// Update the merged vertex of the group
							groupsTargetVertex[iGroup] = hNewVertex;

							// Update the target vertex to be the new vertex since the target vertex has
							// be removed, if we don't update the target, then there is no way to merge
							// the remaining vertices in this pass.
							hTargetVertex = hNewVertex;

							// Set the original vertex in the group to invalid so we 
							// don't try to merge it again in subsequent passes.
							verticesSortedByGroup[nGroupVertexOffset + iVertex] = VertexHandle.Invalid;

							++nNumMerged;
						}
						else
						{
							++nNumUnmerged;
							++nNumUnmergedInGroup;
						}
					}

					// If all of the vertices in the group were merged mark the group as not having any
					// vertices so that it is not touched in any future iterations.
					if ( nNumUnmergedInGroup == 0 )
					{
						groupVertexCounts[iGroup] = -1;
					}
				}

				if ( (nNumUnmerged == 0) || (nNumMerged == 0) )
					break;
			}

			// Set the merged vertex positions to the average position
			var nNumVerticesMerged = 0;
			for ( var iGroup = 0; iGroup < nNumGroups; ++iGroup )
			{
				if ( bAveragePositions )
				{
					var hVertex = groupsTargetVertex[iGroup];
					if ( IsVertexInMesh( hVertex ) )
					{
						var vAveragePosition = groupsSumPosition[iGroup] / (float)groupsMergedVertexCount[iGroup];
						SetVertexPosition( hVertex, vAveragePosition );
					}
				}

				var nNumVerticesMergedInGroup = groupsMergedVertexCount[iGroup];
				if ( nNumVerticesMergedInGroup > 1 )
				{
					nNumVerticesMerged += nNumVerticesMergedInGroup;
				}
			}

			// Add the merged vertices from the groups
			for ( var iGroup = 0; iGroup < nNumGroups; ++iGroup )
			{
				if ( IsVertexInMesh( groupsTargetVertex[iGroup] ) )
				{
					pOutFinalVertices.Add( groupsTargetVertex[iGroup] );
				}
			}

			// Build the remaining list of vertices to merge
			verticesToMerge.Clear();
			for ( var iVertex = 0; iVertex < nNumVerticesToMerge; ++iVertex )
			{
				if ( IsVertexInMesh( verticesSortedByGroup[iVertex] ) )
				{
					verticesToMerge.Add( verticesSortedByGroup[iVertex] );
				}
			}

			nNumTotalVerticesMerged += nNumVerticesMerged;
		}

		// Add all of the vertices which were not merged
		pOutFinalVertices.AddRange( verticesToMerge );

		return nNumTotalVerticesMerged;
	}

	private bool CollapseEdge( HalfEdgeHandle hHalfEdgeA, float flParam, out VertexHandle pOutNewVertex )
	{
		var hHalfEdgeB = Topology.GetOppositeHalfEdge( hHalfEdgeA );

		// Get the vertices connected to the edge and average the values
		var hVertexA = Topology.GetEndVertexConnectedToEdge( hHalfEdgeB );
		var hVertexB = Topology.GetEndVertexConnectedToEdge( hHalfEdgeA );

		var newVertex = GetVertexPosition( hVertexA ).LerpTo( GetVertexPosition( hVertexB ), flParam );
		var hEdge = Topology.GetFullEdgeForHalfEdge( hHalfEdgeA );
		using var edit = BeginSubdivisionEdit();
		_subdivisionEdit?.Capture( hVertexA );
		_subdivisionEdit?.Capture( hVertexB );
		var bRemoved = Topology.CollapseEdge( hEdge, out pOutNewVertex, out var _ );

		if ( bRemoved )
			IsDirty = true;

		if ( pOutNewVertex != VertexHandle.Invalid )
		{
			SetVertexPosition( pOutNewVertex, newVertex );
		}

		return bRemoved;
	}

	/// <summary>
	/// Add a face filling in the open edge loop specified by the provided edge
	/// </summary>
	public bool CreateFaceInEdgeLoop( HalfEdgeHandle hOpenEdge, out FaceHandle hNewFace )
	{
		hNewFace = FaceHandle.Invalid;

		// Find the face to which the new face will be connected
		Topology.GetFacesConnectedToFullEdge( hOpenEdge, out var hFaceA, out var hFaceB );
		var hSourceFace = hFaceA.IsValid ? hFaceA : hFaceB;
		if ( !hSourceFace.IsValid )
			return false;

		// Try to add a face for the specified open edge. If the edge is not open no face will be 
		// created. Creation of the face may also fail if it would create invalid topology.
		if ( AddFace( hOpenEdge, out hNewFace ) )
		{
			SetFaceMaterialIndex( hNewFace, GetFaceMaterialIndex( hSourceFace ) );
			TextureAlignToGrid( Transform, hNewFace );

			return true;
		}

		return false;
	}

	/// <summary>
	/// Get the face connected to this half edge
	/// </summary>
	public FaceHandle GetHalfEdgeFace( HalfEdgeHandle hEdge )
	{
		return hEdge.Face;
	}

	/// <summary>
	/// Determine if the specified edge is open (only has one connected face)
	/// </summary>
	public bool IsEdgeOpen( HalfEdgeHandle hEdge )
	{
		return Topology.IsFullEdgeOpen( hEdge );
	}

	/// <summary>
	/// Find all of the edges in the ring with the specified edge. An edge ring is the set of edges that
	/// are connected by a loop of faces.
	/// </summary>
	public void FindEdgeRing( HalfEdgeHandle hEdge, out List<HalfEdgeHandle> outEdgeList )
	{
		Topology.FindEdgeRing( hEdge, out outEdgeList );
	}

	/// <summary>
	/// Bridge two edges (create a face connecting them). The edges must both be open and belong to
	/// different faces.
	/// </summary>
	public bool BridgeEdges( HalfEdgeHandle hEdgeA, HalfEdgeHandle hEdgeB, out FaceHandle hOutNewFace )
	{
		hOutNewFace = FaceHandle.Invalid;

		Topology.GetFacesConnectedToFullEdge( hEdgeA, out var hFaceA0, out var hFaceA1 );
		var hSourceFace = hFaceA0.IsValid ? hFaceA0 : hFaceA1;
		if ( !hSourceFace.IsValid )
			return false;

		if ( !Topology.BridgeEdges( hEdgeA, hEdgeB, out var hNewFace ) )
		{
			var hSharedVertex = Topology.FindVertexConnectingFullEdges( hEdgeA, hEdgeB );

			if ( hSharedVertex.IsValid )
			{
				Topology.GetVerticesConnectedToFullEdge( hEdgeA, out var hVertexA1, out var hVertexA2 );
				Topology.GetVerticesConnectedToFullEdge( hEdgeB, out var hVertexB1, out var hVertexB2 );

				var vertices = new VertexHandle[3];
				vertices[0] = hSharedVertex != hVertexA1 ? hVertexA1 : hVertexA2;
				vertices[1] = hSharedVertex;
				vertices[2] = hSharedVertex != hVertexB1 ? hVertexB1 : hVertexB2;

				if ( !Topology.AddFace( out hNewFace, vertices ) )
				{
					(vertices[0], vertices[2]) = (vertices[2], vertices[0]);
					Topology.AddFace( out hNewFace, vertices );
				}
			}
		}

		if ( !hNewFace.IsValid )
			return false;

		SetFaceMaterialIndex( hNewFace, GetFaceMaterialIndex( hSourceFace ) );
		CopyEdgeFlagsToFace( hEdgeA, hNewFace );

		TextureAlignToGrid( Transform, hNewFace );

		hOutNewFace = hNewFace;
		IsDirty = true;
		return true;
	}

	public enum BridgeUVMode
	{
		[Title( "Auto" )] Auto,
		[Title( "U Axis" )] UAxis,
		[Title( "V Axis" )] VAxis
	}

	public enum BridgeInterpolationMode
	{
		BlendPath,
		Linear,
		BlendSurface
	}

	public enum BridgeProfileShape
	{
		Smooth,
		Sphere,
		Root,
		InverseSquare,
		Sharp,
		Linear
	}

	public struct BridgeInterpolationParameters
	{
		float? _smoothness;

		/// <summary>When omitted, open chains retain their original per-edge face tangents.</summary>
		public BridgeInterpolationMode? Interpolation;
		/// <summary>Defaults to full curvature (1). Set to 0 for a straight path.</summary>
		public float Smoothness
		{
			readonly get => _smoothness ?? 1;
			set => _smoothness = value;
		}

		public BridgeProfileShape ProfileShape;
		public float ProfileFactor;
		/// <summary>When specified, weld matching vertices from the first boundary (0) to the second (1) instead of adding faces.</summary>
		public float? MergeFactor;
		public int NumSteps;
		public float FromDeltaN;
		public float FromDeltaT;
		public float ToDeltaN;
		public float ToDeltaT;
		public float RepeatsU;
		public float RepeatsV;
		public BridgeUVMode UVMode;
	}

	class BridgeEdgeSet
	{
		public HalfEdgeHandle FromEdge;
		public FaceHandle FromFace;
		public VertexHandle FromVertexA;
		public VertexHandle FromVertexB;
		public HalfEdgeHandle FromFaceVertexA;
		public HalfEdgeHandle FromFaceVertexB;

		public HalfEdgeHandle ToEdge;
		public FaceHandle ToFace;
		public VertexHandle ToVertexA;
		public VertexHandle ToVertexB;
		public HalfEdgeHandle ToFaceVertexA;
		public HalfEdgeHandle ToFaceVertexB;

		public Vector3[] VertexPositionsA;
		public Vector3[] VertexPositionsB;

		public VertexHandle[] StepVerticesA;
		public VertexHandle[] StepVerticesB;
		public HalfEdgeHandle[] StepEdges;
	}

	/// <summary>
	/// Bridges two correlated boundaries, returning the intermediate edges or the welded seam.
	/// </summary>
	/// <remarks>
	/// Both boundaries must be nonempty and have the same number of edges.
	/// Creating faces requires at least one step. Welding ignores the step count.
	/// The mesh is edited in place. If bridging or welding fails, some edits may remain
	/// and the output may be incomplete. Work on a copy if you need to discard failed edits.
	/// </remarks>
	public bool BridgeEdgesInterpolated( IReadOnlyList<HalfEdgeHandle> fromEdges, IReadOnlyList<HalfEdgeHandle> toEdges, BridgeInterpolationParameters parameters, out List<HalfEdgeHandle> outEdgesCreated )
	{
		outEdgesCreated = [];

		if ( fromEdges is not { Count: > 0 } || toEdges?.Count != fromEdges.Count )
			return false;

		int numSteps = parameters.NumSteps;
		int numEdges = fromEdges.Count;

		if ( parameters.MergeFactor is float factor )
			return MergeBridgeEdges( fromEdges, toEdges, factor.Clamp( 0, 1 ), outEdgesCreated );

		if ( numSteps < 1 )
			return false;

		// Keep a nonzero radius at the narrowest part of a shaped bridge.
		parameters.ProfileFactor = parameters.ProfileFactor.Clamp( -0.99f, 1 );
		parameters.Smoothness = parameters.Smoothness.Clamp( 0, 1 );

		var edgeSets = new List<BridgeEdgeSet>( numEdges );

		BuildBridgeEdgeSets( fromEdges, toEdges, parameters, edgeSets );
		if ( !GenerateBridgeTopology( edgeSets ) ) return false;
		AssignBridgeInterpolatedPositions( edgeSets );

		if ( parameters.UVMode == BridgeUVMode.Auto )
		{
			GenerateBridgeUVsAuto( edgeSets );
		}
		else
		{
			GenerateBridgeUVsAxis( edgeSets, parameters );
		}

		var connectedFaces = new List<FaceHandle>( 128 );

		for ( int iEdge = 0; iEdge < numEdges; ++iEdge )
		{
			Topology.FindFacesConnectedToFullEdges( edgeSets[iEdge].StepEdges, connectedFaces, null );
			ComputeFaceTextureParametersFromCoordinates( connectedFaces );
		}

		outEdgesCreated.Clear();
		outEdgesCreated.Capacity = numEdges * (numSteps - 1);

		for ( int iEdge = 0; iEdge < numEdges; ++iEdge )
		{
			var edgeSet = edgeSets[iEdge];

			for ( int iStep = 1; iStep < numSteps; ++iStep )
			{
				outEdgesCreated.Add( edgeSet.StepEdges[iStep] );
			}
		}

		return true;
	}

	void GenerateBridgeUVsAxis( List<BridgeEdgeSet> edgeSets, BridgeInterpolationParameters parameters )
	{
		int numEdges = edgeSets.Count;
		int numSteps = edgeSets[0].StepEdges.Length - 1;

		for ( int iEdge = 0; iEdge < numEdges; iEdge++ )
		{
			var edgeSet = edgeSets[iEdge];

			float edgeParamA = (float)iEdge / numEdges;
			float edgeParamB = (float)(iEdge + 1) / numEdges;

			var firstFace = FindFaceConnectingEdges( edgeSet.StepEdges[0], edgeSet.StepEdges[1] );

			var firstA = FindFaceVertexConnectedToVertex( edgeSet.StepVerticesA[0], firstFace );
			var firstB = FindFaceVertexConnectedToVertex( edgeSet.StepVerticesB[0], firstFace );

			Vector2 uvA, uvB;

			if ( parameters.UVMode == BridgeUVMode.UAxis )
			{
				uvA = new Vector2( 0f, edgeParamA * parameters.RepeatsV );
				uvB = new Vector2( 0f, edgeParamB * parameters.RepeatsV );
			}
			else
			{
				uvA = new Vector2( edgeParamA * parameters.RepeatsU, 0f );
				uvB = new Vector2( edgeParamB * parameters.RepeatsU, 0f );
			}

			SetTextureCoord( firstA, uvA );
			SetTextureCoord( firstB, uvB );

			for ( int iStep = 1; iStep < numSteps; iStep++ )
			{
				float stepParam = (float)iStep / numSteps;

				if ( parameters.UVMode == BridgeUVMode.UAxis )
				{
					uvA = new Vector2( stepParam * parameters.RepeatsU, edgeParamA * parameters.RepeatsV );
					uvB = new Vector2( stepParam * parameters.RepeatsU, edgeParamB * parameters.RepeatsV );
				}
				else
				{
					uvA = new Vector2( edgeParamA * parameters.RepeatsU, stepParam * parameters.RepeatsV );
					uvB = new Vector2( edgeParamB * parameters.RepeatsU, stepParam * parameters.RepeatsV );
				}

				GetFacesConnectedToEdge( edgeSet.StepEdges[iStep], out var f1, out var f2 );

				var a1 = FindFaceVertexConnectedToVertex( edgeSet.StepVerticesA[iStep], f1 );
				var a2 = FindFaceVertexConnectedToVertex( edgeSet.StepVerticesA[iStep], f2 );
				SetTextureCoord( a1, uvA );
				SetTextureCoord( a2, uvA );

				var b1 = FindFaceVertexConnectedToVertex( edgeSet.StepVerticesB[iStep], f1 );
				var b2 = FindFaceVertexConnectedToVertex( edgeSet.StepVerticesB[iStep], f2 );
				SetTextureCoord( b1, uvB );
				SetTextureCoord( b2, uvB );
			}

			var lastFace = FindFaceConnectingEdges(
				edgeSet.StepEdges[numSteps - 1],
				edgeSet.StepEdges[numSteps]
			);

			var lastA = FindFaceVertexConnectedToVertex( edgeSet.StepVerticesA[numSteps], lastFace );
			var lastB = FindFaceVertexConnectedToVertex( edgeSet.StepVerticesB[numSteps], lastFace );

			if ( parameters.UVMode == BridgeUVMode.UAxis )
			{
				uvA = new Vector2( parameters.RepeatsU, edgeParamA * parameters.RepeatsV );
				uvB = new Vector2( parameters.RepeatsU, edgeParamB * parameters.RepeatsV );
			}
			else
			{
				uvA = new Vector2( edgeParamA * parameters.RepeatsU, parameters.RepeatsV );
				uvB = new Vector2( edgeParamB * parameters.RepeatsU, parameters.RepeatsV );
			}

			SetTextureCoord( lastA, uvA );
			SetTextureCoord( lastB, uvB );
		}
	}

	void GenerateBridgeUVsAuto( List<BridgeEdgeSet> edgeSets )
	{
		int numEdges = edgeSets.Count;
		int numSteps = edgeSets[0].StepEdges.Length - 1;

		float uvDelta = ComputeBridgeUVDelta( edgeSets );

		var uvDirectionsA = new Vector2[numEdges];
		var uvDirectionsB = new Vector2[numEdges];

		for ( int iEdge = 0; iEdge < numEdges; iEdge++ )
		{
			var edgeSet = edgeSets[iEdge];

			var faceVertexC = GetNextVertexInFace( edgeSet.FromFaceVertexA );
			var vertexC = GetVertexConnectedToFaceVertex( faceVertexC );

			var posA = GetVertexPosition( edgeSet.FromVertexA );
			var posB = GetVertexPosition( edgeSet.FromVertexB );
			var posC = GetVertexPosition( vertexC );

			var uvA = GetTextureCoord( edgeSet.FromFaceVertexA );
			var uvB = GetTextureCoord( edgeSet.FromFaceVertexB );
			var uvC = GetTextureCoord( faceVertexC );

			var edgeAB = posB - posA;
			var edgeAC = posC - posA;
			var edgeNormal = Vector3.Cross( edgeAC, edgeAB );

			ComputeFaceNormal( edgeSet.FromFace, out var faceNormal );

			var uvEdgeAB = uvB - uvA;
			var uvEdgeAC = uvC - uvA;

			var uvDir = new Vector2( uvEdgeAB.y, -uvEdgeAB.x ).Normal;

			if ( Vector3.Dot( edgeNormal, faceNormal ) > 0f )
			{
				if ( Vector2.Dot( uvDir, uvEdgeAC ) > 0f )
					uvDir = -uvDir;
			}
			else
			{
				if ( Vector2.Dot( uvDir, uvEdgeAC ) < 0f )
					uvDir = -uvDir;
			}

			uvDirectionsA[iEdge] = uvDir;
			uvDirectionsB[iEdge] = uvDir;
		}

		const float avgTolerance = 0.5f;

		for ( int iEdge = 0; iEdge < numEdges; iEdge++ )
		{
			int prev = (iEdge - 1 + numEdges) % numEdges;
			int next = (iEdge + 1) % numEdges;

			if ( edgeSets[iEdge].FromVertexA == edgeSets[prev].FromVertexB )
			{
				var a = uvDirectionsA[iEdge];
				var b = uvDirectionsB[prev];

				if ( Vector2.Dot( a, b ) > avgTolerance )
				{
					var avg = (a + b).Normal;
					uvDirectionsA[iEdge] = avg;
					uvDirectionsB[prev] = avg;
				}
			}

			if ( edgeSets[iEdge].FromVertexB == edgeSets[next].FromVertexA )
			{
				var a = uvDirectionsA[next];
				var b = uvDirectionsB[iEdge];

				if ( Vector2.Dot( a, b ) > avgTolerance )
				{
					var avg = (a + b).Normal;
					uvDirectionsA[next] = avg;
					uvDirectionsB[iEdge] = avg;
				}
			}
		}

		for ( int iEdge = 0; iEdge < numEdges; iEdge++ )
		{
			var edgeSet = edgeSets[iEdge];

			var fromUvA = GetTextureCoord( edgeSet.FromFaceVertexA );
			var fromUvB = GetTextureCoord( edgeSet.FromFaceVertexB );

			var dirA = uvDirectionsA[iEdge];
			var dirB = uvDirectionsB[iEdge];

			if ( iEdge == 0 )
			{
				var toUvA = GetTextureCoord( edgeSet.ToFaceVertexA );

				var target = fromUvA + dirA * uvDelta;
				var snapped = SnapUVCoord( toUvA, target );

				var adjusted = snapped - fromUvA;

				if ( MathF.Abs( dirA.x ) > MathF.Abs( dirA.y ) )
					uvDelta = MathF.Abs( adjusted.x / dirA.x );
				else
					uvDelta = MathF.Abs( adjusted.y / dirA.y );

				if ( uvDelta < 0.1f )
					uvDelta += 1f;
			}

			var offsetA = dirA * uvDelta;
			var offsetB = dirB * uvDelta;

			for ( int iStep = 0; iStep < numSteps; iStep++ )
			{
				float t = (float)iStep / numSteps;

				var uvA = fromUvA + offsetA * t;
				var uvB = fromUvB + offsetB * t;

				GetFacesConnectedToEdge( edgeSet.StepEdges[iStep], out var f1, out var f2 );

				var fa1 = FindFaceVertexConnectedToVertex( edgeSet.StepVerticesA[iStep], f1 );
				var fa2 = FindFaceVertexConnectedToVertex( edgeSet.StepVerticesA[iStep], f2 );

				SetTextureCoord( fa1, uvA );
				SetTextureCoord( fa2, uvA );

				var fb1 = FindFaceVertexConnectedToVertex( edgeSet.StepVerticesB[iStep], f1 );
				var fb2 = FindFaceVertexConnectedToVertex( edgeSet.StepVerticesB[iStep], f2 );

				SetTextureCoord( fb1, uvB );
				SetTextureCoord( fb2, uvB );
			}

			var lastFace = FindFaceConnectingEdges(
				edgeSet.StepEdges[numSteps - 1],
				edgeSet.StepEdges[numSteps]
			);

			var lastA = FindFaceVertexConnectedToVertex( edgeSet.StepVerticesA[numSteps], lastFace );
			var lastB = FindFaceVertexConnectedToVertex( edgeSet.StepVerticesB[numSteps], lastFace );

			SetTextureCoord( lastA, fromUvA + offsetA );
			SetTextureCoord( lastB, fromUvB + offsetB );
		}
	}

	static float SnapFraction( float target, float value )
	{
		float targetFrac = MathF.Abs( target - (int)target );
		float snapped;

		if ( value >= 0f )
		{
			snapped = (int)value + targetFrac;
			if ( snapped < value )
				snapped += 1f;
		}
		else
		{
			snapped = (int)value - targetFrac;
			if ( snapped > value )
				snapped -= 1f;
		}

		return snapped;
	}

	static Vector2 SnapUVCoord( Vector2 target, Vector2 coord )
	{
		return new Vector2(
			SnapFraction( target.x, coord.x ),
			SnapFraction( target.y, coord.y )
		);
	}

	float ComputeBridgeUVDelta( List<BridgeEdgeSet> edgeSets )
	{
		int numEdges = edgeSets.Count;
		int numSteps = edgeSets[0].StepEdges.Length - 1;

		float sumUVDensity = 0f;
		float sumEdgeLengths = 0f;

		for ( int iEdge = 0; iEdge < numEdges; iEdge++ )
		{
			var edgeSet = edgeSets[iEdge];

			float lengthA = 0f;
			float lengthB = 0f;

			for ( int iStep = 0; iStep < numSteps; iStep++ )
			{
				lengthA += edgeSet.VertexPositionsA[iStep]
					.Distance( edgeSet.VertexPositionsA[iStep + 1] );

				lengthB += edgeSet.VertexPositionsB[iStep]
					.Distance( edgeSet.VertexPositionsB[iStep + 1] );
			}

			sumEdgeLengths += lengthA + lengthB;

			var posA = GetVertexPosition( edgeSet.FromVertexA );
			var posB = GetVertexPosition( edgeSet.FromVertexB );

			float edgeLength = posA.Distance( posB );

			var uvA = GetTextureCoord( edgeSet.FromFaceVertexA );
			var uvB = GetTextureCoord( edgeSet.FromFaceVertexB );

			var uvDelta = uvB - uvA;

			sumUVDensity += uvDelta.Length / edgeLength;
		}

		float avgEdgeLength = sumEdgeLengths / (numEdges * 2f);
		float avgUVDensity = sumUVDensity / numEdges;

		return avgUVDensity * avgEdgeLength;
	}

	void AssignBridgeInterpolatedPositions( List<BridgeEdgeSet> edgeSets )
	{
		int numEdges = edgeSets.Count;
		int numSteps = edgeSets[0].StepEdges.Length - 1;

		for ( int iEdge = 0; iEdge < numEdges; ++iEdge )
		{
			var edgeSet = edgeSets[iEdge];

			for ( int iStep = 0; iStep < numSteps; ++iStep )
			{
				SetVertexPosition( edgeSet.StepVerticesA[iStep], edgeSet.VertexPositionsA[iStep] );
				SetVertexPosition( edgeSet.StepVerticesB[iStep], edgeSet.VertexPositionsB[iStep] );
			}
		}
	}

	bool MergeBridgeEdges( IReadOnlyList<HalfEdgeHandle> from, IReadOnlyList<HalfEdgeHandle> to, float factor, List<HalfEdgeHandle> seam )
	{
		var loop = Topology.ClassifyEdgeListConnectivity( from, from.Count, out _ ) == ComponentConnectivityType.Loop;
		if ( (loop && from.Count < 3) || loop != (Topology.ClassifyEdgeListConnectivity( to, to.Count, out _ ) == ComponentConnectivityType.Loop) )
			return false;

		// Welding the last two vertices of a loop also joins the closing edge.
		int count = loop ? from.Count - 1 : from.Count;
		for ( int i = 0; i < count; ++i )
		{
			if ( !MergeEdges( from[i], to[i], factor, out var edge ) || !edge.IsValid )
				return false;

			seam.Add( edge );
		}

		if ( loop )
		{
			// Both original closing edges have been consumed. Find their replacement
			// between the free ends of the newly welded chain.
			static VertexHandle End( HalfEdgeHandle edge, HalfEdgeHandle neighbor ) =>
				edge.Vertex == neighbor.Vertex || edge.Vertex == neighbor.OppositeEdge.Vertex
					? edge.OppositeEdge.Vertex : edge.Vertex;

			var closing = FindEdgeConnectingVertices( End( seam[0], seam[1] ), End( seam[^1], seam[^2] ) );
			if ( !closing.IsValid || IsEdgeOpen( closing ) )
				return false;

			seam.Add( closing );
		}

		return true;
	}

	bool GenerateBridgeTopology( List<BridgeEdgeSet> edgeSets )
	{
		var currentEdges = new List<HalfEdgeHandle>( edgeSets.Count );

		int numEdges = edgeSets.Count;
		int numSteps = edgeSets[0].StepEdges.Length - 1;

		for ( int iEdge = 0; iEdge < numEdges; ++iEdge )
		{
			currentEdges.Add( edgeSets[iEdge].FromEdge );
		}

		for ( int iStep = 1; iStep < numSteps; ++iStep )
		{
			if ( !ExtendEdges( currentEdges, out var newEdges, out var originalEdges ) )
				return false;

			for ( int iEdge = 0; iEdge < numEdges; ++iEdge )
			{
				int index = originalEdges.IndexOf( currentEdges[iEdge] );
				Assert.True( index >= 0 && index < numEdges );
				if ( index < 0 || index >= numEdges )
					return false;

				currentEdges[iEdge] = newEdges[index];

				GetVerticesConnectedToEdge( currentEdges[iEdge], FaceHandle.Invalid, out var hVertexA, out var hVertexB );

				edgeSets[iEdge].StepVerticesA[iStep] = hVertexA;
				edgeSets[iEdge].StepVerticesB[iStep] = hVertexB;
				edgeSets[iEdge].StepEdges[iStep] = currentEdges[iEdge];
			}
		}

		for ( int iEdge = 0; iEdge < numEdges; ++iEdge )
		{
			if ( !BridgeEdges( currentEdges[iEdge], edgeSets[iEdge].ToEdge, out _ ) )
				return false;
		}

		return true;
	}

	void BuildBridgeEdgeSets( IReadOnlyList<HalfEdgeHandle> fromEdges, IReadOnlyList<HalfEdgeHandle> toEdges, BridgeInterpolationParameters parameters, List<BridgeEdgeSet> edgeSets )
	{
		int numEdges = fromEdges.Count;

		edgeSets.Clear();
		for ( int i = 0; i < numEdges; i++ )
			edgeSets.Add( new BridgeEdgeSet() );

		var paths = new Dictionary<(VertexHandle, VertexHandle), Vector3[]>( numEdges + 1 );
		int steps = parameters.NumSteps;
		var smoothness = parameters.Interpolation == BridgeInterpolationMode.Linear || steps == 1 ? 0 : parameters.Smoothness;
		Vector3 fromDelta = default, toDelta = default;
		Dictionary<VertexHandle, Vector3> extensions = null;

		bool perEdge = smoothness > 0 && parameters.Interpolation is null;
		Vector3 fromNormal = default, fromCenter = default, toNormal = default, toCenter = default;
		bool fromLoop = perEdge && ComputeNormalForOpenEdgeLoop( fromEdges, out fromNormal, out fromCenter );
		bool toLoop = perEdge && ComputeNormalForOpenEdgeLoop( toEdges, out toNormal, out toCenter );
		if ( smoothness > 0 && !perEdge )
		{
			var from = ComputeBridgeBasis( fromEdges, toEdges );
			var to = ComputeBridgeBasis( toEdges, fromEdges );
			fromDelta = from.Normal * parameters.FromDeltaN + from.Tangent * parameters.FromDeltaT;
			toDelta = to.Normal * parameters.ToDeltaN + to.Tangent * parameters.ToDeltaT;
		}

		for ( int iEdge = 0; iEdge < numEdges; iEdge++ )
		{
			var edgeSet = edgeSets[iEdge];

			edgeSet.FromEdge = fromEdges[iEdge];

			GetVerticesConnectedToEdge( edgeSet.FromEdge, FaceHandle.Invalid, out edgeSet.FromVertexA, out edgeSet.FromVertexB );
			edgeSet.FromFace = Topology.GetFaceConnectedToFullEdge( edgeSet.FromEdge );
			edgeSet.FromFaceVertexA = FindFaceVertexConnectedToVertex( edgeSet.FromVertexA, edgeSet.FromFace );
			edgeSet.FromFaceVertexB = FindFaceVertexConnectedToVertex( edgeSet.FromVertexB, edgeSet.FromFace );

			edgeSet.ToEdge = toEdges[iEdge];

			GetVerticesConnectedToEdge( edgeSet.ToEdge, FaceHandle.Invalid, out edgeSet.ToVertexB, out edgeSet.ToVertexA );
			edgeSet.ToFace = Topology.GetFaceConnectedToFullEdge( edgeSet.ToEdge );
			edgeSet.ToFaceVertexA = FindFaceVertexConnectedToVertex( edgeSet.ToVertexA, edgeSet.ToFace );
			edgeSet.ToFaceVertexB = FindFaceVertexConnectedToVertex( edgeSet.ToVertexB, edgeSet.ToFace );

			edgeSet.StepVerticesA = new VertexHandle[steps + 1];
			edgeSet.StepVerticesB = new VertexHandle[steps + 1];
			edgeSet.StepEdges = new HalfEdgeHandle[steps + 1];

			if ( perEdge )
			{
				var a = fromLoop ? fromCenter : GetEdgeLine( edgeSet.FromEdge ).Center;
				var b = toLoop ? toCenter : GetEdgeLine( edgeSet.ToEdge ).Center;
				var from = BridgeBasis( a, b, fromLoop ? fromNormal : ComputeOpenEdgeExtendDirection( edgeSet.FromEdge ) );
				var to = BridgeBasis( b, a, toLoop ? toNormal : ComputeOpenEdgeExtendDirection( edgeSet.ToEdge ) );
				fromDelta = from.Normal * parameters.FromDeltaN + from.Tangent * parameters.FromDeltaT;
				toDelta = to.Normal * parameters.ToDeltaN + to.Tangent * parameters.ToDeltaT;
			}

			edgeSet.VertexPositionsA = GetPath( edgeSet.FromVertexA, edgeSet.ToVertexA );
			edgeSet.VertexPositionsB = GetPath( edgeSet.FromVertexB, edgeSet.ToVertexB );

			edgeSet.StepVerticesA[0] = edgeSet.FromVertexA;
			edgeSet.StepVerticesB[0] = edgeSet.FromVertexB;
			edgeSet.StepEdges[0] = edgeSet.FromEdge;

			edgeSet.StepVerticesA[steps] = edgeSet.ToVertexA;
			edgeSet.StepVerticesB[steps] = edgeSet.ToVertexB;
			edgeSet.StepEdges[steps] = edgeSet.ToEdge;
		}

		// Each path is shared by adjacent quads. Scale each interior ring about its own center
		// before UV generation so the texture density follows the shaped bridge.
		if ( parameters.ProfileFactor != 0 )
		{
			for ( int i = 1; i < steps; ++i )
			{
				var center = Vector3.Zero;
				foreach ( var path in paths.Values ) center += path[i];
				center /= paths.Count;

				float weight = BridgeProfile( parameters.ProfileShape, (float)i / steps ) * parameters.ProfileFactor;
				foreach ( var path in paths.Values )
					path[i] += (path[i] - center) * weight;
			}
		}

		Vector3[] GetPath( VertexHandle from, VertexHandle to )
		{
			if ( paths.TryGetValue( (from, to), out var points ) && !perEdge )
				return points;

			var start = GetVertexPosition( from );
			var end = GetVertexPosition( to );
			var distance = start.Distance( end );
			var a = fromDelta;
			var b = toDelta;
			if ( smoothness > 0 && parameters.Interpolation == BridgeInterpolationMode.BlendSurface )
			{
				a = SurfaceTangent( from, a );
				b = SurfaceTangent( to, b );
			}

			points ??= paths[(from, to)] = new Vector3[steps + 1];
			points[0] = start;
			points[steps] = end;
			for ( int i = 1; i < steps; ++i )
			{
				float t = (float)i / steps;
				points[i] = Vector3.Lerp( start, end, t );
				if ( smoothness > 0 )
				{
					var curved = Vector3.CubicBezier( start, end, start + a * distance, end + b * distance, t );
					points[i] = Vector3.Lerp( points[i], curved, smoothness );
				}
			}

			return points;
		}
		Vector3 SurfaceTangent( VertexHandle vertex, Vector3 delta )
		{
			var normal = ComputeAverageVertexNormal( vertex );
			var projected = delta - normal * Vector3.Dot( normal, delta );
			if ( projected.LengthSquared > delta.LengthSquared * 1e-8f )
				return projected.Normal * delta.Length;

			// A handle perpendicular to a flat rim has no projection. Continue the
			// adjacent faces into the opening, averaging both edges at corners.
			if ( extensions is null )
			{
				extensions = new();
				AddExtensions( fromEdges );
				AddExtensions( toEdges );
			}

			return extensions[vertex].Normal * delta.Length;
		}

		void AddExtensions( IReadOnlyList<HalfEdgeHandle> boundary )
		{
			foreach ( var edge in boundary )
			{
				GetVerticesConnectedToEdge( edge, out var a, out var b );
				var direction = ComputeOpenEdgeExtendDirection( edge );
				extensions[a] = extensions.GetValueOrDefault( a ) + direction;
				extensions[b] = extensions.GetValueOrDefault( b ) + direction;
			}
		}
	}

	static float BridgeProfile( BridgeProfileShape shape, float t )
	{
		float x = 1 - MathF.Abs( 2 * t - 1 );
		return shape switch
		{
			BridgeProfileShape.Smooth => x * x * (3 - 2 * x),
			BridgeProfileShape.Sphere => MathF.Sqrt( x * (2 - x) ),
			BridgeProfileShape.Root => MathF.Sqrt( x ),
			BridgeProfileShape.InverseSquare => x * (2 - x),
			BridgeProfileShape.Sharp => x * x,
			_ => x
		};
	}

	Vector3 GetBridgeCenter( IReadOnlyList<HalfEdgeHandle> edges )
	{
		var sum = Vector3.Zero;
		foreach ( var edge in edges )
		{
			GetEdgeVertexPositions( edge, out var a, out var b );
			sum += a + b;
		}
		return sum / (2 * edges.Count);
	}

	/// <summary>
	/// Local frame shared by the bridge handles and the interpolated paths. Open chains
	/// have no loop normal, so use the direction across the gap perpendicular to the edge.
	/// Returns a zero frame if either boundary is missing or empty.
	/// </summary>
	public (Vector3 Position, Vector3 Normal, Vector3 Tangent) ComputeBridgeBasis( IReadOnlyList<HalfEdgeHandle> edges, IReadOnlyList<HalfEdgeHandle> opposite )
	{
		if ( edges is not { Count: > 0 } || opposite is not { Count: > 0 } )
			return default;

		var center = GetBridgeCenter( edges );
		var target = GetBridgeCenter( opposite );
		if ( !ComputeNormalForOpenEdgeLoop( edges, out var normal, out _ ) )
		{
			var middle = edges[edges.Count / 2];
			GetEdgeVertexPositions( middle, out var a, out var b );
			var axis = (b - a).Normal;
			var gap = target - center;
			var across = gap - axis * Vector3.Dot( axis, gap );

			// Collinear chains have no direction across the gap. Use the face plane
			// to give the handle a usable direction perpendicular to the edge.
			normal = across.LengthSquared <= gap.LengthSquared * 1e-8f
				? ComputeOpenEdgeExtendDirection( middle )
				: across.Normal;
		}

		return BridgeBasis( center, target, normal );
	}

	static (Vector3 Position, Vector3 Normal, Vector3 Tangent) BridgeBasis( Vector3 center, Vector3 target, Vector3 normal )
	{
		var gap = target - center;
		if ( Vector3.Dot( normal, gap ) < -0.01f )
			normal = -normal;

		var tangent = Vector3.Zero;
		if ( MathF.Abs( Vector3.Dot( gap.Normal, normal ) ) <= 0.999f )
			tangent = Vector3.Cross( Vector3.Cross( gap, normal ), normal ).Normal;

		return (center, normal, tangent);
	}

	public Vector3 ComputeOpenEdgeExtendDirection( HalfEdgeHandle edge )
	{
		var face = Topology.GetFaceConnectedToFullEdge( edge );

		GetVerticesConnectedToEdge( edge, face, out var vA, out var vB );
		GetFacePlane( face, Transform.Zero, out var plane );

		var posA = GetVertexPosition( vA );
		var posB = GetVertexPosition( vB );

		var edgeDir = (posA - posB).Normal;

		var extendDir = Vector3.Cross( plane.Normal, edgeDir );

		return extendDir;
	}

	public bool ComputeNormalForOpenEdgeLoop( IReadOnlyList<HalfEdgeHandle> edges, out Vector3 outNormal, out Vector3 outMidPoint )
	{
		return ComputeNormalForOpenEdgeLoop( edges, Transform.Zero, out outNormal, out outMidPoint );
	}

	public bool ComputeNormalForOpenEdgeLoop( IReadOnlyList<HalfEdgeHandle> edges, Transform transform, out Vector3 outNormal, out Vector3 outMidPoint )
	{
		outNormal = Vector3.Zero;
		outMidPoint = Vector3.Zero;

		int numEdges = edges.Count;
		if ( numEdges < 2 )
			return false;

		for ( int i = 0; i < numEdges; i++ )
		{
			if ( !Topology.IsFullEdgeOpen( edges[i] ) )
				return false;
		}

		var connectivity = Topology.ClassifyEdgeListConnectivity( edges, edges.Count, out _ );
		if ( connectivity != ComponentConnectivityType.Loop )
			return false;

		Topology.GetVerticesConnectedToFullEdge( edges[0], out var hVertexA, out _ );

		var hStart = FindFaceVertexConnectedToVertex( hVertexA, FaceHandle.Invalid );
		var hEnd = hStart;

		int numVertices = 0;
		var hCurrent = hStart;
		do
		{
			numVertices++;
			hCurrent = GetNextVertexInFace( hCurrent );
		}
		while ( hCurrent != hEnd );

		var positions = new Vector3[numVertices];
		Vector3 sum = Vector3.Zero;

		hCurrent = hStart;
		int index = 0;

		do
		{
			GetVertexPosition( GetVertexConnectedToFaceVertex( hCurrent ), transform, out var pos );
			positions[index++] = pos;
			sum += pos;

			hCurrent = GetNextVertexInFace( hCurrent );
		}
		while ( hCurrent != hEnd );

		outMidPoint = sum / numVertices;

		PlaneEquation( positions, out outNormal, out _ );

		return true;
	}

	public bool BridgeEdges( IReadOnlyList<HalfEdgeHandle> edgesA, IReadOnlyList<HalfEdgeHandle> edgesB )
	{
		if ( edgesA.Count != edgesB.Count )
			return false;

		if ( !CorrelateOpenEdges( edgesA, edgesB, out var orderedA, out var orderedB ) )
			return false;

		int n = edgesA.Count;

		for ( int i = 0; i < n; i++ )
		{
			BridgeEdges( orderedA[i], orderedB[i], out _ );
		}

		return true;
	}

	/// <summary>
	/// Connect the specified edges by adding a vertex to their mid point of each edge and then 
	/// connecting the vertices.
	/// </summary>
	public bool ConnectEdges( IReadOnlyList<HalfEdgeHandle> edges, out List<HalfEdgeHandle> newEdges )
	{
		using var edit = BeginSubdivisionEdit();
		newEdges = null;

		if ( edges is null || edges.Count < 2 )
			return false;

		var nNumEdges = edges.Count;
		var edgesToCut = new List<HalfEdgeHandle>( nNumEdges );
		var vertices = new List<VertexHandle>( nNumEdges );

		// First build a list of the edges that should be cut, skip any which do not share a face with 
		// any of the other edges. This prevents adding new vertices that will not be used in a new edge.
		for ( int iEdge = 0; iEdge < nNumEdges; ++iEdge )
		{
			for ( int jEdge = 0; jEdge < nNumEdges; ++jEdge )
			{
				if ( jEdge == iEdge )
					continue;

				var hSharedFace = Topology.FindFaceConnectingFullEdges( edges[iEdge], edges[jEdge] );
				if ( hSharedFace.IsValid )
				{
					edgesToCut.Add( edges[iEdge] );
					break;
				}
			}
		}

		// Add the vertices to the edges
		int nNumEdgesToCut = edgesToCut.Count;
		for ( int iEdge = 0; iEdge < nNumEdgesToCut; ++iEdge )
		{
			Topology.GetVerticesConnectedToHalfEdge( edgesToCut[iEdge], out var hVertexA, out var hVertexB );

			AddVertexToEdge( hVertexA, hVertexB, 0.5f, out var hNewVertex );
			if ( hNewVertex.IsValid )
				vertices.Add( hNewVertex );
		}

		// Connect all of the vertices that were added
		return ConnectVertices( vertices, out newEdges );
	}

	public bool AddVertexToEdge( VertexHandle hVertexA, VertexHandle hVertexB, float flParam, out VertexHandle pOutNewVertex )
	{
		var edge = Topology.FindHalfEdgeConnectingVertices( hVertexA, hVertexB );
		using var edit = BeginSubdivisionEdit();
		_subdivisionEdit?.Capture( edge.Face );
		_subdivisionEdit?.Capture( edge.OppositeEdge.Face );
		return SplitEdge( edge, flParam, out pOutNewVertex );
	}

	bool SplitEdge( HalfEdgeHandle hEdge, float flParam, out VertexHandle pOutNewVertex )
	{
		pOutNewVertex = VertexHandle.Invalid;
		if ( !hEdge.IsValid ) return false;
		var hVertexA = hEdge.OppositeEdge.Vertex;
		var hVertexB = hEdge.Vertex;
		var hPrevEdge = Topology.FindPreviousEdgeInFaceLoop( hEdge );
		var hOpposite = Topology.GetOppositeHalfEdge( hEdge );
		var hOppositePrev = Topology.FindPreviousEdgeInFaceLoop( hOpposite );

		// Add the new vertex to the edge, this will result in the edge being split into two edges.
		if ( !Topology.AddVertexToEdge( hEdge, out var hNewVertex ) )
			return false;

		// Interpolate the values of the vertices to compute the value of the new vertex
		InterpolateVertexData( hNewVertex, hVertexA, hVertexB, flParam );

		// Interpolate the value of the face vertices connected to each face to compute the value of the
		// new face vertex on each side of the edge.
		var hEdgeAToNew = Topology.FindHalfEdgeConnectingVertices( hVertexA, hNewVertex );
		var hEdgeNewToB = Topology.FindHalfEdgeConnectingVertices( hNewVertex, hVertexB );
		InterpolateFaceVertexData( hEdgeAToNew, hPrevEdge, hEdgeNewToB, flParam );

		var hEdgeBToNew = Topology.FindHalfEdgeConnectingVertices( hVertexB, hNewVertex );
		var hEdgeNewToA = Topology.FindHalfEdgeConnectingVertices( hNewVertex, hVertexA );
		InterpolateFaceVertexData( hEdgeBToNew, hEdgeNewToA, hOppositePrev, flParam );

		pOutNewVertex = hNewVertex;

		IsDirty = true;

		return true;
	}

	public bool AddVertexToEdgeAndUpdateTable( VertexHandle hVertexA, VertexHandle hVertexB, float flParam, out VertexHandle pNewVertex, SortedSet<HalfEdgeHandle> pEdgeTable )
	{
		pNewVertex = VertexHandle.Invalid;

		bool bOriginalEdgeInTable = false;
		var hOriginalEdge = HalfEdgeHandle.Invalid;

		if ( pEdgeTable is not null )
		{
			var hEdge = FindEdgeConnectingVertices( hVertexA, hVertexB );
			if ( pEdgeTable.Contains( hEdge ) )
			{
				bOriginalEdgeInTable = true;
			}
		}

		if ( AddVertexToEdge( hVertexA, hVertexB, flParam, out var hNewVertex ) )
		{
			if ( bOriginalEdgeInTable )
			{
				Topology.GetFullEdgesConnectedToVertex( hNewVertex, out var connectedEdges );
				if ( connectedEdges.Count == 2 )
				{
					pEdgeTable.Remove( hOriginalEdge );
					pEdgeTable.Add( connectedEdges[0] );
					pEdgeTable.Add( connectedEdges[1] );
				}
			}

			pNewVertex = hNewVertex;

			return true;
		}

		return false;
	}

	public bool RemoveVertex( VertexHandle hVertex, bool removeFreeVerts )
	{
		using var edit = BeginSubdivisionEdit();
		_subdivisionEdit?.Capture( hVertex );
		if ( !Topology.RemoveVertex( hVertex, removeFreeVerts ) )
			return false;

		IsDirty = true;
		return true;
	}

	private bool AddVertexToEdgeAtDistance( VertexHandle hVertexA, VertexHandle hVertexB, float distance, float maxParam, out VertexHandle newVertex )
	{
		var edgeLength = GetVertexPosition( hVertexA ).Distance( GetVertexPosition( hVertexB ) );
		var param = maxParam;
		if ( edgeLength > 0.000001f )
		{
			param = MathF.Min( distance / edgeLength, maxParam );
		}

		if ( param >= 1.0f )
		{
			newVertex = hVertexB;
			return true;
		}

		param = 1.0f - param;
		return AddVertexToEdge( hVertexB, hVertexA, param, out newVertex );
	}

	private bool BevelVertex( VertexHandle hVertex, bool replaceVertexWithFace, float distance, out VertexHandle[] hNewVertices, out FaceHandle hNewFace )
	{
		using var edit = BeginSubdivisionEdit();
		Topology.GetVerticesConnectedToVertexByEdge( hVertex, out var connectedVertices );
		var nNumVertices = connectedVertices.Count;

		hNewVertices = new VertexHandle[nNumVertices];
		var connectedFaces = new FaceHandle[nNumVertices];

		for ( var iVertex = 0; iVertex < nNumVertices; ++iVertex )
		{
			var hHalfEdge = Topology.FindHalfEdgeConnectingVertices( hVertex, connectedVertices[iVertex] );
			connectedFaces[iVertex] = Topology.GetFaceConnectedToHalfEdge( hHalfEdge );
			AddVertexToEdgeAtDistance( hVertex, connectedVertices[iVertex], distance, 1.0f, out hNewVertices[iVertex] );
		}

		for ( int iVertex = 0, iPrevVertex = nNumVertices - 1; iVertex < nNumVertices; iPrevVertex = iVertex++ )
		{
			AddEdgeToFace( connectedFaces[iVertex], hNewVertices[iVertex], hNewVertices[iPrevVertex], out _ );
		}

		hNewFace = FaceHandle.Invalid;

		if ( replaceVertexWithFace )
		{
			var hVerticesForFace = new VertexHandle[nNumVertices];
			for ( var i = 0; i < nNumVertices; ++i )
			{
				hVerticesForFace[i] = hNewVertices[nNumVertices - 1 - i];
			}

			RemoveVertex( hVertex, true );
			hNewFace = AddFace( hVerticesForFace );
		}

		IsDirty = true;

		return true;
	}

	public bool BevelVertices( IReadOnlyList<VertexHandle> vertices, float distance, out List<VertexHandle> newVertices )
		=> BevelVertices( vertices, distance, 1, 0, out newVertices );

	/// <summary>Bevel vertices, optionally rounding two-edge corners along their face.</summary>
	public bool BevelVertices( IReadOnlyList<VertexHandle> vertices, float distance, int segments, float shape, out List<VertexHandle> newVertices )
	{
		using var edit = BeginSubdivisionEdit();
		var numVertices = vertices.Count;
		newVertices = new List<VertexHandle>( numVertices * 8 );

		var success = true;

		for ( var i = 0; i < numVertices; ++i )
		{
			var corner = GetVertexPosition( vertices[i] );
			if ( BevelVertex( vertices[i], true, distance, out var cuts, out _ ) )
			{
				newVertices.AddRange( cuts );
				if ( cuts.Length == 2 && segments > 1 )
					RoundCorner( cuts[0], cuts[1], corner, segments, shape.Clamp( 0, 1 ), newVertices );
			}
			else
			{
				success = false;
			}
		}

		Topology.FindFacesConnectedToVertices( newVertices, newVertices.Count, out var connectedFaces, out _ );

		foreach ( var hFace in connectedFaces )
		{
			TextureAlignToGrid( Transform, hFace );
		}

		IsDirty = true;

		return success;
	}

	void RoundCorner( VertexHandle start, VertexHandle end, Vector3 corner, int segments, float shape, List<VertexHandle> created )
	{
		var a = GetVertexPosition( start );
		var b = GetVertexPosition( end );
		// A rational quadratic through the tangent points is circular at full shape.
		var weight = MathF.Sqrt( MathF.Max( 0, (1 - Vector3.Dot( (a - corner).Normal, (b - corner).Normal )) * 0.5f ) );
		for ( int i = 1; i < segments; i++ )
		{
			if ( !AddVertexToEdge( start, end, 1f / (segments - i + 1), out var point ) )
				break;

			var t = (float)i / segments;
			var s = 1 - t;
			var w = 2 * s * t * weight;
			var arc = (a * (s * s) + corner * w + b * (t * t)) / (s * s + w + t * t);
			SetVertexPosition( point, a.LerpTo( b, t ).LerpTo( arc, shape ) );
			created.Add( point );
			start = point;
		}
	}

	private bool ExtrudeVertex( VertexHandle hVertex, float normalOffset, float baseWidth )
	{
		if ( !BevelVertex( hVertex, false, baseWidth, out _, out _ ) )
			return false;

		if ( normalOffset != 0.0f )
		{
			var normal = ComputeAverageVertexNormal( hVertex );
			SetVertexPosition( hVertex, GetVertexPosition( hVertex ) + normal * normalOffset );
		}

		return true;
	}

	private Vector3 ComputeAverageVertexNormal( VertexHandle hVertex )
	{
		GetFacesConnectedToVertex( hVertex, out var faces );

		var normal = Vector3.Zero;
		foreach ( var hFace in faces )
		{
			ComputeFaceNormal( hFace, out var faceNormal );
			normal += faceNormal;
		}

		return normal.Normal;
	}

	public bool ExtendOrExtrudeVertices( IReadOnlyList<VertexHandle> vertices, float offset, float baseWidth,
		out List<VertexHandle> modifiedVertices, out List<VertexHandle> originalVertices, out List<FaceHandle> newFaces )
	{
		modifiedVertices = new List<VertexHandle>();
		originalVertices = new List<VertexHandle>();
		newFaces = new List<FaceHandle>();

		var verticesToExtrude = new List<VertexHandle>();
		var verticesToExtend = new List<VertexHandle>();

		foreach ( var hVertex in vertices )
		{
			GetEdgesConnectedToVertex( hVertex, out var edges );

			var numOpenEdges = 0;
			foreach ( var hEdge in edges )
			{
				if ( IsEdgeOpen( hEdge ) )
					numOpenEdges++;
			}

			if ( numOpenEdges == 2 )
				verticesToExtend.Add( hVertex );
			else
				verticesToExtrude.Add( hVertex );
		}

		if ( verticesToExtend.Count > 0 )
		{
			Topology.ExtendVertices( verticesToExtend, verticesToExtend.Count, out var newVerts, out var origVerts );
			modifiedVertices.AddRange( newVerts );
			originalVertices.AddRange( origVerts );
		}

		if ( verticesToExtrude.Count > 0 )
		{
			foreach ( var hVertex in verticesToExtrude )
			{
				ExtrudeVertex( hVertex, offset, baseWidth );
			}

			modifiedVertices.AddRange( verticesToExtrude );
			originalVertices.AddRange( verticesToExtrude );
		}

		FindFacesConnectedToVertices( modifiedVertices, modifiedVertices.Count, out var faces, out _ );
		newFaces.AddRange( faces );

		IsDirty = true;

		return true;
	}

	private bool ConnectVertices( IReadOnlyList<VertexHandle> pVertices, out List<HalfEdgeHandle> outNewEdges )
	{
		var numVertices = pVertices.Count;
		outNewEdges = new List<HalfEdgeHandle>( numVertices * 2 );
		var connected = false;

		for ( var i = 0; i < numVertices; ++i )
		{
			for ( int j = i + 1; j < numVertices; ++j )
			{
				if ( ConnectVertices( pVertices[i], pVertices[j], out var hNewEdge ) )
				{
					if ( hNewEdge.IsValid )
					{
						outNewEdges.Add( hNewEdge );
						connected = true;
					}
				}
			}
		}

		return connected;
	}

	public bool GetFacesConnectedToVertex( VertexHandle hVertex, out List<FaceHandle> faces )
	{
		return Topology.GetFacesConnectedToVertex( hVertex, out faces );
	}

	public bool GetFacesConnectedToFace( FaceHandle hFace, out List<FaceHandle> faces )
	{
		return Topology.GetFacesConnectedToFace( hFace, out faces );
	}

	public HalfEdgeHandle FindFaceVertexConnectedToVertex( VertexHandle hVertex, FaceHandle hFace )
	{
		return Topology.FindEdgeConnectedToFaceEndingAtVertex( hFace, hVertex );
	}

	public HalfEdgeHandle GetNextVertexInFace( HalfEdgeHandle hFaceVertex )
	{
		return Topology.GetNextEdgeInFaceLoop( hFaceVertex );
	}

	public bool ConnectVertices( VertexHandle hVertexA, VertexHandle hVertexB, out HalfEdgeHandle hNewEdge )
	{
		hNewEdge = HalfEdgeHandle.Invalid;

		Topology.FindFacesSharedByVertices( hVertexA, hVertexB, out var sharedFaces );

		foreach ( var hSharedFace in sharedFaces )
		{
			if ( IsLineBetweenVerticesInsideFace( hSharedFace, hVertexA, hVertexB ) )
			{
				if ( AddEdgeToFace( hSharedFace, hVertexA, hVertexB, out hNewEdge ) )
				{
					IsDirty = true;

					return true;
				}
			}
		}

		return false;
	}

	bool IsLineBetweenVerticesInsideFace( FaceHandle face, VertexHandle a, VertexHandle b )
	{
		if ( a == b ) return false;

		return IsLineBetweenVerticesInsideFace( face, GetVertexPosition( a ), GetVertexPosition( b ) );
	}

	bool IsLineBetweenVerticesInsideFace( FaceHandle face, Vector3 pa, Vector3 pb )
	{
		var v3 = GetFaceVertexPositions( face, Transform.Zero ).ToArray();
		if ( v3.Length < 3 ) return false;

		PlaneEquation( v3, out var n, out _ );

		var u = (MathF.Abs( n.z ) < 0.9f ? Vector3.Up : Vector3.Right).Cross( n ).Normal;
		var v = n.Cross( u );

		var a2 = new Vector2( pa.Dot( u ), pa.Dot( v ) );
		var b2 = new Vector2( pb.Dot( u ), pb.Dot( v ) );

		var poly = new Vector2[v3.Length];
		for ( int i = 0; i < v3.Length; ++i ) poly[i] = new Vector2( v3[i].Dot( u ), v3[i].Dot( v ) );

		static float Cross( Vector2 x, Vector2 y ) => x.x * y.y - x.y * y.x;

		for ( int i = poly.Length - 1, j = 0; j < poly.Length; i = j++ )
		{
			var p = poly[i];
			var q = poly[j];

			var da = b2 - a2;
			var db = q - p;

			var o1 = Cross( da, p - a2 );
			var o2 = Cross( da, q - a2 );
			var o3 = Cross( db, a2 - p );
			var o4 = Cross( db, b2 - p );

			var epsilonA = 0.0001f * da.Length;
			var epsilonB = 0.0001f * db.Length;
			if ( ((o1 > epsilonA && o2 < -epsilonA) || (o1 < -epsilonA && o2 > epsilonA)) &&
				((o3 > epsilonB && o4 < -epsilonB) || (o3 < -epsilonB && o4 > epsilonB)) )
				return false;
		}

		var m = (a2 + b2) * 0.5f;
		var inside = false;
		for ( int i = poly.Length - 1, j = 0; j < poly.Length; i = j++ )
		{
			if ( ((poly[i].y > m.y) != (poly[j].y > m.y)) &&
				 (m.x < (poly[j].x - poly[i].x) * (m.y - poly[i].y) /
				 (poly[j].y - poly[i].y + 1e-20f) + poly[i].x) )
			{
				inside = !inside;
			}
		}

		return inside;
	}

	private bool AddEdgeToFace( FaceHandle hFace, VertexHandle hVertexA, VertexHandle hVertexB, out HalfEdgeHandle pOutNewEdge )
	{
		pOutNewEdge = HalfEdgeHandle.Invalid;

		if ( !ResolveFaceVerticesForNewEdge( hFace, hVertexA, hVertexB, out var hFaceVertexA, out var hFaceVertexB ) )
			return false;

		return AddEdgeToFace( hFaceVertexA, hFaceVertexB, out pOutNewEdge );
	}

	private bool AddEdgeToFace( HalfEdgeHandle hFaceVertexA, HalfEdgeHandle hFaceVertexB, out HalfEdgeHandle pOutNewEdge )
	{
		using var edit = BeginSubdivisionEdit();
		var hFace = hFaceVertexA.Face;
		_subdivisionEdit?.Capture( hFace );
		if ( !Topology.AddEdgeToFace( hFaceVertexA, hFaceVertexB, out pOutNewEdge ) )
			return false;
		_subdivisionEdit?.Split( hFace, pOutNewEdge );

		IsDirty = true;
		return true;
	}

	/// <summary>
	/// Find the two incoming half edges of the face that a new edge between these vertices would be
	/// spliced into.
	/// </summary>
	private bool ResolveFaceVerticesForNewEdge( FaceHandle hFace, VertexHandle hVertexA, VertexHandle hVertexB, out HalfEdgeHandle hFaceVertexA, out HalfEdgeHandle hFaceVertexB )
	{
		hFaceVertexA = HalfEdgeHandle.Invalid;
		hFaceVertexB = HalfEdgeHandle.Invalid;

		if ( !hVertexA.IsValid || !hVertexB.IsValid )
			return false;

		// Must be two different vertices
		if ( hVertexA == hVertexB )
			return false;

		hFaceVertexA = Topology.FindEdgeConnectedToFaceEndingAtVertex( hFace, hVertexA );
		hFaceVertexB = Topology.FindEdgeConnectedToFaceEndingAtVertex( hFace, hVertexB );

		// If either of the vertices is internal the edge must be connected in the correct winding 
		// order, use the vertex which is not internal to determine the correct winding order.
		var hExternalVertex = VertexHandle.Invalid;
		var hInternalVertex = VertexHandle.Invalid;

		if ( Topology.IsVertexInternal( hVertexA ) )
		{
			// Cannot connect two internal vertices
			if ( Topology.IsVertexInternal( hVertexB ) )
				return false;

			hInternalVertex = hVertexA;
			hExternalVertex = hVertexB;
		}
		else if ( Topology.IsVertexInternal( hVertexB ) )
		{
			hInternalVertex = hVertexB;
			hExternalVertex = hVertexA;
		}

		// If there is a position stream use the direction of the edge to disambiguate
		// which of the incoming half edge to internal vertex is the best one to use.
		if ( hInternalVertex.IsValid && hExternalVertex.IsValid )
		{
			// Compute the direction of the new edge to be added, going from the internal vertex to the external
			var vExternalPos = GetVertexPosition( hExternalVertex );
			var vInternalPos = GetVertexPosition( hInternalVertex );
			var vNewEdgeDir = (vExternalPos - vInternalPos).Normal;

			// Compute the normal of the face
			ComputeFaceNormal( hFace, out var vFaceNormal );

			// Determine which of the edges terminating at the internal edge should be used by finding 
			// the direction perpendicular to each edge that points into the face and comparing the 
			// direction of the new edge to the vector pointing into the face.
			float flBestDot = float.MinValue;
			var hBestInternalFaceVertex = HalfEdgeHandle.Invalid;

			Topology.GetIncomingHalfEdgesConnectedToVertex( hInternalVertex, out var incomingEdges );

			var nNumIncomingEdges = incomingEdges.Count;
			for ( var iEdge = 0; iEdge < nNumIncomingEdges; ++iEdge )
			{
				var hIncomingEdge = incomingEdges[iEdge];
				if ( Topology.GetFaceConnectedToHalfEdge( hIncomingEdge ) == hFace )
				{
					var hPreviousFaceVertex = Topology.FindPreviousEdgeInFaceLoop( hIncomingEdge );
					var hPreviousVertex = Topology.GetEndVertexConnectedToEdge( hPreviousFaceVertex );
					var vPreviousPos = GetVertexPosition( hPreviousVertex );

					// Compute the direction of the internal edge
					var vInternalEdgeDir = (vInternalPos - vPreviousPos).Normal;

					// Compute the direction pointing into the face
					var vInteriorDir = vFaceNormal.Cross( vInternalEdgeDir );

					// Is the new edge direction closer to the interior direction
					// of this edge than any of the previous edges?
					float flDot = vInteriorDir.Dot( vNewEdgeDir );
					if ( flDot > flBestDot )
					{
						hBestInternalFaceVertex = hIncomingEdge;
						flBestDot = flDot;
					}
				}
			}

			Assert.True( hBestInternalFaceVertex.IsValid );
			if ( hBestInternalFaceVertex.IsValid )
			{
				if ( hInternalVertex == hVertexA )
				{
					hFaceVertexA = hBestInternalFaceVertex;
				}
				else
				{
					hFaceVertexB = hBestInternalFaceVertex;
				}
			}
		}

		return true;
	}

	private bool FindOpenEdgeLoop( HalfEdgeHandle hEdge, out List<HalfEdgeHandle> pOutEdgeList )
	{
		pOutEdgeList = new List<HalfEdgeHandle>();
		var hStartHalfEdge = Topology.GetHalfEdgeForFaceEdge( FaceHandle.Invalid, hEdge );
		if ( hStartHalfEdge == HalfEdgeHandle.Invalid )
			return false;

		// Count the number of edges in the loop
		int nNumEdgesInLoop = 0;
		var hCurrentEdge = hStartHalfEdge;
		do
		{
			++nNumEdgesInLoop;
			hCurrentEdge = Topology.GetNextEdgeInFaceLoop( hCurrentEdge );
		}
		while ( hCurrentEdge != hStartHalfEdge );

		// Allocate the space in the provided list
		pOutEdgeList.EnsureCapacity( pOutEdgeList.Count + nNumEdgesInLoop );

		// Add the edges to the list
		hCurrentEdge = hStartHalfEdge;
		do
		{
			pOutEdgeList.Add( Topology.GetFullEdgeForHalfEdge( hCurrentEdge ) );
			hCurrentEdge = Topology.GetNextEdgeInFaceLoop( hCurrentEdge );
		}
		while ( hCurrentEdge != hStartHalfEdge );

		return true;
	}

	private FaceHandle FindFaceSharedEdges( IReadOnlyList<HalfEdgeHandle> edgeList )
	{
		int nNumEdges = edgeList.Count;
		if ( nNumEdges < 2 )
			return FaceHandle.Invalid;

		var hFaceSharedFace = Topology.FindFaceConnectingFullEdges( edgeList[0], edgeList[1] );

		for ( int iEdge = 2; iEdge < nNumEdges; ++iEdge )
		{
			if ( Topology.FindFaceConnectingFullEdges( edgeList[0], edgeList[iEdge] ) != hFaceSharedFace )
			{
				hFaceSharedFace = FaceHandle.Invalid;
			}
		}

		return hFaceSharedFace;
	}

	public void FindEdgeLoopForEdges( IReadOnlyList<HalfEdgeHandle> originalEdges, out HalfEdgeHandle[] pOutEdgeLoopEdges )
	{
		var loopEdges = new Dictionary<HalfEdgeHandle, int>( 256 );
		var subSetLoopEdges = new List<HalfEdgeHandle>( 1024 );
		var index = 0;

		// First find the existing loops
		Topology.FindEdgeIslands( originalEdges, out var edgeIslands );

		for ( int iIsland = 0; iIsland < edgeIslands.Count; ++iIsland )
		{
			var edgeIsland = edgeIslands[iIsland];
			if ( Topology.ClassifyEdgeListConnectivity( edgeIsland, edgeIsland.Count, out _ ) == ComponentConnectivityType.Loop )
			{
				for ( int i = 0; i < edgeIsland.Count; ++i )
				{
					if ( !loopEdges.ContainsKey( edgeIsland[i] ) )
						loopEdges.Add( edgeIsland[i], index++ );
				}
			}
		}

		// Look for open edge loops, or general edge loops.
		for ( int iEdge = 0; iEdge < originalEdges.Count; ++iEdge )
		{
			var hEdge = originalEdges[iEdge];

			// Skip any edges that are already in the list of edges used by the loops
			if ( loopEdges.ContainsKey( hEdge ) )
				continue;

			List<HalfEdgeHandle> edgeLoop;

			// First check to see if the edge is open, if so select the loop of open edges it is 
			// connected to, otherwise find the general edge loop to which the edge belongs.
			if ( IsEdgeOpen( hEdge ) )
			{
				FindOpenEdgeLoop( hEdge, out edgeLoop );
			}
			else
			{
				Topology.FindEdgeLoop( hEdge, -1, out edgeLoop );
			}

			if ( edgeLoop.Count > 1 )
			{
				// Find the sub-set of the loop containing the original edges
				if ( FindShortestEdgeLoopSubSetContainingEdges( edgeLoop, originalEdges, out edgeLoop ) == false )
				{
					subSetLoopEdges.AddRange( edgeLoop );
				}

				// Add whatever edge loop was found to the selection
				for ( int i = 0; i < edgeLoop.Count; ++i )
				{
					if ( !loopEdges.ContainsKey( edgeLoop[i] ) )
						loopEdges.Add( edgeLoop[i], index++ );
				}
			}
		}

		// Build a combine list of the original edges and loop edges, if there are any remaining isolated 
		// edge islands where all of the edges share a common face select the loop of that face.
		var allEdges = new List<HalfEdgeHandle>( originalEdges.Count + loopEdges.Count );
		for ( int iEdge = 0; iEdge < originalEdges.Count; ++iEdge )
		{
			if ( !loopEdges.ContainsKey( originalEdges[iEdge] ) )
			{
				allEdges.Add( originalEdges[iEdge] );
			}
		}

		var loopEdgesList = new HalfEdgeHandle[loopEdges.Count];
		foreach ( var edge in loopEdges )
			loopEdgesList[edge.Value] = edge.Key;

		allEdges.AddRange( loopEdgesList );

		Topology.FindEdgeIslands( allEdges, out edgeIslands );

		for ( int iIsland = 0; iIsland < edgeIslands.Count; ++iIsland )
		{
			var edgeIsland = edgeIslands[iIsland];
			int nNumIslandEdges = edgeIsland.Count;
			if ( nNumIslandEdges <= 0 )
				continue;

			// Skip the island if any of its edges are in the loop selection
			bool bEdgeInLoopSelection = false;
			for ( int iEdge = 0; iEdge < nNumIslandEdges; ++iEdge )
			{
				if ( loopEdges.ContainsKey( edgeIsland[iEdge] ) )
				{
					bEdgeInLoopSelection = true;
					break;
				}
			}
			if ( bEdgeInLoopSelection )
				continue;

			var hStartEdge = edgeIsland[0];
			FaceHandle hLoopFace;
			if ( nNumIslandEdges == 1 )
			{
				Topology.GetFacesConnectedToFullEdge( hStartEdge, out var hFaceA, out var hFaceB );

				// Compute the number of edges in each face and select the 
				// edge loop of the face which has more edges.
				int nNumEdgesFaceA = Topology.ComputeNumEdgesInFace( hFaceA );
				int nNumEdgesFaceB = Topology.ComputeNumEdgesInFace( hFaceB );
				hLoopFace = (nNumEdgesFaceA >= nNumEdgesFaceB) ? hFaceA : hFaceB;
			}
			else
			{
				// If all of the edges in the edgeIsland share a 
				// face add the loop of that face to the list.
				hLoopFace = FindFaceSharedEdges( edgeIsland );
			}

			if ( hLoopFace != FaceHandle.Invalid )
			{
				// Get the edges of the face and add them to the loop edges
				Topology.GetFullEdgesConnectedToFace( hLoopFace, out var faceEdgeLoop );

				int nNumFaceEdges = faceEdgeLoop.Count;
				int nStartIndex = faceEdgeLoop.IndexOf( hStartEdge );
				var orderedFaceLoop = new List<HalfEdgeHandle>( nNumFaceEdges );
				for ( int iEdge = nStartIndex; iEdge < nNumFaceEdges; ++iEdge )
				{
					orderedFaceLoop.Add( faceEdgeLoop[iEdge] );
				}
				for ( int iEdge = 0; iEdge < nStartIndex; ++iEdge )
				{
					orderedFaceLoop.Add( faceEdgeLoop[iEdge] );
				}

				// Find the sub-set of the loop containing the original edges
				if ( !FindShortestEdgeLoopSubSetContainingEdges( orderedFaceLoop, originalEdges, out faceEdgeLoop ) )
				{
					subSetLoopEdges.AddRange( faceEdgeLoop );
				}

				for ( int i = 0; i < faceEdgeLoop.Count; ++i )
				{
					if ( !loopEdges.ContainsKey( faceEdgeLoop[i] ) )
						loopEdges.Add( faceEdgeLoop[i], index++ );
				}
			}
		}

		// If there are sub-set loop edges use only those so that loops 
		// are not selected from existing connected edges.
		if ( subSetLoopEdges.Count > 0 )
		{
			int nNumSubsetLoopEdges = subSetLoopEdges.Count;
			loopEdges.Clear();
			index = 0;
			loopEdges.EnsureCapacity( nNumSubsetLoopEdges );
			for ( int iEdge = 0; iEdge < nNumSubsetLoopEdges; ++iEdge )
			{
				if ( !loopEdges.ContainsKey( subSetLoopEdges[iEdge] ) )
					loopEdges.Add( subSetLoopEdges[iEdge], index++ );
			}
		}

		// Build the list of unique edges to be returned from the tree
		pOutEdgeLoopEdges = new HalfEdgeHandle[loopEdges.Count];
		foreach ( var edge in loopEdges )
			pOutEdgeLoopEdges[edge.Value] = edge.Key;
	}

	public void FindEdgeIslands( IReadOnlyList<HalfEdgeHandle> edgeList, out List<List<HalfEdgeHandle>> outEdgeList )
	{
		Topology.FindEdgeIslands( edgeList, out outEdgeList );
	}

	public int FindEdgeRibs( IReadOnlyList<HalfEdgeHandle> edges, out List<List<HalfEdgeHandle>> outLeftRibs, out List<List<HalfEdgeHandle>> outRightRibs )
	{
		var numRibs = Topology.FindEdgeRibs( edges, edges.Count, out var leftRibs, out var rightRibs, out _ );

		outLeftRibs = new List<List<HalfEdgeHandle>>();
		outRightRibs = new List<List<HalfEdgeHandle>>();

		for ( var i = 0; i < numRibs; i++ )
		{
			outLeftRibs.Add( new List<HalfEdgeHandle>() );
			outRightRibs.Add( new List<HalfEdgeHandle>() );
		}

		for ( var ribIndex = 0; ribIndex < numRibs; ++ribIndex )
		{
			var numLeftRibEdges = leftRibs[ribIndex].Count;
			var outLeftRibEdges = outLeftRibs[ribIndex];

			for ( var edgeIndex = 0; edgeIndex < numLeftRibEdges; ++edgeIndex )
			{
				outLeftRibEdges.Add( Topology.GetFullEdgeForHalfEdge( leftRibs[ribIndex][edgeIndex] ) );
			}

			var numRightRibEdges = rightRibs[ribIndex].Count;
			var outRightRibEdges = outRightRibs[ribIndex];

			for ( var edgeIndex = 0; edgeIndex < numRightRibEdges; ++edgeIndex )
			{
				outRightRibEdges.Add( Topology.GetFullEdgeForHalfEdge( rightRibs[ribIndex][edgeIndex] ) );
			}
		}

		return numRibs;
	}

	private bool FindShortestEdgeLoopSubSetContainingEdges( IReadOnlyList<HalfEdgeHandle> edgeLoop, IReadOnlyList<HalfEdgeHandle> originalEdges, out List<HalfEdgeHandle> pOutEdgeLoop )
	{
		var subSetEdgeList = new List<HalfEdgeHandle>();

		// Build a list of the original edges which are in the loop
		var originalEdgesInLoop = new List<HalfEdgeHandle>( Math.Min( edgeLoop.Count, originalEdges.Count ) );
		int nNumOriginalEdges = originalEdges.Count;
		for ( int iEdge = 0; iEdge < nNumOriginalEdges; ++iEdge )
		{
			if ( edgeLoop.Contains( originalEdges[iEdge] ) )
			{
				originalEdgesInLoop.Add( originalEdges[iEdge] );
			}
		}

		// Determine if all original edges in the list are connected or not. If they are all connected 
		// return the entire loop, but if they are disjoint return the smallest section of the loop 
		// which contains all of the original edges.
		var originalEdgesConnectivity = Topology.ClassifyEdgeListConnectivity( originalEdgesInLoop, originalEdgesInLoop.Count, out _ );

		if ( (originalEdgesConnectivity == ComponentConnectivityType.Mixed) ||
			 (originalEdgesConnectivity == ComponentConnectivityType.None) )
		{
			var loopConnectivity = Topology.ClassifyEdgeListConnectivity( edgeLoop, edgeLoop.Count, out _ );

			if ( loopConnectivity == ComponentConnectivityType.List )
			{
				int nFirstEdgeInLoop = -1;
				int nLastEdgeInLoop = 0;
				int nNumEdgesInLoop = edgeLoop.Count;
				for ( int iEdge = 0; iEdge < nNumEdgesInLoop; ++iEdge )
				{
					if ( originalEdgesInLoop.Contains( edgeLoop[iEdge] ) )
					{
						if ( nFirstEdgeInLoop < 0 )
						{
							nFirstEdgeInLoop = iEdge;
						}
						nLastEdgeInLoop = Math.Max( nLastEdgeInLoop, iEdge );
					}
				}

				subSetEdgeList.EnsureCapacity( nLastEdgeInLoop - nFirstEdgeInLoop + 1 );
				for ( int iEdge = nFirstEdgeInLoop; iEdge <= nLastEdgeInLoop; ++iEdge )
				{
					subSetEdgeList.Add( edgeLoop[iEdge] );
				}
			}
			else if ( loopConnectivity == ComponentConnectivityType.Loop )
			{
				int nCurrentGapStart = -1;
				int nCurrentGapEnd = -1;
				int nLargestGapStart = -1;
				int nLargestGapEnd = -1;
				int nLargestGapSize = -1;
				int nNumEdgesInLoop = edgeLoop.Count;
				int nCurrentGapSize;
				for ( int iEdge = 1; iEdge < nNumEdgesInLoop; ++iEdge )
				{
					if ( !originalEdgesInLoop.Contains( edgeLoop[iEdge] ) )
					{
						if ( nCurrentGapStart < 0 )
						{
							nCurrentGapStart = iEdge;
						}
						nCurrentGapEnd = iEdge;
					}
					else if ( nCurrentGapStart >= 0 )
					{
						nCurrentGapSize = (nCurrentGapEnd - nCurrentGapStart) + 1;
						if ( nCurrentGapSize > nLargestGapSize )
						{
							nLargestGapStart = nCurrentGapStart;
							nLargestGapEnd = nCurrentGapEnd;
							nLargestGapSize = nCurrentGapSize;
						}
						nCurrentGapStart = -1;
						nCurrentGapEnd = -1;
					}
				}

				nCurrentGapSize = (nCurrentGapEnd - nCurrentGapStart) + 1;
				if ( nCurrentGapSize > nLargestGapSize )
				{
					nLargestGapStart = nCurrentGapStart;
					nLargestGapEnd = nCurrentGapEnd;
					nLargestGapSize = nCurrentGapSize;
				}

				subSetEdgeList.EnsureCapacity( nNumEdgesInLoop - nLargestGapSize );
				for ( int iEdge = 0; iEdge < nNumEdgesInLoop; ++iEdge )
				{
					if ( (iEdge >= nLargestGapStart) && (iEdge <= nLargestGapEnd) )
						continue;

					subSetEdgeList.Add( edgeLoop[iEdge] );
				}
			}
		}
		else
		{
			pOutEdgeLoop = new List<HalfEdgeHandle>( edgeLoop );

			return true;
		}

		pOutEdgeLoop = subSetEdgeList;

		return false;
	}

	private void InterpolateVertexData( VertexHandle hDstVertex, VertexHandle hVertexA, VertexHandle hVertexB, float param )
	{
		if ( !hDstVertex.IsValid )
			return;

		if ( !hVertexA.IsValid )
			return;

		if ( !hVertexB.IsValid )
			return;

		var a = GetVertexPosition( hVertexA );
		var b = GetVertexPosition( hVertexB );
		SetVertexPosition( hDstVertex, a.LerpTo( b, param ) );
	}

	private void InterpolateFaceVertexData( HalfEdgeHandle hDstFaceVertex, HalfEdgeHandle hFaceVertexA, HalfEdgeHandle hFaceVertexB, float param )
	{
		if ( !hDstFaceVertex.IsValid )
			return;

		if ( !hFaceVertexA.IsValid )
			return;

		if ( !hFaceVertexB.IsValid )
			return;

		TextureCoord[hDstFaceVertex] = TextureCoord[hFaceVertexA].LerpTo( TextureCoord[hFaceVertexB], param );
		Colors[hDstFaceVertex] = Colors[hFaceVertexA].LerpTo( Colors[hFaceVertexB], param );
		Blends[hDstFaceVertex] = Blends[hFaceVertexA].LerpTo( Blends[hFaceVertexB], param );
		if ( SecondaryBlends is not null ) SecondaryBlends[hDstFaceVertex] = SecondaryBlends[hFaceVertexA].LerpTo( SecondaryBlends[hFaceVertexB], param );
	}

	/// <summary>
	/// Get start and end points of an edge
	/// </summary>
	public Line GetEdgeLine( HalfEdgeHandle hEdge )
	{
		if ( !hEdge.IsValid )
			return default;

		GetEdgeVertices( hEdge, out var hVertexA, out var hVertexB );
		var a = Positions[hVertexA];
		var b = Positions[hVertexB];

		return new Line( a, b );
	}

	/// <summary>
	/// Get the two vertices of this half edge
	/// </summary>
	public void GetEdgeVertices( HalfEdgeHandle hEdge, out VertexHandle hVertexA, out VertexHandle hVertexB )
	{
		Topology.GetVerticesConnectedToHalfEdge( hEdge, out hVertexA, out hVertexB );
	}

	/// <summary>
	/// Set the position of a vertex
	/// </summary>
	public void SetVertexPosition( VertexHandle hVertex, Vector3 position )
	{
		if ( !hVertex.IsValid )
			return;

		if ( CornerNormals is not null && hVertex.Edge.IsValid && !Positions[hVertex].Equals( position ) )
		{
			// A geometry edit changes the planes of the incident faces. Recompute their shading.
			var first = hVertex.Edge;
			var outgoing = first;
			do
			{
				if ( outgoing.Face.IsValid ) ClearCornerNormals( outgoing );
				outgoing = outgoing.OppositeEdge.NextEdge;
			} while ( outgoing != first );
		}
		SetVertexPositionPreserveNormals( hVertex, position );
	}

	internal void SetVertexPositionPreserveNormals( VertexHandle hVertex, Vector3 position )
	{
		Positions[hVertex] = position;
		_isDirty = true;
	}

	/// <summary>
	/// Get the position of a vertex
	/// </summary>
	public Vector3 GetVertexPosition( VertexHandle hVertex )
	{
		return Positions[hVertex];
	}

	/// <summary>
	/// Get the position of a vertex
	/// </summary>
	public void GetVertexPosition( VertexHandle hVertex, Transform transform, out Vector3 outPosition )
	{
		outPosition = transform.PointToWorld( GetVertexPosition( hVertex ) );
	}

	/// <summary>
	/// Get the positions of all vertices
	/// </summary>
	public IEnumerable<Vector3> GetVertexPositions()
	{
		foreach ( var hVertex in Topology.VertexHandles )
			yield return Positions[hVertex];
	}

	/// <summary>
	/// Get the positions of all vertices still used by a face that isn't hidden
	/// </summary>
	public IEnumerable<Vector3> GetVisibleVertexPositions()
	{
		foreach ( var hVertex in Topology.VertexHandles )
		{
			if ( IsVertexHidden( hVertex ) )
				continue;

			yield return Positions[hVertex];
		}
	}

	/// <summary>
	/// Set the blend of a vertex
	/// </summary>
	public void SetVertexBlend( HalfEdgeHandle hFaceVertex, Color32 blend )
	{
		if ( !hFaceVertex.IsValid || Blends[hFaceVertex] == blend )
			return;

		Blends[hFaceVertex] = blend;

		if ( !_isDirty ) _dirtyVertexFaces[hFaceVertex.Face] = VertexChange.Corners;
	}

	/// <summary>
	/// Set the additional four material blend channels of a face corner.
	/// </summary>
	internal void SetSecondaryVertexBlend( HalfEdgeHandle corner, Color32 blend )
	{
		if ( !corner.IsValid ) return;
		EnsureSecondaryBlends()[corner] = blend;
		if ( !_isDirty ) _dirtyVertexFaces[corner.Face] = VertexChange.Corners;
	}

	internal Color32 GetSecondaryVertexBlend( HalfEdgeHandle corner ) => corner.IsValid ? SecondaryBlends?[corner] ?? default : default;

	/// <summary>
	/// Set the color of a vertex
	/// </summary>
	public void SetVertexColor( HalfEdgeHandle hFaceVertex, Color32 color )
	{
		if ( !hFaceVertex.IsValid || Colors[hFaceVertex] == color )
			return;

		Colors[hFaceVertex] = color;

		if ( !_isDirty ) _dirtyVertexFaces[hFaceVertex.Face] = VertexChange.Corners;
	}

	/// <summary>
	/// Get the color of a vertex
	/// </summary>
	public Color32 GetVertexColor( HalfEdgeHandle hFaceVertex )
	{
		if ( !hFaceVertex.IsValid )
			return default;

		return Colors[hFaceVertex];
	}

	/// <summary>
	/// Get the blend of a vertex
	/// </summary>
	public Color32 GetVertexBlend( HalfEdgeHandle hFaceVertex )
	{
		if ( !hFaceVertex.IsValid )
			return default;

		return Blends[hFaceVertex];
	}

	public void ComputeFaceNormal( FaceHandle hFace, out Vector3 pOutNormal )
	{
		if ( _faceNormalCache is not null && hFace.Mesh == Topology && hFace.IsValid )
		{
			pOutNormal = _faceNormalCache[hFace.Index];
			return;
		}

		PlaneEquation( hFace, out pOutNormal, out _ );
	}

	/// <summary>
	/// Calculate the center point of a face
	/// </summary>
	public Vector3 GetFaceCenter( FaceHandle hFace )
	{
		if ( !hFace.IsValid || !hFace.Edge.IsValid ) return default;
		var centroid = Vector3.Zero;
		int count = 0;
		var edge = hFace.Edge;
		do
		{
			centroid += Positions[edge.Vertex];
			count++;
			edge = edge.NextEdge;
		}
		while ( edge != hFace.Edge );
		centroid *= 1f / count;
		return centroid;
	}

	/// <summary>
	/// Get the start and end points of all edges
	/// </summary>
	public IEnumerable<Line> GetEdges()
	{
		foreach ( var hEdge in Topology.HalfEdgeHandles )
		{
			if ( hEdge.Index > Topology.GetOppositeHalfEdge( hEdge ).Index )
				continue;

			yield return GetEdgeLine( hEdge );
		}
	}

	/// <summary>
	/// Get the start and end points of all edges still used by a face that isn't hidden
	/// </summary>
	public IEnumerable<Line> GetVisibleEdges()
	{
		foreach ( var hEdge in Topology.HalfEdgeHandles )
		{
			if ( hEdge.Index > Topology.GetOppositeHalfEdge( hEdge ).Index )
				continue;

			if ( IsEdgeHidden( hEdge ) )
				continue;

			yield return GetEdgeLine( hEdge );
		}
	}

	public IEnumerable<HalfEdgeHandle> GetVisibleEdgeHandles()
	{
		foreach ( var hEdge in Topology.HalfEdgeHandles )
		{
			if ( hEdge.Index > Topology.GetOppositeHalfEdge( hEdge ).Index )
				continue;

			if ( IsEdgeHidden( hEdge ) )
				continue;

			yield return hEdge;
		}
	}

	public IEnumerable<Vector3> GetFaceVertexPositions( FaceHandle hFace, Transform transform )
	{
		var hFirstFaceVertex = Topology.GetFirstEdgeInFaceLoop( hFace );
		var hCurrentFaceVertex = hFirstFaceVertex;

		do
		{
			var hVertex = Topology.GetEndVertexConnectedToEdge( hCurrentFaceVertex );
			yield return transform.PointToWorld( GetVertexPosition( hVertex ) );
			hCurrentFaceVertex = Topology.GetNextEdgeInFaceLoop( hCurrentFaceVertex );
		}
		while ( hCurrentFaceVertex != hFirstFaceVertex );
	}

	public bool GetFaceVerticesConnectedToFace( FaceHandle hFace, out HalfEdgeHandle[] hEdges )
	{
		return Topology.GetHalfEdgesConnectedToFace( hFace, out hEdges );
	}

	public VertexHandle GetVertexConnectedToFaceVertex( HalfEdgeHandle hFaceVertex )
	{
		return Topology.GetEndVertexConnectedToEdge( hFaceVertex );
	}

	public void ComputeFaceTextureParametersFromCoordinates()
	{
		ComputeFaceTextureParametersFromCoordinates( FaceHandles );
	}

	public void ComputeFaceTextureParametersFromCoordinates( IEnumerable<FaceHandle> faces )
	{
		var textureSizes = Materials.Select( CalculateTextureSize ).ToArray();
		ComputeFaceTextureParametersFromCoordinates( faces, textureSizes, Transform );
	}

	public void ComputeFaceTextureCoordinatesFromParameters()
	{
		ComputeFaceTextureCoordinatesFromParameters( FaceHandles );
	}

	public void ComputeFaceTextureCoordinatesFromParameters( Transform transform )
	{
		var textureSizes = Materials.Select( CalculateTextureSize ).ToArray();
		ComputeFaceTextureCoordinatesFromParameters( FaceHandles, transform, textureSizes, 0.25f );
	}

	public void ComputeFaceTextureCoordinatesFromParameters( IEnumerable<FaceHandle> faces )
	{
		var textureSizes = Materials.Select( CalculateTextureSize ).ToArray();
		ComputeFaceTextureCoordinatesFromParameters( faces, Transform, textureSizes, 0.25f );
	}

	public void ComputeFaceTextureParametersFromCoordinates( IEnumerable<FaceHandle> faces, IReadOnlyList<Vector2> textureSizes, Transform transform )
	{
		var positions = new List<Vector3>();
		var coords = new List<Vector2>();
		Span<Vector3> basisPositions = stackalloc Vector3[3];
		Span<Vector2> basisCoords = stackalloc Vector2[3];
		foreach ( var hFace in faces )
		{
			if ( !hFace.IsValid ) continue;
			positions.Clear();
			coords.Clear();
			var first = hFace.Edge;
			var edge = first;
			if ( edge.IsValid )
			{
				do
				{
					positions.Add( transform.PointToWorld( Positions[edge.Vertex] ) );
					coords.Add( TextureCoord[edge] );
					edge = edge.NextEdge;
				} while ( edge != first );
			}
			GetTextureBasisVertices( positions, coords, basisPositions, basisCoords );
			var materialIndex = MaterialIndex[hFace];
			var textureSize = materialIndex >= 0 && materialIndex < textureSizes.Count ? textureSizes[materialIndex] : DefaultTextureSize;
			if ( positions.Count >= 3 && ComputeFaceTextureParametersFromUVs( basisPositions, basisCoords, textureSize, out var axisU, out var axisV, out var scale ) )
			{

				TextureUAxis[hFace] = (Vector3)axisU;
				TextureVAxis[hFace] = (Vector3)axisV;
				TextureOffset[hFace] = new Vector2( axisU.w, axisV.w );
				TextureScale[hFace] = scale;
			}
			else
			{
				TextureUAxis[hFace] = new Vector3( 1.0f, 0.0f, 0.0f );
				TextureVAxis[hFace] = new Vector3( 0.0f, 1.0f, 0.0f );
				TextureOffset[hFace] = Vector2.Zero;
				TextureScale[hFace] = Vector2.One;
			}
		}
	}

	public void ComputeFaceTextureCoordinatesFromParameters( IEnumerable<FaceHandle> faces, Transform transform, IReadOnlyList<Vector2> textureSizes, float defaultScale )
		=> ComputeFaceTextureCoordinatesFromParameters( faces, transform, textureSizes, defaultScale, null );

	private void ComputeFaceTextureCoordinatesFromParameters( IEnumerable<FaceHandle> faces, Transform transform, IReadOnlyList<Vector2> textureSizes, float defaultScale, Vector2? defaultTextureSize )
	{
		foreach ( var hFace in faces )
		{
			if ( !hFace.IsValid )
				continue;

			var materialIndex = MaterialIndex[hFace];
			var textureSize = materialIndex >= 0 && materialIndex < textureSizes.Count ? textureSizes[materialIndex] : defaultTextureSize ?? DefaultTextureSize;

			var axisU = TextureUAxis[hFace];
			var axisV = TextureVAxis[hFace];
			var scale = TextureScale[hFace];
			var offset = TextureOffset[hFace];

			scale.x = (scale.x.AlmostEqual( 0.0f ) || float.IsNaN( scale.x )) ? defaultScale : scale.x;
			scale.y = (scale.y.AlmostEqual( 0.0f ) || float.IsNaN( scale.y )) ? defaultScale : scale.y;

			bool changed = false;
			var first = hFace.Edge;
			var edge = first;
			if ( !first.IsValid ) continue;
			do
			{
				var position = Positions[edge.Vertex];
				var worldPos = transform.PointToWorld( position );

				var u = Vector3.Dot( axisU, worldPos ) / scale.x + offset.x;
				var v = Vector3.Dot( axisV, worldPos ) / scale.y + offset.y;

				var texCoord = new Vector2( u / MathF.Max( textureSize.x, 1.0f ), v / MathF.Max( textureSize.y, 1.0f ) );
				changed |= !TextureCoord[edge].Equals( texCoord );
				TextureCoord[edge] = texCoord;
				edge = edge.NextEdge;
			} while ( edge != first );

			// A moving face already rewrites its UVs along with its positions.
			if ( changed && _dirtyVertexFaces.GetValueOrDefault( hFace ) < VertexChange.Surface )
				_isDirty = true;
		}
	}

	internal static bool CalcTextureBasisFromUVs( ReadOnlySpan<Vector3> vVertPos, ReadOnlySpan<Vector2> vTexCoord, out Vector3 vOutU, out Vector3 vOutV )
	{
		const float flEpsilon = 0.000001f;

		vOutU = new Vector3( 1.0f, 0.0f, 0.0f );
		vOutV = new Vector3( 0.0f, 1.0f, 0.0f );

		var edgeA = vVertPos[1] - vVertPos[0];
		var edgeB = vVertPos[2] - vVertPos[0];
		var uvA = vTexCoord[1] - vTexCoord[0];
		var uvB = vTexCoord[2] - vTexCoord[0];

		if ( uvA.LengthSquared < flEpsilon && uvB.LengthSquared < flEpsilon )
			return false;

		var eDet = uvA.x * uvB.y - uvB.x * uvA.y;
		if ( MathF.Abs( eDet ) < flEpsilon )
			eDet = flEpsilon;

		var textureU = 1.0f / eDet * (uvB.y * edgeA - uvA.y * edgeB);
		var textureV = 1.0f / eDet * (-uvB.x * edgeA + uvA.x * edgeB);
		var textureNormal = Vector3.Cross( textureU, textureV );

		var mTextureToWorld = new System.Numerics.Matrix4x4(
			textureU.x, textureV.x, textureNormal.x, 0,
			textureU.y, textureV.y, textureNormal.y, 0,
			textureU.z, textureV.z, textureNormal.z, 0,
			0, 0, 0, 1 );

		if ( System.Numerics.Matrix4x4.Invert( mTextureToWorld, out var mWorldToTexture ) )
		{
			vOutU = new Vector3( mWorldToTexture.M11, mWorldToTexture.M12, mWorldToTexture.M13 );
			vOutV = new Vector3( mWorldToTexture.M21, mWorldToTexture.M22, mWorldToTexture.M23 );
			return true;
		}

		return false;
	}

	private static bool ComputeFaceTextureParametersFromUVs( ReadOnlySpan<Vector3> positions, ReadOnlySpan<Vector2> coords, Vector2 vTextureDimensions, out Vector4 pAxisU, out Vector4 pAxisV, out Vector2 pScale )
	{
		if ( !CalcTextureBasisFromUVs( positions, coords, out var vWorldU, out var vWorldV ) )
		{
			pAxisU = default;
			pAxisV = default;
			pScale = default;
			return false;
		}
		var position = positions[0];
		var texCoord = coords[0];
		var flWorldUScale = vWorldU.Length;
		var flWorldVScale = vWorldV.Length;

		vWorldU = vWorldU.Normal;
		vWorldV = vWorldV.Normal;

		pScale = new Vector2( 1.0f / (vTextureDimensions.x * flWorldUScale), 1.0f / (vTextureDimensions.y * flWorldVScale) );

		pAxisU = new Vector4( vWorldU );
		pAxisV = new Vector4( vWorldV );

		var vWorldOffset = new Vector2(
			Vector3.Dot( vWorldU, position ) * flWorldUScale,
			Vector3.Dot( vWorldV, position ) * flWorldVScale );

		// Preserve the authored UV tile when the editor reapplies these parameters.
		var offset = (texCoord - vWorldOffset) * vTextureDimensions;
		pAxisU.w = offset.x;
		pAxisV.w = offset.y;
		return true;
	}

	internal static void GetTextureBasisVertices( IReadOnlyList<Vector3> pPositions, IReadOnlyList<Vector2> pTexCoords, Span<Vector3> pOutPositions, Span<Vector2> pOutTexCoords )
	{
		int nNumPositions = pPositions.Count;
		if ( nNumPositions < 3 ) return;

		var nBestVert = 0;
		var flBestHeuristic = -1.0f;

		for ( var i = 0; i < nNumPositions; ++i )
		{
			var nVert0 = (i + nNumPositions - 1) % nNumPositions;
			var nVert1 = i;
			var nVert2 = (i + 1) % nNumPositions;

			var vEdge0 = pPositions[nVert0] - pPositions[nVert1];
			var vEdge1 = pPositions[nVert2] - pPositions[nVert1];
			var flOneMinsDot = (1.0f - MathF.Abs( vEdge0.Normal.Dot( vEdge1.Normal ) ));

			var flHeuristic = vEdge0.LengthSquared * vEdge1.LengthSquared * flOneMinsDot;
			if ( flHeuristic > flBestHeuristic )
			{
				nBestVert = nVert1;
				flBestHeuristic = flHeuristic;
			}
		}

		var nPrevVert = (nBestVert + nNumPositions - 1) % nNumPositions;
		var nNextVert = (nBestVert + 1) % nNumPositions;

		pOutPositions[0] = pPositions[nBestVert];
		pOutPositions[1] = pPositions[nPrevVert];
		pOutPositions[2] = pPositions[nNextVert];

		pOutTexCoords[0] = pTexCoords[nBestVert];
		pOutTexCoords[1] = pTexCoords[nPrevVert];
		pOutTexCoords[2] = pTexCoords[nNextVert];
	}

	/// <summary>
	/// Transform all the vertices
	/// </summary>
	public void ApplyTransform( Transform transform )
	{
		if ( _detail is not null )
		{
			foreach ( var data in _detail.Values )
				if ( data.Offsets is not null )
					foreach ( ref var offset in data.Offsets.AsSpan() ) offset = transform.Rotation * (transform.Scale * offset);
		}
		foreach ( var hVertex in VertexHandles )
		{
			SetVertexPosition( hVertex, transform.PointToWorld( GetVertexPosition( hVertex ) ) );
		}
	}

	/// <summary>
	/// Get all edge handles of a face
	/// </summary>
	public HalfEdgeHandle[] GetFaceEdges( FaceHandle hFace )
	{
		GetEdgesConnectedToFace( hFace, out var edges );
		return edges.ToArray();
	}

	/// <summary>
	/// Get all vertex handles of a face
	/// </summary>
	public VertexHandle[] GetFaceVertices( FaceHandle hFace )
	{
		return Topology.GetFaceVertices( hFace );
	}

	/// <summary>
	/// Get texture offset of a face
	/// </summary>
	public Vector2 GetTextureOffset( FaceHandle hFace )
	{
		return TextureOffset[hFace];
	}

	/// <summary>
	/// Set texture offset of a face
	/// </summary>
	public void SetTextureOffset( FaceHandle hFace, Vector2 offset )
	{
		TextureOffset[hFace] = offset;

		ComputeFaceTextureCoordinatesFromParameters( new[] { hFace } );

		_isDirty = true;
	}

	/// <summary>
	/// Get texture scale of a face
	/// </summary>
	public Vector2 GetTextureScale( FaceHandle hFace )
	{
		return TextureScale[hFace];
	}

	/// <summary>
	/// Set texture scale of a face
	/// </summary>
	public void SetTextureScale( FaceHandle hFace, Vector2 scale )
	{
		TextureScale[hFace] = scale;

		ComputeFaceTextureCoordinatesFromParameters( new[] { hFace } );

		_isDirty = true;
	}

	/// <summary>
	/// Align face texture properties to grid
	/// </summary>
	public void TextureAlignToGrid( Transform transform, FaceHandle hFace )
	{
		TextureOffset[hFace] = 0;
		TextureScale[hFace] = 0.25f;

		GetFacePlane( hFace, transform, out var plane );

		var normal = plane.Normal;
		ComputeTextureAxes( normal, out var uAxis, out var vAxis );

		TextureUAxis[hFace] = uAxis;
		TextureVAxis[hFace] = vAxis;

		ComputeFaceTextureCoordinatesFromParameters( new[] { hFace } );

		_isDirty = true;
	}

	/// <summary>
	/// Align face texture properties to face
	/// </summary>
	public void TextureAlignToFace( Transform transform, FaceHandle hFace )
	{
		TextureOffset[hFace] = 0;
		TextureScale[hFace] = 0.25f;

		GetFacePlane( hFace, transform, out var plane );

		var normal = plane.Normal;
		var orientation = GetOrientationForPlane( normal );
		var vAxis = FaceDownVectors[orientation];
		var uAxis = normal.Cross( vAxis ).Normal;
		vAxis = uAxis.Cross( normal ).Normal;

		TextureUAxis[hFace] = uAxis;
		TextureVAxis[hFace] = vAxis;

		ComputeFaceTextureCoordinatesFromParameters( [hFace] );

		_isDirty = true;
	}

	/// <summary>
	/// Continue the texture mapping of an adjacent source face onto a destination face across
	/// their shared edge, keeping the texture continuous over the edge. Returns false if the
	/// faces don't share an edge or the source parameters are unusable.
	/// </summary>
	public bool TextureWrapFromFace( FaceHandle hSourceFace, FaceHandle hDestFace )
	{
		if ( !hSourceFace.IsValid || !hDestFace.IsValid || hSourceFace == hDestFace )
			return false;

		var hSharedEdge = FindEdgeConnectingFaces( hSourceFace, hDestFace );
		if ( !hSharedEdge.IsValid )
			return false;

		var uAxis = TextureUAxis[hSourceFace];
		var vAxis = TextureVAxis[hSourceFace];
		var scale = TextureScale[hSourceFace];
		var offset = TextureOffset[hSourceFace];

		if ( float.IsNaN( scale.x ) || float.IsNaN( scale.y ) || scale.x.AlmostEqual( 0.0f ) || scale.y.AlmostEqual( 0.0f ) )
			return false;

		if ( uAxis.LengthSquared.AlmostEqual( 0.0f ) || vAxis.LengthSquared.AlmostEqual( 0.0f ) )
			return false;

		GetEdgeVertexPositions( hSharedEdge, Transform, out var edgeA, out var edgeB );

		var edgeDir = edgeB - edgeA;
		if ( edgeDir.LengthSquared.AlmostEqual( 0.0f ) )
			return false;

		edgeDir = edgeDir.Normal;

		GetFacePlane( hSourceFace, Transform, out var sourcePlane );
		GetFacePlane( hDestFace, Transform, out var destPlane );

		var sinAngle = sourcePlane.Normal.Cross( destPlane.Normal ).Dot( edgeDir );
		var cosAngle = sourcePlane.Normal.Dot( destPlane.Normal );
		var angle = MathF.Atan2( sinAngle, cosAngle ).RadianToDegree();

		if ( !angle.AlmostEqual( 0.0f ) )
		{
			var rotation = Rotation.FromAxis( edgeDir, angle );
			var wrappedU = rotation * uAxis;
			var wrappedV = rotation * vAxis;

			// Solve the offsets so the UVs are unchanged at a point on the shared edge. Combined
			// with rotating about the edge itself this keeps the texture continuous across it.
			offset.x += (edgeA.Dot( uAxis ) - edgeA.Dot( wrappedU )) / scale.x;
			offset.y += (edgeA.Dot( vAxis ) - edgeA.Dot( wrappedV )) / scale.y;

			uAxis = wrappedU;
			vAxis = wrappedV;
		}

		TextureUAxis[hDestFace] = uAxis;
		TextureVAxis[hDestFace] = vAxis;
		TextureScale[hDestFace] = scale;
		TextureOffset[hDestFace] = offset;

		ComputeFaceTextureCoordinatesFromParameters( [hDestFace] );

		_isDirty = true;

		return true;
	}

	/// <summary>
	/// Wrap the texture of a face from the first adjacent face that isn't excluded.
	/// Returns false if no suitable neighbour was found.
	/// </summary>
	public bool TextureWrapFromNeighbour( FaceHandle hFace, IReadOnlySet<FaceHandle> excludeFaces = null )
	{
		GetEdgesConnectedToFace( hFace, out var edges );

		foreach ( var hEdge in edges )
		{
			GetFacesConnectedToEdge( hEdge, out var hFaceA, out var hFaceB );

			var hNeighbour = hFaceA == hFace ? hFaceB : hFaceA;
			if ( !hNeighbour.IsValid || hNeighbour == hFace )
				continue;

			if ( excludeFaces is not null && excludeFaces.Contains( hNeighbour ) )
				continue;

			if ( TextureWrapFromFace( hNeighbour, hFace ) )
				return true;
		}

		return false;
	}

	/// <summary>
	/// Set face vertex texture coord
	/// </summary>
	public void SetTextureCoord( HalfEdgeHandle faceVertex, Vector2 texcoord )
	{
		TextureCoord[faceVertex] = texcoord;

		_isDirty = true;
	}

	/// <summary>
	/// Get face vertex texture coord
	/// </summary>
	public Vector2 GetTextureCoord( HalfEdgeHandle faceVertex )
	{
		return TextureCoord[faceVertex];
	}

	/// <summary>
	/// Set face texture coords
	/// </summary>
	public void SetFaceTextureCoords( FaceHandle hFace, IReadOnlyList<Vector2> texcoords )
	{
		if ( texcoords is null )
			return;

		if ( texcoords.Count <= 0 )
			return;

		if ( !hFace.IsValid )
			return;

		GetFaceVerticesConnectedToFace( hFace, out var hEdges );
		var numCoords = Math.Min( texcoords.Count, hEdges.Length );
		if ( numCoords == 0 )
			return;

		for ( var i = 0; i < numCoords; i++ )
		{
			TextureCoord[hEdges[i]] = texcoords[i];
		}

		ComputeFaceTextureParametersFromCoordinates( new[] { hFace } );

		_isDirty = true;
	}

	public Vector2[] GetFaceTextureCoords( FaceHandle hFace )
	{
		if ( !hFace.IsValid )
			return Array.Empty<Vector2>();
		GetFaceVerticesConnectedToFace( hFace, out var hEdges );
		var texcoords = new Vector2[hEdges.Length];
		for ( int i = 0; i < hEdges.Length; i++ )
		{
			texcoords[i] = TextureCoord[hEdges[i]];
		}
		return texcoords;
	}

	public void GetFaceTextureParameters( FaceHandle hFace, out Vector4 outAxisU, out Vector4 outAxisV, out Vector2 outScale )
	{
		var offset = TextureOffset[hFace];
		outAxisU = new Vector4( TextureUAxis[hFace], offset.x );
		outAxisV = new Vector4( TextureVAxis[hFace], offset.y );
		outScale = TextureScale[hFace];
	}

	public void SetFaceTextureParameters( FaceHandle hFace, Vector4 axisU, Vector4 axisV, Vector2 scale )
	{
		TextureUAxis[hFace] = (Vector3)axisU;
		TextureVAxis[hFace] = (Vector3)axisV;
		TextureOffset[hFace] = new Vector2( axisU.w, axisV.w );
		TextureScale[hFace] = scale;

		ComputeFaceTextureCoordinatesFromParameters( new[] { hFace } );

		_isDirty = true;
	}

	/// <summary>
	/// Align all face texture properties to grid
	/// </summary>
	public void TextureAlignToGrid( Transform transform )
	{
		foreach ( var hFace in Topology.FaceHandles )
		{
			TextureAlignToGrid( transform, hFace );
		}

		_isDirty = true;
	}

	/// <summary>
	/// Remove these faces
	/// </summary>
	public void RemoveFaces( IEnumerable<FaceHandle> hFaces )
	{
		foreach ( var hFace in hFaces )
		{
			if ( Topology.RemoveFace( hFace, true ) ) _detail?.Remove( hFace.Index );
		}

		IsDirty = true;
	}

	/// <summary>
	/// Remove these vertices
	/// </summary>
	public void RemoveVertices( IEnumerable<VertexHandle> hVertices )
	{
		using var edit = BeginSubdivisionEdit();
		foreach ( var hVertex in hVertices )
		{
			_subdivisionEdit?.Capture( hVertex );
			Topology.RemoveVertex( hVertex, true );
		}

		IsDirty = true;
	}

	/// <summary>
	/// Remove these edges
	/// </summary>
	public void RemoveEdges( IEnumerable<HalfEdgeHandle> hEdges )
	{
		using var edit = BeginSubdivisionEdit();
		foreach ( var hEdge in hEdges )
		{
			if ( !hEdge.IsValid ) continue;
			_subdivisionEdit?.Capture( hEdge.Face );
			_subdivisionEdit?.Capture( hEdge.OppositeEdge.Face );
			Topology.RemoveEdge( hEdge, true );
		}

		IsDirty = true;
	}

	public bool CollapseEdge( HalfEdgeHandle hEdge, out VertexHandle pOutNewVertex, out List<(HalfEdgeHandle, HalfEdgeHandle)> pOutReplacedEdges )
	{
		Topology.GetHalfEdgesConnectedToFullEdge( hEdge, out var hHalfEdgeA, out var _ );
		return CollapseEdge( hHalfEdgeA, 0.5f, out pOutNewVertex, out pOutReplacedEdges );
	}

	public bool CollapseEdge( HalfEdgeHandle hHalfEdgeA, float flParam, out VertexHandle pOutNewVertex, out List<(HalfEdgeHandle, HalfEdgeHandle)> pOutReplacedEdges )
	{
		var hHalfEdgeB = Topology.GetOppositeHalfEdge( hHalfEdgeA );
		var hVertexA = Topology.GetEndVertexConnectedToEdge( hHalfEdgeB );
		var hVertexB = Topology.GetEndVertexConnectedToEdge( hHalfEdgeA );
		var newVertex = GetVertexPosition( hVertexA ).LerpTo( GetVertexPosition( hVertexB ), flParam );
		var hEdge = Topology.GetFullEdgeForHalfEdge( hHalfEdgeA );
		using var edit = BeginSubdivisionEdit();
		_subdivisionEdit?.Capture( hVertexA );
		_subdivisionEdit?.Capture( hVertexB );
		var bRemoved = Topology.CollapseEdge( hEdge, out var hNewVertex, out pOutReplacedEdges );

		if ( hNewVertex.IsValid )
			SetVertexPosition( hNewVertex, newVertex );

		pOutNewVertex = hNewVertex;

		IsDirty = true;

		return bRemoved;
	}

	public bool CollapseFace( FaceHandle hFace, out VertexHandle hOutVertex )
	{
		hOutVertex = VertexHandle.Invalid;

		if ( !hFace.IsValid )
			return false;

		var nNumVerticesInFace = Topology.ComputeNumEdgesInFace( hFace );
		var nIndex = 0;
		var hFirstEdge = Topology.GetFirstEdgeInFaceLoop( hFace );
		var hEdge = hFirstEdge;
		var newVertex = Vector3.Zero;
		do
		{
			Assert.True( nIndex < nNumVerticesInFace );
			if ( nIndex >= nNumVerticesInFace )
				break;

			newVertex += GetVertexPosition( Topology.GetEndVertexConnectedToEdge( hEdge ) );
			++nIndex;

			hEdge = Topology.GetNextEdgeInFaceLoop( hEdge );
		}
		while ( hEdge != hFirstEdge );

		if ( !Topology.CollapseFace( hFace, out hOutVertex ) )
			return false;

		newVertex /= nNumVerticesInFace;
		SetVertexPosition( hOutVertex, newVertex );

		IsDirty = true;

		return true;
	}

	public bool SplitEdges( IReadOnlyList<HalfEdgeHandle> edges, out HalfEdgeHandle[] newEdgesA, out HalfEdgeHandle[] pOutNewEdgesB )
	{
		// Splitting a seam can change the first corner on either side of it.
		using var edit = BeginSubdivisionEdit();
		if ( _subdivisionEdit is not null )
		{
			foreach ( var edge in edges )
			{
				_subdivisionEdit.Capture( edge.Vertex );
				_subdivisionEdit.Capture( edge.OppositeEdge.Vertex );
			}
		}

		if ( !Topology.SplitEdges( edges, out newEdgesA, out pOutNewEdgesB ) )
			return false;

		IsDirty = true;
		return true;
	}

	public void CollapseEdges( IReadOnlyList<HalfEdgeHandle> edges )
	{
		Topology.FindEdgeIslands( edges, out var edgeIslands );
		var nNumEdgeIslands = edgeIslands.Count;
		var nNumEdges = edges.Count;
		var edgeIslandsAvergeVertex = new Vector3[nNumEdges];
		{
			for ( var iGroup = 0; iGroup < nNumEdgeIslands; ++iGroup )
			{
				var edgeGroup = edgeIslands[iGroup];
				Topology.FindVerticesConnectedToFullEdges( edgeGroup, out var connectedVertices );

				var averageVertex = Vector3.Zero;
				foreach ( var p in connectedVertices )
					averageVertex += GetVertexPosition( p );

				averageVertex /= connectedVertices.Length;
				edgeIslandsAvergeVertex[iGroup] = averageVertex;
			}
		}

		//
		// Collapse all of the edges in each group and apply the averaged values to the final vertex 
		//
		for ( int iGroup = 0; iGroup < nNumEdgeIslands; ++iGroup )
		{
			var edgeGroup = edgeIslands[iGroup];
			var nNumEdgesInGroup = edgeGroup.Count;
			var hGroupVertex = VertexHandle.Invalid;

			for ( var iEdge = 0; iEdge < nNumEdgesInGroup; ++iEdge )
			{
				var hEdge = edgeGroup[iEdge];

				if ( CollapseEdge( hEdge, out var hEdgeCollapseVertex, out var replacedEdges ) )
				{
					// If any additional edges were replaced by the collapse of the current edge,
					// search the group for the replaced edges and re-map the them to the new edge.
					var nNumReplacedEdges = replacedEdges.Count;
					for ( var iReplacedEdge = 0; iReplacedEdge < nNumReplacedEdges; ++iReplacedEdge )
					{
						var nEdgeInGroup = edgeGroup.IndexOf( replacedEdges[iReplacedEdge].Item1 );
						if ( nEdgeInGroup != -1 )
						{
							edgeGroup[nEdgeInGroup] = replacedEdges[iReplacedEdge].Item2;
						}
					}

					// Update the final vertex the group of edges was collapsed to
					if ( hEdgeCollapseVertex.IsValid )
					{
						hGroupVertex = hEdgeCollapseVertex;
					}
				}
			}

			if ( hGroupVertex.IsValid )
			{
				var groupAverageVertex = edgeIslandsAvergeVertex[iGroup];
				SetVertexPosition( hGroupVertex, groupAverageVertex );
			}
		}

		IsDirty = true;
	}

	enum VertexChange : byte { Samples, Corners, Surface, Geometry }
	readonly Dictionary<FaceHandle, VertexChange> _dirtyVertexFaces = [];
	readonly List<Submesh> _submeshes = [];
	internal Model UpdateVertexData( Model source, Preview[] preview = null )
	{
		if ( _dirtyVertexFaces.Count == 0 ) return null;

		bool updated = false;
		foreach ( var (face, change) in _dirtyVertexFaces )
		{
			if ( !TryGetFaceMesh( face, out var range ) ) continue;
			var submesh = _submeshes[range.SubmeshIndex];
			if ( submesh.Mesh is null ) continue;

			using var scratch = new PooledSpan<MeshVertex>( range.VertexCount );
			var vertices = scratch.Span;

			// Paint changes only some attributes. Preserve the rest from the mesh's CPU buffer
			// instead of re-triangulating and retaining another copy of every vertex.
			if ( change == VertexChange.Samples || (change == VertexChange.Corners && GetSubdivisionLevel( face ) == 0) )
			{
				var buffers = submesh.Mesh.Buffers;
				lock ( buffers )
				{
					MemoryMarshal.Cast<byte, MeshVertex>( buffers.Vertices.Data.Span )
						.Slice( range.RenderStart, range.VertexCount ).CopyTo( vertices );
				}
			}

			if ( change == VertexChange.Samples )
			{
				// Painting a grid never changes its positions, normals or UVs.
				var detail = _detail[face.Index];
				for ( int i = 0; i < vertices.Length; i++ )
				{
					if ( detail.Colors is not null ) vertices[i].Color = detail.Colors[i];
					if ( detail.Blends is not null ) vertices[i].Blend = detail.Blends[i];
				}
			}
			else if ( GetSubdivisionLevel( face ) is > 0 and var level )
			{
				var grid = GridFor( face, level );
				EvaluateSubdivision( face, grid, vertices );
				var positions = CollectionsMarshal.AsSpan( _meshVertices ).Slice( range.VertexStart, range.VertexCount );
				for ( int i = 0; i < vertices.Length; i++ ) positions[i] = vertices[i].Position;
				var bounds = UpdateSubdivisionBounds( face, vertices );
				submesh.Bounds = submesh.Bounds.AddBBox( bounds );
			}
			else if ( change >= VertexChange.Surface )
			{
				WriteFaceVertices( face, vertices );
				if ( change == VertexChange.Geometry )
					UpdateFaceGeometry( range, submesh, vertices, preview?[range.SubmeshIndex] );
			}
			else
			{
				var edge = face.Edge;
				foreach ( ref var vertex in vertices )
				{
					vertex.Blend = Blends[edge];
					vertex.SecondaryBlend = SecondaryBlends?[edge] ?? default;
					vertex.Color = Colors[edge];
					edge = edge.NextEdge;
				}
			}

			if ( preview?[range.SubmeshIndex] is { } part )
			{
				part.Vertices.SetData( vertices, range.RenderStart );
				part.LocalBounds = submesh.Bounds;
				continue;
			}

			submesh.Mesh.SetVertexBufferData( vertices, range.RenderStart );
			updated = true;
		}

		foreach ( var submesh in _submeshes )
		{
			if ( submesh.Mesh is not null ) submesh.Mesh.Bounds = submesh.Bounds;
		}

		_dirtyVertexFaces.Clear();

		// Renderers snapshot a model's buffers on first use. Publish the edited meshes
		// under a new model without rebuilding topology, traces or collision.
		if ( !updated ) return null;

		var model = CreateRenderModelBuilder().Create();
		model.TraceSource = source;
		return model;
	}

	// A topology preview already built the render buffers. Add collision only when the edit is applied.
	internal bool HasPreviewBuffers { get; set; }
	internal bool NeedsRenderUpdate => IsDirty || IsLightmapDirty || IsVertexDataDirty;

	/// <summary>
	/// Triangulate the polygons into a model with the selected collision type.
	/// </summary>
	public Model Rebuild( MeshComponent.CollisionType collision = MeshComponent.CollisionType.None )
	{
		BuildRenderMeshes();
		return CreateModel( collision );
	}

	internal void BuildRenderMeshes()
	{
		BuildSubmeshes();

		foreach ( var submesh in _submeshes )
		{
			var vertices = submesh.Vertices;
			var indices = submesh.Indices;

			if ( vertices.Count < 3 )
				continue;

			if ( indices.Count < 3 )
				continue;

			var bounds = new BBox( vertices[0].Position, vertices[0].Position );
			foreach ( ref readonly var vertex in CollectionsMarshal.AsSpan( vertices ) )
				bounds = bounds.AddPoint( vertex.Position );
			var material = submesh.Material ?? DefaultMaterial;
			var mesh = new Mesh( material );
			mesh.CreateVertexBuffer( vertices.Count, vertices );
			mesh.CreateIndexBuffer( indices.Count, indices );
			mesh.Bounds = submesh.Bounds = bounds;

			var uvDensity = submesh.UvDensity;
			if ( uvDensity.Count > 0 )
			{
				uvDensity.Sort();
				mesh.UvDensity = uvDensity[2 * (uvDensity.Count - 1) / 10];
			}

			submesh.Mesh = mesh;
		}

		IsDirty = false;

		// The new buffers already hold the current blends and colors
		_dirtyVertexFaces.Clear();

		foreach ( var submesh in _submeshes )
			submesh.ReleaseBuffers();
	}

	/// <summary>
	/// Triangulate every visible face into per-material submeshes on the CPU.
	/// </summary>
	void BuildSubmeshes()
	{
		foreach ( var submesh in _submeshes )
			submesh.ReleaseBuffers();

		_badFaces.Clear();
		_meshFaces.Clear();
		_subdivisionBounds?.Clear();
		_submeshes.Clear();

		// Prune hidden entries for faces that no longer exist
		_hiddenFaces.RemoveWhere( x => !FaceHandleFromIndex( x ).IsValid );

		UpdateLightmapUvs();
		IsLightmapDirty = false;

		// Size the render and picking buffers before emitting vertices. A single subdivided
		// quad can contribute over a thousand vertices, and the next edit can remove them all.
		var submeshes = new Dictionary<int, Submesh>();
		int vertexCount = 0, indexCount = 0;
		foreach ( var face in Topology.FaceHandles )
		{
			if ( IsFaceHidden( face ) ) continue;

			int materialId = MaterialIndex[face];
			if ( !submeshes.TryGetValue( materialId, out var submesh ) )
			{
				submesh = new() { Material = GetMaterial( materialId ), Index = _submeshes.Count };
				submeshes.Add( materialId, submesh );
				_submeshes.Add( submesh );
			}

			int level = GetSubdivisionLevel( face );
			var grid = level > 0 ? GridFor( face, level ) : default;
			int vertices = level > 0 ? grid.VertexCount : Topology.ComputeNumEdgesInFace( face );
			int indices = level > 0 ? grid.QuadCount * 6 : Math.Max( 0, vertices - 2 ) * 3;
			submesh.VertexCount += vertices;
			submesh.IndexCount += indices;
			vertexCount += vertices;
			indexCount += indices;
		}

		foreach ( var submesh in _submeshes )
		{
			submesh.Vertices.EnsureCapacity( submesh.VertexCount );
			submesh.Indices.EnsureCapacity( submesh.IndexCount );
			submesh.UvDensity.EnsureCapacity( submesh.IndexCount / 3 );
		}

		_meshFaces.EnsureCapacity( Topology.FaceCount );
		ResetBuffer( _meshVertices, vertexCount );
		ResetBuffer( _meshIndices, indexCount );

		using var cache = FlatShading ? default : new FaceNormalCache( this );
		foreach ( var face in Topology.FaceHandles )
		{
			if ( IsFaceHidden( face ) ) continue;
			var submesh = submeshes[MaterialIndex[face]];
			TriangulateFaceInto( face, submesh.Vertices, submesh.Indices, submesh );
		}

		static void ResetBuffer<T>( List<T> buffer, int count )
		{
			buffer.Clear();
			if ( count < buffer.Capacity / 2 )
				buffer.Capacity = count;
			else
				buffer.EnsureCapacity( count );
		}
	}

	ModelBuilder CreateRenderModelBuilder()
	{
		var builder = Model.Builder;
		foreach ( var submesh in _submeshes )
		{
			builder.AddSurface( submesh.Material?.Surface );
			builder.AddMesh( submesh.Mesh );
		}

		return builder;
	}

	internal Model CreateModel( MeshComponent.CollisionType collision )
	{
		var builder = CreateRenderModelBuilder();
		if ( _meshVertices.Count >= 3 && _meshIndices.Count >= 3 )
			AddCollision( builder, collision, _meshVertices, _meshIndices );

		// The triangulator already emits one indexed mesh. Snapshot it directly
		// instead of appending the entire terrain to the builder's staging lists.
		var model = builder.Create();
		model?.SetTraceMesh( _meshVertices, _meshIndices );
		return model;
	}

	// A displaced quad can flip diagonals. Match the final build while keeping
	// the original picking model alive for the duration of the stroke.
	void UpdateFaceGeometry( FaceMesh range, Submesh submesh, ReadOnlySpan<MeshVertex> vertices, Preview preview )
	{
		var positions = CollectionsMarshal.AsSpan( _meshVertices ).Slice( range.VertexStart, range.VertexCount );
		for ( int i = 0; i < vertices.Length; i++ )
		{
			positions[i] = vertices[i].Position;
			submesh.Bounds = submesh.Bounds.AddPoint( positions[i] );
		}

		if ( positions.Length == 3 ) return;

		Span<int> scratch = positions.Length <= 64 ? stackalloc int[(positions.Length - 2) * 3] : default;
		var indices = TriangulateLocalFace( positions, scratch );
		// A change in triangle count shifts later faces. Leave that to the rebuild on release.
		if ( indices.Length != range.IndexCount ) return;

		var current = CollectionsMarshal.AsSpan( _meshIndices ).Slice( range.IndexStart, range.IndexCount );
		bool changed = false;
		for ( int i = 0; i < indices.Length; i++ )
		{
			int index = range.VertexStart + indices[i];
			changed |= current[i] != index;
			current[i] = index;
			indices[i] += range.RenderStart;
		}
		if ( !changed ) return;
		if ( preview is not null )
			preview.Indices.SetData( indices, range.RenderIndexStart );
		else
			submesh.Mesh.SetIndexBufferData( indices, range.RenderIndexStart );
	}

	Span<int> TriangulateLocalFace( Span<Vector3> positions, Span<int> scratch = default )
	{
		if ( TriangulationTransform is { } placement )
			return PolygonTriangulation.TriangulateFace( positions, placement );

		return scratch.IsEmpty ? Mesh.TriangulatePolygon( positions ) : Mesh.TriangulatePolygon( positions, scratch );
	}

	private int AddMaterial( Material material )
	{
		if ( material is null )
			return -1;

		if ( _materialIdsByName.TryGetValue( material.Name, out var existingId ) )
			return existingId;

		int id = _materialId++;
		_materialsById[id] = material;
		_materialIdsByName[material.Name] = id;
		return id;
	}

	private Material GetMaterial( int id )
	{
		_materialsById.TryGetValue( id, out var material );
		return material;
	}

	private static Vector2 MaterialTextureSize( Material material )
	{
		if ( material?.FirstTexture is not { } texture ) return 512;
		var width = material.Attributes.GetInt( "WorldMappingWidth" );
		var height = material.Attributes.GetInt( "WorldMappingHeight" );
		return new Vector2( width > 0 ? width / 0.25f : texture.Width, height > 0 ? height / 0.25f : texture.Height );
	}

	private Vector2 CalculateTextureSize( Material material )
	{
		if ( !TriangulationTransform.HasValue ) return MaterialTextureSize( material );

		const int defaultDimension = 512;
		const float defaultScale = 0.25f;
		if ( material is null )
			return defaultDimension;
		if ( material.IsError )
			return defaultDimension / defaultScale;

		var width = material.Attributes.GetInt( "WorldMappingWidth" );
		var height = material.Attributes.GetInt( "WorldMappingHeight" );
		if ( width == 0 || height == 0 )
		{
			// Hammer measures the representative texture on disk and stores world dimensions in whole units.
			var texture = material.Attributes.GetTexture( "RepresentativeTexture" );
			if ( width == 0 ) width = (int)((texture?.Width ?? defaultDimension) * defaultScale);
			if ( height == 0 ) height = (int)((texture?.Height ?? defaultDimension) * defaultScale);
		}

		return new Vector2( width > 0 ? width : defaultDimension, height > 0 ? height : defaultDimension ) / defaultScale;
	}

	public bool IsEdgeSmooth( HalfEdgeHandle hEdge )
	{
		if ( IsEdgeOpen( hEdge ) )
			return false;

		const float epsilon = 0.00001f;

		if ( FlatShading )
			return false;

		var mode = GetEdgeSmoothing( hEdge );

		if ( mode == EdgeSmoothMode.Hard )
			return false;

		if ( mode == EdgeSmoothMode.Soft )
			return true;

		if ( _smoothingThreshold < epsilon )
			return true;

		var hFaceA = hEdge.Face;
		if ( !hFaceA.IsValid )
			return false;

		var hFaceB = Topology.GetOppositeHalfEdge( hEdge ).Face;
		if ( !hFaceB.IsValid )
			return false;

		ComputeFaceNormal( hFaceA, out var vNormalA );
		ComputeFaceNormal( hFaceB, out var vNormalB );

		return (vNormalA.Dot( vNormalB ) > (_smoothingThreshold + epsilon));
	}

	private HalfEdgeHandle GetNextFaceVertexConnectedToVertex( HalfEdgeHandle hEdge )
	{
		return Topology.GetOppositeHalfEdge( hEdge.NextEdge );
	}

	public bool GetEdgesConnectedToFace( FaceHandle hFace, out List<HalfEdgeHandle> edges )
	{
		return Topology.GetFullEdgesConnectedToFace( hFace, out edges );
	}

	public bool GetVerticesConnectedToEdge( HalfEdgeHandle hEdge, FaceHandle hFace, out VertexHandle hOutVertexA, out VertexHandle hOutVertexB )
	{
		hOutVertexA = VertexHandle.Invalid;
		hOutVertexB = VertexHandle.Invalid;

		Topology.GetHalfEdgesConnectedToFullEdge( hEdge, out var hHalfEdgeA, out var hHalfEdgeB );

		if ( Topology.GetFaceConnectedToHalfEdge( hHalfEdgeA ) == hFace )
		{
			Topology.GetVerticesConnectedToHalfEdge( hHalfEdgeA, out hOutVertexA, out hOutVertexB );
			return true;
		}

		if ( Topology.GetFaceConnectedToHalfEdge( hHalfEdgeB ) == hFace )
		{
			Topology.GetVerticesConnectedToHalfEdge( hHalfEdgeB, out hOutVertexA, out hOutVertexB );
			return true;
		}

		return false;
	}

	public void GetVerticesConnectedToEdge( HalfEdgeHandle hEdge, out VertexHandle hOutVertexA, out VertexHandle hOutVertexB )
	{
		Topology.GetVerticesConnectedToFullEdge( hEdge, out hOutVertexA, out hOutVertexB );
	}

	public void GetEdgeVertexPositions( HalfEdgeHandle hEdge, Transform transform, out Vector3 outVertexA, out Vector3 outVertexB )
	{
		GetVerticesConnectedToEdge( hEdge, out var hVertexA, out var hVertexB );
		outVertexA = transform.PointToWorld( GetVertexPosition( hVertexA ) );
		outVertexB = transform.PointToWorld( GetVertexPosition( hVertexB ) );
	}

	private HalfEdgeHandle FindEdgeConnectingFaces( FaceHandle hFaceA, FaceHandle hFaceB )
	{
		return Topology.FindEdgeConnectingFaces( hFaceA, hFaceB );
	}

	public FaceHandle GetOppositeFaceConnectedToEdge( HalfEdgeHandle hEdge, FaceHandle hFace )
	{
		return Topology.GetOppositeFaceConnectedToFullEdge( hEdge, hFace );
	}

	public void FindVerticesConnectedToEdges( IReadOnlyList<HalfEdgeHandle> edgeList, out VertexHandle[] outVertices )
	{
		Topology.FindVerticesConnectedToFullEdges( edgeList, out outVertices );
	}

	private void FindFacesConnectedToVertices( IReadOnlyList<VertexHandle> hVertices, int nNumVertices, out FaceHandle[] newFaces, out int[] faceVertexCounts )
	{
		Topology.FindFacesConnectedToVertices( hVertices, nNumVertices, out newFaces, out faceVertexCounts );
	}

	private void FindEdgesConnectedToFaces( IReadOnlyList<FaceHandle> pFaceList, int nNumFaces, out HalfEdgeHandle[] newEdges, out int[] edgeFaceCounts )
	{
		Topology.FindFullEdgesConnectedToFaces( pFaceList, nNumFaces, out newEdges, out edgeFaceCounts );
	}

	private HalfEdgeHandle FindOppositeEdgeInFace( FaceHandle hFace, HalfEdgeHandle hEdge )
	{
		Topology.GetHalfEdgesConnectedToFullEdge( hEdge, out var hHalfEdgeA, out var hHalfEdgeB );

		if ( Topology.GetFaceConnectedToHalfEdge( hHalfEdgeA ) == hFace )
		{
			return Topology.GetFullEdgeForHalfEdge( Topology.FindOppositeHalfEdgeInFace( hHalfEdgeA ) );
		}
		else if ( Topology.GetFaceConnectedToHalfEdge( hHalfEdgeB ) == hFace )
		{
			return Topology.GetFullEdgeForHalfEdge( Topology.FindOppositeHalfEdgeInFace( hHalfEdgeB ) );
		}

		return HalfEdgeHandle.Invalid;
	}

	public bool GetVerticesConnectedToFace( FaceHandle hFace, out VertexHandle[] vertices )
	{
		return Topology.GetVerticesConnectedToFace( hFace, out vertices );
	}

	private HalfEdgeHandle GetFirstVertexInFace( FaceHandle hFace )
	{
		return Topology.GetFirstEdgeInFaceLoop( hFace );
	}

	private HalfEdgeHandle FindPreviousVertexInFace( HalfEdgeHandle hFaceVertex )
	{
		return Topology.FindPreviousEdgeInFaceLoop( hFaceVertex );
	}

	public void FindCornerVerticesForFace( FaceHandle hFace, float minCornerAngle, out List<VertexHandle> outCornerVertices )
	{
		var threshold = MathF.Cos( minCornerAngle.Clamp( 0.0f, 180.0f ).DegreeToRadian() );

		// Measure how sharply the boundary turns at each vertex, in winding order
		var candidates = new List<(VertexHandle Vertex, float Dot)>();

		var hStartFaceVertex = GetFirstVertexInFace( hFace );
		var hCurrentFaceVertex = hStartFaceVertex;
		var hPreviousFaceVertex = FindPreviousVertexInFace( hCurrentFaceVertex );
		var hNextFaceVertex = GetNextVertexInFace( hCurrentFaceVertex );

		do
		{
			var hVertexPrev = GetVertexConnectedToFaceVertex( hPreviousFaceVertex );
			var hVertexCurr = GetVertexConnectedToFaceVertex( hCurrentFaceVertex );
			var hVertexNext = GetVertexConnectedToFaceVertex( hNextFaceVertex );

			var posPrev = GetVertexPosition( hVertexPrev );
			var posCurr = GetVertexPosition( hVertexCurr );
			var posNext = GetVertexPosition( hVertexNext );

			var dirIn = (posCurr - posPrev).Normal;
			var dirOut = (posNext - posCurr).Normal;

			candidates.Add( (hVertexCurr, dirIn.Dot( dirOut )) );

			hPreviousFaceVertex = hCurrentFaceVertex;
			hCurrentFaceVertex = hNextFaceVertex;
			hNextFaceVertex = GetNextVertexInFace( hCurrentFaceVertex );
		}
		while ( hCurrentFaceVertex != hStartFaceVertex );

		outCornerVertices = candidates.Where( x => x.Dot <= threshold ).Select( x => x.Vertex ).ToList();

		// If too few corners pass the threshold (e.g. a quad with one corner flatter than
		// the minimum angle), fall back to the four sharpest turns so the face can still
		// be treated as a quad.
		if ( outCornerVertices.Count < 4 && candidates.Count >= 4 )
		{
			var sharpest = candidates.OrderBy( x => x.Dot ).Take( 4 ).Select( x => x.Vertex ).ToHashSet();
			outCornerVertices = candidates.Where( x => sharpest.Contains( x.Vertex ) ).Select( x => x.Vertex ).ToList();
		}
	}

	public void QuadSliceFaces( IReadOnlyList<FaceHandle> faces, int cutsX, int cutsY, float minCornerAngleDegrees, List<FaceHandle> outNewFaceList )
	{
		using var edit = BeginSubdivisionEdit();
		var numFaces = faces.Count;
		var newFaces = new List<FaceHandle>( numFaces * (cutsX + 1) * (cutsY + 1) );

		foreach ( var hFace in faces )
		{
			GetVerticesConnectedToFace( hFace, out var vertices );
			if ( vertices.Length != 4 )
			{
				// If the face isn't actually a quad, see if there are 4 distinct corner
				// vertices that can be identified based on the shape.
				FindCornerVerticesForFace( hFace, minCornerAngleDegrees, out var cornerVertices );

				vertices = cornerVertices.ToArray();
			}

			// If we didn't identify exactly 4 corner vertices the operation cannot be applied to the face
			if ( vertices.Length != 4 )
				continue;

			QuadSliceFace( hFace, vertices, cutsX, cutsY, newFaces );
		}

		// Mark the new faces as having their uv texture coordinates explicitly set so that the
		// texture parameters will be recomputed from the uvs.
		ComputeFaceTextureCoordinatesFromParameters( newFaces );

		if ( outNewFaceList is not null )
		{
			outNewFaceList.Clear();
			outNewFaceList.AddRange( newFaces );
		}
	}

	private bool QuadSliceFace( FaceHandle hFace, IReadOnlyList<VertexHandle> cornerVertices, int numCutsX, int numCutsY, List<FaceHandle> outNewFaces = null,
								  List<EdgeSpan> outEdgeSpansX = null, List<EdgeSpan> outEdgeSpansY = null, List<VertexHandle> outVertices = null, List<Vector2> outVertexParameters = null )

	{
		var hFaceVertices = new HalfEdgeHandle[4];

		if ( FindFaceVerticesInWindingOrder( hFace, cornerVertices, 4, hFaceVertices ) == false )
			return false;

		var edgeSpanX1 = new EdgeSpan();
		var edgeSpanX2 = new EdgeSpan();
		edgeSpanX1.InitializeFromFace( this, hFace, hFaceVertices[3], hFaceVertices[0] );
		edgeSpanX1.Reverse();
		edgeSpanX2.InitializeFromFace( this, hFace, hFaceVertices[1], hFaceVertices[2] );

		var edgeSpanY1 = new EdgeSpan();
		var edgeSpanY2 = new EdgeSpan();
		edgeSpanY1.InitializeFromFace( this, hFace, hFaceVertices[0], hFaceVertices[1] );
		edgeSpanY2.InitializeFromFace( this, hFace, hFaceVertices[2], hFaceVertices[3] );
		edgeSpanY2.Reverse();

		var edgeSpansX = new List<EdgeSpan>();
		edgeSpansX.EnsureCapacity( 2 + numCutsX );
		edgeSpansX.Add( edgeSpanX1 );

		var edgeSpansY = new List<EdgeSpan>();
		edgeSpansY.EnsureCapacity( 2 + numCutsY );
		edgeSpansY.Add( edgeSpanY1 );
		edgeSpansY.Add( edgeSpanY2 );

		if ( AddEdgesConnectingSpans( edgeSpansY, edgeSpansY.Count, numCutsX, edgeSpansX, outNewFaces ) == false )
			return false;

		edgeSpansX.Add( edgeSpanX2 );

		// Remove the last y edge span so that the new ones can be inserted before it.
		edgeSpansY.RemoveAt( edgeSpansY.Count - 1 );

		if ( AddEdgesConnectingSpans( edgeSpansX, edgeSpansX.Count, numCutsY, edgeSpansY, outNewFaces ) == false )
			return false;

		// Re-add the last x edge span
		edgeSpansY.Add( edgeSpanY2 );

		Assert.True( edgeSpansX.Count == (2 + numCutsX) );
		Assert.True( edgeSpansY.Count == (2 + numCutsY) );

		// Since the operation only adds new edges to faces, which creates 
		// one new face each time, the original face is still in use.
		outNewFaces?.Add( hFace );

		if ( outEdgeSpansX is not null )
		{
			outEdgeSpansX.Clear();
			outEdgeSpansX.AddRange( edgeSpansY );
		}

		if ( outEdgeSpansY is not null )
		{
			outEdgeSpansY.Clear();
			outEdgeSpansY.AddRange( edgeSpansX );
		}

		// If requested, get all of the vertices from the spans and 
		// optionally compute their [ 0, 1 ] coordinates within the quad.
		if ( outVertices is not null || outVertexParameters is not null )
		{
			var nNumTotalVertices = (2 + numCutsX) * (2 + numCutsY);

			var allVertices = new List<VertexHandle>( nNumTotalVertices );
			var vertexParameters = new List<Vector2>( nNumTotalVertices );

			var nNumSpansX = edgeSpansX.Count;
			for ( int iX = 0; iX < nNumSpansX; ++iX )
			{
				var edgeSpan = edgeSpansX[iX];
				var nNumSpanVertices = edgeSpan.NumVertices;

				for ( int iY = 0; iY < nNumSpanVertices; ++iY )
				{
					var hVertex = edgeSpan.GetVertex( iY );
					allVertices.Add( hVertex );
					vertexParameters.Add( new Vector2( iX / (float)(nNumSpansX - 1), iY / (float)(nNumSpanVertices - 1) ) );
				}
			}

			if ( outVertices is not null )
			{
				outVertices.Clear();
				outVertices.AddRange( allVertices );
			}

			if ( outVertexParameters is not null )
			{
				outVertexParameters.Clear();
				outVertexParameters.AddRange( vertexParameters );
			}
		}

		return true;
	}

	private FaceHandle FindFaceConnectingEdges( HalfEdgeHandle hEdgeA, HalfEdgeHandle hEdgeB )
	{
		return Topology.FindFaceConnectingFullEdges( hEdgeA, hEdgeB );
	}

	private void GetFaceTriangulatedPositions( FaceHandle hFace, Transform mTransform, out Vector3[] pOutPositions, out int[] pOutIndices )
	{
		pOutPositions = GetFaceVertexPositions( hFace, mTransform ).ToArray();
		pOutIndices = null;

		int nNumFaceVertices = pOutPositions.Length;
		if ( nNumFaceVertices < 3 )
			return;

		PlaneEquation( pOutPositions, out _, out _ );

		pOutIndices = Mesh.TriangulatePolygon( pOutPositions ).ToArray();
	}

	private bool IsFaceShapeValid( FaceHandle hFace )
	{
		if ( hFace == FaceHandle.Invalid )
			return false;

		GetFaceTriangulatedPositions( hFace, Transform.Zero, out var positions, out var indices );

		int nNumExpectedIndices = (positions.Length - 2) * 3;

		return indices.Length == nNumExpectedIndices;
	}

	public void RemoveBadFaces()
	{
		foreach ( var hFace in FaceHandles )
		{
			if ( IsFaceShapeValid( hFace ) )
				continue;

			if ( Topology.RemoveFace( hFace, true ) )
			{
				_detail?.Remove( hFace.Index );
				IsDirty = true;
			}
		}
	}

	/// <summary>
	/// Remove all invalid geometry from the mesh: degenerate faces, edges not attached
	/// to any face and vertices not attached to any edge.
	/// </summary>
	public void RemoveBadGeometry()
	{
		RemoveBadFaces();

		var wireEdges = Topology.HalfEdgeHandles
			.Where( h => h.Index < h.OppositeEdge.Index && !h.Face.IsValid && !h.OppositeEdge.Face.IsValid )
			.ToList();

		foreach ( var hEdge in wireEdges )
		{
			Topology.RemoveEdge( hEdge, true );
		}

		var freeVertices = Topology.VertexHandles
			.Where( v => !v.Edge.IsValid )
			.ToList();

		foreach ( var hVertex in freeVertices )
		{
			Topology.RemoveVertex( hVertex, true );
		}

		if ( wireEdges.Count > 0 || freeVertices.Count > 0 )
		{
			IsDirty = true;
		}
	}

	private bool AddEdgesConnectingSpans( IReadOnlyList<EdgeSpan> pEdgeSpans, int nNumSpans, int nNumEdgesToAdd, List<EdgeSpan> pOutEdgeSpans, List<FaceHandle> pOutNewFaces )
	{
		// Must have at least two spans
		if ( nNumSpans < 2 )
			return false;

		var pMesh = pEdgeSpans[0].Mesh;
		if ( pMesh is null )
			return false;

		// All spans must be from the same mesh
		for ( int iSpan = 0; iSpan < nNumSpans; ++iSpan )
		{
			if ( pEdgeSpans[iSpan].Mesh != pMesh )
				return false;
		}

		var newVerticesOnSpan = new int[nNumSpans][];

		// Add the required vertices to all of the spans
		for ( int iSpan = 0; iSpan < nNumSpans; ++iSpan )
		{
			pEdgeSpans[iSpan].AddVertices( nNumEdgesToAdd, out newVerticesOnSpan[iSpan] );
		}

		// Add edges between the new vertices on each successive pair of spans
		for ( int iEdgeToAdd = 0; iEdgeToAdd < nNumEdgesToAdd; ++iEdgeToAdd )
		{
			var hEdgeA = pEdgeSpans[0].GetEdge( newVerticesOnSpan[0][iEdgeToAdd] );
			var hVertexA = pEdgeSpans[0].GetVertex( newVerticesOnSpan[0][iEdgeToAdd] );

			var vertices = new List<VertexHandle>( nNumSpans )
			{
				hVertexA
			};

			for ( int iSpan = 1; iSpan < nNumSpans; ++iSpan )
			{
				var hEdgeB = pEdgeSpans[iSpan].GetEdge( newVerticesOnSpan[iSpan][iEdgeToAdd] );
				var hVertexB = pEdgeSpans[iSpan].GetVertex( newVerticesOnSpan[iSpan][iEdgeToAdd] );

				var hFace = pMesh.FindFaceConnectingEdges( hEdgeA, hEdgeB );
				if ( hFace == FaceHandle.Invalid )
					break;

				pMesh.AddEdgeToFace( hFace, hVertexA, hVertexB, out var hNewEdge );
				if ( hNewEdge == HalfEdgeHandle.Invalid )
					break;

				var hNewFace = pMesh.GetOppositeFaceConnectedToEdge( hNewEdge, hFace );
				if ( (hNewFace != FaceHandle.Invalid) && (pOutNewFaces is not null) )
				{
					pOutNewFaces.Add( hNewFace );
				}

				vertices.Add( hVertexB );

				hEdgeA = hEdgeB;
				hVertexA = hVertexB;
			}

			if ( (vertices.Count == nNumSpans) && (pOutEdgeSpans is not null) )
			{
				var pNewEdgeSpan = new EdgeSpan();
				pNewEdgeSpan.InitializeFromVertices( pMesh, vertices );
				pOutEdgeSpans.Add( pNewEdgeSpan );
			}
		}

		return true;
	}

	private bool FindFaceVerticesInWindingOrder( FaceHandle hFace, IReadOnlyList<VertexHandle> pVertices, int nNumVertices, HalfEdgeHandle[] pOutFaceVertices )
	{
		if ( nNumVertices <= 0 )
			return false;

		var faceVertices = new HalfEdgeHandle[nNumVertices];

		// Find the face vertices corresponding to the provided vertices
		for ( int i = 0; i < nNumVertices; ++i )
		{
			faceVertices[i] = FindFaceVertexConnectedToVertex( pVertices[i], hFace );
			if ( faceVertices[i] == HalfEdgeHandle.Invalid )
				return false;
		}

		int nVertexOut = 0;
		var hCurentFaceVertex = faceVertices[0];

		do
		{
			var nVertexIndex = Array.IndexOf( faceVertices, hCurentFaceVertex );
			if ( nVertexIndex != -1 )
			{
				pOutFaceVertices[nVertexOut++] = faceVertices[nVertexIndex];
			}

			// Stop once they have all been found
			if ( nVertexOut == nNumVertices )
				return true;

			hCurentFaceVertex = GetNextVertexInFace( hCurentFaceVertex );
		}
		while ( hCurentFaceVertex != faceVertices[0] );

		// Didn't find all the vertices in the face (this shouldn't happen).
		return false;
	}

	private void ApplyOffsetToFaceUVs( FaceHandle hFace, Vector2 vOffset )
	{
		GetFaceVerticesConnectedToFace( hFace, out var faceVertices );

		foreach ( var hVertex in faceVertices )
		{
			var uv = TextureCoord[hVertex];
			uv += vOffset;
			TextureCoord[hVertex] = uv;
		}
	}

	public void AverageEdgeUVs( IReadOnlyList<HalfEdgeHandle> edges )
	{
		if ( edges.Count <= 0 )
			return;

		foreach ( var hEdge in edges )
		{
			// Get the two faces connected to the edge
			Topology.GetFacesConnectedToFullEdge( hEdge, out var hFace1, out var hFace2 );

			// Get the two vertices connected to the edge
			GetVerticesConnectedToEdge( hEdge, out var hVertexA, out var hVertexB );

			// Get the two pairs of face vertices
			var hFaceVertexA1 = FindFaceVertexConnectedToVertex( hVertexA, hFace1 );
			var hFaceVertexA2 = FindFaceVertexConnectedToVertex( hVertexA, hFace2 );
			var hFaceVertexB1 = FindFaceVertexConnectedToVertex( hVertexB, hFace1 );
			var hFaceVertexB2 = FindFaceVertexConnectedToVertex( hVertexB, hFace2 );

			var uvA1 = TextureCoord[hFaceVertexA1];
			var uvA2 = TextureCoord[hFaceVertexA2];
			var uvB1 = TextureCoord[hFaceVertexB1];
			var uvB2 = TextureCoord[hFaceVertexB2];

			// Find the uv at the center of the edge on each face
			var uvCenterEdge1 = (uvA1 + uvB1) * 0.5f;
			var uvCenterEdge2 = (uvA2 + uvB2) * 0.5f;

			// Compute the integer offset that will place center of edge2 nearest the center of edge1 and
			// then apply that offset to all of the uvs in face2. Since the offset is an integer value 
			// and we apply the offset to all uvs of the face, this won't visually change the texturing.
			var delta = uvCenterEdge1 - uvCenterEdge2;
			var deltaX = (int)(delta.x + (delta.x < 0 ? -0.5f : 0.5f));
			var deltaY = (int)(delta.y + (delta.y < 0 ? -0.5f : 0.5f));
			ApplyOffsetToFaceUVs( hFace2, new Vector2( deltaX, deltaY ) );

			// Read the offset uv values
			var uvOffsetA1 = TextureCoord[hFaceVertexA1];
			var uvOffsetA2 = TextureCoord[hFaceVertexA2];
			var uvOffsetB1 = TextureCoord[hFaceVertexB1];
			var uvOffsetB2 = TextureCoord[hFaceVertexB2];

			// Compute the average for each vertex
			var averageA = (uvOffsetA1 + uvOffsetA2) * 0.5f;
			TextureCoord[hFaceVertexA1] = averageA;
			TextureCoord[hFaceVertexA2] = averageA;

			var averageB = (uvOffsetB1 + uvOffsetB2) * 0.5f;
			TextureCoord[hFaceVertexB1] = averageB;
			TextureCoord[hFaceVertexB2] = averageB;

			ComputeFaceTextureParametersFromCoordinates( new[] { hFace1, hFace2 } );
		}

		_isDirty = true;
	}

	public void AverageVertexUVs( IReadOnlyList<VertexHandle> vertices )
	{
		if ( vertices.Count <= 0 )
			return;

		foreach ( var hVertex in vertices )
		{
			// Get all of the faces connected to the vertex. We get the faces and then the face vertices
			// from the faces because there may be face vertices with no corresponding face for open 
			// edges and we only want the face vertices connected to valid faces.
			GetFacesConnectedToVertex( hVertex, out var connectedFaces );
			var numFaces = connectedFaces.Count;
			if ( numFaces <= 0 )
				continue;

			// Get the face vertices corresponding to each face
			var numFaceVertices = numFaces;
			var connectedFaceVertices = new HalfEdgeHandle[numFaceVertices];
			for ( int i = 0; i < numFaces; ++i )
			{
				connectedFaceVertices[i] = FindFaceVertexConnectedToVertex( hVertex, connectedFaces[i] );
			}

			// First offset the uvs of all of the faces (in 1 unit increments) connected to the vertex 
			// so that the uvs of face vertices connected to the target vertex are as close together as
			// possible. 
			var uv0 = TextureCoord[connectedFaceVertices[0]];

			for ( int i = 1; i < numFaceVertices; ++i )
			{
				var hFaceVertex = connectedFaceVertices[i];
				var hFace = connectedFaces[i];

				var uv = TextureCoord[hFaceVertex];
				var delta = uv0 - uv;
				var deltaX = (int)(delta.x + (delta.x < 0 ? -0.5f : 0.5f));
				var deltaY = (int)(delta.y + (delta.y < 0 ? -0.5f : 0.5f));
				ApplyOffsetToFaceUVs( hFace, new Vector2( deltaX, deltaY ) );
			}

			// Once the uvs have been moved to be as close as possible average the remaining difference
			var uvSum = Vector2.Zero;
			for ( int i = 0; i < numFaceVertices; ++i )
			{
				var hFaceVertex = connectedFaceVertices[i];
				var uv = TextureCoord[hFaceVertex];
				uvSum += uv;
			}

			var uvAverage = uvSum / numFaceVertices;

			for ( int i = 0; i < numFaceVertices; ++i )
			{
				var hFaceVertex = connectedFaceVertices[i];
				TextureCoord[hFaceVertex] = uvAverage;
			}

			ComputeFaceTextureParametersFromCoordinates( connectedFaces );
		}

		_isDirty = true;
	}

	public static void GetBestPlanesForEdgeBetweenFaces( PolygonMesh pMesh1, FaceHandle hFace1, Transform mLocalToWorld1,
										   PolygonMesh pMesh2, FaceHandle hFace2, Transform mLocalToWorld2,
										   out Plane pOutPlane1, out Plane pOutPlane2 )
	{
		var hEdge1 = HalfEdgeHandle.Invalid;
		var hEdge2 = HalfEdgeHandle.Invalid;

		if ( pMesh1 == pMesh2 )
		{
			var hSharedEdge = pMesh1.FindEdgeConnectingFaces( hFace1, hFace2 );
			if ( hSharedEdge != HalfEdgeHandle.Invalid )
			{
				hEdge1 = hSharedEdge;
				hEdge2 = hSharedEdge;
			}
		}

		if ( hEdge1 == HalfEdgeHandle.Invalid )
		{
			if ( !GetNearestEdgesBetweenFaces( pMesh1, hFace1, mLocalToWorld1, pMesh2, hFace2, mLocalToWorld2, out hEdge1, out hEdge2 ) )
			{
				pMesh1.GetFacePlane( hFace1, mLocalToWorld1, out pOutPlane1 );
				pMesh2.GetFacePlane( hFace2, mLocalToWorld2, out pOutPlane2 );
				return;
			}
		}

		pMesh1.GetFacePlaneUsingEdge( hFace1, hEdge1, mLocalToWorld1, out pOutPlane1 );
		pMesh2.GetFacePlaneUsingEdge( hFace2, hEdge2, mLocalToWorld2, out pOutPlane2 );
	}

	public static bool GetNearestEdgesBetweenFaces( PolygonMesh pMesh1, FaceHandle hFace1, Transform mLocalToWorld1,
									PolygonMesh pMesh2, FaceHandle hFace2, Transform mLocalToWorld2,
									out HalfEdgeHandle pOutEdge1, out HalfEdgeHandle pOutEdge2 )
	{
		pOutEdge1 = HalfEdgeHandle.Invalid;
		pOutEdge2 = HalfEdgeHandle.Invalid;

		pMesh1.GetEdgesConnectedToFace( hFace1, out var edgesForFace1 );
		pMesh2.GetEdgesConnectedToFace( hFace2, out var edgesForFace2 );

		var nNumEdgesForFace1 = edgesForFace1.Count;
		var nNumEdgesForFace2 = edgesForFace2.Count;

		var flBestDistSq = 3.402823466e+38F;
		var bFound = false;

		for ( int iEdge1 = 0; iEdge1 < nNumEdgesForFace1; ++iEdge1 )
		{
			var hEdge1 = edgesForFace1[iEdge1];
			pMesh1.GetEdgeVertexPositions( hEdge1, mLocalToWorld1, out var vEdge1PosA, out var vEdge1PosB );
			var vEdge1Norm = (vEdge1PosB - vEdge1PosA).Normal;

			for ( int iEdge2 = 0; iEdge2 < nNumEdgesForFace2; ++iEdge2 )
			{
				var hEdge2 = edgesForFace2[iEdge2];

				pMesh2.GetEdgeVertexPositions( hEdge2, mLocalToWorld2, out var vEdge2PosA, out var vEdge2PosB );
				var vEdge2Norm = (vEdge2PosB - vEdge2PosA).Normal;

				var flDot = vEdge1Norm.Dot( vEdge2Norm );
				if ( MathF.Abs( flDot ) >= 0.95f )
				{
					CalcLineToLineIntersectionSegment( vEdge1PosA, vEdge1PosB, vEdge2PosA, vEdge2PosB, out var vDistA, out var vDistB );

					float flDistSq = (vDistA - vDistB).LengthSquared;
					if ( flDistSq < flBestDistSq )
					{
						flBestDistSq = flDistSq;
						pOutEdge1 = hEdge1;
						pOutEdge2 = hEdge2;
						bFound = true;
					}
				}
			}
		}

		return bFound;
	}

	private static bool CalcLineToLineIntersectionSegment( Vector3 pt1, Vector3 pt2, Vector3 pt3, Vector3 pt4, out Vector3 s1, out Vector3 s2 )
	{
		s1 = default;
		s2 = default;

		var p13 = new Vector3( pt1.x - pt3.x, pt1.y - pt3.y, pt1.z - pt3.z );
		var p43 = new Vector3( pt4.x - pt3.x, pt4.y - pt3.y, pt4.z - pt3.z );
		var p21 = new Vector3( pt2.x - pt1.x, pt2.y - pt1.y, pt2.z - pt1.z );

		const float eps = 0.000001f;

		if ( MathF.Abs( p43.x ) < eps && MathF.Abs( p43.y ) < eps && MathF.Abs( p43.z ) < eps )
			return false;

		if ( MathF.Abs( p21.x ) < eps && MathF.Abs( p21.y ) < eps && MathF.Abs( p21.z ) < eps )
			return false;

		var d1343 = p13.x * p43.x + p13.y * p43.y + p13.z * p43.z;
		var d4321 = p43.x * p21.x + p43.y * p21.y + p43.z * p21.z;
		var d1321 = p13.x * p21.x + p13.y * p21.y + p13.z * p21.z;
		var d4343 = p43.x * p43.x + p43.y * p43.y + p43.z * p43.z;
		var d2121 = p21.x * p21.x + p21.y * p21.y + p21.z * p21.z;

		var denom = d2121 * d4343 - d4321 * d4321;
		if ( MathF.Abs( denom ) < eps )
			return false;

		var numer = d1343 * d4321 - d1321 * d4343;
		var t1 = numer / denom;
		var t2 = (d1343 + d4321 * t1) / d4343;

		s1.x = pt1.x + t1 * p21.x;
		s1.y = pt1.y + t1 * p21.y;
		s1.z = pt1.z + t1 * p21.z;
		s2.x = pt3.x + t2 * p43.x;
		s2.y = pt3.y + t2 * p43.y;
		s2.z = pt3.z + t2 * p43.z;

		return true;
	}

	private static void CalcClosestPointOnLineSegment( Vector3 P, Vector3 A, Vector3 B, out Vector3 closest, out float t )
	{
		var dir = B - A;
		var div = dir.Dot( dir );
		t = (div < 0.00001f) ? 0.0f : Math.Clamp( dir.Dot( P - A ) / div, 0.0f, 1.0f );
		closest = A + dir * t;
	}

	public void GetFacePlaneUsingEdge( FaceHandle hFace, HalfEdgeHandle hEdge, Transform transform, out Plane outPlane )
	{
		GetVerticesConnectedToEdge( hEdge, hFace, out var hVertA, out var hVertB );
		GetVertexPosition( hVertA, transform, out var vPosA );
		GetVertexPosition( hVertB, transform, out var vPosB );

		var line = new Line( vPosA, vPosB );
		var positions = GetFaceVertexPositions( hFace, transform ).ToArray();
		var nNumVertices = positions.Length;

		var flMaxDist = 0.0f;
		var vFurthestPoint = vPosA;

		for ( var i = 0; i < nNumVertices; ++i )
		{
			var flDist = line.Distance( positions[i] );
			if ( flDist > flMaxDist )
			{
				flMaxDist = flDist;
				vFurthestPoint = positions[i];
			}
		}

		var vEdgeDir = (vPosB - vPosA).Normal;
		var vOtherPointDir = (vFurthestPoint - vPosA).Normal;
		var vNormal = vEdgeDir.Cross( vOtherPointDir ).Normal;
		outPlane = new Plane( vPosA, vNormal );
	}

	private void GetFacePlane( FaceHandle hFace, Transform transform, out Plane pOutPlane )
	{
		var positions = GetFaceVertexPositions( hFace, transform ).ToArray();
		PlaneEquation( positions, out var normal, out var distance );
		pOutPlane = new Plane( normal, -distance );
	}

	private static void AccumulateNewellPair( ref Vector3 vNormal, in Vector3 pU, in Vector3 pV )
	{
		vNormal.x += (pU.y - pV.y) * (pU.z + pV.z);
		vNormal.y += (pU.z - pV.z) * (pU.x + pV.x);
		vNormal.z += (pU.x - pV.x) * (pU.y + pV.y);
	}

	private static void FinaliseNewellNormal( in Vector3 vNormal, in Vector3 refpt, int count, out Vector3 pOutNormal, out float pOutPlaneDistance )
	{
		var len = vNormal.Length + 1.192092896e-07F;
		pOutNormal = vNormal * (1.0f / len);
		len *= count;
		pOutPlaneDistance = -Vector3.Dot( refpt, vNormal ) / len;
	}

	private static void PlaneEquation( IReadOnlyList<Vector3> pVerts, out Vector3 pOutNormal, out float pOutPlaneDistance )
	{
		var refpt = Vector3.Zero;
		var vNormal = Vector3.Zero;
		var nVertCount = pVerts.Count;

		for ( var i = 0; i < nVertCount; i++ )
		{
			var pU = pVerts[i];
			AccumulateNewellPair( ref vNormal, pU, pVerts[(i + 1) % nVertCount] );
			refpt += pU;
		}

		FinaliseNewellNormal( vNormal, refpt, nVertCount, out pOutNormal, out pOutPlaneDistance );
	}

	// Computes the Newell normal directly from face topology without allocating.
	private void PlaneEquation( FaceHandle hFace, out Vector3 pOutNormal, out float pOutPlaneDistance )
	{
		if ( !hFace.IsValid || !hFace.Edge.IsValid )
		{
			pOutNormal = default;
			pOutPlaneDistance = 0;
			return;
		}

		var vNormal = Vector3.Zero;
		var refpt = Vector3.Zero;
		int count = 0;
		var first = Vector3.Zero;
		var prev = Vector3.Zero;

		var edge = hFace.Edge;
		do
		{
			var pos = Positions[edge.Vertex];

			if ( count == 0 )
			{
				first = prev = pos;
			}
			else
			{
				AccumulateNewellPair( ref vNormal, prev, pos );
			}

			refpt += pos;
			prev = pos;
			count++;
			edge = edge.NextEdge;
		}
		while ( edge != hFace.Edge );

		AccumulateNewellPair( ref vNormal, prev, first );

		FinaliseNewellNormal( vNormal, refpt, count, out pOutNormal, out pOutPlaneDistance );
	}

	private void ClearCornerNormals( HalfEdgeHandle first )
	{
		var edge = first;
		do
		{
			CornerNormals[edge] = default;
			edge = edge.NextEdge;
		} while ( edge != first );
	}

	internal Vector3 ComputeFaceVertexNormal( HalfEdgeHandle hTargetFaceVertex )
	{
		if ( CornerNormals?[hTargetFaceVertex] is { LengthSquared: > 0 } normalOverride )
			return normalOverride;

		var hFirstFaceVertex = hTargetFaceVertex;
		var hLastFaceVertex = hTargetFaceVertex;
		var hCurrentFaceVertex = hTargetFaceVertex;
		var foundHardEdge = false;

		do
		{
			var hNextFaceVertex = GetNextFaceVertexConnectedToVertex( hCurrentFaceVertex );
			var hEdge = Topology.GetFullEdgeForHalfEdge( hNextFaceVertex );

			if ( !foundHardEdge )
			{
				hLastFaceVertex = hNextFaceVertex;
			}

			if ( !IsEdgeSmooth( hEdge ) )
			{
				foundHardEdge = true;
				hFirstFaceVertex = hNextFaceVertex;
			}

			hCurrentFaceVertex = hNextFaceVertex;
		}
		while ( hCurrentFaceVertex != hTargetFaceVertex );

		var normal = Vector3.Zero;
		hCurrentFaceVertex = hFirstFaceVertex;
		do
		{
			var hFace = hCurrentFaceVertex.Face;
			if ( hFace.IsValid )
			{
				ComputeFaceNormal( hFace, out var faceNormal );
				normal += faceNormal;
			}

			hCurrentFaceVertex = GetNextFaceVertexConnectedToVertex( hCurrentFaceVertex );
		}
		while ( hCurrentFaceVertex != hLastFaceVertex );

		return normal.Normal;
	}

	static void CalcTriangleTangentSpace( Vector3 p0, Vector3 p1, Vector3 p2, Vector2 t0, Vector2 t1, Vector2 t2, out Vector3 sVect, out Vector3 tVect )
	{
		const float eps = 1e-12f;

		sVect = Vector3.Zero;
		tVect = Vector3.Zero;

		float ds1 = t1.x - t0.x, dt1 = t1.y - t0.y;
		float ds2 = t2.x - t0.x, dt2 = t2.y - t0.y;

		Vector3 edge01, edge02, cross;

		edge01 = new Vector3( p1.x - p0.x, ds1, dt1 );
		edge02 = new Vector3( p2.x - p0.x, ds2, dt2 );

		cross = Vector3.Cross( edge01, edge02 );
		if ( MathF.Abs( cross.x ) > eps )
		{
			sVect.x += -cross.y / cross.x;
			tVect.x += -cross.z / cross.x;
		}

		edge01 = new Vector3( p1.y - p0.y, ds1, dt1 );
		edge02 = new Vector3( p2.y - p0.y, ds2, dt2 );

		cross = Vector3.Cross( edge01, edge02 );
		if ( MathF.Abs( cross.x ) > eps )
		{
			sVect.y += -cross.y / cross.x;
			tVect.y += -cross.z / cross.x;
		}

		edge01 = new Vector3( p1.z - p0.z, ds1, dt1 );
		edge02 = new Vector3( p2.z - p0.z, ds2, dt2 );

		cross = Vector3.Cross( edge01, edge02 );
		if ( MathF.Abs( cross.x ) > eps )
		{
			sVect.z += -cross.y / cross.x;
			tVect.z += -cross.z / cross.x;
		}

		if ( sVect.LengthSquared > 0.0f ) sVect = sVect.Normal;
		if ( tVect.LengthSquared > 0.0f ) tVect = tVect.Normal;
	}

	bool ComputeTangentSpaceForFaceVertex( HalfEdgeHandle targetHalfEdge, HalfEdgeHandle prevHalfEdge, out Vector3 tangentU, out Vector3 tangentV )
	{
		tangentU = Vector3.Zero;
		tangentV = Vector3.Zero;

		var face = Topology.GetFaceConnectedToHalfEdge( targetHalfEdge );
		if ( face == FaceHandle.Invalid )
			return false;

		Span<Vector3> positions = stackalloc Vector3[3];
		Span<Vector2> texcoords = stackalloc Vector2[3];

		positions[0] = Positions[GetVertexConnectedToFaceVertex( targetHalfEdge )];
		texcoords[0] = TextureCoord[targetHalfEdge];

		positions[1] = Positions[GetVertexConnectedToFaceVertex( prevHalfEdge )];
		texcoords[1] = TextureCoord[prevHalfEdge];

		var prevToTarget = (positions[0] - positions[1]).Normal;
		var currentHalfEdge = GetNextVertexInFace( targetHalfEdge );
		do
		{
			positions[2] = Positions[GetVertexConnectedToFaceVertex( currentHalfEdge )];
			texcoords[2] = TextureCoord[currentHalfEdge];

			var targetToCurrent = (positions[2] - positions[0]).Normal;
			if ( Vector3.Dot( targetToCurrent, prevToTarget ) < CollinearTolerance )
				break;

			currentHalfEdge = GetNextVertexInFace( currentHalfEdge );
		}
		while ( currentHalfEdge != targetHalfEdge );

		CalcTriangleTangentSpace( positions[0], positions[1], positions[2], texcoords[0], texcoords[1], texcoords[2], out tangentU, out tangentV );

		return true;
	}

	static void BuildBasis( Vector3 normal, out Vector3 tangent, out Vector3 bitangent )
	{
		tangent = Vector3.Cross( MathF.Abs( normal.z ) < 0.999f ? Vector3.Up : Vector3.Left, normal ).Normal;
		bitangent = Vector3.Cross( normal, tangent );
	}

	static void CalcTangentAndFlipFromBasis( Vector3 inTangentU, Vector3 inTangentV, Vector3 normal, out Vector4 tangent )
	{
		var tangentU = inTangentU;
		var tangentV = inTangentV;

		if ( tangentU.Length < 1e-12f || tangentV.Length < 1e-12f )
		{
			BuildBasis( normal, out tangentU, out tangentV );
		}

		var crossUV = Vector3.Cross( tangentU, tangentV );
		var isLeftHanded = Vector3.Dot( crossUV, normal ) < 0.0f;
		var orthoU = Vector3.Cross( normal, tangentU );
		var tangentFromU = Vector3.Cross( orthoU, normal ).Normal;
		var tangentFromV = isLeftHanded ? Vector3.Cross( normal, tangentV ) : Vector3.Cross( tangentV, normal );
		tangentFromV = tangentFromV.Normal;
		var finalTangent = (tangentFromU + tangentFromV).Normal;
		tangent = new Vector4( finalTangent.x, finalTangent.y, finalTangent.z, isLeftHanded ? -1.0f : 1.0f );
	}

	public HalfEdgeHandle GetOppositeHalfEdge( HalfEdgeHandle hEdge )
	{
		if ( !hEdge.IsValid )
			return HalfEdgeHandle.Invalid;

		return Topology.GetOppositeHalfEdge( hEdge );
	}

	public enum ExtentType
	{
		XMin,
		XMax,
		YMin,
		YMax,
		ZMin,
		ZMax
	}

	public class FaceExtents
	{
		private readonly Vector3[] _extents = new Vector3[6];

		public FaceExtents()
		{
			for ( int i = 0; i < _extents.Length; i++ )
			{
				_extents[i] = i % 2 == 0 ? new Vector3( float.MaxValue, float.MaxValue, float.MaxValue ) :
					new Vector3( float.MinValue, float.MinValue, float.MinValue );
			}
		}

		public void AddPoint( Vector3 position )
		{
			if ( position.x < _extents[(int)ExtentType.XMin].x ) _extents[(int)ExtentType.XMin] = position;
			if ( position.x > _extents[(int)ExtentType.XMax].x ) _extents[(int)ExtentType.XMax] = position;
			if ( position.y < _extents[(int)ExtentType.YMin].y ) _extents[(int)ExtentType.YMin] = position;
			if ( position.y > _extents[(int)ExtentType.YMax].y ) _extents[(int)ExtentType.YMax] = position;
			if ( position.z < _extents[(int)ExtentType.ZMin].z ) _extents[(int)ExtentType.ZMin] = position;
			if ( position.z > _extents[(int)ExtentType.ZMax].z ) _extents[(int)ExtentType.ZMax] = position;
		}

		public Vector3 Get( ExtentType type ) => _extents[(int)type];

		public void AddExtents( FaceExtents other )
		{
			if ( other._extents[(int)ExtentType.XMin].x < _extents[(int)ExtentType.XMin].x )
				_extents[(int)ExtentType.XMin] = other._extents[(int)ExtentType.XMin];

			if ( other._extents[(int)ExtentType.XMax].x > _extents[(int)ExtentType.XMax].x )
				_extents[(int)ExtentType.XMax] = other._extents[(int)ExtentType.XMax];

			if ( other._extents[(int)ExtentType.YMin].y < _extents[(int)ExtentType.YMin].y )
				_extents[(int)ExtentType.YMin] = other._extents[(int)ExtentType.YMin];

			if ( other._extents[(int)ExtentType.YMax].y > _extents[(int)ExtentType.YMax].y )
				_extents[(int)ExtentType.YMax] = other._extents[(int)ExtentType.YMax];

			if ( other._extents[(int)ExtentType.ZMin].z < _extents[(int)ExtentType.ZMin].z )
				_extents[(int)ExtentType.ZMin] = other._extents[(int)ExtentType.ZMin];

			if ( other._extents[(int)ExtentType.ZMax].z > _extents[(int)ExtentType.ZMax].z )
				_extents[(int)ExtentType.ZMax] = other._extents[(int)ExtentType.ZMax];
		}
	}

	public static void GetTextureExtents( Vector4 vAxisU, Vector4 vAxisV, Vector2 vScale, FaceExtents extents, out Vector2 topLeft, out Vector2 bottomRight )
	{
		bool first = true;
		topLeft = Vector2.Zero;
		bottomRight = Vector2.Zero;

		for ( var nPoint = 0; nPoint < 6; nPoint++ )
		{
			var test = new Vector2( Vector3.Dot( extents.Get( (ExtentType)nPoint ), (Vector3)vAxisU ) / vScale.x,
				Vector3.Dot( extents.Get( (ExtentType)nPoint ), (Vector3)vAxisV ) / vScale.y );

			if ( (test.x < topLeft.x) || first )
				topLeft.x = test.x;

			if ( (test.y < topLeft.y) || first )
				topLeft.y = test.y;

			if ( (test.x > bottomRight.x) || first )
				bottomRight.x = test.x;

			if ( (test.y > bottomRight.y) || first )
				bottomRight.y = test.y;

			first = false;
		}
	}

	public enum TextureJustification
	{
		None = 0,
		Top,
		Bottom,
		Left,
		Center,
		Right,
		Fit,
		FitX,
		FitY,
	};

	void JustifyTextureUsingExtents( TextureJustification eJustification, FaceExtents Extents, Vector2 vTextureDimensions, ref Vector4 vAxisU, ref Vector4 vAxisV, ref Vector2 vScale )
	{
		if ( vScale.x.AlmostEqual( 0.0f ) )
			vScale.x = 512;

		if ( vScale.y.AlmostEqual( 0.0f ) )
			vScale.y = 512;

		if ( eJustification == TextureJustification.None )
		{
			vAxisU.w = 0;
			vAxisV.w = 0;
			return;
		}

		if ( eJustification == TextureJustification.Fit ||
			 eJustification == TextureJustification.FitX )
		{
			vScale.x = 1.0f;
		}

		if ( eJustification == TextureJustification.Fit ||
			 eJustification == TextureJustification.FitY )
		{
			vScale.y = 1.0f;
		}

		GetTextureExtents( vAxisU, vAxisV, vScale, Extents, out var topLeft, out var bottomRight );

		var Center = new Vector2( (topLeft.x + bottomRight.x) / 2, (topLeft.y + bottomRight.y) / 2 );

		switch ( eJustification )
		{
			case TextureJustification.Top:
				{
					vAxisV.w = -topLeft.y;
					break;
				}

			case TextureJustification.Bottom:
				{
					vAxisV.w = -bottomRight.y + vTextureDimensions.y;
					break;
				}

			case TextureJustification.Left:
				{
					vAxisU.w = -topLeft.x;
					break;
				}

			case TextureJustification.Right:
				{
					vAxisU.w = -bottomRight.x + vTextureDimensions.x;
					break;
				}

			case TextureJustification.Center:
				{
					vAxisU.w = -Center.x + (vTextureDimensions.x * 0.5f);
					vAxisV.w = -Center.y + (vTextureDimensions.y * 0.5f);
					break;
				}

			case TextureJustification.Fit:
			case TextureJustification.FitX:
			case TextureJustification.FitY:
				{
					if ( eJustification != TextureJustification.FitX )
					{
						vScale.y *= (bottomRight.y - topLeft.y) / vTextureDimensions.y;
					}
					if ( eJustification != TextureJustification.FitY )
					{
						vScale.x *= (bottomRight.x - topLeft.x) / vTextureDimensions.x;
					}

					JustifyTextureUsingExtents( TextureJustification.Top, Extents, vTextureDimensions, ref vAxisU, ref vAxisV, ref vScale );
					JustifyTextureUsingExtents( TextureJustification.Left, Extents, vTextureDimensions, ref vAxisU, ref vAxisV, ref vScale );

					break;
				}
		}
	}

	public void JustifyFaceTextureParameters( IEnumerable<FaceHandle> hFaces, TextureJustification justification, FaceExtents extents )
	{
		var textureSizes = Materials.Select( CalculateTextureSize ).ToArray();
		JustifyFaceTextureParameters( hFaces, justification, Transform, textureSizes, extents );
	}

	private void JustifyFaceTextureParameters( IEnumerable<FaceHandle> hFaces, TextureJustification justification, Transform transform, IReadOnlyList<Vector2> textureSizes, FaceExtents extents )
	{
		foreach ( var hFace in hFaces )
		{
			var faceExtents = extents;
			if ( faceExtents is null )
			{
				faceExtents = new FaceExtents();
				UnionExtentsForFaces( new[] { hFace }, transform, faceExtents );
			}

			var offset = TextureOffset[hFace];
			var axisU = new Vector4( TextureUAxis[hFace], offset.x );
			var axisV = new Vector4( TextureVAxis[hFace], offset.y );
			var scale = TextureScale[hFace];
			var materialIndex = MaterialIndex[hFace];
			var textureSize = materialIndex >= 0 && materialIndex < textureSizes.Count ? textureSizes[materialIndex] : DefaultTextureSize;

			JustifyTextureUsingExtents( justification, faceExtents, textureSize, ref axisU, ref axisV, ref scale );
			SetFaceTextureParameters( hFace, axisU, axisV, scale );
		}
	}

	public void UnionExtentsForFaces( IEnumerable<FaceHandle> hFaces, Transform transform, FaceExtents extents )
	{
		if ( extents is null )
			return;

		foreach ( var hFace in hFaces )
		{
			var positions = GetFaceVertexPositions( hFace, transform );
			foreach ( var position in positions )
				extents.AddPoint( position );
		}
	}

	private HalfEdgeHandle FindProceedingHalfEdgeEndingAtVertex( HalfEdgeHandle hStartEdge, VertexHandle hEndVertex )
	{
		var hCurrentEdge = hStartEdge;
		var hIncomingEdge = HalfEdgeHandle.Invalid;

		do
		{
			if ( Topology.GetEndVertexConnectedToEdge( hCurrentEdge ) == hEndVertex )
			{
				hIncomingEdge = hCurrentEdge;
			}

			hCurrentEdge = Topology.GetNextEdgeInFaceLoop( hCurrentEdge );
		}
		while ( hCurrentEdge != hStartEdge );

		return hIncomingEdge;
	}

	private bool GetFaceVertexPositionsStartingAtVertex( HalfEdgeHandle hFaceVertex, Vector3[] outVertexPositions )
	{
		var maxVertices = outVertexPositions.Length;
		var sum = Vector3.Zero;

		// Iterate all of the vertices in face of the specified face
		var hFirstFaceVertex = hFaceVertex;
		var hCurrentFaceVertex = hFirstFaceVertex;
		var numVertices = 0;

		do
		{
			if ( numVertices < maxVertices )
			{
				var hVertex = GetVertexConnectedToFaceVertex( hCurrentFaceVertex );
				var position = GetVertexPosition( hVertex );
				outVertexPositions[numVertices] = position;
				sum += position;
			}
			++numVertices;

			hCurrentFaceVertex = GetNextVertexInFace( hCurrentFaceVertex );
		}
		while ( hCurrentFaceVertex != hFirstFaceVertex );

		return numVertices <= maxVertices;
	}

	void WriteFaceVertices( FaceHandle face, Span<MeshVertex> vertices )
	{
		var flat = FlatShading && CornerNormals is null;
		var normal = Vector3.Zero;
		if ( flat )
		{
			ComputeFaceNormal( face, out normal );
			normal = normal.Normal;
		}

		// Walk the loop once, carrying the previous corner for the tangent basis.
		var previous = face.Edge;
		for ( int i = 1; i <= vertices.Length; i++ )
		{
			var edge = previous.NextEdge;
			vertices[i == vertices.Length ? 0 : i] = GetCorner( edge, previous, flat ? normal : ComputeFaceVertexNormal( edge ) );
			previous = edge;
		}
	}

	MeshVertex GetCorner( HalfEdgeHandle edge ) => GetCorner( edge, FindPreviousVertexInFace( edge ), ComputeFaceVertexNormal( edge ) );

	MeshVertex GetCorner( HalfEdgeHandle edge, HalfEdgeHandle previous, Vector3 normal )
	{
		ComputeTangentSpaceForFaceVertex( edge, previous, out var u, out var v );
		CalcTangentAndFlipFromBasis( u, v, normal, out var tangent );

		return new MeshVertex( Positions[edge.Vertex], normal, tangent, TextureCoord[edge], Blends[edge], Colors[edge] )
		{
			LightmapUv = _lightmapUvs.GetValueOrDefault( edge ),
			SecondaryBlend = SecondaryBlends?[edge] ?? default
		};
	}

	BBox UpdateSubdivisionBounds( FaceHandle face, ReadOnlySpan<MeshVertex> samples )
	{
		var bounds = new BBox( samples[0].Position, samples[0].Position );
		foreach ( ref readonly var sample in samples ) bounds = bounds.AddPoint( sample.Position );
		_subdivisionBounds ??= [];
		_subdivisionBounds[face.Index] = bounds;
		return bounds;
	}

	// Both the live model and the standalone bake use the same vertices and triangle order.
	// Only the live model needs picking, collision and paint bookkeeping.
	void TriangulateFaceInto( FaceHandle face, List<MeshVertex> vertices, List<int> indices, Submesh live = null )
	{
		int count = Topology.ComputeNumEdgesInFace( face );
		if ( count < 3 ) return;

		int start = vertices.Count;
		int collisionStart = _meshVertices.Count;
		int indexStart = _meshIndices.Count;
		int renderIndexStart = indices.Count;

		if ( GetSubdivisionLevel( face ) is > 0 and var level )
		{
			var grid = GridFor( face, level );
			CollectionsMarshal.SetCount( vertices, start + grid.VertexCount );
			var samples = CollectionsMarshal.AsSpan( vertices )[start..];
			EvaluateSubdivision( face, grid, samples );
			if ( live is not null ) UpdateSubdivisionBounds( face, samples );
			indices.EnsureCapacity( indices.Count + grid.QuadCount * 6 );
			for ( int i = 0; i < grid.QuadCount; i++ )
			{
				var (a, b, c, d) = grid.Quad( i );
				Triangle( a, b, c );
				Triangle( c, d, a );
			}
		}
		else
		{
			Span<Vector3> positions = count <= 128 ? stackalloc Vector3[count] : new Vector3[count];
			var edge = face.Edge;
			for ( int i = 0; i < count; i++, edge = edge.NextEdge )
				positions[i] = Positions[edge.Vertex];

			Span<int> scratch = count <= 64 ? stackalloc int[(count - 2) * 3] : default;
			var triangles = TriangulateLocalFace( positions, scratch );
			if ( live is not null && triangles.Length != (count - 2) * 3 )
				_badFaces.Add( face );

			if ( triangles.Length < 3 || triangles.Length % 3 != 0 ) return;

			CollectionsMarshal.SetCount( vertices, start + count );
			WriteFaceVertices( face, CollectionsMarshal.AsSpan( vertices )[start..] );

			for ( int i = 0; i < triangles.Length; i += 3 )
				Triangle( triangles[i], triangles[i + 1], triangles[i + 2] );
		}

		if ( live is null ) return;

		_meshVertices.EnsureCapacity( collisionStart + vertices.Count - start );
		for ( int i = start; i < vertices.Count; i++ )
			_meshVertices.Add( vertices[i].Position );

		_meshFaces.Add( new FaceMesh
		{
			FaceIndex = face.Index,
			VertexCount = vertices.Count - start,
			IndexCount = _meshIndices.Count - indexStart,
			VertexStart = collisionStart,
			RenderStart = start,
			RenderIndexStart = renderIndexStart,
			SubmeshIndex = live.Index,
			IndexStart = indexStart,
		} );

		void Triangle( int a, int b, int c )
		{
			var span = CollectionsMarshal.AsSpan( vertices );
			ref var va = ref span[start + a];
			ref var vb = ref span[start + b];
			ref var vc = ref span[start + c];
			float area = Vector3.Cross( vb.Position - va.Position, vc.Position - va.Position ).Length * 0.5f;
			if ( area.AlmostEqual( 0.0f ) ) return;

			indices.Add( start + a );
			indices.Add( start + b );
			indices.Add( start + c );
			if ( live is null ) return;

			_meshIndices.Add( collisionStart + a );
			_meshIndices.Add( collisionStart + b );
			_meshIndices.Add( collisionStart + c );

			float uvArea = CalculateTriangleAreaUV( va.Texcoord, vb.Texcoord, vc.Texcoord );
			if ( uvArea > 0.0f ) live.UvDensity.Add( MathF.Sqrt( area / uvArea ) );
		}
	}

	private static float CalculateTriangleAreaUV( Vector2 a, Vector2 b, Vector2 c )
	{
		return 0.5f * MathF.Abs( -b.x * a.y + c.x * a.y + a.x * b.y - c.x * b.y - a.x * c.y + b.x * c.y );
	}

	internal void DrawSelection( ToolRenderContext context )
	{
		context.DrawIndexedTriangles( CollectionsMarshal.AsSpan( _meshVertices ), CollectionsMarshal.AsSpan( _meshIndices ), SelectionMaterial );
	}

	static Material SelectionMaterial => field ??= Material.Load( "materials/tools/selection_overlay.vmat" );

	/// <summary>Append the face's triangulated positions to an existing world-space triangle list.</summary>
	public void AppendFaceVertices( FaceHandle face, Transform transform, List<Vector3> positions )
	{
		if ( !TryGetFaceMesh( face, out var range ) ) return;

		positions.EnsureCapacity( positions.Count + range.IndexCount );
		var end = range.IndexStart + range.IndexCount;
		for ( var i = range.IndexStart; i < end; i++ )
			positions.Add( transform.PointToWorld( _meshVertices[_meshIndices[i]] ) );
	}

	public Vertex[] CreateFace( FaceHandle hFace, Transform transform, Color color )
	{
		if ( !TryGetFaceMesh( hFace, out var faceMesh ) )
			return null;

		return Enumerable.Range( faceMesh.IndexStart, faceMesh.IndexCount )
					.Select( x => new Vertex( transform.PointToWorld( _meshVertices[_meshIndices[x]] ), color ) )
					.ToArray();
	}

	bool FindCutEdgeIntersection( VertexHandle hVertex, Vector3 targetPosition, out HalfEdgeHandle outEdge, out FaceHandle outFace, out Vector3 outPosition )
	{
		outEdge = HalfEdgeHandle.Invalid;
		outFace = FaceHandle.Invalid;
		outPosition = default;

		GetVertexPosition( hVertex, Transform.Zero, out var vCurrentPosition );
		var vDir = (targetPosition - vCurrentPosition).Normal;

		GetFacesConnectedToVertex( hVertex, out var connectedFaces );

		var flMinDistance = float.MaxValue;

		foreach ( var face in connectedFaces )
		{
			if ( !FindCutEdgeIntersectionInFace( face, vCurrentPosition, vDir, hVertex, HalfEdgeHandle.Invalid, out var edge, out var position ) )
				continue;

			var distance = position.DistanceSquared( targetPosition );
			if ( distance < flMinDistance )
			{
				outFace = face;
				outEdge = edge;
				outPosition = position;
				flMinDistance = distance;
			}
		}

		return outFace.IsValid;
	}

	bool FindCutEdgeIntersectionInFace( FaceHandle face, Vector3 position, Vector3 direction, VertexHandle vertex, HalfEdgeHandle entry, out HalfEdgeHandle outEdge, out Vector3 outPosition )
	{
		outEdge = HalfEdgeHandle.Invalid;
		outPosition = default;
		ComputeFaceNormal( face, out var normal );
		if ( MathF.Abs( normal.Dot( direction ) ) > 0.5f )
			return false;

		var cutPlane = new Plane( position, normal.Cross( direction ).Normal );
		return FindCutEdgeIntersectionInFace( face, position, cutPlane, vertex, entry, out outEdge, out outPosition );
	}

	bool FindCutEdgeIntersectionInFace( FaceHandle face, Vector3 position, Plane cutPlane, VertexHandle vertex, HalfEdgeHandle entry, out HalfEdgeHandle outEdge, out Vector3 outPosition )
	{
		outEdge = HalfEdgeHandle.Invalid;
		outPosition = default;
		ComputeFaceNormal( face, out var normal );
		var direction = cutPlane.Normal.Cross( normal ).Normal;
		var basePlane = new Plane( position, direction );
		var minDistance = float.MaxValue;
		var edge = face.Edge;

		do
		{
			var a = edge.OppositeEdge.Vertex;
			var b = edge.Vertex;
			if ( a != vertex && b != vertex && edge != entry && edge.OppositeEdge != entry )
			{
				var pa = GetVertexPosition( a );
				var pb = GetVertexPosition( b );
				var intersection = cutPlane.IntersectLine( pa, pb );
				if ( intersection.HasValue )
				{
					var distance = basePlane.GetDistance( intersection.Value );
					if ( distance >= 0 && distance <= minDistance )
					{
						if ( direction.Cross( pb - pa ).Dot( normal ) > 0 )
						{
							outEdge = edge;
							outPosition = intersection.Value;
						}
						else if ( distance < minDistance )
						{
							outEdge = HalfEdgeHandle.Invalid;
							outPosition = default;
						}

						minDistance = distance;
					}
				}
			}

			edge = edge.NextEdge;
		}
		while ( edge != face.Edge );

		return outEdge.IsValid;
	}

	public void GetFacesConnectedToEdge( HalfEdgeHandle hEdge, out FaceHandle hOutFaceA, out FaceHandle hOutFaceB )
	{
		Topology.GetFacesConnectedToFullEdge( hEdge, out hOutFaceA, out hOutFaceB );
	}

	public void FindBoundaryEdgesConnectedToFaces( IReadOnlyList<FaceHandle> faces, out List<HalfEdgeHandle> outBoundaryEdges )
	{
		Topology.FindBoundaryEdgesConnectedToFaces( faces, faces.Count, out outBoundaryEdges );
	}

	public bool ThickenFaces( IReadOnlyList<FaceHandle> faces, float amount, out List<FaceHandle> outFaces )
	{
		var any = false;
		outFaces = [];

		FindFaceIslands( faces, out var faceIslands );

		var numIslands = faceIslands.Count;
		for ( int islandIndex = 0; islandIndex < numIslands; ++islandIndex )
		{
			var faceIsland = faceIslands[islandIndex];

			FindBoundaryEdgesConnectedToFaces( faceIsland, out var boundaryEdges );

			var numEdges = boundaryEdges.Count;
			var allEdgesOpen = numEdges > 0;
			for ( int iEdge = 0; iEdge < numEdges; ++iEdge )
			{
				if ( IsEdgeOpen( boundaryEdges[iEdge] ) == false )
				{
					allEdgesOpen = false;
					break;
				}
			}

			if ( allEdgesOpen == false )
				continue;

			var newMesh = new PolygonMesh();
			newMesh.MergeMesh( this, Transform.Zero, out _, out _, out var newFaces );
			var facesToExtrude = new List<FaceHandle>();
			var facesToRemove = new List<FaceHandle>();

			foreach ( var face in faceIsland )
			{
				facesToExtrude.Add( newFaces[face] );
			}

			foreach ( var face in newMesh.FaceHandles )
			{
				if ( facesToExtrude.Contains( face ) ) continue;
				facesToRemove.Add( face );
			}

			newMesh.RemoveFaces( facesToRemove );
			newMesh.FlipAllFaces();
			newMesh.BevelFaces( [.. facesToExtrude], out var extrudedFaces, out _, out var connectingEdges, true );
			newMesh.OffsetFacesAlongNormal( extrudedFaces, amount );

			foreach ( var face in newMesh.FaceHandles )
			{
				newMesh.TextureAlignToGrid( Transform, face );
			}

			MergeMesh( newMesh, Transform.Zero, out _, out var newEdges, out newFaces );

			var allEdges = new List<HalfEdgeHandle>();
			foreach ( var e in connectingEdges )
			{
				if ( newEdges.TryGetValue( e, out var v ) )
					allEdges.Add( v );
			}

			foreach ( var e in boundaryEdges )
			{
				allEdges.Add( e );
			}

			FindVerticesConnectedToEdges( allEdges, out var vertices );
			MergeVerticesWithinDistance( vertices, 0.000001f, false, true, out _ );

			foreach ( var f in faceIsland )
			{
				outFaces.Add( f );
			}

			any = true;
		}

		return any;
	}

	public void FindFaceIslands( IReadOnlyList<FaceHandle> faces, out List<List<FaceHandle>> outFaces )
	{
		outFaces = [];

		var faceSearchSet = faces.Where( IsFaceInMesh ).ToHashSet();

		while ( faceSearchSet.Count > 0 )
		{
			var hStartFace = faceSearchSet.First();
			faceSearchSet.Remove( hStartFace );

			var island = new List<FaceHandle>( 32 );
			outFaces.Add( island );
			island.Add( hStartFace );

			for ( int i = 0; i < island.Count; ++i )
			{
				var hCurrentFace = island[i];
				var hStartEdge = Topology.GetFirstEdgeInFaceLoop( hCurrentFace );
				var hEdge = hStartEdge;

				do
				{
					var hConnectedFace = hEdge.OppositeEdge.Face;

					if ( faceSearchSet.Remove( hConnectedFace ) )
					{
						island.Add( hConnectedFace );
					}

					hEdge = hEdge.NextEdge;
				}
				while ( hEdge != hStartEdge );
			}
		}
	}

	public bool GetFaceVerticesConnectedToVertex( VertexHandle hVertex, out List<HalfEdgeHandle> faceVertices )
	{
		return Topology.GetIncomingHalfEdgesConnectedToVertex( hVertex, out faceVertices );
	}

	public bool FindHalfEdgesConnectedToFace( FaceHandle face, out List<HalfEdgeHandle> halfEdges )
	{
		halfEdges = null;

		if ( !face.IsValid )
			return false;

		int numHalfEdges = Topology.ComputeNumEdgesInFace( face );
		if ( numHalfEdges <= 0 )
			return false;

		halfEdges = new List<HalfEdgeHandle>( numHalfEdges );
		var startEdge = Topology.GetFirstEdgeInFaceLoop( face );
		if ( !startEdge.IsValid )
			return false;

		var current = startEdge;
		do
		{
			halfEdges.Add( current );
			current = Topology.GetNextEdgeInFaceLoop( current );
		}
		while ( current != startEdge );

		return halfEdges.Count > 0;
	}

	public bool CorrelateOpenEdges( IReadOnlyList<HalfEdgeHandle> edgeSetA, IReadOnlyList<HalfEdgeHandle> edgeSetB, out List<HalfEdgeHandle> outA, out List<HalfEdgeHandle> outB )
	{
		outA = new();
		outB = new();

		int nNumEdges = edgeSetA.Count;

		Topology.FindOpenEdgeIslands( edgeSetA, out var halfIslandsA, out var fullIslandsA );
		Topology.FindOpenEdgeIslands( edgeSetB, out var halfIslandsB, out var fullIslandsB );

		if ( halfIslandsA.Count != 1 || halfIslandsB.Count != 1 )
			return false;

		var halfA = halfIslandsA[0];
		var halfB = halfIslandsB[0];

		if ( halfA.Count != nNumEdges || halfB.Count != nNumEdges )
			return false;

		var connectivityA = Topology.ClassifyEdgeListConnectivity( fullIslandsA[0], fullIslandsB[0].Count, out _ );
		var connectivityB = Topology.ClassifyEdgeListConnectivity( fullIslandsB[0], fullIslandsB[0].Count, out _ );

		if ( (connectivityA != ComponentConnectivityType.List && connectivityA != ComponentConnectivityType.Loop) ||
			 (connectivityB != ComponentConnectivityType.List && connectivityB != ComponentConnectivityType.Loop) )
			return false;

		for ( int i = 0; i < nNumEdges / 2; i++ )
		{
			(halfB[nNumEdges - 1 - i], halfB[i]) = (halfB[i], halfB[nNumEdges - 1 - i]);
		}

		int bestOffsetA = 0;
		int bestOffsetB = 0;

		if ( connectivityA != ComponentConnectivityType.List || connectivityB != ComponentConnectivityType.List )
		{
			float minError = float.MaxValue;

			for ( int offset = 0; offset < nNumEdges; offset++ )
			{
				int testOffsetA = (connectivityB == ComponentConnectivityType.List) ? offset : 0;
				int testOffsetB = (connectivityB == ComponentConnectivityType.List) ? 0 : offset;

				float error = ComputeEdgeListCorrelationError( halfA, testOffsetA, halfB, testOffsetB );

				if ( error < minError )
				{
					minError = error;
					bestOffsetA = testOffsetA;
					bestOffsetB = testOffsetB;
				}
			}
		}

		outA = new List<HalfEdgeHandle>( nNumEdges );
		outB = new List<HalfEdgeHandle>( nNumEdges );

		for ( int i = 0; i < nNumEdges; i++ )
		{
			outA.Add( Topology.GetFullEdgeForHalfEdge( halfA[(i + bestOffsetA) % nNumEdges] ) );
			outB.Add( Topology.GetFullEdgeForHalfEdge( halfB[(i + bestOffsetB) % nNumEdges] ) );
		}

		return true;
	}

	float ComputeEdgeCorrelationError( HalfEdgeHandle edgeA, HalfEdgeHandle edgeB )
	{
		Topology.GetVerticesConnectedToHalfEdge( edgeA, out var a1, out var a2 );
		Topology.GetVerticesConnectedToHalfEdge( edgeB, out var b1, out var b2 );

		var v0 = Positions[a1];
		var v1 = Positions[a2];
		var v2 = Positions[b1];
		var v3 = Positions[b2];

		Span<Vector3> verts = [v0, v1, v2, v3];
		PlaneEquation( [v0, v1, v2, v3], out var normal, out _ );

		var error = 2.0f;
		var indices = Mesh.TriangulatePolygon( verts );

		if ( indices.Length == 6 )
		{
			var nA = ComputeTriangleNormal(
				verts[indices[0]],
				verts[indices[1]],
				verts[indices[2]] );

			var nB = ComputeTriangleNormal(
				verts[indices[3]],
				verts[indices[4]],
				verts[indices[5]] );

			error = 1.0f - Vector3.Dot( nA, nB );
		}

		return error;
	}

	static Vector3 ComputeTriangleNormal( Vector3 a, Vector3 b, Vector3 c )
	{
		var ab = b - a;
		var ac = c - a;
		return Vector3.Cross( ab, ac ).Normal;
	}

	float ComputeEdgeListCorrelationError( IReadOnlyList<HalfEdgeHandle> edgeListA, int offsetA, IReadOnlyList<HalfEdgeHandle> edgeListB, int offsetB )
	{
		if ( edgeListA.Count != edgeListB.Count )
			return float.MaxValue;

		int count = edgeListA.Count;
		float maxError = 0.0f;

		for ( int i = 0; i < count; i++ )
		{
			int ia = (i + offsetA) % count;
			int ib = (i + offsetB) % count;

			float e = ComputeEdgeCorrelationError( edgeListA[ia], edgeListB[ib] );
			if ( e > maxError ) maxError = e;
		}

		return maxError;
	}

	public void FindOpenEdgeIslands( IReadOnlyList<HalfEdgeHandle> edgeList, out List<List<HalfEdgeHandle>> outEdgeIslands )
	{
		Topology.FindOpenEdgeIslands( edgeList, out _, out outEdgeIslands );
	}

	public ComponentConnectivityType ClassifyEdgeListConnectivity( List<HalfEdgeHandle> edgeList, List<HalfEdgeHandle> outSortedEdges = null )
	{
		if ( outSortedEdges == null )
		{
			return Topology.ClassifyEdgeListConnectivity( edgeList, edgeList.Count, out _ );
		}

		var result = Topology.ClassifyEdgeListConnectivity( edgeList, edgeList.Count, out var sortedHalfEdges );

		outSortedEdges.Clear();

		for ( int i = 0; i < sortedHalfEdges.Count; i++ )
		{
			var edge = Topology.GetFullEdgeForHalfEdge( sortedHalfEdges[i] );
			outSortedEdges.Add( edge );
		}

		return result;
	}

	public void FindClosedFaces( IReadOnlyList<FaceHandle> faceList, out List<FaceHandle> outClosedFaces )
	{
		Topology.FindClosedFaces( faceList, out outClosedFaces );
	}

	private static readonly Vector3[] FaceNormals =
	{
		new( 0, 0, 1 ),
		new( 0, 0, -1 ),
		new( 0, -1, 0 ),
		new( 0, 1, 0 ),
		new( -1, 0, 0 ),
		new( 1, 0, 0 ),
	};

	private static readonly Vector3[] FaceRightVectors =
	{
		new( 1, 0, 0 ),
		new( 1, 0, 0 ),
		new( 1, 0, 0 ),
		new( -1, 0, 0 ),
		new( 0, -1, 0 ),
		new( 0, 1, 0 ),
	};

	private static readonly Vector3[] FaceDownVectors =
	{
		new( 0, -1, 0 ),
		new( 0, -1, 0 ),
		new( 0, 0, -1 ),
		new( 0, 0, -1 ),
		new( 0, 0, -1 ),
		new( 0, 0, -1 ),
	};

	private static void ComputeTextureAxes( Vector3 normal, out Vector3 uAxis, out Vector3 vAxis )
	{
		var orientation = GetOrientationForPlane( normal );
		uAxis = FaceRightVectors[orientation];
		vAxis = FaceDownVectors[orientation];
	}

	private static int GetOrientationForPlane( Vector3 plane )
	{
		plane = plane.Normal;

		var maxDot = 0.0f;
		int orientation = 0;

		for ( int i = 0; i < 6; i++ )
		{
			var dot = Vector3.Dot( plane, FaceNormals[i] );

			if ( dot >= maxDot )
			{
				maxDot = dot;
				orientation = i;
			}
		}

		return orientation;
	}

	[StructLayout( LayoutKind.Sequential )]
	internal struct MeshVertex( Vector3 position, Vector3 normal, Vector4 tangent, Vector2 texcoord, Color32 blend, Color32 color )
	{
		[VertexLayout.Position] public Vector3 Position = position;
		[VertexLayout.Normal] public Vector3 Normal = normal;
		[VertexLayout.Tangent] public Vector4 Tangent = tangent;
		[VertexLayout.TexCoord] public Vector2 Texcoord = texcoord;
		[VertexLayout.TexCoord( 3 )] public Vector2 LightmapUv;
		[VertexLayout.TexCoord( 4 )] public Color32 Blend = blend;
		[VertexLayout.TexCoord( 5 )] public Color32 Color = color;
		[VertexLayout.TexCoord( 6 )] public Color32 SecondaryBlend;
	}
}
