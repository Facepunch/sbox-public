using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox;

// The cast context holds references and is passed to Box3D by address. It lives on the stack for the whole cast, so the
// address stays put and the GC sees the references.
#pragma warning disable CS8500

unsafe partial class Box3dWorld
{
	const int CylinderSegments = 16;

	struct CastContext
	{
		public Box3dWorld World;
		public PhysicsTrace.Request Request;
		public Func<PhysicsShape, bool> Filter;

		/// <summary>
		/// The body being swept, if it isn't a simple shape. It can't hit itself.
		/// </summary>
		public Box3dBody Body;

		/// <summary>
		/// Every hit goes here if set, otherwise we only keep the closest.
		/// </summary>
		public List<PhysicsTraceResult> Results;

		public b3RayResult Closest;
	}

	internal override PhysicsTraceResult TraceSingle( in PhysicsTrace.Request request, PhysicsBody targetBody, Func<PhysicsShape, bool> filterCallback )
	{
		if ( !CanTrace( request, targetBody ) )
			return Miss( request );

		var filter = new b3QueryFilter { categoryBits = CollisionClasses.QueryBit, maskBits = Classes.GetQueryMask( request ) };
		if ( filter.maskBits == 0 )
			return Miss( request );

		// Box3D can do all of the filtering, so it doesn't need to call us
		if ( targetBody is null && filterCallback is null && !Classes.HasOverflow && IsRay( request ) )
		{
			var hit = Box3d.b3World_CastRayClosest( Id, request.StartPos, request.EndPos - request.StartPos, filter );
			return hit.hit != 0 ? Hit( request, hit ) : Miss( request );
		}

		var context = new CastContext { World = this, Request = request, Filter = filterCallback, Body = targetBody?._body as Box3dBody };
		Cast( request, filter, &context );
		return context.Closest.hit != 0 ? Hit( request, context.Closest ) : Miss( request );
	}

	internal override PhysicsTraceResult[] TraceMultiple( in PhysicsTrace.Request request, PhysicsBody targetBody, Func<PhysicsShape, bool> filterCallback )
	{
		var results = new List<PhysicsTraceResult>();
		TraceMultiple( request, targetBody, filterCallback, results );
		return [.. results];
	}

	internal override int TraceMultiple( in PhysicsTrace.Request request, PhysicsBody targetBody, Func<PhysicsShape, bool> filterCallback, List<PhysicsTraceResult> results )
	{
		if ( !CanTrace( request, targetBody ) )
			return 0;

		var filter = new b3QueryFilter { categoryBits = CollisionClasses.QueryBit, maskBits = Classes.GetQueryMask( request ) };
		if ( filter.maskBits == 0 )
			return 0;

		var count = results.Count;
		var context = new CastContext { World = this, Request = request, Filter = filterCallback, Body = targetBody?._body as Box3dBody, Results = results };
		Cast( request, filter, &context );
		return results.Count - count;
	}

	bool CanTrace( in PhysicsTrace.Request request, PhysicsBody targetBody )
	{
		if ( targetBody is not null && !targetBody.IsValid() )
			throw new InvalidOperationException( "The physics body has been released" );

		return IsValid && request.StartPos.IsFinite && request.EndPos.IsFinite;
	}

	static bool IsRay( in PhysicsTrace.Request request )
		=> request.StartShape.Type == PhysicsTrace.Request.ShapeType.Sphere && request.StartShape.Radius.x <= 1e-6f;

	void Cast( in PhysicsTrace.Request request, b3QueryFilter filter, CastContext* context )
	{
		var start = request.StartPos;
		var delta = request.EndPos - start;

		if ( context->Body is not null )
		{
			CastBody( new Transform( start, request.StartShape.StartRot ), delta, filter, context );
			return;
		}

		if ( IsRay( request ) )
		{
			Box3d.b3World_CastRay( Id, start, delta, filter, &CastCallback, context );
			return;
		}

		Span<Vector3> points = stackalloc Vector3[MaxCastPoints];
		fixed ( Vector3* p = points )
		{
			var proxy = new b3ShapeProxy { points = (b3Vec3*)p, count = GetCastPoints( request.StartShape, start, points, out var radius ), radius = radius };
			Box3d.b3World_CastShape( Id, default, &proxy, delta, filter, &CastCallback, context );
		}
	}

	const int MaxCastPoints = CylinderSegments * 2;

	/// <summary>
	/// The points of the shape a trace sweeps, when it's at <paramref name="start"/>.
	/// </summary>
	static int GetCastPoints( in PhysicsTrace.Request.Shape shape, Vector3 start, Span<Vector3> points, out float radius )
	{
		radius = 0;

		switch ( shape.Type )
		{
			case PhysicsTrace.Request.ShapeType.Sphere:
				points[0] = start;
				radius = shape.Radius.x;
				return 1;

			case PhysicsTrace.Request.ShapeType.Capsule:
				points[0] = shape.StartRot * shape.Mins + start;
				points[1] = shape.StartRot * shape.Maxs + start;
				radius = shape.Radius.x;
				return 2;

			case PhysicsTrace.Request.ShapeType.Box:
				Box3dBody.GetBoxPoints( points, start + shape.StartRot * ((shape.Mins + shape.Maxs) * 0.5f), shape.StartRot, (shape.Maxs - shape.Mins) * 0.5f );
				return 8;

			case PhysicsTrace.Request.ShapeType.Cylinder:
				if ( shape.Radius.x == 0 || shape.Radius.y == 0 )
				{
					var isStart = shape.Radius.x == 0;
					GetConePoints( points, start, shape.StartRot, isStart ? shape.Mins : shape.Maxs, isStart ? shape.Maxs : shape.Mins, isStart ? shape.Radius.y : shape.Radius.x );
					return MaxCastPoints;
				}

				for ( int i = 0; i < CylinderSegments; i++ )
				{
					var (sin, cos) = MathF.SinCos( i * (2 * MathF.PI / CylinderSegments) );
					var direction = new Vector3( cos, sin, 0 );
					points[i] = shape.StartRot * (shape.Mins + direction * shape.Radius.x) + start;
					points[i + CylinderSegments] = shape.StartRot * (shape.Maxs + direction * shape.Radius.y) + start;
				}
				return MaxCastPoints;

			default:
				return 0;
		}
	}

	/// <summary>
	/// Sweep the trace's shape against a single one, given as its points and the radius around them.
	/// </summary>
	internal static PhysicsTraceResult TraceAgainst( in PhysicsTrace.Request request, ReadOnlySpan<Vector3> target, float targetRadius )
	{
		if ( !request.StartPos.IsFinite || !request.EndPos.IsFinite )
			return Miss( request );

		var start = request.StartPos;
		var shape = request.StartShape;
		if ( shape.Type == PhysicsTrace.Request.ShapeType.Box )
		{
			// The box stays level, only its offset from the start turns
			start += shape.StartRot * ((shape.Mins + shape.Maxs) * 0.5f);
			shape.Maxs = (shape.Maxs - shape.Mins) * 0.5f;
			shape.Mins = -shape.Maxs;
			shape.StartRot = Rotation.Identity;
		}

		b3CastOutput hit;
		Span<Vector3> points = stackalloc Vector3[MaxCastPoints];
		fixed ( Vector3* a = target )
		fixed ( Vector3* b = points )
		{
			var input = new b3ShapeCastPairInput
			{
				proxyA = new b3ShapeProxy { points = (b3Vec3*)a, count = target.Length, radius = targetRadius },
				proxyB = new b3ShapeProxy { points = (b3Vec3*)b, count = GetCastPoints( shape, default, points, out var radius ), radius = radius },
				transform = new b3Transform { p = start, q = Rotation.Identity },
				translationB = request.EndPos - request.StartPos,
				maxFraction = 1
			};
			hit = Box3d.b3ShapeCast( &input );
		}

		if ( hit.hit == 0 || hit.fraction >= 1 )
			return Miss( request );

		var fraction = Math.Clamp( hit.fraction, 0, 1 );
		var end = request.StartPos + (request.EndPos - request.StartPos) * fraction;
		return Miss( request ) with
		{
			Hit = true,
			StartedSolid = hit.startSolid != 0,
			EndPosition = end,
			HitPosition = hit.point,
			Normal = hit.normal,
			Fraction = fraction,
			Direction = Vector3.Direction( request.StartPos, end )
		};
	}

	/// <summary>
	/// Cast a ray against a square of heights, which doesn't need a shape.
	/// </summary>
	internal static bool CastHeightField( Vector3 start, Vector3 end, ReadOnlySpan<ushort> heights, int resolution, float sizeScale, float heightScale,
		out Vector3 position, out Vector3 normal, out float fraction )
	{
		ArgumentOutOfRangeException.ThrowIfNotEqual( heights.Length, resolution * resolution );

		var scale = new Vector3( sizeScale, heightScale, sizeScale );
		var field = new b3HeightFieldData
		{
			heightScale = 1,
			scale = scale,
			columnCount = resolution,
			rowCount = resolution,
			aabb = new b3AABB { upperBound = scale * new Vector3( resolution - 1, ushort.MaxValue, resolution - 1 ) }
		};

		// Rows go along -z
		var mirror = new Vector3( 1, 1, -1 );
		var input = new b3RayCastInput { origin = start * mirror, translation = end * mirror - start * mirror, maxFraction = 1 };

		b3CastOutput hit;
		fixed ( ushort* p = heights )
			hit = Box3d.b3RayCastHeightFieldSamples( &field, p, &input );

		position = (Vector3)hit.point * mirror;
		normal = (Vector3)hit.normal * mirror;
		fraction = hit.fraction;
		return hit.hit != 0;
	}

	static void GetConePoints( Span<Vector3> points, Vector3 origin, Rotation rotation, Vector3 apex, Vector3 center, float radius )
	{
		points[0] = rotation * apex + origin;
		for ( int i = 1; i < points.Length; i++ )
		{
			var (sin, cos) = MathF.SinCos( (i - 1) * (2 * MathF.PI / (points.Length - 1)) );
			points[i] = rotation * (center + new Vector3( cos, sin, 0 ) * radius) + origin;
		}
	}

	void CastBody( Transform start, Vector3 delta, b3QueryFilter filter, CastContext* context )
	{
		b3RayResult closest = default;
		Span<Vector3> points = stackalloc Vector3[Box3dShape.MaxProxyPoints];
		fixed ( Vector3* p = points )
		{
			foreach ( var shape in context->Body.ShapeList )
			{
				var proxy = new b3ShapeProxy { points = (b3Vec3*)p, count = shape.GetProxy( start, points, out var radius ), radius = radius };
				if ( proxy.count == 0 ) continue;

				context->Closest = default;
				Box3d.b3World_CastShape( Id, default, &proxy, delta, filter, &CastCallback, context );
				if ( context->Closest.hit != 0 && (closest.hit == 0 || context->Closest.fraction < closest.fraction) )
					closest = context->Closest;
			}
		}

		context->Closest = closest;
	}

	/// <summary>
	/// Return -1 to ignore the shape, 1 to carry on, or the fraction to only look for closer hits.
	/// </summary>
	[UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
	static float CastCallback( b3ShapeId shapeId, b3Vec3 point, b3Vec3 normal, float fraction, byte startSolid,
		ulong userMaterialId, int triangleIndex, int childIndex, void* contextPointer )
	{
		ref var context = ref *(CastContext*)contextPointer;

		try
		{
			if ( context.World.FindShape( shapeId ) is not { } shape || shape.BodyInternal == context.Body )
				return -1;

			if ( shape.Class.Slot < 0 && !context.World.Classes.ShouldHit( shape.Class, context.Request ) )
				return -1;

			if ( context.Filter is not null && !PassesFilter( context.Filter, shape ) )
				return -1;

			var hit = new b3RayResult
			{
				shapeId = shapeId,
				point = point,
				normal = normal,
				fraction = fraction,
				userMaterialId = userMaterialId,
				triangleIndex = triangleIndex,
				startSolid = startSolid,
				hit = 1
			};

			if ( context.Results is not null )
			{
				context.Results.Add( context.World.Hit( context.Request, hit ) );
				return 1;
			}

			context.Closest = hit;
			return fraction;
		}
		catch ( Exception e )
		{
			// Exceptions can't go through native code
			Log.Warning( e, $"Error in trace: {e.Message}" );
			return -1;
		}
	}

	/// <summary>
	/// A filter that throws hits the shape, and one that removes it doesn't.
	/// </summary>
	static bool PassesFilter( Func<PhysicsShape, bool> filter, Box3dShape shape )
	{
		try
		{
			if ( !filter( shape.Owner ) ) return false;
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Error in trace filter: {e.Message}" );
		}

		return shape.IsValid;
	}

	PhysicsTraceResult Hit( in PhysicsTrace.Request request, in b3RayResult hit )
	{
		// The filter may have removed it since
		var shape = FindShape( hit.shapeId );
		var delta = request.EndPos - request.StartPos;
		var fraction = Math.Clamp( hit.fraction, 0, 1 );
		var end = request.StartPos + delta * fraction;

		return new PhysicsTraceResult
		{
			Hit = fraction < 1,
			StartedSolid = hit.startSolid != 0,
			StartPosition = request.StartPos,
			EndPosition = end,
			HitPosition = hit.point,
			Normal = hit.normal,
			Fraction = fraction,
			Direction = Vector3.Direction( request.StartPos, end ),
			Triangle = hit.triangleIndex,
			_rawTags = shape?.Class.TagBuffer ?? default,
			Surface = Surface.FindByIndex( (int)hit.userMaterialId ),
			Body = shape?.BodyInternal.SelfOrParent,
			Shape = shape?.Owner,
			StartShape = request.StartShape
		};
	}

	static PhysicsTraceResult Miss( in PhysicsTrace.Request request ) => new()
	{
		StartPosition = request.StartPos,
		EndPosition = request.EndPos,
		Fraction = 1,
		Direction = Vector3.Direction( request.StartPos, request.EndPos ),
		Triangle = -1,
		Surface = Surface.FindByIndex( -1 ),
		StartShape = request.StartShape
	};
}
