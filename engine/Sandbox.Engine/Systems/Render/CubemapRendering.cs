using Sandbox.Rendering;

namespace Sandbox;

/// <summary>
/// Provides functionality for rendering and filtering cubemap textures.
/// Used for environment mapping and image-based lighting in PBR rendering.
/// </summary>
internal static class CubemapRendering
{
	/// <summary>
	/// Specifies the quality level for GGX filtering of environment maps.
	/// </summary>
	public enum GGXFilterType
	{
		/// <summary>
		/// Faster filtering with lower sample count.
		/// </summary>
		Fast,

		/// <summary>
		/// Higher quality filtering with more samples.
		/// </summary>
		Quality
	};

	/// <summary>Six per-face capture transforms stored inline without heap allocation.</summary>
	internal struct FaceTransforms
	{
		public Transform F0, F1, F2, F3, F4, F5;

		public Transform this[int index]
		{
			readonly get => index switch
			{
				0 => F0,
				1 => F1,
				2 => F2,
				3 => F3,
				4 => F4,
				5 => F5,
				_ => throw new ArgumentOutOfRangeException( nameof( index ) )
			};
			set
			{
				switch ( index )
				{
					case 0: F0 = value; break;
					case 1: F1 = value; break;
					case 2: F2 = value; break;
					case 3: F3 = value; break;
					case 4: F4 = value; break;
					case 5: F5 = value; break;
					default: throw new ArgumentOutOfRangeException( nameof( index ) );
				}
			}
		}

		public static FaceTransforms Uniform( in Transform transform ) => new()
		{
			F0 = transform,
			F1 = transform,
			F2 = transform,
			F3 = transform,
			F4 = transform,
			F5 = transform,
		};
	}

	/// <summary>
	/// Partial face capture and stale-face parallax reprojection options passed from <see cref="EnvmapProbe"/> to the renderer.
	/// </summary>
	internal readonly record struct PartialCaptureOptions(
		uint FaceMask,
		bool ReprojectStaleFaces,
		Transform CurrentCubeTransform,
		FaceTransforms PrevFaceTransforms,
		SceneCubemap.ProjectionMode Projection,
		BBox Bounds,
		bool UseParallax = true,
		Action<bool> OnCompleted = null )
	{
		public bool IsPartial => (FaceMask & 0x3Fu) != 0x3Fu;
	}

	[ThreadStatic]
	static PartialCaptureOptions? currentPartialCapture;

	/// <summary>Active partial capture options for the synchronous <see cref="ISceneRenderer.RenderToCube"/> call in flight.</summary>
	internal static PartialCaptureOptions? CurrentPartialCapture => currentPartialCapture;

	/// <summary>Reads and clears the active partial capture options for the <see cref="ISceneRenderer.RenderToCube"/> call in flight.</summary>
	internal static PartialCaptureOptions? TakeCurrentPartialCapture()
	{
		var value = currentPartialCapture;
		currentPartialCapture = null;
		return value;
	}

	/// <summary>
	/// Renders a cubemap from a scene at the specified transform position and applies filtering.
	/// </summary>
	/// <param name="world">The scene world to render.</param>
	/// <param name="cubemapTexture">The texture to render the cubemap to.</param>
	/// <param name="cubemapTransform">The position and rotation of the cubemap camera.</param>
	/// <param name="znear">The near plane distance for the camera.</param>
	/// <param name="zfar">The far plane distance for the camera.</param>
	/// <param name="filterType">The quality level for GGX filtering.</param>
	/// <param name="excludeTags">Objects with any of these tags will be excluded from the render.</param>
	/// <param name="renderer">The renderer to capture with, rather than the frame's (<see cref="SceneRenderer.Current"/>): for tools that compare them.</param>
	public static void Render( SceneWorld world, Texture cubemapTexture, Transform cubemapTransform, float znear, float zfar, GGXFilterType filterType, ITagSet excludeTags = null, ISceneRenderer renderer = null )
	{
		RenderCore( world, cubemapTexture, cubemapTransform, znear, zfar, filterType, excludeTags, renderer, partialCapture: null );
	}

	/// <summary>
	/// Renders selected cubemap faces from a scene, optionally reprojecting stale faces from their prior capture poses, and applies filtering.
	/// </summary>
	public static void Render( SceneWorld world, Texture cubemapTexture, Transform cubemapTransform, float znear, float zfar, GGXFilterType filterType, ITagSet excludeTags, ISceneRenderer renderer, in PartialCaptureOptions partialCapture )
	{
		RenderCore( world, cubemapTexture, cubemapTransform, znear, zfar, filterType, excludeTags, renderer, partialCapture );
	}

	static void RenderCore( SceneWorld world, Texture cubemapTexture, Transform cubemapTransform, float znear, float zfar, GGXFilterType filterType, ITagSet excludeTags, ISceneRenderer renderer, PartialCaptureOptions? partialCapture )
	{
		if ( !Graphics.IsAvailable )
			throw new Exception( "Tried to call CubemapRendering.Render from a dedicated server" );

		using var camera = new SceneCamera( "CubemapRendering" );
		camera.FieldOfView = 90;
		camera.ZNear = znear;
		camera.ZFar = zfar;
		camera.Position = cubemapTransform.Position;
		camera.Rotation = cubemapTransform.Rotation;
		camera.World = world;

		if ( excludeTags is not null )
		{
			camera.ExcludeTags.SetFrom( excludeTags );
		}

		// Hide In Game meshes are still visible in the editor, keep them out of bakes
		camera.ExcludeTags.Add( MeshComponent.HideInGameTag );

		if ( cubemapTexture.Depth != 6 ) throw new Exception( "Cubemap texture must have 6 faces" );
		if ( cubemapTexture.Width != cubemapTexture.Height ) throw new Exception( "Cubemap texture must be square" );
		if ( !cubemapTexture.Width.IsPowerOfTwo() ) throw new Exception( "Cubemap texture must be power of two" );
		if ( cubemapTexture.Mips != 7 ) throw new Exception( $"Cubemap texture must have 7 mip levels (this has {cubemapTexture.Mips})" );

		var previous = currentPartialCapture;
		currentPartialCapture = partialCapture;
		try
		{
			(renderer ?? SceneRenderer.Current).RenderToCube( camera, cubemapTexture, default, filterType );
		}
		finally
		{
			currentPartialCapture = previous;
		}
	}
}
