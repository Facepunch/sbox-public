namespace Borealis;

/// <summary>
/// One model drawn at many placements as one object: every placement is culled and gets its LOD on its own. A device with
/// resident meshes (<see cref="GpuDevice.DrawsMeshesResident"/>) has its GPU do that and multi-draw them; any view or device
/// that doesn't draw it resident takes the mesh feature's own path, which culls the placements on the CPU and draws each LOD's
/// as one instanced run (MeshRenderFeature.Instances.cs). Nothing per object but a tint and the layer flags, so it can always
/// be resident; a model with a skeleton or a draw that blends isn't drawn.
/// </summary>
public sealed class InstancedMeshObject : RenderObject
{
	RenderMesh mesh;
	Transform[] instances = [];
	Color[] tints = [];

	/// <summary>
	/// What to draw. Null draws nothing.
	/// </summary>
	public RenderMesh Mesh
	{
		get => mesh;
		set
		{
			if ( ReferenceEquals( mesh, value ) ) return;
			mesh = value;
			ShadowChanged();
			Replaced();
			UpdateAnimation();
			DrawChanged();
		}
	}

	internal override RenderMesh.LodAnimation MaterialAnimation => mesh is null ? default : mesh.Animation;

	/// <summary>
	/// Placements in this object's space (its <see cref="RenderObject.Transform"/> applies on top).
	/// </summary>
	public int Count => instances.Length;

	/// <summary>Spatial group for objects streamed independently but drawn together. Fixed before publication.</summary>
	internal Vector2Int? InstanceGroup { get; set; }

	/// <summary>
	/// Colour multiplier of every placement. Alpha is ignored.
	/// </summary>
	public Color Tint
	{
		get;
		set
		{
			if ( field.Equals( value ) ) return;
			field = value;
			Changed( WorldNote.Entry );
		}
	} = Color.White;

	/// <summary>
	/// Drawn into shadow maps.
	/// </summary>
	public bool CastShadows
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			ShadowChanged();
		}
	} = true;

	/// <summary>
	/// Can be occlusion culled (inverse of <c>SCENEOBJECTFLAG_NO_OCCLUSION_CULLING</c>): off, the GPU-driven Hi-Z test never
	/// takes its placements (<see cref="Gpu.GpuContext.ResidentMeshes.NoOcclusion"/>). A change is a draw change.
	/// </summary>
	public bool OcclusionCulling
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
		}
	} = true;

	/// <summary>
	/// Fades its placements out with horizontal distance from the camera and culls them past its end (<see cref="DistanceFade"/>):
	/// none by default. A change is a draw change.
	/// </summary>
	public DistanceFade Fade
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
		}
	}

	/// <summary>
	/// Replace every placement, copying them. <paramref name="tints"/> is a colour per placement (alpha ignored), or empty for none.
	/// </summary>
	public void SetInstances( ReadOnlySpan<Transform> transforms, ReadOnlySpan<Color> tints )
	{
		if ( !tints.IsEmpty && tints.Length != transforms.Length ) throw new ArgumentException( "A tint per transform, or none", nameof( tints ) );
		Adopt( transforms.ToArray(), tints.ToArray() );
	}

	/// <summary>
	/// <see cref="SetInstances"/> taking the arrays, which the caller never changes after.
	/// </summary>
	internal void Adopt( Transform[] transforms, Color[] tints )
	{
		var wasEmpty = instances.Length == 0;
		var moved = !instances.AsSpan().SequenceEqual( transforms );
		instances = transforms;
		this.tints = tints;
		if ( moved )
		{
			Replaced();
			ShadowChanged();
		}
		else
		{
			Changed( WorldNote.Entry );
		}

		// Whether it has anything to draw decides whether it's a resident member at all
		if ( wasEmpty != (transforms.Length == 0) ) DrawChanged();
	}

	/// <summary>
	/// Moved each time the placements or the mesh change: what a kept run of transform entries and a resident owner are made for.
	/// </summary>
	internal int Version { get; private set; }

	/// <summary>
	/// Count a change to the placements, update their bounds and invalidate their kept transform entries.
	/// </summary>
	void Replaced()
	{
		Version++;
		placed = null;
		UpdateBounds();
		Changed( WorldNote.Entry );
	}

	// The object's scale the bounds were made for
	Vector3 boundsScale = Vector3.One;

	private protected override void TransformChanged()
	{
		if ( Transform.Scale != boundsScale ) UpdateBounds();
	}

	/// <summary>
	/// The placements' bounds in this object's space, as they're drawn (<see cref="Transform.ToWorld(in Transform)"/>, which
	/// keeps a scale on each placement's own axes): in object space a placement is the model scaled by the object's scale times
	/// its own, turned by its rotation, then the object's scale taken off again. So the bounds depend on the object's scale
	/// alone, and are those of the placements' own transforms while it's uniform.
	/// </summary>
	void UpdateBounds()
	{
		var scale = boundsScale = Transform.Scale;
		var bounds = default( BBox );
		if ( mesh is not null && instances.Length > 0 )
		{
			var local = mesh.Bounds;
			// A zero scale draws nothing to see: any bounds do
			var skews = !(scale.x == scale.y && scale.y == scale.z) && scale.x != 0 && scale.y != 0 && scale.z != 0;
			var unscale = skews ? Matrix.CreateScale( new Vector3( 1 / scale.x, 1 / scale.y, 1 / scale.z ) ) : Matrix.Identity;
			for ( int i = 0; i < instances.Length; i++ )
			{
				ref readonly var placement = ref instances[i];
				var matrix = !skews ? RenderWorld.ToMatrix( placement )
					: Matrix.CreateScale( scale * placement.Scale ) * Matrix.CreateRotation( placement.Rotation ) * unscale * Matrix.CreateTranslation( placement.Position );
				RenderWorld.TransformBounds( matrix, local, out var center, out var extents );
				var box = new BBox( center - extents, center + extents );
				bounds = i == 0 ? box : bounds.AddBBox( box );
			}
		}

		LocalBounds = bounds;
	}

	/// <summary>
	/// The placements in world space: each one's bounds and LOD scale (its largest scale), made again when the placements, the
	/// mesh or the object's transform change. Never changed once made, so a worker may read one.
	/// </summary>
	internal sealed class Placement
	{
		public Vector3[] Centers, Extents;
		public float[] Scales;

		/// <summary>
		/// Bounds of each <see cref="ClusterSize"/> placements in order, the last cluster the rest: a view culls a cluster whole
		/// before its placements one by one. Placements given tile by tile sit near their neighbours, so the bounds stay tight.
		/// </summary>
		public Vector3[] ClusterCenters, ClusterExtents;
		public int Version, TransformVersion;
	}

	/// <summary>Placements per <see cref="Placement.ClusterCenters"/> entry.</summary>
	internal const int ClusterSize = 32;

	Placement placed;

	internal Placement Placed
	{
		get
		{
			if ( placed is { } made && made.Version == Version && made.TransformVersion == TransformVersion ) return made;

			var count = mesh is null ? 0 : instances.Length;
			var centers = new Vector3[count];
			var extents = new Vector3[count];
			var scales = new float[count];
			for ( int i = 0; i < count; i++ )
			{
				var world = Transform.ToWorld( instances[i] );
				RenderWorld.TransformBounds( RenderWorld.ToMatrix( world ), mesh.Bounds, out centers[i], out extents[i] );
				var scale = world.Scale;
				scales[i] = MathF.Max( MathF.Abs( scale.x ), MathF.Max( MathF.Abs( scale.y ), MathF.Abs( scale.z ) ) );
			}

			var clusters = (count + ClusterSize - 1) / ClusterSize;
			var clusterCenters = new Vector3[clusters];
			var clusterExtents = new Vector3[clusters];
			for ( int c = 0; c < clusters; c++ )
			{
				var start = c * ClusterSize;
				var end = Math.Min( start + ClusterSize, count );
				var min = centers[start] - extents[start];
				var max = centers[start] + extents[start];
				for ( int i = start + 1; i < end; i++ )
				{
					min = Vector3.Min( min, centers[i] - extents[i] );
					max = Vector3.Max( max, centers[i] + extents[i] );
				}

				clusterCenters[c] = (min + max) * 0.5f;
				clusterExtents[c] = (max - min) * 0.5f;
			}

			return placed = new Placement { Centers = centers, Extents = extents, Scales = scales, ClusterCenters = clusterCenters, ClusterExtents = clusterExtents, Version = Version, TransformVersion = TransformVersion };
		}
	}

	/// <summary>
	/// Entries per placement in its kept run: one, or one per draw of every LOD for a model with draw tints, each its own tint.
	/// </summary>
	internal int EntriesPerInstance
	{
		get
		{
			if ( mesh is not { HasDrawTints: true } ) return 1;
			var count = 0;
			for ( int lod = 0; lod < mesh.LodCount; lod++ ) count += mesh.DrawsForLod( lod ).Length;
			return count;
		}
	}

	/// <summary>
	/// Entries of the whole kept run (<see cref="Gpu.TransformBuffer.KeptRunFor"/>).
	/// </summary>
	internal int RunLength => mesh is null ? 0 : instances.Length * EntriesPerInstance;

	/// <summary>
	/// Write every entry of the run into <paramref name="transforms"/>: kept ones from slot <paramref name="first"/>, or frame
	/// entries (<paramref name="kept"/> off), which the buffer gives one after another, the first at <paramref name="first"/>.
	/// </summary>
	internal void WriteEntries( Gpu.TransformBuffer transforms, int first, bool kept )
	{
		var tinted = mesh.HasDrawTints;
		var tint = Tint;
		var slot = first;
		for ( int i = 0; i < instances.Length; i++ )
		{
			var matrix = Matrix3x4.From( Transform.ToWorld( instances[i] ) );
			var own = tints.Length == 0 ? new Color( tint.r, tint.g, tint.b ) : new Color( tint.r * tints[i].r, tint.g * tints[i].g, tint.b * tints[i].b );
			if ( !tinted )
			{
				Put( slot++, matrix, own );
				continue;
			}

			// A tint per draw, as a mesh with draw tints has (TransformBuffer.TintedSlotsFor)
			for ( int lod = 0; lod < mesh.LodCount; lod++ )
			{
				foreach ( ref readonly var draw in mesh.DrawsForLod( lod ) )
				{
					var drawTint = draw.Tint ?? Vector3.One;
					Put( slot++, matrix, new Color( own.r * drawTint.x, own.g * drawTint.y, own.b * drawTint.z ) );
				}
			}
		}

		void Put( int at, in Matrix3x4 matrix, Color color )
		{
			if ( kept ) transforms.WriteKept( at, matrix, color );
			else transforms.Add( matrix, color );
		}
	}
}
