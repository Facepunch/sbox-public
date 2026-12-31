using System.Runtime.InteropServices;

namespace Borealis.Features;

/// <summary>
/// Lights: sorted by how much of the screen they cover and packed as native <c>GPULight</c>s.
/// </summary>
internal sealed partial class LightBinnerFeature
{
	/// <summary>
	/// 156-byte scalar-layout mirror of <c>GPULight</c>/<c>BinnedLight</c> (lightbinner_standard.h, sbox/light_binner.slangh).
	/// </summary>
	[StructLayout( LayoutKind.Sequential, Pack = 4 )]
	internal struct GpuLight
	{
		public uint Type;
		public uint Shape;
		public uint Flags;

		/// <summary>
		/// Row-major VMatrix with forward/left/up/position columns; shader indices 0 and 3 select forward and position.
		/// </summary>
		public Vector4 Row0, Row1, Row2, Row3;

		public Vector3 Color;
		public float LinearFalloff;
		public float QuadraticFalloff;
		public float FalloffBias;
		public float Radius;
		public float RadiusSquared;
		public Vector2 ShapeSize;
		public Vector4 SpotLightInnerOuterConeCosines;
		public float FogIntensity;
		public uint ShadowMapIndex;
		public uint LightCookieTextureIndex;
		public uint ShadowMaskTextureIndex;

		/// <summary>
		/// First rectangle index in this light's scene-owned candidate list.
		/// </summary>
		public uint LightModulatorOffset;

		/// <summary>
		/// Number of candidate rectangles to intersect along the lighting ray.
		/// </summary>
		public uint LightModulatorCount;

		/// <summary>
		/// Byte stride shared with the native and shader light buffers.
		/// </summary>
		public const int NativeSize = 156;

		internal static void ValidateLayout()
		{
			var size = System.Runtime.CompilerServices.Unsafe.SizeOf<GpuLight>();
			if ( size != NativeSize )
				throw new InvalidOperationException( $"GpuLight is {size} bytes, native GPULight is {NativeSize}" );
		}
	}

	// LightType_t values shared with lightbinner.hlsl.
	internal const uint LightTypePoint = 1;
	internal const uint LightTypeSpot = 3;

	// LightFlags in lightbinner.hlsl
	const uint DiffuseEnabled = 0x2;
	const uint SpecularEnabled = 0x4;
	const uint TransmissiveEnabled = 0x8;
	internal const uint LightCookieEnabled = 0x40;
	internal const uint AreaLight = 0x800;

	/// <summary>
	/// Screen size from world-AABB radius (<c>CFrustum::ComputeScreenSize</c>): sqrt(3) times reach for point lights.
	/// </summary>
	static float ComputeScreenSize( float distance, in Vector3 worldExtents, float tanHalfFov )
	{
		var radius = worldExtents.Length;
		return distance < radius ? 1.0f : Math.Clamp( radius / (distance * tanHalfFov), 0, 1 );
	}

	(float Size, float Distance)[] sortKeys = new (float, float)[64];

	/// <summary>
	/// Largest screen size first, then nearest; cluster overflow drops the least important lights.
	/// </summary>
	void SortByImportance( ReadOnlySpan<RenderObject> objects, ReadOnlySpan<Vector3> extents, Span<int> visible, RenderView view )
	{
		if ( visible.Length < 2 ) return;
		if ( sortKeys.Length < visible.Length ) sortKeys = new (float, float)[Math.Max( visible.Length, sortKeys.Length * 2 )];

		var camera = view.Position;
		var tanHalfFov = MathF.Tan( view.FieldOfView.DegreeToRadian() * 0.5f );

		for ( int i = 0; i < visible.Length; i++ )
		{
			var light = (LightObject)objects[visible[i]];

			// Negate screen size so the ascending sort puts the largest lights first.
			var distance = light.Transform.Position.Distance( camera );
			sortKeys[i] = (-ComputeScreenSize( distance, extents[visible[i]], tanHalfFov ), distance);
		}

		sortKeys.AsSpan( 0, visible.Length ).Sort( visible );
	}

	/// <summary>
	/// The same packing as <c>CLightBinnerStandard::AddLight</c>.
	/// </summary>
	internal static GpuLight Pack( LightObject light )
	{
		var transform = light.Transform;
		var position = transform.Position;
		var radius = light.Radius;

		// The component's attenuation is scaled up to be readable, native stores it raw
		var quadratic = light.Attenuation / 10000.0f;

		var d = new GpuLight
		{
			Type = light.Kind == LightObject.LightKind.Spot ? LightTypeSpot : LightTypePoint,
			Shape = 0, // sphere
			Flags = DiffuseEnabled | SpecularEnabled | TransmissiveEnabled,
			Color = new( light.Color.r, light.Color.g, light.Color.b ),
			LinearFalloff = 0,
			QuadraticFalloff = quadratic,

			// Subtracted from the falloff so it reaches exactly zero at the radius
			FalloffBias = 1.0f / (float.Epsilon + radius * radius * quadratic),
			Radius = radius,
			RadiusSquared = radius * radius,
			ShadowMapIndex = 0xFFFFFFFF,
			LightCookieTextureIndex = 0xFFFFFFFF,
		};

		Vector3 forward = default, left = default, up = default;

		if ( light.Kind == LightObject.LightKind.Area )
		{
			light.Area.Pack( ref d, radius );

			forward = transform.Rotation.Forward;
			left = transform.Rotation.Left;
			up = transform.Rotation.Up;
		}
		else if ( light.Kind == LightObject.LightKind.Spot )
		{
			var cosInner = MathF.Cos( MathF.Min( light.ConeInner, light.ConeOuter ).DegreeToRadian() );
			var cosOuter = MathF.Cos( light.ConeOuter.DegreeToRadian() );
			d.SpotLightInnerOuterConeCosines = new( cosInner, cosOuter, 1.0f / MathF.Max( 0.01f, cosInner - cosOuter ), MathF.Tan( light.ConeOuter.DegreeToRadian() ) );

			forward = transform.Rotation.Forward;
			up = transform.Rotation.Up;
			left = Vector3.Cross( up, forward );
			left /= left.Length;
		}
		else
		{
			// A spherical point light needs zero rotation to avoid directional vignetting.
			d.SpotLightInnerOuterConeCosines = new( 0, -1, 1, 0 );
		}

		d.Row0 = new( forward.x, left.x, up.x, position.x );
		d.Row1 = new( forward.y, left.y, up.y, position.y );
		d.Row2 = new( forward.z, left.z, up.z, position.z );
		d.Row3 = new( 0, 0, 0, 1 );

		return d;
	}
}
