namespace Borealis.Shadows;

internal partial class ShadowMapper
{
	/// <summary>
	/// How far from the camera an extra sun's shadow map reaches, in world units. Beyond it the sun is unshadowed.
	/// </summary>
	internal static float ExtraSunShadowDistance { get; set; } = 3000;

	static readonly string[] ExtraSunNames = ["Extra Sun 0", "Extra Sun 1", "Extra Sun 2", "Extra Sun 3", "Extra Sun 4", "Extra Sun 5", "Extra Sun 6", "Extra Sun 7"];

	/// <summary>
	/// Render one texel-snapped orthographic map for the extra sun. The shader reads its index with <c>ProjectedShadow::GetSunVisibility</c>.
	/// </summary>
	internal uint FindOrCreateExtraSunShadow( int sun, in ShadowLight light )
	{
		(Denied, Granted) = (ShadowDenial.None, 0);
		if ( View.IsSkybox || View.NoShadows )
			return InvalidShadowIndex;

		if ( sun >= ExtraSunNames.Length || GPUProjectedShadows.Count >= ProjectedShadowBufferSize )
		{
			Denied = ShadowDenial.Full;
			return InvalidShadowIndex;
		}

		int size = Limits.MaxCascadeResolution;
		var rotation = light.Direction.EulerAngles.ToRotation();
		Span<Cascade> fit = stackalloc Cascade[1];
		if ( GetCascades( fit, View, rotation, 1, 1.0f, ExtraSunShadowDistance, 0.0f, size, out _ ) == 0 )
			return InvalidShadowIndex;

		var cascade = fit[0];
		var target = Renderer.GetExtraSunTarget( sun, size );

		var shadowView = new ShadowViewDesc
		{
			Name = ExtraSunNames[sun],
			Position = cascade.Origin,
			Rotation = rotation,
			Orthographic = true,
			ZNear = cascade.Near,
			ZFar = cascade.Far,
			Width = cascade.Width,
			Height = cascade.Height,
			Resolution = size,
			Target = target,

			// Baked suns leave static casters to the lightmaps
			StaticFilter = light.Baked ? StaticFilter.NoStatic : StaticFilter.Any,
			DepthBias = Limits.DepthBias,
			SlopeScaledDepthBias = Limits.SlopeScale,
			TexelSized = TexelSizedCascades,
			TexelLods = TexelSizedCascades,
		};

		// CPU culling uses a cylinder enclosing the map with no depth limit. The shader samples only when unbiased depth is strictly between zero and one.
		if ( CullsByReceivers && !View.IsReflection )
		{
			var radius = cascade.Width * 0.5f * MathF.Sqrt( 2.0f );
			shadowView.Receivers = ShadowReceivers.For( View, rotation.Forward, cascade.SphereCenter, radius, cascade.SphereCenter, radius, ReceiverMarginTexels * cascade.Width / size, cylinders: true );
			shadowView.HasReceivers = true;
		}

		Matrix viewProjection = Renderer.RenderShadowView( shadowView );

		var scaleBias = ClipToTexture;

		GPUProjectedShadow shadow;
		// GetSunVisibility recovers the unbiased depth for its range test from the bias stored in orthographic w.
		var bias = DepthBias( light.Bias, cascade, cascade );
		shadow.WorldToShadowMatrix = WithCompareBias( scaleBias * viewProjection.Transpose(), bias );
		shadow.WorldToShadowMatrix._numerics.M44 += bias;
		shadow.ShadowMapTextureIndex = 0; // filled in by ResolveTextureIndices
		shadow.ShadowHardness = 1.0f + light.Hardness * 4.0f;
		shadow.InvShadowMapRes = 1.0f / size;

		GPUProjectedShadows.Add( shadow );
		ProjectedShadowMaps.Add( target );
		ShadowsAllocated++;
		Granted = size;
		return (uint)(GPUProjectedShadows.Count - 1);
	}
}
