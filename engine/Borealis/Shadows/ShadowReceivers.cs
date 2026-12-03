namespace Borealis.Shadows;

/// <summary>
/// Where a sun cascade's shadows can be read: the camera's frustum, within the cascade's selection sphere or the one before
/// it (whose edge blends into it), widened by a margin for the filter and the receivers' normal offset. A caster whose shadow,
/// its bounds swept the way the light travels, misses that space shades no pixel through the cascade, so the cascade's view
/// leaves it out (<see cref="ViewPass.Receivers"/>).
/// </summary>
internal struct ShadowReceivers
{
	/// <summary>
	/// The frustum's four side planes, normals pointing in (xyz, w the offset), moved out by the margin.
	/// </summary>
	public Vector4 Left, Right, Top, Bottom;

	/// <summary>
	/// The way the light travels.
	/// </summary>
	public Vector3 Direction;

	/// <summary>
	/// The cascade's selection sphere and the one before it, radii widened by the margin (the same sphere twice for the first).
	/// </summary>
	public Vector3 Sphere0, Sphere1;
	public float Radius0, Radius1;

	/// <summary>
	/// The spheres are cylinders along the light instead: a map read anywhere along the light in its square (an extra sun's).
	/// </summary>
	public bool Cylinders;

	/// <summary>
	/// The frustum's corners at the nearest and farthest depths a receiver can be at, the camera's for cylinders (with the
	/// far ones far out along its edges), and the margin.
	/// </summary>
	public Vector3 Near0, Near1, Near2, Near3, Far0, Far1, Far2, Far3;
	public float Margin;

	/// <summary>
	/// The rectangle of an orthographic view along the light, in its clip space, outside which no caster's shadow reaches a
	/// receiver: the bounds of the frustum's corners between those depths, within the spheres' (cylinders') squares, widened
	/// by the margin. False when it's the whole view.
	/// </summary>
	public readonly bool ClipRect( in Matrix worldToProjection, float width, out float x0, out float x1, out float y0, out float y1 )
	{
		x0 = y0 = float.MaxValue;
		x1 = y1 = float.MinValue;
		Bound( worldToProjection, Near0, ref x0, ref x1, ref y0, ref y1 );
		Bound( worldToProjection, Near1, ref x0, ref x1, ref y0, ref y1 );
		Bound( worldToProjection, Near2, ref x0, ref x1, ref y0, ref y1 );
		Bound( worldToProjection, Near3, ref x0, ref x1, ref y0, ref y1 );
		Bound( worldToProjection, Far0, ref x0, ref x1, ref y0, ref y1 );
		Bound( worldToProjection, Far1, ref x0, ref x1, ref y0, ref y1 );
		Bound( worldToProjection, Far2, ref x0, ref x1, ref y0, ref y1 );
		Bound( worldToProjection, Far3, ref x0, ref x1, ref y0, ref y1 );

		// Clip units per world unit across the view
		var scale = 2.0f / MathF.Max( width, 1.0f );

		// Within the spheres' squares (their radii hold the margin already)
		var s0 = Project( worldToProjection, Sphere0 );
		var s1 = Project( worldToProjection, Sphere1 );
		var r0 = Radius0 * scale;
		var r1 = Radius1 * scale;
		var m = Margin * scale;
		x0 = MathF.Max( x0 - m, MathF.Min( s0.x - r0, s1.x - r1 ) );
		x1 = MathF.Min( x1 + m, MathF.Max( s0.x + r0, s1.x + r1 ) );
		y0 = MathF.Max( y0 - m, MathF.Min( s0.y - r0, s1.y - r1 ) );
		y1 = MathF.Min( y1 + m, MathF.Max( s0.y + r0, s1.y + r1 ) );

		if ( !(float.IsFinite( x0 ) && float.IsFinite( x1 ) && float.IsFinite( y0 ) && float.IsFinite( y1 )) ) return false;
		x0 = Math.Clamp( x0, -1.0f, 1.0f );
		x1 = Math.Clamp( x1, x0, 1.0f );
		y0 = Math.Clamp( y0, -1.0f, 1.0f );
		y1 = Math.Clamp( y1, y0, 1.0f );
		return x0 > -1.0f || x1 < 1.0f || y0 > -1.0f || y1 < 1.0f;
	}

	static Vector2 Project( in Matrix worldToProjection, Vector3 position )
	{
		var clip = System.Numerics.Vector4.Transform( new System.Numerics.Vector4( position.x, position.y, position.z, 1 ), worldToProjection._numerics );
		return new Vector2( clip.X / clip.W, clip.Y / clip.W );
	}

	static void Bound( in Matrix worldToProjection, Vector3 position, ref float x0, ref float x1, ref float y0, ref float y1 )
	{
		var p = Project( worldToProjection, position );
		x0 = MathF.Min( x0, p.x );
		x1 = MathF.Max( x1, p.x );
		y0 = MathF.Min( y0, p.y );
		y1 = MathF.Max( y1, p.y );
	}

	/// <summary>
	/// Whether a box's shadow can reach the space.
	/// </summary>
	public readonly bool MayShadow( Vector3 center, Vector3 extents )
	{
		if ( Outside( Left, center, extents ) || Outside( Right, center, extents ) || Outside( Top, center, extents ) || Outside( Bottom, center, extents ) )
			return false;

		return Reaches( Sphere0, Radius0, center, extents ) || Reaches( Sphere1, Radius1, center, extents );
	}

	/// <summary>
	/// The box is behind the plane, and moving the way the light travels never brings it closer.
	/// </summary>
	readonly bool Outside( Vector4 plane, Vector3 center, Vector3 extents )
	{
		var normal = new Vector3( plane.x, plane.y, plane.z );
		if ( Vector3.Dot( normal, Direction ) > 0 ) return false;
		var reach = MathF.Abs( normal.x * extents.x ) + MathF.Abs( normal.y * extents.y ) + MathF.Abs( normal.z * extents.z );
		return Vector3.Dot( normal, center ) + plane.w + reach < 0;
	}

	/// <summary>
	/// The box swept the way the light travels meets the sphere: a point of the sweep is within the radius of its centre.
	/// Bounded by the box's extent across the light and how far along the light it starts (not for a cylinder).
	/// </summary>
	readonly bool Reaches( Vector3 sphere, float radius, Vector3 center, Vector3 extents )
	{
		var toCenter = sphere - center;

		// Along the light: the sweep starts at the box's near side and runs on for ever
		var along = Vector3.Dot( toCenter, Direction );
		var alongReach = MathF.Abs( Direction.x * extents.x ) + MathF.Abs( Direction.y * extents.y ) + MathF.Abs( Direction.z * extents.z );
		if ( !Cylinders && along + alongReach < -radius ) return false;

		// Across it: the sphere's centre's distance from the light's line through the box's centre, less the box's own reach
		// across (its whole half-diagonal, which bounds its extent in any direction across the light)
		var across = toCenter - Direction * along;
		var reach = radius + extents.Length;
		return across.LengthSquared <= reach * reach;
	}

	/// <summary>
	/// The space for a cascade of a view: its frustum's side planes from the projection's corners, and the selection spheres.
	/// </summary>
	public static ShadowReceivers For( in ShadowViewInfo view, Vector3 direction, Vector3 sphere0, float radius0, Vector3 sphere1, float radius1, float margin, bool cylinders = false )
	{
		// The near corners, and points further out along the lines from the camera through them (or the far corners, for an
		// orthographic view whose lines are parallel)
		Span<Vector3> near = stackalloc Vector3[4];
		Span<Vector3> far = stackalloc Vector3[4];
		for ( int i = 0; i < 4; i++ )
		{
			near[i] = Corner( view, i, 1.0f );
			far[i] = Corner( view, i, 0.0f );
			if ( !float.IsFinite( far[i].LengthSquared ) ) far[i] = view.CameraPosition + (near[i] - view.CameraPosition) * 2.0f;
		}

		var inside = (near[0] + near[1] + near[2] + near[3] + far[0] + far[1] + far[2] + far[3]) * 0.125f;

		// The corners at the depths the spheres span along the camera's forward, no nearer than its near plane: every receiver
		// in the frustum and either sphere is between them. Cylinders bound no depth: far out along the frustum's edges
		var camera = view.CameraPosition;
		var nearCenter = (near[0] + near[1] + near[2] + near[3]) * 0.25f;
		var forward = (inside - nearCenter).Normal;
		var nearDepth = Vector3.Dot( nearCenter - camera, forward );
		var depth0 = MathF.Min( Vector3.Dot( sphere0 - camera, forward ) - radius0, Vector3.Dot( sphere1 - camera, forward ) - radius1 ) - margin;
		var depth1 = MathF.Max( Vector3.Dot( sphere0 - camera, forward ) + radius0, Vector3.Dot( sphere1 - camera, forward ) + radius1 ) + margin;
		depth0 = MathF.Max( depth0, nearDepth );
		if ( cylinders ) (depth0, depth1) = (nearDepth, 1.0e6f);
		depth1 = MathF.Max( depth1, depth0 );
		Span<Vector3> at0 = stackalloc Vector3[4];
		Span<Vector3> at1 = stackalloc Vector3[4];
		for ( int i = 0; i < 4; i++ )
		{
			// Along the frustum's edge from the near corner, by depth
			var edge = far[i] - near[i];
			var perDepth = Vector3.Dot( edge, forward );
			var step = MathF.Abs( perDepth ) > 1e-6f ? edge / perDepth : Vector3.Zero;
			at0[i] = near[i] + step * (depth0 - nearDepth);
			at1[i] = near[i] + step * (depth1 - nearDepth);
		}

		return new ShadowReceivers
		{
			Cylinders = cylinders,
			Near0 = at0[0],
			Near1 = at0[1],
			Near2 = at0[2],
			Near3 = at0[3],
			Far0 = at1[0],
			Far1 = at1[1],
			Far2 = at1[2],
			Far3 = at1[3],
			Margin = margin,
			Left = Plane( near[0], near[1], far[0], inside, margin ),
			Bottom = Plane( near[1], near[2], far[1], inside, margin ),
			Right = Plane( near[2], near[3], far[2], inside, margin ),
			Top = Plane( near[3], near[0], far[3], inside, margin ),
			Direction = direction.Normal,
			Sphere0 = sphere0,
			Radius0 = radius0 + margin,
			Sphere1 = sphere1,
			Radius1 = radius1 + margin,
		};
	}

	// Clip-space corners, as ShadowMapper.Corners: tl, bl, br, tr
	static readonly Vector2[] ClipCorners = [new( -1, -1 ), new( -1, 1 ), new( 1, 1 ), new( 1, -1 )];

	static Vector3 Corner( in ShadowViewInfo view, int i, float depth )
	{
		var c = ClipCorners[i];
		var corner = System.Numerics.Vector4.Transform( new System.Numerics.Vector4( c.x, c.y, depth, 1 ), view.ProjectionToView );
		var position = new Vector3( corner.X, corner.Y, corner.Z ) / corner.W;
		if ( !float.IsFinite( position.LengthSquared ) ) return position;
		return (Vector3)System.Numerics.Vector3.TransformNormal( position, view.ViewToWorldRotation ) + view.CameraPosition;
	}

	/// <summary>
	/// The plane through three points, facing <paramref name="inside"/>, moved out by <paramref name="margin"/>.
	/// </summary>
	static Vector4 Plane( Vector3 a, Vector3 b, Vector3 c, Vector3 inside, float margin )
	{
		var normal = Vector3.Cross( b - a, c - a ).Normal;
		var offset = -Vector3.Dot( normal, a );
		if ( Vector3.Dot( normal, inside ) + offset < 0 )
		{
			normal = -normal;
			offset = -offset;
		}

		return new Vector4( normal.x, normal.y, normal.z, offset + margin );
	}
}
