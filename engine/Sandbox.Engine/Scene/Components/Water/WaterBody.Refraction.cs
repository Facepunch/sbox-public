using Sandbox.Rendering;

namespace Sandbox;

public sealed partial class WaterBody
{
	/// <summary>
	/// Divisor of the refraction capture's dimensions relative to the viewing camera, set by the
	/// water quality level. 1 is full resolution.
	/// </summary>
	[ConVar( "r.water.refraction.downsample", Min = 1, Max = 8, Help = "Water refraction resolution divisor (1: full, 2: half, 4: quarter)." )]
	internal static int RefractionDownsampleFactor { get; set; } = 1;

	/// <summary>
	/// Whether water draws the scene under it into its surface. Off, a body in view no longer renders the scene a second time.
	/// </summary>
	[ConVar( "r.water.refraction", Help = "Draw the scene under water into its surface (0: off, saves a second render of the scene)." )]
	internal static bool Refraction { get; set; } = true;

	/// <summary>
	/// The scene's preparation updates its settings after joining the previous draw. The drawing thread renders the capture
	/// just before the surface's draw callbacks open their block (<see cref="SceneObject.BeforeCallbacks"/>) and binds it in
	/// them, one after the other on one thread, each drawing thread with its own result (the editor's tool views draw on the
	/// main thread while the render thread draws the scene view). The command list keeps this instance, not the live
	/// component or its camera.
	/// </summary>
	sealed class RefractionCapture
	{
		readonly record struct Result( ActiveSceneView View, ulong Frame, Texture Texture, Vector4 Viewport, bool SceneFog );

		readonly TagSet exclusions;
		readonly int viewHash;
		readonly Action render;
		readonly Vector4[] waves = new Vector4[WaveBands];
		readonly System.Threading.ThreadLocal<Result> result = new();
		Vector4 wavePhaseOffsets;
		Vector3 origin;
		Rotation rotation;
		float height, steepness, waveTime;
		bool aboveVisible, belowVisible;
		FogSetup? aboveFog;

		public RefractionCapture( string surfaceTag )
		{
			// Exclude every water surface so adjacent bodies never leak un-refracted surface colour into
			// a neighbour's refraction distortion across shared boundaries.
			exclusions = new TagSet( [SurfaceTag] );
			viewHash = HashCode.Combine( surfaceTag, nameof( RefractionCapture ) );
			render = Render;
		}

		public void Update( WaterBody water )
		{
			if ( water._renderer.SceneObject is { } surface ) surface.BeforeCallbacks = render;
			var material = water.ActiveMaterial;
			aboveVisible = Refraction && MaterialOpacity( material, false ) < 1;
			belowVisible = Refraction && MaterialOpacity( material, true ) < 1;
			if ( !aboveVisible && !belowVisible ) return;

			(origin, rotation, height, steepness, waveTime, aboveFog) = (water.SurfaceOrigin, water.WorldRotation, water.CaptureDisplacement,
				water.WaveSteepness, water.WaveTime, aboveVisible ? water.RefractionFog : null);
			water.UpdateWaves();
			water._waves.AsSpan().CopyTo( waves );
			wavePhaseOffsets = water._wavePhaseOffsets;
		}

		void Render()
		{
			// Once per view a frame, however many stretches the surface draws in; capture views keep it and bind none
			if ( !SceneRenderer.Current.TryGetCurrentView( out var view ) || view.Capture || Current( view ) ) return;
			result.Value = new Result( view, Application.FrameCount, null, default, false );
			var eye = rotation.Inverse * (view.Transform.Position - origin);
			bool below = WaterWaveMath.Sample( eye, waves, height, steepness, waveTime, out _, wavePhaseOffsets ) > eye.z;
			if ( below ? !belowVisible : !aboveVisible ) return;

			FogSetup? fog = below ? default( FogSetup ) : aboveFog;
			var setup = new ViewSetup
			{
				Transform = view.Transform,
				FieldOfView = view.FieldOfView,
				ZNear = view.ZNear,
				ZFar = view.ZFar,
				ProjectionMatrix = view.Projection,
				EnablePostprocessing = false,
				EnableUI = false,
				EnableDebugOverlays = false,
				ViewHash = viewHash,
				ClearColor = !below ? fog?.Color : null,
				Fog = fog,
				ExcludeTags = exclusions
			};

			// Use the view's projection as the base. Don't add oblique clipping to orthographic or near-surface views.
			if ( !view.Orthographic && MathF.Abs( eye.z ) > MathF.Max( 0.5f, height ) + view.ZNear * 2
				&& view.Size.x > 0 && view.Size.y > 0 )
			{
				var normal = below ? -rotation.Up : rotation.Up;
				var plane = new Plane( origin + normal * (height + 0.125f), -normal );
				var projection = view.Projection ?? Matrix.CreateProjection( view.ZNear, view.ZFar,
					view.FieldOfView, view.Size.x / view.Size.y, new Vector4( -1, -1, 1, 1 ) );
				var tx = view.Transform;
				setup.ProjectionMatrix = Matrix.CreateObliqueProjection( in tx, in plane, in projection );
				setup.ClipPlane = plane;
			}

			var (width, heightPixels) = RenderTarget.ScaleDownSize( view.Size, CaptureSizeFactor( RefractionDownsampleFactor ) );
			var target = RenderTarget.GetCaptureTemporary( width, heightPixels, ImageFormat.RGBA16161616F, ImageFormat.Default, "Water refraction" );
			if ( !view.Camera.RenderToTexture( target.ColorTarget, target.DepthTarget, setup, out var capture ) ) return;
			result.Value = new Result( view, Application.FrameCount, target.ColorTarget, capture.Viewport, fog is null );
		}

		bool Current( in ActiveSceneView view ) => result.Value is var r && r.Frame == Application.FrameCount && r.View == view;

		public void Bind()
		{
			var attributes = Graphics.Attributes;
			var r = result.Value;
			var has = r.Texture is not null && SceneRenderer.Current.TryGetCurrentView( out var view ) && Current( view );
			attributes.Set( "HasRefractionTexture", has );
			if ( !has ) return;
			attributes.Set( "RefractionTexture", r.Texture );
			attributes.Set( "RefractionViewport", r.Viewport );
			attributes.Set( "RefractionHasSceneFog", r.SceneFog );
		}
	}
}
