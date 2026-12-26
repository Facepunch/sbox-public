namespace Sandbox;

/// <summary>
/// Carves a dry 3D cutout volume out of overlapping <see cref="WaterBody"/> surfaces, caustics,
/// underwater post-processing, audio DSP, sediment particles and fluid physics.
/// Useful for underground bunkers, caves, basements, dry docks or ship hulls extending below water level.
/// </summary>
[Expose, Title( "Water Cutout" ), Category( "Rendering" ), Icon( "content_cut" )]
public sealed class WaterCutout : Component, Component.ExecuteInEditor
{
	/// <summary>
	/// Primitive shape carved out of overlapping water bodies.
	/// </summary>
	[Expose]
	public enum CutoutShape
	{
		/// <summary>
		/// Oriented box centred on this object.
		/// </summary>
		Box,

		/// <summary>
		/// Oriented cylinder along local Z, with X and Y diameters and Z height.
		/// </summary>
		Cylinder,

		/// <summary>
		/// Oriented sphere or ellipsoid with X, Y and Z diameters.
		/// </summary>
		Sphere
	}

	/// <summary>
	/// Shape of the excluded volume.
	/// </summary>
	[Property, EnumButtonGroup]
	public CutoutShape Shape { get; set; } = CutoutShape.Box;

	/// <summary>
	/// Width, length and height of the cutout in local inches.
	/// </summary>
	[Property]
	public Vector3 Size
	{
		get;
		set => field = new Vector3(
			float.IsFinite( value.x ) ? MathF.Max( 0.1f, value.x ) : 256,
			float.IsFinite( value.y ) ? MathF.Max( 0.1f, value.y ) : 256,
			float.IsFinite( value.z ) ? MathF.Max( 0.1f, value.z ) : 256 );
	} = new( 256, 256, 256 );

	IDisposable _boundsUndoScope;
	Transform? _boundsDragFrame;

	/// <summary>
	/// Half-extents along local X, Y and Z in world inches. Zero when collapsed.
	/// </summary>
	internal Vector3 WorldHalfSize => new(
		MathF.Abs( Size.x * WorldScale.x ) * 0.5f,
		MathF.Abs( Size.y * WorldScale.y ) * 0.5f,
		MathF.Abs( Size.z * WorldScale.z ) * 0.5f );

	internal bool IsValidVolume
	{
		get
		{
			if ( !Active )
				return false;

			var half = WorldHalfSize;
			return half.x > 0 && half.y > 0 && half.z > 0;
		}
	}

	/// <summary>
	/// Four aligned vectors matching <c>WaterCutoutData</c> in the water shaders.
	/// </summary>
	internal struct Data
	{
		internal Vector4 RowX;
		internal Vector4 RowY;
		internal Vector4 RowZ;
		internal Vector4 Settings;
	}

	/// <summary>
	/// Transform a world position into normalized cutout space where the unit shape spans [-1, 1].
	/// </summary>
	bool TryToNormalized( Vector3 worldPosition, out Vector3 q )
	{
		var half = WorldHalfSize;
		if ( half.x <= 0 || half.y <= 0 || half.z <= 0 )
		{
			q = default;
			return false;
		}

		var delta = worldPosition - WorldPosition;
		q = new Vector3(
			Vector3.Dot( delta, WorldRotation.Forward ) / half.x,
			Vector3.Dot( delta, WorldRotation.Left ) / half.y,
			Vector3.Dot( delta, WorldRotation.Up ) / half.z );
		return true;
	}

	/// <summary>
	/// Whether a world position lies inside this active cutout volume.
	/// </summary>
	public bool Contains( Vector3 worldPosition )
	{
		if ( !Active || !TryToNormalized( worldPosition, out var q ) )
			return false;

		return ContainsNormalized( q );
	}

	bool ContainsNormalized( Vector3 q ) => Shape switch
	{
		CutoutShape.Cylinder => q.x * q.x + q.y * q.y <= 1f && MathF.Abs( q.z ) <= 1f,
		CutoutShape.Sphere => q.LengthSquared <= 1f,
		_ => MathF.Abs( q.x ) <= 1f && MathF.Abs( q.y ) <= 1f && MathF.Abs( q.z ) <= 1f
	};

	/// <summary>
	/// Exact parameter interval [enter, exit] in [0, 1] where the segment from <paramref name="start"/>
	/// to <paramref name="end"/> lies inside this cutout volume.
	/// </summary>
	internal bool ClipSegment( Vector3 start, Vector3 end, out float enter, out float exit )
	{
		enter = 0;
		exit = 1;
		if ( !Active || !TryToNormalized( start, out var a ) || !TryToNormalized( end, out var b ) )
			return false;

		var d = b - a;
		if ( d.LengthSquared < 1e-12f )
			return ContainsNormalized( a );

		switch ( Shape )
		{
			case CutoutShape.Box:
				return ClipSlab( a.x, d.x, ref enter, ref exit )
					&& ClipSlab( a.y, d.y, ref enter, ref exit )
					&& ClipSlab( a.z, d.z, ref enter, ref exit );

			case CutoutShape.Cylinder:
				if ( !ClipSlab( a.z, d.z, ref enter, ref exit ) )
					return false;
				return ClipQuadratic(
					d.x * d.x + d.y * d.y,
					2f * (a.x * d.x + a.y * d.y),
					a.x * a.x + a.y * a.y - 1f,
					ref enter, ref exit );

			case CutoutShape.Sphere:
				return ClipQuadratic(
					d.LengthSquared,
					2f * Vector3.Dot( a, d ),
					a.LengthSquared - 1f,
					ref enter, ref exit );

			default:
				return false;
		}
	}

	static bool ClipSlab( float origin, float direction, ref float enter, ref float exit )
	{
		if ( MathF.Abs( direction ) < 1e-8f )
			return MathF.Abs( origin ) <= 1f;

		float inv = 1f / direction;
		float t0 = (-1f - origin) * inv;
		float t1 = (1f - origin) * inv;
		if ( t0 > t1 )
			(t0, t1) = (t1, t0);

		enter = MathF.Max( enter, t0 );
		exit = MathF.Min( exit, t1 );
		return enter <= exit;
	}

	static bool ClipQuadratic( float qa, float qb, float qc, ref float enter, ref float exit )
	{
		if ( qa < 1e-10f )
			return qc <= 0f;

		float disc = qb * qb - 4f * qa * qc;
		if ( disc < 0f )
			return false;

		float root = MathF.Sqrt( disc );
		float inv = 0.5f / qa;
		float t0 = (-qb - root) * inv;
		float t1 = (-qb + root) * inv;
		enter = MathF.Max( enter, t0 );
		exit = MathF.Min( exit, t1 );
		return enter <= exit;
	}

	/// <summary>
	/// Conservative broad-phase test against a water body's 3D fluid and wave envelope.
	/// </summary>
	internal bool OverlapsWater( WaterBody water )
	{
		if ( !IsValidVolume )
			return false;

		var half = WorldHalfSize;
		var center = water.ToSurface( WorldPosition );
		var fx = WorldRotation.Forward;
		var fy = WorldRotation.Left;
		var fz = WorldRotation.Up;

		var waterUp = water.WorldRotation.Up;
		float extZ = MathF.Abs( Vector3.Dot( fx, waterUp ) ) * half.x
			+ MathF.Abs( Vector3.Dot( fy, waterUp ) ) * half.y
			+ MathF.Abs( Vector3.Dot( fz, waterUp ) ) * half.z;
		float rise = water.HasWaves ? MathF.Max( 0, water.WaveHeight ) : 0;
		if ( center.z - extZ > rise || center.z + extZ < -water.WorldDepth )
			return false;

		if ( water.Ocean )
			return true;

		var waterX = water.WorldRotation.Forward;
		var waterY = water.WorldRotation.Left;
		float extX = MathF.Abs( Vector3.Dot( fx, waterX ) ) * half.x
			+ MathF.Abs( Vector3.Dot( fy, waterX ) ) * half.y
			+ MathF.Abs( Vector3.Dot( fz, waterX ) ) * half.z;
		float extY = MathF.Abs( Vector3.Dot( fx, waterY ) ) * half.x
			+ MathF.Abs( Vector3.Dot( fy, waterY ) ) * half.y
			+ MathF.Abs( Vector3.Dot( fz, waterY ) ) * half.z;
		var waterHalf = new Vector2( MathF.Abs( water.Size.x * water.WorldScale.x ) * 0.5f,
			MathF.Abs( water.Size.y * water.WorldScale.y ) * 0.5f );
		return MathF.Abs( center.x ) <= waterHalf.x + extX && MathF.Abs( center.y ) <= waterHalf.y + extY;
	}

	/// <summary>
	/// Compute the 2D axis-aligned footprint in <paramref name="water"/>'s surface XY where this cutout
	/// intersects the horizontal plane at <paramref name="planeZ"/> in surface coordinates (for caustics masking).
	/// </summary>
	internal bool TryGetPlaneFootprint( WaterBody water, float planeZ, out Vector2 min, out Vector2 max )
	{
		min = default;
		max = default;
		if ( !IsValidVolume )
			return false;

		var half = WorldHalfSize;
		var center = water.ToSurface( WorldPosition );
		var fx = WorldRotation.Forward;
		var fy = WorldRotation.Left;
		var fz = WorldRotation.Up;
		var waterX = water.WorldRotation.Forward;
		var waterY = water.WorldRotation.Left;
		var waterUp = water.WorldRotation.Up;

		float extZ = MathF.Abs( Vector3.Dot( fx, waterUp ) ) * half.x
			+ MathF.Abs( Vector3.Dot( fy, waterUp ) ) * half.y
			+ MathF.Abs( Vector3.Dot( fz, waterUp ) ) * half.z;
		float dz = planeZ - center.z;
		if ( MathF.Abs( dz ) > extZ )
			return false;

		float extX = MathF.Abs( Vector3.Dot( fx, waterX ) ) * half.x
			+ MathF.Abs( Vector3.Dot( fy, waterX ) ) * half.y
			+ MathF.Abs( Vector3.Dot( fz, waterX ) ) * half.z;
		float extY = MathF.Abs( Vector3.Dot( fx, waterY ) ) * half.x
			+ MathF.Abs( Vector3.Dot( fy, waterY ) ) * half.y
			+ MathF.Abs( Vector3.Dot( fz, waterY ) ) * half.z;

		if ( Shape == CutoutShape.Sphere && extZ > 0.001f )
		{
			float slice = MathF.Sqrt( MathF.Max( 0, 1f - (dz / extZ) * (dz / extZ) ) );
			extX *= slice;
			extY *= slice;
		}

		if ( extX <= 0.01f || extY <= 0.01f )
			return false;

		min = new Vector2( center.x - extX, center.y - extY );
		max = new Vector2( center.x + extX, center.y + extY );
		return true;
	}

	/// <summary>
	/// Pack inverse half-extents and shape into GPU-ready vectors.
	/// </summary>
	internal Data GetData()
	{
		var half = WorldHalfSize;
		var origin = WorldPosition;
		var x = WorldRotation.Forward / MathF.Max( 0.05f, half.x );
		var y = WorldRotation.Left / MathF.Max( 0.05f, half.y );
		var z = WorldRotation.Up / MathF.Max( 0.05f, half.z );
		return new Data
		{
			RowX = new Vector4( x.x, x.y, x.z, -Vector3.Dot( origin, x ) ),
			RowY = new Vector4( y.x, y.y, y.z, -Vector3.Dot( origin, y ) ),
			RowZ = new Vector4( z.x, z.y, z.z, -Vector3.Dot( origin, z ) ),
			Settings = new Vector4( (int)Shape, 0, 0, 0 )
		};
	}

	protected override void OnDisabled()
	{
		_boundsUndoScope?.Dispose();
		_boundsUndoScope = null;
		_boundsDragFrame = null;
	}

	/// <summary>
	/// Draw the cutout shape wireframe and interactive bounding-box resize handles when selected.
	/// </summary>
	protected override void DrawGizmos()
	{
		if ( !Gizmo.Pressed.Any )
		{
			_boundsUndoScope?.Dispose();
			_boundsUndoScope = null;
			_boundsDragFrame = null;
		}

		if ( !Gizmo.IsSelected && !Gizmo.IsHovered )
			return;

		var frame = _boundsDragFrame ?? new Transform( WorldPosition, WorldRotation, 1 );
		Gizmo.Draw.Color = new Color( 1.0f, 0.45f, 0.15f, 0.85f );
		Gizmo.Transform = frame;

		var center = frame.PointToLocal( WorldPosition );
		var half = WorldHalfSize;
		var bounds = new BBox( center - half, center + half );

		if ( Gizmo.IsSelected && Gizmo.Control.UpdateBoundingBox( "Bounds", bounds, out var newBounds ) )
		{
			_boundsUndoScope ??= Scene.Editor?.UndoScope( "Resize Water Cutout" )
				.WithComponentChanges( this ).WithGameObjectChanges( GameObject, GameObjectUndoFlags.Properties ).Push();
			_boundsDragFrame ??= frame;
			ResizeVolume( newBounds, frame );
			center = frame.PointToLocal( WorldPosition );
			half = WorldHalfSize;
			bounds = new BBox( center - half, center + half );
		}

		switch ( Shape )
		{
			case CutoutShape.Cylinder:
				DrawCylinderWireframe( center, half );
				break;
			case CutoutShape.Sphere:
				DrawSphereWireframe( center, half );
				break;
			default:
				Gizmo.Draw.LineBBox( bounds );
				break;
		}

		if ( Gizmo.IsSelected )
			Gizmo.Draw.BoundingBox( "Bounds", bounds );
	}

	void ResizeVolume( BBox bounds, Transform frame )
	{
		var scale = WorldScale.Abs();
		if ( scale.x <= 0 || scale.y <= 0 || scale.z <= 0 )
			return;

		WorldPosition = frame.PointToWorld( bounds.Center );
		Size = new Vector3(
			MathF.Max( 0.1f, bounds.Size.x / scale.x ),
			MathF.Max( 0.1f, bounds.Size.y / scale.y ),
			MathF.Max( 0.1f, bounds.Size.z / scale.z ) );
	}

	static void DrawCylinderWireframe( Vector3 center, Vector3 half )
	{
		const int segments = 24;
		for ( int i = 0; i < segments; i++ )
		{
			float a0 = i * MathF.Tau / segments;
			float a1 = (i + 1) * MathF.Tau / segments;
			var p0 = new Vector3( MathF.Cos( a0 ) * half.x, MathF.Sin( a0 ) * half.y, 0 );
			var p1 = new Vector3( MathF.Cos( a1 ) * half.x, MathF.Sin( a1 ) * half.y, 0 );
			Gizmo.Draw.Line( center + p0.WithZ( half.z ), center + p1.WithZ( half.z ) );
			Gizmo.Draw.Line( center + p0.WithZ( -half.z ), center + p1.WithZ( -half.z ) );
		}

		Gizmo.Draw.Line( center + new Vector3( half.x, 0, -half.z ), center + new Vector3( half.x, 0, half.z ) );
		Gizmo.Draw.Line( center + new Vector3( -half.x, 0, -half.z ), center + new Vector3( -half.x, 0, half.z ) );
		Gizmo.Draw.Line( center + new Vector3( 0, half.y, -half.z ), center + new Vector3( 0, half.y, half.z ) );
		Gizmo.Draw.Line( center + new Vector3( 0, -half.y, -half.z ), center + new Vector3( 0, -half.y, half.z ) );
	}

	static void DrawSphereWireframe( Vector3 center, Vector3 half )
	{
		const int segments = 24;
		for ( int i = 0; i < segments; i++ )
		{
			float a0 = i * MathF.Tau / segments;
			float a1 = (i + 1) * MathF.Tau / segments;
			var (s0, c0) = MathF.SinCos( a0 );
			var (s1, c1) = MathF.SinCos( a1 );
			Gizmo.Draw.Line( center + new Vector3( c0 * half.x, s0 * half.y, 0 ), center + new Vector3( c1 * half.x, s1 * half.y, 0 ) );
			Gizmo.Draw.Line( center + new Vector3( c0 * half.x, 0, s0 * half.z ), center + new Vector3( c1 * half.x, 0, s1 * half.z ) );
			Gizmo.Draw.Line( center + new Vector3( 0, c0 * half.y, s0 * half.z ), center + new Vector3( 0, c1 * half.y, s1 * half.z ) );
		}
	}
}
