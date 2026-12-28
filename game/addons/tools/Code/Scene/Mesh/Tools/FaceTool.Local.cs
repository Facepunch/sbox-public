namespace Editor.MeshEditor;

partial class FaceTool
{
	// Capture the frames once, before the drag changes the geometry.
	readonly List<(Transform Frame, MeshVertex[] Vertices)> _islands = [];
	readonly Dictionary<MeshVertex, Vector3> _normalOffsets = new();
	Rotation _dragBasis;

	static Rotation FaceBasis( Vector3 normal, Vector3 axis )
	{
		var forward = normal.Cross( axis );
		if ( forward.IsNearZeroLength ) forward = normal.Cross( ComputeTextureVAxis( normal ) );
		return Rotation.LookAt( forward.Normal, normal );
	}

	public override Rotation CalculateSelectionBasis()
	{
		if ( GlobalSpace ) return WorkPlane.Current.Rotation;
		if ( _islands.Count > 0 ) return _dragBasis;

		var face = Selection.OfType<MeshFace>().FirstOrDefault();
		if ( !face.IsValid ) return Rotation.Identity;
		face.Component.Mesh.ComputeFaceNormal( face.Handle, out var normal );
		face.Component.Mesh.GetFaceTextureParameters( face.Handle, out _, out var v, out _ );
		return face.Transform.RotationToWorld( FaceBasis( normal, (Vector3)v ) );
	}

	protected override void OnStartDrag()
	{
		base.OnStartDrag();
		if ( GlobalSpace || Pivot.IsInstalled || _islands.Count > 0 ) return;
		if ( Tool.MoveMode is not (PositionMode or RotateMode or ScaleMode) ) return;
		_dragBasis = CalculateSelectionBasis();
		foreach ( var group in Selection.OfType<MeshFace>().GroupBy( f => f.Component ) )
		{
			var mesh = group.Key.Mesh;
			var transform = group.First().Transform;
			mesh.FindFaceIslands( group.Select( f => f.Handle ).ToArray(), out var islands );
			foreach ( var island in islands )
			{
				var vertices = new HashSet<MeshVertex>();
				Vector3 center = default, normal = default, axis = default;
				foreach ( var face in island )
				{
					center += mesh.GetFaceCenter( face );
					mesh.ComputeFaceNormal( face, out var n );
					mesh.GetFaceTextureParameters( face, out _, out var v, out _ );
					normal += n;
					axis += (Vector3)v;

					foreach ( var handle in mesh.GetFaceVertices( face ) )
					{
						var vertex = new MeshVertex( group.Key, handle );
						vertices.Add( vertex );
						_normalOffsets[vertex] = _normalOffsets.GetValueOrDefault( vertex ) + transform.NormalToWorld( n );
					}
				}

				var basis = normal.Length < 1 || axis.Length < 1 ? _dragBasis : transform.RotationToWorld( FaceBasis( normal.Normal, axis.Normal ) );
				_islands.Add( (new Transform( transform.PointToWorld( center / island.Count ), basis ), vertices.ToArray()) );

				// A shared corner must stop at the first offset face plane it reaches.
				foreach ( var face in island )
				{
					mesh.ComputeFaceNormal( face, out var n );
					n = transform.NormalToWorld( n );
					foreach ( var handle in mesh.GetFaceVertices( face ) )
					{
						var vertex = new MeshVertex( group.Key, handle );
						var distance = _normalOffsets[vertex].Dot( n );
						if ( distance > 1 ) _normalOffsets[vertex] /= distance;
					}
				}
			}
		}
	}

	public override void Translate( Vector3 delta )
	{
		if ( _islands.Count == 0 ) { base.Translate( delta ); return; }
		_transformKind = TextureLockTransform.Move;
		var local = _dragBasis.Inverse * delta;
		var alongNormal = local.WithZ( 0 ).IsNearZeroLength;
		foreach ( var (frame, vertices) in _islands )
		{
			var offset = frame.Rotation * local;
			foreach ( var vertex in vertices )
			{
				var move = alongNormal ? _normalOffsets[vertex] * local.z : offset;
				SetDragPosition( vertex, vertex.Transform.PointToLocal( _transformVertices[vertex] + move ) );
			}
		}
	}

	public override void Rotate( Vector3 origin, Rotation basis, Rotation delta )
	{
		if ( _islands.Count == 0 ) { base.Rotate( origin, basis, delta ); return; }
		_transformKind = TextureLockTransform.Rotate;
		TransformIslands( delta, Vector3.One );
	}

	public override void Scale( Vector3 origin, Rotation basis, Vector3 scale )
	{
		if ( _islands.Count == 0 ) { base.Scale( origin, basis, scale ); return; }
		_transformKind = TextureLockTransform.Scale;
		TransformIslands( Rotation.Identity, scale );
	}

	void TransformIslands( Rotation rotation, Vector3 scale )
	{
		foreach ( var (frame, vertices) in _islands )
		{
			foreach ( var vertex in vertices )
			{
				var local = frame.PointToLocal( _transformVertices[vertex] );
				var position = frame.PointToWorld( rotation * (local * scale) );
				SetDragPosition( vertex, vertex.Transform.PointToLocal( position ) );
			}
		}
	}

	protected override void OnEndDrag()
	{
		_islands.Clear();
		_normalOffsets.Clear();
		base.OnEndDrag();
	}
}
