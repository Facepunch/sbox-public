namespace Borealis;

/// <summary>
/// Required texture size in texels for mip streaming, or just the mip tail for capture views.
/// Object sizing uses the root camera, while aggregate fragment UV density uses distance from the pass view.
/// </summary>
internal readonly struct TextureSizes
{
	/// <summary>
	/// Every mip of a texture: what a draw whose size isn't known asks for.
	/// </summary>
	public const int All = int.MaxValue;

	// Pixels per world unit at distance 1 (viewport width over twice the tangent of half the field of view), negative for an
	// orthographic view, whose native frustum's tangent is of half of its -1 degree field of view
	readonly float viewAreaScale;
	readonly float fallbackScale;

	// The root view's camera and frustum, which distances and screen sizes are measured from
	readonly Vector3 camera;
	readonly float tanHalfFov;
	readonly float orthoWidth;
	readonly bool orthographic;
	readonly bool enabled;

	public TextureSizes( RenderView view, RenderView root )
	{
		var width = (float)(int)view.Viewport.Width;
		viewAreaScale = root.Capture ? 0 : view.Orthographic ? -1 : width * root.TextureLodScale / (2.0f * MathF.Tan( view.FieldOfView.DegreeToRadian() * 0.5f ));
		fallbackScale = root.Capture ? 0 : width * root.FallbackTextureLodScale;

		camera = root.Position;
		tanHalfFov = MathF.Tan( root.FieldOfView.DegreeToRadian() * 0.5f );
		orthoWidth = root.OrthoSize.x;
		orthographic = root.Orthographic;
		enabled = true;
	}

	/// <summary>
	/// An object's sizes from its world bounds and its largest scale (<see cref="LargestScale"/>): <see cref="ForDraw"/>'s
	/// scale and fallback for its draws. The default sizing state leaves the size unknown when the device doesn't stream textures.
	/// </summary>
	public (float Scale, float Fallback) ForObject( Vector3 center, Vector3 extents, float objectScale = 1.0f )
	{
		if ( !enabled ) return (-1, ushort.MaxValue);

		// CalcSqrDistanceToAABB
		var outside = Vector3.Max( (center - camera).Abs() - extents, Vector3.Zero );
		var distance = MathF.Sqrt( outside.LengthSquared );
		var scale = viewAreaScale < 0 ? -1 : viewAreaScale * objectScale / MathF.Max( distance, 1.0f );
		return (scale, ScreenSize( center, extents.Length ) * fallbackScale);
	}

	/// <summary>A transform's largest axis scale, which multiplies its model's UV density, as a mesh's LOD takes it.</summary>
	public static float LargestScale( in Transform transform )
	{
		var scale = transform.Scale;
		return MathF.Max( MathF.Abs( scale.x ), MathF.Max( MathF.Abs( scale.y ), MathF.Abs( scale.z ) ) );
	}

	/// <summary>Keep the largest size so far for a group of objects sharing a draw.</summary>
	public void AccumulateObject( Vector3 center, Vector3 extents, ref float scale, ref float fallback, float objectScale = 1.0f )
	{
		var sizing = ForObject( center, extents, objectScale );
		scale = MathF.Max( scale, sizing.Scale );
		fallback = MathF.Max( fallback, sizing.Fallback );
	}

	/// <summary>
	/// <c>CFrustum::ComputeScreenSize</c> on the root view: a sphere's diameter over the view's width at its distance.
	/// </summary>
	float ScreenSize( Vector3 center, float radius )
	{
		if ( orthographic ) return orthoWidth > 0 ? Math.Clamp( 2.0f * radius / orthoWidth, 0, 1 ) : 1;

		var distance = center.Distance( camera );
		return distance < radius ? 1.0f : Math.Clamp( radius / (distance * tanHalfFov), 0, 1 );
	}

	/// <summary>
	/// Aggregates request the maximum size across visible fragments (<c>CAggregateSceneObjectDesc::GeneratePrimitives</c>).
	/// Use the view's fragment camera for UV density and the whole object's screen size for the fallback.
	/// </summary>
	public float ForFragment( float uvDensity, Vector3 center, Vector3 extents, Vector3 fragmentCamera, float objectFallback )
	{
		if ( uvDensity <= 0 ) return objectFallback;
		if ( viewAreaScale < 0 ) return 0;

		var outside = Vector3.Max( (center - fragmentCamera).Abs() - extents, Vector3.Zero );
		return uvDensity * viewAreaScale / MathF.Max( MathF.Sqrt( outside.LengthSquared ), 1.0f );
	}

	/// <summary>Size one aggregate fragment that survives the CPU view's box cull.</summary>
	public bool TrySizeFragment( in ViewFrustum frustum, in SizeCull sizeCull, float uvDensity, Vector3 center, Vector3 extents, Vector3 fragmentCamera, float objectFallback, out float size )
	{
		if ( !frustum.Intersects( center, extents ) || sizeCull.Culls( center, extents ) )
		{
			size = 0;
			return false;
		}

		size = ForFragment( uvDensity, center, extents, fragmentCamera, objectFallback );
		return true;
	}

	/// <summary>
	/// A draw's size in texels from its UV density and its object's (or run's) <see cref="ForObject"/> sizes: all mips when
	/// the scale is unknown (an orthographic view's, or none worked out).
	/// </summary>
	public static int ForDraw( float uvDensity, float scale, float fallback )
	{
		if ( uvDensity > 0 )
			return scale < 0 ? All : Clamp( uvDensity * scale );

		return Clamp( fallback );
	}

	/// <summary>
	/// A size as native's uint16 takes it.
	/// </summary>
	public static int Clamp( float size ) => (int)Math.Clamp( size, 0, ushort.MaxValue );
}
