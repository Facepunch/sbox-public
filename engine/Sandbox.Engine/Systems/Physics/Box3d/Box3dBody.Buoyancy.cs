namespace Sandbox;

unsafe partial class Box3dBody
{
	const float UnitsPerMeter = 40;

	public override void ApplyBuoyancy( Plane plane, float fluidDensity, float linearDrag, float angularDrag, Vector3 fluidVelocity, Vector3 gravity, float dt )
	{
		if ( !float.IsFinite( fluidDensity ) || fluidDensity <= 0 || !float.IsFinite( linearDrag ) || !float.IsFinite( angularDrag ) ) return;
		if ( !float.IsFinite( dt ) || dt <= 0 || !gravity.IsFinite ) return;
		if ( _bodyType != PhysicsBodyType.Dynamic ) return;

		var mass = Mass;
		if ( mass <= 0 ) return;

		if ( !GetSubmergedVolume( plane.Position, plane.Normal, out var volume, out var submerged, out var center ) || volume <= 0 ) return;

		var fraction = MathF.Min( submerged / volume, 1 );
		var linearVelocity = Velocity;
		var angularVelocity = AngularVelocity;

		var localInertia = Box3d.b3Body_GetLocalRotationalInertia( Id );
		var inertia = (localInertia.cx.x + localInertia.cy.y + localInertia.cz.z) / 3;

		// Things much lighter than the fluid would shoot out of it
		const float MinSubmergedFraction = 0.4f;
		var displacedMass = MathF.Min( fluidDensity / (UnitsPerMeter * UnitsPerMeter * UnitsPerMeter) * volume, mass / MinSubmergedFraction );
		var buoyancy = gravity * -(displacedMass * fraction * Box3d.b3Body_GetGravityScale( Id ) * dt);

		if ( buoyancy.IsFinite && center.IsFinite )
		{
			Box3d.b3Body_ApplyLinearImpulseToCenter( Id, buoyancy, true );

			var torque = Vector3.Cross( center - Box3d.b3Body_GetWorldCenter( Id ), buoyancy );
			if ( torque.IsFinite )
			{
				const float MaxAngularChange = 2;
				var change = torque.Length * (inertia > 1e-12f ? 1 / inertia : 1);
				if ( change > MaxAngularChange ) torque *= MaxAngularChange / change;
				Box3d.b3Body_ApplyAngularImpulse( Id, torque, false );
			}
		}

		const float LinearDragScale = 30;
		var linearFactor = MathF.Min( linearDrag * LinearDragScale * fraction * dt, 1 );
		if ( linearFactor > 0 )
		{
			var impulse = (linearVelocity - fluidVelocity) * (-linearFactor * mass);
			if ( impulse.IsFinite ) Box3d.b3Body_ApplyLinearImpulseToCenter( Id, impulse, false );
		}

		const float AngularDragScale = 15;
		var angularFactor = MathF.Min( angularDrag * AngularDragScale * fraction * dt, 1 );
		if ( angularFactor > 0 )
		{
			var impulse = angularVelocity * (-angularFactor * inertia);
			if ( impulse.IsFinite ) Box3d.b3Body_ApplyAngularImpulse( Id, impulse, false );
		}

		// Rising gets harder the faster it goes
		var gravityLength = gravity.Length;
		if ( gravityLength <= 1e-6f ) return;

		var up = gravity * (-1 / gravityLength);
		var riseSpeed = Vector3.Dot( Velocity - fluidVelocity, up );
		if ( riseSpeed <= 0 ) return;

		const float QuadraticDragPerMeter = 0.5f;
		var drag = QuadraticDragPerMeter / UnitsPerMeter * fraction;
		var riseImpulse = up * (mass * (1 / (1 + drag * riseSpeed * dt) - 1) * riseSpeed);
		if ( riseImpulse.IsFinite ) Box3d.b3Body_ApplyLinearImpulseToCenter( Id, riseImpulse, false );
	}

	bool GetSubmergedVolume( Vector3 origin, Vector3 normal, out float total, out float submerged, out Vector3 center )
	{
		(total, submerged, center) = (0, 0, default);
		var transform = Transform;
		var offset = Vector3.Dot( normal, origin );

		foreach ( var shape in _shapes )
		{
			var (shapeTotal, shapeSubmerged, shapeCenter) = shape.ShapeType switch
			{
				// Like native, this ignores where the sphere is on the body
				PhysicsShapeType.SHAPE_SPHERE => GetSubmergedSphere( Box3d.b3Shape_GetSphere( shape.Id ).radius, transform.Position, normal, offset ),
				PhysicsShapeType.SHAPE_CAPSULE => GetSubmergedCapsule( Box3d.b3Shape_GetCapsule( shape.Id ), transform, normal, offset ),
				PhysicsShapeType.SHAPE_HULL => GetSubmergedHull( Box3d.b3Shape_GetHull( shape.Id ), transform, normal, offset ),
				_ => default
			};

			total += shapeTotal;
			submerged += shapeSubmerged;
			center += shapeCenter * shapeSubmerged;
		}

		if ( submerged <= 0 ) return false;
		center /= submerged;
		return true;
	}

	static (float Total, float Submerged, Vector3 Center) GetSubmergedSphere( float radius, Vector3 center, Vector3 normal, float offset )
	{
		var distance = Vector3.Dot( normal, center ) - offset;
		var total = 4f / 3 * MathF.PI * radius * radius * radius;
		if ( distance >= radius ) return (total, 0, default);
		if ( distance <= -radius ) return (total, total, center);

		var height = radius - distance;
		var submerged = MathF.PI * height * height * (radius - height / 3);
		return (total, submerged, center - normal * (height * height / (4 * radius) - height / 3));
	}

	static (float Total, float Submerged, Vector3 Center) GetSubmergedCapsule( in b3Capsule capsule, in Transform transform, Vector3 normal, float offset )
	{
		var radius = capsule.radius;
		var start = transform.PointToWorld( capsule.center1 );
		var axis = transform.PointToWorld( capsule.center2 ) - start;
		var length = axis.Length;
		if ( length < 1e-6f ) return GetSubmergedSphere( radius, start, normal, offset );

		// Add up the part of each slice that's under
		const int Slices = 32;
		var direction = axis / length;
		var thickness = (length + 2 * radius) / Slices;
		var submerged = 0f;
		Vector3 center = default;

		for ( int i = 0; i < Slices; i++ )
		{
			var along = -radius + (i + 0.5f) * thickness;
			var past = along < 0 ? along : along > length ? along - length : 0;
			var sliceRadius = MathF.Sqrt( MathF.Max( 0, radius * radius - past * past ) );
			if ( sliceRadius <= 1e-8f ) continue;

			var sliceCenter = start + direction * along;
			var (area, depth) = GetSubmergedDisk( sliceRadius, Vector3.Dot( normal, sliceCenter ) - offset );
			var volume = area * thickness;
			submerged += volume;
			center += (sliceCenter - normal * depth) * volume;
		}

		var total = MathF.PI * radius * radius * length + 4f / 3 * MathF.PI * radius * radius * radius;
		return (total, submerged, submerged > 0 ? center / submerged : default);
	}

	static (float Area, float Depth) GetSubmergedDisk( float radius, float distance )
	{
		if ( distance >= radius ) return default;
		if ( distance <= -radius ) return (MathF.PI * radius * radius, 0);

		var x = distance / radius;
		var area = radius * radius * MathF.Acos( x ) - distance * radius * MathF.Sqrt( 1 - x * x );
		var halfChord = radius * radius - distance * distance;
		return (area, 2 * halfChord * MathF.Sqrt( halfChord ) / (3 * area));
	}

	static (float Total, float Submerged, Vector3 Center) GetSubmergedHull( b3HullData* hull, in Transform transform, Vector3 normal, float offset )
	{
		var localNormal = transform.Rotation.Inverse * normal;
		var localOffset = offset - Vector3.Dot( normal, transform.Position );
		var points = b3HullData.Points( hull );
		var edges = b3HullData.Edges( hull );

		var volume = 0f;
		Vector3 center = default;
		Span<Vector3> clipped = stackalloc Vector3[256];

		foreach ( var face in b3HullData.Faces( hull ) )
		{
			// The part of the face that's under
			var count = 0;
			var edge = face;
			do
			{
				var a = points[edges[edge].origin];
				edge = edges[edge].next;
				var b = points[edges[edge].origin];

				var distanceA = Vector3.Dot( localNormal, a ) - localOffset;
				var distanceB = Vector3.Dot( localNormal, b ) - localOffset;
				if ( distanceA <= 0 ) clipped[count++] = a;
				if ( distanceA <= 0 != distanceB <= 0 ) clipped[count++] = Vector3.Lerp( a, b, distanceA / (distanceA - distanceB) );
			} while ( edge != face );

			for ( int i = 1; i + 1 < count; i++ )
			{
				var (a, b, c) = (clipped[0], clipped[i], clipped[i + 1]);
				var tetrahedron = Vector3.Dot( a, Vector3.Cross( b, c ) ) / 6;
				volume += tetrahedron;
				center += (a + b + c) * (tetrahedron * 0.25f);
			}
		}

		if ( MathF.Abs( volume ) < 1e-6f ) return (hull->volume, 0, default);
		return (hull->volume, MathF.Abs( volume ), transform.PointToWorld( center / volume ));
	}
}
