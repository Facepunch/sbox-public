namespace Sandbox.Rendering;

/// <summary>
/// When manually rendering a camera this will let you override specific
/// elements of that render. This means you can use most of the camera's
/// properties, but override some without disturbing the camera itself.
/// </summary>
[Expose]
public struct ViewSetup
{
	/// <summary>
	/// Enables world-space light modulators for this view. Null uses the scene's normal lighting.
	/// </summary>
	public bool? EnableLightModulators;

	/// <summary>
	/// Overrides shader time (g_flTime), in seconds, for this view and its child views.
	/// Null inherits the parent view's time, or the normal frame time for a top-level view.
	/// </summary>
	public float? Time;

	/// <summary>
	/// Overrides the camera's inclusion tags for this view. Null inherits the camera's filter;
	/// an empty set includes all tags, subject to exclusions. This does not change the camera.
	/// When used in a command list, keep the set unchanged while the list can execute.
	/// </summary>
	public TagSet RenderTags;

	/// <summary>
	/// Additional tags to exclude from this view, alongside the camera's existing exclusions.
	/// Null or an empty set adds no exclusions. This does not change the camera's tags.
	/// When used in a command list, keep the set unchanged while the list can execute.
	/// </summary>
	public TagSet ExcludeTags;

	/// <summary>
	/// Overrides the camera's position and rotation
	/// </summary>
	public Transform? Transform;

	/// <summary>
	/// Overrides the camera's field of view
	/// </summary>
	public float? FieldOfView;

	/// <summary>
	/// Overrides the camera's znear
	/// </summary>
	public float? ZNear;

	/// <summary>
	/// Overrides the camera's zfar
	/// </summary>
	public float? ZFar;

	/// <summary>
	/// Overrides the camera's clear color
	/// </summary>
	public Color? ClearColor;

	/// <summary>
	/// Overrides the camera's projection matrix
	/// </summary>
	public Matrix? ProjectionMatrix;

	/// <summary>
	/// Allows overriding gradient fog for this view
	/// </summary>
	public GradientFogSetup? GradientFog;

	/// <summary>
	/// Overrides camera-local fog for this view, even when post processing is disabled.
	/// Null inherits the camera when its post processing is enabled and GradientFog has no explicit override.
	/// A full-weight setup replaces both legacy gradient and cubemap fog; volumetric fog is separate.
	/// </summary>
	public FogSetup? Fog;

	/// <summary>
	/// If set then the regular scene's ambient light will be multiplied by this
	/// </summary>
	public Color? AmbientLightTint;

	/// <summary>
	/// If set then this will be added to the ambient light color
	/// </summary>
	public Color? AmbientLightAdd;

	/// <summary>
	/// Clipspace is usually used for rendering posters, or center-offsetting the view. You're basically zooming
	/// into a subrect of the clipspace. So imagine you draw a smaller rect inside the first rect of the frustum.. 
	/// that's what you're gonna render - that rect.
	/// </summary>
	public Vector4? ClipSpaceBounds;

	/// <summary>
	/// When rendering to a texture, this allows you to flip the view horizontally.
	/// </summary>
	public bool? FlipX;

	/// <summary>
	/// When rendering to a texture, this allows you to flip the view vertically.
	/// </summary>
	public bool? FlipY;

	/// <summary>
	/// Whether post processing should be enabled for this view. If null it will use the camera's setting.
	/// </summary>
	public bool? EnablePostprocessing;

	/// <summary>
	/// Whether UI should be rendered in this view. Null inherits the camera's setting.
	/// </summary>
	public bool? EnableUI;

	/// <summary>
	/// Whether debug drawing is rendered in this view: engine overlays, editor gizmos and the scene's
	/// debug world. False renders the game only. Null keeps the debug worlds and inherits the camera's
	/// engine overlay setting.
	/// </summary>
	public bool? EnableDebugOverlays;

	/// <summary>
	/// If you're rendering a subview this will allow the renderer to find the same view again next frame
	/// </summary>
	public int ViewHash;

	/// <summary>
	/// Render as a reflection, which nobody looks at closely: no planar reflections of its own, a depth-only prepass,
	/// and no contact shadows, volumetric fog, auto exposure or bloom objects. It's unshadowed unless
	/// <c>r.reflections.shadows</c> is on.
	/// </summary>
	internal bool Reflection;

	/// <summary>
	/// The world-space plane an oblique <see cref="ProjectionMatrix"/> clips at, keeping the side its normal faces: a planar
	/// refraction's surface. The renderer clips the view's 3D skybox at it too, so nothing on the near side draws.
	/// </summary>
	internal Plane? ClipPlane;

	/// <summary>
	/// Multisample count for rendering the scene into a texture. Null uses the default single-sampled texture render.
	/// </summary>
	internal int? Samples;
}

/// <summary>
/// Setup for defining gradient fog in a view
/// </summary>
[Expose]
public struct GradientFogSetup
{
	/// <summary>
	/// Whether the fog is enabled.
	/// </summary>
	public bool Enabled { get; set; }

	/// <summary>
	/// Start distance of the fog.
	/// </summary>
	public float StartDistance { get; set; }

	/// <summary>
	/// End distance of the fog.
	/// </summary>
	public float EndDistance { get; set; }

	/// <summary>
	/// The starting height of the gradient fog.
	/// </summary>
	public float StartHeight { get; set; }

	/// <summary>
	/// The ending height of the gradient fog.
	/// </summary>
	public float EndHeight { get; set; }

	/// <summary>
	/// The maximum opacity of the gradient fog.
	/// </summary>
	public float MaximumOpacity { get; set; }

	/// <summary>
	/// The color of the gradient fog.
	/// </summary>
	public Color Color { get; set; }

	/// <summary>
	/// The exponent controlling the distance-based falloff of the fog.
	/// </summary>
	public float DistanceFalloffExponent { get; set; }

	/// <summary>
	/// The exponent controlling the vertical falloff of the fog.
	/// </summary>
	public float VerticalFalloffExponent { get; set; }


	internal void Apply( RenderAttributes attributes )
	{
		if ( !Enabled )
		{
			attributes.SetCombo( "D_ENABLE_GRADIENT_FOG", 0 );
			return;
		}

		attributes.SetCombo( "D_ENABLE_GRADIENT_FOG", 1 );
		attributes.Set( "GradientFogParams", new Vector4( StartDistance, EndDistance, StartHeight, EndHeight ) );
		attributes.Set( "GradientFogParams2", new Vector4( MaximumOpacity, DistanceFalloffExponent, VerticalFalloffExponent, 0.0f ) );
		attributes.Set( "GradientFogParams3", new Vector4( Color, 0.0f ) * Color.a );
	}

	/// <summary>
	/// Lerp this GradientFogSetup to a another, allowing transition states.
	/// </summary>
	public GradientFogSetup LerpTo( GradientFogSetup desired, float delta, bool clamp = true )
	{
		if ( Enabled != desired.Enabled )
			return desired;

		GradientFogSetup newState = default;

		newState.StartDistance = StartDistance.LerpTo( desired.StartDistance, delta, clamp );
		newState.EndDistance = EndDistance.LerpTo( desired.EndDistance, delta, clamp );
		newState.StartHeight = StartHeight.LerpTo( desired.StartHeight, delta, clamp );
		newState.EndHeight = EndHeight.LerpTo( desired.EndHeight, delta, clamp );
		newState.MaximumOpacity = MaximumOpacity.LerpTo( desired.MaximumOpacity, delta, clamp );
		newState.DistanceFalloffExponent = DistanceFalloffExponent.LerpTo( desired.DistanceFalloffExponent, delta, clamp );
		newState.VerticalFalloffExponent = VerticalFalloffExponent.LerpTo( desired.VerticalFalloffExponent, delta, clamp );
		newState.Color = Color.Lerp( Color, desired.Color, delta );

		return newState;
	}
}


/// <summary>
/// Allows special setup for reflections, such as offsetting the reflection plane
/// </summary>
[Expose]
public struct ReflectionSetup
{
	/// <summary>
	/// Allows overriding everything you normally can
	/// </summary>
	public ViewSetup ViewSetup;

	/// <summary>
	/// Offset the reflection plane's clip plane by this much
	/// </summary>
	public float ClipOffset;

	/// <summary>
	/// If true we'll render the reflection even if we're behind the plane
	/// </summary>
	public bool RenderBehind;

	/// <summary>
	/// Legacy fallback color. Borealis reports rejected captures through the returned view metadata.
	/// </summary>
	public Color? FallbackColor { get; set; }

	// TODO - stencil? clip rect?

}

/// <summary>
/// Allows special setup for refraction, such as offsetting the clip plane
/// </summary>
[Expose]
public struct RefractionSetup
{
	/// <summary>
	/// Allows overriding everything you normally can
	/// </summary>
	public ViewSetup ViewSetup;

	/// <summary>
	/// Offset the reflection plane's clip plane by this much
	/// </summary>
	public float ClipOffset;

	/// <summary>
	/// If true we'll render the reflection even if we're behind the plane
	/// </summary>
	public bool RenderBehind;

	/// <summary>
	/// Legacy fallback color. Borealis reports rejected captures through the returned view metadata.
	/// </summary>
	public Color? FallbackColor { get; set; }

	// TODO - stencil? clip rect?

}

/// <summary>
/// When manually rendering a Renderer this will let you override specific
/// elements of that render. This means you can use most of the Renderer's
/// properties, but override some without disturbing the Renderer itself.
/// </summary>
[Expose]
public struct RendererSetup
{
	/// <summary>
	/// Overrides the transform used for rendering
	/// </summary>
	public Transform? Transform;

	/// <summary>
	/// Overrides the color used for rendering
	/// </summary>
	public Color? Color;

	/// <summary>
	/// Overrides the material used for rendering
	/// </summary>
	public Material Material;
}
